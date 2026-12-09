using System.Text.RegularExpressions;

namespace RadioManager.Backend;

public enum SystemFolder { RawInput, AiProcessing, Inbox, Review, Duplicates, ParsingErrors, Rejected }
public enum TopicMarker { Red, Orange, Yellow, Green, Blue, Indigo, Violet }
public static class SystemFolderLabels
{
    public static string DisplayName(this SystemFolder folder) => folder switch
    {
        SystemFolder.RawInput => "Raw Input", SystemFolder.AiProcessing => "Processing",
        SystemFolder.ParsingErrors => "Parsing Errors", _ => folder.ToString()
    };
}
public enum AttachmentKind { OriginalVoice, OriginalImage, Attachment }
public sealed record TopicLocation(SystemFolder? Folder, Guid? EpisodeId, long? EpisodeOrder);
public sealed record AttachmentInfo(Guid Id, string FileName, string MediaType, AttachmentKind Kind, long ByteLength, string Sha256);
public sealed record Topic(Guid Id, string OriginalContent, string? Title, string FinalContent, string Source,
    string? SourceUniqueId, long Revision, TopicLocation Location, IReadOnlyList<AttachmentInfo> Attachments)
{
    public DateTime? NewsDateUtc { get; init; }
    public TopicMarker? Marker { get; init; }
    // Workspace card projection of the retained sender's display fields, not the editorial Source.
    public string? SenderDisplayName
    {
        get;
        init
        {
            // Even a display field can contain an address or identifier. Never extract a name from such a value.
            var name = value?.Trim();
            const string word = @"\p{L}[\p{L}\p{M}]*";
            const string initial = @"\p{L}\p{M}*";
            // Inside a name, dotted initials and St. require a following space. A final dotted initial requires a preceding space.
            const string spacedPrefix = $@"(?:{word}|(?:{initial}|St)\.) ";
            field = name is { Length: > 0 and <= 80 } && !Guid.TryParse(name, out _) &&
                !Regex.IsMatch(name, @"\b(telegram|sender|chat|message|internal user|forwarded context|id)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
                Regex.IsMatch(name, $@"\A(?:{word}['’-]|{spacedPrefix})*(?:{word}|{spacedPrefix}{initial}\.)\z", RegexOptions.NonBacktracking) ? name : null;
        }
    }
    // Read from the immutable intake receipt, not an editable field or part of the stored Topic record.
    internal bool NoPhotoFilenameAppended { get; init; }
}
// Streams are caller-owned; file names are display metadata only, never paths.
public sealed record IncomingAttachment(string FileName, string MediaType, AttachmentKind Kind, Stream Content);
public sealed record CreateTopic(string OriginalContent, string? Title, string FinalContent, string Source,
    string? SourceUniqueId = null, IReadOnlyList<IncomingAttachment>? Attachments = null);
public sealed record IntakeResult(Topic Topic, bool Created);
public sealed record EditTopic(long ExpectedRevision, string OriginalContent, string? Title, string FinalContent);
public sealed class EditorialConflictException() : Exception("The topic changed. Reload before saving.");
public sealed class TitleRequiredException() : Exception("A title is required in Inbox and the current episode.");
public sealed class EditingProhibitedException() : Exception("Topics in Processing cannot be edited.");

internal static class EditorialTitle
{
    public static void Validate(string? title, SystemFolder? folder, bool isCurrentEpisode)
    {
        if ((folder == SystemFolder.Inbox || isCurrentEpisode) && string.IsNullOrWhiteSpace(title))
            throw new TitleRequiredException();
    }
}
