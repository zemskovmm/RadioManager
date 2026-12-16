namespace RadioManager.Backend;

// Shared domain contracts for Azure Storage consumers in local and cloud deployments.
public interface ITopicService
{
    Task<IntakeResult> CreateAsync(CreateTopic request, CancellationToken cancellationToken = default);
    Task<Topic> CreateInboxStoryAsync(Guid id, string title, string body, string? presenter, CancellationToken cancellationToken = default);
    Task<Topic?> GetAsync(Guid id, CancellationToken cancellationToken = default);
    Task<(Topic? Topic, SubmissionAddressing? Addressing)> GetForPreparationAsync(Guid topicId, CancellationToken ct = default);
    Task<Topic> SaveAsync(Guid id, EditTopic edit, CancellationToken cancellationToken = default);
    Task<Topic> SetMarkerAsync(Guid id, long expectedRevision, TopicMarker? marker, CancellationToken ct = default);
    Task<Topic> SetNeedsDemoAsync(Guid id, long expectedRevision, bool value, CancellationToken ct = default);
    Task<Stream> OpenAttachmentAsync(Guid topicId, Guid attachmentId, CancellationToken cancellationToken = default);
}

public interface IEpisodeService
{
    Task<CurrentEpisode> GetCurrentAsync(CancellationToken cancellationToken = default);
    Task<Episode?> GetAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Episode>> ListAsync(CancellationToken cancellationToken = default);
    Task<EpisodeCreation> CreateCurrentAsync(long expectedGeneration, CancellationToken cancellationToken = default);
    Task<Episode> SaveVirtualCurrentAsync(CurrentEpisode observed, DateOnly? date, string? theme, bool aired, CancellationToken cancellationToken = default);
    Task<Episode> SaveAsync(Guid id, EditEpisode edit, CancellationToken cancellationToken = default);
    Task<EpisodeAiring> AirCurrentAsync(CurrentEpisode observed, CancellationToken cancellationToken = default);
}

public interface ICompositionService
{
    Task<EpisodeContents> GetEpisodeAsync(Guid id, CancellationToken cancellationToken = default);
    Task<CurrentEpisodeContents> GetCurrentAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Topic>> GetFolderAsync(SystemFolder folder, CancellationToken cancellationToken = default);
    Task<FolderOverview> GetFolderOverviewAsync(SystemFolder? selectedFolder, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Topic>> GetDuplicateTargetsAsync(Guid topicId, CancellationToken ct = default);
    Task<Topic> FileDuplicateAsync(Guid id, long expectedRevision, SystemFolder folder, Guid targetId, long? expectedSourceEpisodeRevision = null, CancellationToken ct = default);
    Task ReorderInboxAsync(IReadOnlyList<Guid> expectedOrder, IReadOnlyList<Guid> topicIds, CancellationToken cancellationToken = default);
    Task<Topic> MoveToFolderAsync(Guid id, long expectedRevision, SystemFolder folder, long? expectedSourceEpisodeRevision = null, CancellationToken cancellationToken = default);
    Task<Topic> RemoveToInboxAsync(Guid id, long expectedRevision, long expectedSourceEpisodeRevision, CancellationToken cancellationToken = default);
    Task<Topic> MoveToEpisodeAsync(Guid id, long expectedRevision, Episode destination, long? expectedSourceEpisodeRevision = null, CancellationToken cancellationToken = default);
    Task<Topic> AppendToCurrentAsync(Guid id, long expectedRevision, CurrentEpisode observedCurrent, long? expectedSourceEpisodeRevision = null, CancellationToken cancellationToken = default);
    Task<EpisodeContents> ReorderAsync(Episode observed, IReadOnlyList<Guid> topicIds, CancellationToken cancellationToken = default);
}

public interface IProcessingService
{
    Task<Topic> StopAsync(Guid id, long expectedRevision, CancellationToken ct = default);
    Task<Topic> RetryAsync(Guid id, long expectedRevision, CancellationToken ct = default);
    Task<Topic> RegenerateAsync(Guid id, long expectedRevision, long? expectedSourceEpisodeRevision = null, CancellationToken ct = default);
    Task<Topic> RegenerateTextAndTitleAsync(Guid id, long expectedRevision, long? expectedSourceEpisodeRevision = null, CancellationToken ct = default);
    Task<Topic> ResolveTitleAsync(Guid id, long expectedRevision, string title, CancellationToken ct = default);
    Task<ProcessingAttempt?> TryClaimAsync(Guid id, TimeSpan lease, CancellationToken ct = default);
    Task RenewAsync(ProcessingAttempt attempt, TimeSpan lease, CancellationToken ct = default);
    Task ReportProgressAsync(ProcessingAttempt attempt, ProcessingStage stage, CancellationToken ct = default);
    Task RecordFailureAsync(ProcessingAttempt attempt, ProcessingError error, bool terminal, TimeSpan retryDelay, CancellationToken ct = default);
    Task<Topic> RetainPictureAsync(ProcessingAttempt attempt, CancellationToken ct = default);
    Task<Topic> PublishAsync(ProcessingAttempt attempt, PreparationResult result, CancellationToken ct = default);
    Task<ProcessingDiagnostics?> GetDiagnosticsAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<Guid>> DiscoverEligibleAsync(int limit, CancellationToken ct = default);
    Task<string?> ReadIntermediateAsync(ProcessingAttempt attempt, PreparationStep step, string dependencyHash, CancellationToken ct = default);
    Task SaveIntermediateAsync(ProcessingAttempt attempt, PreparationStep step, string dependencyHash, string validatedJson, CancellationToken ct = default);
    Task RecordPreparationDiagnosticAsync(ProcessingAttempt attempt, PreparationStep step, PreparationDiagnosticCode code, CancellationToken ct = default);
    Task RecordRetrievalDiagnosticAsync(ProcessingAttempt attempt, HybridSearchDiagnostics diagnostic, CancellationToken ct = default);
    Task<IReadOnlyList<PreparationDiagnostic>> GetPreparationDiagnosticsAsync(ProcessingAttempt attempt, CancellationToken ct = default);
    Task<IReadOnlyList<PreparationDiagnostic>> GetLatestPreparationDiagnosticsAsync(Guid topicId, CancellationToken ct = default);
}

public interface IHybridSearchService
{
    Task<HybridSearchResults> SearchAsync(string query, int limit = 25, CancellationToken ct = default);
    Task<WorkspaceSearchResults> FilterAsync(string query, CancellationToken ct = default);
    Task<HybridSearchResults> SimilarityCandidatesAsync(Guid subjectTopicId, int limit = 25, CancellationToken ct = default);
    Task<HybridSearchResults> SimilarityCandidatesAsync(Guid subjectTopicId, string query, int limit, CancellationToken ct = default);
}

public interface IRadioQueryService
{
    Task<string> AnswerAsync(RadioQuery request, CancellationToken ct = default);
}

public interface ITelegramReviewService
{
    Task<TelegramReviewResult> DecideAsync(TelegramReviewAction action, Func<long, string?> currentUser, CancellationToken ct = default);
}
