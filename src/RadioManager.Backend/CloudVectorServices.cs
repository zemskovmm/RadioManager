using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace RadioManager.Backend;

// Shared Web/finite-worker composition. No chat model, bot identity, Ollama or vector-server fallback.
public sealed class CloudVectorServices : IDisposable
{
    private readonly HttpClient? ownedHttp;
    public VectorOptions Options { get; }
    public CloudEmbedding Embedding { get; }
    private CloudVectorServices(CloudVectorConfiguration settings, HttpClient? transport)
    {
        var http = transport ?? (ownedHttp = CloudEmbedding.CreateHttpClient());
        Options = settings.Options;
        try { Embedding = new(http, settings.Endpoint, settings.Key, Options, settings.ResponseModelVersion, settings.Authentication); }
        catch { ownedHttp?.Dispose(); throw; }
    }
    public static CloudVectorServices? OptionalFromEnvironment(Func<string, string?>? read = null)
        => ReadConfiguration(read ?? Environment.GetEnvironmentVariable) is { } settings ? Create(settings) : null;
    public static CloudVectorServices Create(CloudVectorConfiguration settings, HttpClient? transport = null) => new(settings, transport);
    public void Dispose() => ownedHttp?.Dispose();

    // Parsing constructs no clients, and is independently usable by secret-free configuration tests.
    public static CloudVectorConfiguration? ReadConfiguration(Func<string, string?> read)
    {
        string Need(string name) => read(name) is { Length: > 0 } value && !value.Any(char.IsControl) ? value : throw new ArgumentException("CloudEmbeddingConfigurationInvalid");
        int Number(string name, int fallback) => read(name) is { } text ? int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture) : fallback;
        var present = new[] { "ENDPOINT", "MODEL", "KEY" }.Any(s => read("RADIOMANAGER_EMBEDDING_" + s) is not null);
        var enabled = read("RADIOMANAGER_EMBEDDING_ENABLED") switch
        { null => present, "true" => true, "false" => false, _ => throw new ArgumentException("CloudEmbeddingConfigurationInvalid") };
        if (!enabled) return null;
        var endpoint = new Uri(Need("RADIOMANAGER_EMBEDDING_ENDPOINT"), UriKind.Absolute);
        var model = Need("RADIOMANAGER_EMBEDDING_MODEL");
        var version = Need("RADIOMANAGER_EMBEDDING_VERSION");
        // VERSION is the expected response model identity. REVISION pins an operator-declared deployment
        // revision when the provider changes deployments without changing that response identity.
        var revision = read("RADIOMANAGER_EMBEDDING_REVISION") ?? version;
        if (string.IsNullOrWhiteSpace(revision) || revision.Length > 200 || revision.Any(char.IsControl)) throw new ArgumentException("CloudEmbeddingConfigurationInvalid");
        var authentication = (read("RADIOMANAGER_EMBEDDING_AUTH") ?? "Bearer") switch
        {
            "Bearer" => CloudEmbeddingAuthentication.Bearer, "AzureApiKey" => CloudEmbeddingAuthentication.AzureApiKey,
            _ => throw new ArgumentException("CloudEmbeddingConfigurationInvalid")
        };
        // The legacy ModelDigest slot holds a provider-declared REPRESENTATION identity fingerprint,
        // NOT a verified weight digest. Never claim it proves provider weights are unchanged.
        // Endpoint, requested deployment, expected response model and declared revision all invalidate it.
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        { Contract = "provider-declared-representation-v1-not-weight-verification", Endpoint = endpoint.AbsoluteUri, Model = model, Version = version, Revision = revision, Authentication = authentication }))).ToLowerInvariant();
        var options = new VectorOptions
        {
            IndexName = read("RADIOMANAGER_VECTOR_INDEX") ?? "rmv_cloud", Model = model, ModelDigest = fingerprint,
            Dimensions = Number("RADIOMANAGER_EMBEDDING_DIMENSIONS", -1),
            ChunkCharacters = Number("RADIOMANAGER_VECTOR_CHUNK_CHARACTERS", 900),
            OverlapCharacters = Number("RADIOMANAGER_VECTOR_OVERLAP_CHARACTERS", 100),
            MaximumMaterialCharacters = Number("RADIOMANAGER_VECTOR_MAXIMUM_MATERIAL_CHARACTERS", 128000),
            BatchSize = Number("RADIOMANAGER_VECTOR_BATCH_SIZE", 4),
            DocumentPrefix = read("RADIOMANAGER_EMBEDDING_DOCUMENT_PREFIX") ?? "",
            QueryPrefix = read("RADIOMANAGER_EMBEDDING_QUERY_PREFIX") ?? ""
        };
        options.Validate();
        return new(endpoint, Need("RADIOMANAGER_EMBEDDING_KEY"), version, revision, options, authentication);
    }
}

public sealed class CloudVectorConfiguration(Uri endpoint, string key, string responseModelVersion, string deploymentRevision,
    VectorOptions options, CloudEmbeddingAuthentication authentication)
{
    public Uri Endpoint { get; } = endpoint;
    public string Key { get; } = key;
    public string ResponseModelVersion { get; } = responseModelVersion;
    public string DeploymentRevision { get; } = deploymentRevision;
    public VectorOptions Options { get; } = options;
    public CloudEmbeddingAuthentication Authentication { get; } = authentication;
    public override string ToString() => "Private provider-declared embedding representation configuration";
}
