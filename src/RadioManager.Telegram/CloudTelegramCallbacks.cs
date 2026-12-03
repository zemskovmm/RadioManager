using System.Text.Json;
using RadioManager.Backend;

namespace RadioManager.Telegram;

public sealed record CloudTelegramClarificationReceipt(string PayloadHash, string Outcome, string? SourceKey = null);
public sealed partial class CloudTelegramRuntime
{
    private async Task<string?> CallbackAsync(JsonElement callback, CancellationToken ct)
    {
        if (callback.ValueKind != JsonValueKind.Object) return "review-invalid";
        return (Text(callback, "data") ?? "").StartsWith("cl:", StringComparison.Ordinal)
            ? "clarification-retired" : await ReviewCallbackAsync(callback, ct);
    }
    private bool ValidCallback(JsonElement callback, string prefix, out long sender, out long chat, out long message, out string? query, out string? data)
    {
        sender = chat = message = 0; query = Text(callback, "id"); data = Text(callback, "data");
        return query is { Length: > 0 and <= 128 } && !query.Any(char.IsControl) &&
            data is { Length: 37 } && data.StartsWith(prefix, StringComparison.Ordinal) && data[35] == ':' && data[36] is 'a' or 'r' &&
            !callback.TryGetProperty("inline_message_id", out _) && !callback.TryGetProperty("game_short_name", out _) &&
            TelegramAccess.TrySender(callback, out sender) &&
            callback.TryGetProperty("message", out var report) && report.ValueKind == JsonValueKind.Object && report.TryGetProperty("from", out var author) &&
            Number(author, "id", out var bot) && bot == BotId && Is(author, "is_bot", JsonValueKind.True) && Number(report, "message_id", out message) &&
            report.TryGetProperty("chat", out var target) && Number(target, "id", out chat);
    }
    private async Task<string> ReviewCallbackAsync(JsonElement callback, CancellationToken ct)
    {
        var valid = ValidCallback(callback, "rv:", out var sender, out var chat, out var message, out var query, out var data);
        var result = new TelegramReviewResult("invalid");
        string? user = null;
        if (valid)
            result = await new CloudTelegramReviewService(workspace, BotId).DecideAsync(new(BotId, query!, sender, BotId, chat, message, data!.Substring(3, 32), data[36] == 'a'),
                async (identity, token) => user = await access.UserAsync(identity, token), ct);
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
        if (result.Outcome != "unauthorized" && query is { Length: > 0 and <= 128 } && !query.Any(char.IsControl) && TelegramAccess.TrySender(callback, out var actor))
            await CallbackFeedbackAsync(actor, user, query, feedback, ct);
        if (result.ClearControls && user is not null)
            try
            {
                if (await access.IsCurrentAsync(sender, user, ct))
                    await api.Call("editMessageReplyMarkup", new { chat_id = chat, message_id = message, reply_markup = new { inline_keyboard = Array.Empty<object>() } }, ct);
            }
            catch { }
        return "review-" + result.Outcome;
    }
    private async Task CallbackFeedbackAsync(long sender, string? user, string query, string feedback, CancellationToken ct)
    {
        try
        {
            if (await access.UserAsync(sender, ct) is { } current && (user is null || current == user))
                await api.Call("answerCallbackQuery", new { callback_query_id = query, text = feedback, show_alert = true, cache_time = 0 }, ct);
        }
        catch { }
    }
}
