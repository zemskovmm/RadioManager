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
        var model = PreparationTests.Model;
        if (!controlled)
        {
            var path = Environment.GetEnvironmentVariable("RADIOMANAGER_SMOKE_CONFIG") ?? throw new InvalidOperationException();
            using var config = JsonDocument.Parse(await System.IO.File.ReadAllTextAsync(path));
            model = new PreparationModelOptions(new Uri(config.RootElement.GetProperty("endpoint").GetString()!),
                config.RootElement.GetProperty("key").GetString()!, config.RootElement.GetProperty("deployment").GetString()!);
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
            var second = Environment.GetEnvironmentVariable("RADIOMANAGER_SMOKE_CASE") == "correction";
            var original = second
                ? CorrectionOriginal
                : "The fictional town of Alderwick opened a library on Tuesday. The council said it cost 2 million dollars. Officials say it may serve 5,000 residents, but that estimate is not confirmed.";
            var humanTitle = second ? "Bridge opening" : null;
            var topic = (await topics.CreateAsync(new(original, humanTitle, "", "synthetic smoke"))).Topic;
            var attempt = (await processing.TryClaimAsync(topic.Id, TimeSpan.FromMinutes(2)))!;
            using var handler = new CountHandler(controlled ? (second ? CorrectionModel() : LibraryModel()) : new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }, second ? 3 : 4); using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(50) };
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
        readonly int limit;
        internal CountHandler(HttpMessageHandler inner, int limit) : base(inner) { this.limit = limit; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Count) > limit) throw new InvalidOperationException("Inference request budget exhausted.");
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
