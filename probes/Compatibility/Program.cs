using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using MySqlConnector;
using OpenAI;
using OpenAI.Chat;
using Quartz;
using Qdrant.Client;
using Compatibility;

if (args.Contains("--serve"))
{
    var builder = WebApplication.CreateBuilder(args);
    builder.Services.AddRazorComponents().AddInteractiveServerComponents();
    var app = builder.Build();
    app.UseAntiforgery();
    app.MapRazorComponents<ProbePage>().AddInteractiveServerRenderMode();
    await app.RunAsync("http://127.0.0.1:5119");
    return;
}

// Synthetic transport-independent workflow: no editorial behavior or model calls.
Func<string, string> normalize = input => input.Trim();
Func<string, string> verify = input => input == "compatibility" ? "workflow-ok" : throw new InvalidOperationException();
var first = normalize.BindAsExecutor("NormalizeProbeInput");
var second = verify.BindAsExecutor("VerifyProbeInput");
var workflow = new WorkflowBuilder(first).AddEdge(first, second).WithOutputFrom(second).Build();
await using var run = await InProcessExecution.RunAsync(workflow, " compatibility ");
if (!run.NewEvents.OfType<ExecutorCompletedEvent>().Any(e => e.Data?.ToString() == "workflow-ok"))
    throw new InvalidOperationException("Workflow did not produce expected output.");
Console.WriteLine("PASS Agent Framework workflow execution");
using var syntheticHandler = new SyntheticChatHandler();
using var syntheticHttp = new HttpClient(syntheticHandler);
var syntheticOptions = new OpenAIClientOptions
{
    Endpoint = new Uri("https://compatibility.invalid/openai/v1/"),
    RetryPolicy = new ClientRetryPolicy(0),
    Transport = new HttpClientPipelineTransport(syntheticHttp)
};
var syntheticAgent = CreateProbeAgent("synthetic-unused-credential", "synthetic-model", syntheticOptions);
var syntheticResponse = await syntheticAgent.RunAsync("Compatibility check.");
if (syntheticResponse.Text.Trim() != "compatibility-ok" || syntheticHandler.RequestCount != 1)
    throw new InvalidOperationException("Synthetic agent/provider contract failed.");
Console.WriteLine("PASS Agent Framework OpenAI adapter over synthetic transport (one chat-completion POST; no network)");

// Construct persistence and client APIs without contacting absent local services.
const string connectionString = "Server=localhost;Database=compatibility_probe;User ID=probe";
// A builder validates the current supported configuration surface; do not initialize a DB.
var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
services.AddQuartz(q => q.UsePersistentStore(store =>
{
    store.UseMySqlConnector(db => db.ConnectionString = connectionString);
    store.UseSystemTextJsonSerializer();
}));
using var mysql = new MySqlConnection(connectionString);
using var qdrant = new QdrantClient("localhost");
Console.WriteLine("PASS Quartz MySQL persistent-store configuration and MySQL/Qdrant client construction (no server I/O)");

if (!args.Contains("--live")) return;
var index = Array.IndexOf(args, "--config");
if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--live requires --config with a private JSON file.");
var configPath = Path.GetFullPath(args[index + 1]);
var config = JsonSerializer.Deserialize<InferenceConfig>(await File.ReadAllTextAsync(configPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
var supplied = new Uri(config.Endpoint);
if (supplied.Scheme != "https" || !supplied.Host.EndsWith(".services.ai.azure.com", StringComparison.OrdinalIgnoreCase))
    throw new ArgumentException("Expected an HTTPS Foundry project endpoint.");
// Reserve the only live attempt before constructing any network client. Never overwrite.
if (string.IsNullOrWhiteSpace(config.Deployment)) throw new ArgumentException("Configuration requires an explicit discovered deployment.");
var marker = Path.Combine(Path.GetDirectoryName(configPath)!, "live-inference.attempted");
using (File.Open(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
var options = new OpenAIClientOptions
{
    Endpoint = new Uri(supplied.GetLeftPart(UriPartial.Authority) + "/openai/v1/"),
    RetryPolicy = new ClientRetryPolicy(0)
};
try
{
    AIAgent agent = CreateProbeAgent(config.Key, config.Deployment, options);
    var response = await agent.RunAsync("Compatibility check.", cancellationToken: new CancellationTokenSource(TimeSpan.FromSeconds(45)).Token);
    if (response.Text.Trim() != "compatibility-ok") throw new InvalidOperationException("Unexpected compatibility response.");
    Console.WriteLine("PASS live Agent Framework/provider text integration (one request, retries disabled)");
}
catch (ClientResultException ex)
{
    Console.Error.WriteLine($"FAIL provider HTTP {ex.Status}; response details suppressed");
    Environment.ExitCode = 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"FAIL live integration: {ex.GetType().Name}; details suppressed");
    Environment.ExitCode = 1;
}
static AIAgent CreateProbeAgent(string key, string deployment, OpenAIClientOptions options) =>
    new OpenAIClient(new ApiKeyCredential(key), options).GetChatClient(deployment)
        .AsAIAgent(new ChatClientAgentOptions
        {
            Name = "CompatibilityOnly",
            // Completion budgets include reasoning, not just the short visible answer.
            ChatOptions = new() { Instructions = "Reply with exactly compatibility-ok. Do not use tools.", MaxOutputTokens = 4096 }
        });

record InferenceConfig(string Endpoint, string Key, string Deployment);

sealed class SyntheticChatHandler : HttpMessageHandler
{
    public int RequestCount { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestCount++;
        if (request.Method != HttpMethod.Post || request.RequestUri?.AbsolutePath != "/openai/v1/chat/completions")
            throw new InvalidOperationException("Unexpected adapter request shape.");
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        if (!body.RootElement.TryGetProperty("max_completion_tokens", out var budget) || budget.GetInt32() != 4096 || body.RootElement.TryGetProperty("max_tokens", out _) || body.RootElement.TryGetProperty("tools", out _))
            throw new InvalidOperationException("Unexpected reasoning-inclusive completion budget or tools.");
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"id":"synthetic-probe","object":"chat.completion","created":1,"model":"synthetic-model","choices":[{"index":0,"message":{"role":"assistant","content":"compatibility-ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
                """, System.Text.Encoding.UTF8, "application/json")
        };
    }
}
