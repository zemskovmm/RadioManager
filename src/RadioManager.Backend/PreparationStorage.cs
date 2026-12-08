using MySqlConnector;

namespace RadioManager.Backend;

public enum PreparationStep { Sources, Extraction, Headline, Editorial, Similarity, Fidelity, Images, Transcription, TitleRecovery }
public enum PreparationDiagnosticCode
{
    Validated, Reused, FetchIncomplete, SemanticCheckIncomplete, InvalidResult, ModelUnavailable, InterventionRequired,
    MalformedModelOutput, UnsupportedTitle, UnsupportedArticle, EvidenceMismatch, ModelInputTooLarge,
    RecoveredSourceHeading, RecoveredSourceClaim, RecoveredReviewedTitle, RecoveredPublisherTitle, PreservedHumanTitle,
    NoTitleEvidence, NoSafeTitle, UnsafeSubmissionAddress
}
public sealed record PreparationDiagnostic(PreparationStep Step, PreparationDiagnosticCode Code, bool SemanticCoverageComplete, HybridSearchDiagnostics? Retrieval = null)
{
    internal static readonly int StageLimit = Enum.GetValues<PreparationStep>().Length;
    public string Description => Code switch
    {
        PreparationDiagnosticCode.Validated when Step == PreparationStep.Headline => "The title candidate passed preliminary checks, not independent review.",
        PreparationDiagnosticCode.Reused when Step == PreparationStep.Headline => "A previously checked title candidate was reused, pending independent review.",
        PreparationDiagnosticCode.Validated => "This stage completed its checks.",
        PreparationDiagnosticCode.Reused => "A matching saved result was reused.",
        PreparationDiagnosticCode.FetchIncomplete => "Some source material or research was unavailable or unusable.",
        PreparationDiagnosticCode.SemanticCheckIncomplete => "Similarity results did not establish complete coverage.",
        PreparationDiagnosticCode.InvalidResult => "This stage returned an unusable result; a more specific reason was not recorded.",
        PreparationDiagnosticCode.ModelUnavailable => "The model did not return a result within this stage's allowed attempts.",
        PreparationDiagnosticCode.InterventionRequired => "This stage could not proceed without attention.",
        PreparationDiagnosticCode.MalformedModelOutput => "The model response did not match the required format.",
        PreparationDiagnosticCode.UnsupportedTitle => "The evidence did not support the proposed title as written.",
        PreparationDiagnosticCode.UnsupportedArticle => "The evidence did not support the proposed summary as written.",
        PreparationDiagnosticCode.EvidenceMismatch => "The cited evidence did not match the source, candidate, or required coverage.",
        PreparationDiagnosticCode.ModelInputTooLarge => "The material exceeded this stage's input limit.",
        PreparationDiagnosticCode.RecoveredSourceHeading => "The sender's standalone heading was used without treating it as public corroboration.",
        PreparationDiagnosticCode.RecoveredSourceClaim => "An intact source claim was used without treating it as public corroboration.",
        PreparationDiagnosticCode.RecoveredReviewedTitle => "The independently supported title was kept even though the summary was replaced.",
        PreparationDiagnosticCode.RecoveredPublisherTitle => "The title was recovered from the readable publisher page.",
        PreparationDiagnosticCode.PreservedHumanTitle => "The title already saved on the story was kept.",
        PreparationDiagnosticCode.NoTitleEvidence => "There was no usable text or readable source from which to recover a title.",
        PreparationDiagnosticCode.NoSafeTitle => "The available material could not safely stand on its own as a title.",
        PreparationDiagnosticCode.UnsafeSubmissionAddress => "The submission's routing address could not safely be separated from the story text.",
        _ => "No more specific reason was recorded."
    };
}

public sealed partial class ProcessingService
{
    public async Task<string?> ReadIntermediateAsync(ProcessingAttempt attempt, PreparationStep step, string dependencyHash, CancellationToken ct = default)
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
    public Task SaveIntermediateAsync(ProcessingAttempt attempt, PreparationStep step, string dependencyHash, string validatedJson, CancellationToken ct = default)
    {
        ValidateStep(step);
        if (step == PreparationStep.TitleRecovery) throw new ArgumentOutOfRangeException(nameof(step)); // Reserved for atomic hold publication.
        if (dependencyHash.Length != 64 || !dependencyHash.All(Uri.IsHexDigit) || validatedJson.Length is 0 or > 131072) throw new ArgumentException("Invalid intermediate envelope.");
        return Owned(attempt, (c, tx, _) => WriteIntermediateAsync(c, tx, attempt, step, dependencyHash, validatedJson, ct), ct);
    }
    private static Task WriteIntermediateAsync(MySqlConnection c, MySqlTransaction tx, ProcessingAttempt attempt, PreparationStep step, string dependencyHash, string validatedJson, CancellationToken ct)
        => Execute(c, tx,
            "INSERT INTO PreparationStages (TopicId,Stage,DependencyHash,ResultJson,AttemptId,UpdatedAt) VALUES (@id,@stage,@hash,@json,@token,UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE DependencyHash=@hash,ResultJson=@json,AttemptId=@token,UpdatedAt=UTC_TIMESTAMP(6)", ct,
            ("id", attempt.TopicId.ToString()), ("stage", step.ToString()), ("hash", dependencyHash), ("json", validatedJson), ("token", attempt.AttemptId.ToString()));
    public Task RecordPreparationDiagnosticAsync(ProcessingAttempt attempt, PreparationStep step, PreparationDiagnosticCode code, CancellationToken ct = default)
    {
        ValidateStep(step);
        if (!Enum.IsDefined(code)) throw new ArgumentOutOfRangeException(nameof(code));
        return Owned(attempt, (c, tx, _) => Execute(c, tx,
            "INSERT INTO PreparationDiagnostics (TopicId,AttemptId,Stage,Code,SemanticCoverageComplete,UpdatedAt) VALUES (@id,@token,@stage,@code,FALSE,UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE Code=@code,UpdatedAt=UTC_TIMESTAMP(6)", ct,
            ("id", attempt.TopicId.ToString()), ("token", attempt.AttemptId.ToString()), ("stage", step.ToString()), ("code", code.ToString())), ct);
    }
    public Task RecordRetrievalDiagnosticAsync(ProcessingAttempt attempt, HybridSearchDiagnostics diagnostic, CancellationToken ct = default)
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
        await using var cmd = Command(c, null, DiagnosticColumns + "WHERE d.TopicId=@id AND d.AttemptId=@token ORDER BY d.Stage LIMIT @limit",
            ("id", attempt.TopicId.ToString()), ("token", attempt.AttemptId.ToString()), ("limit", PreparationDiagnostic.StageLimit));
        return await ReadDiagnosticsAsync(cmd, ct);
    }
    // Latest actual attempt only, bounded to the closed stages. No intermediate model text leaves storage.
    public async Task<IReadOnlyList<PreparationDiagnostic>> GetLatestPreparationDiagnosticsAsync(Guid topicId, CancellationToken ct = default)
    {
        await using var c = await Connect(ct);
        await using var cmd = Command(c, null, DiagnosticColumns + "WHERE d.TopicId=@id AND d.AttemptId=(SELECT AttemptId FROM PreparationDiagnostics WHERE TopicId=@id ORDER BY UpdatedAt DESC,AttemptId DESC LIMIT 1) ORDER BY d.Stage LIMIT @limit",
            ("id", topicId.ToString()), ("limit", PreparationDiagnostic.StageLimit));
        return await ReadDiagnosticsAsync(cmd, ct);
    }
    private const string DiagnosticColumns = "SELECT d.Stage,d.Code,d.SemanticCoverageComplete,r.Availability,r.CandidatesBounded,r.QueryTruncated,r.RejectedPoints FROM PreparationDiagnostics d LEFT JOIN PreparationRetrievalDiagnostics r ON r.TopicId=d.TopicId AND r.AttemptId=d.AttemptId AND d.Stage='Similarity' ";
    private static async Task<IReadOnlyList<PreparationDiagnostic>> ReadDiagnosticsAsync(MySqlCommand cmd, CancellationToken ct)
    {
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
