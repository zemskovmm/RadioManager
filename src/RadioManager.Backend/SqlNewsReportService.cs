using System.Data;
using MySqlConnector;

namespace RadioManager.Backend;

public sealed class SqlNewsReportService(string connectionString) : INewsReportService
{
    public async Task<string?> GenerateAsync(Guid episodeId, CancellationToken ct = default, IReadOnlyDictionary<Guid, ReportHeadlineChoice>? reviewed = null)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var episode = await CompositionService.ReadEpisodeAsync(connection, tx, episodeId, ct);
        var headlines = new Dictionary<Guid, ReportHeadline>();
        await using var cmd = new MySqlCommand("SELECT h.TopicId,h.TitleHash,h.IncludeTitle FROM ReportHeadlines h JOIN TopicLocations l ON l.TopicId=h.TopicId WHERE l.EpisodeId=@id", connection, tx);
        cmd.Parameters.AddWithValue("id", episodeId.ToString());
        await using (var row = await cmd.ExecuteReaderAsync(ct))
            while (await row.ReadAsync(ct)) { var id = row.GetGuid(0); headlines.Add(id, new(id, row.GetString(1), row.GetBoolean(2))); }
        var wording = await ReadWordingAsync(connection, tx, ct);
        await tx.CommitAsync(ct);
        return wording.Format(episode, headlines, reviewed);
    }

    public async Task<NewsReportWording> GetWordingAsync(CancellationToken ct = default)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return await ReadWordingAsync(connection, null, ct);
    }

    private static async Task<NewsReportWording> ReadWordingAsync(MySqlConnection connection, MySqlTransaction? tx, CancellationToken ct)
    {
        await using var command = new MySqlCommand("SELECT Opening,Closing,Revision FROM NewsReportWording WHERE Id=1", connection, tx);
        await using var row = await command.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct) ? new(row.GetString(0), row.GetString(1), row.GetInt64(2)) : NewsReportWording.Default;
    }

    public async Task<NewsReportWording> SaveWordingAsync(NewsReportWording edit, CancellationToken ct = default)
    {
        var saved = edit.NextRevision();
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(ct);
        var sql = edit.Revision == 0 ? "INSERT INTO NewsReportWording (Id,Opening,Closing,Revision) VALUES (1,@opening,@closing,1)"
            : "UPDATE NewsReportWording SET Opening=@opening,Closing=@closing,Revision=Revision+1 WHERE Id=1 AND Revision=@revision";
        await using var command = new MySqlCommand(sql, connection);
        command.Parameters.AddWithValue("opening", saved.Opening);
        command.Parameters.AddWithValue("closing", saved.Closing);
        command.Parameters.AddWithValue("revision", edit.Revision);
        try { if (await command.ExecuteNonQueryAsync(ct) != 1) throw new NewsReportWordingConflictException(); }
        catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry) { throw new NewsReportWordingConflictException(); }
        return saved;
    }
}
