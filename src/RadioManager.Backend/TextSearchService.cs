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
    private const int ComparisonPageSize = 100;
    private const string HasAttachments = "EXISTS (SELECT 1 FROM TopicAttachments a WHERE a.TopicId=t.Id)";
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
        var query = await ReadSubjectQueryAsync(connection, transaction, subjectTopicId, cancellationToken);
        var result = await SearchCoreAsync(Tokens(query), subjectTopicId, limit, 0, cancellationToken, connection, transaction);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    internal Task<TextSearchResults> SearchCandidatesAsync(string query, Guid subject, int limit, CancellationToken ct)
        => SearchCoreAsync(Tokens(query), subject, limit, 0, ct);

    internal Task<TextSearchResults> SearchSnapshotAsync(string query, int limit, bool topicsOnly, MySqlConnection connection, MySqlTransaction transaction, CancellationToken ct, Guid? exclude = null)
        => SearchCoreAsync(Tokens(query), exclude, limit, 0, ct, connection, transaction, topicsOnly);

    internal static async Task<string> ReadSubjectQueryAsync(MySqlConnection connection, MySqlTransaction transaction, Guid id, CancellationToken ct)
    {
        await using var command = new MySqlCommand($"SELECT LEFT(CONCAT_WS(' ',Title,OriginalContent,FinalContent,Source),16385),{HasAttachments} FROM Topics t WHERE Id=@id", connection, transaction) { CommandTimeout = 10 };
        command.Parameters.AddWithValue("id", id.ToString());
        await using (var row = await command.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct)) throw new KeyNotFoundException("Topic not found.");
            if (!row.GetBoolean(1)) return row.GetString(0);
        }
        var topic = await TopicService.ReadTopic(connection, transaction, id, ct) ?? throw new KeyNotFoundException("Topic not found.");
        var original = PreparationInput.SearchOriginal(topic);
        var query = topic.Title is null ? string.Join(' ', original, topic.FinalContent, topic.Source)
            : string.Join(' ', topic.Title, original, topic.FinalContent, topic.Source);
        return query[..Math.Min(query.Length, 16385)];
    }

    internal static async Task<string> ProjectOriginalAsync(MySqlConnection connection, MySqlTransaction transaction,
        string topicId, string original, string? sourceUniqueId, CancellationToken ct, bool forShare = false)
    {
        var pictures = new PreparationInput.PictureReferences();
        var sql = $"SELECT Kind,MediaType,FileName,{TopicService.NoPhotoFilenameAppendedSql} FROM TopicAttachments WHERE TopicId=@id" + (forShare ? " FOR SHARE" : "");
        await using var command = new MySqlCommand(sql, connection, transaction) { CommandTimeout = 10 };
        command.Parameters.AddWithValue("id", topicId);
        await using var row = await command.ExecuteReaderAsync(ct);
        while (await row.ReadAsync(ct))
            pictures.Add(Enum.Parse<AttachmentKind>(row.GetString(0)), row.GetString(1), row.GetString(2), row.GetBoolean(3));
        return PreparationInput.SearchOriginal(original, sourceUniqueId, pictures);
    }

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
            var result = await SearchCoreAsync(tokens, exclude, limit, offset, ct, connection, transaction, topicsOnly);
            await transaction.CommitAsync(ct);
            return result;
        }
        string[] fields = ["t.Title", "t.OriginalContent", "t.FinalContent", "t.Source", "e.Theme", "CAST(e.BroadcastDate AS CHAR)"];
        string Match(string field) => "(" + string.Join(" OR ", tokens.Select((_, i) => $"{field} COLLATE utf8mb4_0900_ai_ci LIKE @p{i} ESCAPE '='")) + ")";
        var expressions = fields.Select(Match).ToArray();
        var score = string.Join(" + ", expressions.Select(x => $"IF({x},1,0)"));
        // One consistent InnoDB snapshot covers text, location, and current-episode identity.
        var select = $"SELECT t.Id,e.Id,t.Title,l.Folder,l.EpisodeOrder,e.Theme,e.BroadcastDate,(ce.EpisodeId=e.Id),{string.Join(",", expressions)},({score}) AS Score";
        const string from = " FROM Topics t JOIN TopicLocations l ON l.TopicId=t.Id LEFT JOIN Episodes e ON e.Id=l.EpisodeId JOIN CurrentEpisode ce ON ce.Singleton=1";
        var matches = "(" + string.Join(" OR ", expressions) + ")";
        void BindPatterns(MySqlCommand command)
        {
            for (var i = 0; i < tokens.Length; i++) command.Parameters.AddWithValue("p" + i, "%" + tokens[i].Replace("=", "==").Replace("%", "=%").Replace("_", "=_") + "%");
        }

        if (exclude is null)
        {
            var sql = select + from + $" WHERE {matches}" +
                (!topicsOnly ? $" UNION ALL SELECT NULL,e.Id,NULL,NULL,NULL,e.Theme,e.BroadcastDate,(ce.EpisodeId=e.Id),0,0,0,0,{expressions[4]},{expressions[5]},(IF({expressions[4]},1,0)+IF({expressions[5]},1,0)) AS Score FROM Episodes e JOIN CurrentEpisode ce ON ce.Singleton=1 WHERE ({expressions[4]} OR {expressions[5]})" : "") +
                " ORDER BY Score DESC, 1, 2 LIMIT @limit OFFSET @offset";
            await using var command = new MySqlCommand(sql, existingConnection, existingTransaction);
            BindPatterns(command); command.Parameters.AddWithValue("limit", limit); command.Parameters.AddWithValue("offset", offset);
            var hits = new List<TextSearchHit>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) hits.Add(ReadHit(reader));
            return new(hits.AsReadOnly());
        }

        // The raw score is an upper bound: removing picture-only lines cannot add a search term.
        // Seek past raw matches until unseen rows cannot beat the corrected top results. A raw
        // top-100 followed by filtering would allow attachment labels to hide real matches.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var ranked = new List<(TextSearchHit Hit, string Key)>();
        var lastScore = int.MaxValue; var lastKey = "";
        try
        {
            while (true)
            {
                var sql = select + $",IF({expressions[1]},{HasAttachments},0),CONCAT(t.Id,'')" + from +
                    $" WHERE t.Id<>@exclude AND {matches} AND (({score})<@lastScore OR (({score})=@lastScore AND t.Id>@lastKey))" +
                    " ORDER BY Score DESC,t.Id LIMIT @page";
                await using var command = new MySqlCommand(sql, existingConnection, existingTransaction);
                BindPatterns(command); command.Parameters.AddWithValue("exclude", exclude.Value.ToString());
                command.Parameters.AddWithValue("lastKey", lastKey); command.Parameters.AddWithValue("lastScore", lastScore);
                command.Parameters.AddWithValue("page", ComparisonPageSize);
                var batch = new List<(TextSearchHit Hit, bool CheckOriginal, string Key)>();
                await using (var reader = await command.ExecuteReaderAsync(token))
                    while (await reader.ReadAsync(token)) batch.Add((ReadHit(reader), reader.GetBoolean(15), reader.GetString(16)));

                foreach (var (raw, checkOriginal, key) in batch)
                {
                    var hit = raw;
                    if (checkOriginal)
                    {
                        string original; string? sourceId;
                        await using (var originalQuery = new MySqlCommand("SELECT OriginalContent,SourceUniqueId FROM Topics WHERE Id=@id", existingConnection, existingTransaction))
                        {
                            originalQuery.Parameters.AddWithValue("id", key);
                            await using var row = await originalQuery.ExecuteReaderAsync(token);
                            if (!await row.ReadAsync(token)) throw new InvalidDataException("Comparison material is missing from the search snapshot.");
                            original = row.GetString(0); sourceId = row.IsDBNull(1) ? null : row.GetString(1);
                        }
                        var written = await ProjectOriginalAsync(existingConnection, existingTransaction!, key, original, sourceId, token);
                        if (written != original)
                        {
                            // Keep MySQL's native collation and LIKE behavior for the projected field as well.
                            await using var match = new MySqlCommand("SELECT " + Match("CONVERT(@written USING utf8mb4)"), existingConnection, existingTransaction);
                            BindPatterns(match); match.Parameters.AddWithValue("written", written);
                            if (!Convert.ToBoolean(await match.ExecuteScalarAsync(token)))
                                hit = hit with { Score = hit.Score - 1, MatchedFields = hit.MatchedFields.Where(f => f != "original").ToArray() };
                        }
                    }
                    if (hit.Score > 0) ranked.Add((hit, key));
                }
                ranked = ranked.OrderByDescending(row => row.Hit.Score).ThenBy(row => row.Key, StringComparer.Ordinal).Take(limit).ToList();
                if (batch.Count < ComparisonPageSize) break;
                (lastScore, lastKey) = (batch[^1].Hit.Score, batch[^1].Key);
                if (ranked.Count == limit && (ranked[^1].Hit.Score > lastScore ||
                    (ranked[^1].Hit.Score == lastScore && string.CompareOrdinal(ranked[^1].Key, lastKey) <= 0))) break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("Text comparison exceeded its query deadline."); }
        return new(ranked.Select(row => row.Hit).ToArray());
    }

    private static readonly string[] FieldNames = ["title", "original", "prepared", "source", "episode theme", "episode date"];
    private static TextSearchHit ReadHit(MySqlDataReader reader)
    {
        var episode = reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1);
        var location = reader.IsDBNull(0) ? null : new TopicLocation(reader.IsDBNull(3) ? null : (SystemFolder)Array.IndexOf(TopicService.FolderNames, reader.GetString(3)), episode, reader.IsDBNull(4) ? null : reader.GetInt64(4));
        var matched = Enumerable.Range(0, FieldNames.Length).Where(i => !reader.IsDBNull(8 + i) && reader.GetBoolean(8 + i)).Select(i => FieldNames[i]).ToArray();
        return new(reader.IsDBNull(0) ? null : reader.GetGuid(0), episode, reader.IsDBNull(2) ? null : reader.GetString(2), location,
            reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : DateOnly.FromDateTime(reader.GetDateTime(6)),
            episode is null ? null : !reader.IsDBNull(7) && reader.GetBoolean(7), matched, reader.GetInt32(14));
    }
}
