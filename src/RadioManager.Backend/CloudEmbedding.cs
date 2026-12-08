using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RadioManager.Backend;

// The version is an operator-pinned provider identity, not a chat-model setting or a fabricated model digest.
// Response model verification cannot detect a provider silently changing weights under the same version name.
public interface ICloudEmbeddingIdentity
{
    string SourceIdentity { get; }
}

public enum CloudEmbeddingAuthentication { Bearer, AzureApiKey }

public sealed class CloudEmbedding : IVectorEmbedding, ICloudEmbeddingIdentity
{
    private readonly HttpClient http;
    private readonly Uri endpoint;
    private readonly string apiKey;
    private readonly VectorOptions options;
    private readonly string modelVersion;
    private readonly CloudEmbeddingAuthentication authentication;
    public string SourceIdentity { get; }

    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

    // endpoint is the complete /embeddings URL (Azure may include only ?api-version=...).
    // Configure the injected client's handler with AllowAutoRedirect=false; never forward credentials on redirects.
    public CloudEmbedding(HttpClient http, Uri endpoint, string apiKey, VectorOptions options, string modelVersion,
        CloudEmbeddingAuthentication authentication = CloudEmbeddingAuthentication.Bearer)
    {
        ArgumentNullException.ThrowIfNull(http); ArgumentNullException.ThrowIfNull(endpoint);
        options.Validate();
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0
            || !endpoint.AbsolutePath.EndsWith("/embeddings", StringComparison.Ordinal)
            || endpoint.Query.Length != 0 && !Regex.IsMatch(endpoint.Query, @"^\?api-version=[A-Za-z0-9.-]{1,64}$", RegexOptions.CultureInvariant)
            || string.IsNullOrWhiteSpace(apiKey) || apiKey.Any(char.IsControl) || apiKey.Length > 4096
            || string.IsNullOrWhiteSpace(modelVersion) || modelVersion.Length > 200 || modelVersion.Any(char.IsControl) || !Enum.IsDefined(authentication))
            throw new ArgumentException("Configure an explicit HTTPS embedding endpoint, credential and pinned response-model version.");
        this.http = http; this.endpoint = endpoint; this.apiKey = apiKey; this.options = options; this.modelVersion = modelVersion; this.authentication = authentication;
        SourceIdentity = VectorOptions.Hash(JsonSerializer.Serialize(new { Format = "openai-embeddings-v1", Endpoint = endpoint.AbsoluteUri, options.Model, Version = modelVersion, options.ModelDigest }));
    }

    public Task ValidateIdentityAsync(CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }
    public Task<float[]> EmbedDocumentAsync(string chunk, CancellationToken ct) => EmbedAsync(chunk, options.DocumentPrefix, ct);
    public Task<float[]> EmbedQueryAsync(string query, CancellationToken ct) => EmbedAsync(query, options.QueryPrefix, ct);
    private async Task<float[]> EmbedAsync(string text, string prefix, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrWhiteSpace(text) || text.Length > options.ChunkCharacters) throw new ArgumentOutOfRangeException(nameof(text));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(25));
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (authentication == CloudEmbeddingAuthentication.Bearer) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        else request.Headers.Add("api-key", apiKey);
        // Character bounds are not token estimates. No invented token count, truncation flag, retry or chat fallback.
        // A provider token-limit rejection is an incomplete embedding attempt, not permission to truncate originals.
        request.Content = JsonContent.Create(new { model = options.Model, input = prefix + text, encoding_format = "float" });
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("Embedding provider rejected the request.", null, response.StatusCode);
        if (response.RequestMessage?.RequestUri != endpoint) throw new InvalidDataException("Embedding redirects are not trusted.");
        const int maximumBytes = 256 * 1024;
        if (response.Content.Headers.ContentLength > maximumBytes) throw new InvalidDataException("Embedding response exceeds the configured bound.");
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var buffer = new MemoryStream(); var bytes = new byte[8192]; int count;
        while ((count = await stream.ReadAsync(bytes, deadline.Token)) != 0)
        {
            if (buffer.Length + count > maximumBytes) throw new InvalidDataException("Embedding response exceeds the configured bound.");
            buffer.Write(bytes, 0, count);
        }
        using var json = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
        var root = json.RootElement;
        if (!root.TryGetProperty("model", out var model) || model.GetString() != modelVersion
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() != 1
            || !data[0].TryGetProperty("index", out var index) || !index.TryGetInt32(out var rowIndex) || rowIndex != 0
            || !data[0].TryGetProperty("embedding", out var vector) || vector.ValueKind != JsonValueKind.Array || vector.GetArrayLength() != options.Dimensions)
            throw new InvalidDataException("Embedding model, count or dimensions are incompatible.");
        var values = new float[options.Dimensions];
        for (var i = 0; i < values.Length; i++)
            if (!vector[i].TryGetSingle(out values[i])) throw new InvalidDataException("Embedding contains an invalid numeric value.");
        VectorValidation.ValidateVector(values, options.Dimensions);
        return values;
    }
}
