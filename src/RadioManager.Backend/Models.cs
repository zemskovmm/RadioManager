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
    public bool NeedsDemo { get; init; }
    // Only the submitting person's verified handle can supply a story byline.
    public string? SenderUsername
    {
        get;
        init => field = value is { Length: > 0 and <= 32 } && Regex.IsMatch(value, @"\A[A-Za-z][A-Za-z0-9_]*\z",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking) ? value : null;
    }
    public string? SenderLabel => SenderUsername is { } handle ? "@" + handle : null;
    // Read from the immutable intake receipt, not an editable field or part of the stored Topic record.
    internal bool NoPhotoFilenameAppended { get; init; }
    private readonly string? richOriginal;
    internal TelegramRichText? RichSubmission
    {
        get => richOriginal == OriginalContent ? field : null;
        init { field = value; richOriginal = value is null ? null : OriginalContent; }
    }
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
