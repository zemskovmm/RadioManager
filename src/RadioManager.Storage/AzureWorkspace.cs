using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure;
using Azure.Data.Tables;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Queues;

namespace RadioManager.Storage;

public sealed class WorkspaceLeaseExpiredException() : Exception("The storage commit lease is no longer valid.");
public sealed class WorkspaceCommitUncertainException() : Exception("The storage commit could not be confirmed. Reload before retrying.");
public sealed record StoredBlob(long ByteLength, string Sha256);
internal sealed record WorkspaceHead(int Format, string Commit, string Sha256);
internal sealed record WorkspaceManifest(long Generation, Dictionary<string, string> Records);

// Immutable Table versions + immutable content; one leased Blob head is the visibility boundary.
// No intermediate Table write or uploaded object is an independently committed editorial change.
public sealed partial class AzureWorkspace
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General);
    internal const int MaximumRecordBytes = 64 * 1024 * 1024;
    private readonly TableClient table;
    private readonly BlobContainerClient records;
    private readonly BlobContainerClient attachments;
    private readonly BlobClient head;
    private readonly string workspace;
    public QueueClient Queue { get; }
    public string Name => workspace;

    // Editorial archives must never overwrite access grants or revocations.
    public BlobClient GetTeamAccessBlob() => records.GetBlobClient("_security/" + workspace + "/team-access.json");

    private AzureWorkspace(TableClient table, BlobContainerClient records, BlobContainerClient attachments, QueueClient queue, string workspace = "main")
    {
        if (!Regex.IsMatch(workspace, "^[a-z0-9][a-z0-9-]{0,31}$", RegexOptions.CultureInvariant)) throw new ArgumentException("Invalid workspace name.");
        this.table = table; this.records = records; this.attachments = attachments; Queue = queue; this.workspace = workspace;
        head = records.GetBlobClient(workspace + "/head.json");
    }

    public static AzureWorkspace FromEnvironment()
    {
        var account = Environment.GetEnvironmentVariable("RADIOMANAGER_STORAGE_ACCOUNT") ?? "";
        if (!Regex.IsMatch(account, "^[a-z0-9]{3,24}$", RegexOptions.CultureInvariant)) throw new ArgumentException("Configure the Azure Storage account name.");
        var credential = new DefaultAzureCredential(new DefaultAzureCredentialOptions { ExcludeInteractiveBrowserCredential = true });
        var tableOptions = new TableClientOptions(); tableOptions.Retry.MaxRetries = 2;
        var blobOptions = new BlobClientOptions(); blobOptions.Retry.MaxRetries = 0;
        var queueOptions = new QueueClientOptions { MessageEncoding = QueueMessageEncoding.None }; queueOptions.Retry.MaxRetries = 2;
        return new(new TableClient(new Uri($"https://{account}.table.core.windows.net"), "radiomanager", credential, tableOptions),
            new(new Uri($"https://{account}.blob.core.windows.net/records"), credential, blobOptions),
            new(new Uri($"https://{account}.blob.core.windows.net/attachments"), credential, blobOptions),
            new(new Uri($"https://{account}.queue.core.windows.net/work"), credential, queueOptions),
            Environment.GetEnvironmentVariable("RADIOMANAGER_WORKSPACE") ?? "main");
    }

    public static AzureWorkspace FromConnectionString(string connection, string workspace = "main", string tableName = "radiomanager", BlobClientOptions? blobOptions = null)
    {
        // Explicit local emulator support; production uses Entra credentials, never an account-key fallback.
        var table = new TableClient(connection, tableName);
        var queue = new QueueClient(connection, "work");
        blobOptions ??= new BlobClientOptions();
        blobOptions.RetryPolicy = null; blobOptions.Retry.MaxRetries = 0;
        var records = new BlobContainerClient(connection, "records", blobOptions);
        if (!table.Uri.IsLoopback || !queue.Uri.IsLoopback || !records.Uri.IsLoopback)
            throw new ArgumentException("Connection strings are supported only for loopback Storage emulation.");
        return new(table, records, new(connection, "attachments", blobOptions), queue, workspace);
    }

    // Deployment/emulator operation only. Runtime readiness never creates infrastructure.
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await table.CreateIfNotExistsAsync(ct);
        await records.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);
        await attachments.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);
        await Queue.CreateIfNotExistsAsync(cancellationToken: ct);
        await InitializeWorkspaceAsync(ct);
    }

    // Explicit bootstrap after IaC has provisioned storage. Never run this on application startup.
    public async Task InitializeWorkspaceAsync(CancellationToken ct = default)
    {
        if (!(await head.ExistsAsync(ct)).Value)
        {
            await foreach (var unused in table.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {workspace}"), maxPerPage: 1, select: ["RowKey"], cancellationToken: ct))
                throw new InvalidDataException("Workspace records exist without a committed head. Recovery is required.");
            await foreach (var unused in records.GetBlobsAsync(new GetBlobsOptions { Prefix = workspace + "/" }, ct))
                throw new InvalidDataException("Workspace objects exist without a committed head. Recovery is required.");
            await foreach (var unused in attachments.GetBlobsAsync(new GetBlobsOptions { Prefix = workspace + "/" }, ct))
                throw new InvalidDataException("Workspace originals exist without a committed head. Recovery is required.");
            var id = Guid.NewGuid().ToString("N");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new WorkspaceManifest(0, []), Json);
            await PutImmutable(records.GetBlobClient(CommitPath(id)), bytes, ct);
            try { await head.UploadAsync(BinaryData.FromObjectAsJson(new WorkspaceHead(1, id, Hash(bytes)), Json), new BlobUploadOptions { Conditions = new() { IfNoneMatch = ETag.All } }, ct); }
            catch (RequestFailedException e) when (e.Status is 409 or 412) { }
        }
        await EnsureReadyAsync(ct);
    }

    public async Task EnsureReadyAsync(CancellationToken ct = default)
    {
        _ = await ReadAsync(ct);
        if (!(await attachments.ExistsAsync(ct)).Value) throw new InvalidOperationException("Attachment storage is unavailable.");
        // Web can only send notifications. It needs no queue-read/settlement permission for durable edits.
        // The immutable current manifest may be empty; verify Table access independently.
        await foreach (var unused in table.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {workspace}"), maxPerPage: 1, select: ["RowKey"], cancellationToken: ct)) break;
    }

    public async Task<WorkspaceSnapshot> ReadAsync(CancellationToken ct = default)
    {
        var started = Stopwatch.GetTimestamp();
        var response = await head.DownloadContentAsync(ct);
        var finished = Stopwatch.GetTimestamp();
        var pointer = response.Value.Content.ToObjectFromJson<WorkspaceHead>(Json) ?? throw new InvalidDataException("Invalid workspace head.");
        if (pointer.Format != 1 || !Guid.TryParseExact(pointer.Commit, "N", out _)) throw new InvalidDataException("Unsupported workspace format.");
        var data = (await records.GetBlobClient(CommitPath(pointer.Commit)).DownloadContentAsync(ct)).Value.Content.ToArray();
        if (Hash(data) != pointer.Sha256) throw new InvalidDataException("Workspace manifest integrity check failed.");
        var manifest = JsonSerializer.Deserialize<WorkspaceManifest>(data, Json) ?? throw new InvalidDataException("Invalid workspace manifest.");
        return new(this, manifest, response.Value.Details.ETag, ServerTime(response.GetRawResponse()), started, finished);
    }

    // The callback may run once only: streams, source receipts and external effects must never be replayed automatically.
    public async Task<T> MutateAsync<T>(Func<WorkspaceTransaction, CancellationToken, Task<T>> action, CancellationToken ct = default)
    {
        var operation = Guid.NewGuid().ToString("N");
        var lease = head.GetBlobLeaseClient(Guid.NewGuid().ToString());
        Response<BlobLease> acquired;
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            wait.CancelAfter(TimeSpan.FromSeconds(70));
            while (true)
            {
                try { acquired = await lease.AcquireAsync(TimeSpan.FromSeconds(15), cancellationToken: wait.Token); break; }
                catch (RequestFailedException e) when (e.Status == 409 && e.ErrorCode == "LeaseAlreadyPresent")
                { await Task.Delay(Random.Shared.Next(50, 150), wait.Token); }
            }
        }
        try
        {
            var snapshot = await ReadAsync(ct);
            var tx = new WorkspaceTransaction(snapshot, ServerTime(acquired.GetRawResponse()).AddSeconds(16));
            var result = await action(tx, ct);
            // Idle reconciliation and already-committed duplicates need no permanent history entry.
            // Owned reads still publish a receipt so the storage server enforces their final fence.
            if (tx.Changes.Count == 0 && !tx.RequiresFence) return result;
            // An exact immutable receipt resolves a lost commit response without rerunning the callback.
            tx.Set("receipt:" + operation, new MutationReceipt<T>(result));
            var next = new Dictionary<string, string>(snapshot.Manifest.Records, StringComparer.Ordinal);
            var entities = new List<TableTransactionAction>();
            foreach (var (key, data) in tx.Changes)
            {
                if (data is null) { next.Remove(key); continue; }
                var version = key + ":" + Guid.NewGuid().ToString("N");
                var entity = new TableEntity(workspace, version) { ["Sha256"] = Hash(data) };
                if (data.Length <= 60000) entity["Payload"] = data;
                else
                {
                    var path = workspace + "/records/" + Hash(data) + ".json";
                    await PutImmutable(records.GetBlobClient(path), data, ct);
                    entity["Blob"] = path;
                }
                entities.Add(new(TableTransactionActionType.Add, entity)); next[key] = version;
            }
            // Binary properties expand as base64 on the wire. Forty 60 KB payloads leave
            // room for keys/headers below the 4 MiB transaction limit, not just its 100-row limit.
            // Every version remains invisible until the single head publication.
            foreach (var batch in entities.Chunk(40)) await table.SubmitTransactionAsync(batch, ct);
            var commit = Guid.NewGuid().ToString("N");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new WorkspaceManifest(checked(snapshot.Manifest.Generation + 1), next), Json);
            await PutImmutable(records.GetBlobClient(CommitPath(commit)), bytes, ct);
            try
            {
                await head.UploadAsync(BinaryData.FromObjectAsJson(new WorkspaceHead(1, commit, Hash(bytes)), Json),
                    new BlobUploadOptions { Conditions = new() { IfMatch = snapshot.ETag, LeaseId = lease.LeaseId } }, ct);
            }
            catch (Exception error) when (error is RequestFailedException or OperationCanceledException or IOException)
            {
                // Even a canceled caller may have committed. Recovery is bounded and never deletes staged bytes.
                using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    var current = await ReadAsync(recovery.Token);
                    var receipt = await current.GetAsync<MutationReceipt<T>>("receipt:" + operation, recovery.Token);
                    if (receipt is not null) { await NotifyAsync(tx, ct); return receipt.Value; }
                }
                catch (Exception) { throw new WorkspaceCommitUncertainException(); }
                if (error is RequestFailedException failed && failed.Status == 412) throw new WorkspaceLeaseExpiredException();
                throw new WorkspaceCommitUncertainException();
            }
            await NotifyAsync(tx, ct);
            return result;
        }
        finally
        {
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await lease.ReleaseAsync(cancellationToken: release.Token); }
            catch (Exception) { /* Expiry releases only this lease; never break another writer's lease. */ }
        }
    }

    public async Task<StoredBlob> UploadAttachmentAsync(Guid id, Stream input, CancellationToken ct = default)
    {
        // Ephemeral staging is not the durable original. Only verified Blob bytes may be referenced by a commit.
        var path = Path.Combine(Path.GetTempPath(), "radiomanager-" + Guid.NewGuid().ToString("N"));
        await using var staging = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[81920]; int read;
        while ((read = await input.ReadAsync(buffer, ct)) != 0)
        { hash.AppendData(buffer, 0, read); await staging.WriteAsync(buffer.AsMemory(0, read), ct); }
        var expected = new StoredBlob(staging.Length, Convert.ToHexString(hash.GetHashAndReset()));
        staging.Position = 0;
        var blob = attachments.GetBlobClient(workspace + "/" + id.ToString("N") + ".blob");
        try { await blob.UploadAsync(staging, new BlobUploadOptions { Conditions = new() { IfNoneMatch = ETag.All }, Metadata = new Dictionary<string, string> { ["sha256"] = expected.Sha256 } }, ct); }
        catch (RequestFailedException e) when (e.Status is 409 or 412) { }
        var stored = await blob.DownloadStreamingAsync(cancellationToken: ct);
        await using var stream = stored.Value.Content;
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        if (stored.Value.Details.ContentLength != expected.ByteLength || actual != expected.Sha256)
            throw new InvalidDataException("Attachment integrity check failed.");
        return expected;
    }

    public async Task<Stream> OpenAttachmentAsync(Guid id, CancellationToken ct = default)
    {
        try
        {
            return (await attachments.GetBlobClient(workspace + "/" + id.ToString("N") + ".blob").DownloadStreamingAsync(cancellationToken: ct)).Value.Content;
        }
        catch (RequestFailedException e) when (e.Status == 404 && e.ErrorCode == BlobErrorCode.BlobNotFound.ToString())
        {
            throw new FileNotFoundException("Attachment not found in storage.", e);
        }
    }

    internal async Task<byte[]> ReadRecordAsync(string version, CancellationToken ct)
    {
        var entity = (await table.GetEntityAsync<TableEntity>(workspace, version, cancellationToken: ct)).Value;
        byte[] data;
        if (entity.TryGetValue("Payload", out var inline) && inline is byte[] bytes) data = bytes;
        else
        {
            var path = entity.GetString("Blob");
            if (path is null || !path.StartsWith(workspace + "/records/", StringComparison.Ordinal)) throw new InvalidDataException("Invalid immutable record reference.");
            data = (await records.GetBlobClient(path).DownloadContentAsync(ct)).Value.Content.ToArray();
        }
        if (data.Length > MaximumRecordBytes || Hash(data) != entity.GetString("Sha256")) throw new InvalidDataException("Record integrity check failed.");
        return data;
    }

    private async Task NotifyAsync(WorkspaceTransaction tx, CancellationToken ct)
    {
        if (!tx.Changes.Any(change => change.Key.StartsWith("signal:", StringComparison.Ordinal) && change.Value is not null)) return;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct); bounded.CancelAfter(TimeSpan.FromSeconds(3));
        try { await Queue.SendMessageAsync(JsonSerializer.Serialize(new { version = 1, workspace }), TimeSpan.Zero, TimeSpan.FromDays(7), bounded.Token); }
        catch (Exception) { /* The committed signal remains authoritative; scheduled reconciliation repairs this gap. */ }
    }

    private string CommitPath(string id) => workspace + "/commits/" + id + ".json";
    private static async Task PutImmutable(BlobClient blob, byte[] bytes, CancellationToken ct)
    {
        if (bytes.Length > MaximumRecordBytes) throw new InvalidDataException("Storage record exceeds the safe processing bound.");
        try { await blob.UploadAsync(new BinaryData(bytes), new BlobUploadOptions { Conditions = new() { IfNoneMatch = ETag.All }, HttpHeaders = new() { ContentType = "application/json" } }, ct); }
        catch (RequestFailedException e) when (e.Status is 409 or 412) { }
        var observed = (await blob.DownloadContentAsync(ct)).Value.Content.ToArray();
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), SHA256.HashData(observed))) throw new InvalidDataException("Immutable Blob integrity check failed.");
    }
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal static DateTime ServerTime(Response response)
        => response.Headers.TryGetValue("Date", out var value) && DateTime.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time) ? time : throw new InvalidDataException("Storage server time is unavailable.");
    internal static void ValidateKey(string key)
    { if (!Regex.IsMatch(key, "^[A-Za-z0-9_.:~-]{1,256}$", RegexOptions.CultureInvariant)) throw new ArgumentException("Invalid record key."); }
    private sealed record MutationReceipt<T>(T Value);
}

public class WorkspaceSnapshot
{
    private readonly AzureWorkspace store;
    private readonly ConcurrentDictionary<string, Task<byte[]>> cache = new(StringComparer.Ordinal);
    private readonly DateTime serverTime;
    private readonly long requestStarted;
    private readonly long requestFinished;
    internal WorkspaceManifest Manifest { get; }
    internal ETag ETag { get; }
    public long Generation => Manifest.Generation;
    // Conservative upper bound includes the full request round trip and HTTP Date's one-second granularity.
    public DateTime UtcNow => serverTime.AddSeconds(1).Add(Stopwatch.GetElapsedTime(requestStarted));
    public DateTime UtcNowLowerBound => serverTime.Add(Stopwatch.GetElapsedTime(requestFinished));
    internal WorkspaceSnapshot(AzureWorkspace store, WorkspaceManifest manifest, ETag tag, DateTime time, long started, long finished)
    { this.store = store; Manifest = manifest; ETag = tag; serverTime = time; requestStarted = started; requestFinished = finished; }
    internal WorkspaceSnapshot(WorkspaceSnapshot other) : this(other.store, other.Manifest, other.ETag, other.serverTime, other.requestStarted, other.requestFinished) { }
    public virtual IEnumerable<string> Keys(string prefix = "") => Manifest.Records.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal);
    public virtual async Task<T?> GetAsync<T>(string key, CancellationToken ct = default) where T : class
    {
        AzureWorkspace.ValidateKey(key);
        if (!Manifest.Records.TryGetValue(key, out var version)) return null;
        var bytes = await cache.GetOrAdd(version, v => store.ReadRecordAsync(v, ct));
        return JsonSerializer.Deserialize<T>(bytes, AzureWorkspace.Json) ?? throw new InvalidDataException("Invalid typed record.");
    }
    public async Task<IReadOnlyList<T>> ListAsync<T>(string prefix, CancellationToken ct = default) where T : class
    {
        var keys = Keys(prefix).ToArray(); var result = new T[keys.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, keys.Length), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (i, token) => result[i] = await GetAsync<T>(keys[i], token) ?? throw new InvalidDataException("Missing committed record."));
        return result;
    }
}

public sealed class WorkspaceTransaction : WorkspaceSnapshot
{
    private readonly DateTime leaseUpperBound;
    internal Dictionary<string, byte[]?> Changes { get; } = new(StringComparer.Ordinal);
    internal bool RequiresFence { get; private set; }
    internal WorkspaceTransaction(WorkspaceSnapshot snapshot, DateTime leaseUpperBound) : base(snapshot)
    { this.leaseUpperBound = leaseUpperBound; }
    public void Set<T>(string key, T value) where T : class
    {
        AzureWorkspace.ValidateKey(key); ArgumentNullException.ThrowIfNull(value);
        var data = JsonSerializer.SerializeToUtf8Bytes(value, AzureWorkspace.Json);
        if (data.Length > AzureWorkspace.MaximumRecordBytes) throw new ArgumentException("Record exceeds the safe processing bound.");
        Changes[key] = data;
    }
    public void Delete(string key)
    {
        AzureWorkspace.ValidateKey(key);
        if (Manifest.Records.ContainsKey(key)) Changes[key] = null;
        else Changes.Remove(key);
    }
    // Consult the pinned manifest and this mutation's staged changes; no additional storage read or record version.
    public void SetIfAbsent<T>(string key, T value) where T : class
    {
        if (Changes.TryGetValue(key, out var staged) ? staged is not null : Manifest.Records.ContainsKey(key)) return;
        Set(key, value);
    }
    public override IEnumerable<string> Keys(string prefix = "") => base.Keys(prefix).Concat(Changes.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
        .Distinct(StringComparer.Ordinal).Where(k => !Changes.TryGetValue(k, out var value) || value is not null).Order(StringComparer.Ordinal);
    public override Task<T?> GetAsync<T>(string key, CancellationToken ct = default) where T : class
        => Changes.TryGetValue(key, out var bytes)
            ? Task.FromResult(bytes is null ? null : JsonSerializer.Deserialize<T>(bytes, AzureWorkspace.Json)) : base.GetAsync<T>(key, ct);
    // Every owned write uses a lease that the STORAGE SERVER will reject no later than its attempt deadline.
    // There is deliberately no renewal API: a delayed final publication cannot extend its own permission.
    public Task FenceAsync(DateTime deadlineUtc, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Break is approximate and unowned; it cannot prove a hard deadline. Never call it or renew this lease.
        if (deadlineUtc.Kind != DateTimeKind.Utc || deadlineUtc <= UtcNow || deadlineUtc <= leaseUpperBound)
            throw new WorkspaceLeaseExpiredException();
        RequiresFence = true;
        return Task.CompletedTask;
    }
}
