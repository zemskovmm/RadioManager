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
    public string? SourceUniqueId { get; init; }
    public Guid? ReadyAttemptId { get; init; }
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
    public static string AcceptedId(long bot, long chat, long message) => "accepted~" + Hash(FormattableString.Invariant($"telegram-source:{bot}:{chat}:{message}"));
    public static string DeliveryKey(long bot, string id) => "telegram-send:" + bot + ":" + id;
    internal static bool IsValidOrigin(CloudTelegramOrigin origin) => origin.BotId > 0 && origin.ChatId != 0 &&
        origin.MessageId > 0 && origin.SenderId > 0 && !string.IsNullOrWhiteSpace(origin.InternalUser) &&
        origin.SourceUniqueId == FormattableString.Invariant($"telegram:{origin.ChatId}:{origin.MessageId}");

    // A receipt or wake is not proof that the source submitted this Topic. Read all links from one commit.
    public static async Task<CloudTelegramOrigin?> BoundOriginAsync(WorkspaceSnapshot snapshot, string source, Guid? expectedTopic, CancellationToken ct)
    {
        var origin = await snapshot.GetAsync<CloudTelegramOrigin>(OriginKey(source), ct);
        if (origin is null || origin.SourceUniqueId != source || !IsValidOrigin(origin)) return null;
        var index = await snapshot.GetAsync<CloudSourceRecord>(CloudBackup.SourceKey(source), ct);
        if (index is null || index.SourceUniqueId != source || index.TopicId == Guid.Empty || expectedTopic is Guid id && index.TopicId != id) return null;
        var topic = await snapshot.GetAsync<CloudTopicRecord>(CloudRecords.TopicKey(index.TopicId), ct);
        return topic is not null && topic.Id == index.TopicId && topic.SourceUniqueId == source ? origin : null;
    }

    public static bool MatchesOrigin(CloudTelegramDelivery row, CloudTelegramOrigin origin)
        => row.BotId == origin.BotId && row.ChatId == origin.ChatId &&
            row.SenderId == origin.SenderId && row.InternalUser == origin.InternalUser;
}

public static class CloudTelegramIntakeCommit
{
    // Already verified Blob originals are supplied by the worker; all coupled publication stays in Backend.
    public static Task<Topic> CommitAsync(AzureWorkspace workspace, string original, string attribution, string sourceId,
        IReadOnlyList<AttachmentInfo> originals, CloudTelegramOrigin origin,
        Func<WorkspaceTransaction, CancellationToken, Task> authorize,
        Func<WorkspaceTransaction, Topic, CancellationToken, Task> finish, CancellationToken ct = default)
        => CommitAsync(workspace, original, attribution, sourceId, originals, origin, authorize,
            (tx, topic, _, token) => finish(tx, topic, token), ct);

    public static Task<Topic> CommitAsync(AzureWorkspace workspace, string original, string attribution, string sourceId,
        IReadOnlyList<AttachmentInfo> originals, CloudTelegramOrigin origin,
        Func<WorkspaceTransaction, CancellationToken, Task> authorize,
        Func<WorkspaceTransaction, Topic, bool, CancellationToken, Task> finish, CancellationToken ct = default)
        => workspace.MutateAsync(async (tx, token) =>
        {
            await authorize(tx, token);
            if (origin.SourceUniqueId != sourceId || !CloudTelegramRecords.IsValidOrigin(origin)) throw new InvalidDataException("Conflicting Telegram source identity.");
            var originKey = CloudTelegramRecords.OriginKey(sourceId);
            var retainedOrigin = await tx.GetAsync<CloudTelegramOrigin>(originKey, token);
            if (retainedOrigin is not null && retainedOrigin != origin) throw new InvalidDataException("Conflicting Telegram source origin.");
            var key = CloudBackup.SourceKey(sourceId);
            var previous = await tx.GetAsync<CloudSourceRecord>(key, token);
            Topic topic;
            if (previous is not null)
            {
                if (previous.SourceUniqueId != sourceId || retainedOrigin is null) throw new InvalidDataException("Conflicting delivery identity.");
                topic = await CloudRecords.TopicAsync(tx, previous.TopicId, token) ?? throw new InvalidDataException("Duplicate Topic missing.");
                if (topic.Id != previous.TopicId || topic.SourceUniqueId != sourceId) throw new InvalidDataException("Conflicting Telegram Topic.");
            }
            else
            {
                if (retainedOrigin is null) tx.Set(originKey, origin);
                topic = new(Guid.NewGuid(), original, null, "", attribution, sourceId, 1,
                    new(SystemFolder.RawInput, null, null), originals.OrderBy(a => a.Id.ToString("D"), StringComparer.Ordinal).ToArray());
                CloudRecords.SetTopic(tx, topic); tx.Set(key, new CloudSourceRecord(sourceId, topic.Id));
                CloudRecords.Signal(tx, "prepare", topic.Id.ToString("D"));
            }
            await finish(tx, topic, previous is null, token); return topic;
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
                    delivery is { Kind: "completion", State: "Sent" } && delivery.Id == completion.AttemptId.ToString("D") && delivery.Token == action.Token &&
                    delivery.BotId == botId && delivery.ChatId == action.ChatId && delivery.ResponseChatId == action.ChatId && delivery.ResponseMessageId == action.MessageId)
                { context = completion; }
            }
            var outcome = "invalid";
            if (context is not null)
            {
                var topic = await CloudRecords.TopicAsync(tx, context.TopicId, token);
                if (topic is null || topic.Location.Folder != SystemFolder.Review || topic.Revision != context.TopicRevision) outcome = "stale";
                else if (action.Accept && string.IsNullOrWhiteSpace(topic.Title)) outcome = "title-required";
                else try
                {
                    await CloudCompositionService.ApplyMovementAsync(tx, topic, action.Accept ? SystemFolder.Inbox : SystemFolder.Duplicates, null, token);
                    outcome = action.Accept ? "accepted" : "rejected";
                }
                catch (DuplicateTargetRequiredException) { outcome = "choose-original"; }
            }
            tx.Set(key, new Receipt(hash, outcome, context?.TopicId));
            return new TelegramReviewResult(outcome, context?.TopicId, outcome is "accepted" or "rejected" or "stale");
        }, ct);
    }
}
