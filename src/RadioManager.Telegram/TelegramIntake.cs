using System.Text.Json;
using RadioManager.Backend;

namespace RadioManager.Telegram;

internal sealed class TelegramIntake(TelegramSettings settings, TelegramApi api, TopicService topics, Action<string>? diagnostic = null,
    Func<IReadOnlyDictionary<long, string>>? currentUsers = null, ITeamAccessStore? teamAccess = null)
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
        foreach (var item in await inbox.Pending(stop))
        {
            try
            {
                using var doc = JsonDocument.Parse(item.Json);
                await inbox.EnsureOwned(stop);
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
    internal async Task<(string Outcome, string? User, Guid? Topic)> Handle(JsonElement update, CancellationToken stop)
    {
        if (update.ValueKind != JsonValueKind.Object) return ("unsupported-update", null, null);
        var legacy = new TelegramRouting(settings, access, Save);
        if (update.TryGetProperty("callback_query", out var callback))
            return Text(callback, "data")?.StartsWith("cl:", StringComparison.Ordinal) == true
                ? await legacy.Callback(callback, stop) : await new TelegramReviewCallbacks(settings, api, access, diagnostic).Handle(callback, stop);
        if (!update.TryGetProperty("message", out var message) || !TelegramAccess.TrySender(message, out var identity)) return ("unauthorized-or-unsupported", null, null);
        if (!TrySource(message, out _, out var chatId, out var messageId)) return ("unsupported-update", null, null);
        if (TelegramMessageEligibility.IgnoreGroupMessage(message, settings.BotId, username!)) return ("ignored-group-message", null, null);
        var user = await access.UserAsync(identity, stop);
        if (user is null) return ("unauthorized-or-unsupported", null, null);
        if (await legacy.Replay(chatId, messageId, identity, user, stop) is { } recorded) return recorded;
        return await Save(update, identity, user, false, null, stop);
    }

    private async Task<(string Outcome, string? User, Guid? Topic)> Save(JsonElement update, long identity, string user, bool legacy, Guid? expectedTopic, CancellationToken stop)
    {
        var message = update.GetProperty("message");
        if (!TrySource(message, out var chat, out var chatId, out var messageId)) return ("unsupported-update", user, null);
        if (TelegramMessageEligibility.IgnoreGroupMessage(message, settings.BotId, username!)) return ("ignored-group-message", null, null);
        var sender = message.GetProperty("from");
        var text = Text(message, "text") ?? Text(message, "caption") ?? "";
        var end = 0; while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        var command = text[..end];
        var explicitNews = command == "/add_news" || username is not null && command.Equals("/add_news@" + username, StringComparison.OrdinalIgnoreCase);
        var hasImage = message.TryGetProperty("photo", out _);
        var hasVoice = message.TryGetProperty("voice", out _);
        if (!explicitNews && text.Length == 0 && !hasImage && !hasVoice) return ("unsupported-input", user, null);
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
        var origin = new TopicService.TelegramOrigin(settings.BotId, chatId, messageId, identity, user)
        { Addressing = TelegramMessageEligibility.HeadlineAddressing(message, settings.BotId, username, original) };
        try
        {
            var existing = await topics.FindTelegramSubmissionAsync(origin, stop);
            if (expectedTopic is not null && existing != expectedTopic) return ("routing-unauthorized", user, null);
            if (existing is not null)
                return await access.IsCurrentAsync(identity, user, stop) ? ("persisted", user, existing) : ("routing-unauthorized", user, null);
            var media = new TelegramMedia(settings, api);
            if (hasImage || hasVoice)
                files = (legacy ? await media.Originals(update, origin, stop) : null) ?? await media.Download(message, explicitNews, stop);
            if (!await access.IsCurrentAsync(identity, user, stop)) return ("routing-unauthorized", user, null);
            var result = await topics.CreateAsync(new(original, null, "", source, origin.SourceUniqueId, files), origin, !legacy, stop);
            return ("persisted", user, result.Topic.Id);
        }
        catch (TopicService.TelegramOriginConflictException)
        { return ("routing-unauthorized", user, null); }
        finally { foreach (var file in files) await file.Content.DisposeAsync(); }
    }
    private static bool TrySource(JsonElement message, out JsonElement chat, out long chatId, out long messageId)
    {
        chatId = messageId = 0;
        return message.TryGetProperty("chat", out chat) && Text(chat, "type") is ("private" or "group" or "supergroup") &&
            Number(chat, "id", out chatId) && chatId != 0 && Number(message, "message_id", out messageId) && messageId > 0;
    }
    internal static string? Text(JsonElement element, string field) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    internal static bool Number(JsonElement element, string field, out long number)
    {
        number = 0;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out number);
    }
}
