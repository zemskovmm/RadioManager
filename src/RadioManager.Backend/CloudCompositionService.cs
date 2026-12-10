using RadioManager.Storage;

namespace RadioManager.Backend;

public sealed class CloudCompositionService(AzureWorkspace workspace) : ICompositionService
{
    public async Task<IReadOnlyList<Topic>> GetDuplicateTargetsAsync(Guid topicId, CancellationToken ct = default)
    {
        var snapshot = await workspace.ReadAsync(ct);
        var topic = await CloudRecords.TopicAsync(snapshot, topicId, ct);
        if (topic is null || await CloudDuplicateLinks.ReadAsync(snapshot, topic, ct) is not { } links) return [];
        var targets = new Topic?[links.TargetIds.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, targets.Length), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (i, token) => targets[i] = await CloudRecords.TopicAsync(snapshot, links.TargetIds[i], token));
        return targets.Where((target, i) => target?.Id == links.TargetIds[i]).OfType<Topic>().ToArray();
    }

    public Task<Topic> FileDuplicateAsync(Guid id, long expectedRevision, SystemFolder folder, Guid targetId, long? expectedSourceEpisodeRevision = null, CancellationToken ct = default)
    {
        DuplicateLinks.ValidateChoice(id, folder, targetId);
        return MoveAsync(id, expectedRevision, folder, null, null, expectedSourceEpisodeRevision, false, ct, duplicateTarget: targetId);
    }

    public async Task<EpisodeContents> GetEpisodeAsync(Guid id, CancellationToken cancellationToken = default)
        => await ReadEpisodeAsync(await workspace.ReadAsync(cancellationToken), id, cancellationToken);

    internal static async Task<EpisodeContents> ReadEpisodeAsync(WorkspaceSnapshot snapshot, Guid id, CancellationToken ct)
        => new(await CloudRecords.EpisodeAsync(snapshot, id, ct) ?? throw new KeyNotFoundException("Episode not found."),
            await ReadEpisodeTopicsAsync(snapshot, id, ct));

    public async Task<CurrentEpisodeContents> GetCurrentAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await workspace.ReadAsync(cancellationToken);
        var slot = await CloudRecords.CurrentAsync(snapshot, cancellationToken);
        var episode = slot.EpisodeId is Guid id ? await CloudRecords.EpisodeAsync(snapshot, id, cancellationToken) : null;
        var topics = slot.EpisodeId is Guid currentId ? await ReadEpisodeTopicsAsync(snapshot, currentId, cancellationToken) : [];
        return new(new(slot.Generation, episode), topics);
    }

    public async Task<FolderOverview> GetFolderOverviewAsync(SystemFolder? selectedFolder, CancellationToken cancellationToken = default)
    {
        if (selectedFolder.HasValue) ValidateFolder(selectedFolder.Value);
        var snapshot = await workspace.ReadAsync(cancellationToken);
        var locations = await snapshot.ListAsync<CloudLocationRecord>("location:", cancellationToken);
        var counts = locations.Where(l => l.Folder.HasValue).CountBy(l => l.Folder!.Value).ToDictionary();
        var topics = selectedFolder is { } folder ? await ReadFolderAsync(snapshot, locations, folder, cancellationToken) : [];
        return new(counts, topics);
    }

    public async Task<IReadOnlyList<Topic>> GetFolderAsync(SystemFolder folder, CancellationToken cancellationToken = default)
    {
        ValidateFolder(folder);
        var snapshot = await workspace.ReadAsync(cancellationToken);
        var locations = await snapshot.ListAsync<CloudLocationRecord>("location:", cancellationToken);
        return await ReadFolderAsync(snapshot, locations, folder, cancellationToken);
    }

    private static async Task<IReadOnlyList<Topic>> ReadFolderAsync(WorkspaceSnapshot snapshot, IReadOnlyList<CloudLocationRecord> locations, SystemFolder folder, CancellationToken ct)
    {
        if (folder == SystemFolder.Inbox) return (await ReadInboxAsync(snapshot, locations, ct)).Select(x => x.Topic).ToArray();
        return await ReadTopicsAsync(snapshot, locations.Where(x => x.Folder == folder).Select(x => x.TopicId).Order().ToArray(), ct);
    }

    public Task ReorderInboxAsync(IReadOnlyList<Guid> expectedOrder, IReadOnlyList<Guid> topicIds, CancellationToken cancellationToken = default)
    {
        var expected = expectedOrder.ToArray(); var ids = topicIds.ToArray();
        return workspace.MutateAsync(async (tx, ct) =>
        {
            var current = await ReadInboxAsync(tx, await tx.ListAsync<CloudLocationRecord>("location:", ct), ct);
            InboxOrder.Validate(current.Select(x => x.Topic.Id), expected, ids);
            if (!expected.SequenceEqual(ids))
            {
                var positions = current.ToDictionary(x => x.Topic.Id, x => x.Position);
                for (var i = 0; i < ids.Length; i++)
                    if (positions[ids[i]] != i)
                        tx.Set(CloudRecords.InboxPositionKey(ids[i]), new CloudInboxPosition(ids[i], i));
            }
            return true;
        }, cancellationToken);
    }

    public Task<Topic> MoveToFolderAsync(Guid id, long expectedRevision, SystemFolder folder, long? expectedSourceEpisodeRevision = null, CancellationToken cancellationToken = default)
    {
        ValidateFolder(folder);
        return MoveAsync(id, expectedRevision, folder, null, null, expectedSourceEpisodeRevision, false, cancellationToken);
    }
    public Task<Topic> RemoveToInboxAsync(Guid id, long expectedRevision, long expectedSourceEpisodeRevision, CancellationToken cancellationToken = default)
        => MoveAsync(id, expectedRevision, SystemFolder.Inbox, null, null, expectedSourceEpisodeRevision, true, cancellationToken);
    public Task<Topic> MoveToEpisodeAsync(Guid id, long expectedRevision, Episode destination, long? expectedSourceEpisodeRevision = null, CancellationToken cancellationToken = default)
        => MoveAsync(id, expectedRevision, null, destination, null, expectedSourceEpisodeRevision, false, cancellationToken);
    public Task<Topic> AppendToCurrentAsync(Guid id, long expectedRevision, CurrentEpisode observedCurrent, long? expectedSourceEpisodeRevision = null, CancellationToken cancellationToken = default)
        => MoveAsync(id, expectedRevision, null, null, observedCurrent, expectedSourceEpisodeRevision, false, cancellationToken);

    // The frozen integration parameter appendCurrent retains the old Move's requireEpisode
    // semantics: RemoveToInbox sets it; current appends are identified by the current argument.
    internal Task<Topic> MoveAsync(Guid id, long expectedRevision, SystemFolder? folder, Episode? destination, CurrentEpisode? current,
        long? expectedSourceEpisodeRevision, bool appendCurrent, CancellationToken ct, Regeneration regeneration = Regeneration.None,
        SystemFolder? requiredSource = null, Guid? duplicateTarget = null)
        => workspace.MutateAsync(async (tx, token) =>
        {
            var slot = await CloudRecords.CurrentAsync(tx, token);
            Guid? target = destination?.Id;
            if (current is not null)
            {
                if (slot.Generation != current.Generation || slot.EpisodeId != current.Episode?.Id) throw new EpisodeConflictException();
                destination = current.Episode;
                target = slot.EpisodeId;
            }
            if (destination is not null)
            {
                var actual = await CloudRecords.EpisodeAsync(tx, destination.Id, token) ?? throw new KeyNotFoundException("Episode not found.");
                if (actual.Revision != destination.Revision || actual.IsCurrent != destination.IsCurrent) throw new EpisodeConflictException();
            }
            var topic = await CloudRecords.TopicAsync(tx, id, token) ?? throw new KeyNotFoundException("Topic not found.");
            if (requiredSource is not null && topic.Location.Folder != requiredSource) throw new EditorialConflictException();
            if (regeneration == Regeneration.TextOnly && topic.Location.Folder == SystemFolder.AiProcessing) throw new EditingProhibitedException();
            if (folder == SystemFolder.AiProcessing && regeneration == Regeneration.None && topic.FinalContent.Length != 0) throw new ProcessingEntryProhibitedException();
            if (topic.Revision != expectedRevision) throw new EditorialConflictException();
            if (appendCurrent && topic.Location.EpisodeId is null) throw new EditorialConflictException();
            if (topic.Location.EpisodeId is Guid source)
            {
                var actual = await CloudRecords.EpisodeAsync(tx, source, token) ?? throw new InvalidDataException("Topic Episode is missing.");
                if (actual.Revision != expectedSourceEpisodeRevision) throw new EpisodeConflictException();
            }
            else if (expectedSourceEpisodeRevision is not null) throw new EpisodeConflictException();
            EditorialTitle.Validate(topic.Title, folder, current is not null || (target is not null && target == slot.EpisodeId));
            DuplicateLinks? replacement = null;
            if (duplicateTarget is Guid targetId)
            {
                if ((await CloudDuplicateLinks.ExistingAsync(tx, [targetId], token)).Length != 1)
                    throw new KeyNotFoundException("The duplicate target no longer exists.");
                replacement = new(id, null, [targetId]);
            }
            if (current is not null && target is null) target = CloudEpisodeService.InsertCurrent(tx, slot).Id;
            var retryPreparation = folder == SystemFolder.RawInput && requiredSource == SystemFolder.ParsingErrors;
            var capturePictureInput = (regeneration != Regeneration.None || retryPreparation) && await NeedsPictureInputAsync(tx, topic, token);
            if (capturePictureInput) tx.SetIfAbsent(CloudPictureInput.Key(id), new CloudPictureInput(id, topic.FinalContent));
            if (regeneration != Regeneration.None || capturePictureInput)
                topic = topic with { FinalContent = "", Title = regeneration == Regeneration.TextAndTitle ? null : topic.Title };
            var restartProcessing = regeneration == Regeneration.TextAndTitle;
            if (restartProcessing) CloudProcessingService.ClearHeadlineAndEditorialCache(tx, id);
            if (restartProcessing || topic.Location.EpisodeId != target || topic.Location.Folder != folder)
                await ApplyMovementAsync(tx, topic, folder, target, token, restartProcessing, replacement, retryPreparation);
            else if (replacement is not null)
            {
                CloudDuplicateLinks.Write(tx, replacement);
                CloudRecords.SetTopic(tx, topic with { Revision = checked(topic.Revision + 1) });
            }
            return await CloudRecords.TopicAsync(tx, id, token) ?? throw new InvalidDataException("Moved Topic is missing.");
        }, ct);

    private static async Task<bool> NeedsPictureInputAsync(WorkspaceSnapshot snapshot, Topic topic, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(topic.FinalContent) || !topic.Attachments.Any(PreparationInput.IsPicture)) return false;
        if (await snapshot.GetAsync<ProcessingDiagnostics>(CloudRecords.ProcessingKey(topic.Id), ct) is { } work)
            return work.Stage == ProcessingStage.AwaitingText;
        // A presenter can save the first body before a worker ever records AwaitingText.
        // Use the same retained input as preparation; an article, voice or real caption is already a source.
        var (source, addressing) = await CloudTopicService.PreparationSourceAsync(snapshot, topic, ct);
        var news = PreparationInput.ForNews(source, PreparationInput.Material(source, addressing, out _));
        return news.OriginalContent.Length == 0 && !news.Attachments.Any(VoicePreparation.IsVoice);
    }

    internal static async Task ApplyMovementAsync(WorkspaceTransaction tx, Topic topic, SystemFolder? folder, Guid? episodeId, CancellationToken ct,
        bool restartProcessing = false, DuplicateLinks? replacement = null, bool retryPreparation = false)
    {
        if (folder is SystemFolder destinationFolder) ValidateFolder(destinationFolder);
        if ((folder is null) == (episodeId is null)) throw new ArgumentException("A Topic requires exactly one folder or Episode location.");
        if (DuplicateLinks.IsRelevant(folder))
        {
            if (folder == SystemFolder.Duplicates && replacement is not { TargetIds.Length: > 0 })
            {
                // Resolve against the leased manifest, never a preflight read or a new search.
                var previous = await CloudDuplicateLinks.ReadAsync(tx, topic, ct);
                if (previous is not { TargetIds.Length: 1 } || (await CloudDuplicateLinks.ExistingAsync(tx, previous.TargetIds, ct)).Length != 1)
                    throw new DuplicateTargetRequiredException();
                replacement = previous;
            }
            CloudDuplicateLinks.Write(tx, replacement ?? new(topic.Id, null, []));
        }
        else if (DuplicateLinks.IsRelevant(topic.Location.Folder) || folder == SystemFolder.AiProcessing)
            CloudDuplicateLinks.Clear(tx, topic.Id);
        var work = topic.Location.Folder == SystemFolder.AiProcessing || folder is SystemFolder.RawInput or SystemFolder.AiProcessing
            ? await tx.GetAsync<ProcessingDiagnostics>(CloudRecords.ProcessingKey(topic.Id), ct) : null;
        if (work is not null && (restartProcessing || topic.Location.Folder == SystemFolder.AiProcessing || work.Stage == ProcessingStage.Cancelled
            || (retryPreparation || folder == SystemFolder.AiProcessing) && work.Stage == ProcessingStage.AwaitingText))
        {
            work = work with
            {
                AttemptId = null, LeaseUntilUtc = null, RetryAtUtc = null,
                Stage = topic.Location.Folder == SystemFolder.AiProcessing && !restartProcessing ? ProcessingStage.Cancelled : ProcessingStage.Waiting,
                UpdatedAtUtc = tx.UtcNow
            };
            tx.Set(CloudRecords.ProcessingKey(topic.Id), work);
        }
        long? order = episodeId is Guid target ? await NextOrderAsync(tx, target, ct) : null;
        var moved = topic with { Location = new(folder, episodeId, order), Revision = checked(topic.Revision + 1) };
        CloudRecords.SetTopic(tx, moved);
        if (topic.Location.Folder == SystemFolder.Inbox && folder != SystemFolder.Inbox)
            tx.Delete(CloudRecords.InboxPositionKey(topic.Id));
        foreach (var episode in new[] { topic.Location.EpisodeId, episodeId }.OfType<Guid>().Distinct()) await CloudEpisodeService.BumpAsync(tx, episode, ct);
        if (folder is SystemFolder.RawInput or SystemFolder.AiProcessing && moved.FinalContent.Length == 0
            && !(folder == SystemFolder.RawInput && (topic.Location.Folder == SystemFolder.AiProcessing || work?.Stage == ProcessingStage.AwaitingText)))
            CloudRecords.Signal(tx, "prepare", topic.Id.ToString("D"));
        else tx.Delete("signal:prepare:" + topic.Id.ToString("D"));
    }

    public Task<EpisodeContents> ReorderAsync(Episode observed, IReadOnlyList<Guid> topicIds, CancellationToken cancellationToken = default)
    {
        var ids = topicIds.ToArray();
        if (ids.Distinct().Count() != ids.Length) throw new ArgumentException("Each member must occur once.", nameof(topicIds));
        return workspace.MutateAsync(async (tx, ct) =>
        {
            var episode = await CloudRecords.EpisodeAsync(tx, observed.Id, ct) ?? throw new KeyNotFoundException("Episode not found.");
            if (episode.Revision != observed.Revision || episode.IsCurrent != observed.IsCurrent) throw new EpisodeConflictException();
            var members = await ReadEpisodeTopicsAsync(tx, observed.Id, ct);
            if (members.Count != ids.Length || !members.Select(x => x.Id).ToHashSet().SetEquals(ids)) throw new EpisodeConflictException();
            // Preserve the old order-overflow guard, though immutable versions need no parking phase.
            _ = checked(await NextOrderAsync(tx, observed.Id, ct) + ids.Length);
            var byId = members.ToDictionary(x => x.Id);
            for (var i = 0; i < ids.Length; i++)
            {
                var topic = byId[ids[i]];
                CloudRecords.SetTopic(tx, topic with { Location = topic.Location with { EpisodeOrder = i }, Revision = checked(topic.Revision + 1) });
            }
            await CloudEpisodeService.BumpAsync(tx, episode.Id, ct);
            return new EpisodeContents((await CloudRecords.EpisodeAsync(tx, episode.Id, ct))!, await ReadEpisodeTopicsAsync(tx, episode.Id, ct));
        }, cancellationToken);
    }

    private static async Task<IReadOnlyList<Topic>> ReadEpisodeTopicsAsync(WorkspaceSnapshot snapshot, Guid episodeId, CancellationToken ct)
    {
        var locations = await snapshot.ListAsync<CloudLocationRecord>("location:", ct);
        var ids = locations.Where(l => l.EpisodeId == episodeId).OrderBy(l => l.EpisodeOrder).Select(l => l.TopicId);
        return await ReadTopicsAsync(snapshot, ids.ToArray(), ct);
    }

    private static async Task<(Topic Topic, long? Position)[]> ReadInboxAsync(WorkspaceSnapshot snapshot, IReadOnlyList<CloudLocationRecord> locations, CancellationToken ct)
    {
        var positions = (await snapshot.ListAsync<CloudInboxPosition>(CloudRecords.InboxPositionPrefix, ct)).ToDictionary(x => x.TopicId, x => (long?)x.Position);
        var topics = await ReadTopicsAsync(snapshot, locations.Where(x => x.Folder == SystemFolder.Inbox).Select(x => x.TopicId).ToArray(), ct);
        return topics.Select(topic => (Topic: topic, Position: positions.GetValueOrDefault(topic.Id)))
            .OrderBy(x => x.Position is null).ThenBy(x => x.Position)
            .ThenByDescending(x => x.Topic.NewsDateUtc).ThenBy(x => x.Topic.Id).ToArray();
    }

    private static async Task<IReadOnlyList<Topic>> ReadTopicsAsync(WorkspaceSnapshot snapshot, Guid[] ordered, CancellationToken ct)
    {
        var topics = new Topic[ordered.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, ordered.Length), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (i, token) =>
            topics[i] = await CloudRecords.TopicAsync(snapshot, ordered[i], token) ?? throw new InvalidDataException("Committed location's Topic is missing."));
        return topics;
    }

    private static async Task<long> NextOrderAsync(WorkspaceSnapshot snapshot, Guid id, CancellationToken ct)
    {
        var members = (await snapshot.ListAsync<CloudLocationRecord>("location:", ct)).Where(x => x.EpisodeId == id).ToArray();
        return members.Length == 0 ? 0 : checked(members.Max(x => x.EpisodeOrder ?? throw new InvalidDataException("Episode member order is missing.")) + 1);
    }

    private static void ValidateFolder(SystemFolder folder)
    { if (!Enum.IsDefined(folder)) throw new ArgumentOutOfRangeException(nameof(folder)); }
}
