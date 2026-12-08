using System.Data;
using MySqlConnector;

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

// These primitives do not dispatch jobs or perform inference. The durable runner owns discovery and invocation.
public sealed partial class ProcessingService(string connectionString) : IProcessingService
{
    public Task<Topic> StopAsync(Guid id, long expectedRevision, CancellationToken ct = default)
        => new CompositionService(connectionString).Move(id, expectedRevision, SystemFolder.RawInput, null, null, null, false, ct, requiredSource: SystemFolder.AiProcessing);
    public Task<Topic> RetryAsync(Guid id, long expectedRevision, CancellationToken ct = default)
        => new CompositionService(connectionString).Move(id, expectedRevision, SystemFolder.RawInput, null, null, null, false, ct, requiredSource: SystemFolder.ParsingErrors);
    public Task<Topic> RegenerateAsync(Guid id, long expectedRevision, long? expectedSourceEpisodeRevision = null, CancellationToken ct = default)
        => new CompositionService(connectionString).Move(id, expectedRevision, SystemFolder.AiProcessing, null, null, expectedSourceEpisodeRevision, false, ct, Regeneration.TextOnly);
    public Task<Topic> RegenerateTextAndTitleAsync(Guid id, long expectedRevision, long? expectedSourceEpisodeRevision = null, CancellationToken ct = default)
        => new CompositionService(connectionString).Move(id, expectedRevision, SystemFolder.AiProcessing, null, null, expectedSourceEpisodeRevision, false, ct, Regeneration.TextAndTitle);

    // An unowned processing entry, expired lease, or due retry is acquired with a NEW token. No old token is revived.
    // Raw Input with non-empty FinalContent is deliberately ineligible: explicit regeneration must clear it.
    public async Task<ProcessingAttempt?> TryClaimAsync(Guid id, TimeSpan lease, CancellationToken ct = default)
    {
        var micros = Duration(lease, TimeSpan.FromHours(1));
        await using var c = await Connect(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await EpisodeService.LockCurrent(c, tx, ct);
        await CompositionService.LockLocation(c, tx, id, ct);
        var topic = (await TopicService.ReadTopic(c, tx, id, ct))!;
        if (topic.Location.Folder is not (SystemFolder.RawInput or SystemFolder.AiProcessing) || topic.FinalContent.Length != 0) return null;
        await using (var eligible = Command(c, tx, "SELECT COUNT(*) FROM ProcessingWork WHERE TopicId=@id AND (Stage='AwaitingText' OR (AttemptId IS NOT NULL AND LeaseUntil>UTC_TIMESTAMP(6)) OR RetryAt>UTC_TIMESTAMP(6))", ("id", id.ToString())))
            if (Convert.ToInt64(await eligible.ExecuteScalarAsync(ct)) != 0) return null;
        if (topic.Location.Folder == SystemFolder.RawInput)
            await CompositionService.ApplyMovement(c, tx, topic, SystemFolder.AiProcessing, null, ct);
        var token = Guid.NewGuid();
        await Execute(c, tx, "INSERT INTO ProcessingWork (TopicId,AttemptId,AttemptNumber,LeaseUntil,UpdatedAt,Stage) VALUES (@id,@token,1,TIMESTAMPADD(MICROSECOND,@duration,UTC_TIMESTAMP(6)),UTC_TIMESTAMP(6),'Acquired') ON DUPLICATE KEY UPDATE AttemptId=@token,AttemptNumber=AttemptNumber+1,LeaseUntil=TIMESTAMPADD(MICROSECOND,@duration,UTC_TIMESTAMP(6)),RetryAt=NULL,Stage='Acquired',UpdatedAt=UTC_TIMESTAMP(6)", ct,
            ("id", id.ToString()), ("token", token.ToString()), ("duration", micros));
        await tx.CommitAsync(ct);
        return new(id, token);
    }

    public Task RenewAsync(ProcessingAttempt attempt, TimeSpan lease, CancellationToken ct = default)
    {
        var micros = Duration(lease, TimeSpan.FromHours(1));
        return Owned(attempt, async (c, tx, _) => await Execute(c, tx,
            "UPDATE ProcessingWork SET LeaseUntil=TIMESTAMPADD(MICROSECOND,@duration,UTC_TIMESTAMP(6)),UpdatedAt=UTC_TIMESTAMP(6) WHERE TopicId=@id", ct,
            ("duration", micros), ("id", attempt.TopicId.ToString())), ct);
    }
    public Task ReportProgressAsync(ProcessingAttempt attempt, ProcessingStage stage, CancellationToken ct = default)
    {
        if (stage is not (ProcessingStage.Extracting or ProcessingStage.Preparing or ProcessingStage.SimilarityReview)) throw new ArgumentOutOfRangeException(nameof(stage));
        return Owned(attempt, (c, tx, _) => Execute(c, tx, "UPDATE ProcessingWork SET Stage=@stage,UpdatedAt=UTC_TIMESTAMP(6) WHERE TopicId=@id", ct,
            ("stage", stage.ToString()), ("id", attempt.TopicId.ToString())), ct);
    }

    // A recoverable failure relinquishes this token and records the next eligible DB time; it never creates another location.
    // A later claim is a new attempt. The runner decides its retry policy and terminal threshold.
    public Task RecordFailureAsync(ProcessingAttempt attempt, ProcessingError error, bool terminal, TimeSpan retryDelay, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(error)) throw new ArgumentOutOfRangeException(nameof(error));
        var delay = terminal ? 0 : Duration(retryDelay, TimeSpan.FromDays(7), allowZero: true);
        return Owned(attempt, async (c, tx, topic) =>
        {
            if (terminal)
            {
                await CompositionService.ApplyMovement(c, tx, topic, SystemFolder.ParsingErrors, null, ct);
                await CaptureCompletion(c, tx, attempt, topic, SystemFolder.ParsingErrors, ct);
            }
            await Execute(c, tx, "UPDATE ProcessingWork SET AttemptId=NULL,LeaseUntil=NULL,RetryAt=" + (terminal ? "NULL" : "TIMESTAMPADD(MICROSECOND,@delay,UTC_TIMESTAMP(6))") + ",FailureCount=FailureCount+1,Stage=@stage,ErrorCode=@error,UpdatedAt=UTC_TIMESTAMP(6) WHERE TopicId=@id", ct,
                ("delay", delay), ("stage", terminal ? "Failed" : "Retrying"), ("error", error.ToString()), ("id", attempt.TopicId.ToString()));
        }, ct);
    }

    public async Task<Topic> RetainPictureAsync(ProcessingAttempt attempt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        Topic? retained = null;
        await Owned(attempt, async (c, tx, topic) =>
        {
            await CompositionService.ApplyMovement(c, tx, topic, SystemFolder.RawInput, null, ct);
            await Execute(c, tx, "UPDATE ProcessingWork SET Stage='AwaitingText',ErrorCode=NULL,UpdatedAt=UTC_TIMESTAMP(6) WHERE TopicId=@id", ct,
                ("id", topic.Id.ToString()));
            retained = await TopicService.ReadTopic(c, tx, topic.Id, ct);
        }, ct);
        return retained!;
    }

    public async Task<Topic> PublishAsync(ProcessingAttempt attempt, PreparationResult result, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(result.FinalContent);
        if (string.IsNullOrWhiteSpace(result.FinalContent)) throw new ArgumentException("A successful preparation requires article content.", nameof(result));
        if (!Enum.IsDefined(result.Disposition)) throw new ArgumentOutOfRangeException(nameof(result));
        ArgumentNullException.ThrowIfNull(attempt);
        var filing = PreparationFiling.From(attempt.TopicId, result);
        Topic? published = null;
        await Owned(attempt, async (c, tx, topic) =>
        {
            var title = result.ResolveTitle(topic.Title);
            if (title is null)
            {
                // Non-empty prepared content makes this ineligible until explicit regeneration clears it.
                await Execute(c, tx, "UPDATE Topics SET FinalContent=@final,Title=NULL,Revision=Revision+1 WHERE Id=@id", ct,
                    ("final", result.FinalContent), ("id", attempt.TopicId.ToString()));
                await Execute(c, tx, "UPDATE ProcessingWork SET AttemptId=NULL,LeaseUntil=NULL,RetryAt=NULL,Stage='NeedsTitle',ErrorCode=NULL,UpdatedAt=UTC_TIMESTAMP(6) WHERE TopicId=@id", ct,
                    ("id", attempt.TopicId.ToString()));
                await WriteIntermediateAsync(c, tx, attempt, PreparationStep.TitleRecovery, PreparationFiling.Dependency(attempt, checked(topic.Revision + 1)), filing.Serialize(), ct);
                published = (await TopicService.ReadTopic(c, tx, attempt.TopicId, ct))!;
                return; // A hold is neither a failure nor a completion and cannot earn a ready receipt.
            }
            var headline = string.IsNullOrWhiteSpace(topic.Title) ? ReportHeadline.For(topic.Id, title,
                result.PublicHeadline && !TextPreparationService.IsSubmissionOnly(result.FinalContent)) : null;
            published = await CompleteAsync(c, tx, attempt, topic with { Title = title, FinalContent = result.FinalContent }, filing, headline, ct);
        }, ct);
        return published!;
    }

    public async Task<Topic> ResolveTitleAsync(Guid id, long expectedRevision, string title, CancellationToken ct = default)
    {
        PreparationFiling.ValidateTitle(title);
        await using var c = await Connect(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await EpisodeService.LockCurrent(c, tx, ct);
        await CompositionService.LockLocation(c, tx, id, ct);
        var topic = (await TopicService.ReadTopic(c, tx, id, ct))!;
        await using (var state = Command(c, tx, "SELECT COUNT(*) FROM ProcessingWork WHERE TopicId=@id AND Stage='NeedsTitle' AND AttemptId IS NULL AND LeaseUntil IS NULL AND RetryAt IS NULL", ("id", id.ToString())))
            PreparationFiling.RequireHold(topic, expectedRevision, Convert.ToInt32(await state.ExecuteScalarAsync(ct)) == 1);
        Guid? writer = null;
        string? dependency = null, json = null;
        await using (var cmd = Command(c, tx, "SELECT AttemptId,DependencyHash,ResultJson FROM PreparationStages WHERE TopicId=@id AND Stage='TitleRecovery'", ("id", id.ToString())))
        await using (var row = await cmd.ExecuteReaderAsync(ct))
            if (await row.ReadAsync(ct)) (writer, dependency, json) = (row.GetGuid(0), row.GetString(1), row.GetString(2));
        var (attempt, filing) = PreparationFiling.Resume(topic, writer, dependency, json);
        var previous = await ReportHeadline.ReadAsync(c, tx, id, ct);
        var headline = ReportHeadline.FromEdit(topic, new(expectedRevision, topic.OriginalContent, title, topic.FinalContent), previous);
        var published = await CompleteAsync(c, tx, attempt, topic with { Title = title }, filing, headline, ct);
        await tx.CommitAsync(ct);
        return published;
    }

    private static async Task<Topic> CompleteAsync(MySqlConnection c, MySqlTransaction tx, ProcessingAttempt attempt, Topic draft,
        PreparationFiling filing, ReportHeadline? headline, CancellationToken ct)
    {
        var targets = await SqlDuplicateLinks.ExistingAsync(c, tx, filing.TargetIds, ct);
        var folder = filing.Folder(targets.Length);
        var links = DuplicateLinks.IsRelevant(folder) ? new DuplicateLinks(draft.Id, attempt.AttemptId, targets) : null;
        await CompositionService.ApplyMovement(c, tx, draft, folder, null, ct, links);
        await Execute(c, tx, "UPDATE Topics SET FinalContent=@final,Title=@title WHERE Id=@id", ct,
            ("final", draft.FinalContent), ("title", draft.Title), ("id", draft.Id.ToString()));
        if (headline is not null) await headline.SaveAsync(c, tx, ct);
        await Execute(c, tx, "UPDATE ProcessingWork SET Stage='Completed',UpdatedAt=UTC_TIMESTAMP(6) WHERE TopicId=@id", ct, ("id", draft.Id.ToString()));
        var published = (await TopicService.ReadTopic(c, tx, draft.Id, ct))!;
        await CaptureCompletion(c, tx, attempt, published, folder, ct);
        return published;
    }

    private static async Task CaptureCompletion(MySqlConnection c, MySqlTransaction tx, ProcessingAttempt attempt, Topic topic, SystemFolder folder, CancellationToken ct)
    {
        await Execute(c, tx, "INSERT INTO ProcessingCompletions (AttemptId,TopicId,SourceUniqueId,Title,FinalFolder) VALUES (@attempt,@topic,@source,@title,@folder)", ct,
            ("attempt", attempt.AttemptId.ToString()), ("topic", topic.Id.ToString()), ("source", topic.SourceUniqueId), ("title", topic.Title), ("folder", folder.ToString()));
        if (folder is SystemFolder.Inbox or SystemFolder.Review && topic.SourceUniqueId?.StartsWith("telegram:", StringComparison.Ordinal) == true)
            await Execute(c, tx, """
                UPDATE TelegramSubmissionReceipts r JOIN TelegramOrigins o ON o.SourceUniqueId=@source
                    AND o.BotId=r.BotId AND o.ChatId=r.ChatId AND o.MessageId=r.MessageId
                SET r.ReadyAttemptId=@attempt WHERE r.TopicId=@topic AND r.ReadyAttemptId IS NULL
                """, ct, ("source", topic.SourceUniqueId), ("topic", topic.Id.ToString()), ("attempt", attempt.AttemptId.ToString()));
    }

    public async Task<ProcessingDiagnostics?> GetDiagnosticsAsync(Guid id, CancellationToken ct = default)
    {
        await using var c = await Connect(ct);
        await using var cmd = Command(c, null, "SELECT AttemptId,AttemptNumber,LeaseUntil,RetryAt,FailureCount,Stage,ErrorCode,UpdatedAt FROM ProcessingWork WHERE TopicId=@id", ("id", id.ToString()));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new(id, r.IsDBNull(0) ? null : r.GetGuid(0), r.GetInt64(1), r.IsDBNull(2) ? null : Utc(r.GetDateTime(2)),
            r.IsDBNull(3) ? null : Utc(r.GetDateTime(3)), r.GetInt64(4), Enum.Parse<ProcessingStage>(r.GetString(5)), r.IsDBNull(6) ? null : Enum.Parse<ProcessingError>(r.GetString(6)), Utc(r.GetDateTime(7)));
    }

    private async Task Owned(ProcessingAttempt attempt, Func<MySqlConnection, MySqlTransaction, Topic, Task> action, CancellationToken ct)
    {
        await using var c = await Connect(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await EpisodeService.LockCurrent(c, tx, ct);
        await CompositionService.LockLocation(c, tx, attempt.TopicId, ct);
        var topic = (await TopicService.ReadTopic(c, tx, attempt.TopicId, ct))!;
        if (topic.Location.Folder != SystemFolder.AiProcessing) throw new ProcessingOwnershipException();
        // UTC_TIMESTAMP is evaluated on the server after acquiring the shared writer gate, never on the caller's clock.
        DateTime deadline;
        await using (var cmd = Command(c, tx, "SELECT LeaseUntil FROM ProcessingWork WHERE TopicId=@id AND AttemptId=@token AND LeaseUntil>UTC_TIMESTAMP(6)",
            ("id", attempt.TopicId.ToString()), ("token", attempt.AttemptId.ToString())))
        {
            var expiry = await cmd.ExecuteScalarAsync(ct);
            if (expiry is not DateTime time) throw new ProcessingOwnershipException();
            deadline = time;
        }
        await action(c, tx, topic);
        // A slow write/trigger can outlive the lease. Verify original expiry again, including after publication cleared ownership.
        // The captured deadline stays authoritative even when action relinquishes its token.
        await using (var valid = Command(c, tx, "SELECT @deadline>UTC_TIMESTAMP(6)", ("deadline", deadline)))
            if (Convert.ToInt32(await valid.ExecuteScalarAsync(ct)) != 1) throw new ProcessingOwnershipException();
        await tx.CommitAsync(ct);
    }
    private static long Duration(TimeSpan value, TimeSpan maximum, bool allowZero = false)
    {
        if (value < TimeSpan.Zero || (!allowZero && value < TimeSpan.FromMilliseconds(1)) || value > maximum) throw new ArgumentOutOfRangeException(nameof(value));
        return value.Ticks / 10;
    }
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    private async Task<MySqlConnection> Connect(CancellationToken ct)
    {
        var c = new MySqlConnection(connectionString);
        try { await c.OpenAsync(ct); return c; } catch { await c.DisposeAsync(); throw; }
    }
    private static MySqlCommand Command(MySqlConnection c, MySqlTransaction? tx, string sql, params (string Name, object? Value)[] values)
    {
        var cmd = new MySqlCommand(sql, c, tx);
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }
    private static async Task Execute(MySqlConnection c, MySqlTransaction tx, string sql, CancellationToken ct, params (string Name, object? Value)[] values)
    { await using var cmd = Command(c, tx, sql, values); await cmd.ExecuteNonQueryAsync(ct); }
}
