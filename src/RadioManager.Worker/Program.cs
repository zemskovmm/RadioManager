using System.Runtime.InteropServices;
using MySqlConnector;
using RadioManager.Backend;
using RadioManager.Worker;

try
{
    string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new ArgumentException("Required private configuration is absent.");
    var connection = Required("RADIOMANAGER_MYSQL");
    if (string.IsNullOrWhiteSpace(new MySqlConnectionStringBuilder(connection).Database)) throw new ArgumentException("Dedicated database is required.");
    if (args.SequenceEqual(new[] { "--migrate" }))
    {
        await SchemaMigrator.ApplyAsync(connection);
        Console.WriteLine("Database deployment completed."); return;
    }
    if (args.Length == 1 && args[0] is "--vector-maintain" or "--vector-rebuild" or "--vector-status")
    { await VectorWorker.Run(connection, args[0]); return; }
    if (args.Length != 0) throw new ArgumentException("Unsupported worker arguments.");
    var root = Required("RADIOMANAGER_ATTACHMENTS");
    if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("Absolute managed storage root is required.");
    var store = new ManagedAttachmentStore(root);
    var endpoint = new Uri(Required("RADIOMANAGER_MODEL_ENDPOINT"), UriKind.Absolute);
    var model = new PreparationModelOptions(endpoint, Required("RADIOMANAGER_MODEL_KEY"), Required("RADIOMANAGER_MODEL_DEPLOYMENT"));
    int Number(string name, int fallback) => Environment.GetEnvironmentVariable(name) is string text ? int.Parse(text, System.Globalization.CultureInfo.InvariantCulture) : fallback;
    var dispatch = new DispatchOptions { BatchSize = Number("RADIOMANAGER_BATCH_SIZE", 8), Concurrency = Number("RADIOMANAGER_CONCURRENCY", 2), Interval = TimeSpan.FromSeconds(Number("RADIOMANAGER_DISPATCH_SECONDS", 10)) };
    var policy = new TextPreparationOptions();
    var processing = new ProcessingService(connection);
    using var vectors = VectorServices.OptionalFromEnvironment();
    var imageEnabled = Environment.GetEnvironmentVariable("RADIOMANAGER_IMAGE_ENABLED");
    if (imageEnabled is not (null or "false" or "true")) throw new ArgumentException("Invalid optional image configuration.");
    var image = imageEnabled == "true" ? new ImagePreparationOptions(new PreparationModelOptions(
        new Uri(Required("RADIOMANAGER_IMAGE_ENDPOINT"), UriKind.Absolute), Required("RADIOMANAGER_IMAGE_KEY"), Required("RADIOMANAGER_IMAGE_DEPLOYMENT"))) : null;
    var voiceEnabled = Environment.GetEnvironmentVariable("RADIOMANAGER_VOICE_ENABLED");
    if (voiceEnabled is not (null or "false" or "true")) throw new ArgumentException("Invalid optional voice configuration.");
    var voice = voiceEnabled == "true" ? new VoicePreparationOptions(new Uri(Required("RADIOMANAGER_VOICE_ENDPOINT"), UriKind.Absolute),
        Required("RADIOMANAGER_VOICE_KEY"), Required("RADIOMANAGER_VOICE_MODEL"), Required("RADIOMANAGER_VOICE_FFMPEG")) : null;
    using var preparation = new TextPreparationService(new TopicService(connection, store), processing, vectors?.Retrieval(connection) ?? new HybridSearchService(connection), new WebSourceService(), model, policy, imageCapability: image, voiceCapability: voice, research: new AzureNewsResearch(model));
    // Validate schema before starting Quartz. Runtime deployment does not silently acquire schema privileges.
    await processing.DiscoverEligibleAsync(1);
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Cancel(); });
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => { context.Cancel = true; stop.Cancel(); });
    await using var runner = new DurablePreparationRunner(connection,
        new PreparationDispatcher(processing, preparation, dispatch, policy, code => Console.Error.WriteLine("Preparation runner: " + code)), dispatch);
    await runner.StartAsync(stop.Token);
    Console.WriteLine("Private preparation worker started.");
    try { await Task.Delay(Timeout.Infinite, stop.Token); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
}
catch (Exception)
{
    Console.Error.WriteLine("Worker failed. Check private configuration, schema and database availability; details suppressed.");
    Environment.ExitCode = 1;
}
