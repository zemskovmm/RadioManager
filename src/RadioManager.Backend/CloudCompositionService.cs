using RadioManager.Storage;

namespace RadioManager.Backend;

public sealed class CloudCompositionService(AzureWorkspace workspace) : ICompositionService
{
    public async Task<EpisodeContents> GetEpisodeAsync(Guid id, CancellationToken cancellationToken = default)
        => await ReadEpisodeAsync(await workspace.ReadAsync(cancellationToken), id, cancellationToken);

    internal static async Task<EpisodeContents> ReadEpisodeAsync(WorkspaceSnapshot snapshot, Guid id, CancellationToken ct)
        => new(await CloudRecords.EpisodeAsync(snapshot, id, ct) ?? throw new KeyNotFoundException("Episode not found."),
            await ReadContentsAsync(snapshot, l => l.EpisodeId == id, false, ct));

    public async Task<CurrentEpisodeContents> GetCurrentAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await workspace.ReadAsync(cancellationToken);
        var slot = await CloudRecords.CurrentAsync(snapshot, cancellationToken);
        var episode = slot.EpisodeId is Guid id ? await CloudRecords.EpisodeAsync(snapshot, id, cancellationToken) : null;
        var topics = slot.EpisodeId is Guid currentId ? await ReadContentsAsync(snapshot, l => l.EpisodeId == currentId, false, cancellationToken) : [];
        return new(new(slot.Generation, episode), topics);
    }

    public async Task<IReadOnlyList<Topic>> GetFolderAsync(SystemFolder folder, CancellationToken cancellationToken = default)
    {
        ValidateFolder(folder);
        var snapshot = await workspace.ReadAsync(cancellationToken);
        if (folder != SystemFolder.Inbox) return await ReadContentsAsync(snapshot, l => l.Folder == folder, true, cancellationToken);
        var members = await ReadInboxAsync(snapshot, cancellationToken);
        return await ReadTopicsAsync(snapshot, members.Select(x => x.Id).ToArray(), cancellationToken);
    }

    public Task ReorderInboxAsync(IReadOnlyList<Guid> expectedOrder, IReadOnlyList<Guid> topicIds, CancellationToken cancellationToken = default)
    {
        var expected = expectedOrder.ToArray(); var ids = topicIds.ToArray();
        return workspace.MutateAsync(async (tx, ct) =>
        {
            var current = await ReadInboxAsync(tx, ct);
            InboxOrder.Validate(current.Select(x => x.Id), expected, ids);
            if (!expected.SequenceEqual(ids))
            {
                var positions = current.ToDictionary(x => x.Id, x => x.Position);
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
        long? expectedSourceEpisodeRevision, bool appendCurrent, CancellationToken ct, Regeneration regeneration = Regeneration.None, SystemFolder? requiredSource = null)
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
            if (regeneration != Regeneration.None && topic.Location.Folder == SystemFolder.AiProcessing) throw new EditingProhibitedException();
            if (folder == SystemFolder.AiProcessing && regeneration == Regeneration.None && topic.FinalContent.Length != 0) throw new ProcessingEntryProhibitedException();
            if (topic.Revision != expectedRevision) throw new EditorialConflictException();
            if (appendCurrent && topic.Location.EpisodeId is null) throw new EditorialConflictException();
            if (topic.Location.EpisodeId is Guid source)
            {
                var actual = await CloudRecords.EpisodeAsync(tx, source, token) ?? throw new InvalidDataException("Topic Episode is missing.");
                if (actual.Revision != expectedSourceEpisodeRevision) throw new EpisodeConflictException();
            }
            else if (expectedSourceEpisodeRevision is not null) throw new EpisodeConflictException();
            if (current is not null && target is null) target = CloudEpisodeService.InsertCurrent(tx, slot).Id;
            if (regeneration != Regeneration.None)
                topic = topic with { FinalContent = "", Title = regeneration == Regeneration.TextAndTitle ? null : topic.Title };
            if (regeneration == Regeneration.TextAndTitle) CloudProcessingService.ClearHeadlineAndEditorialCache(tx, id);
            if (topic.Location.EpisodeId != target || topic.Location.Folder != folder)
                await ApplyMovementAsync(tx, topic, folder, target, token);
            return await CloudRecords.TopicAsync(tx, id, token) ?? throw new InvalidDataException("Moved Topic is missing.");
        }, ct);

    internal static async Task ApplyMovementAsync(WorkspaceTransaction tx, Topic topic, SystemFolder? folder, Guid? episodeId, CancellationToken ct)
    {
        if (folder is SystemFolder destinationFolder) ValidateFolder(destinationFolder);
        if ((folder is null) == (episodeId is null)) throw new ArgumentException("A Topic requires exactly one folder or Episode location.");
        if ((topic.Location.Folder == SystemFolder.AiProcessing || folder is SystemFolder.RawInput or SystemFolder.AiProcessing)
            && await tx.GetAsync<ProcessingDiagnostics>(CloudRecords.ProcessingKey(topic.Id), ct) is { } work
            && (topic.Location.Folder == SystemFolder.AiProcessing || work.Stage == ProcessingStage.Cancelled))
            tx.Set(CloudRecords.ProcessingKey(topic.Id), work with
            {
                AttemptId = null, LeaseUntilUtc = null, RetryAtUtc = null,
                Stage = topic.Location.Folder == SystemFolder.AiProcessing ? ProcessingStage.Cancelled : ProcessingStage.Waiting,
                UpdatedAtUtc = tx.UtcNow
            });
        long? order = episodeId is Guid target ? await NextOrderAsync(tx, target, ct) : null;
        var moved = topic with { Location = new(folder, episodeId, order), Revision = checked(topic.Revision + 1) };
        CloudRecords.SetTopic(tx, moved);
        if (topic.Location.Folder == SystemFolder.Inbox && folder != SystemFolder.Inbox)
            tx.Delete(CloudRecords.InboxPositionKey(topic.Id));
        foreach (var episode in new[] { topic.Location.EpisodeId, episodeId }.OfType<Guid>().Distinct()) await CloudEpisodeService.BumpAsync(tx, episode, ct);
        if (folder is SystemFolder.RawInput or SystemFolder.AiProcessing && moved.FinalContent.Length == 0
            && !(topic.Location.Folder == SystemFolder.AiProcessing && folder == SystemFolder.RawInput))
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
            var members = await ReadContentsAsync(tx, l => l.EpisodeId == observed.Id, false, ct);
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
            return new EpisodeContents((await CloudRecords.EpisodeAsync(tx, episode.Id, ct))!, await ReadContentsAsync(tx, l => l.EpisodeId == episode.Id, false, ct));
        }, cancellationToken);
    }

    private static async Task<IReadOnlyList<Topic>> ReadContentsAsync(WorkspaceSnapshot snapshot, Func<CloudLocationRecord, bool> predicate, bool folderOrder, CancellationToken ct)
    {
        var locations = (await snapshot.ListAsync<CloudLocationRecord>("location:", ct)).Where(predicate);
        var ordered = folderOrder
            ? locations.OrderBy(l => l.TopicId.ToString("D"), StringComparer.Ordinal).ToArray()
            : locations.OrderBy(l => l.EpisodeOrder).ToArray();
        return await ReadTopicsAsync(snapshot, ordered.Select(x => x.TopicId).ToArray(), ct);
    }

    private static async Task<(Guid Id, long? Position)[]> ReadInboxAsync(WorkspaceSnapshot snapshot, CancellationToken ct)
    {
        var locations = await snapshot.ListAsync<CloudLocationRecord>("location:", ct);
        var positions = (await snapshot.ListAsync<CloudInboxPosition>(CloudRecords.InboxPositionPrefix, ct)).ToDictionary(x => x.TopicId, x => (long?)x.Position);
        return locations.Where(x => x.Folder == SystemFolder.Inbox)
            .Select(x => (Id: x.TopicId, Position: positions.GetValueOrDefault(x.TopicId)))
            .OrderBy(x => x.Position is null).ThenBy(x => x.Position).ThenBy(x => x.Id).ToArray();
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
