using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using MySqlConnector;
using RadioManager.Backend;
using RadioManager.Storage;
using RadioManager.Worker;

public static class CloudBackupTests
{
    public static async Task RunAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        var connection = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_STORAGE")
            ?? throw new InvalidOperationException("Use the isolated Storage emulator fixture.");
        AzureWorkspace NewWorkspace() => AzureWorkspace.FromConnectionString(connection, "b" + Guid.NewGuid().ToString("N")[..24], "radiomanagertests");
        async Task<AzureWorkspace> Empty()
        { var target = NewWorkspace(); await target.InitializeAsync(); return target; }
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
            check((await new CloudCompositionService(previous).GetFolderAsync(SystemFolder.Inbox)).Select(t => t.Id).SequenceEqual(unranked.Order()),
                "pre-rank Storage archive restores Inbox in UUID order");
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
        var mysql = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_MYSQL");
        if (mysql is not null) await IsolatedMySql(mysql, Empty, check);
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

    private static async Task IsolatedMySql(string explicitConnection, Func<Task<AzureWorkspace>> empty, Action<bool, string> check)
    {
        // Never query the database named by the supplied string. Only the new random database created below is read/written.
        var settings = new MySqlConnectionStringBuilder(explicitConnection) { Database = "" };
        var name = "rm_migration_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new MySqlConnection(settings.ConnectionString); await admin.OpenAsync();
        await using (var create = new MySqlCommand("CREATE DATABASE `" + name + "` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin", admin)) await create.ExecuteNonQueryAsync();
        var root = Path.Combine(Path.GetTempPath(), name); Directory.CreateDirectory(root);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            settings.Database = name; var sourceConnection = settings.ConnectionString;
            await using var source = new MySqlConnection(sourceConnection); await source.OpenAsync();
            var episode = Guid.NewGuid(); var topic = Guid.NewGuid(); var attachment = Guid.NewGuid(); var attempt = Guid.NewGuid();
            var bytes = Encoding.UTF8.GetBytes("isolated migration physical original\0\u00ff"); var hash = Convert.ToHexString(SHA256.HashData(bytes));
            await File.WriteAllBytesAsync(Path.Combine(root, attachment.ToString("N") + ".blob"), bytes);
            async Task Sql(string sql, params (string Name, object Value)[] values)
            {
                await using var command = new MySqlCommand(sql, source);
                foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value);
                await command.ExecuteNonQueryAsync();
            }
            await Sql("CREATE TABLE SchemaVersions (Version INT PRIMARY KEY, Sha256 CHAR(64) NOT NULL) ENGINE=InnoDB");
            var assembly = typeof(SchemaMigrator).Assembly;
            var orderMigration = "";
            foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal)).Order())
            {
                var version = int.Parse(resource.Split('.')[^2].Split('_')[0], CultureInfo.InvariantCulture);
                using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
                var script = await reader.ReadToEndAsync();
                if (version == 17) { orderMigration = script; break; }
                await Sql(script);
                await Sql("INSERT INTO SchemaVersions VALUES (@version,@sha)", ("version", version), ("sha", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(script)))));
            }
            if (orderMigration.Length == 0) throw new InvalidOperationException("Inbox order migration is missing.");
            var inbox = new[] { Guid.Parse("00000000-0000-0000-0000-000000000001"), Guid.Parse("00000000-0000-0000-0000-000000000002") };
            foreach (var member in inbox.Reverse())
            {
                await Sql("INSERT INTO Topics VALUES (@id,'predecessor original','Existing title','Existing notes','fixture',NULL,7)", ("id", member.ToString("D")));
                await Sql("INSERT INTO TopicLocations VALUES (@id,'Inbox',NULL,NULL)", ("id", member.ToString("D")));
            }
            await using (var beforeOrder = await CloudMigration.PrepareAsync(sourceConnection, root))
            {
                var target = await empty(); await beforeOrder.ImportIntoEmptyAsync(target);
                var contents = await new CloudCompositionService(target).GetFolderAsync(SystemFolder.Inbox);
                check(!beforeOrder.Report.SourceRows.ContainsKey("InboxPositions") && contents.Select(t => t.Id).SequenceEqual(inbox) && contents.All(t => t.Revision == 7),
                    "populated pre-Inbox-order SQL history imports unranked Topics without changing their revisions");
            }
            await Sql(orderMigration);
            await Reject(() => CloudMigration.PrepareAsync(sourceConnection, root));
            await SchemaMigrator.ApplyAsync(sourceConnection);
            await SchemaMigrator.ApplyAsync(sourceConnection);
            var sqlComposition = new CompositionService(sourceConnection);
            var upgraded = await sqlComposition.GetFolderAsync(SystemFolder.Inbox);
            check(upgraded.Select(t => t.Id).SequenceEqual(inbox) && upgraded.All(t => t is { Revision: 7, FinalContent: "Existing notes" }),
                "forward MySQL upgrade completes interrupted DDL and leaves existing Inbox unranked and unedited");
            var savedInbox = inbox.Reverse().ToArray();
            await sqlComposition.ReorderInboxAsync(inbox, savedInbox);
            async Task ObserveFiring(string scheduler)
            {
                await using var query = new MySqlCommand("SELECT TIMES_TRIGGERED FROM QRTZ_SIMPLE_TRIGGERS WHERE SCHED_NAME=@name", source);
                query.Parameters.AddWithValue("name", scheduler);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (Convert.ToInt64(await query.ExecuteScalarAsync(timeout.Token), CultureInfo.InvariantCulture) < 1)
                    await Task.Delay(50, timeout.Token);
            }
            // Start the real writers against empty input and shut them down before inserting pending work.
            using (var http = new HttpClient(new NoProvider()))
            using (var preparation = new TextPreparationService(new TopicService(sourceConnection, new ManagedAttachmentStore(root)),
                new ProcessingService(sourceConnection), new TextSearchService(sourceConnection), new WebSourceService(),
                new(new Uri("https://fixture.invalid"), "fixture", "fixture"), modelTransport: http))
            {
                var options = new DispatchOptions { Interval = TimeSpan.FromSeconds(7) };
                await using (var runner = new DurablePreparationRunner(sourceConnection,
                    new PreparationDispatcher(new ProcessingService(sourceConnection), preparation, options, new()), options))
                {
                    await runner.StartAsync();
                    await ObserveFiring(DurablePreparationRunner.SchedulerName);
                }
                var vector = new VectorOptions { IndexName = "rmv_migration_test", Model = "fixture", ModelDigest = new string('0', 64) };
                var endpoint = new Uri("http://127.0.0.1");
                await using var maintenance = new VectorIndexMaintenance(sourceConnection, vector,
                    new OllamaVectorEmbedding(http, endpoint, vector), new QdrantVectorStore(http, endpoint, vector));
                await using var vectorRunner = new DurableVectorRunner(sourceConnection, maintenance, vector.IndexName);
                await vectorRunner.StartAsync();
                await ObserveFiring(DurableVectorRunner.SchedulerName + "." + vector.IndexName);
            }
            await using (var stopped = await CloudMigration.PrepareAsync(sourceConnection, root))
            {
                check(stopped.Report.SourceRows["QRTZ_FIRED_TRIGGERS"] == 0 && stopped.Report.Gaps.Any(g => g.Table == "QRTZ_SCHEDULER_STATE" &&
                    g.Rows == 2 && g.Condition.StartsWith("Active or ambiguous", StringComparison.Ordinal)),
                    "Quartz leaves two heartbeat rows after shutdown; unresolved heartbeat evidence still blocks migration");
            }
            // Only the two fixture runners have ever owned these rows, and both have been disposed above.
            // Reconcile that evidence in the fixture, never in the migration reader.
            await Sql("DELETE FROM QRTZ_SCHEDULER_STATE WHERE SCHED_NAME IN ('RadioManager.Preparation.v1','RadioManager.Vector.v1.rmv_migration_test')");
            var sourceTopics = new TopicService(sourceConnection, new ManagedAttachmentStore(root));
            var sourceProcessing = new ProcessingService(sourceConnection);
            var rawDuplicate = (await sourceTopics.CreateAsync(new("Imported repeat", null, "", "Controlled source"))).Topic;
            var duplicateAttempt = (await sourceProcessing.TryClaimAsync(rawDuplicate.Id, TimeSpan.FromMinutes(2)))!;
            var linkedDuplicate = await sourceProcessing.PublishAsync(duplicateAttempt,
                new("Repeat summary", "Repeat headline", PreparationDisposition.Duplicates, DuplicateTargetIds: [inbox[0]]));
            var pendingTitle = (await sourceTopics.CreateAsync(new("Held original", null, "", "Controlled source"))).Topic;
            var heldOwner = (await sourceProcessing.TryClaimAsync(pendingTitle.Id, TimeSpan.FromMinutes(2)))!;
            await sourceProcessing.RecordPreparationDiagnosticAsync(heldOwner, PreparationStep.Fidelity, PreparationDiagnosticCode.EvidenceMismatch);
            await sourceProcessing.RecordPreparationDiagnosticAsync(heldOwner, PreparationStep.TitleRecovery, PreparationDiagnosticCode.NoSafeTitle);
            pendingTitle = await sourceProcessing.PublishAsync(heldOwner, new("Unconfirmed submitted note: retained.", null, PreparationDisposition.Duplicates, DuplicateTargetIds: [inbox[1]]));
            var pictureBytes = "exact SQL picture original"u8.ToArray();
            var picture = (await sourceTopics.CreateAsync(new("", null, "", "Controlled picture sender", Attachments:
                [new("migrated.png", "image/png", AttachmentKind.OriginalImage, new MemoryStream(pictureBytes))]))).Topic;
            var pictureOwner = (await sourceProcessing.TryClaimAsync(picture.Id, TimeSpan.FromMinutes(2)))!;
            var heldPicture = await sourceProcessing.RetainPictureAsync(pictureOwner);
            var historical = Guid.NewGuid(); var legacyAttempt = Guid.NewGuid();
            await Sql("INSERT INTO Topics VALUES (@id,'Old repeat','Old headline','Old copy','fixture',NULL,12); INSERT INTO TopicLocations VALUES (@id,'Duplicates',NULL,NULL)", ("id", historical.ToString("D")));
            await Sql("INSERT INTO ProcessingCompletions(AttemptId,TopicId,Title,FinalFolder) VALUES (@attempt,@id,'Old headline','Duplicates'); INSERT INTO PreparationDiagnostics(TopicId,AttemptId,Stage,Code,UpdatedAt) VALUES (@id,@attempt,'Similarity','Validated',UTC_TIMESTAMP(6)); INSERT INTO PreparationStages VALUES (@id,'Similarity',REPEAT('A',64),@result,@attempt,UTC_TIMESTAMP(6))",
                ("id", historical.ToString("D")), ("attempt", legacyAttempt.ToString("D")),
                ("result", JsonSerializer.Serialize(new SimilarityReview([new(inbox[0].ToString("D"), "ClearRepeat", false, "Same news")]))));
            var pending = Guid.NewGuid();
            await Sql("INSERT INTO Topics VALUES (@topic,'pending original',NULL,'','isolated test',NULL,1)", ("topic", pending.ToString("D")));
            await Sql("INSERT INTO TopicLocations VALUES (@topic,'AI Processing',NULL,NULL)", ("topic", pending.ToString("D")));
            await Sql("INSERT INTO ProcessingWork (TopicId,AttemptNumber,RetryAt,FailureCount,Stage,ErrorCode,UpdatedAt) VALUES (@topic,3,'2026-02-03 04:05:06.123456',2,'Retrying','ModelUnavailable','2026-02-03 04:05:00.123456')", ("topic", pending.ToString("D")));
            await Sql("INSERT INTO Episodes VALUES (@id,'2026-02-01','',FALSE)", ("id", episode.ToString("D")));
            await Sql("INSERT INTO EpisodeRevisions VALUES (@id,43)", ("id", episode.ToString("D")));
            await Sql("UPDATE CurrentEpisode SET Generation=23,EpisodeId=@id WHERE Singleton=1", ("id", episode.ToString("D")));
            await Sql("INSERT INTO Topics VALUES (@id,@original,NULL,@final,'isolated test','telegram:-123:4',31)", ("id", topic.ToString("D")), ("original", new string('o', 180_000)), ("final", new string('f', 220_000)));
            await Sql("INSERT INTO TopicLocations VALUES (@topic,NULL,@episode,17)", ("topic", topic.ToString("D")), ("episode", episode.ToString("D")));
            await Sql("INSERT INTO TopicAttachments VALUES (@id,@topic,'voice.ogg','audio/ogg','OriginalVoice',@length,@hash)", ("id", attachment.ToString("D")), ("topic", topic.ToString("D")), ("length", bytes.LongLength), ("hash", hash));
            await Sql("INSERT INTO ProcessingWork (TopicId,AttemptId,AttemptNumber,LeaseUntil,RetryAt,FailureCount,Stage,ErrorCode,UpdatedAt) VALUES (@topic,NULL,5,NULL,NULL,2,'Completed','SemanticCheckIncomplete','2026-02-03 04:05:06.123456')", ("topic", topic.ToString("D")));
            await Sql("INSERT INTO ProcessingCompletions VALUES (@attempt,@topic,'telegram:-123:4',NULL,'Inbox','2026-02-03 04:05:06.123456')", ("attempt", attempt.ToString("D")), ("topic", topic.ToString("D")));
            await Sql("INSERT INTO PreparationDiagnostics VALUES (@topic,@attempt,'Similarity','SemanticCheckIncomplete',FALSE,'2026-02-03 04:05:06.123456')", ("topic", topic.ToString("D")), ("attempt", attempt.ToString("D")));
            await Sql("INSERT INTO PreparationRetrievalDiagnostics VALUES (@topic,@attempt,'IndexNotReady',TRUE,FALSE,2)", ("topic", topic.ToString("D")), ("attempt", attempt.ToString("D")));
            await using (var plan = await CloudMigration.PrepareAsync(sourceConnection, root))
            {
                check(plan.Report.SourceRows["QRTZ_JOB_DETAILS"] == 2 && plan.Report.SourceRows["QRTZ_TRIGGERS"] == 2 && plan.Report.SourceRows["QRTZ_SIMPLE_TRIGGERS"] == 2 &&
                    plan.Report.SourceRows["QRTZ_FIRED_TRIGGERS"] == 0 && plan.Report.SourceRows["QRTZ_SCHEDULER_STATE"] == 0, "real Quartz definitions remain after shutdown and fixture-only ownership reconciliation");
                check(plan.Report.CutoverAllowed && plan.Report.SourceRows["Topics"] == 8 && plan.Report.SourceRows["TopicAttachments"] == 2, "known retained Quartz definitions do not block migration");
                var target = await empty(); await plan.ImportIntoEmptyAsync(target); var snapshot = await target.ReadAsync();
                var importedComposition = new CloudCompositionService(target);
                check(plan.Report.SourceRows["InboxPositions"] == 2 && (await importedComposition.GetFolderAsync(SystemFolder.Inbox)).Select(t => t.Id).SequenceEqual(savedInbox),
                    "current SQL-to-Storage conversion preserves the committed Inbox positions");
                check(plan.Report.SourceRows["TopicDuplicateLinks"] == 1 && (await importedComposition.GetDuplicateTargetsAsync(linkedDuplicate.Id)).Single().Id == inbox[0] &&
                    (await importedComposition.GetDuplicateTargetsAsync(historical)).Count == 0,
                    "SQL-to-Storage conversion keeps committed duplicate links but does not mistake an import-time revision for historical proof");
                var restored = await snapshot.GetAsync<CloudTopicRecord>(CloudRecords.TopicKey(topic));
                check(restored?.Revision == 31 && restored.SourceUniqueId == "telegram:-123:4" && restored.OriginalContent.Length == 180_000 && restored.FinalContent.Length == 220_000 &&
                    await snapshot.GetAsync<CloudCurrentRecord>("current") == new CloudCurrentRecord(23, episode) &&
                    await snapshot.GetAsync<CloudLocationRecord>(CloudRecords.LocationKey(topic)) == new CloudLocationRecord(topic, null, episode, 17), "one-time MySQL conversion preserves large content, revisions, ordering and current Episode identity");
                await using var physical = await target.OpenAttachmentAsync(attachment);
                check(Convert.ToHexString(await SHA256.HashDataAsync(physical)) == hash && snapshot.Keys("legacy-sql:").Count() == plan.Report.ArchivedRows &&
                    (await new CloudProcessingService(target).GetLatestPreparationDiagnosticsAsync(topic)).Single().Retrieval?.RejectedPoints == 2,
                    "MySQL physical original, every retained SQL row and runtime diagnostics survive actual Storage import");
                foreach (var table in new[] { "QRTZ_JOB_DETAILS", "QRTZ_TRIGGERS", "QRTZ_SIMPLE_TRIGGERS" })
                    check(snapshot.Keys("legacy-sql:" + table + ":").Count() == 2, "reconstructible definitions remain in SQL evidence: " + table);
                var retryAt = new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddTicks(1234560);
                check(await snapshot.GetAsync<ProcessingDiagnostics>(CloudRecords.ProcessingKey(pending)) is
                    { AttemptId: null, Stage: ProcessingStage.Retrying, AttemptNumber: 3, FailureCount: 2, Error: ProcessingError.ModelUnavailable } work && work.RetryAtUtc == retryAt &&
                    await snapshot.GetAsync<CloudWorkSignal>("signal:prepare:" + pending.ToString("D")) is { Kind: "prepare" } signal && signal.Id == pending.ToString("D"),
                    "unowned retry diagnostics and durable preparation wake survive without Quartz");
                var processing = new CloudProcessingService(target);
                var importedTopics = new CloudTopicService(target);
                var importedPicture = (await importedTopics.GetAsync(picture.Id))!;
                await using (var pictureStream = await importedTopics.OpenAttachmentAsync(picture.Id, picture.Attachments.Single().Id))
                using (var pictureCopy = new MemoryStream())
                {
                    await pictureStream.CopyToAsync(pictureCopy);
                    check(importedPicture.Location.Folder == SystemFolder.RawInput && importedPicture.Revision == heldPicture.Revision &&
                        importedPicture.Title is null && importedPicture.FinalContent == "" && importedPicture.OriginalContent == "" &&
                        importedPicture.Attachments.SequenceEqual(picture.Attachments) && pictureCopy.ToArray().SequenceEqual(pictureBytes) &&
                        !snapshot.Keys($"signal:prepare:{picture.Id:D}").Any() && !snapshot.Keys(CloudRecords.CompletionKey(pictureOwner.AttemptId)).Any() &&
                        await processing.GetDiagnosticsAsync(picture.Id) is { Stage: ProcessingStage.AwaitingText, AttemptNumber: 1, AttemptId: null, LeaseUntilUtc: null, RetryAtUtc: null, Error: null, FailureCount: 0 } &&
                        !(await processing.DiscoverEligibleAsync(100)).Contains(picture.Id) && await processing.TryClaimAsync(picture.Id, TimeSpan.FromMinutes(2)) is null,
                        "SQL-to-Storage migration retains the same picture and quiet Raw Input hold without synthesizing a wake");
                }
                var heldSteps = await processing.GetLatestPreparationDiagnosticsAsync(pendingTitle.Id);
                check(!snapshot.Keys($"signal:prepare:{pendingTitle.Id:D}").Any() && await processing.TryClaimAsync(pendingTitle.Id, TimeSpan.FromMinutes(2)) is null &&
                    heldSteps.Any(d => d.Step == PreparationStep.Fidelity && d.Code == PreparationDiagnosticCode.EvidenceMismatch) &&
                    heldSteps.Any(d => d.Step == PreparationStep.TitleRecovery && d.Code == PreparationDiagnosticCode.NoSafeTitle),
                    "an imported terminal title hold stays quiet with its original failure and recovery diagnostics");
                var resolved = await processing.ResolveTitleAsync(pendingTitle.Id, pendingTitle.Revision, "Internal presenter title");
                check(resolved.Location.Folder == SystemFolder.Duplicates && resolved.FinalContent == pendingTitle.FinalContent &&
                    (await importedComposition.GetDuplicateTargetsAsync(resolved.Id)).Single().Id == inbox[1] &&
                    (await (await target.ReadAsync()).GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(heldOwner.AttemptId)))?.TopicRevision == resolved.Revision,
                    "SQL-to-Storage preserves a held filing and completes the same comparison once when a presenter supplies a title");
                var claimed = await processing.TryClaimAsync(pending, TimeSpan.FromMinutes(1));
                check(claimed is not null && (await processing.GetDiagnosticsAsync(pending)) is { AttemptNumber: 4 } afterClaim && afterClaim.AttemptId == claimed.AttemptId,
                    "imported retry can be claimed without reviving a legacy scheduler attempt");
            }
            var safetyCases = new (string Table, string Reason, string Put, string Undo)[]
            {
                ("QRTZ_JOB_DETAILS", "Unrecognized Quartz", "UPDATE QRTZ_JOB_DETAILS SET JOB_DATA=X'7B2278223A317D' WHERE JOB_GROUP='preparation-v1'", "UPDATE QRTZ_JOB_DETAILS SET JOB_DATA=NULL WHERE JOB_GROUP='preparation-v1'"),
                ("QRTZ_TRIGGERS", "Unrecognized Quartz", "UPDATE QRTZ_TRIGGERS SET TRIGGER_STATE='PAUSED' WHERE TRIGGER_GROUP='preparation-v1'", "UPDATE QRTZ_TRIGGERS SET TRIGGER_STATE='WAITING' WHERE TRIGGER_GROUP='preparation-v1'"),
                ("QRTZ_SIMPLE_TRIGGERS", "Unrecognized Quartz", "UPDATE QRTZ_SIMPLE_TRIGGERS SET REPEAT_INTERVAL=7000 WHERE TRIGGER_GROUP='vector-v1'", "UPDATE QRTZ_SIMPLE_TRIGGERS SET REPEAT_INTERVAL=5000 WHERE TRIGGER_GROUP='vector-v1'"),
                ("QRTZ_JOB_DETAILS", "Unrecognized Quartz", "INSERT INTO QRTZ_JOB_DETAILS SELECT 'Other.Scheduler',JOB_NAME,JOB_GROUP,DESCRIPTION,JOB_CLASS_NAME,IS_DURABLE,IS_NONCONCURRENT,IS_UPDATE_DATA,REQUESTS_RECOVERY,JOB_DATA FROM QRTZ_JOB_DETAILS WHERE JOB_GROUP='preparation-v1'", "DELETE FROM QRTZ_JOB_DETAILS WHERE SCHED_NAME='Other.Scheduler'"),
                ("QRTZ_SCHEDULER_STATE", "Active or ambiguous", "INSERT INTO QRTZ_SCHEDULER_STATE (SCHED_NAME,INSTANCE_NAME,LAST_CHECKIN_TIME,CHECKIN_INTERVAL) VALUES ('RadioManager.Preparation.v1','test-owner',1,5000)", "DELETE FROM QRTZ_SCHEDULER_STATE"),
                ("QRTZ_FIRED_TRIGGERS", "Active or ambiguous", "INSERT INTO QRTZ_FIRED_TRIGGERS (SCHED_NAME,ENTRY_ID,TRIGGER_NAME,TRIGGER_GROUP,INSTANCE_NAME,FIRED_TIME,SCHED_TIME,PRIORITY,STATE) VALUES ('RadioManager.Preparation.v1','test-entry','recurring','preparation-v1','test-owner',1,1,5,'EXECUTING')", "DELETE FROM QRTZ_FIRED_TRIGGERS"),
                ("ProcessingWork", "Owned nonterminal", "UPDATE ProcessingWork SET AttemptId=UUID(),LeaseUntil='2026-02-03 04:05:06.123456' WHERE Stage='Retrying'", "UPDATE ProcessingWork SET AttemptId=NULL,LeaseUntil=NULL WHERE Stage='Retrying'")
            };
            foreach (var (table, reason, put, undo) in safetyCases)
            {
                await Sql(put);
                await using var blocked = await CloudMigration.PrepareAsync(sourceConnection, root);
                check(!blocked.Report.CutoverAllowed && blocked.Report.Gaps.Any(g => g.Table == table && g.Rows == 1 && g.Condition.StartsWith(reason, StringComparison.Ordinal)),
                    "unknown or active source state still blocks cutover: " + table);
                await Sql(undo);
            }
            await Sql("DELETE FROM QRTZ_SIMPLE_TRIGGERS WHERE TRIGGER_GROUP='vector-v1'");
            await using (var incomplete = await CloudMigration.PrepareAsync(sourceConnection, root))
                check(!incomplete.Report.CutoverAllowed && incomplete.Report.Gaps.Any(g => g.Table == "QRTZ_TRIGGERS" && g.Condition.StartsWith("Quartz dispatch definition set is incomplete", StringComparison.Ordinal)),
                    "a known job and trigger without the matching simple definition still block cutover");
            await Sql("INSERT INTO QRTZ_SIMPLE_TRIGGERS SELECT SCHED_NAME,TRIGGER_NAME,TRIGGER_GROUP,-1,5000,1 FROM QRTZ_TRIGGERS WHERE TRIGGER_GROUP='vector-v1'");
            await Sql("INSERT INTO TelegramUpdates (BotId,UpdateId,Payload,Attempts) VALUES (1,7,'{\"update_id\":7}',2)");
            await using (var blocked = await CloudMigration.PrepareAsync(sourceConnection, root))
            {
                check(!blocked.Report.CutoverAllowed && blocked.Report.Gaps.Any(x => x.Table == "TelegramUpdates" && x.Rows == 1), "pending Telegram SQL rows expose exact fail-closed operational mapping gap");
                var target = await empty(); await Reject(() => blocked.ImportIntoEmptyAsync(target));
                check((await target.ReadAsync()).Generation == 0, "unresolved MySQL operational conversion never reserves or activates destination");
                await using var archive = WorkspaceArchive.PrivateTemporaryFile(); await blocked.WriteStagingArchiveAsync(archive); archive.Position = 0;
                await Reject(() => CloudBackup.RestoreAsync(target, archive));
                check((await target.ReadAsync()).Generation == 0, "staging SQL archive cannot bypass Telegram cutover gate through backup restore");
            }
            await using (var command = new MySqlCommand("SELECT COUNT(*) FROM TelegramUpdates WHERE BotId=1 AND UpdateId=7 AND Attempts=2", source))
                check(Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) == 1, "migration leaves source pending work unchanged");
        }
        finally
        {
            // Only delete the exact database and temporary root created by THIS test.
            MySqlConnection.ClearAllPools();
            await using var drop = new MySqlCommand("DROP DATABASE `" + name + "`", admin); await drop.ExecuteNonQueryAsync();
            Directory.Delete(root, recursive: true);
        }
    }
    private sealed class NoProvider : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("No external providers in the migration fixture.");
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
