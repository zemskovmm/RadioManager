using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySqlConnector;

namespace RadioManager.Telegram;

// Admission for the retired routing protocol. Never classify, answer, prompt or accept a new clarification decision.
internal sealed class TelegramRouting(TelegramSettings settings, TelegramAccess access,
    Func<JsonElement, long, string, bool, Guid?, CancellationToken, Task<(string Outcome, string? User, Guid? Topic)>> create)
{
    internal async Task<(string Outcome, string? User, Guid? Topic)?> Replay(long chat, long message, long sender, string user, CancellationToken ct)
    {
        var row = await Read("r.ChatId=@chat AND r.MessageId=@message", ct, ("chat", chat), ("message", message));
        return row is null ? null : await Recover(row, chat, sender, user, ct);
    }

    internal async Task<(string Outcome, string? User, Guid? Topic)> Callback(JsonElement callback, CancellationToken ct)
    {
        var data = TelegramIntake.Text(callback, "data");
        var query = TelegramIntake.Text(callback, "id");
        var retired = ("clarification-retired", (string?)null, (Guid?)null);
        // Only a byte-identical retry of the action that already committed confirmation may resume it.
        if (query is not { Length: > 0 and <= 128 } || query.Any(char.IsControl) || data is not { Length: 37 } || data[35..] != ":a" ||
            callback.TryGetProperty("inline_message_id", out _) || callback.TryGetProperty("game_short_name", out _) ||
            !TelegramAccess.TrySender(callback, out var sender) || !callback.TryGetProperty("message", out var report) || report.ValueKind != JsonValueKind.Object ||
            !report.TryGetProperty("from", out var author) || !TelegramIntake.Number(author, "id", out var bot) || bot != settings.BotId ||
            !author.TryGetProperty("is_bot", out var isBot) || isBot.ValueKind != JsonValueKind.True ||
            !TelegramIntake.Number(report, "message_id", out var response) || response <= 0 ||
            !report.TryGetProperty("chat", out var target) || !TelegramIntake.Number(target, "id", out var chat) || chat == 0)
            return retired;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(callback.GetRawText())));
        var row = await Read("""
            r.ChatId=@chat AND r.Token=@token AND r.Route='ambiguous' AND r.Decision='confirmed'
            AND r.ResponseMessageId=@response AND r.ResponseChatId=@chat AND r.Delivery='Sent'
            AND EXISTS (SELECT 1 FROM TelegramClarificationActions a WHERE a.BotId=r.BotId
                AND a.CallbackId=@query AND a.PayloadHash=@hash AND a.Outcome='confirmed-pending')
            """, ct, ("chat", chat), ("token", data.Substring(3, 32)), ("response", response), ("query", query), ("hash", hash));
        if (row is null || await access.UserAsync(sender, ct) is not { } user) return retired;
        return await Recover(row, chat, sender, user, ct);
    }

    private async Task<(string Outcome, string? User, Guid? Topic)> Recover(Row row, long chat, long sender, string user, CancellationToken ct)
    {
        if (row.Sender != sender || row.User != user || !await access.IsCurrentAsync(sender, user, ct))
            return ("routing-unauthorized", user, null);
        if (row.HasQuery || row.Route == "query") return ("query-retired", user, null);
        if (row.Decision == "declined") return ("clarification-declined", user, null);
        var explicitNews = row.Route == "news" && row.Decision is null;
        var confirmed = row.Route == "ambiguous" && row.Decision == "confirmed" && row.Delivery == "Sent" && row.Response > 0 && row.ResponseChat == chat;
        if (!explicitNews && !confirmed) return ("clarification-retired", user, null);

        // Use the original immutable payload (including its update ID) so any retained media hash still binds.
        using var stored = JsonDocument.Parse(row.Payload);
        var original = stored.RootElement;
        if (original.ValueKind != JsonValueKind.Object || !original.TryGetProperty("message", out var message) ||
            !TelegramAccess.TrySender(message, out var originalSender) || originalSender != sender ||
            !TelegramIntake.Number(message, "message_id", out var originalId) || originalId != row.Message ||
            !message.TryGetProperty("chat", out var target) || !TelegramIntake.Number(target, "id", out var originalChat) || originalChat != chat)
            return ("routing-unauthorized", user, null);
        var result = await create(original, sender, user, true, row.Topic, ct);
        if (result.Topic is { } id && row.Topic is null)
        {
            await using var connection = new MySqlConnection(settings.MySql); await connection.OpenAsync(ct);
            await using var save = new MySqlCommand("UPDATE TelegramRouting SET TopicId=@topic WHERE BotId=@bot AND ChatId=@chat AND MessageId=@message AND TopicId IS NULL", connection);
            save.Parameters.AddWithValue("bot", settings.BotId); save.Parameters.AddWithValue("chat", chat);
            save.Parameters.AddWithValue("message", row.Message); save.Parameters.AddWithValue("topic", id.ToString());
            await save.ExecuteNonQueryAsync(ct);
        }
        return result;
    }

    private sealed record Row(long Message, long Sender, string User, string Payload, string? Route, string? Decision,
        Guid? Topic, string Delivery, long? Response, long? ResponseChat, bool HasQuery);

    private async Task<Row?> Read(string binding, CancellationToken ct, params (string Name, object Value)[] values)
    {
        await using var connection = new MySqlConnection(settings.MySql); await connection.OpenAsync(ct);
        await using var read = new MySqlCommand("""
            SELECT r.MessageId,r.SenderId,r.InternalUser,r.Payload,r.Route,r.Decision,r.TopicId,r.Delivery,r.ResponseMessageId,r.ResponseChatId,
                   EXISTS (SELECT 1 FROM TelegramQueries q WHERE q.BotId=r.BotId AND q.ChatId=r.ChatId AND q.MessageId=r.MessageId)
              FROM TelegramRouting r WHERE r.BotId=@bot AND
            """ + " " + binding, connection);
        read.Parameters.AddWithValue("bot", settings.BotId);
        foreach (var (name, value) in values) read.Parameters.AddWithValue(name, value);
        await using var r = await read.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3),
            r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetGuid(6),
            r.GetString(7), r.IsDBNull(8) ? null : r.GetInt64(8), r.IsDBNull(9) ? null : r.GetInt64(9), r.GetBoolean(10)) : null;
    }
}
