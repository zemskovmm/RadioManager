using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using MySqlConnector;

namespace RadioManager.Backend;

public sealed record TelegramReviewAction(long BotId, string QueryId, long SenderId, long MessageBotId,
    long ChatId, long MessageId, string Token, bool Accept);
public sealed record TelegramReviewResult(string Outcome, Guid? TopicId = null, bool ClearControls = false);

// Telegram supplies transport identity; authorization and all editorial validation happen here,
// under the same durable writer gate and revision contract used by Web edits/movements.
public sealed class TelegramReviewService(string connectionString, long botId) : ITelegramReviewService
{
    public Task<TelegramReviewResult> DecideAsync(TelegramReviewAction action,
        Func<long, string?> currentUser, CancellationToken ct = default)
        => DecideAsync(action, (id, _) => Task.FromResult(currentUser(id)), ct);

    public async Task<TelegramReviewResult> DecideAsync(TelegramReviewAction action,
        Func<long, CancellationToken, Task<string?>> currentUser, CancellationToken ct = default)
    {
        if (action.BotId != botId || action.MessageBotId != botId || action.SenderId <= 0 || action.ChatId == 0 || action.MessageId <= 0 ||
            string.IsNullOrEmpty(action.QueryId) || action.QueryId.Length > 128 || action.QueryId.Any(char.IsControl) ||
            action.Token.Length != 32 || action.Token.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            return new("invalid");
        await using var c = new MySqlConnection(connectionString); await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await EpisodeService.LockCurrent(c, tx, ct);
        var user = await currentUser(action.SenderId, ct); // Re-read at the mutation boundary.
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        { action.SenderId, User = user, action.MessageBotId, action.ChatId, action.MessageId, action.Token, action.Accept })));
        MySqlCommand Command(string sql, params (string Name, object? Value)[] values)
        {
            var cmd = new MySqlCommand(sql, c, tx);
            foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            return cmd;
        }
        if (string.IsNullOrWhiteSpace(user))
        {
            // Remember a denied click too: later re-approval cannot turn its replay into a new decision.
            await using var denied = Command("INSERT IGNORE INTO TelegramReviewActions (BotId,QueryId,RequestHash,Outcome) VALUES (@bot,@query,@hash,'unauthorized')",
                ("bot", botId), ("query", action.QueryId), ("hash", hash));
            await denied.ExecuteNonQueryAsync(ct); await tx.CommitAsync(ct);
            return new("unauthorized");
        }
        await using (var previous = Command("SELECT RequestHash,Outcome,TopicId FROM TelegramReviewActions WHERE BotId=@bot AND QueryId=@query", ("bot", botId), ("query", action.QueryId)))
        await using (var reader = await previous.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                if (reader.GetString(0) != hash) return new("invalid");
                var outcome = reader.GetString(1);
                return new(outcome is "accepted" or "rejected" ? "already-handled" : outcome,
                    reader.IsDBNull(2) ? null : reader.GetGuid(2), outcome is "accepted" or "rejected" or "stale");
            }
        }
        Guid? topicId = null; long? revision = null;
        // Token is a random server-owned capability selector, never a client-provided Topic/revision.
        // Only a confirmed, locally recorded send binds a report message to its processing snapshot.
        await using (var context = Command("SELECT e.TopicId,r.TopicRevision FROM TelegramReviewContexts r JOIN ProcessingCompletions e ON e.AttemptId=r.AttemptId JOIN TelegramCompletionDelivery d ON d.AttemptId=e.AttemptId JOIN TelegramOrigins o ON o.SourceUniqueId=e.SourceUniqueId WHERE r.CallbackToken=@token AND e.FinalFolder='Review' AND d.State='Sent' AND d.BotId=@bot AND o.BotId=@bot AND o.ChatId=@chat AND d.ResponseChatId=@chat AND d.ResponseMessageId=@message",
            ("token", action.Token), ("bot", botId), ("chat", action.ChatId), ("message", action.MessageId)))
        await using (var reader = await context.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) { topicId = reader.GetGuid(0); revision = reader.GetInt64(1); }
        var outcomeResult = "invalid";
        if (topicId is { } id)
        {
            await CompositionService.LockLocation(c, tx, id, ct);
            var topic = (await TopicService.ReadTopic(c, tx, id, ct))!;
            if (topic.Location.Folder != SystemFolder.Review || topic.Revision != revision) outcomeResult = "stale";
            else if (action.Accept && string.IsNullOrWhiteSpace(topic.Title)) outcomeResult = "title-required";
            else try
            {
                await CompositionService.ApplyMovement(c, tx, topic, action.Accept ? SystemFolder.Inbox : SystemFolder.Duplicates, null, ct);
                outcomeResult = action.Accept ? "accepted" : "rejected";
            }
            catch (DuplicateTargetRequiredException) { outcomeResult = "choose-original"; }
        }
        // Editorial mutation and receipt are one commit. Lost commit responses/restarts cannot apply it twice.
        await using (var receipt = Command("INSERT INTO TelegramReviewActions (BotId,QueryId,RequestHash,Outcome,TopicId) VALUES (@bot,@query,@hash,@outcome,@topic)",
            ("bot", botId), ("query", action.QueryId), ("hash", hash), ("outcome", outcomeResult), ("topic", topicId?.ToString())))
            await receipt.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return new(outcomeResult, topicId, outcomeResult is "accepted" or "rejected" or "stale");
    }
}
