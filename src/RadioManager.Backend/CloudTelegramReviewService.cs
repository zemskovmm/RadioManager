using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RadioManager.Storage;

namespace RadioManager.Backend;

// Shared delivery/origin schemas deliberately live below the Telegram transport (no project cycle).
public sealed record CloudTelegramOrigin(string SourceUniqueId, long BotId, long ChatId, long MessageId, long SenderId, string InternalUser);
public sealed record CloudTelegramDelivery(string Id, long BotId, string Kind, long ChatId, long SenderId, string InternalUser,
    string Text, string? Token, DateTime CreatedAtUtc)
{
    public string State { get; init; } = "Pending";
    public string? Owner { get; init; }
    public DateTime? LeaseUntilUtc { get; init; }
    public DateTime? RetryAtUtc { get; init; }
    public long? ResponseMessageId { get; init; }
    public long? ResponseChatId { get; init; }
    public string? Diagnostic { get; init; }
}
public static class CloudTelegramRecords
{
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static string OriginKey(string source) => "telegram-origin:" + Hash(source);
    public static string DeliveryKey(long bot, string id) => "telegram-send:" + bot + ":" + id;
}

public static class CloudTelegramIntakeCommit
{
    // Already verified Blob originals are supplied by the worker; all coupled publication stays in Backend.
    public static Task<Topic> CommitAsync(AzureWorkspace workspace, string original, string attribution, string sourceId,
        IReadOnlyList<AttachmentInfo> originals, CloudTelegramOrigin origin,
        Func<WorkspaceTransaction, CancellationToken, Task> authorize,
        Func<WorkspaceTransaction, Topic, CancellationToken, Task> finish, CancellationToken ct = default)
        => workspace.MutateAsync(async (tx, token) =>
        {
            await authorize(tx, token);
            var originKey = CloudTelegramRecords.OriginKey(sourceId);
            var retainedOrigin = await tx.GetAsync<CloudTelegramOrigin>(originKey, token);
            if (retainedOrigin is not null && retainedOrigin != origin) throw new InvalidDataException("Conflicting Telegram source origin.");
            tx.Set(originKey, origin); // committed before preparation can discover the new Topic
            var key = "source:" + CloudTelegramRecords.Hash(sourceId);
            var previous = await tx.GetAsync<CloudSourceRecord>(key, token);
            Topic topic;
            if (previous is not null)
            {
                if (previous.SourceUniqueId != sourceId) throw new InvalidDataException("Conflicting delivery identity.");
                topic = await CloudRecords.TopicAsync(tx, previous.TopicId, token) ?? throw new InvalidDataException("Duplicate Topic missing.");
            }
            else
            {
                topic = new(Guid.NewGuid(), original, null, "", attribution, sourceId, 1,
                    new(SystemFolder.RawInput, null, null), originals.OrderBy(a => a.Id.ToString("D"), StringComparer.Ordinal).ToArray());
                CloudRecords.SetTopic(tx, topic); tx.Set(key, new CloudSourceRecord(sourceId, topic.Id));
                CloudRecords.Signal(tx, "prepare", topic.Id.ToString("D"));
            }
            await finish(tx, topic, token); return topic;
        }, ct);
}

public sealed class CloudTelegramReviewService(AzureWorkspace workspace, long botId) : ITelegramReviewService
{
    private sealed record Receipt(string Hash, string Outcome, Guid? TopicId);
    public Task<TelegramReviewResult> DecideAsync(TelegramReviewAction action, Func<long, string?> currentUser, CancellationToken ct = default)
        => DecideAsync(action, (id, _) => Task.FromResult(currentUser(id)), ct);

    public async Task<TelegramReviewResult> DecideAsync(TelegramReviewAction action, Func<long, CancellationToken, Task<string?>> currentUser, CancellationToken ct = default)
    {
        if (action.BotId != botId || action.MessageBotId != botId || action.SenderId <= 0 || action.ChatId == 0 || action.MessageId <= 0 ||
            string.IsNullOrEmpty(action.QueryId) || action.QueryId.Length > 128 || action.QueryId.Any(char.IsControl) ||
            action.Token.Length != 32 || action.Token.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            return new("invalid");
        var key = "telegram-review:" + botId + ":" + CloudTelegramRecords.Hash(action.QueryId);
        // History grows independently of the short writer lease. Resolve a candidate from one
        // immutable snapshot, then revalidate only its exact current dependencies under the lease.
        var snapshot = await workspace.ReadAsync(ct);
        CloudCompletionRecord? observed = null;
        if (!string.IsNullOrWhiteSpace(await currentUser(action.SenderId, ct)) && await snapshot.GetAsync<Receipt>(key, ct) is null)
            observed = (await snapshot.ListAsync<CloudCompletionRecord>("completion:", ct))
                .SingleOrDefault(c => c.ReviewToken == action.Token && c.FinalFolder == SystemFolder.Review && c.SourceUniqueId is not null);
        return await workspace.MutateAsync(async (tx, token) =>
        {
            var user = await currentUser(action.SenderId, token);
            var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            { action.SenderId, User = user, action.MessageBotId, action.ChatId, action.MessageId, action.Token, action.Accept })));
            var previous = await tx.GetAsync<Receipt>(key, token);
            if (string.IsNullOrWhiteSpace(user))
            {
                if (previous is null) tx.Set(key, new Receipt(hash, "unauthorized", null));
                return new TelegramReviewResult("unauthorized");
            }
            if (previous is not null)
                return previous.Hash != hash ? new("invalid") : new(previous.Outcome is "accepted" or "rejected" ? "already-handled" : previous.Outcome,
                    previous.TopicId, previous.Outcome is "accepted" or "rejected" or "stale");
            CloudCompletionRecord? context = null;
            if (observed is not null && await tx.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(observed.AttemptId), token) is { } completion
                && completion == observed)
            {
                var origin = await tx.GetAsync<CloudTelegramOrigin>(CloudTelegramRecords.OriginKey(completion.SourceUniqueId!), token);
                var delivery = await tx.GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(botId, completion.AttemptId.ToString("D")), token);
                if (origin is { } && origin.SourceUniqueId == completion.SourceUniqueId && origin.BotId == botId && origin.ChatId == action.ChatId &&
                    delivery is { State: "Sent" } && delivery.BotId == botId && delivery.ResponseChatId == action.ChatId && delivery.ResponseMessageId == action.MessageId)
                { context = completion; }
            }
            var outcome = "invalid";
            if (context is not null)
            {
                var topic = await CloudRecords.TopicAsync(tx, context.TopicId, token);
                if (topic is null || topic.Location.Folder != SystemFolder.Review || topic.Revision != context.TopicRevision) outcome = "stale";
                else
                {
                    await CloudCompositionService.ApplyMovementAsync(tx, topic, action.Accept ? SystemFolder.Inbox : SystemFolder.Duplicates, null, token);
                    outcome = action.Accept ? "accepted" : "rejected";
                }
            }
            tx.Set(key, new Receipt(hash, outcome, context?.TopicId));
            return new TelegramReviewResult(outcome, context?.TopicId, context is not null);
        }, ct);
    }
}
