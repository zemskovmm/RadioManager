using System.Net.Http.Json;
using System.Text.Json;

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
if (args is not ["embedding"]) throw new ArgumentException("Specify embedding.");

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
