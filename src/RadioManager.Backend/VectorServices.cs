using System.Globalization;

namespace RadioManager.Backend;

// One private representation and transport lifetime for maintenance and retrieval consumers.
public sealed class VectorServices : IDisposable
{
    private readonly HttpClient http;
    public VectorOptions Options { get; }
    public OllamaVectorEmbedding Embeddings { get; }
    public QdrantVectorStore Store { get; }
    public VectorServices(VectorOptions options, Uri ollama, Uri qdrant)
    {
        options.Validate(); Options = options;
        http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5), MaxResponseHeadersLength = 32 }) { Timeout = Timeout.InfiniteTimeSpan };
        try { Embeddings = new(http, ollama, options); Store = new(http, qdrant, options); }
        catch { http.Dispose(); throw; }
    }
    public HybridSearchService Retrieval(string connection) => new(connection, Options, Embeddings, Store);
    public static VectorServices FromEnvironment(Func<string, string?>? setting = null)
    {
        setting ??= key => Environment.GetEnvironmentVariable("RADIOMANAGER_VECTOR_" + key);
        string Need(string key) => setting(key) is { Length: > 0 } value ? value : throw new ArgumentException("Missing private vector configuration.");
        int Number(string key, int fallback) => setting(key) is { } value ? int.Parse(value, CultureInfo.InvariantCulture) : fallback;
        var options = new VectorOptions { IndexName = Need("INDEX"), Model = Need("MODEL"), ModelDigest = Need("DIGEST"), Dimensions = Number("DIMENSIONS", 768),
            ChunkCharacters = Number("CHUNK_CHARACTERS", 900), OverlapCharacters = Number("OVERLAP_CHARACTERS", 100),
            MaximumMaterialCharacters = Number("MAXIMUM_MATERIAL_CHARACTERS", 128000), BatchSize = Number("BATCH_SIZE", 4) };
        return new(options, new Uri(Need("OLLAMA"), UriKind.Absolute), new Uri(Need("QDRANT"), UriKind.Absolute));
    }
    public static VectorServices? OptionalFromEnvironment()
    {
        // Malformed optional configuration also keeps preparation and independent text search available.
        try { return FromEnvironment(); }
        catch (Exception e) when (e is ArgumentException or FormatException or OverflowException) { return null; }
    }
    public void Dispose() => http.Dispose();
}
