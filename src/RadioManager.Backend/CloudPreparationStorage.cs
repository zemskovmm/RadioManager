using RadioManager.Storage;

namespace RadioManager.Backend;

public sealed partial class CloudProcessingService
{
    private sealed record IntermediateRecord(string DependencyHash, string ResultJson, Guid AttemptId, DateTime UpdatedAtUtc);
    private sealed record DiagnosticRecord(Guid AttemptId, PreparationStep Step, PreparationDiagnosticCode Code,
        bool SemanticCoverageComplete, HybridSearchDiagnostics? Retrieval, DateTime UpdatedAtUtc);
    private sealed record DiagnosticAttempt(Guid AttemptId);

    public Task<string?> ReadIntermediateAsync(ProcessingAttempt attempt, PreparationStep step, string dependencyHash, CancellationToken ct = default)
    {
        ValidateStep(step);
        return Owned<string?>(attempt, async (tx, _, _, token) =>
        {
            var intermediate = await tx.GetAsync<IntermediateRecord>(IntermediateKey(attempt.TopicId, step), token);
            // Match exactly; neither an unrelated dependency nor the previous worker's authority is revived.
            return intermediate?.DependencyHash == dependencyHash ? intermediate.ResultJson : null;
        }, ct);
    }

    public Task SaveIntermediateAsync(ProcessingAttempt attempt, PreparationStep step, string dependencyHash, string validatedJson, CancellationToken ct = default)
    {
        ValidateStep(step);
        if (step == PreparationStep.TitleRecovery) throw new ArgumentOutOfRangeException(nameof(step)); // Reserved for atomic hold publication.
        ArgumentNullException.ThrowIfNull(dependencyHash);
        ArgumentNullException.ThrowIfNull(validatedJson);
        if (dependencyHash.Length != 64 || !dependencyHash.All(Uri.IsHexDigit) || validatedJson.Length is 0 or > 131072)
            throw new ArgumentException("Invalid intermediate envelope.");
        return Owned(attempt, (tx, _, _, _) =>
        {
            tx.Set(IntermediateKey(attempt.TopicId, step), new IntermediateRecord(dependencyHash, validatedJson, attempt.AttemptId, tx.UtcNow));
            return Task.FromResult(true);
        }, ct);
    }

    public Task RecordPreparationDiagnosticAsync(ProcessingAttempt attempt, PreparationStep step, PreparationDiagnosticCode code, CancellationToken ct = default)
    {
        ValidateStep(step);
        if (!Enum.IsDefined(code)) throw new ArgumentOutOfRangeException(nameof(code));
        return Owned(attempt, async (tx, _, _, token) =>
        {
            var key = DiagnosticKey(attempt, step);
            var previous = await tx.GetAsync<DiagnosticRecord>(key, token);
            tx.Set(key, new DiagnosticRecord(attempt.AttemptId, step, code, false,
                step == PreparationStep.Similarity ? previous?.Retrieval : null, tx.UtcNow));
            tx.Set(LatestDiagnosticKey(attempt.TopicId), new DiagnosticAttempt(attempt.AttemptId));
            return true;
        }, ct);
    }

    public Task RecordRetrievalDiagnosticAsync(ProcessingAttempt attempt, HybridSearchDiagnostics diagnostic, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        if (diagnostic.SemanticCoverageComplete || diagnostic.SemanticAvailability is not ("NotConfigured" or "QueryTooLong" or "EmptyQuery" or "IndexNotReady"
                or "GenerationChanged" or "AvailableCoverageUnproven" or "AvailableWithRejectedEvidence" or "TimedOut" or "UnavailableOrIncompatible")
            || diagnostic.RejectedPoints is < 0 or > 100)
            throw new ArgumentException("Invalid bounded retrieval diagnostic.");
        return Owned(attempt, (tx, _, _, _) =>
        {
            // Coverage is caller-supplied display text on the public record, not part of the persisted vocabulary.
            var bounded = new HybridSearchDiagnostics(diagnostic.SemanticAvailability, false, diagnostic.CandidatesBounded,
                diagnostic.QueryTruncated, diagnostic.RejectedPoints);
            tx.Set(DiagnosticKey(attempt, PreparationStep.Similarity), new DiagnosticRecord(attempt.AttemptId, PreparationStep.Similarity,
                PreparationDiagnosticCode.SemanticCheckIncomplete, false, bounded, tx.UtcNow));
            tx.Set(LatestDiagnosticKey(attempt.TopicId), new DiagnosticAttempt(attempt.AttemptId));
            return Task.FromResult(true);
        }, ct);
    }

    // Diagnostic views intentionally remain available after completion or cancellation; they never grant write authority.
    public async Task<IReadOnlyList<PreparationDiagnostic>> GetPreparationDiagnosticsAsync(ProcessingAttempt attempt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        var snapshot = await workspace.ReadAsync(ct);
        var records = await snapshot.ListAsync<DiagnosticRecord>(DiagnosticPrefix(attempt), ct);
        return ProjectDiagnostics(records);
    }

    public async Task<IReadOnlyList<PreparationDiagnostic>> GetLatestPreparationDiagnosticsAsync(Guid topicId, CancellationToken ct = default)
    {
        var snapshot = await workspace.ReadAsync(ct);
        // Commit order is authoritative; HTTP Date granularity is not an ordering clock across transactions.
        var latest = await snapshot.GetAsync<DiagnosticAttempt>(LatestDiagnosticKey(topicId), ct);
        if (latest is null) return [];
        return ProjectDiagnostics(await snapshot.ListAsync<DiagnosticRecord>(DiagnosticPrefix(new(topicId, latest.AttemptId)), ct));
    }

    private static IReadOnlyList<PreparationDiagnostic> ProjectDiagnostics(IEnumerable<DiagnosticRecord> records)
        => records.Where(x => Enum.IsDefined(x.Step) && Enum.IsDefined(x.Code))
            .OrderBy(x => x.Step.ToString(), StringComparer.Ordinal).Take(PreparationDiagnostic.StageLimit)
            .Select(x => new PreparationDiagnostic(x.Step, x.Code, x.SemanticCoverageComplete, x.Step == PreparationStep.Similarity ? x.Retrieval : null)).ToArray();
    internal static void ClearHeadlineAndEditorialCache(WorkspaceTransaction tx, Guid topicId)
    {
        tx.Delete(IntermediateKey(topicId, PreparationStep.Headline));
        tx.Delete(IntermediateKey(topicId, PreparationStep.Editorial));
    }
    private static string IntermediateKey(Guid topicId, PreparationStep step) => "preparation-stage:" + topicId.ToString("D") + ":" + step;
    private static string LatestDiagnosticKey(Guid topicId) => "preparation-latest:" + topicId.ToString("D");
    private static string DiagnosticPrefix(ProcessingAttempt attempt) => "preparation-diagnostic:" + attempt.TopicId.ToString("D") + ":" + attempt.AttemptId.ToString("D") + ":";
    private static string DiagnosticKey(ProcessingAttempt attempt, PreparationStep step) => DiagnosticPrefix(attempt) + step;
    private static void ValidateStep(PreparationStep step) { if (!Enum.IsDefined(step)) throw new ArgumentOutOfRangeException(nameof(step)); }
}
