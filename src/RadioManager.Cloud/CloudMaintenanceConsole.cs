using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using MySqlConnector;
using RadioManager.Backend;
using RadioManager.Storage;
using RadioManager.Telegram;

namespace RadioManager.Cloud;

// Explicit client/environment injection for owned emulator tests, never a production configuration switch.
public sealed class CloudMaintenanceClients
{
    public Func<string, string?> ReadEnvironment { get; init; } = Environment.GetEnvironmentVariable;
    public Func<Uri, BlobContainerClient> BackupContainer { get; init; } = uri => new(uri, Credential(), BlobOptions());
    public Func<Uri, BlobClient> PrivateKeyRing { get; init; } = uri => new(uri, Credential(), BlobOptions());
    private static BlobClientOptions BlobOptions() { var options = new BlobClientOptions(); options.Retry.MaxRetries = 0; return options; }
    private static DefaultAzureCredential Credential()
    {
        if (!Guid.TryParseExact(Environment.GetEnvironmentVariable("AZURE_CLIENT_ID"), "D", out _)) throw new ArgumentException("CloudConfigurationInvalid");
        Environment.SetEnvironmentVariable("AZURE_TOKEN_CREDENTIALS", "ManagedIdentityCredential");
        return new(new DefaultAzureCredentialOptions { ExcludeInteractiveBrowserCredential = true });
    }
}

public sealed record CloudBackupPublication(string ArchiveBlob, string PrivateKeyRingBlob, string ArchiveSha256, CloudBackupReceipt Receipt);

/// <summary>
/// Finite operator commands; secrets and paths are environment-only, never command arguments.
/// migrate-mysql --quiesced: RADIOMANAGER_MIGRATION_MYSQL, _ATTACHMENTS and _ARCHIVE (full prefixes).
/// Writes a new private archive and sibling .report.json; exit 3 means unresolved mappings, NOT permission to activate.
/// restore --quiesced --activate: RADIOMANAGER_RESTORE_ARCHIVE plus the normal managed-identity workspace settings.
/// Requires an already initialized, unserved, empty destination; never merges, provisions or starts services.
/// backup: normal workspace settings, AZURE_CLIENT_ID matching RADIOMANAGER_RECOVERY_CLIENT_ID and distinct from
/// every comma-separated RADIOMANAGER_RUNTIME_CLIENT_IDS entry; RADIOMANAGER_BACKUP_CONTAINER_URI must identify
/// /backups in a DIFFERENT Azure account; RADIOMANAGER_KEY_RING_URI must identify /keys/&lt;blob&gt; in the source account.
/// Uploads immutable .zip and separate secret .keys, then a verified .receipt.json completion marker.
/// All commands accept RADIOMANAGER_MAINTENANCE_TIMEOUT_SECONDS (30..86400, default 3600).
/// For migration/restore, quiescence is an operator attestation: stop source/destination writers and settle ambiguous sends/leases
/// independently. This executable never contacts Telegram, controls services, restores keys or switches authority.
/// </summary>
public static class CloudMaintenanceConsole
{
    public static bool IsCommand(string command) => command is "migrate-mysql" or "backup" or "restore";

    public static async Task<int> RunAsync(string[] args, Func<AzureWorkspace> workspaceFactory,
        CancellationToken ct = default, CloudMaintenanceClients? clients = null)
    {
        if (!ValidArguments(args)) { Console.Error.WriteLine("CloudCommandInvalid"); return 2; }
        clients ??= new();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var text = clients.ReadEnvironment("RADIOMANAGER_MAINTENANCE_TIMEOUT_SECONDS");
            var seconds = text is null ? 3600 : int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
            if (seconds is < 30 or > 86400) throw new ArgumentException("CloudConfigurationInvalid");
            deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
            deadline.Token.ThrowIfCancellationRequested();
            return args[0] switch
            {
                "migrate-mysql" => await MigrateAsync(clients.ReadEnvironment, deadline.Token),
                "backup" => await BackupAsync(workspaceFactory, clients, deadline.Token),
                _ => await RestoreAsync(workspaceFactory, clients.ReadEnvironment, deadline.Token)
            };
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("CloudCancelled"); return 1; }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or JsonException)
        { Console.Error.WriteLine("CloudConfigurationInvalid"); return 2; }
        catch (InvalidDataException) { Console.Error.WriteLine("CloudMaintenanceValidationFailed"); return 3; }
        catch (Exception) { Console.Error.WriteLine("CloudMaintenanceUnavailable"); return 1; }
    }

    private static bool ValidArguments(string[] args) => args.Length > 0 && args[0] switch
    {
        "backup" => args.Length == 1,
        "migrate-mysql" => args.Length == 2 && args[1] == "--quiesced",
        "restore" => args.Length == 3 && args[1] == "--quiesced" && args[2] == "--activate",
        _ => false
    };

    private static async Task<int> MigrateAsync(Func<string, string?> read, CancellationToken ct)
    {
        var connection = Required(read, "RADIOMANAGER_MIGRATION_MYSQL");
        if (string.IsNullOrEmpty(new MySqlConnectionStringBuilder(connection).Database)) throw new ArgumentException("CloudConfigurationInvalid");
        var originals = Required(read, "RADIOMANAGER_MIGRATION_ATTACHMENTS");
        PrivateDirectory(originals);
        var output = Required(read, "RADIOMANAGER_MIGRATION_ARCHIVE");
        NewPrivatePath(output); NewPrivatePath(output + ".report.json");
        // Exactly the existing consistent read-only snapshot, byte verifier and schema-specific Telegram converter.
        await using var plan = await CloudMigration.PrepareAsync(connection, originals, new CloudTelegramMigration(), ct);
        await WritePrivateAsync(output + ".report.json", stream => JsonSerializer.SerializeAsync(stream, plan.Report, cancellationToken: ct), ct);
        await WritePrivateAsync(output, stream => plan.WriteStagingArchiveAsync(stream, ct), ct);
        await using (var input = OpenPrivate(output))
        await using (var package = await WorkspaceArchive.OpenAsync(input, ct))
        {
            if (plan.Report.CutoverAllowed) await CloudBackup.ValidateAsync(package, ct);
        }
        Console.WriteLine(FormattableString.Invariant($"CloudMigrationPrepared records={plan.Report.RuntimeRecords} archivedRows={plan.Report.ArchivedRows} attachments={plan.Report.Attachments} gaps={plan.Report.Gaps.Count}"));
        if (!plan.Report.CutoverAllowed) { Console.Error.WriteLine("CloudMigrationBlocked"); return 3; }
        return 0;
    }

    private static async Task<int> RestoreAsync(Func<AzureWorkspace> workspaceFactory, Func<string, string?> read, CancellationToken ct)
    {
        await using var input = OpenPrivate(Required(read, "RADIOMANAGER_RESTORE_ARCHIVE"));
        // Validate every byte, domain reference and migration gate before constructing a target client.
        await using (var package = await WorkspaceArchive.OpenAsync(input, ct)) await CloudBackup.ValidateAsync(package, ct);
        input.Position = 0;
        var destination = workspaceFactory();
        var receipt = await CloudBackup.RestoreAsync(destination, input, ct);
        var actual = await destination.ReadAsync(ct);
        if (actual.Generation != receipt.Generation || actual.Keys().Count() != receipt.Records) throw new InvalidDataException("RestoreReadbackInvalid");
        Console.WriteLine(FormattableString.Invariant($"CloudRestoreCompleted records={receipt.Records} attachments={receipt.Attachments} generation={receipt.Generation}"));
        return 0;
    }

    private static async Task<int> BackupAsync(Func<AzureWorkspace> workspaceFactory, CloudMaintenanceClients clients, CancellationToken ct)
    {
        var read = clients.ReadEnvironment;
        var recovery = Identity(Required(read, "RADIOMANAGER_RECOVERY_CLIENT_ID"));
        if (Identity(Required(read, "AZURE_CLIENT_ID")) != recovery) throw new ArgumentException("CloudConfigurationInvalid");
        var runtime = Required(read, "RADIOMANAGER_RUNTIME_CLIENT_IDS").Split(',');
        if (runtime.Length is < 1 or > 16 || runtime.Select(Identity).Any(id => id == recovery)) throw new ArgumentException("CloudConfigurationInvalid");
        var account = Required(read, "RADIOMANAGER_STORAGE_ACCOUNT");
        if (!Regex.IsMatch(account, "^[a-z0-9]{3,24}$", RegexOptions.CultureInvariant)) throw new ArgumentException("CloudConfigurationInvalid");
        var target = AzureBlobUri(Required(read, "RADIOMANAGER_BACKUP_CONTAINER_URI"));
        var keys = AzureBlobUri(Required(read, "RADIOMANAGER_KEY_RING_URI"));
        if (target.AbsolutePath != "/backups" || target.Host == account + ".blob.core.windows.net" ||
            keys.Host != account + ".blob.core.windows.net" || !keys.AbsolutePath.StartsWith("/keys/", StringComparison.Ordinal) || keys.AbsolutePath.Length <= 6)
            throw new ArgumentException("CloudConfigurationInvalid");
        var source = workspaceFactory();
        var container = clients.BackupContainer(target);
        var keyRing = clients.PrivateKeyRing(keys);
        await using var archive = WorkspaceArchive.PrivateTemporaryFile();
        await using var keyOutput = WorkspaceArchive.PrivateTemporaryFile();
        var receipt = await CloudBackup.ExportAsync(source, archive, keyRing, keyOutput, ct);
        var prefix = source.Name + "/" + Guid.NewGuid().ToString("N");
        var archiveHash = await UploadVerifiedAsync(container.GetBlobClient(prefix + ".zip"), archive, ct);
        var keyHash = await UploadVerifiedAsync(container.GetBlobClient(prefix + ".keys"), keyOutput, ct);
        if (receipt.PrivateKeyRing?.Sha256 != keyHash) throw new InvalidDataException("KeyReadbackInvalid");
        var publication = new CloudBackupPublication(prefix + ".zip", prefix + ".keys", archiveHash, receipt);
        await using var marker = WorkspaceArchive.PrivateTemporaryFile();
        await JsonSerializer.SerializeAsync(marker, publication, cancellationToken: ct);
        await UploadVerifiedAsync(container.GetBlobClient(prefix + ".receipt.json"), marker, ct);
        Console.WriteLine("CloudBackupCompleted " + prefix + ".receipt.json");
        return 0;
    }

    private static async Task<string> UploadVerifiedAsync(BlobClient destination, Stream source, CancellationToken ct)
    {
        source.Position = 0; var expected = Convert.ToHexString(await SHA256.HashDataAsync(source, ct)); source.Position = 0;
        var uploaded = await destination.UploadAsync(source, new BlobUploadOptions
        { Conditions = new() { IfNoneMatch = ETag.All }, HttpHeaders = new() { ContentType = "application/octet-stream" } }, ct);
        var readback = await destination.DownloadStreamingAsync(new BlobDownloadOptions { Conditions = new() { IfMatch = uploaded.Value.ETag } }, ct);
        await using var actual = readback.Value.Content;
        if (readback.Value.Details.ContentLength != source.Length || Convert.ToHexString(await SHA256.HashDataAsync(actual, ct)) != expected)
            throw new InvalidDataException("BackupReadbackInvalid");
        return expected;
    }

    private static string Required(Func<string, string?> read, string key) => read(key) is { Length: > 0 } value ? value : throw new ArgumentException("CloudConfigurationInvalid");
    private static Guid Identity(string text) => Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty ? id : throw new ArgumentException("CloudConfigurationInvalid");
    private static Uri AzureBlobUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !Regex.IsMatch(uri.Host, "^[a-z0-9]{3,24}\\.blob\\.core\\.windows\\.net$", RegexOptions.CultureInvariant) ||
            value.Contains('%') || value.Contains('\\') || value != uri.AbsoluteUri)
            throw new ArgumentException("CloudConfigurationInvalid");
        return uri;
    }

    private static void NoLinks(string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("CloudConfigurationInvalid");
    }
    private static void PrivateDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path)) throw new ArgumentException("CloudConfigurationInvalid");
        NoLinks(path);
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0) throw new ArgumentException("CloudConfigurationInvalid");
    }
    private static void NewPrivatePath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || File.Exists(path) || Directory.Exists(path)) throw new ArgumentException("CloudConfigurationInvalid");
        PrivateDirectory(Path.GetDirectoryName(path)!);
    }
    private static FileStream OpenPrivate(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) throw new ArgumentException("CloudConfigurationInvalid");
        PrivateDirectory(Path.GetDirectoryName(path)!); NoLinks(path);
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)) != 0)
            throw new ArgumentException("CloudConfigurationInvalid");
        var result = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
        if (result.Length > WorkspaceArchive.MaximumArchiveBytes) { result.Dispose(); throw new InvalidDataException("ArchiveBoundExceeded"); }
        return result;
    }
    private static async Task WritePrivateAsync(string path, Func<Stream, Task> write, CancellationToken ct)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var output = new FileStream(path, options);
        await write(output); await output.FlushAsync(ct); output.Flush(flushToDisk: true);
    }
}
