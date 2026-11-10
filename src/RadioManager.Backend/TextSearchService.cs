using System.Data;
using System.Text.RegularExpressions;
using MySqlConnector;

namespace RadioManager.Backend;

// Text-only evidence is not a duplicate decision or a complete semantic check.
public sealed record TextSearchHit(Guid? TopicId, Guid? EpisodeId, string? Title, TopicLocation? Location,
    string? EpisodeTheme, DateOnly? EpisodeDate, bool? EpisodeIsCurrent, IReadOnlyList<string> MatchedFields, int Score);
public sealed record TextSearchResults(IReadOnlyList<TextSearchHit> Hits, bool SemanticCoverageComplete = false);

public sealed class TextSearchService(string connectionString)
{
    internal HybridSearchService TextualRetrieval() => new(connectionString);
    public async Task<TextSearchResults> SearchAsync(string query, int limit = 25, int offset = 0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return await SearchCoreAsync(Tokens(query), null, limit, offset, cancellationToken);
    }

    public async Task<TextSearchResults> SimilarityCandidatesAsync(Guid subjectTopicId, int limit = 25, CancellationToken cancellationToken = default)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await using var command = new MySqlCommand("SELECT CONCAT_WS(' ',Title,OriginalContent,FinalContent,Source) FROM Topics WHERE Id=@id", connection, transaction);
        command.Parameters.AddWithValue("id", subjectTopicId.ToString());
        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is null) throw new KeyNotFoundException("Topic not found.");
        var result = await SearchCoreAsync(Tokens((string)value), subjectTopicId, limit, 0, cancellationToken, connection, transaction);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    internal Task<TextSearchResults> SearchCandidatesAsync(string query, Guid subject, int limit, CancellationToken ct)
        => SearchCoreAsync(Tokens(query), subject, limit, 0, ct);

    internal Task<TextSearchResults> SearchSnapshotAsync(string query, int limit, bool topicsOnly, MySqlConnection connection, MySqlTransaction transaction, CancellationToken ct, Guid? exclude = null)
        => SearchCoreAsync(Tokens(query), exclude, limit, 0, ct, connection, transaction, topicsOnly);

    private static string[] Tokens(string text) => Regex.Matches(text[..Math.Min(text.Length, 16384)], @"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)
        .Select(m => m.Value).Where(s => s.Length is >= 2 and <= 128).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();

    private async Task<TextSearchResults> SearchCoreAsync(string[] tokens, Guid? exclude, int limit, int offset, CancellationToken ct,
        MySqlConnection? existingConnection = null, MySqlTransaction? existingTransaction = null, bool topicsOnly = false)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        if (offset is < 0 or > 10000) throw new ArgumentOutOfRangeException(nameof(offset));
        if (tokens.Length == 0) return new([]);
        if (existingConnection is null)
        {
            await using var connection = new MySqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            var result = await SearchCoreAsync(tokens, exclude, limit, offset, ct, connection, transaction);
            await transaction.CommitAsync(ct);
            return result;
        }
        string[] fields = ["t.Title", "t.OriginalContent", "t.FinalContent", "t.Source", "e.Theme", "CAST(e.BroadcastDate AS CHAR)"];
        var expressions = fields.Select(f => "(" + string.Join(" OR ", tokens.Select((_, i) => $"{f} COLLATE utf8mb4_0900_ai_ci LIKE @p{i} ESCAPE '='")) + ")").ToArray();
        var score = string.Join(" + ", expressions.Select(x => $"IF({x},1,0)"));
        // One consistent InnoDB snapshot covers text, location, and current-episode identity.
        var sql = $"SELECT t.Id,e.Id,t.Title,l.Folder,l.EpisodeOrder,e.Theme,e.BroadcastDate,(ce.EpisodeId=e.Id),{string.Join(",", expressions)},({score}) AS Score " +
            "FROM Topics t JOIN TopicLocations l ON l.TopicId=t.Id LEFT JOIN Episodes e ON e.Id=l.EpisodeId JOIN CurrentEpisode ce ON ce.Singleton=1 " +
            $"WHERE (@exclude IS NULL OR t.Id<>@exclude) AND ({string.Join(" OR ", expressions)}) " +
            (exclude is null && !topicsOnly ? $" UNION ALL SELECT NULL,e.Id,NULL,NULL,NULL,e.Theme,e.BroadcastDate,(ce.EpisodeId=e.Id),0,0,0,0,{expressions[4]},{expressions[5]},(IF({expressions[4]},1,0)+IF({expressions[5]},1,0)) AS Score FROM Episodes e JOIN CurrentEpisode ce ON ce.Singleton=1 WHERE ({expressions[4]} OR {expressions[5]})" : "") +
            " ORDER BY Score DESC, 1, 2 LIMIT @limit OFFSET @offset";
        await using var command = new MySqlCommand(sql, existingConnection, existingTransaction);
        for (var i = 0; i < tokens.Length; i++) command.Parameters.AddWithValue("p" + i, "%" + tokens[i].Replace("=", "==").Replace("%", "=%").Replace("_", "=_") + "%");
        command.Parameters.AddWithValue("exclude", exclude?.ToString()); command.Parameters.AddWithValue("limit", limit); command.Parameters.AddWithValue("offset", offset);
        var hits = new List<TextSearchHit>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        string[] names = ["title", "original", "prepared", "source", "episode theme", "episode date"];
        while (await reader.ReadAsync(ct))
        {
            var episode = reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1);
            var location = reader.IsDBNull(0) ? null : new TopicLocation(reader.IsDBNull(3) ? null : (SystemFolder)Array.IndexOf(TopicService.FolderNames, reader.GetString(3)), episode, reader.IsDBNull(4) ? null : reader.GetInt64(4));
            var matched = Enumerable.Range(0, names.Length).Where(i => !reader.IsDBNull(8 + i) && reader.GetBoolean(8 + i)).Select(i => names[i]).ToArray();
            hits.Add(new(reader.IsDBNull(0) ? null : reader.GetGuid(0), episode, reader.IsDBNull(2) ? null : reader.GetString(2), location,
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : DateOnly.FromDateTime(reader.GetDateTime(6)),
                episode is null ? null : !reader.IsDBNull(7) && reader.GetBoolean(7), matched, reader.GetInt32(14)));
        }
        return new(hits.AsReadOnly());
    }
}
