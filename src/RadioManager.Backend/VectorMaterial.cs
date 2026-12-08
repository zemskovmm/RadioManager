using System.Data;
using System.Text.Json;
using MySqlConnector;

namespace RadioManager.Backend;

internal sealed record VectorMaterialSnapshot(string Hash, string Text);
internal static class VectorMaterial
{
    // Qdrant caps raw nearest points before SQL can validate them. Fence the old generation
    // before querying so filename-derived predecessors cannot crowd out clean semantic matches.
    internal static string GenerationRepresentation(VectorOptions options) => VectorOptions.Hash(options.Identity + "/written-original-v1");

    internal static async Task<VectorMaterialSnapshot?> ReadAsync(MySqlConnection connection, MySqlTransaction? transaction,
        string key, VectorOptions options, CancellationToken ct, bool forShare = false)
    {
        var topic = key.StartsWith("t:", StringComparison.Ordinal);
        if (topic && transaction is null)
        {
            await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            var material = await ReadAsync(connection, snapshot, key, options, ct);
            await snapshot.CommitAsync(ct);
            return material;
        }
        // Bound database responses before allocating long fields; oversized records remain explicitly incomplete.
        var fields = topic ? new[] { "Title", "OriginalContent", "FinalContent", "Source" } : new[] { "Theme", "CAST(BroadcastDate AS CHAR)", "CAST(Aired AS CHAR)", "CAST((SELECT EpisodeId=Episodes.Id FROM CurrentEpisode WHERE Singleton=1) AS CHAR)" };
        var sql = "SELECT " + string.Join(',', fields.Select(f => $"LEFT(COALESCE({f},''),@bound)")) + (topic ? ",SourceUniqueId FROM Topics" : " FROM Episodes") + " WHERE Id=@id";
        await using var command = new MySqlCommand(sql, connection, transaction) { CommandTimeout = 10 };
        command.Parameters.AddWithValue("bound", options.MaximumMaterialCharacters + 1);
        command.Parameters.AddWithValue("id", key[2..]);
        if (forShare) command.CommandText += " FOR SHARE";
        string[] values; string? sourceUniqueId;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            values = Enumerable.Range(0, fields.Length).Select(reader.GetString).ToArray();
            sourceUniqueId = !topic || reader.IsDBNull(4) ? null : reader.GetString(4);
        }
        if (values.Sum(v => (long)v.Length) > options.MaximumMaterialCharacters) throw new VectorMaterialLimitException();
        if (topic && values[1].Length > 0)
            values[1] = await TextSearchService.ProjectOriginalAsync(connection, transaction!, key[2..], values[1], sourceUniqueId, ct, forShare);
        var labels = topic ? new[] { "Title", "Original text", "Prepared text", "Source" } : new[] { "Theme", "Broadcast date", "Aired", "Current episode" };
        var text = (topic ? "Topic" : "Episode") + "\n" + string.Join("\n", values.Select((v, i) => labels[i] + ": " + v));
        return new(VectorOptions.Hash(JsonSerializer.Serialize(new { Kind = topic ? "topic" : "episode", Fields = values })), text);
    }
}
