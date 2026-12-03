using System.Text.Json;
using RadioManager.Backend;

namespace RadioManager.Telegram;

internal sealed class TelegramReviewCallbacks(TelegramSettings settings, TelegramApi api,
    TelegramAccess access, Action<string>? diagnostic)
{
    internal async Task<(string Outcome, string? User, Guid? Topic)> Handle(JsonElement callback, CancellationToken stop)
    {
        if (callback.ValueKind != JsonValueKind.Object) return ("review-invalid", null, null);
        string? user = null;
        var result = new TelegramReviewResult("invalid");
        var query = Text(callback, "id");
        var data = Text(callback, "data");
        var hasSender = TelegramAccess.TrySender(callback, out var sender);
        long chat = 0, message = 0;
        if (query is { Length: > 0 and <= 128 } && !query.Any(char.IsControl) &&
            data is { Length: 37 } && data.StartsWith("rv:", StringComparison.Ordinal) && data[35] == ':' && data[36] is 'a' or 'r' &&
            !callback.TryGetProperty("game_short_name", out _) && hasSender &&
            callback.TryGetProperty("message", out var report) && report.ValueKind == JsonValueKind.Object && !callback.TryGetProperty("inline_message_id", out _) &&
            report.TryGetProperty("from", out var author) && Number(author, "id", out var bot) && Is(author, "is_bot", JsonValueKind.True) &&
            Number(report, "message_id", out message) && report.TryGetProperty("chat", out var target) && Number(target, "id", out chat))
        {
            result = await new TelegramReviewService(settings.MySql, settings.BotId).DecideAsync(
                new(settings.BotId, query, sender, bot, chat, message, data.Substring(3, 32), data[36] == 'a'),
                async (identity, ct) => user = await access.UserAsync(identity, ct), stop);
        }
        // Never let Telegram response/markup failures roll back or replay an editorial decision.
        // A non-success always uses an explicit alert, even if stale controls could not be removed.
        var feedback = result.Outcome switch
        {
            "accepted" => "Moved to Inbox.",
            "rejected" => "Moved to Duplicates.",
            "already-handled" => "This decision was already applied. Refresh the Topic for its current location.",
            "stale" => "Not applied: this Review report is out of date. Open the current Topic.",
            "title-required" => "Not applied: open the Topic and save a title before moving it to Inbox.",
            "choose-original" => "Not applied: open the Topic and choose the original in the console.",
            _ => "Not applied: invalid or unavailable Review controls. Open the current Topic."
        };
        if (hasSender && result.Outcome != "unauthorized" && query is { Length: > 0 and <= 128 } && !query.Any(char.IsControl))
            try
            {
                if (await access.UserAsync(sender, stop) is { } current && (user is null || current == user))
                    await api.Call("answerCallbackQuery", new { callback_query_id = query, text = feedback, show_alert = true, cache_time = 0 }, stop);
            }
            catch { diagnostic?.Invoke("callback-response-failed"); }
        if (result.ClearControls && user is not null)
            try
            {
                if (await access.IsCurrentAsync(sender, user, stop))
                    await api.Call("editMessageReplyMarkup", new { chat_id = chat, message_id = message, reply_markup = new { inline_keyboard = Array.Empty<object>() } }, stop);
            }
            catch { diagnostic?.Invoke("callback-controls-failed"); }
        return ("review-" + result.Outcome, user, result.TopicId);
    }
    private static string? Text(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    private static bool Number(JsonElement value, string name, out long number)
    { number = 0; return value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out number); }
    private static bool Is(JsonElement value, string name, JsonValueKind kind) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) && field.ValueKind == kind;
}
