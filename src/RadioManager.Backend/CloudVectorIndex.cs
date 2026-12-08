using System.Globalization;
using System.Text.Json;
using RadioManager.Storage;

namespace RadioManager.Backend;

public sealed record CloudVectorState(string RepresentationIdentity, Guid Generation, string? Cursor);
public sealed record CloudVectorRecord(string MaterialKey, string SourceHash, string RepresentationIdentity, Guid Generation,
    int Chunk, int ChunkCount, string ChunkHash, float[] Values);
public sealed record CloudVectorBatchResult(int Attempted, int Stored, int Removed, bool HasMore, bool ArchiveBoundReached, string? Failure = null);

// Finite work only. Storage holds immutable record versions; no vector process, background loop or editorial writes.
public sealed class CloudVectorIndex
{
    // Explicit small-workspace envelope. Beyond it text remains searchable and semantic coverage remains incomplete.
    public const int MaximumArchiveVectors = 8192;
    private readonly AzureWorkspace workspace;
    private readonly IVectorEmbedding embedding;
    private readonly VectorOptions options;
    public CloudVectorIndex(AzureWorkspace workspace, IVectorEmbedding embedding, VectorOptions options)
    {
        ArgumentNullException.ThrowIfNull(workspace); ArgumentNullException.ThrowIfNull(embedding); options.Validate();
        this.workspace = workspace; this.embedding = embedding; this.options = options;
    }
    internal static string StateKey(VectorOptions options) => "vectorstate:" + options.IndexName;
    internal static string VectorPrefix(VectorOptions options) => "vector:" + options.IndexName + ":";
    internal static string Identity(VectorOptions options, IVectorEmbedding embedding) => VectorOptions.Hash(JsonSerializer.Serialize(new
    { Format = "storage-cosine-v1/cloud-material-v1", Vector = options.Identity, Source = (embedding as ICloudEmbeddingIdentity)?.SourceIdentity ?? options.ModelDigest }));
    internal static string RecordKey(VectorOptions options, CloudVectorState state, string materialKey, string sourceHash, int chunk)
        => VectorPrefix(options) + VectorOptions.Hash(string.Join(':', state.RepresentationIdentity, state.Generation.ToString("N"), materialKey, sourceHash, chunk.ToString(CultureInfo.InvariantCulture)));
    internal static int ChunkCount(string text, VectorOptions options)
    {
        var step = options.ChunkCharacters - options.OverlapCharacters;
        return 1 + (Math.Max(0, text.Length - options.ChunkCharacters) + step - 1) / step;
    }
    internal static bool Trusted(string key, CloudVectorRecord record, CloudSearchMaterial material, CloudVectorState state, VectorOptions options)
    {
        if (state.Generation == Guid.Empty || record.Generation != state.Generation || record.RepresentationIdentity != state.RepresentationIdentity || record.SourceHash != material.SourceHash
            || record.MaterialKey != material.Key || material.Text is null || record.Chunk < 0 || record.ChunkCount < 1
            || record.Chunk >= record.ChunkCount || record.Values is null || record.Values.Length != options.Dimensions
            || record.Values.Any(v => !float.IsFinite(v)) || !record.Values.Any(v => v != 0)
            || key != RecordKey(options, state, material.Key, material.SourceHash, record.Chunk)) return false;
        if (record.ChunkCount != ChunkCount(material.Text, options)) return false;
        var start = record.Chunk * (options.ChunkCharacters - options.OverlapCharacters);
        return record.ChunkHash == VectorOptions.Hash(material.Text.Substring(start, Math.Min(options.ChunkCharacters, material.Text.Length - start)));
    }
    public async Task RequestRebuildAsync(CancellationToken ct = default)
    {
        await workspace.MutateAsync((tx, token) =>
        {
            tx.Set(StateKey(options), new CloudVectorState(Identity(options, embedding), Guid.NewGuid(), null));
            return Task.FromResult(true);
        }, ct);
    }
    private sealed record Work(string SortKey, string RecordKey, CloudSearchMaterial? Material, int Chunk = 0, int ChunkCount = 0, string? Text = null);
    private sealed record Staged(Work Work, CloudVectorRecord? Record);
    public async Task<CloudVectorBatchResult> RunBatchAsync(CancellationToken ct = default)
    {
        var snapshot = await workspace.ReadAsync(ct);
        var observed = await snapshot.GetAsync<CloudVectorState>(StateKey(options), ct);
        var identity = Identity(options, embedding);
        var state = observed is not null && observed.Generation != Guid.Empty && observed.RepresentationIdentity == identity ? observed : new(identity, Guid.NewGuid(), null);
        var material = await CloudSearchMaterial.ReadAllAsync(snapshot, options, ct);
        var byKey = material.ToDictionary(m => m.Key, StringComparer.Ordinal);
        var vectorKeys = snapshot.Keys(VectorPrefix(options)).ToArray();
        // A foreign/corrupt oversized namespace is reduced, never loaded unboundedly.
        var records = new CloudVectorRecord?[Math.Min(vectorKeys.Length, MaximumArchiveVectors)];
        await Parallel.ForEachAsync(Enumerable.Range(0, records.Length), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (i, token) => records[i] = await snapshot.GetAsync<CloudVectorRecord>(vectorKeys[i], token));
        var valid = new HashSet<string>(StringComparer.Ordinal);
        var work = new List<Work>();
        for (var i = 0; i < vectorKeys.Length; i++)
        {
            var record = i < records.Length ? records[i] : null;
            if (record is not null && record.MaterialKey is not null && byKey.TryGetValue(record.MaterialKey, out var m) && Trusted(vectorKeys[i], record, m, state, options)) valid.Add(vectorKeys[i]);
            else work.Add(new("0:" + vectorKeys[i], vectorKeys[i], null));
        }
        long required = 0;
        foreach (var m in material)
        {
            if (m.Text is null) continue;
            var chunks = options.Chunks(m.Text).ToArray(); required += chunks.Length;
            for (var chunk = 0; chunk < chunks.Length; chunk++)
            {
                var key = RecordKey(options, state, m.Key, m.SourceHash, chunk);
                if (!valid.Contains(key)) work.Add(new("1:" + m.Key + ":" + chunk.ToString("D8", CultureInfo.InvariantCulture), key, m, chunk, chunks.Length, chunks[chunk]));
            }
        }
        var ordered = work.OrderBy(w => w.SortKey, StringComparer.Ordinal).ToArray();
        var next = ordered.Where(w => state.Cursor is null || string.CompareOrdinal(w.SortKey, state.Cursor) > 0)
            .Concat(ordered.Where(w => state.Cursor is not null && string.CompareOrdinal(w.SortKey, state.Cursor) <= 0)).Take(Math.Min(options.BatchSize, 8)).ToArray();
        var staged = new List<Staged>(); string? failure = null; string? cursor = state.Cursor;
        int projectedCount = vectorKeys.Length;
        bool archiveBound = required > MaximumArchiveVectors || vectorKeys.Length > MaximumArchiveVectors;
        // No external inference while holding the workspace commit lease. A hung/malicious adapter is bounded too.
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            foreach (var w in next)
            {
                cursor = w.SortKey;
                if (w.Material is null) { staged.Add(new(w, null)); projectedCount--; continue; }
                if (projectedCount >= MaximumArchiveVectors) { archiveBound = true; continue; }
                try
                {
                    var token = deadline.Token;
                    await embedding.ValidateIdentityAsync(token).WaitAsync(token);
                    var values = await embedding.EmbedDocumentAsync(w.Text!, token).WaitAsync(token); VectorValidation.ValidateVector(values, options.Dimensions);
                    await embedding.ValidateIdentityAsync(token).WaitAsync(token);
                    staged.Add(new(w, new(w.Material.Key, w.Material.SourceHash, identity, state.Generation, w.Chunk, w.ChunkCount, VectorOptions.Hash(w.Text!), values)));
                    projectedCount++;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { failure = "EmbeddingTimedOut"; break; }
                catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or ArgumentException or JsonException or FormatException or KeyNotFoundException or NotSupportedException)
                { failure = "EmbeddingUnavailableOrIncompatible"; }
            }
        }
        ct.ThrowIfCancellationRequested();
        if (next.Length == 0 && observed == state) return new(0, 0, 0, false, archiveBound);
        return await workspace.MutateAsync(async (tx, token) =>
        {
            // Another sweep, explicit rebuild or configuration change wins. Never advance its cursor or publish into its generation.
            var latest = await tx.GetAsync<CloudVectorState>(StateKey(options), token);
            if (latest != observed) return new CloudVectorBatchResult(next.Length, 0, 0, true, archiveBound, "IndexGenerationChanged");
            int stored = 0, removed = 0; bool sourceChanged = false;
            int count = tx.Keys(VectorPrefix(options)).Count();
            foreach (var s in staged)
            {
                if (s.Record is null)
                {
                    var existing = await tx.GetAsync<CloudVectorRecord>(s.Work.RecordKey, token);
                    var current = existing is null ? null : await CloudSearchMaterial.ReadAsync(tx, existing.MaterialKey, options, token);
                    if (existing is not null && current is not null && Trusted(s.Work.RecordKey, existing, current, state, options)) continue;
                    tx.Delete(s.Work.RecordKey); removed++; count--;
                }
                else
                {
                    var current = await CloudSearchMaterial.ReadAsync(tx, s.Record.MaterialKey, options, token);
                    if (current is null || !Trusted(s.Work.RecordKey, s.Record, current, state, options)) { sourceChanged = true; continue; }
                    if (count >= MaximumArchiveVectors) { archiveBound = true; continue; }
                    // Only our newly derived record changes; no Topic, location, episode or processing field is written.
                    tx.Set(s.Work.RecordKey, s.Record); stored++; count++;
                }
            }
            tx.Set(StateKey(options), state with { Cursor = cursor });
            var remaining = work.Count - stored - removed;
            var cleanupRemains = work.Count(w => w.Material is null) > removed;
            var hasMore = sourceChanged || remaining > 0 && (count < MaximumArchiveVectors || cleanupRemains);
            return new CloudVectorBatchResult(next.Length, stored, removed, hasMore, archiveBound, failure);
        }, ct);
    }
}
