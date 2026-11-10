using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text.Json;
using OpenAI;
using OpenAI.Chat;

// Opt-in; never print provider responses, configuration, request content or exceptions.
if (Environment.GetEnvironmentVariable("RM_MEDIA_PROBE") != "1") { Console.WriteLine("Set RM_MEDIA_PROBE=1 and RM_MEDIA_CONFIG privately to opt in."); return; }
try {
    using var config = JsonDocument.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("RM_MEDIA_CONFIG")!));
    var root = config.RootElement;
    var endpoint = new Uri(root.GetProperty("endpoint").GetString()!);
    if (endpoint.Scheme != "https") throw new InvalidOperationException();
    var key = root.GetProperty("key").GetString()!;
    var deployment = root.GetProperty("deployment").GetString()!;
    var image = File.ReadAllBytes(Environment.GetEnvironmentVariable("RM_MEDIA_IMAGE")!);
    if (image.Length > 100_000) throw new InvalidOperationException();
    using var handler = new Guard();
    using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 65536 };
    var options = new OpenAIClientOptions { Endpoint = endpoint, RetryPolicy = new ClientRetryPolicy(0), Transport = new HttpClientPipelineTransport(http) };
    var chat = new OpenAIClient(new ApiKeyCredential(key), options).GetChatClient(deployment);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var result = await chat.CompleteChatAsync([new UserChatMessage(ChatMessageContentPart.CreateTextPart("Transcribe exactly the text visible in this image. Preserve any uncertainty."), ChatMessageContentPart.CreateImagePart(BinaryData.FromBytes(image), "image/png"))], new ChatCompletionOptions { MaxOutputTokenCount = 150 }, timeout.Token);
    var text = string.Join(" ", result.Value.Content.Select(c => c.Text));
    // This is a small exact semantic check, not a general vision-quality assessment.
    Console.WriteLine("Inference completed; exact synthetic sentence present: " + text.Contains("The bridge may open Tuesday.", StringComparison.OrdinalIgnoreCase));
} catch { Console.WriteLine("Probe did not complete; details suppressed."); Environment.ExitCode = 1; }
sealed class Guard : DelegatingHandler {
    int count;
    public Guard() : base(new HttpClientHandler { AllowAutoRedirect = false }) { }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
        if (Interlocked.Increment(ref count) != 1) throw new InvalidOperationException();
        var response = await base.SendAsync(request, ct);
        if ((int)response.StatusCode is >= 300 and < 400) { response.Dispose(); throw new InvalidOperationException(); }
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int n;
        while ((n = await stream.ReadAsync(chunk, ct)) != 0) { if (buffer.Length + n > 65536) { response.Dispose(); throw new InvalidOperationException(); } buffer.Write(chunk, 0, n); }
        var bytes = buffer.ToArray();
        response.Content = new ByteArrayContent(bytes);
        return response;
    }
}
