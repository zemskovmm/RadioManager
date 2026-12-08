using Microsoft.AspNetCore.Hosting;

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MySqlConnector;
using RadioManager.Backend;
using RadioManager.Web;

internal static class ConsoleTests
{
    public static async Task Run()
    {
        var adminString = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_MYSQL") ?? throw new Exception("Isolated MySQL required");
        var db = "rmconsole_" + Guid.NewGuid().ToString("N");
        var root = Path.Combine(Path.GetTempPath(), db); Directory.CreateDirectory(root);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var connection = new MySqlConnectionStringBuilder(adminString) { Database = db }.ConnectionString;
        await using var admin = new MySqlConnection(adminString); await admin.OpenAsync();
        await new MySqlCommand($"CREATE DATABASE `{db}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin", admin).ExecuteNonQueryAsync();
        // The signed-in browser must reach this fixture, not a simultaneous console run.
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var origin = $"https://localhost:{port}";
        var config = new Dictionary<string, string?> { ["Google__ClientId"]="controlled-client", ["Google__ClientSecret"]="controlled-secret", ["Google__ApprovedEmails__0"]="team@example.test", ["RadioManager__MySql"]=connection, ["RadioManager__Attachments"]=root, ["RadioManager__DataProtectionKeys"]=root, ["RadioManager__PublicOrigin"]=origin };
        config["RADIOMANAGER_TELEGRAM_USERS"] = "{\"42\":\"seed-presenter\"}";
        var qdrant = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_QDRANT");
        if (qdrant is not null)
        {
            config["RADIOMANAGER_VECTOR_INDEX"] = "rmv_console_" + Guid.NewGuid().ToString("N")[..10];
            config["RADIOMANAGER_VECTOR_QDRANT"] = qdrant;
            config["RADIOMANAGER_VECTOR_OLLAMA"] = "http://127.0.0.1:17461/";
            config["RADIOMANAGER_VECTOR_MODEL"] = "controlled";
            config["RADIOMANAGER_VECTOR_DIGEST"] = new string('a', 64);
            config["RADIOMANAGER_VECTOR_DIMENSIONS"] = "3";
        }
        using var embeddingServer = qdrant is null ? null : new ControlledEmbedding(root);
        var saved = config.Keys.ToDictionary(k=>k, Environment.GetEnvironmentVariable);
        try
        {
            await SchemaMigrator.ApplyAsync(connection);
            var topics = new TopicService(connection, new ManagedAttachmentStore(root));
            var missingTopic = new Guid("11111111-1111-4111-8111-111111111111");
            if (await topics.GetAsync(missingTopic) is not null) throw new Exception("The negative link requires an absent Topic ID");
            var composition = new CompositionService(connection); var episodes = new EpisodeService(connection);
            foreach (var folder in Enum.GetValues<SystemFolder>()) if ((await composition.GetFolderAsync(folder)).Count != 0) throw new Exception("Empty folder read");
            var virtualCurrent = await composition.GetCurrentAsync();
            if (virtualCurrent.Current.Episode is not null || virtualCurrent.Topics.Count != 0) throw new Exception("Virtual current");
            await using (var c = new MySqlConnection(connection)) { await c.OpenAsync(); if (Convert.ToInt32(await new MySqlCommand("SELECT COUNT(*) FROM Episodes", c).ExecuteScalarAsync()) != 0) throw new Exception("Read created rows"); }
            var image = await File.ReadAllBytesAsync("docs/radio-manager-application.png");
            using var wave = new MemoryStream();
            using (var writer = new BinaryWriter(wave, System.Text.Encoding.ASCII, true)) { writer.Write("RIFF"u8); writer.Write(8036); writer.Write("WAVEfmt "u8); writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(8000); writer.Write(8000); writer.Write((short)1); writer.Write((short)8); writer.Write("data"u8); writer.Write(8000); writer.Write(Enumerable.Repeat((byte)128,8000).ToArray()); }
            var editable = (await topics.CreateAsync(new("Original report https://news.example/story", "City announces new radio programme", "## Programme notes\nA short **factual** article.\n<script>window.pwned=1</script>\n[bad](javascript:alert(1))\n[story](https://news.example/story)", "Alex · Telegram", Attachments: [new("original.png", "image/png", AttachmentKind.OriginalImage, new MemoryStream(image)), new("voice.wav", "audio/wav", AttachmentKind.OriginalVoice, new MemoryStream(wave.ToArray())), new("untrusted.html", "text/html", AttachmentKind.Attachment, new MemoryStream("<script>window.pwned=1</script>"u8.ToArray()))]))).Topic;
            editable = await composition.MoveToFolderAsync(editable.Id, editable.Revision, SystemFolder.Inbox);
            foreach (var folder in Enum.GetValues<SystemFolder>().Where(f=>f!=SystemFolder.Inbox))
            {
                var t = (await topics.CreateAsync(new("Original " + folder + (folder == SystemFolder.AiProcessing ? " https://processing.example/source" : ""), folder == SystemFolder.Review ? "Possible duplicate bulletin" : null, "", "Fixture source"))).Topic;
                if (folder == SystemFolder.Duplicates)
                {
                    // This fixture represents a predecessor filing with no recorded original; the browser repairs it.
                    await using var c = new MySqlConnection(connection); await c.OpenAsync();
                    await using var seed = new MySqlCommand("UPDATE TopicLocations SET Folder='Duplicates' WHERE TopicId=@id; UPDATE Topics SET Revision=Revision+1 WHERE Id=@id", c);
                    seed.Parameters.AddWithValue("id", t.Id.ToString());
                    if (await seed.ExecuteNonQueryAsync() != 2) throw new Exception("Legacy Duplicate fixture was not filed");
                }
                else await composition.MoveToFolderAsync(t.Id, t.Revision, folder);
            }
            // A genuine processing attempt supplies actual workflow diagnostics.
            var active = (await composition.GetFolderAsync(SystemFolder.AiProcessing)).Single();
            var processing = new ProcessingService(connection);
            var activeAttempt = (await processing.TryClaimAsync(active.Id, TimeSpan.FromMinutes(5)))!;
            var awaitingTitle = (await topics.CreateAsync(new("Held original dispatch", null, "", "Title hold fixture",
                Attachments: [new("held.png", "image/png", AttachmentKind.OriginalImage, new MemoryStream(image))]))).Topic;
            var heldAttempt = (await processing.TryClaimAsync(awaitingTitle.Id, TimeSpan.FromMinutes(5)))!;
            await processing.RecordPreparationDiagnosticAsync(heldAttempt, PreparationStep.Fidelity, PreparationDiagnosticCode.EvidenceMismatch);
            await processing.RecordPreparationDiagnosticAsync(heldAttempt, PreparationStep.TitleRecovery, PreparationDiagnosticCode.NoSafeTitle);
            const string retainedBody = "Retained prepared body. The report remains unconfirmed.";
            const string resolvedTitlePrefix = "Presenter supplies a headline 😀 ";
            var resolvedTitle = resolvedTitlePrefix + new string('x', 500 - resolvedTitlePrefix.Length);
            var held = await processing.PublishAsync(heldAttempt, new(retainedBody, null, PreparationDisposition.Inbox));
            var heldInfo = await processing.GetDiagnosticsAsync(held.Id);
            if (held.Location.Folder != SystemFolder.AiProcessing || held.Title is not null || held.FinalContent != retainedBody
                || heldInfo is not { Stage: ProcessingStage.NeedsTitle, RetryAtUtc: null, LeaseUntilUtc: null })
                throw new Exception("The browser fixture must be a settled title hold, not queued work.");
            var legacy = (await topics.CreateAsync(new("Legacy held original", null, "", "Older title hold fixture"))).Topic;
            var legacyAttempt = (await processing.TryClaimAsync(legacy.Id, TimeSpan.FromMinutes(5)))!;
            await processing.RecordPreparationDiagnosticAsync(legacyAttempt, PreparationStep.Sources, PreparationDiagnosticCode.FetchIncomplete);
            await processing.RecordPreparationDiagnosticAsync(legacyAttempt, PreparationStep.Similarity, PreparationDiagnosticCode.SemanticCheckIncomplete);
            const string legacyBody = "Legacy retained prepared body.";
            // Write the predecessor hold shape without calling the modern publisher (no saved filing decision).
            await using (var c = new MySqlConnection(connection))
            {
                await c.OpenAsync();
                await using var tx = await c.BeginTransactionAsync();
                await using var seed = new MySqlCommand("""
                    UPDATE Topics SET FinalContent=@body,Revision=Revision+1 WHERE Id=@id;
                    UPDATE ProcessingWork SET AttemptId=NULL,LeaseUntil=NULL,RetryAt=NULL,Stage='NeedsTitle',ErrorCode=NULL,UpdatedAt=UTC_TIMESTAMP(6)
                    WHERE TopicId=@id AND AttemptId=@attempt
                    """, c, tx);
                seed.Parameters.AddWithValue("body", legacyBody);
                seed.Parameters.AddWithValue("id", legacy.Id.ToString());
                seed.Parameters.AddWithValue("attempt", legacyAttempt.AttemptId.ToString());
                if (await seed.ExecuteNonQueryAsync() != 2) throw new Exception("The predecessor title-hold fixture was not written.");
                await tx.CommitAsync();
            }
            legacy = (await topics.GetAsync(legacy.Id))!;
            var staleTopic = qdrant is null ? null : (await topics.CreateAsync(new("Stale semantic original", "Stale semantic fixture", "", "Stale source"))).Topic;
            var historicalTopic = (await topics.CreateAsync(new("Past original", "Historical programme item", "Past article.\n\nhttps://news.example.org/bulletin", "Archive source"))).Topic;
            await composition.AppendToCurrentAsync(historicalTopic.Id, historicalTopic.Revision, (await episodes.GetCurrentAsync()));
            var aired = await episodes.AirCurrentAsync(await episodes.GetCurrentAsync());
            var currentTopic = (await topics.CreateAsync(new("Current original", "This week’s programme", "This week's article", "Presenter"))).Topic;
            await composition.AppendToCurrentAsync(currentTopic.Id, currentTopic.Revision, aired.Current);
            // Read-only UI exercises historical ordering even when aired is subsequently unset.
            await episodes.SaveAsync(aired.HistoricalEpisode.Id, new(aired.HistoricalEpisode.Revision, new DateOnly(2026,11,1), "November stories", false));
            var historicalBeforeOpen = (await topics.GetAsync(historicalTopic.Id))!;
            foreach(var pair in config) Environment.SetEnvironmentVariable(pair.Key,pair.Value);
            if (qdrant is not null)
            {
                using var vectorServices = VectorServices.FromEnvironment();
                await using var maintenance = new VectorIndexMaintenance(connection, vectorServices.Options, vectorServices.Embeddings, vectorServices.Store);
                for (var i = 0; i < 100 && (await maintenance.GetStatusAsync())?.LastCompletedUtc is null; i++) await maintenance.RunBatchAsync();
                if ((await maintenance.GetStatusAsync())?.LastCompletedUtc is null) throw new Exception("Controlled vector sweep incomplete");
            }
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("localhost"); request.CertificateExtensions.Add(san.Build());
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            await using var factory = new HostFactory();
            factory.Transport.Identity = "{\"sub\":\"console-user\",\"email\":\"team@example.test\",\"email_verified\":true,\"name\":\"Team Presenter\"}";
            foreach (var (code, subject, email, verified) in new[]
            {
                ("new-member", "console-new", "new@example.test", true),
                ("unverified-member", "console-new", "new@example.test", false),
                ("outsider", "console-outsider", "outsider@example.test", true)
            }) factory.Transport.IdentitiesByCode.Add(code, JsonSerializer.Serialize(new { sub = subject, email, email_verified = verified, name = email }));
            factory.UseKestrel(o=>o.Listen(IPAddress.Loopback,port,l=>l.UseHttps(cert)));
            using var client = factory.CreateClient(new() { BaseAddress=new Uri(origin), AllowAutoRedirect=false });
            // Only this test's newly created database: confirm the host cannot report ready without migration 019.
            await using (var c = new MySqlConnection(connection))
            {
                await c.OpenAsync();
                var readiness = factory.Services.GetServices<IHostedService>().OfType<StorageReadiness>().Single();
                await new MySqlCommand("RENAME TABLE TopicDuplicateLinks TO MissingDuplicateLinks", c).ExecuteNonQueryAsync();
                try { await readiness.StartAsync(default); throw new Exception("Web readiness accepted a missing duplicate-link table"); }
                catch (InvalidOperationException ex) when (ex.Message.StartsWith("Storage readiness failed.", StringComparison.Ordinal)) { }
                finally { await new MySqlCommand("RENAME TABLE MissingDuplicateLinks TO TopicDuplicateLinks", c).ExecuteNonQueryAsync(); }
                await readiness.StartAsync(default);
                Console.WriteLine("PASS MySQL Web readiness requires the duplicate-link schema and recovers when it is present.");
            }
            var fixture = Path.Combine(root,"fixture.json");
            var evidence = Environment.GetEnvironmentVariable("RADIOMANAGER_UI_EVIDENCE") ?? ".local";
            await File.WriteAllTextAsync(fixture,JsonSerializer.Serialize(new { origin, hybrid=qdrant is not null,topic=editable.Id, active=active.Id, historyTopic=historicalTopic.Id, image=editable.Attachments.Single(a=>a.Kind==AttachmentKind.OriginalImage).Id, unsafeFile=editable.Attachments.Single(a=>a.MediaType=="text/html").Id, historical=aired.HistoricalEpisode.Id, screenshot=Path.GetFullPath(Path.Combine(evidence, "presenter-console.png")),
                held = new { id = held.Id, original = held.OriginalContent, body = retainedBody, title = resolvedTitle, attachment = held.Attachments.Single().Id, hash = Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant() },
                legacy = new { id = legacy.Id, body = legacyBody, url = PresenterLinks.Topic(new Uri(origin), legacy.Id).AbsoluteUri },
                readyUrl = PresenterLinks.Topic(new Uri(origin), historicalTopic.Id).AbsoluteUri,
                inboxUrl = PresenterLinks.Topic(new Uri(origin), editable.Id).AbsoluteUri,
                missingUrl = PresenterLinks.Topic(new Uri(origin), missingTopic).AbsoluteUri }));
            var process = Process.Start(new ProcessStartInfo("node") { ArgumentList = { "tests/RadioManager.Web.Tests/console-browser.cjs", fixture }, UseShellExecute=false })!;
            ProcessingAttempt? regenerationAttempt = null;
            var paginationIds = new List<Guid>();
            // Browser requests a concurrent writer through a private file signal, never an application endpoint.
            while (!process.HasExited)
            {
                var opened = Path.Combine(root, "assert-opened");
                if (File.Exists(opened))
                {
                    File.Delete(opened);
                    var actual = (await topics.GetAsync(historicalTopic.Id))!;
                    if (actual.Revision != historicalBeforeOpen.Revision || actual.Location != historicalBeforeOpen.Location
                        || actual.Title != historicalBeforeOpen.Title || actual.FinalContent != historicalBeforeOpen.FinalContent)
                        throw new Exception("Opening the approved ready link changed the stored Topic");
                    await File.WriteAllTextAsync(opened + "-done", "verified");
                }
                var signal = Path.Combine(root,"concurrent-save");
                if (File.Exists(signal)) { File.Delete(signal); var latest=(await topics.GetAsync(editable.Id))!; await topics.SaveAsync(latest.Id,new(latest.Revision,latest.OriginalContent,"Concurrent title",latest.FinalContent)); await File.WriteAllTextAsync(Path.Combine(root,"concurrent-done"),""); }
                var bulk = Path.Combine(root, "bulk-create");
                if (File.Exists(bulk)) { File.Delete(bulk); for (int i = 0; i < 105; i++) paginationIds.Add((await topics.CreateAsync(new("paginationfixture", "Paging " + i, "", "Fixture"))).Topic.Id); await File.WriteAllTextAsync(bulk + "-done", ""); }
                var clearBulk = Path.Combine(root, "bulk-delete");
                if (File.Exists(clearBulk))
                {
                    File.Delete(clearBulk);
                    await using var c = new MySqlConnection(connection); await c.OpenAsync();
                    await using var tx = await c.BeginTransactionAsync();
                    foreach (var id in paginationIds.Append(staleTopic!.Id))
                    {
                        await using var cmd = new MySqlCommand("DELETE FROM ReportHeadlines WHERE TopicId=@id; DELETE FROM TopicLocations WHERE TopicId=@id; DELETE FROM Topics WHERE Id=@id", c, tx);
                        cmd.Parameters.AddWithValue("id", id.ToString()); await cmd.ExecuteNonQueryAsync();
                    }
                    await tx.CommitAsync(); await File.WriteAllTextAsync(clearBulk + "-done", "");
                }
                var stale = Path.Combine(root, "stale-edit");
                if (File.Exists(stale)) { File.Delete(stale); var latest = (await topics.GetAsync(staleTopic!.Id))!; await topics.SaveAsync(latest.Id, new(latest.Revision, "changed evidence", "Changed stale fixture", "")); await File.WriteAllTextAsync(stale + "-done", ""); }
                var searchMove = Path.Combine(root,"search-move");
                if (File.Exists(searchMove))
                {
                    File.Delete(searchMove);
                    var latest = (await topics.GetAsync(historicalTopic.Id))!;
                    var ep = (await episodes.GetAsync(latest.Location.EpisodeId!.Value))!;
                    latest = await composition.MoveToFolderAsync(latest.Id, latest.Revision, SystemFolder.Review, ep.Revision);
                    await topics.SaveAsync(latest.Id, new(latest.Revision, latest.OriginalContent, "Renamed programme item", latest.FinalContent));
                    await File.WriteAllTextAsync(searchMove + "-done", "");
                }
                var searchRestore = Path.Combine(root,"search-restore");
                if (File.Exists(searchRestore))
                {
                    File.Delete(searchRestore);
                    var latest = (await topics.GetAsync(historicalTopic.Id))!;
                    var ep = (await episodes.GetAsync(aired.HistoricalEpisode.Id))!;
                    latest = await composition.MoveToEpisodeAsync(latest.Id, latest.Revision, ep);
                    await topics.SaveAsync(latest.Id, new(latest.Revision, latest.OriginalContent, historicalTopic.Title, latest.FinalContent));
                    await File.WriteAllTextAsync(searchRestore + "-done", "");
                }
                var move = Path.Combine(root,"processing-move");
                if (File.Exists(move)) { File.Delete(move); var latest=(await topics.GetAsync(editable.Id))!; await composition.MoveToFolderAsync(latest.Id,latest.Revision,SystemFolder.RawInput); latest=(await topics.GetAsync(editable.Id))!; await topics.SaveAsync(latest.Id,new(latest.Revision,latest.OriginalContent,latest.Title,"")); latest=(await topics.GetAsync(editable.Id))!; await composition.MoveToFolderAsync(latest.Id,latest.Revision,SystemFolder.AiProcessing); await File.WriteAllTextAsync(Path.Combine(root,"processing-done"),""); }
                var rollover = Path.Combine(root,"rollover");
                if (File.Exists(rollover)) { File.Delete(rollover); await episodes.AirCurrentAsync(await episodes.GetCurrentAsync()); await File.WriteAllTextAsync(Path.Combine(root,"rollover-done"),""); }
                var claimRegenerated = Path.Combine(root,"claim-regenerated");
                if (File.Exists(claimRegenerated)) { File.Delete(claimRegenerated); regenerationAttempt = await new ProcessingService(connection).TryClaimAsync(historicalTopic.Id, TimeSpan.FromMinutes(5)); await File.WriteAllTextAsync(Path.Combine(root,"claim-regenerated-done"),""); }
                var actionRollover = Path.Combine(root,"action-rollover");
                if (File.Exists(actionRollover)) { File.Delete(actionRollover); await episodes.AirCurrentAsync(await episodes.GetCurrentAsync()); await File.WriteAllTextAsync(Path.Combine(root,"action-rollover-done"),""); }
                var actionStale = Path.Combine(root,"action-stale");
                if (File.Exists(actionStale)) { File.Delete(actionStale); var id=Guid.Parse(await File.ReadAllTextAsync(actionStale + "-id")); var latest=(await topics.GetAsync(id))!; await topics.SaveAsync(id,new(latest.Revision,latest.OriginalContent,"Concurrent action title",latest.FinalContent)); await File.WriteAllTextAsync(Path.Combine(root,"action-stale-done"),""); }
                var episodeRollover = Path.Combine(root,"episode-rollover");
                if (File.Exists(episodeRollover)) { File.Delete(episodeRollover); await episodes.AirCurrentAsync(await episodes.GetCurrentAsync()); await File.WriteAllTextAsync(Path.Combine(root,"episode-rollover-done"),""); }
                var episodeStale = Path.Combine(root,"episode-stale");
                if (File.Exists(episodeStale)) { File.Delete(episodeStale); var e=(await episodes.GetCurrentAsync()).Episode!; await episodes.SaveAsync(e.Id,new(e.Revision,e.BroadcastDate,e.Theme,e.Aired)); await File.WriteAllTextAsync(Path.Combine(root,"episode-stale-done"),""); }
                var themeNull = Path.Combine(root,"theme-null");
                if (File.Exists(themeNull)) { File.Delete(themeNull); if ((await episodes.GetCurrentAsync()).Episode?.Theme is not null) throw new Exception("Theme should remain null"); await File.WriteAllTextAsync(Path.Combine(root,"theme-null-done"),""); }
                var themeEmpty = Path.Combine(root,"theme-empty");
                if (File.Exists(themeEmpty)) { File.Delete(themeEmpty); if ((await episodes.GetCurrentAsync()).Episode?.Theme != "") throw new Exception("Theme should be empty"); await File.WriteAllTextAsync(Path.Combine(root,"theme-empty-done"),""); }
                await Task.Delay(100);
            }
            if (process.ExitCode != 0) throw new Exception("Browser console tests failed");
            var finalTopic = (await topics.GetAsync(editable.Id))!;
            if (finalTopic.OriginalContent != "Corrected original https://news.example/story" || finalTopic.Title != "Concurrent title" || finalTopic.Location.Folder != SystemFolder.AiProcessing
                || await new ProcessingService(connection).GetDiagnosticsAsync(editable.Id) is not null) throw new Exception("Manual save/original/location/processing invariants");
            try { await new ProcessingService(connection).PublishAsync(activeAttempt, new("late result", "late title", PreparationDisposition.Inbox)); throw new Exception("Cancelled attempt published"); }
            catch (ProcessingOwnershipException) { }
            if (regenerationAttempt is null) throw new Exception("Regenerated work was not claimed");
            try { await new ProcessingService(connection).PublishAsync(regenerationAttempt, new("late regenerated result", "late title", PreparationDisposition.Inbox)); throw new Exception("Moved attempt published"); }
            catch (ProcessingOwnershipException) { }
            var movedId = await File.ReadAllTextAsync(Path.Combine(root,"action-stale-id"));
            await using (var c = new MySqlConnection(connection)) { await c.OpenAsync(); await using var q = new MySqlCommand("SELECT COUNT(*) FROM TopicLocations WHERE TopicId=@id",c); q.Parameters.AddWithValue("@id",movedId); if (Convert.ToInt32(await q.ExecuteScalarAsync()) != 1) throw new Exception("Movement copied topic"); }
            var regenerated = (await topics.GetAsync(historicalTopic.Id))!;
            if (regenerated.OriginalContent != "Past original" || regenerated.Title != "Historical programme item" || regenerated.FinalContent != "" || regenerated.Location.Folder != SystemFolder.Inbox) throw new Exception("Regeneration invariants");
            var resolved = (await topics.GetAsync(held.Id))!;
            var resolvedInfo = await processing.GetDiagnosticsAsync(held.Id);
            if (resolved.Id != held.Id || resolved.Revision != held.Revision + 1 || resolved.Location.Folder != SystemFolder.Inbox
                || resolved.Title != resolvedTitle || resolved.FinalContent != retainedBody || resolved.OriginalContent != held.OriginalContent
                || !resolved.Attachments.SequenceEqual(held.Attachments) || resolvedInfo?.Stage != ProcessingStage.Completed || resolvedInfo.AttemptNumber != heldInfo.AttemptNumber)
                throw new Exception("Title resolution must keep the original attempt, body, attachment and recorded destination.");
            var resolvedLegacy = (await topics.GetAsync(legacy.Id))!;
            if (resolvedLegacy.Revision != legacy.Revision + 1 || resolvedLegacy.Location.Folder != SystemFolder.Review
                || resolvedLegacy.Title != "Title from the other presenter" || resolvedLegacy.FinalContent != legacyBody)
                throw new Exception("Legacy title resolution must file in Review and reject the stale circuit without another write.");
            Console.WriteLine("PASS title-only continuation preserves the recorded Inbox filing and retained material; an older hold files in Review and a stale save cannot overwrite it.");
            Console.WriteLine("PASS real MySQL presenter console and browser fixtures; persisted original/revision/location and no implicit processing verified, no production authentication bypass.");

            using var teamBrowser = Process.Start(new ProcessStartInfo("node")
            {
                ArgumentList = { "tests/RadioManager.Web.Tests/team-access-browser.cjs", origin }, UseShellExecute = false
            }) ?? throw new InvalidOperationException("Team access browser did not start.");
            await teamBrowser.WaitForExitAsync();
            if (teamBrowser.ExitCode != 0) throw new Exception("Browser Team access tests failed");
            var access = await new SqlTeamAccessStore(connection, new(["team@example.test"], new() { [42] = "seed-presenter" })).ReadAsync();
            if (!access.Emails.SequenceEqual(new[] { "new@example.test" }) || access.TelegramUsers.Count != 1
                || access.TelegramUsers.GetValueOrDefault(43) != "new-presenter")
                throw new Exception("Fresh SQL store did not see precisely the browser's final Web and Telegram grants and revocations.");
        }
        finally
        {
            foreach(var pair in saved) Environment.SetEnvironmentVariable(pair.Key,pair.Value);
            MySqlConnection.ClearAllPools(); await new MySqlCommand($"DROP DATABASE `{db}`",admin).ExecuteNonQueryAsync(); Directory.Delete(root,true);
        }
    }
}
