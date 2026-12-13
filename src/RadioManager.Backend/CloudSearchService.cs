using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using RadioManager.Storage;

namespace RadioManager.Backend;

// Reads current text, locations, episode metadata and derived evidence from ONE immutable manifest.
public sealed class CloudSearchService : IHybridSearchService
{
    private readonly AzureWorkspace workspace;
    private readonly IVectorEmbedding? embedding;
    private readonly VectorOptions? options;
    public CloudSearchService(AzureWorkspace workspace, IVectorEmbedding? embedding = null, VectorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(workspace); options?.Validate();
        if (embedding is not null && options is null) throw new ArgumentException("Embedding configuration is required.");
        this.workspace = workspace; this.embedding = embedding; this.options = options;
    }
    public async Task<HybridSearchResults> SearchAsync(string query, int limit = 25, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query); ValidateLimit(limit);
        return await Search(await workspace.ReadAsync(ct), query, null, limit, ct);
    }
    public async Task<WorkspaceSearchResults> FilterAsync(string query, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var snapshot = await workspace.ReadAsync(ct);
        var material = await CloudSearchMaterial.ReadAllAsync(snapshot, options, ct);
        var result = await Search(snapshot, query, null, 100, ct, material, filter: true);
        var topicIds = result.Hits.Where(h => h.Material.TopicId.HasValue)
            .Select(h => h.Material.TopicId!.Value).ToHashSet();
        var episodeIds = result.Hits.Where(h => h.Material.TopicId is null && h.Material.EpisodeId.HasValue)
            .Select(h => h.Material.EpisodeId!.Value).ToHashSet();
        var topics = material.Select(m => m.Hit).Where(h => h.TopicId.HasValue).ToArray();
        var folders = topics.Where(h => h.Location?.Folder is not null)
            .GroupBy(h => h.Location!.Folder!.Value)
            .ToDictionary(g => g.Key, g => new SearchLocationCount(g.Count(h => topicIds.Contains(h.TopicId!.Value)), g.Count()));
        var episodes = topics.Where(h => h.EpisodeId.HasValue)
            .GroupBy(h => h.EpisodeId!.Value)
            .ToDictionary(g => g.Key, g => new SearchLocationCount(g.Count(h => topicIds.Contains(h.TopicId!.Value)), g.Count()));
        return new(topicIds, episodeIds, folders, episodes, result.Diagnostics);
    }
    public async Task<HybridSearchResults> SimilarityCandidatesAsync(Guid subjectTopicId, int limit = 25, CancellationToken ct = default)
    {
        ValidateLimit(limit);
        var snapshot = await workspace.ReadAsync(ct);
        var topic = await CloudRecords.TopicAsync(snapshot, subjectTopicId, ct) ?? throw new KeyNotFoundException("Topic not found.");
        var query = string.Join(' ', topic.Title, PreparationInput.SearchOriginal(topic), topic.FinalContent, topic.Source);
        return await Search(snapshot, query, subjectTopicId, limit, ct);
    }
    public async Task<HybridSearchResults> SimilarityCandidatesAsync(Guid subjectTopicId, string query, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query); ValidateLimit(limit);
        return await Search(await workspace.ReadAsync(ct), query, subjectTopicId, limit, ct);
    }
    private static void ValidateLimit(int limit) { if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit)); }
    private async Task<HybridSearchResults> Search(WorkspaceSnapshot snapshot, string query, Guid? subject, int limit, CancellationToken ct,
        IReadOnlyList<CloudSearchMaterial>? loadedMaterial = null, bool filter = false)
    {
        var material = loadedMaterial ?? await CloudSearchMaterial.ReadAllAsync(snapshot, options, ct);
        var textCandidates = CloudSearchMaterial.TextHits(material, query, subject, subject is not null);
        var text = (filter ? textCandidates : textCandidates.Take(100)).ToArray();
        var semantic = new Dictionary<string, (TextSearchHit Hit, double Score)>(StringComparer.Ordinal);
        var availability = "NotConfigured"; int rejected = 0, trustedCount = 0; bool bounded = !filter && text.Length == 100;
        long requiredCount = 0; int oversized = 0;
        if (options is not null)
            foreach (var m in material) { if (m.Text is null) oversized++; else requiredCount += CloudVectorIndex.ChunkCount(m.Text, options); }
        if (options is not null && embedding is not null)
        {
            availability = string.IsNullOrWhiteSpace(query) ? "EmptyQuery" : query.Length > options.ChunkCharacters ? "QueryTooLong" : "IndexNotReady";
            if (!string.IsNullOrWhiteSpace(query) && query.Length <= options.ChunkCharacters)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(3));
                var token = deadline.Token;
                try
                {
                    var state = await snapshot.GetAsync<CloudVectorState>(CloudVectorIndex.StateKey(options), token).WaitAsync(token);
                    var identity = CloudVectorIndex.Identity(options, embedding);
                    if (state is not null && state.Generation != Guid.Empty && state.RepresentationIdentity == identity)
                    {
                        var keys = snapshot.Keys(CloudVectorIndex.VectorPrefix(options)).Take(CloudVectorIndex.MaximumArchiveVectors + 1).ToArray();
                        bounded |= keys.Length > CloudVectorIndex.MaximumArchiveVectors;
                        var byKey = material.ToDictionary(m => m.Key, StringComparer.Ordinal);
                        var records = new CloudVectorRecord?[Math.Min(keys.Length, CloudVectorIndex.MaximumArchiveVectors)];
                        await Parallel.ForEachAsync(Enumerable.Range(0, records.Length), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token },
                            async (i, t) => records[i] = await snapshot.GetAsync<CloudVectorRecord>(keys[i], t).WaitAsync(t));
                        var trusted = new List<(CloudSearchMaterial Material, CloudVectorRecord Record)>();
                        for (var i = 0; i < records.Length; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            var record = records[i];
                            if (record is null || record.MaterialKey is null || !byKey.TryGetValue(record.MaterialKey, out var m) || !CloudVectorIndex.Trusted(keys[i], record, m, state, options)) { rejected++; continue; }
                            trustedCount++;
                            if (subject is not null && (m.Hit.TopicId is null || m.Hit.TopicId == subject)) continue;
                            trusted.Add((m, record));
                        }
                        if (trustedCount > 0)
                        {
                            await embedding.ValidateIdentityAsync(token).WaitAsync(token);
                            var vector = await embedding.EmbedQueryAsync(query, token).WaitAsync(token); VectorValidation.ValidateVector(vector, options.Dimensions);
                            await embedding.ValidateIdentityAsync(token).WaitAsync(token);
                            foreach (var (m, record) in trusted)
                            {
                                token.ThrowIfCancellationRequested();
                                var score = Cosine(vector, record.Values);
                                // Non-positive evidence is not a meaningful semantic candidate.
                                if (score > 0 && (!semantic.TryGetValue(m.Key, out var prior) || score > prior.Score)) semantic[m.Key] = (m.Hit, score);
                            }
                            availability = rejected == 0 ? "AvailableCoverageUnproven" : "AvailableWithRejectedEvidence";
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { semantic.Clear(); availability = "TimedOut"; }
                catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or ArgumentException or JsonException or FormatException or KeyNotFoundException or NotSupportedException or Azure.RequestFailedException)
                { semantic.Clear(); availability = "UnavailableOrIncompatible"; }
            }
        }
        ct.ThrowIfCancellationRequested();
        var merged = new Dictionary<string, HybridSearchHit>(StringComparer.Ordinal);
        for (var i = 0; i < text.Length; i++) merged[CloudSearchMaterial.HitKey(text[i])] = new(text[i], 1d / (61 + i), null);
        bounded |= semantic.Count >= 100;
        var semanticHits = semantic.OrderByDescending(x => x.Value.Score).ThenBy(x => x.Key, StringComparer.Ordinal).Take(100).ToArray();
        for (var i = 0; i < semanticHits.Length; i++)
        {
            var (key, value) = semanticHits[i]; merged.TryGetValue(key, out var existing);
            merged[key] = new(value.Hit with { MatchedFields = existing?.Material.MatchedFields ?? [], Score = existing?.Material.Score ?? 0 },
                (existing?.Rank ?? 0) + 1d / (61 + i), value.Score);
        }
        var ranked = merged.OrderByDescending(x => x.Value.Rank).ThenBy(x => x.Key, StringComparer.Ordinal);
        var hits = (filter ? ranked : ranked.Take(limit)).Select(x => x.Value).ToArray();
        var coverage = $"Current snapshot has {trustedCount} validated vector chunks out of {requiredCount} bounded current chunks; {oversized} oversized material record(s) are excluded. "
            + $"Archive vector scan/storage cap: {CloudVectorIndex.MaximumArchiveVectors}. "
            + (filter ? "All lexical matches, up to 100 semantic candidates and eight text terms; " : "Up to 100 candidates per evidence stream and eight text terms; ")
            + "incomplete semantic coverage, not a duplicate decision.";
        return new(hits, new(availability, false, bounded || !filter && merged.Count > limit, query.Length > 16384, rejected, coverage));
    }
    private static double Cosine(float[] a, float[] b)
    {
        double dot = 0, aa = 0, bb = 0;
        for (var i = 0; i < a.Length; i++) { dot += (double)a[i] * b[i]; aa += (double)a[i] * a[i]; bb += (double)b[i] * b[i]; }
        return Math.Clamp(dot / (Math.Sqrt(aa) * Math.Sqrt(bb)), -1, 1);
    }
}

internal sealed record CloudSearchMaterial(string Key, string SourceHash, string? Text, TextSearchHit Hit, string[] Fields, string? WrittenOriginal)
{
    internal static string HitKey(TextSearchHit hit) => hit.TopicId is { } t ? "t:" + t.ToString("D") : "e:" + hit.EpisodeId!.Value.ToString("D");
    internal static async Task<IReadOnlyList<CloudSearchMaterial>> ReadAllAsync(WorkspaceSnapshot snapshot, VectorOptions? options, CancellationToken ct)
    {
        var keys = snapshot.Keys("topic:").Select(k => "t:" + k[6..]).Concat(snapshot.Keys("episode:").Select(k => "e:" + k[8..])).Order(StringComparer.Ordinal).ToArray();
        var result = new CloudSearchMaterial[keys.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, keys.Length), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (i, token) => result[i] = await ReadAsync(snapshot, keys[i], options, token) ?? throw new InvalidDataException("Committed material is missing."));
        return result;
    }
    internal static async Task<CloudSearchMaterial?> ReadAsync(WorkspaceSnapshot snapshot, string? key, VectorOptions? options, CancellationToken ct)
    {
        if (key is null || key.Length != 38 || key[1] != ':' || key[0] is not ('t' or 'e') || !Guid.TryParseExact(key[2..], "D", out var id)) return null;
        TextSearchHit hit; string[] fields; string text; string hash; string? writtenOriginal = null;
        if (key[0] == 't')
        {
            var topic = await CloudRecords.TopicAsync(snapshot, id, ct); if (topic is null) return null;
            var episode = topic.Location.EpisodeId is { } episodeId ? await CloudRecords.EpisodeAsync(snapshot, episodeId, ct) ?? throw new InvalidDataException("Committed topic episode is missing.") : null;
            fields = [topic.Title ?? "", topic.OriginalContent, topic.FinalContent, topic.Source, episode?.Theme ?? "", episode?.BroadcastDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? ""];
            hit = new(topic.Id, episode?.Id, topic.Title, topic.Location, episode?.Theme, episode?.BroadcastDate, episode?.IsCurrent, [], 0);
            var written = PreparationInput.SearchOriginal(topic);
            var indexed = fields;
            if (written != fields[1])
            {
                writtenOriginal = written;
                indexed = (string[])fields.Clone();
                indexed[1] = written;
            }
            // This hash fences old filename-derived chunks before cosine scoring without invalidating unaffected material.
            hash = VectorOptions.Hash(JsonSerializer.Serialize(new { Format = "cloud-material-v1", Key = key, topic.Revision, Fields = indexed, topic.Location, EpisodeRevision = episode?.Revision, Current = episode?.IsCurrent }));
            text = "Topic\n" + string.Join('\n', indexed.Select((v, i) => Labels[i] + ": " + v)) + "\nLocation: " + (episode is null ? topic.Location.Folder?.ToString() : episode.IsCurrent ? "Current episode" : "Historical episode");
        }
        else
        {
            var episode = await CloudRecords.EpisodeAsync(snapshot, id, ct); if (episode is null) return null;
            fields = ["", "", "", "", episode.Theme ?? "", episode.BroadcastDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? ""];
            hit = new(null, id, null, null, episode.Theme, episode.BroadcastDate, episode.IsCurrent, [], 0);
            hash = VectorOptions.Hash(JsonSerializer.Serialize(new { Format = "cloud-material-v1", Key = key, episode.Revision, Fields = fields, episode.Aired, episode.IsCurrent }));
            text = $"Episode\nTheme: {fields[4]}\nBroadcast date: {fields[5]}\nAired: {episode.Aired}\nCurrent episode: {episode.IsCurrent}";
        }
        return new(key, hash, options is not null && text.Length > options.MaximumMaterialCharacters ? null : text, hit, fields, writtenOriginal);
    }
    private static readonly string[] Labels = ["Title", "Original text", "Prepared text", "Source", "Episode theme", "Broadcast date"];
    private static readonly string[] FieldNames = ["title", "original", "prepared", "source", "episode theme", "episode date"];
    internal static IEnumerable<TextSearchHit> TextHits(IReadOnlyList<CloudSearchMaterial> material, string query, Guid? exclude = null, bool topicsOnly = false)
    {
        var tokens = Regex.Matches(query[..Math.Min(query.Length, 16384)], @"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)
            .Select(m => m.Value).Where(s => s.Length is >= 2 and <= 128).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();
        if (tokens.Length == 0) return [];
        return material.Where(m => (!topicsOnly || m.Hit.TopicId is not null) && (exclude is null || m.Hit.TopicId != exclude))
            .Select(m => m.Hit with { MatchedFields = Enumerable.Range(0, m.Fields.Length)
                .Where(i => tokens.Any(t => CultureInfo.InvariantCulture.CompareInfo.IndexOf(i == 1 && exclude is not null ? m.WrittenOriginal ?? m.Fields[i] : m.Fields[i],
                    t, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0)).Select(i => FieldNames[i]).ToArray() })
            .Select(h => h with { Score = h.MatchedFields.Count }).Where(h => h.Score > 0).OrderByDescending(h => h.Score).ThenBy(HitKey, StringComparer.Ordinal);
    }
}
