namespace RadioManager.Backend;

public enum SystemFolder { RawInput, AiProcessing, Inbox, Review, Duplicates, ParsingErrors }
public enum AttachmentKind { OriginalVoice, OriginalImage, Attachment }
public sealed record TopicLocation(SystemFolder? Folder, Guid? EpisodeId, long? EpisodeOrder);
public sealed record AttachmentInfo(Guid Id, string FileName, string MediaType, AttachmentKind Kind, long ByteLength, string Sha256);
public sealed record Topic(Guid Id, string OriginalContent, string? Title, string FinalContent, string Source,
    string? SourceUniqueId, long Revision, TopicLocation Location, IReadOnlyList<AttachmentInfo> Attachments);
// Streams are caller-owned; file names are display metadata only, never paths.
public sealed record IncomingAttachment(string FileName, string MediaType, AttachmentKind Kind, Stream Content);
public sealed record CreateTopic(string OriginalContent, string? Title, string FinalContent, string Source,
    string? SourceUniqueId = null, IReadOnlyList<IncomingAttachment>? Attachments = null);
public sealed record IntakeResult(Topic Topic, bool Created);
public sealed record EditTopic(long ExpectedRevision, string OriginalContent, string? Title, string FinalContent);
public sealed class EditorialConflictException() : Exception("The topic changed. Reload before saving.");
public sealed class EditingProhibitedException() : Exception("Topics in AI Processing cannot be edited.");
