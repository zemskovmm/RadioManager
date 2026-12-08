namespace RadioManager.Backend;

// Closed diagnostic vocabulary: no raw provider text, credentials, URLs or source text can be persisted here.
public enum ProcessingStage { Waiting, Acquired, Extracting, Preparing, SimilarityReview, Retrying, Completed, Failed, Cancelled, NeedsTitle, AwaitingText }
public enum ProcessingError { SourceUnavailable, TranscriptionUnavailable, ModelUnavailable, InvalidResult, SemanticCheckIncomplete, UnexpectedFailure, ImageUnderstandingUnavailable, InputTooLarge, ImageMissing, ImageUnsupported, ImageInvalid, ImageUnusable, VoiceMissing, VoiceUnsupported, VoiceInvalid, VoiceDecodeLimit, TranscriptionRejected }
public enum PreparationDisposition { Inbox, Review, Duplicates }
internal enum Regeneration { None, TextOnly, TextAndTitle }
public sealed record ProcessingAttempt(Guid TopicId, Guid AttemptId);
public sealed record ProcessingDiagnostics(Guid TopicId, Guid? AttemptId, long AttemptNumber, DateTime? LeaseUntilUtc,
    DateTime? RetryAtUtc, long FailureCount, ProcessingStage Stage, ProcessingError? Error, DateTime UpdatedAtUtc);
public sealed record PreparationResult(string FinalContent, string? GeneratedTitle, PreparationDisposition Disposition, bool PublicHeadline = false,
    IReadOnlyList<Guid>? DuplicateTargetIds = null)
{
    public void Deconstruct(out string finalContent, out string? generatedTitle, out PreparationDisposition disposition, out bool publicHeadline)
        => (finalContent, generatedTitle, disposition, publicHeadline) = (FinalContent, GeneratedTitle, Disposition, PublicHeadline);

    internal string? ResolveTitle(string? savedTitle) => !string.IsNullOrWhiteSpace(savedTitle) ? savedTitle
        : !string.IsNullOrWhiteSpace(GeneratedTitle) ? GeneratedTitle : null;
}
public sealed class ProcessingOwnershipException() : Exception("The processing attempt is expired, cancelled or no longer current.");
