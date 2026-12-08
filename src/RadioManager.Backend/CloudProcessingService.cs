using RadioManager.Storage;

namespace RadioManager.Backend;

// Queue delivery is advisory. This service owns durable attempts, retry times and publication authority.
public sealed partial class CloudProcessingService(AzureWorkspace workspace) : IProcessingService
{
    private sealed record DiscoveryCursor(string LastTopicId);

    public Task<Topic> StopAsync(Guid id, long expectedRevision, CancellationToken ct = default)
        => new CloudCompositionService(workspace).MoveAsync(id, expectedRevision, SystemFolder.RawInput, null, null, null, false, ct, requiredSource: SystemFolder.AiProcessing);
    public Task<Topic> RetryAsync(Guid id, long expectedRevision, CancellationToken ct = default)
        => new CloudCompositionService(workspace).MoveAsync(id, expectedRevision, SystemFolder.RawInput, null, null, null, false, ct, requiredSource: SystemFolder.ParsingErrors);
    public Task<Topic> RegenerateAsync(Guid id, long expectedRevision, long? expectedSourceEpisodeRevision = null, CancellationToken ct = default)
        => new CloudCompositionService(workspace).MoveAsync(id, expectedRevision, SystemFolder.AiProcessing, null, null, expectedSourceEpisodeRevision, false, ct, Regeneration.TextOnly);
    public Task<Topic> RegenerateTextAndTitleAsync(Guid id, long expectedRevision, long? expectedSourceEpisodeRevision = null, CancellationToken ct = default)
        => new CloudCompositionService(workspace).MoveAsync(id, expectedRevision, SystemFolder.AiProcessing, null, null, expectedSourceEpisodeRevision, false, ct, Regeneration.TextAndTitle);

    public Task<ProcessingAttempt?> TryClaimAsync(Guid id, TimeSpan lease, CancellationToken ct = default)
    {
        ValidateDuration(lease, TimeSpan.FromHours(1));
        return workspace.MutateAsync<ProcessingAttempt?>(async (tx, token) =>
        {
            var topic = await CloudRecords.TopicAsync(tx, id, token) ?? throw new KeyNotFoundException("Topic not found.");
            if (topic.Location.Folder is not (SystemFolder.RawInput or SystemFolder.AiProcessing) || topic.FinalContent.Length != 0) return null;
            var previous = await tx.GetAsync<ProcessingDiagnostics>(CloudRecords.ProcessingKey(id), token);
            if (previous?.Stage == ProcessingStage.AwaitingText ||
                topic.Location.Folder == SystemFolder.RawInput && previous?.Stage == ProcessingStage.Cancelled) return null;
            var now = tx.UtcNow;
            if (previous is not null && ((previous.AttemptId is not null && previous.LeaseUntilUtc > tx.UtcNowLowerBound) || previous.RetryAtUtc > tx.UtcNowLowerBound)) return null;
            if (topic.Location.Folder == SystemFolder.RawInput)
                await CloudCompositionService.ApplyMovementAsync(tx, topic, SystemFolder.AiProcessing, null, token);
            var attempt = new ProcessingAttempt(id, Guid.NewGuid());
            var deadline = now.Add(lease);
            tx.Set(CloudRecords.ProcessingKey(id), new ProcessingDiagnostics(id, attempt.AttemptId, checked((previous?.AttemptNumber ?? 0) + 1),
                deadline, null, previous?.FailureCount ?? 0, ProcessingStage.Acquired, previous?.Error, now));
            // An abandoned worker must be recoverable even if its original notification was acknowledged.
            CloudRecords.Signal(tx, "prepare", id.ToString("D"), deadline);
            return attempt;
        }, ct);
    }

    public Task RenewAsync(ProcessingAttempt attempt, TimeSpan lease, CancellationToken ct = default)
    {
        ValidateDuration(lease, TimeSpan.FromHours(1));
        return Owned(attempt, (tx, _, work, _) =>
        {
            var now = tx.UtcNow;
            var deadline = now.Add(lease);
            tx.Set(CloudRecords.ProcessingKey(attempt.TopicId), work with { LeaseUntilUtc = deadline, UpdatedAtUtc = now });
            CloudRecords.Signal(tx, "prepare", attempt.TopicId.ToString("D"), deadline);
            return Task.FromResult(true);
        }, ct);
    }

    public Task ReportProgressAsync(ProcessingAttempt attempt, ProcessingStage stage, CancellationToken ct = default)
    {
        if (stage is not (ProcessingStage.Extracting or ProcessingStage.Preparing or ProcessingStage.SimilarityReview)) throw new ArgumentOutOfRangeException(nameof(stage));
        return Owned(attempt, (tx, _, work, _) =>
        {
            tx.Set(CloudRecords.ProcessingKey(attempt.TopicId), work with { Stage = stage, UpdatedAtUtc = tx.UtcNow });
            return Task.FromResult(true);
        }, ct);
    }

    public Task RecordFailureAsync(ProcessingAttempt attempt, ProcessingError error, bool terminal, TimeSpan retryDelay, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(error)) throw new ArgumentOutOfRangeException(nameof(error));
        if (!terminal) ValidateDuration(retryDelay, TimeSpan.FromDays(7), allowZero: true);
        return Owned(attempt, (tx, topic, work, _) =>
        {
            var now = tx.UtcNow;
            DateTime? retryAt = terminal ? null : now.Add(retryDelay);
            if (terminal)
            {
                var failed = topic with { Revision = checked(topic.Revision + 1), Location = new(SystemFolder.ParsingErrors, null, null) };
                CloudRecords.SetTopic(tx, failed);
                CaptureCompletion(tx, attempt, failed, now);
                tx.Delete(PrepareSignalKey(attempt.TopicId));
            }
            else CloudRecords.Signal(tx, "prepare", attempt.TopicId.ToString("D"), retryAt);
            tx.Set(CloudRecords.ProcessingKey(attempt.TopicId), work with
            {
                AttemptId = null, LeaseUntilUtc = null, RetryAtUtc = retryAt, FailureCount = checked(work.FailureCount + 1),
                Stage = terminal ? ProcessingStage.Failed : ProcessingStage.Retrying, Error = error, UpdatedAtUtc = now
            });
            return Task.FromResult(true);
        }, ct);
    }

    public Task<Topic> RetainPictureAsync(ProcessingAttempt attempt, CancellationToken ct = default)
        => Owned(attempt, async (tx, topic, work, token) =>
        {
            await CloudCompositionService.ApplyMovementAsync(tx, topic, SystemFolder.RawInput, null, token);
            tx.Set(CloudRecords.ProcessingKey(topic.Id), work with
            {
                Stage = ProcessingStage.AwaitingText, AttemptId = null, LeaseUntilUtc = null, RetryAtUtc = null, Error = null, UpdatedAtUtc = tx.UtcNow
            });
            return (await CloudRecords.TopicAsync(tx, topic.Id, token))!;
        }, ct);

    public Task<Topic> PublishAsync(ProcessingAttempt attempt, PreparationResult result, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(result.FinalContent);
        if (string.IsNullOrWhiteSpace(result.FinalContent)) throw new ArgumentException("A successful preparation requires article content.", nameof(result));
        if (!Enum.IsDefined(result.Disposition)) throw new ArgumentOutOfRangeException(nameof(result));
        ArgumentNullException.ThrowIfNull(attempt);
        var filing = PreparationFiling.From(attempt.TopicId, result);
        return Owned(attempt, async (tx, topic, work, token) =>
        {
            var title = result.ResolveTitle(topic.Title);
            var draft = topic with { Title = title, FinalContent = result.FinalContent };
            if (title is null)
            {
                var held = draft with { Revision = checked(topic.Revision + 1) };
                CloudRecords.SetTopic(tx, held);
                CloudDuplicateLinks.Clear(tx, topic.Id);
                tx.Set(IntermediateKey(topic.Id, PreparationStep.TitleRecovery), new IntermediateRecord(
                    PreparationFiling.Dependency(attempt, held.Revision), filing.Serialize(), attempt.AttemptId, tx.UtcNow));
                tx.Set(CloudRecords.ProcessingKey(topic.Id), work with { AttemptId = null, LeaseUntilUtc = null, RetryAtUtc = null,
                    Stage = ProcessingStage.NeedsTitle, Error = null, UpdatedAtUtc = tx.UtcNow });
                tx.Delete(PrepareSignalKey(topic.Id));
                return held; // No completion or delivery signal for a hold.
            }
            var headline = string.IsNullOrWhiteSpace(topic.Title) ? ReportHeadline.For(topic.Id, title,
                result.PublicHeadline && !TextPreparationService.IsSubmissionOnly(result.FinalContent)) : null;
            return await CompleteAsync(tx, attempt, draft, work, filing, headline, token);
        }, ct);
    }

    public Task<Topic> ResolveTitleAsync(Guid id, long expectedRevision, string title, CancellationToken ct = default)
    {
        PreparationFiling.ValidateTitle(title);
        return workspace.MutateAsync(async (tx, token) =>
        {
            var topic = await CloudRecords.TopicAsync(tx, id, token) ?? throw new KeyNotFoundException("Topic not found.");
            var work = await tx.GetAsync<ProcessingDiagnostics>(CloudRecords.ProcessingKey(id), token);
            PreparationFiling.RequireHold(topic, expectedRevision, work is { Stage: ProcessingStage.NeedsTitle, AttemptId: null, LeaseUntilUtc: null, RetryAtUtc: null });
            var retained = await tx.GetAsync<IntermediateRecord>(IntermediateKey(id, PreparationStep.TitleRecovery), token);
            var (attempt, filing) = PreparationFiling.Resume(topic, retained?.AttemptId, retained?.DependencyHash, retained?.ResultJson);
            var previous = await tx.GetAsync<ReportHeadline>(ReportHeadline.Key(id), token);
            var headline = ReportHeadline.FromEdit(topic, new(expectedRevision, topic.OriginalContent, title, topic.FinalContent), previous);
            return await CompleteAsync(tx, attempt, topic with { Title = title }, work!, filing, headline, token);
        }, ct);
    }

    private static async Task<Topic> CompleteAsync(WorkspaceTransaction tx, ProcessingAttempt attempt, Topic draft, ProcessingDiagnostics work,
        PreparationFiling filing, ReportHeadline? headline, CancellationToken ct)
    {
        var targets = await CloudDuplicateLinks.ExistingAsync(tx, filing.TargetIds, ct);
        var folder = filing.Folder(targets.Length);
        var published = draft with { Revision = checked(draft.Revision + 1), Location = new(folder, null, null) };
        CloudRecords.SetTopic(tx, published);
        if (DuplicateLinks.IsRelevant(folder)) CloudDuplicateLinks.Write(tx, new(draft.Id, attempt.AttemptId, targets));
        else CloudDuplicateLinks.Clear(tx, draft.Id);
        tx.Set(CloudRecords.ProcessingKey(draft.Id), work with { AttemptId = null, LeaseUntilUtc = null, RetryAtUtc = null,
            Stage = ProcessingStage.Completed, UpdatedAtUtc = tx.UtcNow });
        tx.Delete(PrepareSignalKey(draft.Id));
        headline?.Save(tx);
        await BindReadyAsync(tx, CaptureCompletion(tx, attempt, published, tx.UtcNow), ct);
        return published;
    }

    public async Task<ProcessingDiagnostics?> GetDiagnosticsAsync(Guid id, CancellationToken ct = default)
        => await (await workspace.ReadAsync(ct)).GetAsync<ProcessingDiagnostics>(CloudRecords.ProcessingKey(id), ct);

    // A durable circular cursor prevents a bounded reconciliation batch from starving higher UUIDs.
    // Discovery grants no ownership; every returned ID still passes the serialized claim predicate.
    public Task<IReadOnlyList<Guid>> DiscoverEligibleAsync(int limit, CancellationToken ct = default)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        return workspace.MutateAsync<IReadOnlyList<Guid>>(async (tx, token) =>
        {
            var cursor = await tx.GetAsync<DiscoveryCursor>("processing-discovery", token);
            var last = cursor?.LastTopicId ?? "";
            var locations = await tx.ListAsync<CloudLocationRecord>("location:", token);
            var ordered = locations.Where(x => x.Folder is SystemFolder.RawInput or SystemFolder.AiProcessing)
                .OrderBy(x => string.CompareOrdinal(x.TopicId.ToString("D"), last) > 0 ? 0 : 1)
                .ThenBy(x => x.TopicId.ToString("D"), StringComparer.Ordinal);
            var ids = new List<Guid>();
            foreach (var location in ordered)
            {
                var topic = await tx.GetAsync<CloudTopicRecord>(CloudRecords.TopicKey(location.TopicId), token)
                    ?? throw new InvalidDataException("Committed topic is missing.");
                if (topic.FinalContent.Length != 0) continue;
                var work = await tx.GetAsync<ProcessingDiagnostics>(CloudRecords.ProcessingKey(topic.Id), token);
                if (work?.Stage == ProcessingStage.AwaitingText ||
                    location.Folder == SystemFolder.RawInput && work?.Stage == ProcessingStage.Cancelled) continue;
                var now = tx.UtcNowLowerBound;
                if (work is not null && ((work.AttemptId is not null && work.LeaseUntilUtc > now) || work.RetryAtUtc > now)) continue;
                ids.Add(topic.Id);
                if (ids.Count == limit) break;
            }
            if (ids.Count > 0) tx.Set("processing-discovery", new DiscoveryCursor(ids[^1].ToString("D")));
            return ids;
        }, ct);
    }

    private static CloudCompletionRecord CaptureCompletion(WorkspaceTransaction tx, ProcessingAttempt attempt, Topic topic, DateTime now)
    {
        var folder = topic.Location.Folder ?? throw new InvalidDataException("A processing completion requires a system folder.");
        var completion = new CloudCompletionRecord(attempt.AttemptId, topic.Id, topic.SourceUniqueId, topic.Title, folder, now,
            null, topic.Revision);
        tx.Set(CloudRecords.CompletionKey(attempt.AttemptId), completion);
        return completion;
    }

    private static async Task BindReadyAsync(WorkspaceTransaction tx, CloudCompletionRecord completion, CancellationToken ct)
    {
        if (completion.FinalFolder is not (SystemFolder.Inbox or SystemFolder.Review) || completion.SourceUniqueId is not { } source) return;
        var origin = await CloudTelegramRecords.BoundOriginAsync(tx, source, completion.TopicId, ct);
        if (origin is null) return;
        var id = CloudTelegramRecords.AcceptedId(origin.BotId, origin.ChatId, origin.MessageId);
        var key = CloudTelegramRecords.DeliveryKey(origin.BotId, id);
        var receipt = await tx.GetAsync<CloudTelegramDelivery>(key, ct);
        if (receipt is not { Kind: "accepted", ReadyAttemptId: null } || receipt.Id != id || receipt.SourceUniqueId != source ||
            !CloudTelegramRecords.MatchesOrigin(receipt, origin)) return;
        tx.Set(key, receipt with { ReadyAttemptId = completion.AttemptId });
        if (receipt.State != "Denied") CloudRecords.Signal(tx, "delivery", completion.AttemptId.ToString("D"));
    }

    private async Task<T> Owned<T>(ProcessingAttempt attempt, Func<WorkspaceTransaction, Topic, ProcessingDiagnostics, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        try
        {
            return await workspace.MutateAsync(async (tx, token) =>
            {
                var topic = await CloudRecords.TopicAsync(tx, attempt.TopicId, token) ?? throw new KeyNotFoundException("Topic not found.");
                var work = await tx.GetAsync<ProcessingDiagnostics>(CloudRecords.ProcessingKey(attempt.TopicId), token);
                if (topic.Location.Folder != SystemFolder.AiProcessing || work is null || work.AttemptId != attempt.AttemptId || work.LeaseUntilUtc is not DateTime deadline)
                    throw new ProcessingOwnershipException();
                // Fence the original deadline BEFORE any mutation, including renewal and receipt-producing cache reads.
                // A finite server-side HEAD lease, never a renewed lease or a final client clock check, fences publication.
                await tx.FenceAsync(deadline, token);
                return await action(tx, topic, work, token);
            }, ct);
        }
        catch (WorkspaceLeaseExpiredException) { throw new ProcessingOwnershipException(); }
    }

    private static string PrepareSignalKey(Guid id) => "signal:prepare:" + id.ToString("D");
    private static void ValidateDuration(TimeSpan value, TimeSpan maximum, bool allowZero = false)
    {
        if (value < TimeSpan.Zero || (!allowZero && value < TimeSpan.FromMilliseconds(1)) || value > maximum)
            throw new ArgumentOutOfRangeException(nameof(value));
    }
}
