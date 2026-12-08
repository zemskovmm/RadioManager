using System.Text.Json;
using System.Text.Json.Serialization;

namespace RadioManager.Backend;

// The comparison decision is small and independent of the retained article. Only the publisher writes it.
internal sealed record PreparationFiling([property: JsonRequired] PreparationDisposition Disposition, Guid[] TargetIds)
{
    private static readonly JsonSerializerOptions Strict = new() { AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    internal static PreparationFiling From(Guid topicId, PreparationResult result) => new(result.Disposition,
        result.Disposition == PreparationDisposition.Inbox ? [] : DuplicateLinks.Normalize(topicId, result.DuplicateTargetIds));

    internal SystemFolder Folder(int existingTargets) => Disposition switch
    {
        PreparationDisposition.Inbox => SystemFolder.Inbox,
        PreparationDisposition.Duplicates when existingTargets > 0 => SystemFolder.Duplicates,
        _ => SystemFolder.Review
    };

    internal string Serialize() => JsonSerializer.Serialize(this);
    internal static string Dependency(ProcessingAttempt attempt, long holdRevision) => TextPreparationService.Hash(
        FormattableString.Invariant($"title-hold-v1:{attempt.TopicId:D}:{attempt.AttemptId:D}:{holdRevision}"));

    internal static (ProcessingAttempt Attempt, PreparationFiling Filing) Resume(Topic topic, Guid? writer, string? dependency, string? json)
    {
        if (writer is Guid id && id != Guid.Empty && json is { Length: > 0 and <= 4096 })
        {
            var attempt = new ProcessingAttempt(topic.Id, id);
            if (dependency == Dependency(attempt, topic.Revision))
            {
                try
                {
                    var filing = JsonSerializer.Deserialize<PreparationFiling>(json, Strict);
                    if (filing is { TargetIds: { Length: <= DuplicateLinks.MaximumTargets } } && Enum.IsDefined(filing.Disposition) &&
                        (filing.Disposition != PreparationDisposition.Inbox || filing.TargetIds.Length == 0) &&
                        filing.TargetIds.SequenceEqual(DuplicateLinks.Normalize(topic.Id, filing.TargetIds))) return (attempt, filing);
                }
                catch (JsonException) { /* Unusable evidence cannot authorize Inbox or Duplicates. */ }
            }
        }
        // Predecessor holds released their token without saving a filing. Use a fresh completion ID, not a guessed attempt.
        return (new(topic.Id, Guid.NewGuid()), new(PreparationDisposition.Review, []));
    }

    internal static void RequireHold(Topic topic, long expectedRevision, bool idleTitleHold)
    {
        if (!idleTitleHold || topic.Revision != expectedRevision || topic.Location.Folder != SystemFolder.AiProcessing ||
            !string.IsNullOrWhiteSpace(topic.Title) || string.IsNullOrWhiteSpace(topic.FinalContent)) throw new EditorialConflictException();
    }

    internal static void ValidateTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > 500 || title.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new ArgumentException("Enter a nonblank, single-line title of at most 500 characters.", nameof(title));
    }
}
