using System.Data;
using System.Security.Cryptography;
using System.Text;
using MySqlConnector;

namespace RadioManager.Backend;

public sealed record HybridSearchHit(TextSearchHit Material, double Rank, double? SemanticScore);
public sealed record HybridSearchDiagnostics(string SemanticAvailability, bool SemanticCoverageComplete,
    bool CandidatesBounded, bool QueryTruncated, int RejectedPoints, string Coverage = "Current complete coverage is unproven; inserts, edits and undiscovered material may be absent.");
public sealed record HybridSearchResults(IReadOnlyList<HybridSearchHit> Hits, HybridSearchDiagnostics Diagnostics);

// Retrieval evidence only. No editorial writes, duplicate decisions, retries or consumer coupling.
public sealed class HybridSearchService : IHybridSearchService
{
    private readonly string connectionString;
    private readonly VectorOptions? options;
    private readonly IVectorEmbedding? embeddings;
    private readonly QdrantVectorStore? vectors;
    public HybridSearchService(string connectionString, VectorOptions? options = null, IVectorEmbedding? embeddings = null, QdrantVectorStore? vectors = null)
    {
        options?.Validate();
        this.connectionString = connectionString; this.options = options; this.embeddings = embeddings; this.vectors = vectors;
    }
    public Task<HybridSearchResults> SearchAsync(string query, int limit = 25, CancellationToken ct = default)
        => Search(query, null, limit, ct);
    public async Task<HybridSearchResults> SimilarityCandidatesAsync(Guid subjectTopicId, int limit = 25, CancellationToken ct = default)
    {
        ValidateLimit(limit);
        await using var sql = new MySqlConnection(connectionString); await sql.OpenAsync(ct);
        await using var transaction = await sql.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var text = await TextSearchService.ReadSubjectQueryAsync(sql, transaction, subjectTopicId, ct);
        await transaction.CommitAsync(ct);
        return await Search(text, subjectTopicId, limit, ct);
    }
    public Task<HybridSearchResults> SimilarityCandidatesAsync(Guid subjectTopicId, string query, int limit, CancellationToken ct = default)
        => Search(query, subjectTopicId, limit, ct);
    private static void ValidateLimit(int limit) { if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit)); }
    private sealed record Generation(string Collection, string Representation, bool Rebuild, bool Ready);
    private async Task<Generation?> ReadGeneration(MySqlConnection sql, MySqlTransaction? tx, CancellationToken ct)
    {
        await using var command = new MySqlCommand("SELECT CollectionName,Representation,RebuildRequested,LastCompletedUtc,Owner FROM VectorIndexes WHERE IndexName=@index", sql, tx) { CommandTimeout = 10 };
        command.Parameters.AddWithValue("index", options!.IndexName);
        await using var r = await command.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) && !r.IsDBNull(0) && !r.IsDBNull(1) ? new(r.GetString(0), r.GetString(1), r.GetBoolean(2), !r.IsDBNull(3) && r.IsDBNull(4)) : null;
    }
    private async Task<HybridSearchResults> Search(string query, Guid? subject, int limit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query); ValidateLimit(limit); ct.ThrowIfCancellationRequested();
        var textService = new TextSearchService(connectionString);
        var semantic = new Dictionary<string, (TextSearchHit Hit, double Score)>();
        string availability = "NotConfigured"; int rejected = 0; bool candidateBound = false;
        Generation? generation = null;
        IReadOnlyList<VectorNeighbor> points = [];
        if (options is not null && embeddings is not null && vectors is not null)
        {
            availability = query.Length > options.ChunkCharacters ? "QueryTooLong" : "EmptyQuery";
            if (query.Length <= options.ChunkCharacters && !string.IsNullOrWhiteSpace(query))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(20));
                var token = deadline.Token;
                try
                {
                    await using (var sql = new MySqlConnection(connectionString)) { await sql.OpenAsync(token); generation = await ReadGeneration(sql, null, token); }
                    if (generation is null || generation.Rebuild || !generation.Ready || generation.Representation != VectorMaterial.GenerationRepresentation(options))
                    { availability = "IndexNotReady"; generation = null; }
                    else
                    {
                        await embeddings.ValidateIdentityAsync(token).WaitAsync(token);
                        var vector = await embeddings.EmbedQueryAsync(query, token).WaitAsync(token); VectorHttp.ValidateVector(vector, options.Dimensions);
                        points = await vectors.NearestAsync(generation.Collection, vector, 100, token).WaitAsync(token);
                        candidateBound = points.Count == 100;
                        await embeddings.ValidateIdentityAsync(token).WaitAsync(token);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { generation = null; availability = "TimedOut"; }
                catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or InvalidDataException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException or KeyNotFoundException or FormatException or MySqlException or NotSupportedException)
                { generation = null; availability = "UnavailableOrIncompatible"; }
            }
        }
        ct.ThrowIfCancellationRequested();
        // External work has finished before opening this transaction. Both evidence streams,
        // material hashes, locations and the logical current episode share one authoritative snapshot.
        await using var connection = new MySqlConnection(connectionString); await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        if (generation is not null)
        {
            if (await ReadGeneration(connection, transaction, ct) != generation) availability = "GenerationChanged";
            else
            {
                foreach (var point in points)
                {
                    if (subject is not null && (point.MaterialKey == "t:" + subject || point.MaterialKey.StartsWith("e:", StringComparison.Ordinal))) continue;
                    if (!await Trusted(connection, transaction, point, generation, ct)) { rejected++; continue; }
                    if (subject is not null && point.Score <= 0) continue;
                    var current = await Context(connection, transaction, point.MaterialKey, ct);
                    if (current is null) { rejected++; continue; }
                    if (!semantic.TryGetValue(point.MaterialKey, out var previous) || point.Score > previous.Score)
                        semantic[point.MaterialKey] = (current, point.Score);
                }
                availability = rejected == 0 ? "AvailableCoverageUnproven" : "AvailableWithRejectedEvidence";
            }
        }
        var text = await textService.SearchSnapshotAsync(query, 100, subject is not null, connection, transaction, ct, subject);
        await transaction.CommitAsync(ct);
        // A fresh generation check retains conservative rebuild fencing without changing the answer snapshot.
        if (generation is not null && await ReadGeneration(connection, null, ct) != generation)
        { semantic.Clear(); availability = "GenerationChanged"; }
        candidateBound |= text.Hits.Count == 100;
        // Reciprocal rank fusion gives each bounded evidence stream influence. Text candidates remain in the merge.
        string Key(TextSearchHit h) => h.TopicId is {} t ? "t:" + t : "e:" + h.EpisodeId;
        var merged = new Dictionary<string, HybridSearchHit>();
        var textHits = text.Hits.OrderByDescending(h => h.Score).ThenBy(Key, StringComparer.Ordinal).ToArray();
        for (int i = 0; i < textHits.Length; i++) merged[Key(textHits[i])] = new(textHits[i], 1d / (61 + i), null);
        var semanticHits = semantic.OrderByDescending(x => x.Value.Score).ThenBy(x => x.Key, StringComparer.Ordinal).ToArray();
        for (int i = 0; i < semanticHits.Length; i++)
        {
            var (key, value) = semanticHits[i];
            merged.TryGetValue(key, out var existing);
            merged[key] = new(value.Hit with { MatchedFields = existing?.Material.MatchedFields ?? [], Score = existing?.Material.Score ?? 0 },
                (existing?.Rank ?? 0) + 1d / (61 + i), value.Score);
        }
        var hits = merged.OrderByDescending(x => x.Value.Rank).ThenBy(x => x.Key, StringComparer.Ordinal).Take(limit).Select(x => x.Value).ToArray();
        return new(hits, new(availability, false, candidateBound || merged.Count > limit, query.Length > 16384, rejected));
    }
    private async Task<bool> Trusted(MySqlConnection sql, MySqlTransaction tx, VectorNeighbor p, Generation generation, CancellationToken ct)
    {
        if (p.Identity != options!.Identity || p.MaterialKey.Length != 38) return false;
        await using var command = new MySqlCommand("SELECT ContentHash,PendingHash,ChunkCount,NextChunk,IndexedUtc,Failure FROM VectorMaterials WHERE IndexName=@index AND MaterialKey=@key", sql, tx) { CommandTimeout = 10 };
        command.Parameters.AddWithValue("index", options.IndexName); command.Parameters.AddWithValue("key", p.MaterialKey);
        int count;
        await using (var r = await command.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct) || r.IsDBNull(0) || r.GetString(0) != p.Hash || r.IsDBNull(1) || r.GetString(1) != p.Hash ||
                r.IsDBNull(4) || !r.IsDBNull(5) || (count = r.GetInt32(2)) < 1 || r.GetInt32(3) != count || p.Chunk < 0 || p.Chunk >= count) return false;
        }
        VectorMaterialSnapshot? material;
        try { material = await VectorMaterial.ReadAsync(sql, tx, p.MaterialKey, options, ct); }
        catch (VectorMaterialLimitException) { return false; }
        if (material is null || material.Hash != p.Hash || options.Chunks(material.Text).Count() != count) return false;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(generation.Collection + ":" + p.MaterialKey + ":" + p.Hash + ":" + p.Chunk.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return new Guid(hash.AsSpan(0, 16)) == p.Id;
    }
    private static async Task<TextSearchHit?> Context(MySqlConnection sql, MySqlTransaction tx, string key, CancellationToken ct)
    {
        var topic = key[0] == 't';
        await using var command = new MySqlCommand(topic ?
            "SELECT t.Id,e.Id,LEFT(t.Title,4096),l.Folder,l.EpisodeOrder,LEFT(e.Theme,4096),e.BroadcastDate,ce.EpisodeId=e.Id FROM Topics t JOIN TopicLocations l ON l.TopicId=t.Id LEFT JOIN Episodes e ON e.Id=l.EpisodeId JOIN CurrentEpisode ce ON ce.Singleton=1 WHERE t.Id=@id" :
            "SELECT NULL,e.Id,NULL,NULL,NULL,LEFT(e.Theme,4096),e.BroadcastDate,ce.EpisodeId=e.Id FROM Episodes e JOIN CurrentEpisode ce ON ce.Singleton=1 WHERE e.Id=@id", sql, tx) { CommandTimeout = 10 };
        command.Parameters.AddWithValue("id", key[2..]); await using var r = await command.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var episode = r.IsDBNull(1) ? (Guid?)null : r.GetGuid(1);
        var location = !topic ? null : new TopicLocation(r.IsDBNull(3) ? null : (SystemFolder)Array.IndexOf(TopicService.FolderNames, r.GetString(3)), episode, r.IsDBNull(4) ? null : r.GetInt64(4));
        return new(topic ? r.GetGuid(0) : null, episode, r.IsDBNull(2) ? null : r.GetString(2), location, r.IsDBNull(5) ? null : r.GetString(5),
            r.IsDBNull(6) ? null : DateOnly.FromDateTime(r.GetDateTime(6)), episode is null ? null : !r.IsDBNull(7) && r.GetBoolean(7), [], 0);
    }
}
