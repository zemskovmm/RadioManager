using System.Data;
using MySqlConnector;

namespace RadioManager.Backend;

public sealed class EpisodeService(string connectionString, TimeProvider? timeProvider = null) : IEpisodeService
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private const string Projection = "e.Id,e.BroadcastDate,e.Theme,e.Aired,COALESCE(r.Revision,1),c.EpisodeId IS NOT NULL";
    private const string Joins = " FROM Episodes e LEFT JOIN EpisodeRevisions r ON r.EpisodeId=e.Id LEFT JOIN CurrentEpisode c ON c.EpisodeId=e.Id";

    public async Task<CurrentEpisode> GetCurrentAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await Connect(cancellationToken);
        await using var command = Command(connection, null,
            "SELECT c.Generation,e.Id,e.BroadcastDate,e.Theme,e.Aired,COALESCE(r.Revision,1),e.Id IS NOT NULL FROM CurrentEpisode c LEFT JOIN Episodes e ON e.Id=c.EpisodeId LEFT JOIN EpisodeRevisions r ON r.EpisodeId=e.Id WHERE c.Singleton=1");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Apply schema migrations first.");
        return new(reader.GetInt64(0), reader.IsDBNull(1) ? null : Read(reader, 1));
    }

    public async Task<Episode?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await Connect(cancellationToken);
        return await Get(connection, null, id, cancellationToken);
    }

    // Persisted current first, then historical date descending (undated last), UUID ascending for ties.
    public async Task<IReadOnlyList<Episode>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await Connect(cancellationToken);
        await using var command = Command(connection, null, "SELECT " + Projection + Joins + " ORDER BY (c.EpisodeId IS NOT NULL) DESC,e.BroadcastDate DESC,e.Id ASC");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<Episode>();
        while (await reader.ReadAsync(cancellationToken)) result.Add(Read(reader));
        return result.AsReadOnly();
    }

    public async Task<EpisodeCreation> CreateCurrentAsync(long expectedGeneration, CancellationToken cancellationToken = default)
    {
        await using var connection = await Connect(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var slot = await LockCurrent(connection, transaction, cancellationToken);
        if (slot.Generation != expectedGeneration) throw new EpisodeConflictException();
        var created = slot.Id is null;
        var id = slot.Id ?? await Insert(connection, transaction, cancellationToken);
        if (created)
        {
            await using var command = Command(connection, transaction, "UPDATE CurrentEpisode SET EpisodeId=@id WHERE Singleton=1", ("id", id.ToString()));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        var episode = (await Get(connection, transaction, id, cancellationToken))!;
        await transaction.CommitAsync(cancellationToken);
        return new(episode, created);
    }

    public async Task<Episode> SaveVirtualCurrentAsync(CurrentEpisode observed, DateOnly? date, string? theme, bool aired, CancellationToken cancellationToken = default)
    {
        await using var connection = await Connect(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var slot = await LockCurrent(connection, transaction, cancellationToken);
        if (observed.Episode is not null || slot.Generation != observed.Generation || slot.Id is not null) throw new EpisodeConflictException();
        var id = await Insert(connection, transaction, cancellationToken);
        await using (var command = Command(connection, transaction, "UPDATE CurrentEpisode SET EpisodeId=@id WHERE Singleton=1", ("id", id.ToString())))
            await command.ExecuteNonQueryAsync(cancellationToken);
        var episode = (await Get(connection, transaction, id, cancellationToken))!;
        var saved = await Save(connection, transaction, episode, new(episode.Revision, date, theme, aired), true, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    public async Task<Episode> SaveAsync(Guid id, EditEpisode edit, CancellationToken cancellationToken = default)
    {
        await using var connection = await Connect(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var slot = await LockCurrent(connection, transaction, cancellationToken);
        var episode = await Get(connection, transaction, id, cancellationToken) ?? throw new KeyNotFoundException("Episode not found.");
        if (episode.Revision != edit.ExpectedRevision) throw new EpisodeConflictException();
        var saved = await Save(connection, transaction, episode, edit, slot.Id == id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    // The entire observed slot is required: an old virtual action must never target a newly persisted episode.
    public async Task<EpisodeAiring> AirCurrentAsync(CurrentEpisode observed, CancellationToken cancellationToken = default)
    {
        await using var connection = await Connect(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var slot = await LockCurrent(connection, transaction, cancellationToken);
        if (slot.Generation != observed.Generation || slot.Id != observed.Episode?.Id) throw new EpisodeConflictException();
        var id = slot.Id ?? await Insert(connection, transaction, cancellationToken);
        var episode = (await Get(connection, transaction, id, cancellationToken))!;
        if (observed.Episode is not null && episode.Revision != observed.Episode.Revision) throw new EpisodeConflictException();
        var saved = await Save(connection, transaction, episode, new(episode.Revision, episode.BroadcastDate, episode.Theme, true), true, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(saved, new(slot.Generation + 1, null));
    }

    private async Task<Episode> Save(MySqlConnection connection, MySqlTransaction transaction, Episode episode, EditEpisode edit, bool current, CancellationToken cancellationToken)
    {
        var date = edit.BroadcastDate;
        if (edit.Aired && date is null) date = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        await using (var revision = Command(connection, transaction, "INSERT IGNORE INTO EpisodeRevisions (EpisodeId) VALUES (@id)", ("id", episode.Id.ToString())))
            await revision.ExecuteNonQueryAsync(cancellationToken);
        await using (var command = Command(connection, transaction, "UPDATE Episodes SET BroadcastDate=@date,Theme=@theme,Aired=@aired WHERE Id=@id", ("date", date?.ToDateTime(TimeOnly.MinValue)), ("theme", edit.Theme), ("aired", edit.Aired), ("id", episode.Id.ToString())))
            await command.ExecuteNonQueryAsync(cancellationToken);
        await using (var command = Command(connection, transaction, "UPDATE EpisodeRevisions SET Revision=Revision+1 WHERE EpisodeId=@id AND Revision=@revision", ("id", episode.Id.ToString()), ("revision", edit.ExpectedRevision)))
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) throw new EpisodeConflictException();
        if (current && edit.Aired)
        {
            await using var rollover = Command(connection, transaction, "UPDATE CurrentEpisode SET EpisodeId=NULL,Generation=Generation+1 WHERE Singleton=1");
            await rollover.ExecuteNonQueryAsync(cancellationToken);
        }
        return new(episode.Id, date, edit.Theme, edit.Aired, episode.Revision + 1, current && !edit.Aired);
    }

    internal static async Task<Guid> Insert(MySqlConnection connection, MySqlTransaction transaction, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        await using (var command = Command(connection, transaction, "INSERT INTO Episodes (Id) VALUES (@id)", ("id", id.ToString())))
            await command.ExecuteNonQueryAsync(cancellationToken);
        await using (var command = Command(connection, transaction, "INSERT INTO EpisodeRevisions (EpisodeId) VALUES (@id)", ("id", id.ToString())))
            await command.ExecuteNonQueryAsync(cancellationToken);
        return id;
    }
    internal static async Task<(long Generation, Guid? Id)> LockCurrent(MySqlConnection connection, MySqlTransaction transaction, CancellationToken cancellationToken)
    {
        // All episode writers acquire this durable row first, then metadata. No process-local pointer or lock.
        await using var command = Command(connection, transaction, "SELECT Generation,EpisodeId FROM CurrentEpisode WHERE Singleton=1 FOR UPDATE");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Apply schema migrations first.");
        return (reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetGuid(1));
    }
    internal static async Task<Episode?> Get(MySqlConnection connection, MySqlTransaction? transaction, Guid id, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, "SELECT " + Projection + Joins + " WHERE e.Id=@id", ("id", id.ToString()));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }
    private static Episode Read(MySqlDataReader reader, int offset = 0) => new(reader.GetGuid(offset), reader.IsDBNull(offset + 1) ? null : DateOnly.FromDateTime(reader.GetDateTime(offset + 1)), reader.IsDBNull(offset + 2) ? null : reader.GetString(offset + 2), reader.GetBoolean(offset + 3), reader.GetInt64(offset + 4), reader.GetBoolean(offset + 5));
    private async Task<MySqlConnection> Connect(CancellationToken cancellationToken)
    {
        var connection = new MySqlConnection(connectionString);
        try { await connection.OpenAsync(cancellationToken); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }
    private static MySqlCommand Command(MySqlConnection connection, MySqlTransaction? transaction, string sql, params (string Name, object? Value)[] values)
    {
        var command = new MySqlCommand(sql, connection, transaction);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
}
