using System.Buffers.Binary;
using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MySqlConnector;
using RadioManager.Storage;

namespace RadioManager.Backend;

public sealed record CloudMigrationGap(string Table, long Rows, string Condition);
public sealed record CloudMigrationReport(IReadOnlyDictionary<string, long> SourceRows, IReadOnlyList<CloudMigrationGap> Gaps,
    int RuntimeRecords, int ArchivedRows, int Attachments, DateTime SnapshotUtc)
{ public bool CutoverAllowed => Gaps.Count == 0; }
public sealed record CloudLegacyCell(string Name, string SqlType, string? Value);
public sealed record CloudLegacyColumn(string Name, string SqlType);
public sealed record CloudLegacyRow(string Table, long Ordinal, IReadOnlyList<CloudLegacyCell> Cells)
{
    public string ArchiveKey => "legacy-sql:" + Table + ":" + Ordinal.ToString("D12", CultureInfo.InvariantCulture);
    public string? Text(string column) => Cells.Single(c => c.Name == column).Value;
    public string Required(string column) => Text(column) ?? throw new InvalidDataException("Required migration value is absent.");
    public long Number(string column) => long.Parse(Required(column), NumberStyles.Integer, CultureInfo.InvariantCulture);
    public Guid Id(string column) => Guid.ParseExact(Required(column), "D");
    public Guid? OptionalId(string column) => Text(column) is string text ? Guid.ParseExact(text, "D") : null;
    public DateTime Time(string column) => DateTime.SpecifyKind(DateTime.ParseExact(Required(column), "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind), DateTimeKind.Utc);
    public DateTime? OptionalTime(string column) => Text(column) is null ? null : Time(column);
}
public sealed record CloudMigrationGate(bool Ready, IReadOnlyList<CloudMigrationGap> Gaps);

/// <summary>Trusted, schema-specific conversion hook. Each nonempty Telegram/unknown operational table
/// needs per-row runtime mappings. Archiving a row alone never satisfies this gate. Implementations must
/// preserve callback/query history, origin identity, supported pending deliveries, retry state and staged originals;
/// refuse ambiguous external effects. This does not grant permission to replay Telegram requests.</summary>
public interface ICloudMySqlOperationalConverter
{
    Task ConvertAsync(CloudLegacySnapshot source, CloudMigrationSink destination, CancellationToken ct);
}

public sealed class CloudLegacySnapshot : IAsyncDisposable
{
    private readonly Dictionary<string, (FileStream File, long Count)> tables = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<CloudLegacyColumn>> columns = new(StringComparer.Ordinal);
    public DateTime SnapshotUtc { get; internal set; }
    public IReadOnlyDictionary<string, long> Counts => tables.ToDictionary(t => t.Key, t => t.Value.Count, StringComparer.Ordinal);
    public IReadOnlyDictionary<string, IReadOnlyList<CloudLegacyColumn>> Columns => columns;
    internal void Add(string table, FileStream file, long count, IReadOnlyList<CloudLegacyColumn> schema)
    { tables.Add(table, (file, count)); columns.Add(table, Array.AsReadOnly(schema.ToArray())); }
    // Enumerate a given table serially; do not enumerate the same temporary stream concurrently.
    public async IAsyncEnumerable<CloudLegacyRow> RowsAsync(string table, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!tables.TryGetValue(table, out var value)) yield break;
        value.File.Position = 0;
        for (long i = 0; i < value.Count; i++)
            yield return JsonSerializer.Deserialize<CloudLegacyRow>(await ReadFrame(value.File, ct)) ?? throw new InvalidDataException("Invalid staged SQL row.");
    }
    internal static async Task WriteFrame(FileStream file, byte[] bytes, CancellationToken ct)
    {
        if (bytes.Length > 64 * 1024 * 1024) throw new InvalidDataException("SQL migration row exceeds the safe processing bound.");
        var size = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
        await file.WriteAsync(size, ct); await file.WriteAsync(bytes, ct);
    }
    internal static async Task<byte[]> ReadFrame(FileStream file, CancellationToken ct)
    {
        var size = new byte[4]; await file.ReadExactlyAsync(size, ct); var length = BinaryPrimitives.ReadInt32LittleEndian(size);
        if (length < 0 || length > 64 * 1024 * 1024) throw new InvalidDataException("Invalid staged SQL row bound.");
        var bytes = new byte[length]; await file.ReadExactlyAsync(bytes, ct); return bytes;
    }
    public async ValueTask DisposeAsync() { foreach (var value in tables.Values) await value.File.DisposeAsync(); }
}

public sealed class CloudMigrationSink : IAsyncDisposable
{
    private readonly FileStream records = WorkspaceArchive.PrivateTemporaryFile();
    private readonly Dictionary<string, string> keys = new(StringComparer.Ordinal);
    private readonly HashSet<string> converted = new(StringComparer.Ordinal);
    private readonly List<(Guid Id, StoredBlob Info, FileStream File)> attachments = [];
    private readonly Dictionary<string, string> requiredRows = new(StringComparer.Ordinal);
    public int RuntimeRecords { get; private set; }
    public int ArchivedRows { get; private set; }
    public int AttachmentCount => attachments.Count;
    internal IReadOnlySet<string> Converted => converted;
    internal void RequireMapping(CloudLegacyRow row) => requiredRows.Add(row.ArchiveKey, RowHash(row));
    public async Task SetAsync<T>(string key, T value, CancellationToken ct = default) where T : class
    {
        if (key.StartsWith("legacy-", StringComparison.Ordinal) || key == "migration-gate") throw new ArgumentException("Reserved migration namespace.");
        await WriteRecord(key, value, ct); RuntimeRecords++;
    }
    // A receipt binds the exact retained source row to actual emitted cloud records, not merely a table count.
    public void MarkConverted(CloudLegacyRow row, params string[] runtimeKeys)
    {
        if (!requiredRows.TryGetValue(row.ArchiveKey, out var expected) || expected != RowHash(row) ||
            runtimeKeys.Length == 0 || runtimeKeys.Any(key => !keys.ContainsKey(key) || key.StartsWith("legacy-", StringComparison.Ordinal) || key == "migration-gate"))
            throw new InvalidDataException("Operational conversion receipt is not bound to source and runtime records.");
        if (row.Table.StartsWith("Telegram", StringComparison.Ordinal) && !runtimeKeys.Any(key => key.StartsWith("telegram-", StringComparison.Ordinal)))
            throw new InvalidDataException("Telegram operational rows require an actual Telegram runtime record mapping.");
        converted.Add(row.ArchiveKey);
    }
    private static string RowHash(CloudLegacyRow row) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(row)));
    public async Task AddAttachmentAsync(Guid id, Stream input, long length, string sha256, CancellationToken ct = default)
    {
        var prior = attachments.SingleOrDefault(x => x.Id == id);
        if (prior.File is not null)
        {
            if (prior.Info != new StoredBlob(length, sha256)) throw new InvalidDataException("Conflicting migrated attachment identity.");
            await WorkspaceArchive.CopyVerifiedAsync(input, Stream.Null, length, sha256, ct); return;
        }
        var file = WorkspaceArchive.PrivateTemporaryFile();
        try
        {
            if (id == Guid.Empty || length < 0 || length > WorkspaceArchive.MaximumAttachmentBytes) throw new InvalidDataException("Invalid migrated attachment metadata.");
            await WorkspaceArchive.CopyVerifiedAsync(input, file, length, sha256, ct); file.Position = 0;
            attachments.Add((id, new(length, sha256), file));
        }
        catch { await file.DisposeAsync(); throw; }
    }
    internal async Task ArchiveAsync(CloudLegacyRow row, CancellationToken ct)
    { await WriteRecord(row.ArchiveKey, row, ct); ArchivedRows++; }
    internal Task CatalogAsync(CloudLegacySnapshot snapshot, CancellationToken ct)
        => WriteRecord("legacy-catalog", new { Format = 1, snapshot.SnapshotUtc, Tables = snapshot.Counts, snapshot.Columns }, ct);
    internal Task SetGateAsync(CloudMigrationGate gate, CancellationToken ct) => WriteRecord("migration-gate", gate, ct);
    private async Task WriteRecord<T>(string key, T value, CancellationToken ct) where T : class
    {
        if (!Regex.IsMatch(key, "^[A-Za-z0-9_.:~-]{1,256}$", RegexOptions.CultureInvariant) || !keys.TryAdd(key, key + ":" + Guid.NewGuid().ToString("N")))
            throw new InvalidDataException("Invalid or duplicate converted cloud key.");
        if (keys.Count > WorkspaceArchive.MaximumEntries) throw new InvalidDataException("Converted record count exceeds the archive bound.");
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        await CloudLegacySnapshot.WriteFrame(records, JsonSerializer.SerializeToUtf8Bytes(new WorkspaceArchiveRecord(key, keys[key], payload)), ct);
    }
    internal async IAsyncEnumerable<WorkspaceArchiveRecord> RecordsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        records.Position = 0;
        for (var i = 0; i < keys.Count; i++) yield return JsonSerializer.Deserialize<WorkspaceArchiveRecord>(await CloudLegacySnapshot.ReadFrame(records, ct))!;
    }
    internal async IAsyncEnumerable<WorkspaceArchiveAttachment> AttachmentsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var (id, info, file) in attachments)
        {
            ct.ThrowIfCancellationRequested();
            yield return new(id, info.ByteLength, info.Sha256, token =>
            { token.ThrowIfCancellationRequested(); file.Position = 0; return Task.FromResult<Stream>(new NonOwningStream(file)); });
        }
        await Task.CompletedTask;
    }
    public async ValueTask DisposeAsync()
    { await records.DisposeAsync(); foreach (var attachment in attachments) await attachment.File.DisposeAsync(); }
    private sealed class NonOwningStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead; public override bool CanSeek => inner.CanSeek; public override bool CanWrite => false;
        public override long Length => inner.Length; public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => throw new NotSupportedException(); public override int Read(byte[] b, int o, int c) => inner.Read(b, o, c);
        public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) => inner.ReadAsync(b, ct);
        public override long Seek(long o, SeekOrigin origin) => inner.Seek(o, origin); public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { } public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

public sealed class CloudMigrationPlan : IAsyncDisposable
{
    private readonly FileStream archive;
    public CloudMigrationReport Report { get; }
    internal CloudMigrationPlan(FileStream archive, CloudMigrationReport report) { this.archive = archive; Report = report; }
    public async Task WriteStagingArchiveAsync(Stream output, CancellationToken ct = default)
    { archive.Position = 0; await archive.CopyToAsync(output, ct); }
    public async Task<WorkspaceArchiveReceipt> ImportIntoEmptyAsync(AzureWorkspace destination, CancellationToken ct = default)
    {
        if (!Report.CutoverAllowed) throw new InvalidOperationException("Migration has unresolved operational mappings; cutover is prohibited.");
        archive.Position = 0; return await CloudBackup.RestoreAsync(destination, archive, ct);
    }
    public ValueTask DisposeAsync() => archive.DisposeAsync();
}

/// <summary>One-time source reader. The supplied database and managed originals are read-only.
/// The caller owns quiescence, independent source backup, unserved empty destination and final cutover.
/// No connection-string/config discovery, DDL, source updates, drops or service control occurs here.</summary>
public static class CloudMigration
{
    private static readonly HashSet<string> Core = new(StringComparer.Ordinal) { "SchemaVersions", "Topics", "TopicLocations", "TopicAttachments", "Episodes", "EpisodeRevisions", "CurrentEpisode", "NewsReportWording", "ReportHeadlines",
        "ProcessingWork", "PreparationStages", "PreparationDiagnostics", "PreparationRetrievalDiagnostics", "ProcessingCompletions", "TelegramReviewContexts", "PreparationDiscoveryCursor", "InboxPositions", "TopicDuplicateLinks" };
    private static readonly HashSet<string> Technical = new(StringComparer.Ordinal) { "VectorIndexes", "VectorCollections", "VectorMaterials", "QRTZ_LOCKS", "QRTZ_EXECUTION_HISTORY", "QRTZ_MISFIRE_HISTORY", "QRTZ_JOB_STATUS" };

    public static Task<CloudMigrationPlan> PrepareAsync(string sourceConnectionString, string sourceAttachmentPath,
        ICloudMySqlOperationalConverter? operationalConverter = null, CancellationToken ct = default)
        => PrepareAsync(sourceConnectionString, new ManagedAttachmentStore(sourceAttachmentPath), operationalConverter, ct);

    public static async Task<CloudMigrationPlan> PrepareAsync(string sourceConnectionString, ManagedAttachmentStore sourceAttachments,
        ICloudMySqlOperationalConverter? operationalConverter = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceAttachments);
        await using var snapshot = await CaptureAsync(sourceConnectionString, ct);
        await using var sink = new CloudMigrationSink(); var gaps = new List<CloudMigrationGap>();
        await sink.CatalogAsync(snapshot, ct);
        var required = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (table, count) in snapshot.Counts)
        {
            var requiresMapping = !Core.Contains(table) && !Technical.Contains(table) && !CloudQuartzDefinitions.IsDefinitionTable(table);
            await foreach (var row in snapshot.RowsAsync(table, ct))
            {
                await sink.ArchiveAsync(row, ct);
                if (requiresMapping)
                {
                    sink.RequireMapping(row);
                    if (!required.TryGetValue(table, out var rows)) required.Add(table, rows = []);
                    rows.Add(row.ArchiveKey);
                }
            }
            if (requiresMapping && count > 0 && operationalConverter is null)
                gaps.Add(new(table, count, "Every retained operational row requires a schema-specific runtime conversion; opaque archival is insufficient."));
        }
        await CloudQuartzDefinitions.CheckAsync(snapshot, gaps, ct);
        await ConvertCore(snapshot, sink, sourceAttachments, gaps, ct);
        if (operationalConverter is not null)
        {
            await operationalConverter.ConvertAsync(snapshot, sink, ct);
            foreach (var (table, rows) in required)
            {
                var missing = rows.LongCount(row => !sink.Converted.Contains(row));
                if (missing > 0) gaps.Add(new(table, missing, "Operational rows lack exact source-to-runtime conversion receipts."));
            }
        }
        // Active Quartz executions/scheduler heartbeats and owned processing attempts are never translated.
        // Offline operator reconciliation must settle these at source; a converter cannot waive this fence.
        foreach (var name in new[] { "QRTZ_FIRED_TRIGGERS", "QRTZ_SCHEDULER_STATE" })
            if (snapshot.Counts.TryGetValue(name, out var count) && count > 0) gaps.Add(new(name, count, "Active or ambiguous scheduler ownership must be settled before migration."));
        gaps = gaps.GroupBy(x => (x.Table, x.Condition)).Select(g => new CloudMigrationGap(g.Key.Table, g.Sum(x => x.Rows), g.Key.Condition)).ToList();
        await sink.SetGateAsync(new(gaps.Count == 0, gaps.AsReadOnly()), ct);
        var archive = WorkspaceArchive.PrivateTemporaryFile();
        try
        {
            await WorkspaceArchive.CreateAsync(archive, 1, sink.RecordsAsync(ct), sink.AttachmentsAsync(ct), ct);
            archive.Position = 0;
            await using (var package = await WorkspaceArchive.OpenAsync(archive, ct))
                if (gaps.Count == 0) await CloudBackup.ValidateAsync(package, ct);
            archive.Position = 0;
            return new(archive, new(snapshot.Counts, gaps.AsReadOnly(), sink.RuntimeRecords, sink.ArchivedRows, sink.AttachmentCount, snapshot.SnapshotUtc));
        }
        catch { await archive.DisposeAsync(); throw; }
    }

    private static async Task<CloudLegacySnapshot> CaptureAsync(string connectionString, CancellationToken ct)
    {
        var result = new CloudLegacySnapshot();
        try
        {
            await using var connection = new MySqlConnection(connectionString); await connection.OpenAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, isReadOnly: true, cancellationToken: ct);
            await using (var time = new MySqlCommand("SELECT UTC_TIMESTAMP(6)", connection, tx))
                result.SnapshotUtc = DateTime.SpecifyKind((DateTime)(await time.ExecuteScalarAsync(ct))!, DateTimeKind.Utc);
            var tables = new List<string>();
            await using (var command = new MySqlCommand("SELECT TABLE_NAME,ENGINE,TABLE_TYPE FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA=DATABASE() ORDER BY TABLE_NAME", connection, tx))
            await using (var reader = await command.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                {
                    var name = reader.GetString(0);
                    if (reader.GetString(2) != "BASE TABLE" || reader.IsDBNull(1) || reader.GetString(1) != "InnoDB" || !Regex.IsMatch(name, "^[A-Za-z0-9_]{1,64}$", RegexOptions.CultureInvariant))
                        throw new InvalidOperationException("Source schema is not a supported consistent InnoDB snapshot.");
                    tables.Add(name);
                }
            long stagedBytes = 0; long stagedRows = 0;
            foreach (var table in tables)
            {
                if (table == "TeamAccessState")
                {
                    // An editorial transfer is not an authorization import. Refuse
                    // cutover rather than leak decisions or resurrect revoked seeds.
                    await using var access = new MySqlCommand("SELECT EXISTS (SELECT 1 FROM TeamAccessState)", connection, tx);
                    if (Convert.ToInt32(await access.ExecuteScalarAsync(ct)) != 0)
                        throw new InvalidOperationException("Team access must be reconciled separately before the workspace can be migrated.");
                    // Keep the empty table's schema in the snapshot for VerifySchema.
                }
                var file = WorkspaceArchive.PrivateTemporaryFile(); long count = 0;
                try
                {
                    await using var command = new MySqlCommand("SELECT * FROM `" + table + "`", connection, tx);
                    await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
                    var columns = Enumerable.Range(0, reader.FieldCount).Select(i => new CloudLegacyColumn(reader.GetName(i), reader.GetDataTypeName(i))).ToArray();
                    while (await reader.ReadAsync(ct))
                    {
                        var cells = new List<CloudLegacyCell>(reader.FieldCount);
                        for (var i = 0; i < reader.FieldCount; i++)
                        {
                            string? text = null;
                            if (!reader.IsDBNull(i))
                            {
                                if (reader.GetFieldType(i) == typeof(byte[]))
                                {
                                    using var value = reader.GetStream(i); using var bounded = new MemoryStream();
                                    await WorkspaceArchive.CopyBoundedAsync(value, bounded, 48L * 1024 * 1024, ct);
                                    text = Convert.ToBase64String(bounded.GetBuffer(), 0, checked((int)bounded.Length));
                                }
                                else if (reader.GetFieldType(i) == typeof(string))
                                {
                                    using var value = reader.GetTextReader(i); var buffer = new char[16384]; var textBuilder = new StringBuilder(); int n;
                                    while ((n = await value.ReadAsync(buffer.AsMemory(), ct)) > 0)
                                    {
                                        if (textBuilder.Length + n > 16 * 1024 * 1024) throw new InvalidDataException("SQL text cell exceeds the safe processing bound.");
                                        textBuilder.Append(buffer, 0, n);
                                    }
                                    text = textBuilder.ToString();
                                }
                                else
                                    text = reader.GetValue(i) switch
                                    {
                                        bool boolean => boolean ? "True" : "False",
                                        DateTime time => DateTime.SpecifyKind(time, DateTimeKind.Unspecified).ToString("O", CultureInfo.InvariantCulture),
                                        TimeSpan time => time.ToString("c", CultureInfo.InvariantCulture),
                                        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                                        _ => throw new InvalidDataException("Unsupported SQL value type; migration refused.")
                                    };
                            }
                            cells.Add(new(reader.GetName(i), reader.GetDataTypeName(i), text));
                        }
                        var payload = JsonSerializer.SerializeToUtf8Bytes(new CloudLegacyRow(table, count, cells));
                        stagedBytes = checked(stagedBytes + payload.LongLength + 4); stagedRows++;
                        if (stagedRows > WorkspaceArchive.MaximumEntries || stagedBytes > WorkspaceArchive.MaximumArchiveBytes)
                            throw new InvalidDataException("Source snapshot exceeds recovery staging bounds.");
                        await CloudLegacySnapshot.WriteFrame(file, payload, ct); count++;
                    }
                    result.Add(table, file, count, columns);
                }
                catch { await file.DisposeAsync(); throw; }
            }
            // Closing a read-only transaction never writes source state; no schema migrator is called.
            await tx.RollbackAsync(ct);
            await VerifySchema(result, ct);
            return result;
        }
        catch { await result.DisposeAsync(); throw; }
    }

    private static async Task VerifySchema(CloudLegacySnapshot snapshot, CancellationToken ct)
    {
        if (!snapshot.Columns.TryGetValue("SchemaVersions", out var historyColumns) ||
            !new HashSet<string>(StringComparer.Ordinal) { "Version", "Sha256" }.SetEquals(historyColumns.Select(column => column.Name)))
            throw new InvalidDataException("Source column schema differs from the supported migrations.");
        var versions = new Dictionary<long, string>();
        await foreach (var row in snapshot.RowsAsync("SchemaVersions", ct)) versions.Add(row.Number("Version"), row.Required("Sha256"));
        const long receiptVersion = 15;
        var hasReceiptVersion = versions.ContainsKey(receiptVersion);
        if (hasReceiptVersion != snapshot.Columns.ContainsKey("TelegramSubmissionReceipts"))
            throw new InvalidDataException("Source submission receipt schema and migration history disagree.");
        const long wordingVersion = 16;
        var hasWordingVersion = versions.ContainsKey(wordingVersion);
        if (hasWordingVersion != snapshot.Columns.ContainsKey("NewsReportWording"))
            throw new InvalidDataException("Source news report wording schema and migration history disagree.");
        const long inboxVersion = 17;
        if (versions.ContainsKey(inboxVersion) != snapshot.Columns.ContainsKey("InboxPositions"))
            throw new InvalidDataException("Source Inbox order schema and migration history disagree.");
        const long reportVersion = 18;
        if (versions.ContainsKey(reportVersion) != snapshot.Columns.ContainsKey("ReportHeadlines"))
            throw new InvalidDataException("Source report headline schema and migration history disagree.");
        const long duplicateVersion = 19;
        if (versions.ContainsKey(duplicateVersion) != snapshot.Columns.ContainsKey("TopicDuplicateLinks"))
            throw new InvalidDataException("Source duplicate link schema and migration history disagree.");
        var assembly = typeof(SchemaMigrator).Assembly; var expected = new HashSet<long>();
        var scripts = assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal))
            .Select(name => (Name: name, Version: long.Parse(name.Split('.')[^2].Split('_')[0], CultureInfo.InvariantCulture))).ToArray();
        // Admit exact additive predecessor histories as well as current. A missing version cannot
        // excuse a hole in the history or a table left by interrupted additive DDL.
        var lastVersion = versions.Keys.DefaultIfEmpty().Max();
        var currentScripts = scripts.Max(s => s.Version) == duplicateVersion;
        var predecessor = currentScripts && lastVersion is 14 or receiptVersion or wordingVersion or inboxVersion or reportVersion;
        foreach (var (resource, number) in scripts)
        {
            // The released report-only history has 018 but not the independent Inbox migration.
            if (currentScripts && lastVersion == reportVersion && !versions.ContainsKey(inboxVersion) &&
                resource.EndsWith(".017_inbox_order.sql", StringComparison.Ordinal)) continue;
            if (predecessor && number > lastVersion && (resource.EndsWith(".015_telegram_submission_receipts.sql", StringComparison.Ordinal) ||
                resource.EndsWith(".016_news_report_wording.sql", StringComparison.Ordinal) ||
                resource.EndsWith(".017_inbox_order.sql", StringComparison.Ordinal) ||
                resource.EndsWith(".018_report_headlines.sql", StringComparison.Ordinal) ||
                resource.EndsWith(".019_duplicate_links.sql", StringComparison.Ordinal))) continue;
            expected.Add(number);
            await using var stream = assembly.GetManifestResourceStream(resource)!; using var reader = new StreamReader(stream);
            var sql = await reader.ReadToEndAsync(ct); var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
            if (!versions.TryGetValue(number, out var saved) || saved != hash) throw new InvalidDataException("Source migration history is missing or differs from the supported schema.");
            foreach (Match match in Regex.Matches(sql, @"CREATE TABLE IF NOT EXISTS\s+([A-Za-z0-9_]+)", RegexOptions.CultureInvariant))
                if (!snapshot.Counts.ContainsKey(match.Groups[1].Value)) throw new InvalidDataException("Source migration table is missing.");
            foreach (Match table in Regex.Matches(sql, @"CREATE TABLE IF NOT EXISTS\s+([A-Za-z0-9_]+)\s*\((.*?)\)\s*ENGINE\s*=\s*InnoDB", RegexOptions.Singleline | RegexOptions.CultureInvariant))
            {
                var declared = Regex.Matches(table.Groups[2].Value,
                    @"(?:^|,)\s*([A-Za-z0-9_]+)\s+(?:CHAR|VARCHAR|LONGTEXT|MEDIUMTEXT|TEXT|BIGINT|SMALLINT|TINYINT|INT|INTEGER|BOOLEAN|DATE|DATETIME|BLOB|LONGBLOB|NUMERIC|DECIMAL|FLOAT|DOUBLE|BIT)\b", RegexOptions.CultureInvariant)
                    .Select(column => column.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
                if (declared.Count == 0 || !declared.SetEquals(snapshot.Columns[table.Groups[1].Value].Select(column => column.Name)))
                    throw new InvalidDataException("Source column schema differs from the supported migrations.");
            }
        }
        if (!expected.SetEquals(versions.Keys)) throw new InvalidDataException("Unknown source migration versions; migration refused.");
    }

    private static async Task ConvertCore(CloudLegacySnapshot source, CloudMigrationSink sink, ManagedAttachmentStore originals, List<CloudMigrationGap> gaps, CancellationToken ct)
    {
        var attachments = new Dictionary<Guid, List<AttachmentInfo>>();
        await foreach (var row in source.RowsAsync("TopicAttachments", ct))
        {
            var info = new AttachmentInfo(row.Id("Id"), row.Required("FileName"), row.Required("MediaType"), Parse<AttachmentKind>(row.Required("Kind")), row.Number("ByteLength"), row.Required("Sha256"));
            using var input = originals.Open(info.Id); await sink.AddAttachmentAsync(info.Id, input, info.ByteLength, info.Sha256, ct);
            var topicId = row.Id("TopicId"); if (!attachments.TryGetValue(topicId, out var list)) attachments.Add(topicId, list = []); list.Add(info);
        }
        var topicRevisions = new Dictionary<Guid, long>(); var sourceIds = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var row in source.RowsAsync("Topics", ct))
        {
            var id = row.Id("Id"); var revision = row.Number("Revision"); topicRevisions.Add(id, revision);
            var sourceId = row.Text("SourceUniqueId");
            if (sourceId is not null && (sourceId.Length is 0 or > 512 || !sourceIds.Add(sourceId))) throw new InvalidDataException("Invalid source delivery uniqueness in SQL snapshot.");
            await sink.SetAsync(CloudRecords.TopicKey(id), new CloudTopicRecord(id, row.Required("OriginalContent"), row.Text("Title"), row.Required("FinalContent"), row.Required("Source"), sourceId, revision,
                attachments.GetValueOrDefault(id, []).OrderBy(x => x.Id.ToString("D"), StringComparer.Ordinal).ToArray()), ct);
            if (sourceId is not null) await sink.SetAsync(CloudBackup.SourceKey(sourceId), new CloudSourceRecord(sourceId, id), ct);
        }
        if (attachments.Keys.Any(id => !topicRevisions.ContainsKey(id))) throw new InvalidDataException("Orphan source attachment metadata.");
        var titleHolds = new HashSet<Guid>();
        var pictureHolds = new HashSet<Guid>();
        await foreach (var row in source.RowsAsync("ProcessingWork", ct))
        {
            var id = row.Id("TopicId"); var stage = Parse<ProcessingStage>(row.Required("Stage"));
            var attempt = row.OptionalId("AttemptId"); var lease = row.OptionalTime("LeaseUntil");
            if (stage == ProcessingStage.NeedsTitle) titleHolds.Add(id);
            if (stage == ProcessingStage.AwaitingText) pictureHolds.Add(id);
            // Old MySQL completion kept the attempt fields. Terminal ownership is inert and retained exactly.
            // Nonterminal owned attempts (even expired) are ambiguous external work; never revive their tokens.
            if (attempt is not null && stage is not (ProcessingStage.Completed or ProcessingStage.Failed or ProcessingStage.Cancelled))
                gaps.Add(new("ProcessingWork", 1, "Owned nonterminal attempt requires offline source reconciliation before migration."));
            await sink.SetAsync(CloudRecords.ProcessingKey(id), new ProcessingDiagnostics(id, attempt, row.Number("AttemptNumber"), lease,
                row.OptionalTime("RetryAt"), row.Number("FailureCount"), stage, row.Text("ErrorCode") is string error ? Parse<ProcessingError>(error) : null, row.Time("UpdatedAt")), ct);
        }
        await foreach (var row in source.RowsAsync("TopicLocations", ct))
        {
            var id = row.Id("TopicId"); var folder = row.Text("Folder") is string text ? Folder(text) : (SystemFolder?)null;
            await sink.SetAsync(CloudRecords.LocationKey(id), new CloudLocationRecord(id, folder, row.OptionalId("EpisodeId"), row.Text("EpisodeOrder") is null ? null : row.Number("EpisodeOrder")), ct);
            if (!pictureHolds.Contains(id) && (folder == SystemFolder.RawInput || folder == SystemFolder.AiProcessing && !titleHolds.Contains(id)))
                await sink.SetAsync("signal:prepare:" + id.ToString("D"), new CloudWorkSignal("prepare", id.ToString("D"), source.SnapshotUtc), ct);
        }
        await foreach (var row in source.RowsAsync("InboxPositions", ct))
        {
            var id = row.Id("TopicId");
            await sink.SetAsync(CloudRecords.InboxPositionKey(id), new CloudInboxPosition(id, row.Number("Position")), ct);
        }
        var revisions = new Dictionary<Guid, long>();
        await foreach (var row in source.RowsAsync("EpisodeRevisions", ct)) revisions.Add(row.Id("EpisodeId"), row.Number("Revision"));
        var episodeIds = new HashSet<Guid>();
        await foreach (var row in source.RowsAsync("Episodes", ct))
        {
            var id = row.Id("Id"); episodeIds.Add(id);
            if (!revisions.TryGetValue(id, out var revision)) throw new InvalidDataException("Episode revision is missing.");
            var date = row.Text("BroadcastDate") is null ? null : (DateOnly?)DateOnly.FromDateTime(row.Time("BroadcastDate"));
            await sink.SetAsync(CloudRecords.EpisodeKey(id), new CloudEpisodeRecord(id, date, row.Text("Theme"), Boolean(row.Required("Aired")), revision), ct);
        }
        if (!episodeIds.SetEquals(revisions.Keys)) throw new InvalidDataException("Episode revision identities disagree.");
        var currentCount = 0;
        await foreach (var row in source.RowsAsync("CurrentEpisode", ct))
        {
            if (++currentCount != 1 || row.Number("Singleton") != 1) throw new InvalidDataException("Ambiguous current Episode slot.");
            await sink.SetAsync("current", new CloudCurrentRecord(row.Number("Generation"), row.OptionalId("EpisodeId")), ct);
        }
        if (currentCount != 1) throw new InvalidDataException("Current Episode slot is missing.");
        await foreach (var row in source.RowsAsync("NewsReportWording", ct))
        {
            var wording = new NewsReportWording(row.Required("Opening"), row.Required("Closing"), row.Number("Revision"));
            if (row.Number("Id") != 1 || !wording.IsValid || wording.Revision < 1) throw new InvalidDataException("Invalid news report wording.");
            await sink.SetAsync(CloudNewsReportService.WordingKey, wording, ct);
        }
        await foreach (var row in source.RowsAsync("ReportHeadlines", ct))
        {
            var include = row.Required("IncludeTitle") switch { "True" or "1" => true, "False" or "0" => false, _ => throw new InvalidDataException("Invalid report headline decision.") };
            var decision = new ReportHeadline(row.Id("TopicId"), row.Required("TitleHash"), include);
            if (!decision.IsValid || !topicRevisions.ContainsKey(decision.TopicId)) throw new InvalidDataException("Invalid report headline decision.");
            await sink.SetAsync(ReportHeadline.Key(decision.TopicId), decision, ct);
        }
        var contexts = new Dictionary<Guid, (string Token, long Revision)>();
        await foreach (var row in source.RowsAsync("TelegramReviewContexts", ct)) contexts.Add(row.Id("AttemptId"), (row.Required("CallbackToken"), row.Number("TopicRevision")));
        var completed = new HashSet<Guid>();
        await foreach (var row in source.RowsAsync("ProcessingCompletions", ct))
        {
            var attempt = row.Id("AttemptId"); completed.Add(attempt); var topic = row.Id("TopicId"); var folder = CompletionFolder(row.Required("FinalFolder"));
            if (!topicRevisions.TryGetValue(topic, out var revision)) throw new InvalidDataException("Completion Topic is missing.");
            contexts.TryGetValue(attempt, out var context);
            await sink.SetAsync(CloudRecords.CompletionKey(attempt), new CloudCompletionRecord(attempt, topic, row.Text("SourceUniqueId"), row.Text("Title"), folder,
                row.Time("CompletedAt"), context.Token, context.Token is null ? revision : context.Revision), ct);
        }
        if (contexts.Keys.Any(id => !completed.Contains(id))) throw new InvalidDataException("Review context lacks a completion.");
        await foreach (var row in source.RowsAsync("TopicDuplicateLinks", ct))
        {
            var id = row.Id("TopicId");
            var targets = DuplicateLinks.ParseIds(row.Required("TargetIds"));
            if (targets is null) throw new InvalidDataException("Invalid duplicate link targets.");
            var links = new DuplicateLinks(id, row.OptionalId("AttemptId"), targets);
            if (!links.IsValid || !topicRevisions.ContainsKey(id)) throw new InvalidDataException("Invalid duplicate link identity.");
            await sink.SetAsync(DuplicateLinks.Key(id), links, ct);
        }
        await foreach (var row in source.RowsAsync("PreparationStages", ct))
        {
            var topic = row.Id("TopicId"); var step = Parse<PreparationStep>(row.Required("Stage"));
            await sink.SetAsync("preparation-stage:" + topic.ToString("D") + ":" + step,
                new { DependencyHash = row.Required("DependencyHash"), ResultJson = row.Required("ResultJson"), AttemptId = row.Id("AttemptId"), UpdatedAtUtc = row.Time("UpdatedAt") }, ct);
        }
        var retrievals = new Dictionary<(Guid, Guid), HybridSearchDiagnostics>();
        await foreach (var row in source.RowsAsync("PreparationRetrievalDiagnostics", ct))
            retrievals.Add((row.Id("TopicId"), row.Id("AttemptId")), new(row.Required("Availability"), false, Boolean(row.Required("CandidatesBounded")), Boolean(row.Required("QueryTruncated")), checked((int)row.Number("RejectedPoints"))));
        var latest = new Dictionary<Guid, (Guid Attempt, DateTime Time)>();
        await foreach (var row in source.RowsAsync("PreparationDiagnostics", ct))
        {
            var topic = row.Id("TopicId"); var attempt = row.Id("AttemptId"); var step = Parse<PreparationStep>(row.Required("Stage")); var time = row.Time("UpdatedAt");
            var retrieval = step == PreparationStep.Similarity ? retrievals.GetValueOrDefault((topic, attempt)) : null;
            await sink.SetAsync("preparation-diagnostic:" + topic.ToString("D") + ":" + attempt.ToString("D") + ":" + step,
                new { AttemptId = attempt, Step = step, Code = Parse<PreparationDiagnosticCode>(row.Required("Code")), SemanticCoverageComplete = Boolean(row.Required("SemanticCoverageComplete")), Retrieval = retrieval, UpdatedAtUtc = time }, ct);
            if (!latest.TryGetValue(topic, out var old) || time > old.Time || (time == old.Time && string.CompareOrdinal(attempt.ToString("D"), old.Attempt.ToString("D")) > 0)) latest[topic] = (attempt, time);
        }
        foreach (var (topic, value) in latest) await sink.SetAsync("preparation-latest:" + topic.ToString("D"), new { AttemptId = value.Attempt }, ct);
        var cursorCount = 0;
        await foreach (var row in source.RowsAsync("PreparationDiscoveryCursor", ct))
        {
            if (++cursorCount != 1 || row.Number("Id") != 1) throw new InvalidDataException("Ambiguous processing discovery cursor.");
            var cursor = row.Required("LastTopicId");
            if (cursor.Length != 0 && !Guid.TryParseExact(cursor, "D", out _)) throw new InvalidDataException("Invalid processing discovery cursor.");
            await sink.SetAsync("processing-discovery", new { LastTopicId = cursor }, ct);
        }
        // Vector rows are retained as typed SQL evidence; the cloud vector index is intentionally rebuilt.
    }
    private static T Parse<T>(string text) where T : struct, Enum
        => Enum.TryParse<T>(text, out var value) && Enum.IsDefined(value) && value.ToString() == text ? value : throw new InvalidDataException("Unknown source enumeration value.");
    private static bool Boolean(string text) => text switch { "True" or "1" => true, "False" or "0" => false, _ => throw new InvalidDataException("Invalid source boolean.") };
    private static SystemFolder CompletionFolder(string text) => text switch
    {
        nameof(SystemFolder.Inbox) => SystemFolder.Inbox,
        nameof(SystemFolder.Review) => SystemFolder.Review,
        nameof(SystemFolder.Duplicates) => SystemFolder.Duplicates,
        nameof(SystemFolder.ParsingErrors) or "Parsing Errors" => SystemFolder.ParsingErrors,
        _ => throw new InvalidDataException("Unknown source completion folder.")
    };
    private static SystemFolder Folder(string text) => text switch
    {
        "Raw Input" => SystemFolder.RawInput, "AI Processing" => SystemFolder.AiProcessing, "Inbox" => SystemFolder.Inbox,
        "Review" => SystemFolder.Review, "Duplicates" => SystemFolder.Duplicates, "Parsing Errors" => SystemFolder.ParsingErrors,
        _ => throw new InvalidDataException("Unknown source folder.")
    };
}
