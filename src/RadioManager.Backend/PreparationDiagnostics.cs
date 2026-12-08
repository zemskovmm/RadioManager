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
