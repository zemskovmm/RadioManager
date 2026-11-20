using MySqlConnector;

namespace RadioManager.Backend;

public class SqlTeamAccessStore(string connectionString, TeamAccess seed) : ITeamAccessStore
{
    private readonly TeamAccess bootstrap = TeamAccessPolicy.CopySeed(seed);

    public async Task<TeamAccess> ReadAsync(CancellationToken ct = default)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return TeamAccessPolicy.Merge(bootstrap, await ReadDeltasAsync(connection, null, ct));
    }

    public async Task ChangeAsync(string actorEmail, string channel, string identifier, string? internalName, bool grant, CancellationToken ct = default)
    {
        var edit = TeamAccessPolicy.Parse(channel, identifier, internalName, grant);
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // The singleton is also the writer lock. First-time writers contend on the
        // same primary key; a refused change rolls back a newly inserted row too.
        await using (var reserve = new MySqlCommand("INSERT INTO TeamAccessState (Id,Deltas) VALUES (1,@empty) ON DUPLICATE KEY UPDATE Id=Id", connection, transaction))
        {
            reserve.Parameters.AddWithValue("empty", TeamAccessPolicy.Encode(TeamAccessDeltas.Empty()));
            await reserve.ExecuteNonQueryAsync(ct);
        }
        var deltas = await ReadDeltasAsync(connection, transaction, ct);
        if (TeamAccessPolicy.Change(bootstrap, deltas, actorEmail, edit))
        {
            await using var update = new MySqlCommand("UPDATE TeamAccessState SET Deltas=@deltas WHERE Id=1", connection, transaction);
            update.Parameters.AddWithValue("deltas", TeamAccessPolicy.Encode(deltas));
            await update.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    private static async Task<TeamAccessDeltas> ReadDeltasAsync(MySqlConnection connection, MySqlTransaction? transaction, CancellationToken ct)
    {
        const string read = "SELECT Deltas FROM TeamAccessState WHERE Id=1";
        await using var command = new MySqlCommand(transaction is null ? read : read + " FOR UPDATE", connection, transaction);
        return (await command.ExecuteScalarAsync(ct)) switch
        {
            string value => TeamAccessPolicy.Decode(value),
            null when transaction is null => TeamAccessDeltas.Empty(),
            _ => throw new InvalidDataException("Invalid stored team access."),
        };
    }
}
