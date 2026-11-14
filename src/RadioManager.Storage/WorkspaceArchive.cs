using System.Globalization;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Azure;
using Azure.Data.Tables;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace RadioManager.Storage;

public sealed record WorkspaceArchiveRecord(string Key, string Version, byte[] Payload);
public sealed record WorkspaceArchiveAttachment(Guid Id, long ByteLength, string Sha256, Func<CancellationToken, Task<Stream>> Open);
public sealed record WorkspaceArchiveEntry([property: JsonRequired] string Path, [property: JsonRequired] string? Key,
    [property: JsonRequired] string? Version, [property: JsonRequired] Guid? AttachmentId,
    [property: JsonRequired] long ByteLength, [property: JsonRequired] string Sha256);
public sealed record WorkspaceArchiveManifest([property: JsonRequired] int Format, [property: JsonRequired] long Generation,
    [property: JsonRequired] IReadOnlyList<WorkspaceArchiveEntry> Records, [property: JsonRequired] IReadOnlyList<WorkspaceArchiveEntry> Attachments);
public sealed record WorkspaceArchiveReceipt([property: JsonRequired] string ManifestSha256, [property: JsonRequired] int Records,
    [property: JsonRequired] int Attachments, [property: JsonRequired] long Generation);

/// <summary>Private, versioned logical recovery package. Integrity hashes are not an authenticity signature.
/// Payloads are bounded individually; the complete compressed package is spooled to a private temporary file,
/// never a byte array. Callers own input/output streams and must protect/retain the completed output.</summary>
public sealed class WorkspaceArchive : IAsyncDisposable
{
    public const long MaximumArchiveBytes = 64L * 1024 * 1024 * 1024;
    public const long MaximumAttachmentBytes = 16L * 1024 * 1024 * 1024;
    public const int MaximumEntries = 100_000;
    private const int MaximumManifestBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions StrictJson = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private readonly FileStream file;
    private readonly ZipArchive zip;
    public WorkspaceArchiveManifest Manifest { get; }
    public string ManifestSha256 { get; }
    private WorkspaceArchive(FileStream file, ZipArchive zip, WorkspaceArchiveManifest manifest, string hash)
    { this.file = file; this.zip = zip; Manifest = manifest; ManifestSha256 = hash; }

    public static FileStream PrivateTemporaryFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "radiomanager-recovery-" + Guid.NewGuid().ToString("N"));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            BufferSize = 81920, Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    public static async Task<WorkspaceArchiveReceipt> CreateAsync(Stream output, long generation,
        IAsyncEnumerable<WorkspaceArchiveRecord> records, IAsyncEnumerable<WorkspaceArchiveAttachment> attachments, CancellationToken ct = default)
    {
        if (generation < 0) throw new InvalidDataException("Invalid archive generation.");
        var recordEntries = new List<WorkspaceArchiveEntry>(); var attachmentEntries = new List<WorkspaceArchiveEntry>();
        var keys = new HashSet<string>(StringComparer.Ordinal); var versions = new HashSet<string>(StringComparer.Ordinal); var ids = new HashSet<Guid>();
        var references = new Dictionary<Guid, StoredBlob>(); long total = 0;
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        await foreach (var record in records.WithCancellation(ct))
        {
            AzureWorkspace.ValidateKey(record.Key); ValidateVersion(record.Key, record.Version);
            if (!keys.Add(record.Key) || !versions.Add(record.Version) || keys.Count + ids.Count > MaximumEntries)
                throw new InvalidDataException("Duplicate or excessive archive records.");
            if (record.Payload.Length > AzureWorkspace.MaximumRecordBytes) throw new InvalidDataException("Archive record is too large.");
            CollectReferences(record.Payload, references);
            total = checked(total + record.Payload.LongLength); if (total > MaximumArchiveBytes) throw new InvalidDataException("Archive is too large.");
            var path = "records/" + recordEntries.Count.ToString("D8", CultureInfo.InvariantCulture) + ".json";
            await using (var target = zip.CreateEntry(path, CompressionLevel.Fastest).Open()) await target.WriteAsync(record.Payload, ct);
            recordEntries.Add(new(path, record.Key, record.Version, null, record.Payload.LongLength, AzureWorkspace.Hash(record.Payload)));
        }
        await foreach (var attachment in attachments.WithCancellation(ct))
        {
            ValidateHash(attachment.Sha256);
            if (attachment.Id == Guid.Empty || attachment.ByteLength < 0 || attachment.ByteLength > MaximumAttachmentBytes ||
                !ids.Add(attachment.Id) || keys.Count + ids.Count > MaximumEntries) throw new InvalidDataException("Invalid archive attachment inventory.");
            total = checked(total + attachment.ByteLength); if (total > MaximumArchiveBytes) throw new InvalidDataException("Archive is too large.");
            var path = "attachments/" + attachment.Id.ToString("N") + ".blob";
            await using var source = await attachment.Open(ct);
            await using (var target = zip.CreateEntry(path, CompressionLevel.NoCompression).Open())
                await CopyVerifiedAsync(source, target, attachment.ByteLength, attachment.Sha256, ct);
            attachmentEntries.Add(new(path, null, null, attachment.Id, attachment.ByteLength, attachment.Sha256));
        }
        CheckReferences(references, attachmentEntries);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new WorkspaceArchiveManifest(1, generation, recordEntries, attachmentEntries), StrictJson);
        if (manifest.Length > MaximumManifestBytes) throw new InvalidDataException("Archive inventory is too large.");
        await using (var target = zip.CreateEntry("manifest.json", CompressionLevel.Fastest).Open()) await target.WriteAsync(manifest, ct);
        var receipt = new WorkspaceArchiveReceipt(AzureWorkspace.Hash(manifest), recordEntries.Count, attachmentEntries.Count, generation);
        await using (var target = zip.CreateEntry("seal.json", CompressionLevel.NoCompression).Open())
            await JsonSerializer.SerializeAsync(target, receipt, StrictJson, ct);
        return receipt;
    }

    public static async Task<WorkspaceArchive> OpenAsync(Stream input, CancellationToken ct = default)
    {
        var file = PrivateTemporaryFile(); ZipArchive? zip = null;
        try
        {
            await CopyBoundedAsync(input, file, MaximumArchiveBytes, ct);
            await ValidateDirectoryBound(file, ct); file.Position = 0;
            zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count > MaximumEntries + 2) throw new InvalidDataException("Excessive archive entries.");
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in zip.Entries)
                if (!paths.Add(entry.FullName) || !Regex.IsMatch(entry.FullName,
                    "^(manifest\\.json|seal\\.json|records/[0-9]{8}\\.json|attachments/[a-f0-9]{32}\\.blob)$", RegexOptions.CultureInvariant))
                    throw new InvalidDataException("Invalid or duplicate archive path.");
            var manifestBytes = await ReadEntryAsync(zip.GetEntry("manifest.json") ?? throw new InvalidDataException("Missing archive manifest."), MaximumManifestBytes, ct);
            ValidateJson(manifestBytes);
            var manifest = JsonSerializer.Deserialize<WorkspaceArchiveManifest>(manifestBytes, StrictJson) ?? throw new InvalidDataException("Invalid archive manifest.");
            var sealBytes = await ReadEntryAsync(zip.GetEntry("seal.json") ?? throw new InvalidDataException("Missing archive seal."), 4096, ct);
            ValidateJson(sealBytes);
            var receipt = JsonSerializer.Deserialize<WorkspaceArchiveReceipt>(sealBytes, StrictJson) ?? throw new InvalidDataException("Invalid archive seal.");
            var hash = AzureWorkspace.Hash(manifestBytes);
            if (manifest.Format != 1 || manifest.Generation < 0 || manifest.Records is null || manifest.Attachments is null || receipt.ManifestSha256 != hash ||
                receipt.Records != manifest.Records.Count || receipt.Attachments != manifest.Attachments.Count || receipt.Generation != manifest.Generation ||
                zip.Entries.Count != manifest.Records.Count + manifest.Attachments.Count + 2) throw new InvalidDataException("Archive schema or inventory mismatch.");
            var expected = new HashSet<string>(StringComparer.Ordinal) { "manifest.json", "seal.json" };
            var keys = new HashSet<string>(StringComparer.Ordinal); var versions = new HashSet<string>(StringComparer.Ordinal); var ids = new HashSet<Guid>();
            var references = new Dictionary<Guid, StoredBlob>(); long total = 0;
            for (var i = 0; i < manifest.Records.Count; i++)
            {
                var row = manifest.Records[i];
                if (row.Key is null || row.Version is null || row.AttachmentId is not null || row.Path != "records/" + i.ToString("D8", CultureInfo.InvariantCulture) + ".json" ||
                    !keys.Add(row.Key) || !versions.Add(row.Version)) throw new InvalidDataException("Invalid archive record identity.");
                AzureWorkspace.ValidateKey(row.Key); ValidateVersion(row.Key, row.Version);
                ValidateEntry(row, AzureWorkspace.MaximumRecordBytes, zip, expected, ref total);
                var bytes = await ReadEntryAsync(zip.GetEntry(row.Path)!, AzureWorkspace.MaximumRecordBytes, ct);
                if (AzureWorkspace.Hash(bytes) != row.Sha256) throw new InvalidDataException("Archive record checksum mismatch.");
                CollectReferences(bytes, references);
            }
            foreach (var row in manifest.Attachments)
            {
                if (row.AttachmentId is not Guid id || id == Guid.Empty || !ids.Add(id) || row.Key is not null || row.Version is not null ||
                    row.Path != "attachments/" + id.ToString("N") + ".blob") throw new InvalidDataException("Invalid archive attachment identity.");
                ValidateEntry(row, MaximumAttachmentBytes, zip, expected, ref total);
                await using var stream = zip.GetEntry(row.Path)!.Open();
                await CopyVerifiedAsync(stream, Stream.Null, row.ByteLength, row.Sha256, ct);
            }
            if (!expected.SetEquals(paths)) throw new InvalidDataException("Archive contains unexpected entries.");
            CheckReferences(references, manifest.Attachments);
            if (manifest.Generation == 0 && manifest.Records.Count != 0) throw new InvalidDataException("Generation-zero recovery cannot contain committed records.");
            manifest = manifest with { Records = Array.AsReadOnly(manifest.Records.ToArray()), Attachments = Array.AsReadOnly(manifest.Attachments.ToArray()) };
            return new(file, zip, manifest, hash);
        }
        catch (JsonException) { zip?.Dispose(); await file.DisposeAsync(); throw new InvalidDataException("Invalid archive JSON schema."); }
        catch { zip?.Dispose(); await file.DisposeAsync(); throw; }
    }

    public async Task<byte[]> ReadRecordAsync(WorkspaceArchiveEntry entry, CancellationToken ct = default)
    {
        if (!Manifest.Records.Contains(entry)) throw new ArgumentException("Record does not belong to this package.");
        var bytes = await ReadEntryAsync(zip.GetEntry(entry.Path)!, AzureWorkspace.MaximumRecordBytes, ct);
        if (AzureWorkspace.Hash(bytes) != entry.Sha256) throw new InvalidDataException("Archive record checksum mismatch.");
        return bytes;
    }
    public Stream OpenAttachment(WorkspaceArchiveEntry entry)
    {
        if (!Manifest.Attachments.Contains(entry)) throw new ArgumentException("Attachment does not belong to this package.");
        return zip.GetEntry(entry.Path)!.Open();
    }
    public async ValueTask DisposeAsync() { zip.Dispose(); await file.DisposeAsync(); }

    // ZipArchive builds its directory in memory. Bound the EOCD/ZIP64 directory BEFORE asking it to
    // materialize entries, so millions of tiny central-directory records cannot defeat streaming bounds.
    private static async Task ValidateDirectoryBound(FileStream file, CancellationToken ct)
    {
        if (file.Length < 22) throw new InvalidDataException("Truncated ZIP recovery package.");
        var tail = new byte[(int)Math.Min(file.Length, 65557)]; file.Position = file.Length - tail.Length; await file.ReadExactlyAsync(tail, ct);
        var end = -1;
        for (var i = tail.Length - 22; i >= 0; i--)
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) == 0x06054b50 && i + 22 + BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20)) == tail.Length)
            { end = i; break; }
        if (end < 0 || BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 4)) != 0 || BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 6)) != 0)
            throw new InvalidDataException("Unsupported ZIP directory layout.");
        long count = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 10));
        long directorySize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 12));
        long directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 16));
        var boundary = file.Length - tail.Length + end;
        if (count == ushort.MaxValue || directorySize == uint.MaxValue || directoryOffset == uint.MaxValue)
        {
            if (boundary < 20) throw new InvalidDataException("Missing ZIP64 locator.");
            var locator = new byte[20]; file.Position = boundary - 20; await file.ReadExactlyAsync(locator, ct);
            if (BinaryPrimitives.ReadUInt32LittleEndian(locator) != 0x07064b50 || BinaryPrimitives.ReadUInt32LittleEndian(locator.AsSpan(4)) != 0 || BinaryPrimitives.ReadUInt32LittleEndian(locator.AsSpan(16)) != 1)
                throw new InvalidDataException("Unsupported ZIP64 locator.");
            var offset = BinaryPrimitives.ReadInt64LittleEndian(locator.AsSpan(8));
            if (offset < 0 || offset > boundary - 76) throw new InvalidDataException("Invalid ZIP64 directory offset.");
            var extended = new byte[56]; file.Position = offset; await file.ReadExactlyAsync(extended, ct);
            if (BinaryPrimitives.ReadUInt32LittleEndian(extended) != 0x06064b50 || BinaryPrimitives.ReadInt64LittleEndian(extended.AsSpan(4)) != 44 ||
                BinaryPrimitives.ReadUInt32LittleEndian(extended.AsSpan(16)) != 0 || BinaryPrimitives.ReadUInt32LittleEndian(extended.AsSpan(20)) != 0 ||
                BinaryPrimitives.ReadInt64LittleEndian(extended.AsSpan(24)) != BinaryPrimitives.ReadInt64LittleEndian(extended.AsSpan(32)))
                throw new InvalidDataException("Unsupported ZIP64 directory layout.");
            count = BinaryPrimitives.ReadInt64LittleEndian(extended.AsSpan(32)); directorySize = BinaryPrimitives.ReadInt64LittleEndian(extended.AsSpan(40));
            directoryOffset = BinaryPrimitives.ReadInt64LittleEndian(extended.AsSpan(48)); boundary = offset;
        }
        else if (BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 8)) != count) throw new InvalidDataException("Multidisk ZIP archives are unsupported.");
        if (count < 2 || count > MaximumEntries + 2 || directorySize < 0 || directorySize > 32 * 1024 * 1024 || directoryOffset < 0 ||
            directoryOffset > boundary || directorySize != boundary - directoryOffset) throw new InvalidDataException("ZIP recovery directory exceeds its bound or is inconsistent.");
    }

    private static void ValidateVersion(string key, string version)
    {
        if (version.Length != key.Length + 33 || !version.StartsWith(key + ":", StringComparison.Ordinal) ||
            !Guid.TryParseExact(version[(key.Length + 1)..], "N", out _)) throw new InvalidDataException("Invalid immutable record version.");
    }
    private static void ValidateHash(string hash)
    { if (hash is null || !Regex.IsMatch(hash, "^[A-F0-9]{64}$", RegexOptions.CultureInvariant)) throw new InvalidDataException("Invalid SHA-256 checksum."); }
    private static void ValidateEntry(WorkspaceArchiveEntry row, long limit, ZipArchive zip, HashSet<string> expected, ref long total)
    {
        ValidateHash(row.Sha256);
        if (row.ByteLength < 0 || row.ByteLength > limit || !expected.Add(row.Path) || zip.GetEntry(row.Path)?.Length != row.ByteLength)
            throw new InvalidDataException("Archive entry length or identity mismatch.");
        total = checked(total + row.ByteLength); if (total > MaximumArchiveBytes) throw new InvalidDataException("Archive is too large.");
    }
    private static async Task<byte[]> ReadEntryAsync(ZipArchiveEntry entry, int limit, CancellationToken ct)
    {
        if (entry.Length < 0 || entry.Length > limit) throw new InvalidDataException("Archive entry exceeds its bound.");
        await using var stream = entry.Open(); using var output = new MemoryStream();
        await CopyBoundedAsync(stream, output, limit, ct);
        if (output.Length != entry.Length) throw new InvalidDataException("Archive entry length mismatch.");
        return output.ToArray();
    }
    public static async Task CopyBoundedAsync(Stream source, Stream target, long limit, CancellationToken ct)
    {
        var buffer = new byte[81920]; long count = 0; int n;
        while ((n = await source.ReadAsync(buffer, ct)) != 0)
        { count = checked(count + n); if (count > limit) throw new InvalidDataException("Recovery stream exceeds its bound."); await target.WriteAsync(buffer.AsMemory(0, n), ct); }
    }
    public static async Task CopyVerifiedAsync(Stream source, Stream target, long length, string sha256, CancellationToken ct)
    {
        ValidateHash(sha256); using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920]; long count = 0; int n;
        while ((n = await source.ReadAsync(buffer, ct)) != 0)
        {
            count = checked(count + n); if (count > length) throw new InvalidDataException("Recovery byte length mismatch.");
            hash.AppendData(buffer, 0, n); await target.WriteAsync(buffer.AsMemory(0, n), ct);
        }
        if (count != length || Convert.ToHexString(hash.GetHashAndReset()) != sha256) throw new InvalidDataException("Recovery byte checksum mismatch.");
    }
    private static void ValidateJson(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64 });
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Recovery records must be objects.");
        Check(document.RootElement);
        static void Check(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in value.EnumerateObject()) { if (!seen.Add(p.Name)) throw new InvalidDataException("Duplicate JSON field."); Check(p.Value); }
            }
            else if (value.ValueKind == JsonValueKind.Array) foreach (var child in value.EnumerateArray()) Check(child);
        }
    }
    // AttachmentInfo envelopes occur in topics, retained Telegram originals and exact mutation receipts.
    // Scan all committed payloads, not a fragile list of business key prefixes.
    private static void CollectReferences(byte[] bytes, Dictionary<Guid, StoredBlob> references)
    {
        ValidateJson(bytes); using var doc = JsonDocument.Parse(bytes); Visit(doc.RootElement);
        void Visit(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                if (value.TryGetProperty("ByteLength", out var length) && value.TryGetProperty("Sha256", out var checksum) && value.TryGetProperty("Id", out var identity))
                {
                    if (!identity.TryGetGuid(out var id) || id == Guid.Empty || !length.TryGetInt64(out var size) || size < 0 || checksum.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("Invalid committed attachment reference.");
                    var hash = checksum.GetString()!; ValidateHash(hash); var reference = new StoredBlob(size, hash);
                    if (references.TryGetValue(id, out var prior) && prior != reference) throw new InvalidDataException("Conflicting committed attachment references.");
                    references[id] = reference;
                }
                foreach (var p in value.EnumerateObject()) Visit(p.Value);
            }
            else if (value.ValueKind == JsonValueKind.Array) foreach (var child in value.EnumerateArray()) Visit(child);
        }
    }
    private static void CheckReferences(Dictionary<Guid, StoredBlob> references, IEnumerable<WorkspaceArchiveEntry> attachments)
    {
        var inventory = attachments.ToDictionary(x => x.AttachmentId!.Value);
        foreach (var (id, value) in references)
            if (!inventory.TryGetValue(id, out var row) || row.ByteLength != value.ByteLength || row.Sha256 != value.Sha256)
                throw new InvalidDataException("Referenced original bytes are missing or inconsistent.");
    }
}

public sealed partial class AzureWorkspace
{
    public async Task<WorkspaceArchiveReceipt> ExportArchiveAsync(Stream output, CancellationToken ct = default)
    {
        var snapshot = await ReadAsync(ct);
        return await WorkspaceArchive.CreateAsync(output, snapshot.Generation, ExportRecords(snapshot, ct), ExportAttachments(ct), ct);
    }
    private async IAsyncEnumerable<WorkspaceArchiveRecord> ExportRecords(WorkspaceSnapshot snapshot, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // Only versions reachable from this pinned head. Old/uncommitted Table rows are not authority.
        foreach (var key in snapshot.Keys())
        { var version = snapshot.Manifest.Records[key]; yield return new(key, version, await ReadRecordAsync(version, ct)); }
    }
    private async IAsyncEnumerable<WorkspaceArchiveAttachment> ExportAttachments([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var item in attachments.GetBlobsAsync(new GetBlobsOptions { Prefix = workspace + "/" }, ct))
        {
            var name = item.Name[(workspace.Length + 1)..];
            if (!Regex.IsMatch(name, "^[a-f0-9]{32}\\.blob$", RegexOptions.CultureInvariant) || !Guid.TryParseExact(name[..32], "N", out var id))
                throw new InvalidDataException("Unknown attachment object in recovery scope.");
            var blob = attachments.GetBlobClient(item.Name);
            var response = await blob.DownloadStreamingAsync(new BlobDownloadOptions { Conditions = new() { IfMatch = item.Properties.ETag } }, ct);
            await using var stream = response.Value.Content;
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
            var length = response.Value.Details.ContentLength;
            yield return new(id, length, hash, async token =>
                (await blob.DownloadStreamingAsync(new BlobDownloadOptions { Conditions = new() { IfMatch = item.Properties.ETag } }, token)).Value.Content);
        }
    }

    /// <summary>Restores only a preinitialized generation-zero namespace with no rows or attachments.
    /// Reservation makes the head unreadable to every normal runtime path. Any failure AFTER reservation
    /// deliberately leaves it unservable; use a new empty namespace, never an automatic reset/merge.</summary>
    public async Task<WorkspaceArchiveReceipt> ImportArchiveAsync(WorkspaceArchive package, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        var gateEntry = package.Manifest.Records.SingleOrDefault(x => x.Key == "migration-gate");
        if (gateEntry is null && package.Manifest.Records.Any(x => x.Key == "legacy-catalog" || x.Key!.StartsWith("legacy-sql:", StringComparison.Ordinal)))
            throw new InvalidDataException("SQL staging archives require an explicit resolved migration gate.");
        if (gateEntry is not null)
        {
            using var gate = JsonDocument.Parse(await package.ReadRecordAsync(gateEntry, ct));
            if (!gate.RootElement.TryGetProperty("Ready", out var ready) || ready.ValueKind != JsonValueKind.True ||
                !gate.RootElement.TryGetProperty("Gaps", out var gaps) || gaps.ValueKind != JsonValueKind.Array || gaps.GetArrayLength() != 0)
                throw new InvalidDataException("Unresolved operational migration mappings prohibit activation.");
        }
        var reservation = new WorkspaceHead(-1, Guid.NewGuid().ToString("N"), package.ManifestSha256);
        var lease = head.GetBlobLeaseClient(Guid.NewGuid().ToString());
        await lease.AcquireAsync(TimeSpan.FromSeconds(15), cancellationToken: ct);
        ETag reservedTag;
        try
        {
            var empty = await ReadAsync(ct);
            if (empty.Generation != 0 || empty.Keys().Any()) throw new InvalidOperationException("Restore target is not an initialized empty workspace.");
            await foreach (var unused in table.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {workspace}"), maxPerPage: 1, cancellationToken: ct))
                throw new InvalidOperationException("Restore target contains unknown Table versions.");
            await foreach (var unused in attachments.GetBlobsAsync(new GetBlobsOptions { Prefix = workspace + "/" }, ct))
                throw new InvalidOperationException("Restore target contains attachment bytes.");
            var original = (await head.DownloadContentAsync(ct)).Value.Content.ToObjectFromJson<WorkspaceHead>(Json)!;
            await foreach (var item in records.GetBlobsAsync(new GetBlobsOptions { Prefix = workspace + "/" }, ct))
                if (item.Name != workspace + "/head.json" && item.Name != CommitPath(original.Commit))
                    throw new InvalidOperationException("Restore target contains unknown record objects.");
            var response = await head.UploadAsync(BinaryData.FromObjectAsJson(reservation, Json),
                new BlobUploadOptions { Conditions = new() { IfMatch = empty.ETag, LeaseId = lease.LeaseId } }, ct);
            reservedTag = response.Value.ETag;
        }
        finally { await ReleaseArchiveLease(lease); }

        var next = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in package.Manifest.Attachments)
        {
            await using var stream = package.OpenAttachment(item);
            var stored = await UploadAttachmentAsync(item.AttachmentId!.Value, stream, ct);
            if (stored.ByteLength != item.ByteLength || stored.Sha256 != item.Sha256) throw new InvalidDataException("Restored attachment mismatch.");
        }
        foreach (var item in package.Manifest.Records)
        {
            var bytes = await package.ReadRecordAsync(item, ct);
            var entity = new TableEntity(workspace, item.Version!) { ["Sha256"] = item.Sha256 };
            if (bytes.Length <= 60000) entity["Payload"] = bytes;
            else
            {
                var path = workspace + "/records/" + item.Sha256 + ".json";
                await PutImmutable(records.GetBlobClient(path), bytes, ct); entity["Blob"] = path;
            }
            await table.AddEntityAsync(entity, ct);
            var observed = await ReadRecordAsync(item.Version!, ct);
            if (observed.LongLength != item.ByteLength || Hash(observed) != item.Sha256) throw new InvalidDataException("Restored record mismatch.");
            next.Add(item.Key!, item.Version!);
        }
        var rowCount = 0;
        await foreach (var row in table.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {workspace}"), cancellationToken: ct)) rowCount++;
        var blobCount = 0;
        await foreach (var blob in attachments.GetBlobsAsync(new GetBlobsOptions { Prefix = workspace + "/" }, ct)) blobCount++;
        if (rowCount != package.Manifest.Records.Count || blobCount != package.Manifest.Attachments.Count) throw new InvalidDataException("Restored inventory count mismatch.");
        var commit = Guid.NewGuid().ToString("N");
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new WorkspaceManifest(package.Manifest.Generation, next), Json);
        await PutImmutable(records.GetBlobClient(CommitPath(commit)), manifestBytes, ct);
        var final = new WorkspaceHead(1, commit, Hash(manifestBytes));
        lease = head.GetBlobLeaseClient(Guid.NewGuid().ToString());
        await lease.AcquireAsync(TimeSpan.FromSeconds(15), cancellationToken: ct);
        try
        {
            var current = await head.DownloadContentAsync(ct);
            if (current.Value.Details.ETag != reservedTag || current.Value.Content.ToObjectFromJson<WorkspaceHead>(Json) != reservation)
                throw new InvalidOperationException("Restore reservation changed.");
            try
            {
                await head.UploadAsync(BinaryData.FromObjectAsJson(final, Json), new BlobUploadOptions { Conditions = new() { IfMatch = reservedTag, LeaseId = lease.LeaseId } }, ct);
            }
            catch (Exception e) when (e is RequestFailedException or OperationCanceledException or IOException)
            {
                using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    var observed = (await head.DownloadContentAsync(recovery.Token)).Value.Content.ToObjectFromJson<WorkspaceHead>(Json);
                    if (observed != final) throw new WorkspaceCommitUncertainException();
                }
                catch { throw new WorkspaceCommitUncertainException(); }
            }
        }
        finally { await ReleaseArchiveLease(lease); }
        var readback = await ReadAsync(ct);
        if (readback.Generation != package.Manifest.Generation || !readback.Manifest.Records.OrderBy(x => x.Key, StringComparer.Ordinal).SequenceEqual(next.OrderBy(x => x.Key, StringComparer.Ordinal)))
            throw new InvalidDataException("Activated restore readback mismatch.");
        return new(package.ManifestSha256, rowCount, blobCount, readback.Generation);
    }
    private static async Task ReleaseArchiveLease(Azure.Storage.Blobs.Specialized.BlobLeaseClient lease)
    {
        using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await lease.ReleaseAsync(cancellationToken: bounded.Token); } catch { /* Never break or steal a lease. */ }
    }
}
