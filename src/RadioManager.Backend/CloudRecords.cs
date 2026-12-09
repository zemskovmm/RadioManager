using RadioManager.Storage;

namespace RadioManager.Backend;

public sealed record CloudTopicRecord(Guid Id, string OriginalContent, string? Title, string FinalContent, string Source,
    string? SourceUniqueId, long Revision, IReadOnlyList<AttachmentInfo> Attachments)
{
    public DateTime? NewsDateUtc { get; init; }
}
public sealed record CloudLocationRecord(Guid TopicId, SystemFolder? Folder, Guid? EpisodeId, long? EpisodeOrder);
internal sealed record CloudInboxPosition(Guid TopicId, long Position);
public sealed record CloudEpisodeRecord(Guid Id, DateOnly? BroadcastDate, string? Theme, bool Aired, long Revision);
public sealed record CloudCurrentRecord(long Generation, Guid? EpisodeId);
public sealed record CloudSourceRecord(string SourceUniqueId, Guid TopicId);
public sealed record CloudCompletionRecord(Guid AttemptId, Guid TopicId, string? SourceUniqueId, string? Title,
    SystemFolder FinalFolder, DateTime CreatedAtUtc, string? ReviewToken, long TopicRevision);
public sealed record CloudWorkSignal(string Kind, string Id, DateTime DueAtUtc);

// Shared persisted schemas and snapshot readers for the Azure workspace.
public static class CloudRecords
{
    public static string TopicKey(Guid id) => "topic:" + id.ToString("D");
    public static string LocationKey(Guid id) => "location:" + id.ToString("D");
    internal const string InboxPositionPrefix = "inbox-position:";
    internal static string InboxPositionKey(Guid id) => InboxPositionPrefix + id.ToString("D");
    public static string EpisodeKey(Guid id) => "episode:" + id.ToString("D");
    public static string ProcessingKey(Guid id) => "processing:" + id.ToString("D");
    public static string CompletionKey(Guid id) => "completion:" + id.ToString("D");
    public static Task<CloudCurrentRecord> CurrentAsync(WorkspaceSnapshot snapshot, CancellationToken ct = default)
        => CurrentCore(snapshot, ct);
    private static async Task<CloudCurrentRecord> CurrentCore(WorkspaceSnapshot snapshot, CancellationToken ct)
        => await snapshot.GetAsync<CloudCurrentRecord>("current", ct) ?? new(1, null);
    public static async Task<Topic?> TopicAsync(WorkspaceSnapshot snapshot, Guid id, CancellationToken ct = default)
    {
        var topic = await snapshot.GetAsync<CloudTopicRecord>(TopicKey(id), ct);
        if (topic is null) return null;
        var location = await snapshot.GetAsync<CloudLocationRecord>(LocationKey(id), ct) ?? throw new InvalidDataException("Committed topic location is missing.");
        var directPhoto = topic.SourceUniqueId?.StartsWith("telegram:", StringComparison.Ordinal) == true &&
            topic.Attachments.Any(a => PreparationInput.IsTelegramPhoto(a.Kind, a.MediaType, a.FileName)) &&
            await snapshot.GetAsync<SubmissionAddressing>(SubmissionAddressing.Key(id), ct) is { NoPhotoFilenameAppended: true };
        return new(topic.Id, topic.OriginalContent, topic.Title, topic.FinalContent, topic.Source, topic.SourceUniqueId,
            topic.Revision, new(location.Folder, location.EpisodeId, location.EpisodeOrder), topic.Attachments)
            { NoPhotoFilenameAppended = directPhoto, NewsDateUtc = topic.NewsDateUtc ??
                (location.Folder == SystemFolder.Inbox ? await InboxOrder.TelegramDateAsync(snapshot, topic, ct) : null) };
    }
    public static async Task<Episode?> EpisodeAsync(WorkspaceSnapshot snapshot, Guid id, CancellationToken ct = default)
    {
        var episode = await snapshot.GetAsync<CloudEpisodeRecord>(EpisodeKey(id), ct);
        if (episode is null) return null;
        var current = await CurrentAsync(snapshot, ct);
        return new(episode.Id, episode.BroadcastDate, episode.Theme, episode.Aired, episode.Revision, current.EpisodeId == id);
    }
    public static void SetTopic(WorkspaceTransaction tx, Topic topic)
    {
        tx.Set(TopicKey(topic.Id), new CloudTopicRecord(topic.Id, topic.OriginalContent, topic.Title, topic.FinalContent,
            topic.Source, topic.SourceUniqueId, topic.Revision, topic.Attachments) { NewsDateUtc = topic.NewsDateUtc });
        tx.Set(LocationKey(topic.Id), new CloudLocationRecord(topic.Id, topic.Location.Folder, topic.Location.EpisodeId, topic.Location.EpisodeOrder));
    }
    public static void Signal(WorkspaceTransaction tx, string kind, string id, DateTime? due = null)
        => tx.Set("signal:" + kind + ":" + id, new CloudWorkSignal(kind, id, due ?? tx.UtcNow));
}
