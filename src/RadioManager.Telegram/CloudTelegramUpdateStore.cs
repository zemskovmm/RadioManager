using System.Text;
using System.Text.Json;
using RadioManager.Backend;
using RadioManager.Storage;

namespace RadioManager.Telegram;

public sealed record CloudTelegramUpdate(long BotId, long UpdateId, string Payload, string PayloadHash, DateTime AcceptedAtUtc)
{
    public string? Outcome { get; init; }
    public DateTime? RetryAtUtc { get; init; }
}

/// <summary>Admission-only store: no Telegram HTTP or inference clients and no provider credentials.</summary>
public sealed class CloudTelegramUpdateStore : ITelegramUpdateAcceptor
{
    private readonly AzureWorkspace workspace;
    private readonly long botId;
    private readonly string username;
    private readonly Func<IReadOnlyDictionary<long, string>> users;
    public CloudTelegramUpdateStore(AzureWorkspace workspace, long botId, string username, Func<IReadOnlyDictionary<long, string>> currentApproved)
    {
        if (botId <= 0 || string.IsNullOrWhiteSpace(username)) throw new ArgumentException("Configure verified Telegram identity.");
        this.workspace = workspace; this.botId = botId; this.username = username; users = currentApproved;
    }
    public CloudTelegramUpdateStore(AzureWorkspace workspace, long botId, string username, IReadOnlyDictionary<long, string> approved)
        : this(workspace, botId, username, () => approved) { }
    public async Task AcceptAsync(long botId, long updateId, string payload, CancellationToken ct = default)
    {
        if (botId != this.botId || updateId < 0 || updateId == long.MaxValue || Encoding.UTF8.GetByteCount(payload) > TelegramWebhookAcceptance.MaxBodyBytes)
            throw new ArgumentException("Invalid Telegram update envelope.");
        using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = TelegramWebhookAcceptance.MaxJsonDepth });
        var update = doc.RootElement;
        if (update.ValueKind != JsonValueKind.Object || update.EnumerateObject().Count(p => p.NameEquals("update_id")) != 1 ||
            !update.TryGetProperty("update_id", out var identity) || !identity.TryGetInt64(out var id) || id != updateId)
            throw new ArgumentException("Invalid Telegram update identity.");
        // Safe silent messages are not retained and do not start a paid worker. Worker repeats both gates.
        if (update.TryGetProperty("message", out var message))
        {
            if (!Authorized(message, users()) || TelegramMessageEligibility.IgnoreGroupMessage(message, botId, username)) return;
        }
        else if (update.TryGetProperty("callback_query", out var callback))
        {
            if (!Authorized(callback, users())) return;
        }
        else return;
        var key = UpdateKey(botId, updateId);
        var hash = CloudTelegramRecords.Hash(payload);
        await workspace.MutateAsync(async (tx, token) =>
        {
            // First accepted exact envelope is authoritative. Repeat transport identities never replace it,
            // even if a caller changes bytes. Its digest is retained alongside the original durable payload.
            if (await tx.GetAsync<CloudTelegramUpdate>(key, token) is not null) return true;
            var row = new CloudTelegramUpdate(botId, updateId, payload, hash, tx.UtcNow);
            tx.Set(key, row);
            CloudTelegramRecovery.SignalUpdate(tx, key, row);
            return true;
        }, ct);
    }
    internal static string UpdateKey(long bot, long id) => "telegram-update:" + bot + ":" + id.ToString("D20");
    internal static bool Authorized(JsonElement message, IReadOnlyDictionary<long, string> users)
        => message.ValueKind == JsonValueKind.Object && !message.TryGetProperty("sender_chat", out _) && message.TryGetProperty("from", out var from) &&
            from.ValueKind == JsonValueKind.Object && from.TryGetProperty("is_bot", out var bot) && bot.ValueKind == JsonValueKind.False &&
            from.TryGetProperty("id", out var identity) && identity.TryGetInt64(out var id) && users.TryGetValue(id, out var user) && !string.IsNullOrWhiteSpace(user);
}
