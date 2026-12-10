using System.Text.Json.Serialization;
using RadioManager.Storage;

namespace RadioManager.Backend;

public sealed record CloudTopicRecord(Guid Id, string OriginalContent, string? Title, string FinalContent, string Source,
    string? SourceUniqueId, long Revision, IReadOnlyList<AttachmentInfo> Attachments)
{
    // Read the short-lived inline WIP shape; never emit a field the predecessor rejects.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    public DateTime? NewsDateUtc { get; init; }
}
internal sealed record CloudNewsDate(Guid TopicId, DateTime NewsDateUtc)
{
    internal const string Prefix = "news-date:";
    internal static string Key(Guid id) => Prefix + id.ToString("D");
    internal bool IsValid => TopicId != Guid.Empty && NewsDateUtc.Kind == DateTimeKind.Utc && NewsDateUtc != default;
}
// Presentation-only: never write this record from an editorial save, move or preparation attempt.
internal sealed record CloudTopicMarker(Guid TopicId, [property: JsonRequired] TopicMarker Marker)
{
    internal const string Prefix = "topic-marker:";
    internal static string Key(Guid id) => Prefix + id.ToString("D");
    internal bool IsValid => TopicId != Guid.Empty && Enum.IsDefined(Marker);
}
// Presence means the presenter requested a demo. Ordinary Topic writes never replace this row.
internal sealed record CloudDemoFlag(Guid TopicId)
{
    internal const string Prefix = "topic-demo:";
    internal static string Key(Guid id) => Prefix + id.ToString("D");
}
public sealed record CloudLocationRecord(Guid TopicId, SystemFolder? Folder, Guid? EpisodeId, long? EpisodeOrder);
internal sealed record CloudInboxPosition(Guid TopicId, long Position);
public sealed record CloudEpisodeRecord(Guid Id, DateOnly? BroadcastDate, string? Theme, bool Aired, long Revision);
public sealed record CloudCurrentRecord(long Generation, Guid? EpisodeId);
public sealed record CloudSourceRecord(string SourceUniqueId, Guid TopicId);
internal sealed record CloudPictureInput(Guid TopicId, string Text)
{
    internal const string Prefix = "picture-input:";
    internal static string Key(Guid id) => Prefix + id.ToString("D");
    internal bool IsValid => TopicId != Guid.Empty && !string.IsNullOrWhiteSpace(Text);
}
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
        var marker = await snapshot.GetAsync<CloudTopicMarker>(CloudTopicMarker.Key(id), ct);
        if (marker is not null && (marker.TopicId != id || !marker.IsValid)) throw new InvalidDataException("Invalid committed Topic marker.");
        var demo = await snapshot.GetAsync<CloudDemoFlag>(CloudDemoFlag.Key(id), ct);
        if (demo is not null && (demo.TopicId == Guid.Empty || demo.TopicId != id)) throw new InvalidDataException("Invalid committed demo flag.");
        var telegram = topic.SourceUniqueId?.StartsWith("telegram:", StringComparison.Ordinal) == true;
        var directPhoto = telegram && topic.Attachments.Any(a => PreparationInput.IsTelegramPhoto(a.Kind, a.MediaType, a.FileName)) &&
            await snapshot.GetAsync<SubmissionAddressing>(SubmissionAddressing.Key(id), ct) is { NoPhotoFilenameAppended: true };
        // A WIP Telegram inline date may be worker or migration time. Resolve it from the message even outside Inbox.
        var storedDate = topic.NewsDateUtc is null ? await snapshot.GetAsync<CloudNewsDate>(CloudNewsDate.Key(id), ct) : null;
        var byline = telegram ? await InboxOrder.TelegramSubmissionAsync(snapshot, topic, ct) : default;
        var date = storedDate?.NewsDateUtc ?? (telegram ? byline.Date : topic.NewsDateUtc);
        return new(topic.Id, topic.OriginalContent, topic.Title, topic.FinalContent, topic.Source, topic.SourceUniqueId,
            topic.Revision, new(location.Folder, location.EpisodeId, location.EpisodeOrder), topic.Attachments)
            { Marker = marker?.Marker, NoPhotoFilenameAppended = directPhoto, NewsDateUtc = date, SenderUsername = byline.Username, NeedsDemo = demo is not null,
                RichSubmission = byline.RichText };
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
        if (topic.NewsDateUtc is DateTime date)
        {
            var row = new CloudNewsDate(topic.Id, date);
            if (!row.IsValid) throw new InvalidDataException("Invalid Topic news date.");
            tx.SetIfAbsent(CloudNewsDate.Key(topic.Id), row);
        }
        tx.Set(TopicKey(topic.Id), new CloudTopicRecord(topic.Id, topic.OriginalContent, topic.Title, topic.FinalContent,
            topic.Source, topic.SourceUniqueId, topic.Revision, topic.Attachments));
        tx.Set(LocationKey(topic.Id), new CloudLocationRecord(topic.Id, topic.Location.Folder, topic.Location.EpisodeId, topic.Location.EpisodeOrder));
    }
    public static void Signal(WorkspaceTransaction tx, string kind, string id, DateTime? due = null)
        => tx.Set("signal:" + kind + ":" + id, new CloudWorkSignal(kind, id, due ?? tx.UtcNow));
}
