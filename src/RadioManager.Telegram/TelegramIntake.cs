using System.Text.Json;
using RadioManager.Backend;

namespace RadioManager.Telegram;

internal sealed class TelegramIntake(TelegramSettings settings, TelegramApi api, TopicService topics, Action<string>? diagnostic = null, Func<IReadOnlyDictionary<long, string>>? currentUsers = null, ITelegramClassifier? classifier = null, ITelegramQueryInterpreter? queryInterpreter = null, HybridSearchService? retrieval = null, SubmissionMedia? mediaUnderstanding = null, ITeamAccessStore? teamAccess = null)
{
    private readonly TelegramAccess access = teamAccess is null ? new(currentUsers ?? (() => settings.Approved)) : new(teamAccess);
    private string? username;
    public async Task Initialize(CancellationToken stop)
    {
        var me = await api.Call("getMe", new { }, stop);
        if (me.GetProperty("id").GetInt64() != settings.BotId || me.GetProperty("is_bot").ValueKind != JsonValueKind.True || me.GetProperty("username").GetString() is not { Length: > 0 } name)
            throw new TelegramFailure("bot-identity-mismatch");
        username = name;
    }
    public async Task Run(CancellationToken stop)
    {
        await using var inbox = new TelegramInbox(settings.MySql, settings.BotId);
        await inbox.Open(stop); await Initialize(stop);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var notifications = new TelegramNotifications(settings, api, access, diagnostic);
        var reporting = notifications.Run(await inbox.OwnerId(stop), lifetime.Token);
        try { await Poll(inbox, lifetime.Token); }
        finally { lifetime.Cancel(); await reporting; }
    }
    private async Task Poll(TelegramInbox inbox, CancellationToken stop)
    {
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Drain(inbox, stop);
                var offset = await inbox.Offset(stop);
                var updates = await api.Call("getUpdates", new { offset, limit = 20, timeout = 25, allowed_updates = new[] { "message", "callback_query" } }, stop);
                await inbox.Persist(updates, stop);
                failures = 0;
                // A bounded floor also prevents a misbehaving server returning immediate empty batches spinning.
                await Task.Delay(TimeSpan.FromMilliseconds(250), stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                diagnostic?.Invoke("intake-retry");
                var delay = ex is TelegramFailure failure ? failure.DelaySeconds : 5;
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(delay, Math.Min(60, 1 << Math.Min(++failures, 6)))), stop);
                // A lost MySQL session must end this host; the supervisor may start a new owner.
                await inbox.Offset(stop);
            }
        }
    }
    public async Task Drain(TelegramInbox inbox, CancellationToken stop)
    {
        if (username is null) throw new InvalidOperationException("Bot identity is not initialized.");
        await Media.Cleanup(stop);
        var implicitBudget = 2;
        foreach (var item in (await inbox.Pending(stop)).OrderBy(item => Priority(item.Json)))
        {
            if (Priority(item.Json) != 0 && implicitBudget-- <= 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(item.Json);
                var result = await Handle(doc.RootElement, stop);
                await inbox.Finish(item.Id, result.Outcome, result.User, result.Topic, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
            catch (TelegramFailure ex) when (ex.Permanent)
            {
                await inbox.Finish(item.Id, "attachment-rejected", null, null, stop); diagnostic?.Invoke("attachment-rejected");
            }
            catch (Exception ex) when (ex is JsonException)
            { await inbox.Finish(item.Id, "unsupported-update", null, null, stop); }
            catch (Exception ex)
            {
                await inbox.Retry(item.Id, ex is TelegramFailure f ? f.DelaySeconds : 5, stop); diagnostic?.Invoke("submission-retry");
                if (ex is TelegramFailure { DelaySeconds: > 5 }) break;
            }
        }
    }
    private TelegramMedia Media => new(settings, mediaUnderstanding, DownloadFiles);
    private TelegramRouting Routing => new(settings, api, classifier, access, (original, user, ct) => Handle(original, ct, true, user), queryInterpreter, retrieval, Media);
    internal async Task<(string Outcome, string? User, Guid? Topic)> Handle(JsonElement update, CancellationToken stop, bool confirmed = false, string? expectedUser = null)
    {
        if (update.TryGetProperty("callback_query", out var callback))
            return callback.ValueKind == JsonValueKind.Object && callback.TryGetProperty("data", out var callbackData) && callbackData.ValueKind == JsonValueKind.String && callbackData.GetString()!.StartsWith("cl:", StringComparison.Ordinal)
                ? await Routing.Callback(callback, stop) : await new TelegramReviewCallbacks(settings, api, access, diagnostic).Handle(callback, stop);
        if (!update.TryGetProperty("message", out var message) || !TelegramAccess.TrySender(message, out var identity)) return ("unauthorized-or-unsupported", null, null);
        if (!confirmed && IgnoreGroupMessage(message)) return ("ignored-group-message", null, null);
        var user = await access.UserAsync(identity, stop);
        if (user is null) return ("unauthorized-or-unsupported", null, null);
        if (expectedUser is not null && expectedUser != user) return ("routing-unauthorized", expectedUser, null);
        var sender = message.GetProperty("from");
        var chat = message.GetProperty("chat");
        var chatId = chat.GetProperty("id").GetInt64(); var messageId = message.GetProperty("message_id").GetInt64();
        if (messageId <= 0) return ("unsupported-update", user, null);
        var text = Text(message, "text") ?? Text(message, "caption") ?? "";
        var end = 0; while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        var command = text[..end];
        var explicitNews = command == "/add_news" || command.Equals("/add_news@" + username, StringComparison.OrdinalIgnoreCase);
        if (!explicitNews && !confirmed)
        {
            if (text.StartsWith('/') || (text.Length == 0 && !message.TryGetProperty("photo", out _) && !message.TryGetProperty("voice", out _))) return ("unsupported-input", user, null);
            return await Routing.Route(update, identity, user, stop);
        }
        var hasImage = message.TryGetProperty("photo", out var photos) && photos.ValueKind == JsonValueKind.Array && photos.GetArrayLength() > 0;
        var hasVoice = message.TryGetProperty("voice", out var voice);
        if (string.IsNullOrWhiteSpace(explicitNews ? text[end..] : text) && !hasImage && !hasVoice) return ("empty-submission", user, null);
        // Original command/caption survives exactly; hidden text_link URLs are also retained.
        var original = text;
        foreach (var field in new[] { "entities", "caption_entities" })
            if (message.TryGetProperty(field, out var entities) && entities.ValueKind == JsonValueKind.Array)
                foreach (var entity in entities.EnumerateArray())
                    if (Text(entity, "type") == "text_link" && Text(entity, "url") is { } url) original += "\n" + url;
        var source = $"Telegram sender {Text(sender, "first_name")} {Text(sender, "last_name")} (id {identity}; internal user {user}); {Text(chat, "type")} chat {Text(chat, "title")} (id {chatId}); message {messageId}";
        if (message.TryGetProperty("forward_origin", out var forwarded)) source += "; forwarded context: " + forwarded.GetRawText();
        var files = new List<IncomingAttachment>();
        try
        {
            files = await Media.Originals(update, stop) ?? await DownloadFiles(message, stop);
            if (!await access.IsCurrentAsync(identity, user, stop)) return ("routing-unauthorized", user, null);
            // Written before Topic creation: completion may race the inbox Finish bookkeeping.
            await TelegramNotifications.RegisterOrigin(settings, chatId, messageId, identity, user, stop);
            var result = await topics.CreateAsync(new(original, null, "", source, $"telegram:{chatId}:{messageId}", files), stop);
            return ("persisted", user, result.Topic.Id);
        }
        finally { foreach (var file in files) await file.Content.DisposeAsync(); }
    }
    private async Task<List<IncomingAttachment>> DownloadFiles(JsonElement message, CancellationToken stop)
    {
        var hasImage = message.TryGetProperty("photo", out var photos) && photos.ValueKind == JsonValueKind.Array && photos.GetArrayLength() > 0;
        var hasVoice = message.TryGetProperty("voice", out var voice);
        var files = new List<IncomingAttachment>();
        try
        {
            if (hasImage)
            {
                if (photos.GetArrayLength() > 20) throw new TelegramFailure("photo-renditions-rejected", permanent: true);
                var photo = photos.EnumerateArray().OrderByDescending(p => (long)p.GetProperty("width").GetInt32() * p.GetProperty("height").GetInt32()).First();
                files.Add(await Download(photo, "image.jpg", "image/jpeg", AttachmentKind.OriginalImage, stop));
            }
            if (hasVoice)
            {
                var (name, media) = Text(voice, "mime_type") switch
                {
                    "audio/mpeg" => ("voice.mp3", "audio/mpeg"),
                    "audio/mp4" => ("voice.m4a", "audio/mp4"),
                    _ => ("voice.ogg", "audio/ogg")
                };
                files.Add(await Download(voice, name, media, AttachmentKind.OriginalVoice, stop));
            }
            return files;
        }
        catch { foreach (var file in files) await file.Content.DisposeAsync(); throw; }
    }
    private async Task<IncomingAttachment> Download(JsonElement file, string name, string media, AttachmentKind kind, CancellationToken stop)
    {
        if (file.TryGetProperty("file_size", out var size) && (!size.TryGetInt64(out var length) || length > TelegramApi.FileLimit || length < 0)) throw new TelegramFailure("attachment-size-rejected", permanent: true);
        var id = file.GetProperty("file_id").GetString();
        if (string.IsNullOrWhiteSpace(id) || id.Length > 512) throw new TelegramFailure("attachment-id-rejected", permanent: true);
        return new(name, media, kind, new MemoryStream(await api.Download(id, stop), writable: false));
    }
    // Telegram entity offsets/lengths and .NET strings both use UTF-16 code units.
    private bool IgnoreGroupMessage(JsonElement message)
        => TelegramMessageEligibility.IgnoreGroupMessage(message, settings.BotId, username!);
    private int Priority(string json)
    {
        using var doc = JsonDocument.Parse(json); var update = doc.RootElement;
        if (update.TryGetProperty("callback_query", out _)) return 0;
        if (update.TryGetProperty("message", out var message) && (IgnoreGroupMessage(message) || (Text(message, "text") ?? Text(message, "caption") ?? "").StartsWith("/add_news", StringComparison.Ordinal))) return 0;
        return 1;
    }
    private static string? Text(JsonElement element, string field) => element.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
