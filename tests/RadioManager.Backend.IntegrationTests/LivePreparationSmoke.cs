using System.Net;
using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;

static class LivePreparationSmoke
{
    internal const string CorrectionOriginal = "The town councel say the new bridge open on Monday. It may carry 300 cars a day, but that estimate is unconfirmed.";
    internal const string CorrectionExpected = "The town council says the new bridge opens on Monday. It may carry 300 cars a day, but that estimate is unconfirmed.";
    internal static bool HasExpectedCorrection(string article)
    {
        var prose = System.Text.RegularExpressions.Regex.Replace(article.Trim(), @"\s+", " ");
        return prose == CorrectionExpected || prose == CorrectionExpected.Replace("bridge opens", "bridge will open", StringComparison.Ordinal);
    }
    internal static ControlledModel LibraryModel() => new() { Override = (step, data) => {
        using var doc = JsonDocument.Parse(data);
        const string opening = "The fictional town of Alderwick opened a library on Tuesday.";
        if (step == "Headline")
        {
            var claim = doc.RootElement.GetProperty("ClaimTable").Deserialize<HeadlineClaim[]>()!.Single(c => c.Text == opening);
            return JsonSerializer.Serialize(new NewsHeadline("Alderwick opens library", [claim.ClaimId]));
        }
        if (step != "Fidelity") return null;
        var review = ControlledModel.Verification(doc.RootElement);
        return JsonSerializer.Serialize(review with { Headline = [new("Alderwick opens library", [new("submission", opening)], "Supported",
            "The cited opening sentence supports this shortened opening headline; separate cost and service estimates are omitted.")] });
    } };
    internal static ControlledModel CorrectionModel() => new() { Override = (step, _) => step == "Editorial"
        ? JsonSerializer.Serialize(new NewsArticle(CorrectionExpected)) : null };
    internal static async Task Run(string adminString)
    {
        var controlled = Environment.GetEnvironmentVariable("RADIOMANAGER_SMOKE_CONTROLLED") == "1";
        var leadFile = Environment.GetEnvironmentVariable("RADIOMANAGER_SMOKE_PUBLIC_LEAD_FILE");
        string? submittedArticle = null;
        if (leadFile is not null)
        {
            // Replay only a deliberately selected public lead, never a production Topic, sender or outbox.
            var socket = new MySqlConnectionStringBuilder(adminString).Server;
            var fixture = Path.GetDirectoryName(socket);
            if (OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(socket) || Path.GetFileName(socket) != "mysql.sock"
                || fixture is null || Path.GetDirectoryName(fixture) != Path.GetFullPath(".local") || !Path.GetFileName(fixture).StartsWith("mysql-test.", StringComparison.Ordinal)
                || !Path.IsPathFullyQualified(leadFile) || new FileInfo(leadFile).Length > 64000 || System.IO.File.Exists(leadFile + ".result.json"))
                throw new InvalidOperationException("Replay requires the disposable socket fixture and a new private result path.");
            submittedArticle = await System.IO.File.ReadAllTextAsync(leadFile);
            if (WebSourceService.ExtractLinks(submittedArticle).Count != 1) throw new InvalidOperationException("Replay one submitted article at a time.");
        }
        var model = PreparationTests.Model;
        if (!controlled)
        {
            var path = Environment.GetEnvironmentVariable("RADIOMANAGER_SMOKE_CONFIG") ?? throw new InvalidOperationException();
            var config = JsonSerializer.Deserialize<PreparationModelOptions>(await System.IO.File.ReadAllTextAsync(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            model = config ?? throw new InvalidOperationException("Missing private model configuration.");
        }
        var database = "rmsmoke_" + Guid.NewGuid().ToString("N");
        var root = Path.Combine(Path.GetTempPath(), "rm-smoke-" + Guid.NewGuid().ToString("N"));
        await using var admin = new MySqlConnection(adminString); await admin.OpenAsync();
        await new MySqlCommand($"CREATE DATABASE `{database}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin", admin).ExecuteNonQueryAsync();
        try
        {
            var cs = new MySqlConnectionStringBuilder(adminString) { Database = database }.ConnectionString;
            await SchemaMigrator.ApplyAsync(cs);
            Directory.CreateDirectory(root);
            var topics = new TopicService(cs, new ManagedAttachmentStore(root));
            var processing = new ProcessingService(cs);
            var second = submittedArticle is null && Environment.GetEnvironmentVariable("RADIOMANAGER_SMOKE_CASE") == "correction";
            var original = submittedArticle ?? (second
                ? CorrectionOriginal
                : "The fictional town of Alderwick opened a library on Tuesday. The council said it cost 2 million dollars. Officials say it may serve 5,000 residents, but that estimate is not confirmed.");
            var humanTitle = second ? "Bridge opening" : null;
            var topic = (await topics.CreateAsync(new(original, humanTitle, "", submittedArticle is null ? "synthetic smoke" : "local article replay"))).Topic;
            var attempt = (await processing.TryClaimAsync(topic.Id, TimeSpan.FromMinutes(2)))!;
            using var handler = new CountHandler(controlled ? (submittedArticle is not null ? new ControlledModel() : second ? CorrectionModel() : LibraryModel()) : new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }, second ? 3 : 4, leadFile is not null); using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(50) };
            var service = new TextPreparationService(topics, processing, new TextSearchService(cs), new WebSourceService(), model,
                new() { Lease = TimeSpan.FromMinutes(2), ModelTimeout = TimeSpan.FromSeconds(45), MaximumModelAttempts = 1 }, http);
            var result = await service.PrepareAsync(attempt);
            var persisted = await topics.GetAsync(topic.Id);
            var diagnostics = await processing.GetPreparationDiagnosticsAsync(attempt);
            Console.WriteLine($"Smoke: {handler.Count} inference request(s); provider HTTP {handler.LastStatus}; result {result.Error?.ToString() ?? "published"}.");
            Console.WriteLine("Stages: " + string.Join(", ", diagnostics.Select(d => $"{d.Step}={d.Code}")));
            if (persisted is null || persisted.Id != topic.Id || persisted.OriginalContent != original || (humanTitle is not null && persisted.Title != humanTitle))
                throw new InvalidOperationException("Smoke identity/original/human title preservation failed.");
            Console.WriteLine($"Persistence: identity/original/human title preserved; location {persisted.Location.Folder}; generated fields {(string.IsNullOrEmpty(persisted.FinalContent) && persisted.Title == humanTitle ? "unpublished" : "present")}.");
            if (leadFile is not null && !OperatingSystem.IsWindows())
            {
                await using var file = new FileStream(leadFile + ".result.json", new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
                await JsonSerializer.SerializeAsync(file, new { model.Deployment, controlled, handler.Count, handler.LastStatus, handler.ArticlePassages, persisted.Title, persisted.FinalContent,
                    Stages = diagnostics.Select(d => new { Step = d.Step.ToString(), Code = d.Code.ToString() }) });
                if (result.PublishedTopic is null || persisted.Location.Folder != SystemFolder.Inbox || handler.ArticlePassages.Length == 0
                    || !PreparationHeadline.IsNewsTitle(persisted.Title, []) || string.IsNullOrWhiteSpace(persisted.FinalContent)
                    || persisted.FinalContent.StartsWith("Unconfirmed", StringComparison.OrdinalIgnoreCase)
                    || !diagnostics.Any(d => d.Step == PreparationStep.Fidelity && d.Code == PreparationDiagnosticCode.Validated))
                    throw new InvalidOperationException("Article replay failed; inspect the private result.");
                return; // Real public leads require semantic comparison with the captured page; never print them to the console.
            }
            if (result.PublishedTopic is null || persisted is null || persisted.Id != topic.Id || persisted.Location.Folder != SystemFolder.Inbox || persisted.OriginalContent != original || string.IsNullOrWhiteSpace(persisted.Title) || (humanTitle is not null && persisted.Title != humanTitle) || string.IsNullOrWhiteSpace(persisted.FinalContent) ||
                !diagnostics.Any(d => d.Step == PreparationStep.Extraction && d.Code == PreparationDiagnosticCode.Validated) ||
                (humanTitle is null && !diagnostics.Any(d => d.Step == PreparationStep.Headline && d.Code == PreparationDiagnosticCode.Validated)) ||
                !diagnostics.Any(d => d.Step == PreparationStep.Editorial && d.Code == PreparationDiagnosticCode.Validated) ||
                !diagnostics.Any(d => d.Step == PreparationStep.Fidelity && d.Code == PreparationDiagnosticCode.Validated))
                throw new InvalidOperationException("Smoke did not publish all validated stages.");
            if (second && !HasExpectedCorrection(persisted.FinalContent))
                throw new InvalidOperationException("Smoke did not produce the expected spelling and grammar corrections.");
            // Synthetic output only, for human semantic assessment. No provider details or credentials.
            Console.WriteLine("Synthetic headline: " + persisted.Title);
            Console.WriteLine("Synthetic article: " + persisted.FinalContent);
            Console.WriteLine("Semantic review required: compare every claim and uncertainty against the synthetic input before treating this as successful.");
        }
        finally
        {
            await new MySqlCommand($"DROP DATABASE `{database}`", admin).ExecuteNonQueryAsync();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
    sealed class CountHandler : DelegatingHandler
    {
        internal int Count; internal int LastStatus;
        internal string[] ArticlePassages { get; private set; } = [];

        readonly int limit;
        readonly bool captureArticle;
        internal CountHandler(HttpMessageHandler inner, int limit, bool captureArticle) : base(inner) { this.limit = limit; this.captureArticle = captureArticle; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Count) > limit) throw new InvalidOperationException("Inference request budget exhausted.");
            if (captureArticle && Count == 1)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var user = body.RootElement.GetProperty("messages").EnumerateArray().Last(m => m.GetProperty("role").GetString() == "user");
                using var data = JsonDocument.Parse(user.GetProperty("content").GetString()!);
                if (data.RootElement.TryGetProperty("PassageTable", out var passages)) ArticlePassages = passages.EnumerateArray()
                    .Where(p => Uri.TryCreate(p.GetProperty("SourceId").GetString(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
                    .Select(p => p.GetProperty("Text").GetString()!).ToArray();
            }
            var response = await base.SendAsync(request, ct); LastStatus = (int)response.StatusCode;

            if (Environment.GetEnvironmentVariable("RADIOMANAGER_SMOKE_EVIDENCE_DIR") is { } dir)
            {
                if (OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(dir) || Path.GetFullPath(dir).StartsWith(Path.GetFullPath(".") + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidOperationException();
                Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                System.IO.File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                if (response.Content.Headers.ContentLength > 262144) throw new InvalidOperationException();
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                using var buffer = new MemoryStream(); var chunk = new byte[8192]; int n;
                while ((n = await source.ReadAsync(chunk, ct)) > 0) { if (buffer.Length + n > 262144) throw new InvalidOperationException(); buffer.Write(chunk, 0, n); }
                var bytes = buffer.ToArray();
                await using (var file = new FileStream(Path.Combine(dir, $"response-{Count}.json"), new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
                    await file.WriteAsync(bytes, ct);
                var replacement = new ByteArrayContent(bytes);
                foreach (var header in response.Content.Headers) replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
                response.Content.Dispose(); response.Content = replacement;
            }
            return response;
        }
    }
}
