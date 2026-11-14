using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using MySqlConnector;
using RadioManager.Backend;
using RadioManager.Cloud;
using RadioManager.Storage;

public static class CloudMaintenanceTests
{
    public static async Task RunAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        var storage = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_STORAGE")
            ?? throw new InvalidOperationException("Use the owned loopback Storage fixture.");
        var root = Path.Combine(Path.GetTempPath(), "rm-maintenance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var values = new Dictionary<string, string?>
        {
            ["RADIOMANAGER_MIGRATION_MYSQL"] = "Server=127.0.0.1;Port=1;Database=synthetic;User ID=synthetic;Password=never-print-this-marker;Connection Timeout=1;Pooling=false",
            ["RADIOMANAGER_MIGRATION_ATTACHMENTS"] = root,
            ["RADIOMANAGER_MIGRATION_ARCHIVE"] = Path.Combine(root, "staging.zip"),
            ["AZURE_CLIENT_ID"] = "50000000-0000-0000-0000-000000000001",
            ["RADIOMANAGER_RECOVERY_CLIENT_ID"] = "50000000-0000-0000-0000-000000000001",
            ["RADIOMANAGER_RUNTIME_CLIENT_IDS"] = "50000000-0000-0000-0000-000000000002,50000000-0000-0000-0000-000000000003",
            ["RADIOMANAGER_STORAGE_ACCOUNT"] = "syntheticsource",
            ["RADIOMANAGER_BACKUP_CONTAINER_URI"] = "https://syntheticrecovery.blob.core.windows.net/backups",
            ["RADIOMANAGER_KEY_RING_URI"] = "https://syntheticsource.blob.core.windows.net/keys/key-ring.xml"
        };
        var calls = 0;
        var backups = new BlobContainerClient(storage, "backups"); await backups.CreateIfNotExistsAsync();
        var keys = new BlobContainerClient(storage, "keys"); await keys.CreateIfNotExistsAsync();
        var keyRing = keys.GetBlobClient("maintenance-" + Guid.NewGuid().ToString("N") + ".xml");
        var keyBytes = Encoding.UTF8.GetBytes("<synthetic-private-recovery-key-ring />");
        await keyRing.UploadAsync(new BinaryData(keyBytes), overwrite: false);
        var clients = new CloudMaintenanceClients { ReadEnvironment = values.GetValueOrDefault, BackupContainer = _ => backups, PrivateKeyRing = _ => keyRing };
        AzureWorkspace Target() { calls++; return workspace; }
        try
        {
            foreach (var args in new[] { new[] { "migrate-mysql" }, ["migrate-mysql", "--activate"], ["restore"], ["restore", "--activate"],
                ["restore", "--quiesced"], ["restore", "--activate", "--quiesced"], ["backup", "--quiesced"], ["restore", "--quiesced", "--activate", "secret-input"] })
            {
                var reads = 0;
                var denied = await Invoke(args, Target, new() { ReadEnvironment = _ => { reads++; throw new Exception("never-print-this-marker"); } });
                check(denied.Code == 2 && reads == 0 && calls == 0 && !denied.Output.Contains("secret-input"), "maintenance: closed command/quiescence/activation syntax before configuration or clients: " + string.Join(' ', args.Take(3)));
            }
            var unavailable = await Invoke(["migrate-mysql", "--quiesced"], Target, clients);
            check(unavailable.Code == 1 && calls == 0 && unavailable.Output == "CloudMaintenanceUnavailable\n", "maintenance: explicit quiesced migration reaches only supplied source; failure redacts connection/password");
            foreach (var (key, value) in new (string, string?)[]
            {
                ("AZURE_CLIENT_ID", "50000000-0000-0000-0000-000000000002"),
                ("RADIOMANAGER_RUNTIME_CLIENT_IDS", values["AZURE_CLIENT_ID"]),
                ("RADIOMANAGER_RECOVERY_CLIENT_ID", Guid.Empty.ToString("D")),
                ("RADIOMANAGER_BACKUP_CONTAINER_URI", "https://syntheticsource.blob.core.windows.net/backups"),
                ("RADIOMANAGER_BACKUP_CONTAINER_URI", "https://syntheticrecovery.blob.core.windows.net/backups?sig=never-print-this-marker"),
                ("RADIOMANAGER_BACKUP_CONTAINER_URI", "DefaultEndpointsProtocol=https;AccountKey=never-print-this-marker"),
                ("RADIOMANAGER_KEY_RING_URI", "https://syntheticsource.blob.core.windows.net/records/keys.xml"),
                ("RADIOMANAGER_KEY_RING_URI", null), ("RADIOMANAGER_MAINTENANCE_TIMEOUT_SECONDS", "86401")
            })
            {
                var previous = values.GetValueOrDefault(key); values[key] = value;
                var denied = await Invoke(["backup"], Target, clients); values[key] = previous;
                check(denied.Code == 2 && calls == 0 && denied.Output == "CloudConfigurationInvalid\n", "maintenance: fail-closed backup contract before source clients: " + key);
            }
            var attachment = Guid.NewGuid(); var topic = Guid.NewGuid(); var bytes = Encoding.UTF8.GetBytes("physical maintenance original\0 — 原稿");
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            await workspace.UploadAttachmentAsync(attachment, new MemoryStream(bytes, writable: false));
            var info = new AttachmentInfo(attachment, "original.bin", "application/octet-stream", AttachmentKind.Attachment, bytes.LongLength, hash);
            await workspace.MutateAsync((tx, _) =>
            {
                tx.Set(CloudRecords.TopicKey(topic), new CloudTopicRecord(topic, new string('o', 100_000), "", "Prepared", "synthetic", null, 17, [info]));
                tx.Set(CloudRecords.LocationKey(topic), new CloudLocationRecord(topic, SystemFolder.Inbox, null, null));
                return Task.FromResult(true);
            });
            var head = new BlobContainerClient(storage, "records").GetBlobClient(workspace.Name + "/head.json");
            var beforeHead = await head.DownloadContentAsync(); var before = await workspace.ReadAsync();
            var beforeKey = await keyRing.GetPropertiesAsync();
            var backedUp = await Invoke(["backup"], Target, clients);
            check(backedUp.Code == 0 && backedUp.Output.StartsWith("CloudBackupCompleted ", StringComparison.Ordinal), "maintenance: actual CLI exports verified workspace and private key ring to real separate backup container");
            var markers = new List<string>();
            await foreach (var blob in backups.GetBlobsAsync(new GetBlobsOptions { Prefix = workspace.Name + "/" }))
                if (blob.Name.EndsWith(".receipt.json", StringComparison.Ordinal)) markers.Add(blob.Name);
            check(markers.Count == 1, "maintenance: one completion marker published after both independent recovery objects");
            var publication = (await backups.GetBlobClient(markers.Single()).DownloadContentAsync()).Value.Content.ToObjectFromJson<CloudBackupPublication>()!;
            var archiveBytes = (await backups.GetBlobClient(publication.ArchiveBlob).DownloadContentAsync()).Value.Content.ToArray();
            var recoveredKeys = (await backups.GetBlobClient(publication.PrivateKeyRingBlob).DownloadContentAsync()).Value.Content.ToArray();
            check(Convert.ToHexString(SHA256.HashData(archiveBytes)) == publication.ArchiveSha256 && recoveredKeys.SequenceEqual(keyBytes) &&
                publication.Receipt.PrivateKeyRing?.Sha256 == Convert.ToHexString(SHA256.HashData(recoveredKeys)), "maintenance: published receipt binds actual archive bytes and separately retained secret key bytes");
            var afterHead = await head.DownloadContentAsync();
            check(beforeHead.Value.Details.ETag == afterHead.Value.Details.ETag && beforeHead.Value.Content.ToArray().SequenceEqual(afterHead.Value.Content.ToArray()) &&
                beforeKey.Value.ETag == (await keyRing.GetPropertiesAsync()).Value.ETag && (await workspace.ReadAsync()).Generation == before.Generation,
                "maintenance: backup performs no committed source or key-ring writes");
            var inputPath = Path.Combine(root, "restore.zip");
            await PrivateFile(inputPath, archiveBytes); values["RADIOMANAGER_RESTORE_ARCHIVE"] = inputPath;
            var restored = AzureWorkspace.FromConnectionString(storage, "mc" + Guid.NewGuid().ToString("N")[..24], "radiomanagertests"); await restored.InitializeAsync();
            var result = await Invoke(["restore", "--quiesced", "--activate"], () => restored, clients);
            var actual = await restored.ReadAsync();
            check(result.Code == 0 && actual.Generation == before.Generation && actual.Keys().SequenceEqual(before.Keys()) &&
                await actual.GetAsync<CloudTopicRecord>(CloudRecords.TopicKey(topic)) is { Revision: 17, Title: "", OriginalContent.Length: 100_000 },
                "maintenance: explicit CLI restores exact generation, identity inventory and large content through existing archive API");
            await using (var physical = await restored.OpenAttachmentAsync(attachment))
                check(Convert.ToHexString(await SHA256.HashDataAsync(physical)) == hash, "maintenance: restored original verified through real Blob storage");
            var occupied = await Invoke(["restore", "--quiesced", "--activate"], () => restored, clients);
            check(occupied.Code == 1 && (await restored.ReadAsync()).Generation == actual.Generation, "maintenance: CLI never merges or overwrites occupied destination");
            await using (var gated = WorkspaceArchive.PrivateTemporaryFile())
            {
                var blocked = AzureWorkspace.FromConnectionString(storage, "mg" + Guid.NewGuid().ToString("N")[..24], "radiomanagertests"); await blocked.InitializeAsync();
                await blocked.MutateAsync((tx, _) => { tx.Set("migration-gate", new CloudMigrationGate(false, [new("TelegramUpdates", 1, "unmapped")])); return Task.FromResult(true); });
                await blocked.ExportArchiveAsync(gated); gated.Position = 0; using var copy = new MemoryStream(); await gated.CopyToAsync(copy);
                var blockedPath = Path.Combine(root, "blocked.zip"); await PrivateFile(blockedPath, copy.ToArray()); values["RADIOMANAGER_RESTORE_ARCHIVE"] = blockedPath;
                calls = 0; var rejected = await Invoke(["restore", "--quiesced", "--activate"], Target, clients);
                check(rejected.Code == 3 && calls == 0, "maintenance: unresolved operational migration archive refused before target construction even with activation flag");
            }
            var corruptPath = Path.Combine(root, "corrupt.zip"); await PrivateFile(corruptPath, "not an archive"u8.ToArray()); values["RADIOMANAGER_RESTORE_ARCHIVE"] = corruptPath;
            var invalid = await Invoke(["restore", "--quiesced", "--activate"], Target, clients);
            check(invalid.Code == 3 && calls == 0, "maintenance: corrupt archive fails validation before any destination mutation");
            using (var fail = new FailKeyUpload())
            using (var http = new HttpClient(fail))
            {
                var options = new BlobClientOptions { Transport = new HttpClientTransport(http) }; options.Retry.MaxRetries = 0;
                var failing = new CloudMaintenanceClients { ReadEnvironment = values.GetValueOrDefault, BackupContainer = _ => new(storage, "backups", options), PrivateKeyRing = _ => keyRing };
                var failed = await Invoke(["backup"], Target, failing);
                var count = 0; await foreach (var blob in backups.GetBlobsAsync(new GetBlobsOptions { Prefix = workspace.Name + "/" })) if (blob.Name.EndsWith(".receipt.json", StringComparison.Ordinal)) count++;
                check(failed.Code == 1 && fail.Failed && count == 1 && !failed.Output.Contains("never-print-this-marker", StringComparison.Ordinal), "maintenance: partial remote upload has no completion marker and no leaked transport error");
            }
            using (var stopped = new CancellationTokenSource())
            {
                stopped.Cancel(); calls = 0;
                var cancelled = await Invoke(["backup"], Target, clients, stopped.Token);
                check(cancelled.Code == 1 && calls == 0 && cancelled.Output == "CloudCancelled\n", "maintenance: cancellation before work does not construct storage clients");
            }
            var mysql = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_MYSQL");
            if (mysql is not null) await MySqlCommands(mysql, storage, root, values, clients, check);
            else Console.WriteLine("SKIP maintenance MySQL command checks: isolated RADIOMANAGER_TEST_MYSQL not supplied.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task MySqlCommands(string mysql, string storage, string root, Dictionary<string, string?> values,
        CloudMaintenanceClients clients, Action<bool, string> check)
    {
        // The supplied database is NEVER read. Create and operate only on this exact owned random database.
        var settings = new MySqlConnectionStringBuilder(mysql) { Database = "" };
        if (settings.Server is not ("localhost" or "127.0.0.1" or "::1")) throw new InvalidOperationException("Only an explicit loopback fixture is permitted.");
        var name = "rm_maintenance_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new MySqlConnection(settings.ConnectionString); await admin.OpenAsync();
        await using (var create = new MySqlCommand("CREATE DATABASE `" + name + "` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin", admin)) await create.ExecuteNonQueryAsync();
        try
        {
            settings.Database = name; await SchemaMigrator.ApplyAsync(settings.ConnectionString);
            await using var source = new MySqlConnection(settings.ConnectionString); await source.OpenAsync();
            await using (var seed = new MySqlCommand("INSERT INTO TelegramPollState VALUES (900,17)", source)) await seed.ExecuteNonQueryAsync();
            values["RADIOMANAGER_MIGRATION_MYSQL"] = settings.ConnectionString;
            var path = Path.Combine(root, "mysql.zip"); values["RADIOMANAGER_MIGRATION_ARCHIVE"] = path;
            var prepared = await Invoke(["migrate-mysql", "--quiesced"], () => throw new Exception("must not construct"), clients);
            var report = JsonSerializer.Deserialize<CloudMigrationReport>(await File.ReadAllTextAsync(path + ".report.json"))!;
            check(prepared.Code == 0 && report.CutoverAllowed && report.SourceRows["TelegramPollState"] == 1, "maintenance: actual MySQL CLI stages snapshot plus schema-specific Telegram conversion and private source-count report");
            values["RADIOMANAGER_RESTORE_ARCHIVE"] = path;
            var target = AzureWorkspace.FromConnectionString(storage, "mm" + Guid.NewGuid().ToString("N")[..24], "radiomanagertests"); await target.InitializeAsync();
            var imported = await Invoke(["restore", "--quiesced", "--activate"], () => target, clients);
            check(imported.Code == 0 && (await target.ReadAsync()).Keys("telegram-poll-cursor:").Count() == 1, "maintenance: prepared MySQL CLI archive activates real typed Telegram record through explicit restore");
            var reused = await Invoke(["migrate-mysql", "--quiesced"], () => target, clients);
            check(reused.Code == 2, "maintenance: migration never overwrites prior archive/report");
            await using (var seed = new MySqlCommand("INSERT INTO TelegramUpdates (BotId,UpdateId,Payload,Attempts,Outcome) VALUES (900,1,'{\"update_id\":1}',2,'unsupported-legacy-outcome')", source)) await seed.ExecuteNonQueryAsync();
            var blockedPath = Path.Combine(root, "mysql-blocked.zip"); values["RADIOMANAGER_MIGRATION_ARCHIVE"] = blockedPath;
            var blocked = await Invoke(["migrate-mysql", "--quiesced"], () => target, clients);
            var blockedReport = JsonSerializer.Deserialize<CloudMigrationReport>(await File.ReadAllTextAsync(blockedPath + ".report.json"))!;
            check(blocked.Code == 3 && !blockedReport.CutoverAllowed && blockedReport.Gaps.Any(g => g.Table == "TelegramUpdates"), "maintenance: unmappable Telegram state retains staging evidence but refuses cutover");
            values["RADIOMANAGER_RESTORE_ARCHIVE"] = blockedPath; var calls = 0;
            var denied = await Invoke(["restore", "--quiesced", "--activate"], () => { calls++; return target; }, clients);
            await using var verify = new MySqlCommand("SELECT Attempts FROM TelegramUpdates WHERE BotId=900 AND UpdateId=1", source);
            check(denied.Code == 3 && calls == 0 && Convert.ToInt32(await verify.ExecuteScalarAsync()) == 2, "maintenance: blocked migration cannot bypass gate; supplied source pending work unchanged");
        }
        finally
        {
            await using var drop = new MySqlCommand("DROP DATABASE `" + name + "`", admin); await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task PrivateFile(string path, byte[] bytes)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var file = new FileStream(path, options); await file.WriteAsync(bytes);
    }
    private static async Task<(int Code, string Output)> Invoke(string[] args, Func<AzureWorkspace> workspace,
        CloudMaintenanceClients clients, CancellationToken ct = default)
    {
        var previousOut = Console.Out; var previousError = Console.Error; using var output = new StringWriter();
        try
        {
            Console.SetOut(output); Console.SetError(output);
            var code = await CloudConsole.RunAsync(args, ct, workspaceFactory: workspace, workOptions: () => throw new Exception("Paid clients are forbidden."), maintenanceClients: clients);
            return (code, output.ToString().Replace("\r\n", "\n", StringComparison.Ordinal));
        }
        finally { Console.SetOut(previousOut); Console.SetError(previousError); }
    }
    private sealed class FailKeyUpload : DelegatingHandler
    {
        public bool Failed { get; private set; }
        public FailKeyUpload() : base(new HttpClientHandler { AllowAutoRedirect = false }) { }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith(".keys", StringComparison.Ordinal))
            { Failed = true; throw new IOException("never-print-this-marker"); }
            return base.SendAsync(request, ct);
        }
    }
}
