using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using RadioManager.Backend;
using RadioManager.Storage;
using RadioManager.Telegram;
using RadioManager.Web;

public static class CloudConsoleTests
{
    private static readonly Guid MissingTopic = new("11111111-1111-4111-8111-111111111111");

    // Run through tools/test-storage-local.py, which owns the disposable loopback Storage account.
    public static async Task RunAsync()
    {
        var connection = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_STORAGE")
            ?? throw new InvalidOperationException("Cloud console requires the isolated RADIOMANAGER_TEST_STORAGE fixture.");
        var name = "console-" + Guid.NewGuid().ToString("N")[..20];
        // This SDK factory rejects non-loopback Blob, Table and Queue endpoints before any request.
        var workspace = AzureWorkspace.FromConnectionString(connection, name, "radiomanagertests");
        var keyContainer = new BlobContainerClient(connection, "keys");
        if (!keyContainer.Uri.IsLoopback) throw new InvalidOperationException("Loopback key storage required.");
        var root = Path.GetFullPath(Path.Combine(".AI/artifacts/storage-cloud", name));
        Directory.CreateDirectory(root);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // Reserve an OS-selected unused port; Kestrel must bind it itself or fail (never reuse a server).
        var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
        if (port == 7443) throw new InvalidOperationException("Refusing the unrelated local server port.");
        var origin = $"https://localhost:{port}";
        var config = new Dictionary<string, string?>
        {
            ["RadioManager__StorageMode"] = "Azure", ["RadioManager__HostingMode"] = "DirectTls",
            ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "false", // Real TLS; no synthetic forwarded identity/scheme headers.
            ["RadioManager__PublicOrigin"] = origin,
            ["Google__ClientId"] = "controlled-console-client", ["Google__ClientSecret"] = "controlled-console-secret",
            ["Google__ApprovedEmails__0"] = "team@example.test",
            ["RADIOMANAGER_TELEGRAM_BOT_ID"] = "12345", ["RADIOMANAGER_TELEGRAM_USERNAME"] = "radio_test_bot",
            ["RADIOMANAGER_TELEGRAM_USERS"] = "{\"42\":\"seed-presenter\"}", ["RADIOMANAGER_TELEGRAM_WEBHOOK_SECRET"] = "controlled_webhook_secret",
            ["RADIOMANAGER_STORAGE_ACCOUNT"] = "", ["RADIOMANAGER_WORKSPACE"] = name, ["RADIOMANAGER_TELEGRAM_TOKEN"] = "",
            ["RADIOMANAGER_EMBEDDING_ENABLED"] = "false" // No ambient provider; the test DI supplies an explicit HTTP transport below.
        };
        var saved = config.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        using var embeddingTransport = new DeterministicEmbeddingTransport();
        using var embeddingHttp = new HttpClient(embeddingTransport);
        using var vectors = CloudVectorServices.Create(new(new Uri("https://embedding.example.test/embeddings"),
            "controlled-embedding-key", "controlled-v1", "fixture-v1", new VectorOptions
            {
                IndexName = "rmv_console", Model = "controlled-console", ModelDigest = new string('a', 64),
                Dimensions = 3, ChunkCharacters = 900, OverlapCharacters = 100, BatchSize = 4,
                DocumentPrefix = "", QueryPrefix = ""
            }, CloudEmbeddingAuthentication.Bearer), embeddingHttp);
        Process? process = null;
        Task<string>? stdout = null, stderr = null;
        try
        {
            await workspace.InitializeAsync();
            await keyContainer.CreateIfNotExistsAsync(PublicAccessType.None);
            var keys = keyContainer.GetBlobClient(name + ".xml");
            var topics = new CloudTopicService(workspace);
            Require(await topics.GetAsync(MissingTopic) is null, "the negative link uses an absent Topic ID");
            var episodes = new CloudEpisodeService(workspace);
            var composition = new CloudCompositionService(workspace);
            var bytes = Encoding.UTF8.GetBytes("Radio Manager isolated cloud attachment\nOriginal bytes survive editorial moves.\n");
            const string source = "telegram:42:71";
            var editable = (await topics.CreateAsync(new("https://news.example.org/report", "Cloud editable item",
                "## Cloud article\nA retained **fact**.", "Fixture presenter · private-producer@example.test", source, Attachments:
                [new("cloud-original.txt", "text/plain", AttachmentKind.Attachment, new MemoryStream(bytes))]))).Topic;
            await workspace.MutateAsync((tx, _) =>
            {
                const string key = "telegram-source:12345:42:71";
                var payload = JsonSerializer.Serialize(new { message = new { message_id = 71, date = new DateTimeOffset(tx.UtcNow).ToUnixTimeSeconds(), chat = new { id = 42 },
                    from = new { id = 42, is_bot = false, first_name = "Fixture presenter", username = "nightdesk" }, text = editable.OriginalContent } });
                tx.Set(CloudTelegramRecords.OriginKey(source), new CloudTelegramOrigin(source, 12345, 42, 71, 42, "Fixture presenter"));
                tx.Set(key, new CloudTelegramSource(key, 12345, 42, 71, 42, "Fixture presenter", payload, CloudTelegramRecords.Hash(payload),
                    new string('b', 32), tx.UtcNow) { State = "Done", Outcome = "persisted", TopicId = editable.Id });
                return Task.FromResult(true);
            });
            editable = await composition.MoveToFolderAsync(editable.Id, editable.Revision, SystemFolder.Inbox);
            foreach (var title in new[] { "Morning brief", "Evening brief" })
            {
                var brief = (await topics.CreateAsync(new(title, title, "Bulletin notes.", "@nightdesk"))).Topic;
                await composition.MoveToFolderAsync(brief.Id, brief.Revision, SystemFolder.Inbox);
            }
            var archive = (await topics.CreateAsync(new("Archive original", "Call the producer off air", "Unconfirmed lead: a private note.", "Fixture archive"))).Topic;
            archive = await topics.SaveAsync(archive.Id, new(archive.Revision, archive.OriginalContent, "Archive cloud item", "Archived astronomy bulletin."));
            await topics.SetNeedsDemoAsync(archive.Id, archive.Revision, true);
            await composition.AppendToCurrentAsync(archive.Id, archive.Revision, await episodes.GetCurrentAsync());
            var aired = await episodes.AirCurrentAsync(await episodes.GetCurrentAsync());
            await episodes.SaveAsync(aired.HistoricalEpisode.Id, new(aired.HistoricalEpisode.Revision, new DateOnly(2026, 11, 1), "Cloud archive theme", false));
            var running = (await topics.CreateAsync(new("Current original", "Cloud running order item", "Cloud running order item\nCurrent programme notes.", "Fixture presenter", Attachments:
                [new("map.txt", "text/plain", AttachmentKind.Attachment, new MemoryStream(bytes)), new("schedule.txt", "text/plain", AttachmentKind.Attachment, new MemoryStream(bytes))]))).Topic;
            var review = (await topics.CreateAsync(new("Review original", "Cloud review item", "", "Fixture reviewer"))).Topic;
            // Predecessor-shaped assessment: two possible matches and one unrelated retrieval hit.
            var processing = new CloudProcessingService(workspace);
            var oldAttempt = (await processing.TryClaimAsync(review.Id, TimeSpan.FromMinutes(2)))!;
            await processing.RecordFailureAsync(oldAttempt, ProcessingError.ImageUnderstandingUnavailable, true, TimeSpan.Zero);
            var failed = (await topics.GetAsync(review.Id))!;
            await processing.RetryAsync(failed.Id, failed.Revision);
            var assessment = (await processing.TryClaimAsync(review.Id, TimeSpan.FromMinutes(2)))!;
            var matches = new SimilarityReview([new(editable.Id.ToString(), "Uncertain", false, "Possibly the same announcement."),
                new(running.Id.ToString(), "Unrelated", false, "Different event."), new(archive.Id.ToString(), "Uncertain", false, "Possibly the same bulletin.")]);
            await processing.SaveIntermediateAsync(assessment, PreparationStep.Similarity, new string('A', 64), JsonSerializer.Serialize(matches));
            await processing.RecordPreparationDiagnosticAsync(assessment, PreparationStep.Similarity, PreparationDiagnosticCode.Validated);
            await processing.PublishAsync(assessment, new("Review notes.", null, PreparationDisposition.Review));
            // Before explicit links existed, only the completed attempt and its validated judgments were stored.
            await workspace.MutateAsync((tx, _) => { tx.Delete($"duplicate-links:{review.Id:D}"); return Task.FromResult(true); });
            var index = new CloudVectorIndex(workspace, vectors.Embedding, vectors.Options);
            for (var i = 0; ; i++)
            {
                var batch = await index.RunBatchAsync();
                Require(batch.Failure is null && !batch.ArchiveBoundReached, "deterministic Storage vector indexing");
                if (!batch.HasMore) break;
                Require(i < 20, "finite fixture vector sweep");
            }
            // Create and air the programmes through the current writer before reading them as a visitor.
            foreach (var (day, edition) in new[] { (6, "Harbour"), (7, "Valley") })
            {
                await episodes.SaveVirtualCurrentAsync(await episodes.GetCurrentAsync(), new(2031, 4, day), edition, false);
                foreach (var n in Enumerable.Range(1, 7))
                {
                    var original = n % 2 == 0 ? $"This is the article for the show: https://news.example.org/{edition.ToLowerInvariant()}/{n}" : "Private submission";
                    var summary = edition == "Harbour" && n == 4 ? "Lead with the afternoon sailing." : "Saved summary.";
                    if (edition == "Valley" && n == 3)
                    {
                        const string project = "https://github.com/radio-fixture/story-source?utm_source=weekly_digest";
                        original = "The valley newsroom released a new timetable.\n\n" + project;
                        summary += "\n\n" + project;
                    }
                    if (n == 2)
                    {
                        const string briefing = "https://desk.example.org/briefings/interview";
                        original += $"\nOff-air:\n{briefing}.";
                        summary += $"\n\n[Public update](https://bulletin.example.org/{edition.ToLowerInvariant()}/update)\n\n{briefing}";
                    }
                    var item = (await topics.CreateAsync(new(original, $"{edition} bulletin {n}", summary + "\n\n## Presenter notes\nInternal note.", "Fixture sender"))).Topic;
                    await composition.AppendToCurrentAsync(item.Id, item.Revision, await episodes.GetCurrentAsync());
                }
                await episodes.AirCurrentAsync(await episodes.GetCurrentAsync());
            }
            await composition.AppendToCurrentAsync(running.Id, running.Revision, await episodes.GetCurrentAsync());
            var current = await episodes.GetCurrentAsync();
            var seededLocations = (await workspace.ReadAsync()).Keys("location:").ToHashSet(StringComparer.Ordinal);
            foreach (var pair in config) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            using var rsa = RSA.Create(2048);
            var certificateRequest = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("localhost"); certificateRequest.CertificateExtensions.Add(san.Build());
            using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            await using var factory = new CloudConsoleFactory(workspace, keys, vectors);
            factory.UseKestrel(o => o.Listen(IPAddress.Loopback, port, l => l.UseHttps(certificate)));
            using var client = factory.CreateClient(new() { BaseAddress = new Uri(origin), AllowAutoRedirect = false });
            using (var scope = factory.Services.CreateScope())
            {
                Require(scope.ServiceProvider.GetRequiredService<ITopicService>() is CloudTopicService
                    && scope.ServiceProvider.GetRequiredService<IEpisodeService>() is CloudEpisodeService
                    && scope.ServiceProvider.GetRequiredService<ICompositionService>() is CloudCompositionService
                    && scope.ServiceProvider.GetRequiredService<IHybridSearchService>() is CloudSearchService,
                    "production cloud service registrations, not test service substitutes");
            }
            var fixture = Path.Combine(root, "fixture.json");
            await File.WriteAllTextAsync(fixture, JsonSerializer.Serialize(new
            {
                origin, topic = editable.Id, running = running.Id, archive = archive.Id, archiveEpisode = aired.HistoricalEpisode.Id, review = review.Id,
                readyUrl = PresenterLinks.Topic(new Uri(origin), editable.Id).AbsoluteUri,
                reviewUrl = PresenterLinks.Topic(new Uri(origin), review.Id).AbsoluteUri,
                missingUrl = PresenterLinks.Topic(new Uri(origin), MissingTopic).AbsoluteUri,
                attachment = editable.Attachments.Single().Id, sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                savedTitle = "Cloud browser saved title", savedContent = "## Browser article\nDurable **cloud** notes.", evidence = root
            }));
            process = Process.Start(new ProcessStartInfo("node")
            {
                ArgumentList = { "tests/RadioManager.Web.Tests/cloud-console-browser.cjs", fixture },
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            }) ?? throw new InvalidOperationException("Browser process did not start.");
            stdout = process.StandardOutput.ReadToEndAsync(); stderr = process.StandardError.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            long? beforeRecovery = null;
            Topic? comparisonHold = null;
            ProcessingAttempt? comparisonAttempt = null;
            Topic? retainedPicture = null;
            const string pictureEvidence = "Original image: footbridge.png";
            const string writtenPictureLead = "The restored footbridge opens on Monday.\n\n**Update:** cyclists must dismount.";
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aP8sAAAAASUVORK5CYII=");
            // Only a private file rendezvous drives a second writer/readback; no test HTTP routes or auth bypass.
            while (!process.HasExited)
            {
                foreach (var action in new[] { "assert-opened", "embedding-outage", "assert-saved", "concurrent-save", "assert-conflict", "assert-order", "before-recovery", "assert-recovery-draft", "edit-running", "assert-final", "no-headline", "new-headline", "hold-for-comparison", "assert-title-filed", "retain-picture", "assert-picture-saved", "assert-picture-regenerated" })
                {
                    var signal = Path.Combine(root, action);
                    if (!File.Exists(signal)) continue;
                    File.Delete(signal);
                    // A fresh SDK/service instance proves durable state rather than the UI's or seed service's memory.
                    var reopened = AzureWorkspace.FromConnectionString(connection, name, "radiomanagertests");
                    var reader = new CloudTopicService(reopened);
                    var actual = await reader.GetAsync(editable.Id, deadline.Token) ?? throw new Exception("Fixture Topic missing.");
                    if (action == "assert-opened")
                        Require(actual.Revision == editable.Revision && actual.Location == editable.Location && actual.Title == editable.Title
                            && actual.FinalContent == editable.FinalContent, "opening the approved ready link leaves its Topic unchanged");
                    if (action == "embedding-outage") embeddingTransport.Unavailable = true;
                    if (action == "before-recovery") beforeRecovery = (await reopened.ReadAsync(deadline.Token)).Generation;
                    if (action == "assert-recovery-draft")
                        Require((await reopened.ReadAsync(deadline.Token)).Generation == beforeRecovery, "loading the submitted text into a draft made no workspace commit or preparation wake");
                    if (action == "assert-saved")
                        Require(actual.Title == "Cloud browser saved title" && actual.FinalContent == "## Browser article\nDurable **cloud** notes."
                            && actual.OriginalContent == editable.OriginalContent && actual.Revision > editable.Revision && actual.Location.Folder == SystemFolder.Inbox
                            && (await reopened.ReadAsync(deadline.Token)).Keys("processing:").SequenceEqual([CloudRecords.ProcessingKey(review.Id)]), "browser Save durable and editorial-only; the Review fixture is the only processed story");
                    if (action == "concurrent-save")
                        await reader.SaveAsync(actual.Id, new(actual.Revision, actual.OriginalContent, "Other presenter title", "## Concurrent article\nOther presenter durable note."), deadline.Token);
                    if (action == "assert-conflict")
                        Require(actual.Title == "Other presenter title" && actual.FinalContent == "## Concurrent article\nOther presenter durable note."
                            && actual.Location.Folder == SystemFolder.Inbox, "stale browser save did not overwrite the concurrent commit");
                    if (action == "assert-order")
                    {
                        var ordered = await new CloudCompositionService(reopened).GetCurrentAsync(deadline.Token);
                        Require(ordered.Current.Episode?.Id == current.Episode!.Id && ordered.Topics.Select(t => t.Id).SequenceEqual(new[] { editable.Id, running.Id }),
                            "browser append/reorder persisted through real Storage");
                        Require(actual.FinalContent == "## Concurrent article\nOther presenter durable note.", "dropping a card does not save the pending editor input");
                    }
                    if (action == "edit-running")
                    {
                        var other = (await reader.GetAsync(running.Id, deadline.Token))!;
                        await reader.SaveAsync(other.Id, new(other.Revision, other.OriginalContent, other.Title, "Updated by another presenter."), deadline.Token);
                    }
                    if (action == "assert-final")
                    {
                        var readerEpisodes = new CloudEpisodeService(reopened);
                        var successor = await readerEpisodes.GetCurrentAsync(deadline.Token);
                        var historical = await new CloudCompositionService(reopened).GetEpisodeAsync(current.Episode!.Id, deadline.Token);
                        Require(successor.Episode is null && successor.Generation == current.Generation + 1
                            && historical.Episode.Aired && !historical.Episode.IsCurrent && historical.Episode.BroadcastDate == new DateOnly(2026, 11, 12)
                            && historical.Episode.Theme == "Cloud browser programme" && historical.Topics.Select(t => t.Id).SequenceEqual(new[] { running.Id })
                            && actual.Location.Folder == SystemFolder.Inbox && actual.Title == "Other presenter title"
                            && seededLocations.SetEquals((await reopened.ReadAsync(deadline.Token)).Keys("location:")), "air/rollover/history/removal preserve unique Topic identities");
                        await using var content = await reader.OpenAttachmentAsync(actual.Id, actual.Attachments.Single().Id, deadline.Token);
                        Require(string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(content, deadline.Token)), editable.Attachments.Single().Sha256, StringComparison.OrdinalIgnoreCase),
                            "physical original hash survives browser save and moves");
                    }
                    if (action is "no-headline" or "new-headline" or "hold-for-comparison")
                    {
                        var processor = new CloudProcessingService(reopened);
                        var attempt = await processor.TryClaimAsync(actual.Id, TimeSpan.FromMinutes(1), deadline.Token) ?? throw new Exception("Regenerated work was not claimable");
                        var title = action == "new-headline" ? "Ferry service resumes" : null;
                        if (action == "hold-for-comparison")
                        {
                            await processor.RecordPreparationDiagnosticAsync(attempt, PreparationStep.Fidelity, PreparationDiagnosticCode.EvidenceMismatch, deadline.Token);
                            await processor.RecordPreparationDiagnosticAsync(attempt, PreparationStep.TitleRecovery, PreparationDiagnosticCode.NoSafeTitle, deadline.Token);
                            comparisonAttempt = attempt;
                        }
                        var topic = await processor.PublishAsync(attempt, action == "hold-for-comparison"
                            ? new("Retained comparison copy.", null, PreparationDisposition.Review, DuplicateTargetIds: [archive.Id])
                            : new("Saved preparation.", title, PreparationDisposition.Inbox), deadline.Token);
                        if (action == "hold-for-comparison") comparisonHold = topic;
                        Require(topic.Location.Folder == (title is null ? SystemFolder.AiProcessing : SystemFolder.Inbox), "only the titled completion reaches Inbox");
                    }
                    if (action == "assert-title-filed")
                    {
                        var completion = await (await reopened.ReadAsync(deadline.Token)).GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(comparisonAttempt!.AttemptId), deadline.Token);
                        Require(actual.Location.Folder == SystemFolder.Review && actual.Title == "Presenter's comparison title" && actual.Revision == comparisonHold!.Revision + 1 &&
                            actual.FinalContent == comparisonHold.FinalContent && actual.OriginalContent == comparisonHold.OriginalContent && actual.Attachments.SequenceEqual(comparisonHold.Attachments) &&
                            completion?.TopicRevision == actual.Revision && (await new CloudCompositionService(reopened).GetDuplicateTargetsAsync(actual.Id, deadline.Token)).Single().Id == archive.Id,
                            "the browser resolved the exact retained comparison and original attempt without regeneration");
                    }
                    if (action == "retain-picture")
                    {
                        var picture = (await reader.CreateAsync(new(pictureEvidence, null, "", "Picture fixture", Attachments:
                            [new("footbridge.png", "image/png", AttachmentKind.OriginalImage, new MemoryStream(png))]), deadline.Token)).Topic;
                        var processor = new CloudProcessingService(reopened);
                        var owner = (await processor.TryClaimAsync(picture.Id, TimeSpan.FromMinutes(2), deadline.Token))!;
                        retainedPicture = await processor.RetainPictureAsync(owner, deadline.Token);
                        await File.WriteAllTextAsync(signal + "-data", JsonSerializer.Serialize(new
                        {
                            id = retainedPicture.Id, attachment = retainedPicture.Attachments.Single().Id, sha256 = Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant(),
                            lead = writtenPictureLead
                        }), deadline.Token);
                    }
                    if (action is "assert-picture-saved" or "assert-picture-regenerated")
                    {
                        var held = retainedPicture ?? throw new InvalidOperationException("Missing picture fixture.");
                        var picture = (await reader.GetAsync(held.Id, deadline.Token))!;
                        var state = await new CloudProcessingService(reopened).GetDiagnosticsAsync(held.Id, deadline.Token);
                        var hasPrepareSignal = (await reopened.ReadAsync(deadline.Token)).Keys($"signal:prepare:{held.Id:D}").Any();
                        await using var image = await reader.OpenAttachmentAsync(held.Id, held.Attachments.Single().Id, deadline.Token);
                        Require(picture.Title is null && picture.OriginalContent == pictureEvidence && picture.Attachments.SequenceEqual(held.Attachments)
                            && (await SHA256.HashDataAsync(image, deadline.Token)).SequenceEqual(SHA256.HashData(png))
                            && state is { AttemptNumber: 1, AttemptId: null, LeaseUntilUtc: null, RetryAtUtc: null, Error: null },
                            "both Save and regeneration retain the original picture evidence and its actual bytes without starting an attempt");
                        var input = await reader.GetForPreparationAsync(held.Id, deadline.Token);
                        if (action == "assert-picture-saved")
                            Require(picture.FinalContent == writtenPictureLead && picture.Location.Folder == SystemFolder.RawInput && state?.Stage == ProcessingStage.AwaitingText
                                && !hasPrepareSignal && input.Topic?.OriginalContent == pictureEvidence, "Save changes only the body: no picture preparation input or wake");
                        else
                            Require(picture.FinalContent == "" && picture.Location.Folder == SystemFolder.AiProcessing && state?.Stage == ProcessingStage.Waiting
                                && hasPrepareSignal && input.Topic?.OriginalContent == writtenPictureLead && input.Addressing is null,
                                "explicit regeneration queues the picture with the exact saved body as working input");
                    }
                    await File.WriteAllTextAsync(signal + "-done", "verified", deadline.Token);
                }
                await Task.Delay(50, deadline.Token);
            }
            await File.WriteAllTextAsync(Path.Combine(root, "browser.stdout.log"), await stdout);
            await File.WriteAllTextAsync(Path.Combine(root, "browser.stderr.log"), await stderr);
            Console.Write(await stdout); Console.Error.Write(await stderr);
            Require(process.ExitCode == 0, "real Chromium qualification (see ignored evidence directory)");
            Require((await keys.ExistsAsync()).Value && (await keys.DownloadContentAsync()).Value.Content.ToString().Contains("<key"), "Blob Data Protection key ring persisted");
            Require(factory.Transport.Calls == 4 && embeddingTransport.DocumentCalls > 0 && embeddingTransport.SemanticQueryCalls > 0 && embeddingTransport.RejectedCalls > 0,
                "actual Google and deterministic embedding HTTP backchannels exercised");
            using var teamBrowser = Process.Start(new ProcessStartInfo("node")
            {
                ArgumentList = { "tests/RadioManager.Web.Tests/team-access-browser.cjs", origin }, UseShellExecute = false
            }) ?? throw new InvalidOperationException("Team access browser did not start.");
            using var teamDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            try { await teamBrowser.WaitForExitAsync(teamDeadline.Token); }
            finally { if (!teamBrowser.HasExited) { teamBrowser.Kill(entireProcessTree: true); await teamBrowser.WaitForExitAsync(); } }
            Require(teamBrowser.ExitCode == 0, "team access browser");
            var access = await new CloudTeamAccessStore(workspace, new(["team@example.test"], new() { [42] = "seed-presenter" })).ReadAsync();
            Require(access.Emails.SequenceEqual(["new@example.test"]) && access.TelegramUsers.Count == 1
                && access.TelegramUsers.GetValueOrDefault(43) == "new-presenter", "fresh store sees the browser grants and revocations");
            Console.WriteLine("PASS cloud console: real Chromium hydration, Storage editorial conflict/durability, semantic/text independence, episode order/air/moves and private attachment hashes; Production host, actual OAuth cookie and Blob keys. No live identity or inference.");
            Console.WriteLine("Evidence: " + root);
        }
        finally
        {
            if (process is not null)
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
                if (stdout is not null) await File.WriteAllTextAsync(Path.Combine(root, "browser.stdout.log"), await stdout);
                if (stderr is not null) await File.WriteAllTextAsync(Path.Combine(root, "browser.stderr.log"), await stderr);
                process.Dispose();
            }
            foreach (var pair in saved) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            // The harness removes its entire isolated account. Keep only synthetic screenshots/results locally.
            File.Delete(Path.Combine(root, "fixture.json"));
        }
    }

    private static void Require(bool value, string label) { if (!value) throw new Exception("FAILED cloud console: " + label); }

    private sealed class CloudConsoleFactory(AzureWorkspace workspace, BlobClient keys, CloudVectorServices vectors) : WebApplicationFactory<WebHostMarker>
    {
        public GoogleTransport Transport { get; } = new()
        {
            Identity = """{"sub":"cloud-console-user","email":"team@example.test","email_verified":true,"name":"Cloud Presenter"}""",
            IdentitiesByCode =
            {
                ["outsider"] = """{"sub":"outsider","email":"outsider@example.test","email_verified":true}""",
                ["new-member"] = """{"sub":"new","email":"new@example.test","email_verified":true}""",
                ["unverified-member"] = """{"sub":"new","email":"new@example.test","email_verified":false}"""
            }
        };
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Production);
            builder.UseContentRoot(Path.GetFullPath("src/RadioManager.Web"));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<AzureWorkspace>(); services.AddSingleton(workspace);
                services.RemoveAll<BlobClient>(); services.AddSingleton(keys);
                services.RemoveAll<IVectorEmbedding>(); services.AddSingleton<IVectorEmbedding>(vectors.Embedding);
                services.RemoveAll<VectorOptions>(); services.AddSingleton(vectors.Options);
                services.PostConfigure<GoogleOptions>(GoogleDefaults.AuthenticationScheme, o => o.Backchannel = new HttpClient(Transport));
                // StorageReadiness, all cloud application services, middleware and policies are unchanged.
            });
        }
    }

    private sealed class DeterministicEmbeddingTransport : HttpMessageHandler
    {
        public volatile bool Unavailable;
        public int DocumentCalls, SemanticQueryCalls, RejectedCalls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Require(request.RequestUri?.AbsoluteUri == "https://embedding.example.test/embeddings"
                && request.Headers.Authorization?.Parameter == "controlled-embedding-key", "explicit test embedding transport");
            if (Unavailable) { Interlocked.Increment(ref RejectedCalls); return new(HttpStatusCode.ServiceUnavailable); }
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Require(json.RootElement.GetProperty("model").GetString() == "controlled-console", "pinned test embedding model");
            var text = json.RootElement.GetProperty("input").GetString()!;
            var semanticQuery = text == "semanticneedle";
            if (semanticQuery) Interlocked.Increment(ref SemanticQueryCalls);
            else if (text.StartsWith("Topic\n", StringComparison.Ordinal) || text.StartsWith("Episode\n", StringComparison.Ordinal)) Interlocked.Increment(ref DocumentCalls);
            // A transparent fixture mapping tests retrieval plumbing, never claims real semantic-model quality.
            float[] vector = semanticQuery || text.Contains("Title: Archive cloud item", StringComparison.Ordinal) ? [1, 0, 0] : [0, 1, 0];
            return new(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(JsonSerializer.Serialize(new
            { model = "controlled-v1", data = new[] { new { index = 0, embedding = vector } } }), Encoding.UTF8, "application/json") };
        }
    }
}