using RadioManager.Storage;

void Pass(string label) => Console.WriteLine("PASS " + label);
if (args.Length == 0)
{
    await AzureNewsResearchTests.Run(Pass);
    FidelityTests.SourcePassagesContract(Pass);
    return;
}
if (args.Length > 2 || args[0] != "--storage") throw new ArgumentException("Use no arguments for the provider contracts, or --storage with test-owned Azurite.");
var connection = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_STORAGE")
    ?? throw new InvalidOperationException("Use the isolated test-storage-local.py preparation fixture.");
if (new Azure.Storage.Blobs.BlobServiceClient(connection).AccountName != "radiotest" ||
    new[] { new Azure.Storage.Blobs.BlobServiceClient(connection).Uri, new Azure.Storage.Queues.QueueServiceClient(connection).Uri,
        new Azure.Data.Tables.TableServiceClient(connection).Uri }.Any(uri => !uri.IsLoopback || uri.Scheme != Uri.UriSchemeHttp))
    throw new InvalidOperationException("Preparation tests require the local runner's disposable Storage account.");
(string Name, Func<AzureWorkspace, Action<string>, Task> Run)[] suites = [
    ("publisher", PreparationTests.AcquiredHeadlines), ("written", WrittenStoryTests.Run), ("research", LeadResearchTests.Run),
    ("voice", VoicePreparationTests.Run), ("article", ArticleTests.Run),
    ("headline", HeadlineTests.Run), ("fidelity", FidelityTests.Run) ];
var selected = suites.Where(s => args.Length == 1 || s.Name == args[1] || args[1] == "stories" &&
    s.Name is "publisher" or "written" or "voice" or "article" or "headline").ToArray();
if (selected.Length == 0) throw new ArgumentException("Unknown preparation suite.");
foreach (var (lane, run) in selected)
{
    var workspace = AzureWorkspace.FromConnectionString(connection, "prep-" + lane, "radiomanagertests");
    await workspace.InitializeAsync();
    await run(workspace, Pass);
}
