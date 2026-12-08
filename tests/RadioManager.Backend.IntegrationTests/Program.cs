using System.Diagnostics;
using System.Text;
using MySqlConnector;
using RadioManager.Backend;

if (Environment.GetEnvironmentVariable("RADIOMANAGER_EXTRACTION_REPLAY") is { } replayPath)
{ try { await ExtractionDiagnostic.Replay(replayPath); } catch (Exception ex) { Console.Error.WriteLine($"Replay failed: {ex.GetType().Name}; details suppressed."); Environment.ExitCode = 1; } return; }
var adminString = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_MYSQL") ?? throw new InvalidOperationException("Set RADIOMANAGER_TEST_MYSQL to an isolated MySQL server admin connection.");
if (Environment.GetEnvironmentVariable("RADIOMANAGER_VECTOR_ONLY") == "1")
{ await VectorTests.Run(adminString); await HybridPreparationTests.Run(adminString, new Uri(Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_QDRANT")!)); return; }
if (Environment.GetEnvironmentVariable("RADIOMANAGER_BACKUP_ONLY") == "1")
{ await BackupTests.Run(adminString, message => Console.WriteLine("PASS " + message)); return; }
if (Environment.GetEnvironmentVariable("RADIOMANAGER_IMAGE_DIAGNOSTIC") == "1")
{ try { await ImageDiagnostic.Run(adminString); } catch { Console.Error.WriteLine("Image diagnostic failed; details suppressed."); Environment.ExitCode = 1; } return; }
if (Environment.GetEnvironmentVariable("RADIOMANAGER_EXTRACTION_DIAGNOSTIC") == "1")
{ try { await ExtractionDiagnostic.Run(adminString); } catch (Exception ex) { Console.Error.WriteLine($"Diagnostic failed: {ex.GetType().Name}; details suppressed."); Environment.ExitCode = 1; } return; }
if (Environment.GetEnvironmentVariable("RADIOMANAGER_LIVE_SMOKE") == "1")
{ try { await LivePreparationSmoke.Run(adminString); } catch (Exception ex) { Console.Error.WriteLine($"Live smoke failed: {ex.GetType().Name}; details suppressed."); Environment.ExitCode = 1; } return; }
if (Environment.GetEnvironmentVariable("RADIOMANAGER_RUNNER_ONLY") == "1" && args.Length == 0)
{ await RunnerTests.Run(adminString, message => Console.WriteLine("PASS " + message)); return; }
if (args.Length > 0)
{
    if (args[0] == "--runner-child") { await RunnerTests.Child(adminString, args[1], args[2], args[3]); return; }
    if (args[0] == "--preparation-interrupt")
    {
        await PreparationTests.Child(adminString, args[1], Guid.Parse(args[2]), args[3]); return;
    }
    if (args[0] == "--processing-recover")
    {
        var attempt = await new ProcessingService(adminString).TryClaimAsync(Guid.Parse(args[2]), TimeSpan.FromSeconds(30));
        Check(attempt is not null, "fresh-process recovery");
        return;
    }
    if (args[0] == "--composition-reopen")
    {
        var contents = await new CompositionService(adminString).GetEpisodeAsync(Guid.Parse(args[2]));
        Check(contents.Topics.Count == int.Parse(args[3]) && contents.Topics.All(t => t.Location.EpisodeId == contents.Episode.Id), "fresh-process ordered contents");
        return;
    }
    if (args[0] == "--episode-current")
    {
        var current = await new EpisodeService(adminString).GetCurrentAsync();
        Check(current.Episode?.Id == Guid.Parse(args[2]) && current.Episode.IsCurrent, "fresh-process persisted current identity");
        return;
    }
    if (args[0] == "--episode-reopen")
    {
        var episodes = new EpisodeService(adminString);
        var historical = await episodes.GetAsync(Guid.Parse(args[2]));
        Check(historical is { IsCurrent: false, Aired: true }, "fresh-process historical identity");
        Check((await episodes.GetCurrentAsync()).Episode is null, "fresh-process virtual successor");
        return;
    }
    var childService = new TopicService(adminString, new ManagedAttachmentStore(args[1]));
    if (args[0] == "--interrupt")
        await childService.CreateAsync(new("interrupted", null, "", "test", "interrupted", [File("retained"), new("blocked", "application/octet-stream", AttachmentKind.Attachment, new BlockingStream(args[2]))]));
    else
    {
        var item = await childService.GetAsync(Guid.Parse(args[2]));
        Check(item?.OriginalContent == "edited original" && item.Attachments.Count == 3, "fresh-process persisted fields");
        using var content = await childService.OpenAttachmentAsync(item!.Id, item.Attachments.Single(a => a.FileName == "voice.ogg").Id);
        Check(await Text(content) == "original voice", "fresh-process original bytes");
    }
    return;
}
var database = "rmtest_" + Guid.NewGuid().ToString("N");
var root = Path.Combine(Path.GetTempPath(), "rm-files-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var builder = new MySqlConnectionStringBuilder(adminString) { Database = database };
var connectionString = builder.ConnectionString;
await using var admin = new MySqlConnection(adminString);
await admin.OpenAsync();
await Execute(admin, $"CREATE DATABASE `{database}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin");
var passed = 0;
try
{
    Console.WriteLine("MySQL " + await Scalar(admin, "SELECT VERSION()"));
    // Start with the exact original schema and a pre-existing unaired episode.
    await using (var legacy = new MySqlConnection(connectionString))
    {
        await legacy.OpenAsync();
        using var stream = typeof(SchemaMigrator).Assembly.GetManifestResourceStream("RadioManager.Backend.Migrations.001_initial.sql")!;
        using var reader = new StreamReader(stream);
        var initial = await reader.ReadToEndAsync();
        Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(initial))) == "C6D1B1B85829CBED9E04E1F5D2EA9FFE9DAB622760D4F2F9D2503BE54118822E", "immutable original migration checksum");
        foreach (var statement in initial.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) await Execute(legacy, statement);
        await Execute(legacy, "CREATE TABLE SchemaVersions (Version INT PRIMARY KEY,Sha256 CHAR(64) NOT NULL) ENGINE=InnoDB");
        await Execute(legacy, "INSERT INTO SchemaVersions VALUES (1,@hash)", ("hash", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(initial)))));
        await Execute(legacy, "INSERT INTO Episodes (Id,Theme) VALUES ('00000000-0000-0000-0000-000000000001','legacy')");
    }
    await SchemaMigrator.ApplyAsync(connectionString);
    await SchemaMigrator.ApplyAsync(connectionString);
    await using var sql = new MySqlConnection(connectionString);
    await sql.OpenAsync();
    // Simulate interruption after DDL and before the version record.
    await Execute(sql, "DELETE FROM SchemaVersions");
    await SchemaMigrator.ApplyAsync(connectionString);
    var versions = typeof(SchemaMigrator).Assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal))
        .Select(n => int.Parse(n.Split('.')[^2].Split('_')[0], System.Globalization.CultureInfo.InvariantCulture)).Order().ToArray();
    Check(versions.Contains(16) && versions.Contains(17) && versions.Contains(18) && versions.Contains(19) && (string?)await Scalar(sql, "SELECT GROUP_CONCAT(Version ORDER BY Version) FROM SchemaVersions") == string.Join(',', versions),
        "every declared schema version, including 016–019, is recorded exactly once after rerun");
    Pass("versioned repeatable schema");
    // A small bounded pool also guards against opening a second connection while retaining the first.
    var serviceString = new MySqlConnectionStringBuilder(connectionString) { MaximumPoolSize = 4 }.ConnectionString;
    Check((string?)await Scalar(sql, "SELECT Theme FROM Episodes WHERE Id='00000000-0000-0000-0000-000000000001'") == "legacy",
        "migration preserves existing editorial data");
    ITeamAccessStore OpenAccess(TeamAccess seed) => new SqlTeamAccessStore(serviceString, seed);
    await TeamAccessStoreTests.RunAsync(OpenAccess, (passed, message) => { Check(passed, message); Pass(message); });
    await SchemaMigrator.ApplyAsync(connectionString);
    Check(!(await OpenAccess(TeamAccessStoreTests.Bootstrap).ReadAsync()).Approves("second@example.test"), "migration rerun preserves configured revocation");
    Pass("migration rerun preserves configured revocation");
    try
    {
        await using var transfer = await CloudMigration.PrepareAsync(serviceString, root);
        throw new Exception("Editorial migration accepted SQL team access state.");
    }
    catch (InvalidOperationException ex) when (ex.Message.StartsWith("Team access must be reconciled separately", StringComparison.Ordinal))
    { Pass("editorial migration refuses to transfer or drop configured access decisions"); }
    if (Environment.GetEnvironmentVariable("RADIOMANAGER_TEAM_ACCESS_ONLY") == "1") return;
    if (Environment.GetEnvironmentVariable("RADIOMANAGER_FIDELITY_ONLY") == "1")
    { await FidelityTests.Run(serviceString, root, Pass); return; }
    if (Environment.GetEnvironmentVariable("RADIOMANAGER_VOICE_ONLY") == "1")
    { await VoicePreparationTests.Run(serviceString, root, Pass); return; }
    if (Environment.GetEnvironmentVariable("RADIOMANAGER_PROCESSING_ONLY") == "1")
    { await ProcessingTests.Run(connectionString, root, Pass); return; }
    if (Environment.GetEnvironmentVariable("RADIOMANAGER_IMAGES_ONLY") == "1")
    { await ImagePreparationTests.Run(serviceString, root, Pass); return; }
    var service = new TopicService(serviceString, new ManagedAttachmentStore(root));
    var deliveries = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => service.CreateAsync(new("original context", null, "markdown", "human source", "telegram:concurrent:1", [File("voice.ogg", "original voice", AttachmentKind.OriginalVoice), File("image.png", "image bytes", AttachmentKind.OriginalImage), File("../../outside", "ordinary")]))));
    Check(deliveries.Count(r => r.Created) == 1 && deliveries.Select(r => r.Topic.Id).Distinct().Count() == 1, "atomic concurrent dedup");
    var topic = deliveries[0].Topic;
    Check(topic.Location == new TopicLocation(SystemFolder.RawInput, null, null), "raw location");
    Check(Convert.ToInt32(await Scalar(sql, "SELECT COUNT(*) FROM Topics")) == 1 && Convert.ToInt32(await Scalar(sql, "SELECT COUNT(*) FROM TopicAttachments")) == 3 && Directory.GetFiles(root).Length == 3, "no duplicate files or rows");
    var duplicate = await service.CreateAsync(new("replacement", "replacement", "replacement", "other", "telegram:concurrent:1", [new("ignored", "x", AttachmentKind.Attachment, new ThrowingStream())]));
    Check(!duplicate.Created && duplicate.Topic.OriginalContent == "original context", "duplicate never consumes or replaces original"); Pass("16 concurrent deliveries, single attachment set, ignored repeat");
    var absent = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => service.CreateAsync(new("null", null, "", "source", i % 2 == 0 ? null : ""))));
    Check(absent.All(r => r.Created && r.Topic.SourceUniqueId is null) && absent.Select(r => r.Topic.Id).Distinct().Count() == 4, "multiple absent ids"); Pass("NULL and empty delivery identifiers");
    var edits = await Task.WhenAll(Enumerable.Range(0, 2).Select(async i =>
    {
        try { await service.SaveAsync(topic.Id, new(topic.Revision, "edited original", "title " + i, "saved markdown")); return true; }
        catch (EditorialConflictException) { return false; }
    }));
    Check(edits.Count(x => x) == 1, "one concurrent edit wins");
    topic = (await service.GetAsync(topic.Id))!;
    Check(topic.Revision == 2 && topic.Location.Folder == SystemFolder.RawInput && topic.Attachments.Count == 3, "save location and originals unchanged");
    using (var bytes = await service.OpenAttachmentAsync(topic.Id, topic.Attachments.Single(a => a.FileName == "voice.ogg").Id)) Check(await Text(bytes) == "original voice", "original preservation");
    await Throws<KeyNotFoundException>(() => service.OpenAttachmentAsync(absent[0].Topic.Id, topic.Attachments[0].Id));
    Pass("optimistic edit conflict, original preservation, scoped attachment access");
    await Child("--reopen", root, topic.Id.ToString(), connectionString); Pass("retrieval after reopening in a fresh process");
    foreach (var folder in new[] { "AI Processing", "Inbox", "Review", "Duplicates", "Parsing Errors" })
    {
        await Execute(sql, "UPDATE TopicLocations SET Folder=@folder WHERE TopicId=@id", ("folder", folder), ("id", topic.Id.ToString()));
        topic = (await service.GetAsync(topic.Id))!;
        if (folder == "AI Processing")
            await Throws<EditingProhibitedException>(() => service.SaveAsync(topic.Id, new(topic.Revision, "forbidden", "forbidden", "forbidden")));
        else
        {
            var saved = await service.SaveAsync(topic.Id, new(topic.Revision, topic.OriginalContent, topic.Title, topic.FinalContent));
            Check(saved.Location == topic.Location, "save preserves duplicate disposition/location"); topic = saved;
        }
    }
    Pass("all six exact folders; AI edit rejection; saves retain disposition");
    // A concurrent direct location update holds the same row lock used by the edit check.
    await using (var moverConnection = new MySqlConnection(connectionString))
    {
        await moverConnection.OpenAsync(); await using var move = await moverConnection.BeginTransactionAsync();
        await using var moving = new MySqlCommand("UPDATE TopicLocations SET Folder='AI Processing' WHERE TopicId=@id", moverConnection, move);
        moving.Parameters.AddWithValue("id", topic.Id.ToString()); await moving.ExecuteNonQueryAsync();
        var saving = service.SaveAsync(topic.Id, new(topic.Revision, "blocked", null, ""));
        await Task.Delay(150); Check(!saving.IsCompleted, "edit waits on location lock");
        await move.CommitAsync(); await Throws<EditingProhibitedException>(() => saving);
    }
    Pass("location check serialized against concurrent move");
    await Throws<MySqlException>(() => Execute(sql, "INSERT INTO TopicLocations (TopicId,Folder) VALUES (@id,'Inbox')", ("id", topic.Id.ToString())));
    await Throws<MySqlException>(() => Execute(sql, "UPDATE TopicLocations SET Folder='Other' WHERE TopicId=@id", ("id", topic.Id.ToString())));
    await Throws<MySqlException>(() => Execute(sql, "UPDATE TopicLocations SET Folder=NULL WHERE TopicId=@id", ("id", topic.Id.ToString())));
    var episode = Guid.NewGuid().ToString();
    await Execute(sql, "INSERT INTO Episodes (Id,Theme) VALUES (@id,NULL)", ("id", episode));
    Check(await Scalar(sql, "SELECT Theme FROM Episodes WHERE Id=@id", ("id", episode)) is DBNull, "null theme");
    await Execute(sql, "UPDATE Episodes SET Theme='' WHERE Id=@id", ("id", episode));
    Check((string)(await Scalar(sql, "SELECT Theme FROM Episodes WHERE Id=@id", ("id", episode)))! == "", "empty theme");
    await Execute(sql, "UPDATE TopicLocations SET Folder=NULL,EpisodeId=@episode,EpisodeOrder=0 WHERE TopicId=@id", ("episode", episode), ("id", topic.Id.ToString()));
    var historical = await service.SaveAsync(topic.Id, new(topic.Revision, "history", "history", "history"));
    Check(historical.Location == new TopicLocation(null, Guid.Parse(episode), 0), "episode reference/order retained");
    await Throws<MySqlException>(() => Execute(sql, "UPDATE TopicLocations SET Folder=NULL,EpisodeId=@episode,EpisodeOrder=0 WHERE TopicId=@id", ("episode", episode), ("id", absent[0].Topic.Id.ToString())));
    Pass("single location, valid folder/episode shape, unique episode order and null/empty theme");
    var beforeRows = Convert.ToInt32(await Scalar(sql, "SELECT COUNT(*) FROM Topics"));
    var beforeMetadata = Convert.ToInt32(await Scalar(sql, "SELECT COUNT(*) FROM TopicAttachments"));
    await Throws<IOException>(() => service.CreateAsync(new("failure", null, "", "test", "stream-failure", [File("first"), new("second", "x", AttachmentKind.Attachment, new ThrowingStream())])));
    Check(Convert.ToInt32(await Scalar(sql, "SELECT COUNT(*) FROM Topics")) == beforeRows && Convert.ToInt32(await Scalar(sql, "SELECT COUNT(*) FROM TopicAttachments")) == beforeMetadata, "stream failure rolls back all metadata");
    await Execute(sql, "CREATE TRIGGER RejectAttachment BEFORE INSERT ON TopicAttachments FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='test rejection'");
    try { await Throws<MySqlException>(() => service.CreateAsync(new("failure", null, "", "test", "database-failure", [File("first")]))); }
    finally { await Execute(sql, "DROP TRIGGER RejectAttachment"); }
    Check(Convert.ToInt32(await Scalar(sql, "SELECT COUNT(*) FROM Topics")) == beforeRows, "database failure rolls back topic");
    Pass("stream and database failure after file writes leave no committed metadata");
    var marker = Path.Combine(root, "interrupt-marker");
    using (var process = StartChild("--interrupt", root, marker, connectionString))
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!System.IO.File.Exists(marker) && !process.HasExited && DateTime.UtcNow < deadline) await Task.Delay(50);
        Check(System.IO.File.Exists(marker), "interrupted create reached file boundary");
        process.Kill(entireProcessTree: true); await process.WaitForExitAsync();
    }
    // Reopening a connection after process termination observes rollback.
    Check(Convert.ToInt32(await Scalar(sql, "SELECT COUNT(*) FROM Topics WHERE SourceUniqueId='interrupted'")) == 0, "process interruption rolls back");
    await service.CreateAsync(new("retry", null, "", "test", "interrupted", [File("retry")]));
    foreach (var r in deliveries[0].Topic.Attachments) { using var content = await service.OpenAttachmentAsync(topic.Id, r.Id); Check(content.Length == r.ByteLength, "committed originals survive failures"); }
    Pass("hard process interruption, safe retry, committed file preservation");
    await EpisodeTests.Run(connectionString, () => Pass("episode lifecycle integration"));
    var persistedHistory = (await new EpisodeService(connectionString).ListAsync()).First(e => e.Aired && !e.IsCurrent);
    await Child("--episode-reopen", root, persistedHistory.Id.ToString(), connectionString);
    var episodeService = new EpisodeService(connectionString);
    var durableCurrent = await episodeService.CreateCurrentAsync((await episodeService.GetCurrentAsync()).Generation);
    await Child("--episode-current", root, durableCurrent.Episode.Id.ToString(), connectionString);
    await CompositionTests.Run(connectionString, root, Pass);
    await ProcessingTests.Run(connectionString, root, Pass);
    await AzureNewsResearchTests.Run(Pass);
    await PreparationTests.Run(serviceString, root, Pass);
    await VoicePreparationTests.Run(serviceString, root, Pass);
    await ImagePreparationTests.Run(serviceString, root, Pass);
    await RunnerTests.Run(adminString, Pass);
    await SearchTests.Run(connectionString, root, Pass);
    await BackupTests.Run(adminString, Pass);
    Pass("episode historical identity, virtual rollover and persisted current after process restart");
    Console.WriteLine($"PASS: {passed} focused integration groups on isolated {database}; database and files removed afterwards.");
}
finally
{
    MySqlConnection.ClearAllPools();
    await Execute(admin, $"DROP DATABASE `{database}`");
    Directory.Delete(root, recursive: true);
}
void Pass(string name) { passed++; Console.WriteLine("PASS " + name); }
static void Check(bool condition, string name) { if (!condition) throw new InvalidOperationException("Assertion failed: " + name); }
static async Task Throws<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}
static IncomingAttachment File(string name, string bytes = "bytes", AttachmentKind kind = AttachmentKind.Attachment) => new(name, "application/octet-stream", kind, new MemoryStream(Encoding.UTF8.GetBytes(bytes)));
static async Task<string> Text(Stream stream) { using var reader = new StreamReader(stream); return await reader.ReadToEndAsync(); }
static async Task Execute(MySqlConnection connection, string sql, params (string, object)[] parameters)
{
    await using var command = new MySqlCommand(sql, connection); foreach (var (key, value) in parameters) command.Parameters.AddWithValue(key, value); await command.ExecuteNonQueryAsync();
}
static async Task<object?> Scalar(MySqlConnection connection, string sql, params (string, object)[] parameters)
{
    await using var command = new MySqlCommand(sql, connection); foreach (var (key, value) in parameters) command.Parameters.AddWithValue(key, value); return await command.ExecuteScalarAsync();
}
static Process StartChild(string mode, string root, string value, string connectionString)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
    start.ArgumentList.Add(mode); start.ArgumentList.Add(root); start.ArgumentList.Add(value);
    start.Environment["RADIOMANAGER_TEST_MYSQL"] = connectionString;
    return Process.Start(start)!;
}
static async Task Child(string mode, string root, string value, string connectionString)
{
    using var process = StartChild(mode, root, value, connectionString); await process.WaitForExitAsync(); Check(process.ExitCode == 0, "fresh process succeeded");
}
sealed class ThrowingStream : MemoryStream
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("Injected stream failure.");
}
sealed class BlockingStream(string marker) : MemoryStream
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await System.IO.File.WriteAllTextAsync(marker, "ready", cancellationToken);
        await Task.Delay(Timeout.Infinite, cancellationToken); return 0;
    }
}
