using System.Text.Json;
using RadioManager.Backend;
using RadioManager.Storage;

namespace RadioManager.Telegram;

public sealed record CloudTelegramOptions(long BotId, string Username, string Token, Func<IReadOnlyDictionary<long, string>> CurrentApproved);
public sealed record CloudTelegramSource(string Key, long BotId, long ChatId, long MessageId, long SenderId, string InternalUser,
    string Payload, string PayloadHash, string Token, DateTime CreatedAtUtc)
{
    public string State { get; init; } = "Pending";
    public string? Owner { get; init; }
    public DateTime? LeaseUntilUtc { get; init; }
    public DateTime? RetryAtUtc { get; init; }
    public string? Route { get; init; }
    public string? Decision { get; init; }
    public string? ModelWorkStarted { get; init; }
    public string? QueryRequest { get; init; }
    public string? Answer { get; init; }
    public Guid? TopicId { get; init; }
    public string? Outcome { get; init; }
}

/// <summary>One bounded event-driven worker batch; all authority and recovery state is in Storage.</summary>
public sealed partial class CloudTelegramRuntime : ITelegramUpdateAcceptor, IDisposable
{
    private readonly AzureWorkspace workspace;
    private readonly ITopicService topics;
    private readonly IRadioQueryService queries;
    private readonly CloudTelegramOptions options;
    private readonly CloudTelegramUpdateStore admission;
    private readonly CloudTelegramApi api;
    private readonly TelegramClassifier classifier;
    private readonly TelegramQueryInterpreter queryInterpreter;
    private readonly SubmissionMedia media;
    private readonly bool hasMediaUnderstanding;
    public long BotId => options.BotId;
    public CloudTelegramRuntime(AzureWorkspace workspace, ITopicService topics, IRadioQueryService queries, CloudTelegramOptions options,
        PreparationModelOptions model, PreparationModelOptions? queryModel = null, ImagePreparationOptions? images = null, VoicePreparationOptions? speech = null,
        HttpClient? telegramTransport = null, HttpClient? classifierTransport = null, HttpClient? queryTransport = null,
        HttpClient? imageTransport = null, HttpClient? speechTransport = null)
    {
        if (options.BotId <= 0 || string.IsNullOrWhiteSpace(options.Username) || string.IsNullOrWhiteSpace(options.Token)) throw new ArgumentException("Configure verified Telegram identity.");
        this.workspace = workspace; this.topics = topics; this.queries = queries; this.options = options;
        admission = new(workspace, options.BotId, options.Username, options.CurrentApproved);
        api = new(options.Token, telegramTransport); classifier = new(model, classifierTransport);
        queryInterpreter = new(queryModel ?? model, queryTransport); media = new(images, speech, imageTransport, speechTransport);
        hasMediaUnderstanding = images is not null || speech is not null;
    }
    public Task AcceptAsync(long botId, long updateId, string payload, CancellationToken ct = default) => admission.AcceptAsync(botId, updateId, payload, ct);
    private string UpdatePrefix => "telegram-update:" + BotId + ":";
    private string SourcePrefix => "telegram-source:" + BotId + ":";
    private string SendPrefix => "telegram-send:" + BotId + ":";
    private string SourceKey(long chat, long message) => SourcePrefix + chat + ":" + message;
    private bool Authorized(long sender, string user) => options.CurrentApproved().GetValueOrDefault(sender) == user;
    private static string? Text(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Number(JsonElement e, string key, out long n) { n = 0; return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out n); }
    private static bool Is(JsonElement e, string key, JsonValueKind kind) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == kind;
    private static bool HasMedia(JsonElement m) => m.TryGetProperty("photo", out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() > 0 || m.TryGetProperty("voice", out var v) && v.ValueKind == JsonValueKind.Object;
    private bool Explicit(string text)
    {
        var end = 0; while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        return text[..end] == "/add_news" || text[..end].Equals("/add_news@" + options.Username, StringComparison.OrdinalIgnoreCase);
    }
    private int Priority(CloudTelegramUpdate item)
    {
        using var doc = JsonDocument.Parse(item.Payload); var u = doc.RootElement;
        if (u.TryGetProperty("callback_query", out _)) return 0;
        return u.TryGetProperty("message", out var m) && (TelegramMessageEligibility.IgnoreGroupMessage(m, BotId, options.Username) ||
            (Text(m, "text") ?? Text(m, "caption") ?? "").StartsWith("/add_news", StringComparison.Ordinal)) ? 0 : 1;
    }
    public async Task DrainAsync(CancellationToken ct = default)
    {
        await ReconcileAsync(ct);
        var snapshot = await workspace.ReadAsync(ct);
        var activeUpdates = new List<CloudTelegramUpdate>();
        foreach (var signal in snapshot.Keys("signal:telegram:" + UpdatePrefix))
            if (await snapshot.GetAsync<CloudTelegramUpdate>(signal["signal:telegram:".Length..], ct) is { } row) activeUpdates.Add(row);
        var pending = activeUpdates.Where(u => u.Outcome is null && (u.RetryAtUtc is null || u.RetryAtUtc <= snapshot.UtcNowLowerBound))
            .OrderBy(Priority).ThenBy(u => u.UpdateId).Take(20).ToArray();
        var implicitBudget = 2;
        foreach (var item in pending)
        {
            if (Priority(item) != 0 && implicitBudget-- <= 0) continue;
            ct.ThrowIfCancellationRequested();
            try
            {
                if (CloudTelegramRecords.Hash(item.Payload) != item.PayloadHash) throw new InvalidDataException("Accepted update integrity check failed.");
                using var doc = JsonDocument.Parse(item.Payload);
                var outcome = await HandleAsync(doc.RootElement, ct);
                await FinishUpdateAsync(item.UpdateId, outcome, outcome is null ? 5 : null, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (TelegramFailure f) when (f.Permanent) { await FinishUpdateAsync(item.UpdateId, "attachment-rejected", null, ct); }
            catch (JsonException) { await FinishUpdateAsync(item.UpdateId, "unsupported-update", null, ct); }
            catch (Exception e)
            {
                var delay = e is TelegramFailure f ? f.DelaySeconds : 5;
                await FinishUpdateAsync(item.UpdateId, null, delay, ct);
                if (delay > 5) break;
            }
        }
        // Sources have independent intents: a confirmation or first source claim may have committed
        // just before the accepting update/callback worker died. Never require a fresh webhook replay.
        snapshot = await workspace.ReadAsync(ct);
        var sources = new List<CloudTelegramSource>();
        foreach (var signal in snapshot.Keys("signal:telegram:" + SourcePrefix))
            if (await snapshot.GetAsync<CloudTelegramSource>(signal["signal:telegram:".Length..], ct) is { State: "Pending" } row &&
                (row.RetryAtUtc is null || row.RetryAtUtc <= snapshot.UtcNowLowerBound)) sources.Add(row);
        foreach (var source in sources.OrderBy(s => SourcePriority(s)).ThenBy(s => s.CreatedAtUtc).Take(20))
        {
            if (SourcePriority(source) != 0 && implicitBudget-- <= 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(source.Payload);
                var owned = await ClaimSourceAsync(doc.RootElement, source.ChatId, source.MessageId, source.SenderId, source.InternalUser, ct);
                if (owned is { State: "Working" }) await ProcessSourceAsync(owned, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { /* The owned source retains its retry/lease; another batch recovers it. */ }
        }
        await DrainSendsAsync(ct);
        await ReconcileAsync(ct);
    }
    private int SourcePriority(CloudTelegramSource source)
        => source.Decision == "confirmed" ? 0 : Priority(new(BotId, 0, source.Payload, source.PayloadHash, source.CreatedAtUtc));
    private Task<bool> FinishUpdateAsync(long id, string? outcome, int? delay, CancellationToken ct) => workspace.MutateAsync(async (tx, token) =>
    {
        var key = CloudTelegramUpdateStore.UpdateKey(BotId, id); var row = await tx.GetAsync<CloudTelegramUpdate>(key, token);
        if (row is not null && row.Outcome is null)
        {
            row = row with { Outcome = outcome, RetryAtUtc = delay is int seconds ? tx.UtcNow.AddSeconds(seconds) : null };
            tx.Set(key, row); CloudTelegramRecovery.SignalUpdate(tx, key, row);
        }
        return true;
    }, ct);
    private async Task<string?> HandleAsync(JsonElement update, CancellationToken ct)
    {
        if (update.TryGetProperty("callback_query", out var callback)) return await CallbackAsync(callback, ct);
        if (!update.TryGetProperty("message", out var message) || !CloudTelegramUpdateStore.Authorized(message, options.CurrentApproved())) return "unauthorized-or-unsupported";
        if (TelegramMessageEligibility.IgnoreGroupMessage(message, BotId, options.Username)) return "ignored-group-message";
        if (!message.TryGetProperty("chat", out var chat) || !Number(chat, "id", out var chatId) || !Number(message, "message_id", out var messageId) || messageId <= 0) return "unsupported-update";
        var sender = message.GetProperty("from").GetProperty("id").GetInt64(); var user = options.CurrentApproved().GetValueOrDefault(sender);
        if (string.IsNullOrWhiteSpace(user)) return "unauthorized-or-unsupported";
        var text = Text(message, "text") ?? Text(message, "caption") ?? "";
        if (!Explicit(text) && (text.StartsWith('/') || text.Length == 0 && !HasMedia(message))) return "unsupported-input";
        var source = await ClaimSourceAsync(update, chatId, messageId, sender, user, ct);
        if (source is null) return null;
        if (source.State != "Working") return source.Outcome ?? source.State.ToLowerInvariant();
        return await ProcessSourceAsync(source, ct);
    }
    private Task<CloudTelegramSource?> ClaimSourceAsync(JsonElement update, long chat, long message, long sender, string user, CancellationToken ct)
        => workspace.MutateAsync<CloudTelegramSource?>(async (tx, token) =>
        {
            var key = SourceKey(chat, message);
            var row = await tx.GetAsync<CloudTelegramSource>(key, token) ?? new(key, BotId, chat, message, sender, user,
                update.GetRawText(), CloudTelegramRecords.Hash(update.GetRawText()), Guid.NewGuid().ToString("N"), tx.UtcNow);
            if (row.SenderId != sender || row.InternalUser != user) return row with { State = "Denied", Outcome = "routing-unauthorized" };
            if (row.State is "Done" or "Denied" or "Uncertain") return row;
            // Active owners cannot be displaced, including by a callback or authorization change.
            if (row.State == "Working" && row.LeaseUntilUtc > tx.UtcNowLowerBound) return null;
            if (!Authorized(sender, user))
            {
                row = row with { State = "Denied", Outcome = "routing-unauthorized", Owner = null, LeaseUntilUtc = null, RetryAtUtc = null };
                tx.Set(key, row); CloudTelegramRecovery.SignalSource(tx, row); return row;
            }
            if (row.RetryAtUtc > tx.UtcNowLowerBound) return null;
            row = row with { State = "Working", Owner = Guid.NewGuid().ToString("N"), LeaseUntilUtc = tx.UtcNowLowerBound.AddMinutes(10), RetryAtUtc = null };
            tx.Set(key, row); CloudTelegramRecovery.SignalSource(tx, row); return row;
        }, ct);
    private Task<CloudTelegramSource> ChangeSourceAsync(CloudTelegramSource owned, Func<CloudTelegramSource, CloudTelegramSource> change, CancellationToken ct)
        => workspace.MutateAsync(async (tx, token) =>
        {
            var row = await tx.GetAsync<CloudTelegramSource>(owned.Key, token) ?? throw new InvalidDataException("Missing source claim.");
            if (row.Owner != owned.Owner || row.State != "Working" || row.LeaseUntilUtc is not DateTime until || until <= tx.UtcNowLowerBound) throw new WorkspaceLeaseExpiredException();
            await tx.FenceAsync(until, token);
            var result = change(row); tx.Set(row.Key, result); CloudTelegramRecovery.SignalSource(tx, result); return result;
        }, ct);
    private Task<CloudTelegramSource> CompleteSourceAsync(CloudTelegramSource source, string outcome, CancellationToken ct)
        => ChangeSourceAsync(source, r => r with { State = "Done", Owner = null, LeaseUntilUtc = null, Outcome = outcome }, ct);
    public void Dispose() { api.Dispose(); classifier.Dispose(); queryInterpreter.Dispose(); media.Dispose(); }
}
