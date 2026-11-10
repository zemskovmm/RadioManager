using System.Text.Json;
using MySqlConnector;

namespace RadioManager.Backend;

internal sealed record VectorMaterialSnapshot(string Hash, string Text);
internal static class VectorMaterial
{
    internal static async Task<VectorMaterialSnapshot?> ReadAsync(MySqlConnection connection, MySqlTransaction? transaction,
        string key, VectorOptions options, CancellationToken ct, bool forShare = false)
    {
        var topic = key.StartsWith("t:", StringComparison.Ordinal);
        // Bound database responses before allocating long fields; oversized records remain explicitly incomplete.
        var fields = topic ? new[] { "Title", "OriginalContent", "FinalContent", "Source" } : new[] { "Theme", "CAST(BroadcastDate AS CHAR)", "CAST(Aired AS CHAR)", "CAST((SELECT EpisodeId=Episodes.Id FROM CurrentEpisode WHERE Singleton=1) AS CHAR)" };
        var sql = "SELECT " + string.Join(',', fields.Select(f => $"LEFT(COALESCE({f},''),@bound)")) + " FROM " + (topic ? "Topics" : "Episodes") + " WHERE Id=@id";
        await using var command = new MySqlCommand(sql, connection, transaction) { CommandTimeout = 10 };
        command.Parameters.AddWithValue("bound", options.MaximumMaterialCharacters + 1);
        command.Parameters.AddWithValue("id", key[2..]);
        if (forShare) command.CommandText += " FOR SHARE";
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var values = Enumerable.Range(0, fields.Length).Select(reader.GetString).ToArray();
        if (values.Sum(v => (long)v.Length) > options.MaximumMaterialCharacters) throw new VectorMaterialLimitException();
        var labels = topic ? new[] { "Title", "Original text", "Prepared text", "Source" } : new[] { "Theme", "Broadcast date", "Aired", "Current episode" };
        var text = (topic ? "Topic" : "Episode") + "\n" + string.Join("\n", values.Select((v, i) => labels[i] + ": " + v));
        return new(VectorOptions.Hash(JsonSerializer.Serialize(new { Kind = topic ? "topic" : "episode", Fields = values })), text);
    }
}
