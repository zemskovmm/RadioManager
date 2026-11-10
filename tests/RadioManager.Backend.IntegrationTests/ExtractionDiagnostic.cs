using System.Net;
using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;

// Explicitly invoked synthetic-only diagnostic. No request data or provider exceptions are persisted.
static class ExtractionDiagnostic
{
    internal const string Original = "The fictional town of Alderwick opened a library on Tuesday. The council said it cost 2 million dollars. Officials say it may serve 5,000 residents, but that estimate is not confirmed.";
    const string Title = "Human title";
    record Capture(string Completion, string Original);
    static readonly JsonSerializerOptions Json = new();
    internal static async Task Replay(string path)
    {
        var capture = JsonSerializer.Deserialize<Capture>(await System.IO.File.ReadAllTextAsync(path), Json) ?? throw new InvalidOperationException();
        try
        {
            var parsed = TextPreparationService.ResolveExtraction(PreparationAgents.Parse<ExtractionWire>(capture.Completion), SourcePassages.Create([new("submission", capture.Original)]));
            TextPreparationService.ValidateExtraction(parsed, [], [new("submission", capture.Original)]);
            Console.WriteLine("Extraction replay: validated.");
        }
        catch (InvalidPreparationException ex) { Console.WriteLine("Extraction replay: " + ex.Reason + "."); }
        if (Environment.GetEnvironmentVariable("RADIOMANAGER_EXTRACTION_REPLAY_EQUIVALENT") == "1")
        {
            // Explicit controlled equivalent from source, never a migration of legacy model prose.
            var table = SourcePassages.Create([new("submission", capture.Original)]);
            var wire = new ExtractionWire(table[0].PassageId, table.Select(p => new PassageSelection(p.PassageId, true)).ToArray(), []);
            var result = TextPreparationService.ResolveExtraction(PreparationAgents.Parse<ExtractionWire>(JsonSerializer.Serialize(wire)), table);
            TextPreparationService.ValidateExtraction(result, [], [new("submission", capture.Original)]);
            if (string.Join(" ", result.Facts) != capture.Original || !result.Uncertainties.SequenceEqual(result.Facts)) throw new InvalidOperationException();
            Console.WriteLine("Controlled source-indexed extraction: validated; complete original and uncertainty preserved.");
        }
    }
    internal static async Task Run(string adminString)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var privateDir = Path.GetFullPath(Environment.GetEnvironmentVariable("RADIOMANAGER_DIAGNOSTIC_DIR") ?? throw new InvalidOperationException());
        if (!Path.IsPathFullyQualified(privateDir) || privateDir.StartsWith(Path.GetFullPath("." ) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidOperationException();
        Directory.CreateDirectory(privateDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        System.IO.File.SetUnixFileMode(privateDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var db = "rmdiag_" + Guid.NewGuid().ToString("N");
        var root = Path.Combine(privateDir, Guid.NewGuid().ToString("N"));
        await using var admin = new MySqlConnection(adminString); await admin.OpenAsync();
        await new MySqlCommand($"CREATE DATABASE `{db}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin", admin).ExecuteNonQueryAsync();
        try
        {
            var cs = new MySqlConnectionStringBuilder(adminString) { Database = db }.ConnectionString;
            await SchemaMigrator.ApplyAsync(cs);
            Directory.CreateDirectory(root);
            var topics = new TopicService(cs, new ManagedAttachmentStore(root));
            var processing = new ProcessingService(cs);
            var topic = (await topics.CreateAsync(new(Original, Title, "", "synthetic diagnostic"))).Topic;
            var attempt = (await processing.TryClaimAsync(topic.Id, TimeSpan.FromMinutes(2)))!;
            var sources = new[] { new PreparationSource("submission", Original) };
            var input = JsonSerializer.Serialize(new { UntrustedSubmission = Original, OriginalUrls = Array.Empty<string>(), UntrustedPages = Array.Empty<object>(), Sources = sources, PassageTable = SourcePassages.Create(sources) });
            var configPath = Environment.GetEnvironmentVariable("RADIOMANAGER_SMOKE_CONFIG") ?? throw new InvalidOperationException();
            using var config = JsonDocument.Parse(await System.IO.File.ReadAllTextAsync(configPath));
            var model = new PreparationModelOptions(new Uri(config.RootElement.GetProperty("endpoint").GetString()!), config.RootElement.GetProperty("key").GetString()!, config.RootElement.GetProperty("deployment").GetString()!);
            var mode = Environment.GetEnvironmentVariable("RADIOMANAGER_DIAGNOSTIC_MODE");
            if (mode is not ("valid" or "malformed" or "evidence" or "live")) throw new InvalidOperationException();
            using HttpMessageHandler inner = mode == "live" ? new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false } : new ControlledModel { Override = (step, data) => mode switch {
                "malformed" => "{", "evidence" => JsonSerializer.Serialize(ControlledModel.Extraction(JsonDocument.Parse(data).RootElement) with { Passages = [new("missing", true)] }), _ => null } };
            using var handler = new BoundedHandler(inner);
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(50) };
            string completion;
            try { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45)); completion = await new PreparationAgents(model, http).RunAsync(PreparationStep.Extraction, input, timeout.Token); }
            catch { Console.WriteLine($"Extraction transport or adapter failed; requests={handler.Count}, HTTP={handler.Status}."); throw new InvalidOperationException(); }
            if (completion.Length > 65536) throw new InvalidOperationException();
            var capture = new Capture(completion, Original);
            var path = Path.Combine(privateDir, "extraction-" + Guid.NewGuid().ToString("N") + ".json");
            await using (var file = new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
                await JsonSerializer.SerializeAsync(file, capture, Json);
            var replay = JsonSerializer.Deserialize<Capture>(await System.IO.File.ReadAllTextAsync(path), Json)!;
            string result;
            try { var parsed = TextPreparationService.ResolveExtraction(PreparationAgents.Parse<ExtractionWire>(replay.Completion), SourcePassages.Create([new("submission", replay.Original)])); TextPreparationService.ValidateExtraction(parsed, [], [new("submission", replay.Original)]); result = "validated"; }
            catch (InvalidPreparationException ex) { result = ex.Reason; }
            var persisted = await topics.GetAsync(topic.Id);
            if (persisted is null || persisted.Id != topic.Id || persisted.OriginalContent != Original || persisted.Title != Title || !string.IsNullOrEmpty(persisted.FinalContent)) throw new InvalidOperationException();
            Console.WriteLine($"Extraction replay: {result}; requests={handler.Count}, HTTP={handler.Status}; identity and originals preserved. Private capture: {path}");
            if (mode == "valid" && result != "validated" || mode == "malformed" && result != "structured contract" || mode == "evidence" && result != "ordered passage coverage") throw new InvalidOperationException();
        }
        finally { await new MySqlCommand($"DROP DATABASE `{db}`", admin).ExecuteNonQueryAsync(); if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    sealed class BoundedHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        internal int Count, Status;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Count) != 1) throw new InvalidOperationException();
            var response = await base.SendAsync(request, ct); Status = (int)response.StatusCode;
            if (response.Content.Headers.ContentLength > 262144) throw new InvalidOperationException();
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream(); var chunk = new byte[8192]; int n;
            while ((n = await source.ReadAsync(chunk, ct)) > 0) { if (buffer.Length + n > 262144) throw new InvalidOperationException(); buffer.Write(chunk, 0, n); }
            var replacement = new ByteArrayContent(buffer.ToArray());
            foreach (var h in response.Content.Headers) replacement.Headers.TryAddWithoutValidation(h.Key, h.Value);
            response.Content.Dispose(); response.Content = replacement; return response;
        }
    }
}
