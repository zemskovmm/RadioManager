using System.Net;

using System.Text;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using RadioManager.Storage;

var connection = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_STORAGE")
    ?? throw new InvalidOperationException("Use the isolated test-storage-local.py fixture.");
var table = new TableClient(connection, "radiomanagertests");
var records = new BlobContainerClient(connection, "records");
var attachments = new BlobContainerClient(connection, "attachments");
var queue = new QueueClient(connection, "work");
var suite = args.SingleOrDefault() ?? "all";
(string Name, Func<AzureWorkspace, Action<bool, string>, Task> Run)[] suites =
[
    ("queue", QueueTests.RunAsync), ("editorial", EditorialTests.RunAsync),
    ("processing", CloudProcessingTests.RunAsync), ("search", CloudSearchTests.RunAsync),
    ("telegram", CloudTelegramTests.RunAsync), ("telegram-links", CloudTelegramTests.RichLinksAsync),
    ("review", CloudReviewLeaseTests.RunAsync), ("runtime", CloudRuntimeTests.RunAsync),
    ("backup", CloudBackupTests.RunAsync),
    ("maintenance", CloudMaintenanceTests.RunAsync), ("team-access", async (workspace, check) =>
    {
        var restoreTarget = Workspace("team-access-restored");
        await restoreTarget.InitializeAsync();
        await CloudTeamAccessTests.RunAsync(workspace, restoreTarget, check);
    })
];
if (suite is not ("all" or "foundation") && !suites.Any(s => s.Name == suite))
    throw new ArgumentException("Unknown Storage test suite.");
var checks = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAILED " + name);
    Interlocked.Increment(ref checks); Console.WriteLine("PASS " + name);
}
AzureWorkspace Workspace(string name) => AzureWorkspace.FromConnectionString(connection, name, "radiomanagertests");
if (suite is "all" or "foundation")
{
    var workspace = Workspace("foundation"); await workspace.InitializeAsync();
    var noOpGeneration = (await workspace.ReadAsync()).Generation;
    await workspace.MutateAsync((tx, ct) => Task.FromResult(true));
    Check((await workspace.ReadAsync()).Generation == noOpGeneration, "unfenced no-op reconciliation creates no permanent receipt or manifest");
    await workspace.MutateAsync(async (tx, ct) => { tx.Set("counter", new Value(0)); await Task.CompletedTask; return true; });
    var before = await workspace.ReadAsync();
    await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => workspace.MutateAsync(async (tx, ct) =>
    {
        var value = await tx.GetAsync<Value>("counter", ct) ?? throw new Exception("Missing counter");
        tx.Set("counter", new Value(value.Number + 1)); return true;
    })));
    Check((await (await workspace.ReadAsync()).GetAsync<Value>("counter"))?.Number == 12, "concurrent writers retain all updates");
    Check((await before.GetAsync<Value>("counter"))?.Number == 0, "prior immutable snapshot stays consistent across commits");
    var generation = (await workspace.ReadAsync()).Generation;
    try
    {
        await workspace.MutateAsync<int>(async (tx, ct) => { tx.Set("discarded", new Value(1)); await Task.Yield(); throw new TestFailure(); });
        throw new Exception("FAILED callback failure was hidden");
    }
    catch (TestFailure) { }
    Check((await workspace.ReadAsync()).Generation == generation, "callback failure publishes no partial state");
    await workspace.MutateAsync(async (tx, ct) =>
    {
        for (var i = 0; i < 205; i++) tx.Set("large:" + i.ToString("D4"), new Value(i));
        tx.Set("content", new Text(new string('x', 100_000)));
        tx.Set("nullable", new NullableValue("previous")); await Task.CompletedTask; return true;
    });
    var large = await workspace.ReadAsync();
    Check((await large.ListAsync<Value>("large:")).Count == 205, "more than 100 changed records publish atomically");
    Check((await large.GetAsync<Text>("content"))?.Content.Length == 100_000, "large content survives Table property limits in verified Blob storage");
    await workspace.MutateAsync(async (tx, ct) => { tx.Set("nullable", new NullableValue(null)); tx.Delete("large:0000"); await Task.CompletedTask; return true; });
    Check((await (await workspace.ReadAsync()).GetAsync<NullableValue>("nullable")) is { Content: null }, "replacement explicitly clears null fields");
    Check((await large.GetAsync<Value>("large:0000")) is not null && (await (await workspace.ReadAsync()).GetAsync<Value>("large:0000")) is null, "deletion changes current visibility without corrupting old snapshots");
    await workspace.MutateAsync((tx, _) =>
    {
        for (var i = 0; i < 100; i++) tx.Set("inline:" + i.ToString("D4"), new Text(new string('z', 59_000)));
        return Task.FromResult(true);
    });
    Check((await (await workspace.ReadAsync()).ListAsync<Text>("inline:")).Count(t => t.Content.Length == 59_000) == 100,
        "near-limit inline records split within the Table transaction payload bound");
    var id = Guid.NewGuid(); var bytes = Encoding.UTF8.GetBytes(new string('a', 90_000));
    var stored = await workspace.UploadAttachmentAsync(id, new MemoryStream(bytes));
    await using (var actual = await workspace.OpenAttachmentAsync(id))
    {
        using var copy = new MemoryStream(); await actual.CopyToAsync(copy);
        Check(stored.ByteLength == bytes.Length && copy.ToArray().SequenceEqual(bytes), "physical original is retained and verified");
    }
    try { await workspace.UploadAttachmentAsync(id, new MemoryStream([1, 2, 3])); throw new Exception("FAILED immutable attachment overwritten"); }
    catch (InvalidDataException) { Check(true, "attachment identity cannot overwrite different bytes"); }
    try
    {
        await workspace.MutateAsync(async (tx, ct) =>
        {
            await tx.FenceAsync(tx.UtcNow.AddSeconds(18), ct);
            tx.Set("expired", new Value(1));
            await Task.Delay(TimeSpan.FromSeconds(20), ct); return true;
        });
        throw new Exception("FAILED expired lease published");
    }
    catch (WorkspaceLeaseExpiredException) { Check(true, "storage server rejects delayed publication after lease expiry"); }
    Check((await (await workspace.ReadAsync()).GetAsync<Value>("expired")) is null, "expired commit leaves staged records invisible");

    using var lost = new LoseCommitResponse();
    using var http = new HttpClient(lost);
    var options = new BlobClientOptions { Transport = new HttpClientTransport(http) }; options.Retry.MaxRetries = 0;
    var ambiguous = AzureWorkspace.FromConnectionString(connection, "foundation", "radiomanagertests", options);
    lost.Armed = true; var calls = 0;
    var result = await ambiguous.MutateAsync(async (tx, ct) => { calls++; tx.Set("confirmed", new Value(42)); await Task.CompletedTask; return 42; });
    Check(result == 42 && calls == 1 && lost.Dropped, "lost commit response resolves exact receipt without rerunning mutation");
}
foreach (var (name, run) in suites)
{
    if (suite != "all" && suite != name) continue;
    var workspace = Workspace(name); await workspace.InitializeAsync();
    await run(workspace, Check);
}
Console.WriteLine($"{checks} real Azure Storage checks passed ({suite}).");

sealed record Value(int Number);
sealed record Text(string Content);
sealed record NullableValue(string? Content);
sealed class TestFailure : Exception;
sealed class LoseCommitResponse : DelegatingHandler
{
    public bool Armed { get; set; }
    public bool Dropped { get; private set; }
    public LoseCommitResponse() : base(new HttpClientHandler { AllowAutoRedirect = false }) { }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await base.SendAsync(request, ct);
        if (Armed && request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/head.json", StringComparison.Ordinal)
            && request.RequestUri.Query == "" && response.StatusCode == HttpStatusCode.Created)
        {
            Armed = false; Dropped = true; response.Dispose(); throw new IOException("Controlled loss of successful commit response.");
        }
        return response;
    }
}
