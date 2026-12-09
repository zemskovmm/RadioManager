using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using RadioManager.Backend;
using RadioManager.Storage;

public static class CloudBackupTests
{
    public static async Task RunAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        var connection = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_STORAGE")
            ?? throw new InvalidOperationException("Use the isolated Storage emulator fixture.");
        AzureWorkspace NewWorkspace() => AzureWorkspace.FromConnectionString(connection, "b" + Guid.NewGuid().ToString("N")[..24], "radiomanagertests");
        async Task<AzureWorkspace> Empty()
        { var target = NewWorkspace(); await target.InitializeAsync(); return target; }
        await HistoricalNewsDateTests.RunAsync(await Empty(), await Empty(), check);
        await HistoricalNewsDateTests.TestWritableArchiveAsync(Empty, check);
        var reportSource = await Empty();
        var reportTopics = new CloudTopicService(reportSource);
        var episodes = new CloudEpisodeService(reportSource);
        var story = (await reportTopics.CreateAsync(new("Producer note", "First title", "Off-air notes", "fixture"))).Topic;
        story = await reportTopics.SaveAsync(story.Id, new(story.Revision, story.OriginalContent, "Saved title", story.FinalContent));
        await new CloudCompositionService(reportSource).AppendToCurrentAsync(story.Id, story.Revision, await episodes.GetCurrentAsync());
        var aired = await episodes.AirCurrentAsync(await episodes.GetCurrentAsync());
        var key = $"report-headline:{story.Id:D}";
        var titleHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("Saved title")));
        foreach (var legacy in new[] { false, true })
        {
            if (legacy)
                await reportSource.MutateAsync((tx, _) =>
                {
                    tx.Set(key, new { TopicId = story.Id, TitleHash = titleHash, IncludeTitle = false });
                    return Task.FromResult(true);
                });
            await using var archive = WorkspaceArchive.PrivateTemporaryFile();
            await CloudBackup.ExportAsync(reportSource, archive); archive.Position = 0;
            var target = await Empty(); await CloudBackup.RestoreAsync(target, archive);
            var reportSnapshot = await target.ReadAsync();
            check(reportSnapshot.Keys("report-headline:").SequenceEqual(legacy ? new[] { key } : Array.Empty<string>()),
                "restore preserves title classification inventory (legacy=" + legacy + ")");
            check(await new CloudNewsReportService(target).GenerateAsync(aired.HistoricalEpisode.Id) == "• Saved title" &&
                (await target.ReadAsync()).Generation == reportSnapshot.Generation,
                "restored saved title generates without repair or legacy approval (legacy=" + legacy + ")");
        }
        var id = Guid.NewGuid(); var attachmentId = Guid.NewGuid(); var episode = Guid.NewGuid(); var historical = Guid.NewGuid(); var attempt = Guid.NewGuid();
        var bytes = new byte[1024 * 1024 + 17]; new Random(31337).NextBytes(bytes);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        await workspace.UploadAttachmentAsync(attachmentId, new MemoryStream(bytes, writable: false));
        var original = "Original — 原稿\n" + new string('x', 180_000);
        var final = "# Preserved article\n" + new string('y', 220_000);
        var source = "telegram:-900:37";
        var info = new AttachmentInfo(attachmentId, "../display-name-is-not-a-path.ogg", "audio/ogg", AttachmentKind.OriginalVoice, bytes.LongLength, hash);
        var topic = new CloudTopicRecord(id, original, "", final, "Presenter / Telegram", source, 29, [info]);
        var updated = new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddTicks(1230);
        var diagnostic = new ProcessingDiagnostics(id, null, 7, null, null, 2, ProcessingStage.Completed, ProcessingError.SemanticCheckIncomplete, updated);
        await workspace.MutateAsync((tx, ct) =>
        {
            tx.Set(CloudRecords.TopicKey(id), topic); tx.Set(CloudRecords.LocationKey(id), new CloudLocationRecord(id, null, historical, 17));
            tx.Set(CloudRecords.EpisodeKey(episode), new CloudEpisodeRecord(episode, null, null, false, 13));
            tx.Set(CloudRecords.EpisodeKey(historical), new CloudEpisodeRecord(historical, new DateOnly(2026, 2, 1), "", false, 41));
            tx.Set("current", new CloudCurrentRecord(19, episode));
            tx.Set("source:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))), new CloudSourceRecord(source, id));
            tx.Set(CloudRecords.ProcessingKey(id), diagnostic);
            tx.Set(CloudRecords.CompletionKey(attempt), new CloudCompletionRecord(attempt, id, source, null, SystemFolder.Inbox, updated, null, 23));
            tx.Set("preparation-diagnostic:" + id.ToString("D") + ":" + attempt.ToString("D") + ":Similarity",
                new { AttemptId = attempt, Step = PreparationStep.Similarity, Code = PreparationDiagnosticCode.SemanticCheckIncomplete, SemanticCoverageComplete = false,
                    Retrieval = new HybridSearchDiagnostics("IndexNotReady", false, true, false, 1), UpdatedAtUtc = updated });
            tx.Set("preparation-latest:" + id.ToString("D"), new { AttemptId = attempt });
            for (var i = 0; i < 205; i++) tx.Set("technical-test:" + i.ToString("D4", CultureInfo.InvariantCulture), new { Index = i });
            return Task.FromResult(true);
        });
        var composition = new CloudCompositionService(workspace);
        var topics = new CloudTopicService(workspace);
        async Task Arrive()
        {
            var raw = (await topics.CreateAsync(new("recovery original", "Recovery headline", "Recovery notes", "fixture"))).Topic;
            await composition.MoveToFolderAsync(raw.Id, raw.Revision, SystemFolder.Inbox);
        }
        await Arrive(); await Arrive();
        var unranked = (await composition.GetFolderAsync(SystemFolder.Inbox)).Select(t => t.Id).ToArray();
        await using (var predecessor = WorkspaceArchive.PrivateTemporaryFile())
        {
            await CloudBackup.ExportAsync(workspace, predecessor); predecessor.Position = 0;
            var previous = await Empty(); await CloudBackup.RestoreAsync(previous, predecessor);
            check((await new CloudCompositionService(previous).GetFolderAsync(SystemFolder.Inbox)).Select(t => t.Id).SequenceEqual(unranked),
                "unranked Inbox retains its default order after Storage archive restore");
        }
        var savedInbox = unranked.Reverse().ToArray();
        await composition.ReorderInboxAsync(unranked, savedInbox);
        var pinned = await workspace.ReadAsync();
        await using var backup = WorkspaceArchive.PrivateTemporaryFile();
        var exported = await CloudBackup.ExportAsync(workspace, backup);
        check(exported.PrivateKeyRing is null, "data backup does not claim private authentication-key recovery");
        backup.Position = 0; var restored = await Empty();
        var imported = await CloudBackup.RestoreAsync(restored, backup);
        var snapshot = await restored.ReadAsync();
        check(imported == exported.Workspace && snapshot.Generation == pinned.Generation && snapshot.Keys().SequenceEqual(pinned.Keys()), "backup restores exact committed key inventory and generation including receipts");
        check((await new CloudCompositionService(restored).GetFolderAsync(SystemFolder.Inbox)).Select(t => t.Id).SequenceEqual(savedInbox),
            "Storage backup/restore preserves the saved Inbox sequence");
        var actualTopic = await snapshot.GetAsync<CloudTopicRecord>(CloudRecords.TopicKey(id));
        check(actualTopic is not null && actualTopic.Id == id && actualTopic.Revision == 29 && actualTopic.SourceUniqueId == source && actualTopic.Title == "" &&
            actualTopic.OriginalContent == original && actualTopic.FinalContent == final && actualTopic.Attachments.Single() == info,
            "large original/final content, source identity, revision, null/empty fields and attachment metadata survive restore");
        check(await snapshot.GetAsync<CloudLocationRecord>(CloudRecords.LocationKey(id)) == new CloudLocationRecord(id, null, historical, 17) &&
            await snapshot.GetAsync<CloudCurrentRecord>("current") == new CloudCurrentRecord(19, episode) &&
            await snapshot.GetAsync<CloudEpisodeRecord>(CloudRecords.EpisodeKey(historical)) == new CloudEpisodeRecord(historical, new DateOnly(2026, 2, 1), "", false, 41),
            "location/order, historical Episode identity and independent current slot survive restore");
        check(await snapshot.GetAsync<ProcessingDiagnostics>(CloudRecords.ProcessingKey(id)) == diagnostic &&
            (await new CloudProcessingService(restored).GetLatestPreparationDiagnosticsAsync(id)).Single().Retrieval?.RejectedPoints == 1,
            "processing state, UTC microseconds and latest preparation/retrieval diagnostics remain readable");
        await using (var physical = await restored.OpenAttachmentAsync(attachmentId))
            check(Convert.ToHexString(await SHA256.HashDataAsync(physical)) == hash, "physical binary original SHA-256 survives real Blob restore");
        // Compare exact raw record hashes, not just a handful of projected fields.
        await using var restoredBackup = WorkspaceArchive.PrivateTemporaryFile(); await restored.ExportArchiveAsync(restoredBackup); restoredBackup.Position = 0; backup.Position = 0;
        await using (var before = await WorkspaceArchive.OpenAsync(backup))
        await using (var after = await WorkspaceArchive.OpenAsync(restoredBackup))
            check(before.Manifest.Records.SequenceEqual(after.Manifest.Records) && before.Manifest.Attachments.SequenceEqual(after.Manifest.Attachments),
                "every committed typed record byte hash and immutable version is preserved without whole-workspace reserialization");
        var duplicates = await new CloudTopicService(restored).CreateAsync(new CreateTopic("do not replace", null, "", "duplicate", source));
        check(!duplicates.Created && duplicates.Topic.Id == id, "restored source hashing matches runtime atomic delivery deduplication");

        backup.Position = 0; var occupiedGeneration = (await restored.ReadAsync()).Generation;
        await Reject(() => CloudBackup.RestoreAsync(restored, backup));
        check((await restored.ReadAsync()).Generation == occupiedGeneration, "occupied restore target is rejected without changing its committed head");

        foreach (var mode in new[] { "missing-bytes", "corrupt-manifest", "duplicate-path", "duplicate-key", "zip-slip", "tampered-bytes", "tampered-record", "invalid-domain", "invalid-completion-folder", "unsupported-schema" })
        {
            var target = await Empty(); backup.Position = 0; await using var damaged = WorkspaceArchive.PrivateTemporaryFile();
            await Damage(backup, damaged, mode, mode == "invalid-domain" ? CloudRecords.TopicKey(id) : CloudRecords.CompletionKey(attempt)); damaged.Position = 0;
            await Reject(() => CloudBackup.RestoreAsync(target, damaged));
            var untouched = await target.ReadAsync();
            check(untouched.Generation == 0 && !untouched.Keys().Any(), mode + " rejected before activation on real empty storage");
        }
        // A structurally valid raw archive with a position attached to an Episode topic is not recoverable.
        await restored.MutateAsync((tx, _) =>
        {
            tx.Set("inbox-position:" + id.ToString("D"), new { TopicId = id, Position = 99L });
            return Task.FromResult(true);
        });
        await using (var invalid = WorkspaceArchive.PrivateTemporaryFile())
        {
            await restored.ExportArchiveAsync(invalid); invalid.Position = 0;
            var target = await Empty(); await Reject(() => CloudBackup.RestoreAsync(target, invalid));
            check((await target.ReadAsync()).Generation == 0, "Inbox rank for an Episode member is refused before recovery activation");
        }
        var missing = await Empty(); var missingTopic = Guid.NewGuid();
        await missing.MutateAsync((tx, ct) =>
        {
            tx.Set(CloudRecords.TopicKey(missingTopic), topic with { Id = missingTopic, SourceUniqueId = null, Attachments = [info with { Id = Guid.NewGuid() }] });
            tx.Set(CloudRecords.LocationKey(missingTopic), new CloudLocationRecord(missingTopic, SystemFolder.Inbox, null, null));
            return Task.FromResult(true);
        });
        await using (var invalid = WorkspaceArchive.PrivateTemporaryFile()) await Reject(() => CloudBackup.ExportAsync(missing, invalid));
        check((await missing.ReadAsync()).Generation == 1, "export rejects missing referenced physical originals without mutating source");

        var gated = await Empty();
        await gated.MutateAsync((tx, ct) => { tx.Set("migration-gate", new CloudMigrationGate(false, [new("TelegramUpdates", 3, "unmapped-pending-work")])); return Task.FromResult(true); });
        await using (var gatedArchive = WorkspaceArchive.PrivateTemporaryFile())
        {
            await gated.ExportArchiveAsync(gatedArchive); gatedArchive.Position = 0; var target = await Empty();
            await Reject(() => CloudBackup.RestoreAsync(target, gatedArchive));
            gatedArchive.Position = 0; await using var package = await WorkspaceArchive.OpenAsync(gatedArchive);
            await Reject(() => target.ImportArchiveAsync(package));
            check((await target.ReadAsync()).Generation == 0, "unresolved Telegram conversion blocks both domain and generic Storage activation");
        }
        // A real post-reservation transport failure must leave the namespace unservable, not an empty or partial success.
        var failed = await Empty();
        using (var handler = new FailStagedAttachment())
        using (var http = new HttpClient(handler))
        {
            var options = new BlobClientOptions { Transport = new HttpClientTransport(http) };
            var interrupted = AzureWorkspace.FromConnectionString(connection, failed.Name, "radiomanagertests", options);
            backup.Position = 0;
            await Reject(() => CloudBackup.RestoreAsync(interrupted, backup));
            await Reject(() => failed.ReadAsync());
            check(handler.Reserved && handler.Failed, "failure after restore reservation never activates partial records and normal readers fail closed");
        }
        // A held story must survive backup with its original filing decision, not become new work.
        var heldSource = await Empty();
        var heldTopics = new CloudTopicService(heldSource);
        var originalTopic = (await heldTopics.CreateAsync(new("First lead", "First headline", "", "test"))).Topic;
        var held = (await heldTopics.CreateAsync(new("Follow-up", null, "", "test"))).Topic;
        var sourceProcessing = new CloudProcessingService(heldSource);
        var owner = (await sourceProcessing.TryClaimAsync(held.Id, TimeSpan.FromMinutes(2)))!;
        held = await sourceProcessing.PublishAsync(owner, new("Retained draft", null, PreparationDisposition.Duplicates,
            DuplicateTargetIds: [originalTopic.Id]));
        await using var heldArchive = WorkspaceArchive.PrivateTemporaryFile();
        await CloudBackup.ExportAsync(heldSource, heldArchive); heldArchive.Position = 0;
        var heldTarget = await Empty(); await CloudBackup.RestoreAsync(heldTarget, heldArchive);
        var recovered = new CloudProcessingService(heldTarget);
        check((await recovered.GetDiagnosticsAsync(held.Id))?.Stage == ProcessingStage.NeedsTitle &&
            await recovered.TryClaimAsync(held.Id, TimeSpan.FromMinutes(2)) is null,
            "restored title hold is not automatically retried");
        var resolved = await recovered.ResolveTitleAsync(held.Id, held.Revision, "Presenter headline");
        check(resolved.Location.Folder == SystemFolder.Duplicates && resolved.FinalContent == held.FinalContent &&
            (await new CloudCompositionService(heldTarget).GetDuplicateTargetsAsync(held.Id)).Single().Id == originalTopic.Id &&
            (await (await heldTarget.ReadAsync()).GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(owner.AttemptId)))?.TopicRevision == resolved.Revision,
            "restored title hold files the retained draft with the original comparison and attempt");
        await TopicMarkerBackupTests.RunAsync(Empty, check);
    }

    private static async Task Reject(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException or IOException or Azure.RequestFailedException) { return; }
        throw new Exception("Expected recovery validation to reject the operation.");
    }
    private static async Task Damage(Stream source, Stream output, string mode, string recordKey)
    {
        using var input = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        using var result = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var manifestEntry = input.GetEntry("manifest.json")!;
        using var manifestText = new StreamReader(manifestEntry.Open());
        var manifest = JsonNode.Parse(await manifestText.ReadToEndAsync())!.AsObject();
        string? changedPath = null; byte[]? changedPayload = null;
        if (mode is "invalid-domain" or "invalid-completion-folder")
        {
            var row = manifest["Records"]!.AsArray().Single(x => x!["Key"]!.GetValue<string>() == recordKey)!;
            changedPath = row["Path"]!.GetValue<string>();
            using var reader = new StreamReader(input.GetEntry(changedPath)!.Open());
            var payload = JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject();
            if (mode == "invalid-domain") payload["Revision"] = 0;
            else payload["FinalFolder"] = (int)SystemFolder.RawInput;
            changedPayload = Encoding.UTF8.GetBytes(payload.ToJsonString());
            row["ByteLength"] = changedPayload.LongLength; row["Sha256"] = Convert.ToHexString(SHA256.HashData(changedPayload));
        }
        if (mode == "duplicate-key") manifest["Records"]![1]!["Key"] = manifest["Records"]![0]!["Key"]!.DeepClone();
        if (mode == "unsupported-schema") manifest["Format"] = 2;
        var replaceManifest = changedPath is not null || mode is "corrupt-manifest" or "duplicate-key" or "unsupported-schema";
        byte[]? manifestBytes = replaceManifest ? Encoding.UTF8.GetBytes(manifest.ToJsonString() + (mode == "corrupt-manifest" ? " " : "")) : null;
        foreach (var entry in input.Entries)
        {
            if (mode == "missing-bytes" && entry.FullName.StartsWith("attachments/", StringComparison.Ordinal)) continue;
            await using var target = result.CreateEntry(entry.FullName, CompressionLevel.Fastest).Open();
            if (entry.FullName == "manifest.json" && manifestBytes is not null) await target.WriteAsync(manifestBytes);
            else if (entry.FullName == changedPath) await target.WriteAsync(changedPayload!);
            else if (entry.FullName == "seal.json" && replaceManifest && mode != "corrupt-manifest")
            {
                using var reader = new StreamReader(entry.Open()); var seal = JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject();
                seal["ManifestSha256"] = Convert.ToHexString(SHA256.HashData(manifestBytes!)); await target.WriteAsync(Encoding.UTF8.GetBytes(seal.ToJsonString()));
            }
            else
            {
                await using var stream = entry.Open();
                if ((mode == "tampered-bytes" && entry.FullName.StartsWith("attachments/", StringComparison.Ordinal)) ||
                    (mode == "tampered-record" && entry.FullName.StartsWith("records/", StringComparison.Ordinal)))
                { var first = stream.ReadByte(); target.WriteByte((byte)(first ^ 1)); }
                await stream.CopyToAsync(target);
            }
        }
        if (mode == "duplicate-path")
        { await using var target = result.CreateEntry("manifest.json").Open(); await target.WriteAsync("{}"u8.ToArray()); }
        if (mode == "zip-slip")
        { await using var target = result.CreateEntry("../not-an-extracted-file").Open(); target.WriteByte(1); }
    }

    private sealed class FailStagedAttachment : DelegatingHandler
    {
        public bool Reserved { get; private set; } public bool Failed { get; private set; }
        public FailStagedAttachment() : base(new HttpClientHandler { AllowAutoRedirect = false }) { }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Reserved && request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.Contains("/attachments/", StringComparison.Ordinal))
            { Failed = true; throw new IOException("Controlled isolated restore transport failure."); }
            var response = await base.SendAsync(request, ct);
            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/head.json", StringComparison.Ordinal) && request.RequestUri.Query.Length == 0 && response.StatusCode == HttpStatusCode.Created)
                Reserved = true;
            return response;
        }
    }
}
