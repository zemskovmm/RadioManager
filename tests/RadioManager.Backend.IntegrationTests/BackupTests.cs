using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MySqlConnector;
using RadioManager.Backend;

static class BackupTests
{
    public static async Task Run(string adminString, Action<string> pass)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var bin = Environment.GetEnvironmentVariable("MYSQL_BASEDIR") ?? throw new Exception("Set MYSQL_BASEDIR for recovery tests.");
        var repo = Directory.GetCurrentDirectory();
        var root = Path.Combine(repo, ".local", "recovery-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var sourceDb = "rmbackup_" + Guid.NewGuid().ToString("N");
        var targetDb = "rmrestore_" + Guid.NewGuid().ToString("N");
        var source = Path.Combine(root, "source"); Directory.CreateDirectory(source);
        var target = Path.Combine(root, "restored");
        var artifact = Path.Combine(root, "backup");
        var cfg = Path.Combine(root, "client.cnf");
        var cs = new MySqlConnectionStringBuilder(adminString);
        var recoveryUser = "rmrecovery_" + Guid.NewGuid().ToString("N")[..12];
        cs.UserID = recoveryUser; cs.Password = "private-fixture-secret-" + Guid.NewGuid().ToString("N");
        string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r") + "\"";
        await System.IO.File.WriteAllTextAsync(cfg, "[client]\nuser=" + Quote(cs.UserID) + "\npassword=" + Quote(cs.Password) + "\n" +
            (cs.Server.StartsWith('/') ? "socket=" + Quote(cs.Server) : "host=" + Quote(cs.Server) + "\nport=" + cs.Port) + "\nssl-mode=DISABLED\n# synthetic-private-config-marker\n");
        System.IO.File.SetUnixFileMode(cfg, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await using var admin = new MySqlConnection(adminString); await admin.OpenAsync();
        async Task Exec(string sql) { await using var cmd = new MySqlCommand(sql, admin); await cmd.ExecuteNonQueryAsync(); }
        string Connection(string database) => new MySqlConnectionStringBuilder(adminString) { Database = database }.ConnectionString;
        await Exec($"CREATE USER '{recoveryUser}'@'localhost' IDENTIFIED BY '{cs.Password}'; GRANT ALL PRIVILEGES ON *.* TO '{recoveryUser}'@'localhost';");
        await Exec($"CREATE DATABASE `{sourceDb}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin; CREATE DATABASE `{targetDb}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin;");
        try
        {
            await SchemaMigrator.ApplyAsync(Connection(sourceDb));
            var topics = new TopicService(Connection(sourceDb), new ManagedAttachmentStore(source));
            var composition = new CompositionService(Connection(sourceDb));
            var episodes = new EpisodeService(Connection(sourceDb));
            var voice = Convert.FromBase64String("UklGRiYAAABXQVZFZm10IBAAAAABAAEAQB8AAEAfAAABAAgAZGF0YQIAAACAgA==");
            var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aP8sAAAAASUVORK5CYII=");
            var all = new List<Guid>();
            for (var i = 0; i < 9; i++)
            {
                var item = (await topics.CreateAsync(new("incoming " + i, null, "prepared " + i, "sender / channel", "telegram:backup:" + i,
                    i == 0 ? [new("voice.wav", "audio/wav", AttachmentKind.OriginalVoice, new MemoryStream(voice)), new("photo.png", "image/png", AttachmentKind.OriginalImage, new MemoryStream(image))] : null))).Topic;
                item = await topics.SaveAsync(item.Id, new(item.Revision, "human original " + i, "title " + i, "# edited prepared " + i)); all.Add(item.Id);
                if (i == 2) await composition.FileDuplicateAsync(item.Id, item.Revision, SystemFolder.Duplicates, all[0]);
                else if (i < 4 || i >= 7) await composition.MoveToFolderAsync(item.Id, item.Revision,
                    i switch { 1 => SystemFolder.Review, 3 => SystemFolder.ParsingErrors, _ => SystemFolder.Inbox });
            }
            var inbox = (await composition.GetFolderAsync(SystemFolder.Inbox)).Select(t => t.Id).ToArray();
            var savedInboxOrder = inbox.Reverse().ToArray();
            await composition.ReorderInboxAsync(inbox, savedInboxOrder);
            var current = await episodes.CreateCurrentAsync((await episodes.GetCurrentAsync()).Generation);
            for (var i = 4; i <= 5; i++)
            {
                var t = (await topics.GetAsync(all[i]))!;
                await composition.MoveToEpisodeAsync(t.Id, t.Revision, (await episodes.GetAsync(current.Episode.Id))!);
            }
            var contents = await composition.GetEpisodeAsync(current.Episode.Id);
            await composition.ReorderAsync(contents.Episode, contents.Topics.Reverse().Select(t => t.Id).ToArray());
            var old = (await episodes.GetAsync(current.Episode.Id))!;
            await episodes.SaveAsync(old.Id, new(old.Revision, new DateOnly(2026, 1, 1), "historical", true));
            var fresh = await episodes.CreateCurrentAsync((await episodes.GetCurrentAsync()).Generation);
            var last = (await topics.GetAsync(all[6]))!;
            await composition.MoveToEpisodeAsync(last.Id, last.Revision, fresh.Episode);
            await Exec($"INSERT INTO `{sourceDb}`.TelegramPollState VALUES (42,1234); INSERT INTO `{sourceDb}`.TelegramUpdates(BotId,UpdateId,Payload,Outcome) VALUES(42,1233,'private payload','accepted'); INSERT INTO `{sourceDb}`.PreparationStages VALUES ('{all[0]}','Extraction','{new string('A',64)}','{{\"evidence\":\"retained\"}}','{Guid.NewGuid()}',UTC_TIMESTAMP(6)); CREATE TABLE `{sourceDb}`.FutureTechnicalTable(Id INT PRIMARY KEY,Payload VARBINARY(16)); INSERT INTO `{sourceDb}`.FutureTechnicalTable VALUES (1,0x00FF0127);");
            // Unknown future tables, Quartz rows/schema, all Telegram tables and intermediates
            // must survive, not merely the subset interpreted by the backend APIs.
            await Exec($"INSERT INTO `{sourceDb}`.QRTZ_CALENDARS VALUES ('RadioManager','backup-calendar',0x00FF1234); INSERT INTO `{sourceDb}`.QRTZ_LOCKS VALUES ('RadioManager','TRIGGER_ACCESS');");
            var completionId = Guid.NewGuid();
            await Exec($"INSERT INTO `{sourceDb}`.TelegramOrigins VALUES ('telegram:backup:0',42,-100,7,9,'presenter'); INSERT INTO `{sourceDb}`.ProcessingCompletions(AttemptId,TopicId,SourceUniqueId,Title,FinalFolder) VALUES ('{completionId}','{all[0]}','telegram:backup:0','reported','Inbox'); INSERT INTO `{sourceDb}`.TelegramCompletionDelivery(AttemptId,BotId,State,ResponseMessageId,ResponseChatId) VALUES ('{completionId}',42,'Sent',777,-100);");
            var before = await Snapshot(Connection(sourceDb));
            var originals = new Dictionary<Guid, Topic>();
            foreach (var id in all) originals[id] = (await topics.GetAsync(id))!;
            var episodeBefore = await episodes.ListAsync(); var currentBefore = await episodes.GetCurrentAsync();
            await Tool("backup", sourceDb, source, artifact, true);
            await Tool("verify", sourceDb, source, artifact, true);
            Check(System.IO.File.GetUnixFileMode(artifact).HasFlag(UnixFileMode.UserRead) && (System.IO.File.GetUnixFileMode(artifact) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0, "private artifact");
            Check(!Directory.GetFiles(artifact, "*", SearchOption.AllDirectories).Any(p => System.IO.File.ReadAllBytes(p).AsSpan().IndexOf(Encoding.UTF8.GetBytes("synthetic-private-config-marker")) >= 0 || System.IO.File.ReadAllBytes(p).AsSpan().IndexOf(Encoding.UTF8.GetBytes(cs.Password)) >= 0), "configuration absent from artifact");
            await Tool("restore", targetDb, target, artifact, true);
            Check(before == await Snapshot(Connection(targetDb)), "every table's schema and row checksum roundtrip");
            var reopened = new TopicService(Connection(targetDb), new ManagedAttachmentStore(target));
            foreach (var id in all)
            {
                var actual = (await reopened.GetAsync(id))!; var expected = originals[id];
                Check(actual with { Attachments = expected.Attachments } == expected && actual.Attachments.SequenceEqual(expected.Attachments), "all topic fields identity location revision and metadata");
                foreach (var attachment in actual.Attachments)
                {
                    await using var bytes = await reopened.OpenAttachmentAsync(id, attachment.Id);
                    Check(Convert.ToHexString(await SHA256.HashDataAsync(bytes)) == attachment.Sha256, "restored original bytes");
                }
            }
            Check((await new EpisodeService(Connection(targetDb)).ListAsync()).SequenceEqual(episodeBefore) && await new EpisodeService(Connection(targetDb)).GetCurrentAsync() == currentBefore, "fresh service current and history");
            var restoredComposition = new CompositionService(Connection(targetDb));
            Check((await restoredComposition.GetEpisodeAsync(old.Id)).Topics.Select(t => t.Id).SequenceEqual(new[] { all[5], all[4] }), "historical ordering");
            Check((await restoredComposition.GetFolderAsync(SystemFolder.Inbox)).Select(t => t.Id).SequenceEqual(savedInboxOrder), "shared Inbox order after offline MySQL restore");
            Check((await restoredComposition.GetDuplicateTargetsAsync(all[2])).Single().Id == all[0], "duplicate target after offline MySQL restore");
            var repeated = await reopened.CreateAsync(new("replacement", "replacement", "replacement", "other", "telegram:backup:0"));
            Check(!repeated.Created && repeated.Topic.Id == all[0], "delivery knowledge retained");
            pass("offline full-schema backup and real MySQL/managed-original roundtrip; fresh-service fields, episodes, order, repeat delivery");

            await using (var writer = new MySqlConnection(Connection(sourceDb)))
            {
                await writer.OpenAsync(); await using var tx = await writer.BeginTransactionAsync();
                await using var held = new MySqlCommand("SELECT Id FROM Topics LIMIT 1 FOR UPDATE", writer, tx); await held.ExecuteScalarAsync();
                await Tool("backup", sourceDb, source, Path.Combine(root, "active-transaction"), false);
                Check(!Directory.Exists(Path.Combine(root, "active-transaction")), "outstanding transaction rejected before artifact");
                await tx.RollbackAsync();
            }
            await Exec("SET GLOBAL event_scheduler=ON");
            try { await Tool("backup", sourceDb, source, Path.Combine(root, "active-events"), false); }
            finally { await Exec("SET GLOBAL event_scheduler=OFF"); }
            Check(!Directory.Exists(Path.Combine(root, "active-events")), "event scheduler rejected before artifact");
            await Tool("backup", sourceDb, source, artifact, false); // Existing artifact never overwritten.
            await Tool("restore", targetDb, Path.Combine(root, "occupied-db"), artifact, false);
            Check(!Directory.Exists(Path.Combine(root, "occupied-db")), "occupied DB rejected before file creation");
            await Exec($"DROP DATABASE `{targetDb}`; CREATE DATABASE `{targetDb}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin;");
            await Tool("restore", targetDb, target, artifact, false);
            var emptyExisting = Path.Combine(root, "existing-empty"); Directory.CreateDirectory(emptyExisting);
            await Tool("restore", targetDb, emptyExisting, artifact, false);
            var blob = Directory.GetFiles(Path.Combine(artifact, "files")).First(); var data = await System.IO.File.ReadAllBytesAsync(blob);
            System.IO.File.Delete(blob); await Rejected("missing blob"); await System.IO.File.WriteAllBytesAsync(blob, data);
            await System.IO.File.WriteAllBytesAsync(blob, [1]); await Rejected("truncated blob");
            await System.IO.File.WriteAllBytesAsync(blob, data.Select(b => (byte)(b ^ 1)).ToArray()); await Rejected("changed blob");
            await System.IO.File.WriteAllBytesAsync(blob, data);
            System.IO.File.Delete(blob); System.IO.File.CreateSymbolicLink(blob, Directory.GetFiles(source).First()); await Rejected("symlink blob"); System.IO.File.Delete(blob); await System.IO.File.WriteAllBytesAsync(blob, data);
            var sql = Path.Combine(artifact, "database.sql"); var sqlData = await System.IO.File.ReadAllBytesAsync(sql); await System.IO.File.AppendAllTextAsync(sql, "corrupt"); await Rejected("corrupt SQL"); await System.IO.File.WriteAllBytesAsync(sql, sqlData);
            var complete = Path.Combine(artifact, "COMPLETE"); var completeData = await System.IO.File.ReadAllBytesAsync(complete); System.IO.File.Delete(complete); await Rejected("incomplete marker"); await System.IO.File.WriteAllBytesAsync(complete, completeData);
            var manifestPath = Path.Combine(artifact, "manifest.json"); var originalManifest = await System.IO.File.ReadAllBytesAsync(manifestPath);
            var malformed = JsonNode.Parse(originalManifest)!.AsObject(); malformed["Files"]!["../escape.blob"] = JsonNode.Parse("{\"Length\":0,\"Sha256\":\"" + new string('0',64) + "\"}");
            await System.IO.File.WriteAllTextAsync(manifestPath, malformed.ToJsonString()); await System.IO.File.WriteAllTextAsync(complete, Convert.ToHexString(SHA256.HashData(await System.IO.File.ReadAllBytesAsync(manifestPath))).ToLowerInvariant()); await Rejected("unsafe manifest path");
            await System.IO.File.WriteAllBytesAsync(manifestPath, originalManifest); await System.IO.File.WriteAllBytesAsync(complete, completeData);
            var configData = await System.IO.File.ReadAllTextAsync(cfg);
            await System.IO.File.AppendAllTextAsync(cfg, "\n[mysqldump]\nno-data=true\n");
            await Tool("backup", sourceDb, source, Path.Combine(root, "filtered"), false);
            Check(!Directory.Exists(Path.Combine(root, "filtered")), "export-filter config rejected before artifact");
            await System.IO.File.WriteAllTextAsync(cfg, configData);
            System.IO.File.SetUnixFileMode(cfg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            await Tool("backup", sourceDb, source, Path.Combine(root, "public-config"), false);
            System.IO.File.SetUnixFileMode(cfg, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            // Source-file failure cannot publish COMPLETE and never changes source metadata.
            var sourceBlob = Directory.GetFiles(source).First(); var sourceData = await System.IO.File.ReadAllBytesAsync(sourceBlob); System.IO.File.Delete(sourceBlob);
            var failed = Path.Combine(root, "failed"); await Tool("backup", sourceDb, source, failed, false); Check(!System.IO.File.Exists(Path.Combine(failed, "COMPLETE")), "failed backup incomplete"); await System.IO.File.WriteAllBytesAsync(sourceBlob, sourceData);
            var interrupted = Path.Combine(root, "interrupted");
            using (var p = Start("backup", sourceDb, source, interrupted))
            {
                var limit = DateTime.UtcNow.AddSeconds(20);
                while (!System.IO.File.Exists(Path.Combine(interrupted, "database.sql")) && !p.HasExited && DateTime.UtcNow < limit) await Task.Delay(1);
                Check(!p.HasExited, "backup interruption boundary"); p.Kill(entireProcessTree: true); await p.WaitForExitAsync();
            }
            Check(!System.IO.File.Exists(Path.Combine(interrupted, "COMPLETE")), "killed backup incomplete");
            Check(before == await Snapshot(Connection(sourceDb)), "source database unchanged by backup failures");
            foreach (var a in originals[all[0]].Attachments) Check(Convert.ToHexString(SHA256.HashData(await System.IO.File.ReadAllBytesAsync(Path.Combine(source, a.Id.ToString("N") + ".blob")))) == a.Sha256, "source originals untouched");
            pass("recovery rejects occupied targets, existing artifacts, missing/changed/truncated files, corrupt SQL, symlinks, traversal and incomplete/interrupted exports; source retained");

            async Task Rejected(string name)
            {
                var invalidTarget = Path.Combine(root, "invalid-" + Guid.NewGuid().ToString("N"));
                await Tool("restore", targetDb, invalidTarget, artifact, false); Check(!Directory.Exists(invalidTarget), name + " rejected before target changes");
                Check(await Snapshot(Connection(targetDb)) == "", name + " empty database unchanged");
            }
        }
        finally
        {
            MySqlConnection.ClearAllPools();
            await Exec($"DROP DATABASE `{sourceDb}`; DROP DATABASE `{targetDb}`; DROP USER '{recoveryUser}'@'localhost';");
            Directory.Delete(root, true);
        }
        Process Start(string action, string database, string files, string backup)
        {
            var start = new ProcessStartInfo("python3") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add(Path.Combine(repo, "tools", "offline-recovery.py")); start.ArgumentList.Add(action);
            start.Environment["RM_RECOVERY_OFFLINE"] = "all-writers-stopped"; start.Environment["RM_RECOVERY_RESTORE"] = "empty-disposable-target";
            start.Environment["RM_RECOVERY_DATABASE"] = database; start.Environment["RM_RECOVERY_ATTACHMENTS"] = files;
            start.Environment["RM_RECOVERY_ARTIFACT"] = backup; start.Environment["RM_RECOVERY_CLIENT_CONFIG"] = cfg; start.Environment["RM_RECOVERY_MYSQL_BIN"] = Path.Combine(bin, "bin");
            return Process.Start(start)!;
        }
        async Task Tool(string action, string database, string files, string backup, bool success)
        {
            using var p = Start(action, database, files, backup); var stdout = p.StandardOutput.ReadToEndAsync(); var stderr = p.StandardError.ReadToEndAsync(); await p.WaitForExitAsync();
            var output = await stdout + await stderr;
            Check(!output.Contains(cs.Password) && !p.StartInfo.ArgumentList.Any(a => a.Contains(cs.Password)), "credentials absent from output and arguments");
            Check((p.ExitCode == 0) == success, action + " expected " + success + ": " + output);
        }
    }
    static async Task<string> Snapshot(string connectionString)
    {
        await using var c = new MySqlConnection(connectionString); await c.OpenAsync();
        var names = new List<string>(); await using (var cmd = new MySqlCommand("SHOW TABLES", c)) await using (var r = await cmd.ExecuteReaderAsync()) while (await r.ReadAsync()) names.Add(r.GetString(0));
        var result = new StringBuilder();
        foreach (var name in names.Order(StringComparer.Ordinal))
        {
            await using (var cmd = new MySqlCommand($"SHOW CREATE TABLE `{name}`", c)) await using (var r = await cmd.ExecuteReaderAsync()) { await r.ReadAsync(); // mysqldump makes inherited utf8mb4 column charsets explicit; equivalent DDL.
                result.Append(r.GetString(1).Replace(" CHARACTER SET utf8mb4", "")); }
            await using (var cmd = new MySqlCommand($"CHECKSUM TABLE `{name}` EXTENDED", c)) await using (var r = await cmd.ExecuteReaderAsync()) { await r.ReadAsync(); result.Append(r.GetValue(1)); }
        }
        return result.ToString();
    }
    static void Check(bool value, string name) { if (!value) throw new Exception("Recovery assertion: " + name); }
}
