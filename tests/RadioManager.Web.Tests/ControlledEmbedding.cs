using System.Net;
using System.Text;
using System.Text.Json;

internal sealed class ControlledEmbedding : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource stop = new();
    private readonly string root;
    public ControlledEmbedding(string root)
    {
        this.root = root; listener.Prefixes.Add("http://127.0.0.1:17461/"); listener.Start(); _ = Run();
    }
    private async Task Run()
    {
        while (!stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync(); } catch (HttpListenerException) { break; } catch (ObjectDisposedException) { break; }
            _ = Respond(context);
        }
    }
    private async Task Respond(HttpListenerContext context)
    {
        try
        {
            string json;
            if (context.Request.Url!.AbsolutePath == "/api/tags") json = JsonSerializer.Serialize(new { models = new[] { new { name = "controlled", digest = new string('a', 64) } } });
            else
            {
                using var reader = new StreamReader(context.Request.InputStream);
                using var body = JsonDocument.Parse(await reader.ReadToEndAsync());
                var input = body.RootElement.GetProperty("input").GetString() ?? "";
                if (input.Contains("slowsemantic", StringComparison.Ordinal))
                {
                    await File.WriteAllTextAsync(Path.Combine(root, "slow-entered"), "");
                    while (!File.Exists(Path.Combine(root, "slow-release")) && !stop.IsCancellationRequested) await Task.Delay(25);
                }
                if (File.Exists(Path.Combine(root, "embedding-outage"))) { context.Response.StatusCode = 503; context.Response.Close(); return; }
                json = "{\"embeddings\":[[1,0,0]]}";
            }
            var bytes = Encoding.UTF8.GetBytes(json); context.Response.ContentType = "application/json"; context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes); context.Response.Close();
        }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or IOException) { }
    }
    public void Dispose() { stop.Cancel(); listener.Close(); stop.Dispose(); }
}
