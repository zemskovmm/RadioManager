using System.Text.Json;
using RadioManager.Backend;
using RadioManager.Storage;

namespace RadioManager.Telegram;

public sealed record CloudTelegramClarificationReceipt(string PayloadHash, string Outcome, string? SourceKey = null);
public sealed partial class CloudTelegramRuntime
{
    private async Task<string?> CallbackAsync(JsonElement callback, CancellationToken ct)
    {
        if (callback.ValueKind != JsonValueKind.Object) return "review-invalid";
        return (Text(callback, "data") ?? "").StartsWith("cl:", StringComparison.Ordinal)
            ? await ClarificationCallbackAsync(callback, ct) : await ReviewCallbackAsync(callback, ct);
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
    private async Task<string?> ClarificationCallbackAsync(JsonElement callback, CancellationToken ct)
    {
        var valid = ValidCallback(callback, "cl:", out var sender, out var chat, out var message, out var query, out var data);
        var validQuery = query is { Length: > 0 and <= 128 } && !query.Any(char.IsControl);
        var hash = CloudTelegramRecords.Hash(callback.GetRawText());
        var receiptKey = "telegram-clarification:" + BotId + ":" + CloudTelegramRecords.Hash(query ?? "");
        var pinned = await workspace.ReadAsync(ct);
        var sourceKey = valid ? (await pinned.ListAsync<CloudTelegramSource>(SourcePrefix, ct))
            .SingleOrDefault(s => s.ChatId == chat && s.Token == data!.Substring(3, 32))?.Key : null;
        string? user = null;
        var result = await workspace.MutateAsync(async (tx, token) =>
        {
            user = null;
            var previous = validQuery ? await tx.GetAsync<CloudTelegramClarificationReceipt>(receiptKey, token) : null;
            if (previous is not null)
            {
                if (previous.PayloadHash != hash) return new CloudTelegramClarificationReceipt(hash, "invalid");
                if (previous.Outcome != "confirmed-pending") return previous with { Outcome = "already-handled" };
            }
            var outcome = "invalid"; CloudTelegramSource? source = null;
            if (valid)
            {
                source = sourceKey is null ? null : await tx.GetAsync<CloudTelegramSource>(sourceKey, token);
                if (source is not null && source.ChatId == chat && source.Token == data!.Substring(3, 32))
                {
                    var delivery = await tx.GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(BotId, SourceDeliveryId(source, "clarification")), token);
                    if (source.SenderId != sender || (user = await access.UserAsync(sender, token)) != source.InternalUser) outcome = "unauthorized";
                    else if (delivery is not { State: "Sent" } || delivery.ResponseMessageId != message || delivery.ResponseChatId != chat || source.Route != "ambiguous" || source.CreatedAtUtc.AddHours(24) <= tx.UtcNowLowerBound) outcome = "stale";
                    else if (source.Decision == "declined" || source.TopicId is not null || source.State is "Denied" or "Uncertain" ||
                        source.State == "Done" && source.Outcome != "clarification-pending") outcome = "already-handled";
                    else if (source.State == "Working" && source.LeaseUntilUtc > tx.UtcNowLowerBound)
                        return new CloudTelegramClarificationReceipt(hash, "source-busy", source.Key);
                    else
                    {
                        var decision = source.Decision ?? (data![36] == 'a' ? "confirmed" : "declined");
                        outcome = decision == "confirmed" ? "confirmed-pending" : "declined";
                        source = source with { Decision = decision, State = decision == "confirmed" ? "Pending" : "Done",
                            Outcome = decision == "declined" ? "clarification-declined" : null,
                            Owner = null, LeaseUntilUtc = null, RetryAtUtc = null };
                        tx.Set(source.Key, source); CloudTelegramRecovery.SignalSource(tx, source);
                        if (decision == "declined" && await tx.GetAsync<CloudTelegramMediaRecord>(MediaKey(source), token) is { } mediaRow)
                            tx.Set(MediaKey(source), mediaRow with { Available = false });
                    }
                }
            }
            var receipt = new CloudTelegramClarificationReceipt(hash, outcome, source?.Key);
            if (validQuery) tx.Set(receiptKey, receipt); return receipt;
        }, ct);
        if (result.Outcome == "source-busy") return null;
        var outcomeResult = result.Outcome;
        if (result.Outcome == "confirmed-pending" && result.SourceKey is not null)
        {
            var snapshot = await workspace.ReadAsync(ct); var row = await snapshot.GetAsync<CloudTelegramSource>(result.SourceKey, ct);
            if (row is null) outcomeResult = "invalid";
            else
            {
                using var doc = JsonDocument.Parse(row.Payload);
                var owned = await ClaimSourceAsync(doc.RootElement, row.ChatId, row.MessageId, row.SenderId, row.InternalUser, ct);
                if (owned is null) return null;
                var processed = owned.State == "Working" ? await ProcessSourceAsync(owned, ct) : owned.Outcome;
                outcomeResult = processed == "persisted" ? "confirmed" : processed ?? "invalid";
            }
            await workspace.MutateAsync(async (tx, token) =>
            {
                var previous = await tx.GetAsync<CloudTelegramClarificationReceipt>(receiptKey, token);
                if (previous?.PayloadHash == hash && previous.Outcome == "confirmed-pending") tx.Set(receiptKey, previous with { Outcome = outcomeResult });
                return true;
            }, ct);
        }
        if (validQuery && outcomeResult != "unauthorized" && TelegramAccess.TrySender(callback, out var actor))
            await CallbackFeedbackAsync(actor, user, query!, outcomeResult == "confirmed" ? "News saved in Raw Input." : outcomeResult == "declined" ? "Not saved as news." : "Not applied: " + outcomeResult + ".", ct);
        return "clarification-" + outcomeResult;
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
