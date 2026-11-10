using MySqlConnector;

namespace RadioManager.Backend;

public enum PreparationStep { Sources, Extraction, Headline, Editorial, Similarity, Fidelity, Images, Transcription }
public enum PreparationDiagnosticCode { Validated, Reused, FetchIncomplete, SemanticCheckIncomplete, InvalidResult, ModelUnavailable, InterventionRequired }
public sealed record PreparationDiagnostic(PreparationStep Step, PreparationDiagnosticCode Code, bool SemanticCoverageComplete, HybridSearchDiagnostics? Retrieval = null);

public sealed partial class ProcessingService
{
    internal async Task<string?> ReadIntermediateAsync(ProcessingAttempt attempt, PreparationStep step, string dependencyHash, CancellationToken ct = default)
    {
        ValidateStep(step);
        string? result = null;
        await Owned(attempt, async (c, tx, _) =>
        {
            await using var cmd = Command(c, tx, "SELECT ResultJson FROM PreparationStages WHERE TopicId=@id AND Stage=@stage AND DependencyHash=@hash",
                ("id", attempt.TopicId.ToString()), ("stage", step.ToString()), ("hash", dependencyHash));
            result = await cmd.ExecuteScalarAsync(ct) as string;
        }, ct);
        return result;
    }
    internal Task SaveIntermediateAsync(ProcessingAttempt attempt, PreparationStep step, string dependencyHash, string validatedJson, CancellationToken ct = default)
    {
        ValidateStep(step);
        if (dependencyHash.Length != 64 || !dependencyHash.All(Uri.IsHexDigit) || validatedJson.Length is 0 or > 131072) throw new ArgumentException("Invalid intermediate envelope.");
        return Owned(attempt, (c, tx, _) => Execute(c, tx,
            "INSERT INTO PreparationStages (TopicId,Stage,DependencyHash,ResultJson,AttemptId,UpdatedAt) VALUES (@id,@stage,@hash,@json,@token,UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE DependencyHash=@hash,ResultJson=@json,AttemptId=@token,UpdatedAt=UTC_TIMESTAMP(6)", ct,
            ("id", attempt.TopicId.ToString()), ("stage", step.ToString()), ("hash", dependencyHash), ("json", validatedJson), ("token", attempt.AttemptId.ToString())), ct);
    }
    internal Task RecordPreparationDiagnosticAsync(ProcessingAttempt attempt, PreparationStep step, PreparationDiagnosticCode code, CancellationToken ct = default)
    {
        ValidateStep(step);
        if (!Enum.IsDefined(code)) throw new ArgumentOutOfRangeException(nameof(code));
        return Owned(attempt, (c, tx, _) => Execute(c, tx,
            "INSERT INTO PreparationDiagnostics (TopicId,AttemptId,Stage,Code,SemanticCoverageComplete,UpdatedAt) VALUES (@id,@token,@stage,@code,FALSE,UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE Code=@code,UpdatedAt=UTC_TIMESTAMP(6)", ct,
            ("id", attempt.TopicId.ToString()), ("token", attempt.AttemptId.ToString()), ("stage", step.ToString()), ("code", code.ToString())), ct);
    }
    internal Task RecordRetrievalDiagnosticAsync(ProcessingAttempt attempt, HybridSearchDiagnostics diagnostic, CancellationToken ct = default)
    {
        if (diagnostic.SemanticCoverageComplete || diagnostic.SemanticAvailability is not ("NotConfigured" or "QueryTooLong" or "EmptyQuery" or "IndexNotReady"
                or "GenerationChanged" or "AvailableCoverageUnproven" or "AvailableWithRejectedEvidence" or "TimedOut" or "UnavailableOrIncompatible") || diagnostic.RejectedPoints is < 0 or > 100)
            throw new ArgumentException("Invalid bounded retrieval diagnostic.");
        return Owned(attempt, async (c, tx, _) =>
        {
            await Execute(c, tx, "INSERT INTO PreparationRetrievalDiagnostics (TopicId,AttemptId,Availability,CandidatesBounded,QueryTruncated,RejectedPoints) VALUES (@id,@token,@availability,@bounded,@truncated,@rejected) ON DUPLICATE KEY UPDATE Availability=@availability,CandidatesBounded=@bounded,QueryTruncated=@truncated,RejectedPoints=@rejected", ct,
                ("id", attempt.TopicId.ToString()), ("token", attempt.AttemptId.ToString()), ("availability", diagnostic.SemanticAvailability),
                ("bounded", diagnostic.CandidatesBounded), ("truncated", diagnostic.QueryTruncated), ("rejected", diagnostic.RejectedPoints));
            await Execute(c, tx, "INSERT INTO PreparationDiagnostics (TopicId,AttemptId,Stage,Code,SemanticCoverageComplete,UpdatedAt) VALUES (@id,@token,'Similarity','SemanticCheckIncomplete',FALSE,UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE Code='SemanticCheckIncomplete',UpdatedAt=UTC_TIMESTAMP(6)", ct,
                ("id", attempt.TopicId.ToString()), ("token", attempt.AttemptId.ToString()));
        }, ct);
    }
    private static HybridSearchDiagnostics? Retrieval(MySqlDataReader r) => r.IsDBNull(3) ? null : new(r.GetString(3), false, r.GetBoolean(4), r.GetBoolean(5), r.GetInt32(6));
    public async Task<IReadOnlyList<PreparationDiagnostic>> GetPreparationDiagnosticsAsync(ProcessingAttempt attempt, CancellationToken ct = default)
    {
        await using var c = await Connect(ct);
        await using var cmd = Command(c, null, "SELECT d.Stage,d.Code,d.SemanticCoverageComplete,r.Availability,r.CandidatesBounded,r.QueryTruncated,r.RejectedPoints FROM PreparationDiagnostics d LEFT JOIN PreparationRetrievalDiagnostics r ON r.TopicId=d.TopicId AND r.AttemptId=d.AttemptId AND d.Stage='Similarity' WHERE d.TopicId=@id AND d.AttemptId=@token ORDER BY d.Stage",
            ("id", attempt.TopicId.ToString()), ("token", attempt.AttemptId.ToString()));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var result = new List<PreparationDiagnostic>();
        while (await r.ReadAsync(ct)) result.Add(new(Enum.Parse<PreparationStep>(r.GetString(0)), Enum.Parse<PreparationDiagnosticCode>(r.GetString(1)), r.GetBoolean(2), Retrieval(r)));
        return result;
    }
    // Latest actual attempt only, bounded to the eight closed stages. No intermediate model text leaves storage.
    public async Task<IReadOnlyList<PreparationDiagnostic>> GetLatestPreparationDiagnosticsAsync(Guid topicId, CancellationToken ct = default)
    {
        await using var c = await Connect(ct);
        await using var cmd = Command(c, null, "SELECT d.Stage,d.Code,d.SemanticCoverageComplete,r.Availability,r.CandidatesBounded,r.QueryTruncated,r.RejectedPoints FROM PreparationDiagnostics d LEFT JOIN PreparationRetrievalDiagnostics r ON r.TopicId=d.TopicId AND r.AttemptId=d.AttemptId AND d.Stage='Similarity' WHERE d.TopicId=@id AND d.AttemptId=(SELECT AttemptId FROM PreparationDiagnostics WHERE TopicId=@id ORDER BY UpdatedAt DESC,AttemptId DESC LIMIT 1) ORDER BY d.Stage LIMIT 8", ("id", topicId.ToString()));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var result = new List<PreparationDiagnostic>();
        while (await r.ReadAsync(ct))
            if (Enum.TryParse<PreparationStep>(r.GetString(0), out var step) && Enum.IsDefined(step)
                && Enum.TryParse<PreparationDiagnosticCode>(r.GetString(1), out var code) && Enum.IsDefined(code))
                result.Add(new(step, code, r.GetBoolean(2), Retrieval(r)));
        return result;
    }
    private static void ValidateStep(PreparationStep step) { if (!Enum.IsDefined(step)) throw new ArgumentOutOfRangeException(nameof(step)); }
}
