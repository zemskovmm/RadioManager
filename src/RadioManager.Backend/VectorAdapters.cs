using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RadioManager.Backend;

public sealed class VectorMaterialLimitException() : InvalidOperationException("Vector material exceeds configured bound; coverage incomplete.");

public sealed record VectorOptions
{
    // Private application-owned namespace, never an arbitrary existing collection.
    public required string IndexName { get; init; }
    public required string Model { get; init; }
    public required string ModelDigest { get; init; }
    public int Dimensions { get; init; } = 768;
    public int ChunkCharacters { get; init; } = 900;
    public int OverlapCharacters { get; init; } = 100;
    public int MaximumMaterialCharacters { get; init; } = 128000;
    public int BatchSize { get; init; } = 4;
    public string DocumentPrefix { get; init; } = "search_document: ";
    public string QueryPrefix { get; init; } = "search_query: ";
    public void Validate()
    {
        if (!Regex.IsMatch(IndexName, "^rmv_[a-z0-9_]{1,32}$") || string.IsNullOrWhiteSpace(Model) || Model.Length > 200 ||
            !Regex.IsMatch(ModelDigest, "^(sha256:)?[a-f0-9]{64}$") || Dimensions is < 1 or > 4096 ||
            ChunkCharacters is < 128 or > 900 || OverlapCharacters < 0 || OverlapCharacters >= ChunkCharacters / 2 ||
            MaximumMaterialCharacters < ChunkCharacters || MaximumMaterialCharacters > 400000 || BatchSize is < 1 or > 32 ||
            DocumentPrefix.Length > 100 || QueryPrefix.Length > 100) throw new ArgumentException("Invalid private vector configuration.");
    }
    public string Identity
    {
        get
        {
            Validate();
            return Hash(JsonSerializer.Serialize(new { Format = "material-fields-v1/canonical-json-hash/utf16-scalar-boundary", Model, ModelDigest, Dimensions, ChunkCharacters, OverlapCharacters, MaximumMaterialCharacters, DocumentPrefix, QueryPrefix }));
        }
    }
    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    public IEnumerable<string> Chunks(string material)
    {
        Validate();
        if (material.Length > MaximumMaterialCharacters) throw new VectorMaterialLimitException();
        for (var start = 0; start < material.Length;)
        {
            var end = Math.Min(start + ChunkCharacters, material.Length);
            if (end < material.Length && char.IsHighSurrogate(material[end - 1]) && char.IsLowSurrogate(material[end])) end--;
            yield return material[start..end];
            if (end == material.Length) break;
            start = end - OverlapCharacters;
            if (start > 0 && char.IsLowSurrogate(material[start]) && char.IsHighSurrogate(material[start - 1])) start--;
        }
    }
}

public interface IVectorEmbedding
{
    Task ValidateIdentityAsync(CancellationToken ct);
    Task<float[]> EmbedDocumentAsync(string chunk, CancellationToken ct);
    Task<float[]> EmbedQueryAsync(string query, CancellationToken ct) => throw new NotSupportedException("Query embedding unavailable.");
}

// One request, no hidden retry. The durable sweep provides finite attempts per pass.
internal static class VectorHttp
{
    internal static async Task<JsonDocument?> Call(HttpClient http, Uri endpoint, HttpMethod method, string path, object? body, CancellationToken ct, bool missingAllowed = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(method, new Uri(endpoint, path));
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (missingAllowed && response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        const int maximum = 2 * 1024 * 1024;
        if (response.Content.Headers.ContentLength > maximum) throw new InvalidDataException("Vector response exceeds bound.");
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var buffer = new MemoryStream();
        var bytes = new byte[8192];
        int n;
        while ((n = await stream.ReadAsync(bytes, deadline.Token)) != 0)
        {
            if (buffer.Length + n > maximum) throw new InvalidDataException("Vector response exceeds bound.");
            buffer.Write(bytes, 0, n);
        }
        return JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
    }
    internal static void Endpoint(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.AbsolutePath != "/")
            throw new ArgumentException("Private vector endpoint must be an HTTP(S) origin.");
    }
    internal static void ValidateVector(float[] vector, int dimensions)
    {
        if (vector.Length != dimensions || vector.Any(v => !float.IsFinite(v)) || !vector.Any(v => v != 0))
            throw new InvalidDataException("Invalid embedding dimensions or non-finite/zero embedding.");
    }
}

public sealed class OllamaVectorEmbedding : IVectorEmbedding
{
    private readonly HttpClient http;
    private readonly Uri endpoint;
    private readonly VectorOptions options;
    public OllamaVectorEmbedding(HttpClient http, Uri endpoint, VectorOptions options)
    { VectorHttp.Endpoint(endpoint); options.Validate(); this.http = http; this.endpoint = endpoint; this.options = options; }
    public async Task ValidateIdentityAsync(CancellationToken ct)
    {
        using var json = await VectorHttp.Call(http, endpoint, HttpMethod.Get, "api/tags", null, ct);
        var entry = json!.RootElement.GetProperty("models").EnumerateArray().SingleOrDefault(m => m.GetProperty("name").GetString() == options.Model);
        if (entry.ValueKind == JsonValueKind.Undefined || entry.GetProperty("digest").GetString()?.Replace("sha256:", "", StringComparison.Ordinal) != options.ModelDigest.Replace("sha256:", "", StringComparison.Ordinal))
            throw new InvalidOperationException("Configured embedding model digest is unavailable or changed.");
    }
    public Task<float[]> EmbedDocumentAsync(string chunk, CancellationToken ct) => EmbedAsync(chunk, options.DocumentPrefix, ct);
    public Task<float[]> EmbedQueryAsync(string query, CancellationToken ct) => EmbedAsync(query, options.QueryPrefix, ct);
    private async Task<float[]> EmbedAsync(string chunk, string prefix, CancellationToken ct)
    {
        if (chunk.Length > options.ChunkCharacters) throw new ArgumentOutOfRangeException(nameof(chunk));
        // Verify on both sides of inference: tags are mutable. Never silently accept a retargeted model.
        await ValidateIdentityAsync(ct);
        using var json = await VectorHttp.Call(http, endpoint, HttpMethod.Post, "api/embed", new { model = options.Model, input = prefix + chunk, truncate = false }, ct);
        var rows = json!.RootElement.GetProperty("embeddings");
        if (rows.GetArrayLength() != 1) throw new InvalidDataException("Expected one embedding.");
        var result = rows[0].EnumerateArray().Select(x => x.GetSingle()).ToArray();
        VectorHttp.ValidateVector(result, options.Dimensions);
        await ValidateIdentityAsync(ct);
        return result;
    }
}

public sealed class QdrantVectorStore
{
    private readonly HttpClient http;
    private readonly Uri endpoint;
    private readonly string indexName;
    public QdrantVectorStore(HttpClient http, Uri endpoint, VectorOptions options)
    { VectorHttp.Endpoint(endpoint); options.Validate(); this.http = http; this.endpoint = endpoint; indexName = options.IndexName; }
    private string Path(string collection)
    {
        if (!Regex.IsMatch(collection, "^" + Regex.Escape(indexName) + "_[a-f0-9]{32}$")) throw new ArgumentException("Collection is outside this application's configured namespace.");
        return "collections/" + collection;
    }
    private static void Dimensions(int dimensions)
    { if (dimensions is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(dimensions)); }
    private static void MaterialKey(string? key)
    { if (key is null || key.Length != 38 || key[0] is not ('t' or 'e') || key[1] != ':' || !Guid.TryParseExact(key[2..], "D", out _)) throw new ArgumentException("Invalid material key."); }
    public async Task<IReadOnlyList<VectorNeighbor>> NearestAsync(string collection, float[] vector, int limit, CancellationToken ct)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        VectorHttp.ValidateVector(vector, vector.Length);
        using var json = await VectorHttp.Call(http, endpoint, HttpMethod.Post, Path(collection) + "/points/search",
            new { vector, limit, with_payload = true, with_vector = false }, ct);
        var rows = json!.RootElement.GetProperty("result");
        if (rows.GetArrayLength() > limit) throw new InvalidDataException("Too many nearest points.");
        var result = new List<VectorNeighbor>();
        foreach (var row in rows.EnumerateArray())
        {
            try
            {
                var p = row.GetProperty("payload");
                var score = row.GetProperty("score").GetDouble();
                var key = p.GetProperty("material").GetString()!;
                MaterialKey(key);
                var hash = p.GetProperty("hash").GetString()!; var identity = p.GetProperty("identity").GetString()!;
                var chunk = p.GetProperty("chunk").GetInt32();
                if (!double.IsFinite(score) || !Regex.IsMatch(hash, "^[a-f0-9]{64}$") || !Regex.IsMatch(identity, "^[a-f0-9]{64}$") || chunk is < 0 or > 4000)
                    throw new InvalidDataException();
                result.Add(new(row.GetProperty("id").GetGuid(), key, hash, identity, chunk, score));
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException or InvalidDataException or OverflowException)
            { result.Add(new(Guid.Empty, "", "", "", -1, 0)); }
        }
        return result;
    }
    public async Task<bool> ExistsAsync(string collection, int dimensions, CancellationToken ct)
    {
        Dimensions(dimensions);
        using var result = await VectorHttp.Call(http, endpoint, HttpMethod.Get, Path(collection), null, ct, true);
        if (result is null) return false;
        var vectors = result.RootElement.GetProperty("result").GetProperty("config").GetProperty("params").GetProperty("vectors");
        if (vectors.GetProperty("size").GetInt32() != dimensions || vectors.GetProperty("distance").GetString() != "Cosine")
            throw new InvalidOperationException("Incompatible vector collection.");
        return true;
    }
    public async Task CreateAsync(string collection, int dimensions, CancellationToken ct)
    { Dimensions(dimensions); using var _ = await VectorHttp.Call(http, endpoint, HttpMethod.Put, Path(collection), new { vectors = new { size = dimensions, distance = "Cosine" } }, ct); }
    public async Task DeleteCollectionAsync(string collection, CancellationToken ct)
    { using var _ = await VectorHttp.Call(http, endpoint, HttpMethod.Delete, Path(collection), null, ct, true); }
    public async Task DeleteMaterialAsync(string collection, string key, CancellationToken ct)
    { MaterialKey(key); using var _ = await VectorHttp.Call(http, endpoint, HttpMethod.Post, Path(collection) + "/points/delete?wait=true", new { filter = new { must = new[] { new { key = "material", match = new { value = key } } } } }, ct); }
    public async Task PutAsync(string collection, Guid id, string key, string hash, string identity, int chunk, float[] vector, CancellationToken ct)
    {
        MaterialKey(key);
        if (!Regex.IsMatch(hash, "^[a-f0-9]{64}$") || !Regex.IsMatch(identity, "^[a-f0-9]{64}$") || chunk is < 0 or > 4000)
            throw new ArgumentException("Invalid bounded vector metadata.");
        if (vector.Length is < 1 or > 4096) throw new InvalidDataException("Vector size exceeds bound.");
        VectorHttp.ValidateVector(vector, vector.Length);
        using var _ = await VectorHttp.Call(http, endpoint, HttpMethod.Put, Path(collection) + "/points?wait=true", new { points = new[] { new { id, vector, payload = new { material = key, hash, identity, chunk } } } }, ct);
    }
}

public sealed record VectorNeighbor(Guid Id, string MaterialKey, string Hash, string Identity, int Chunk, double Score);
