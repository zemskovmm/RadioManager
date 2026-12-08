using System.Data;
using MySqlConnector;

namespace RadioManager.Backend;

public sealed record EpisodeContents(Episode Episode, IReadOnlyList<Topic> Topics);
public sealed record CurrentEpisodeContents(CurrentEpisode Current, IReadOnlyList<Topic> Topics);
public sealed record FolderOverview(IReadOnlyDictionary<SystemFolder, int> Counts, IReadOnlyList<Topic> SelectedTopics);
public sealed class ProcessingEntryProhibitedException() : Exception("Clear FinalContent explicitly with regeneration before processing.");

// All writers acquire the durable current-slot gate before any location/Topic row.
// The gate also serializes historical composition, avoiding source/destination lock inversions.
public sealed class CompositionService(string connectionString) : ICompositionService
{
    private const string InboxMembers = "FROM TopicLocations l LEFT JOIN InboxPositions p USING (TopicId) WHERE l.Folder='Inbox' ORDER BY p.Position IS NULL,p.Position,l.TopicId";

    public async Task<IReadOnlyList<Topic>> GetDuplicateTargetsAsync(Guid topicId, CancellationToken ct = default)
    {
        await using var c = await Connect(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var result = new List<Topic>();
        if (await TopicService.ReadTopic(c, tx, topicId, ct) is { } topic && await SqlDuplicateLinks.ReadAsync(c, tx, topic, ct) is { } links)
            foreach (var targetId in links.TargetIds)
                if (await TopicService.ReadTopic(c, tx, targetId, ct) is { } target) result.Add(target);
        await tx.CommitAsync(ct);
        return result.AsReadOnly();
    }

    public Task<Topic> FileDuplicateAsync(Guid id, long expectedRevision, SystemFolder folder, Guid targetId, long? expectedSourceEpisodeRevision = null, CancellationToken ct = default)
    {
        DuplicateLinks.ValidateChoice(id, folder, targetId);
        return Move(id, expectedRevision, folder, null, null, expectedSourceEpisodeRevision, false, ct, duplicateTarget: targetId);
    }

    public async Task<EpisodeContents> GetEpisodeAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var c = await Connect(cancellationToken);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var contents = await ReadEpisodeAsync(c, tx, id, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return contents;
    }

    internal static async Task<EpisodeContents> ReadEpisodeAsync(MySqlConnection c, MySqlTransaction tx, Guid id, CancellationToken ct)
        => new(await EpisodeService.Get(c, tx, id, ct) ?? throw new KeyNotFoundException("Episode not found."),
            await ReadContents(c, tx, "EpisodeId=@value ORDER BY EpisodeOrder", id.ToString(), ct));

    public async Task<CurrentEpisodeContents> GetCurrentAsync(CancellationToken cancellationToken = default)
    {
        await using var c = await Connect(cancellationToken);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        long generation; Guid? id;
        await using (var cmd = Command(c, tx, "SELECT Generation,EpisodeId FROM CurrentEpisode WHERE Singleton=1"))
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Apply schema migrations first.");
            generation = reader.GetInt64(0); id = reader.IsDBNull(1) ? null : reader.GetGuid(1);
        }
        var episode = id is null ? null : await EpisodeService.Get(c, tx, id.Value, cancellationToken);
        var topics = id is null ? Array.Empty<Topic>() : await ReadContents(c, tx, "EpisodeId=@value ORDER BY EpisodeOrder", id.ToString()!, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new(new(generation, episode), topics);
    }

    public async Task<FolderOverview> GetFolderOverviewAsync(SystemFolder? selectedFolder, CancellationToken cancellationToken = default)
    {
        if (selectedFolder.HasValue) ValidateFolder(selectedFolder.Value);
        await using var connection = await Connect(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await using var command = new MySqlCommand("SELECT Folder,COUNT(*) FROM TopicLocations WHERE Folder IS NOT NULL GROUP BY Folder", connection, tx);
        var counts = new Dictionary<SystemFolder, int>();
        await using (var rows = await command.ExecuteReaderAsync(cancellationToken))
            while (await rows.ReadAsync(cancellationToken))
                counts.Add((SystemFolder)Array.IndexOf(TopicService.FolderNames, rows.GetString(0)), rows.GetInt32(1));
        var topics = selectedFolder is { } folder ? await ReadFolder(connection, tx, folder, cancellationToken) : [];
        await tx.CommitAsync(cancellationToken);
        return new(counts, topics);
    }

    public async Task<IReadOnlyList<Topic>> GetFolderAsync(SystemFolder folder, CancellationToken cancellationToken = default)
    {
        ValidateFolder(folder);
        await using var c = await Connect(cancellationToken);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var topics = await ReadFolder(c, tx, folder, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return topics;
    }

    private static async Task<IReadOnlyList<Topic>> ReadFolder(MySqlConnection c, MySqlTransaction tx, SystemFolder folder, CancellationToken ct)
        => folder == SystemFolder.Inbox
            ? await ReadTopics(c, tx, await ReadIds(c, tx, "SELECT l.TopicId " + InboxMembers, ct), ct)
            : await ReadContents(c, tx, "Folder=@value ORDER BY TopicId", TopicService.FolderNames[(int)folder], ct);

    public async Task ReorderInboxAsync(IReadOnlyList<Guid> expectedOrder, IReadOnlyList<Guid> topicIds, CancellationToken cancellationToken = default)
    {
        var expected = expectedOrder.ToArray(); var ids = topicIds.ToArray();
        await using var c = await Connect(cancellationToken);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // The current-slot gate also serializes all moves and preparation/Review arrivals.
        await EpisodeService.LockCurrent(c, tx, cancellationToken);
        var current = await ReadIds(c, tx, "SELECT l.TopicId " + InboxMembers, cancellationToken);
        InboxOrder.Validate(current, expected, ids);
        if (!expected.SequenceEqual(ids))
        {
            await Execute(c, tx, "DELETE FROM InboxPositions", cancellationToken);
            for (var i = 0; i < ids.Length; i++)
                await Execute(c, tx, "INSERT INTO InboxPositions (TopicId,Position) VALUES (@id,@position)", cancellationToken,
                    ("id", ids[i].ToString()), ("position", i));
        }
        await tx.CommitAsync(cancellationToken);
    }

    public Task<Topic> MoveToFolderAsync(Guid id, long expectedRevision, SystemFolder folder, long? expectedSourceEpisodeRevision = null, CancellationToken cancellationToken = default)
    {
        ValidateFolder(folder);
        return Move(id, expectedRevision, folder, null, null, expectedSourceEpisodeRevision, false, cancellationToken);
    }
    public Task<Topic> RemoveToInboxAsync(Guid id, long expectedRevision, long expectedSourceEpisodeRevision, CancellationToken cancellationToken = default)
        => Move(id, expectedRevision, SystemFolder.Inbox, null, null, expectedSourceEpisodeRevision, true, cancellationToken);
    public Task<Topic> MoveToEpisodeAsync(Guid id, long expectedRevision, Episode destination, long? expectedSourceEpisodeRevision = null, CancellationToken cancellationToken = default)
        => Move(id, expectedRevision, null, destination, null, expectedSourceEpisodeRevision, false, cancellationToken);
    public Task<Topic> AppendToCurrentAsync(Guid id, long expectedRevision, CurrentEpisode observedCurrent, long? expectedSourceEpisodeRevision = null, CancellationToken cancellationToken = default)
        => Move(id, expectedRevision, null, null, observedCurrent, expectedSourceEpisodeRevision, false, cancellationToken);

    internal async Task<Topic> Move(Guid id, long expectedRevision, SystemFolder? folder, Episode? destination, CurrentEpisode? observedCurrent, long? sourceRevision, bool requireEpisode, CancellationToken ct, Regeneration regeneration = Regeneration.None, SystemFolder? requiredSource = null, Guid? duplicateTarget = null)
    {
        await using var c = await Connect(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var slot = await EpisodeService.LockCurrent(c, tx, ct);
        Guid? target = destination?.Id;
        if (observedCurrent is not null)
        {
            if (slot.Generation != observedCurrent.Generation || slot.Id != observedCurrent.Episode?.Id) throw new EpisodeConflictException();
            destination = observedCurrent.Episode;
            target = slot.Id;
        }
        if (destination is not null)
        {
            var actual = await EpisodeService.Get(c, tx, destination.Id, ct) ?? throw new KeyNotFoundException("Episode not found.");
            if (actual.Revision != destination.Revision || actual.IsCurrent != destination.IsCurrent) throw new EpisodeConflictException();
        }
        await LockLocation(c, tx, id, ct);
        var topic = await TopicService.ReadTopic(c, tx, id, ct) ?? throw new KeyNotFoundException("Topic not found.");
        if (requiredSource is not null && topic.Location.Folder != requiredSource) throw new EditorialConflictException();
        if (regeneration == Regeneration.TextOnly && topic.Location.Folder == SystemFolder.AiProcessing) throw new EditingProhibitedException();
        if (folder == SystemFolder.AiProcessing && regeneration == Regeneration.None && topic.FinalContent.Length != 0) throw new ProcessingEntryProhibitedException();
        if (topic.Revision != expectedRevision) throw new EditorialConflictException();
        if (requireEpisode && topic.Location.EpisodeId is null) throw new EditorialConflictException();
        if (topic.Location.EpisodeId is Guid source)
        {
            var actual = (await EpisodeService.Get(c, tx, source, ct))!;
            if (actual.Revision != sourceRevision) throw new EpisodeConflictException();
        }
        else if (sourceRevision is not null) throw new EpisodeConflictException();
        // Check the saved title before touching location, work ownership, or a virtual current slot.
        EditorialTitle.Validate(topic.Title, folder, observedCurrent is not null || (target is not null && target == slot.Id));
        DuplicateLinks? replacement = null;
        if (duplicateTarget is Guid targetId)
        {
            if ((await SqlDuplicateLinks.ExistingAsync(c, tx, [targetId], ct)).Length != 1)
                throw new KeyNotFoundException("The duplicate target no longer exists.");
            replacement = new(id, null, [targetId]);
        }
        if (observedCurrent is not null && target is null)
        {
            target = await EpisodeService.Insert(c, tx, ct);
            await Execute(c, tx, "UPDATE CurrentEpisode SET EpisodeId=@id WHERE Singleton=1", ct, ("id", target.ToString()));
        }
        var changesLocation = topic.Location.EpisodeId != target || topic.Location.Folder != folder;
        if (changesLocation)
        {
            await ApplyMovement(c, tx, topic, folder, target, ct, replacement);
            // Only Retry AI requires Parsing Errors as its source; a plain move back to Raw Input stays held.
            if (folder == SystemFolder.AiProcessing || folder == SystemFolder.RawInput && requiredSource == SystemFolder.ParsingErrors)
                await Execute(c, tx, "UPDATE ProcessingWork SET Stage='Waiting',UpdatedAt=UTC_TIMESTAMP(6) WHERE TopicId=@id AND Stage='AwaitingText'", ct, ("id", id.ToString()));
        }
        else if (replacement is not null)
        {
            await SqlDuplicateLinks.WriteAsync(c, tx, replacement, ct);
            await Execute(c, tx, "UPDATE Topics SET Revision=Revision+1 WHERE Id=@id", ct, ("id", id.ToString()));
        }
        if (regeneration != Regeneration.None)
            await Execute(c, tx, "UPDATE Topics SET FinalContent='',Title=@title,Revision=Revision+@increment WHERE Id=@id", ct,
                ("title", regeneration == Regeneration.TextAndTitle ? null : topic.Title), ("increment", changesLocation ? 0 : 1), ("id", id.ToString()));
        if (regeneration == Regeneration.TextAndTitle)
        {
            // Same-folder regeneration also invalidates the old attempt under the publisher's gate.
            if (!changesLocation) await SqlDuplicateLinks.ClearAsync(c, tx, id, ct);
            await Execute(c, tx, "UPDATE ProcessingWork SET AttemptId=NULL,LeaseUntil=NULL,RetryAt=NULL,Stage='Waiting',UpdatedAt=UTC_TIMESTAMP(6) WHERE TopicId=@id", ct, ("id", id.ToString()));
            await Execute(c, tx, "DELETE FROM PreparationStages WHERE TopicId=@id AND Stage IN ('Headline','Editorial')", ct, ("id", id.ToString()));
        }
        var result = (await TopicService.ReadTopic(c, tx, id, ct))!;
        await tx.CommitAsync(ct);
        return result;
    }

    internal static async Task ApplyMovement(MySqlConnection c, MySqlTransaction tx, Topic topic, SystemFolder? folder, Guid? target, CancellationToken ct,
        DuplicateLinks? replacement = null)
    {
        if (DuplicateLinks.IsRelevant(folder))
        {
            if (folder == SystemFolder.Duplicates && replacement is not { TargetIds.Length: > 0 })
            {
                // Resolve under the writer gate; a missing target does not make an ambiguous filing unambiguous.
                var previous = await SqlDuplicateLinks.ReadAsync(c, tx, topic, ct);
                if (previous is not { TargetIds.Length: 1 } || (await SqlDuplicateLinks.ExistingAsync(c, tx, previous.TargetIds, ct)).Length != 1)
                    throw new DuplicateTargetRequiredException();
                replacement = previous;
            }
            await SqlDuplicateLinks.WriteAsync(c, tx, replacement ?? new(topic.Id, null, []), ct);
        }
        else if (DuplicateLinks.IsRelevant(topic.Location.Folder) || folder == SystemFolder.AiProcessing)
            await SqlDuplicateLinks.ClearAsync(c, tx, topic.Id, ct);
        if (topic.Location.Folder == SystemFolder.Inbox && folder != SystemFolder.Inbox)
            await Execute(c, tx, "DELETE FROM InboxPositions WHERE TopicId=@id", ct, ("id", topic.Id.ToString()));
        if (topic.Location.Folder == SystemFolder.AiProcessing)
            await Execute(c, tx, "UPDATE ProcessingWork SET AttemptId=NULL,LeaseUntil=NULL,RetryAt=NULL,Stage='Cancelled',UpdatedAt=UTC_TIMESTAMP(6) WHERE TopicId=@id", ct, ("id", topic.Id.ToString()));
        long? order = target is null ? null : await NextOrder(c, tx, target.Value, ct);
        await Execute(c, tx, "UPDATE TopicLocations SET Folder=@folder,EpisodeId=@episode,EpisodeOrder=@position WHERE TopicId=@id", ct,
            ("folder", folder is null ? null : TopicService.FolderNames[(int)folder]), ("episode", target?.ToString()), ("position", order), ("id", topic.Id.ToString()));
        await Execute(c, tx, "UPDATE Topics SET Revision=Revision+1 WHERE Id=@id", ct, ("id", topic.Id.ToString()));
        foreach (var episode in new[] { topic.Location.EpisodeId, target }.OfType<Guid>().Distinct()) await Bump(c, tx, episode, ct);
    }

    public async Task<EpisodeContents> ReorderAsync(Episode observed, IReadOnlyList<Guid> topicIds, CancellationToken cancellationToken = default)
    {
        var ids = topicIds.ToArray(); // Detach caller-owned mutable collection before awaiting.
        if (ids.Distinct().Count() != ids.Length) throw new ArgumentException("Each member must occur once.", nameof(topicIds));
        await using var c = await Connect(cancellationToken);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await EpisodeService.LockCurrent(c, tx, cancellationToken);
        var episode = await EpisodeService.Get(c, tx, observed.Id, cancellationToken) ?? throw new KeyNotFoundException("Episode not found.");
        if (episode.Revision != observed.Revision || episode.IsCurrent != observed.IsCurrent) throw new EpisodeConflictException();
        var members = await ReadContents(c, tx, "EpisodeId=@value ORDER BY EpisodeOrder", episode.Id.ToString(), cancellationToken);
        if (members.Count != ids.Length || !members.Select(x => x.Id).ToHashSet().SetEquals(ids)) throw new EpisodeConflictException();
        foreach (var id in ids.OrderBy(x => x.ToString(), StringComparer.Ordinal)) await LockLocation(c, tx, id, cancellationToken);
        // Park beyond all existing positions before assigning compact positions, avoiding unique-key swaps.
        var start = await NextOrder(c, tx, episode.Id, cancellationToken);
        _ = checked(start + ids.Length);
        for (var i = 0; i < ids.Length; i++)
            await Execute(c, tx, "UPDATE TopicLocations SET EpisodeOrder=@position WHERE TopicId=@id", cancellationToken, ("position", start + i), ("id", ids[i].ToString()));
        for (var i = 0; i < ids.Length; i++)
        {
            await Execute(c, tx, "UPDATE TopicLocations SET EpisodeOrder=@position WHERE TopicId=@id", cancellationToken, ("position", i), ("id", ids[i].ToString()));
            await Execute(c, tx, "UPDATE Topics SET Revision=Revision+1 WHERE Id=@id", cancellationToken, ("id", ids[i].ToString()));
        }
        await Bump(c, tx, episode.Id, cancellationToken);
        var result = new EpisodeContents((await EpisodeService.Get(c, tx, episode.Id, cancellationToken))!, await ReadContents(c, tx, "EpisodeId=@value ORDER BY EpisodeOrder", episode.Id.ToString(), cancellationToken));
        await tx.CommitAsync(cancellationToken);
        return result;
    }

    private static async Task<IReadOnlyList<Topic>> ReadContents(MySqlConnection c, MySqlTransaction tx, string predicate, string value, CancellationToken ct)
        => await ReadTopics(c, tx, await ReadIds(c, tx, "SELECT TopicId FROM TopicLocations WHERE " + predicate, ct, ("value", value)), ct);

    private static async Task<List<Guid>> ReadIds(MySqlConnection c, MySqlTransaction tx, string query, CancellationToken ct,
        params (string Name, object? Value)[] values)
    {
        var ids = new List<Guid>();
        await using (var cmd = Command(c, tx, query, values))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetGuid(0));
        return ids;
    }

    private static async Task<IReadOnlyList<Topic>> ReadTopics(MySqlConnection c, MySqlTransaction tx, List<Guid> ids, CancellationToken ct)
    {
        var topics = new List<Topic>(ids.Count);
        foreach (var id in ids) topics.Add((await TopicService.ReadTopic(c, tx, id, ct))!);
        return topics.AsReadOnly();
    }
    internal static async Task LockLocation(MySqlConnection c, MySqlTransaction tx, Guid id, CancellationToken ct)
    {
        await using var cmd = Command(c, tx, "SELECT TopicId FROM TopicLocations WHERE TopicId=@id FOR UPDATE", ("id", id.ToString()));
        if (await cmd.ExecuteScalarAsync(ct) is null) throw new KeyNotFoundException("Topic not found.");
    }
    private static async Task<long> NextOrder(MySqlConnection c, MySqlTransaction tx, Guid id, CancellationToken ct)
    {
        await using var cmd = Command(c, tx, "SELECT MAX(EpisodeOrder) FROM TopicLocations WHERE EpisodeId=@id", ("id", id.ToString()));
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? 0 : checked(Convert.ToInt64(value) + 1);
    }
    private static Task Bump(MySqlConnection c, MySqlTransaction tx, Guid id, CancellationToken ct)
        => Execute(c, tx, "UPDATE EpisodeRevisions SET Revision=Revision+1 WHERE EpisodeId=@id", ct, ("id", id.ToString()));
    private static void ValidateFolder(SystemFolder folder) { if (!Enum.IsDefined(folder)) throw new ArgumentOutOfRangeException(nameof(folder)); }
    private async Task<MySqlConnection> Connect(CancellationToken ct)
    {
        var c = new MySqlConnection(connectionString);
        try { await c.OpenAsync(ct); return c; } catch { await c.DisposeAsync(); throw; }
    }
    private static MySqlCommand Command(MySqlConnection c, MySqlTransaction tx, string sql, params (string Name, object? Value)[] values)
    {
        var cmd = new MySqlCommand(sql, c, tx);
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }
    private static async Task Execute(MySqlConnection c, MySqlTransaction tx, string sql, CancellationToken ct, params (string Name, object? Value)[] values)
    {
        await using var cmd = Command(c, tx, sql, values);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
