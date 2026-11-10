using System.Net.Http.Json;
using System.Text.Json;

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
if (args.Length != 1) throw new ArgumentException("Specify qdrant or embedding.");
if (args[0] == "embedding")
{
    // The bound is deliberately well below the model context and enforced before transport.
    async Task<float[]> Embed(string text)
    {
        if (text.Length > 1000) throw new ArgumentOutOfRangeException(nameof(text));
        using var response = await http.PostAsJsonAsync("http://127.0.0.1:11434/api/embed", new { model = "nomic-embed-text:latest", input = text, truncate = false });
        response.EnsureSuccessStatusCode();
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        return json.RootElement.GetProperty("embeddings")[0].EnumerateArray().Select(x => x.GetSingle()).ToArray();
    }
    var q = await Embed("search_query: The city library will open on Monday.");
    var a = await Embed("search_document: On Monday the town's library opens its doors.");
    var b = await Embed("search_document: A spacecraft orbits the planet Mars.");
    if (q.Length != 768 || a.Length != q.Length || b.Length != q.Length) throw new Exception("Unexpected dimensions");
    double Cos(float[] x, float[] y) => x.Zip(y, (u,v) => (double)u*v).Sum() / Math.Sqrt(x.Sum(u => (double)u*u) * y.Sum(v => (double)v*v));
    var related = Cos(q,a); var unrelated = Cos(q,b);
    if (related <= unrelated) throw new Exception("Paraphrase did not rank first");
    try { await Embed(new string('x', 1001)); throw new Exception("Input bound not enforced"); } catch (ArgumentOutOfRangeException) { }
    Console.WriteLine($"PASS actual Ollama embeddings: dimension {q.Length}, input bound 1000 characters, paraphrase {related:F4} > unrelated {unrelated:F4}");
    return;
}
if (args[0] != "qdrant") throw new ArgumentException("Unknown mode");
var baseUrl = "http://127.0.0.1:16333";
var name = "probe_" + Guid.NewGuid().ToString("N");
async Task<JsonDocument> Call(HttpMethod method, string path, object? body = null, bool success = true)
{
    using var request = new HttpRequestMessage(method, baseUrl + path);
    if (body != null) request.Content = JsonContent.Create(body);
    using var response = await http.SendAsync(request);
    if (success) response.EnsureSuccessStatusCode();
    else if (response.IsSuccessStatusCode) throw new Exception("Expected dimension rejection");
    return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
}
async Task Create() { using var _ = await Call(HttpMethod.Put, $"/collections/{name}", new { vectors = new { size = 3, distance = "Cosine" } }); }
async Task Put(int id, float[] vector) { using var _ = await Call(HttpMethod.Put, $"/collections/{name}/points?wait=true", new { points = new[] { new { id, vector } } }); }
async Task<int[]> Search() { using var r = await Call(HttpMethod.Post, $"/collections/{name}/points/search", new { vector = new float[] { 1, 0, 0 }, limit = 10 }); return r.RootElement.GetProperty("result").EnumerateArray().Select(p => p.GetProperty("id").GetInt32()).ToArray(); }
try
{
    await Create();
    using (var _ = await Call(HttpMethod.Put, $"/collections/{name}/points?wait=true", new { points = new[] { new { id = 99, vector = new[] { 1f, 0f } } } }, false)) { }
    // These are authoritative synthetic records, not embeddings or duplicate decisions.
    var records = new Dictionary<int,float[]> { [1] = [1,0,0], [2] = [0,1,0], [3] = [0,0,1] };
    foreach (var (id, vector) in records) await Put(id, vector);
    if ((await Search())[0] != 1) throw new Exception("Initial retrieval failed");
    records[2] = [1,0,0]; await Put(2, records[2]);
    if (!(await Search()).Take(2).Contains(2)) throw new Exception("Update failed");
    records.Remove(1); using (var _ = await Call(HttpMethod.Post, $"/collections/{name}/points/delete?wait=true", new { points = new[] { 1 } })) { }
    if ((await Search()).Contains(1)) throw new Exception("Delete failed");
    // Destroy the derived representation and recreate it from current authoritative records.
    using (var _ = await Call(HttpMethod.Delete, $"/collections/{name}")) { }
    await Create(); foreach (var (id, vector) in records) await Put(id, vector);
    var rebuilt = await Search();
    if (rebuilt.Length != records.Count || rebuilt[0] != 2 || rebuilt.Any(id => !records.ContainsKey(id))) throw new Exception("Rebuild failed");
    Console.WriteLine("PASS Qdrant deterministic vectors: dimension rejection, create, upsert, retrieval, update, delete, collection recreation and full reconstruction");
}
finally { using var _ = await Call(HttpMethod.Delete, $"/collections/{name}"); }
