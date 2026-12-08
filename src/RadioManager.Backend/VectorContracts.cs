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
