using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using RadioManager.Storage;

namespace RadioManager.Backend;

public sealed record CloudPrivateKeyBackupReceipt(long ByteLength, string Sha256);
public sealed record CloudBackupReceipt(WorkspaceArchiveReceipt Workspace, CloudPrivateKeyBackupReceipt? PrivateKeyRing);

/// <summary>Explicit operator primitives; no environment/credential discovery, cutover, queue replay or source deletion.
/// A data backup alone DOES NOT restore authentication. An optional key-ring source must be explicitly injected
/// using a read-only recovery identity from a separate PRIVATE keys container. Protect its independent output
/// as secret recovery material; this API never uploads keys into the data archive or the application containers.</summary>
public static class CloudBackup
{
    private static readonly JsonSerializerOptions Strict = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public static async Task<CloudBackupReceipt> ExportAsync(AzureWorkspace source, Stream output,
        BlobClient? privateKeyRing = null, Stream? privateKeyOutput = null, CancellationToken ct = default)
    {
        if ((privateKeyRing is null) != (privateKeyOutput is null)) throw new ArgumentException("Key recovery requires both an explicit Blob source and a separate private output.");
        if (privateKeyRing is not null && (privateKeyRing.BlobContainerName is "records" or "attachments" ||
            (!privateKeyRing.Uri.IsLoopback && privateKeyRing.Uri.Scheme != Uri.UriSchemeHttps)))
            throw new ArgumentException("Key recovery requires a separate private keys container and secure endpoint.");
        await using var staged = WorkspaceArchive.PrivateTemporaryFile();
        var receipt = await source.ExportArchiveAsync(staged, ct); staged.Position = 0;
        await using (var package = await WorkspaceArchive.OpenAsync(staged, ct)) await ValidateAsync(package, ct);
        CloudPrivateKeyBackupReceipt? keys = null;
        if (privateKeyRing is not null)
        {
            var properties = await privateKeyRing.GetPropertiesAsync(cancellationToken: ct);
            if (properties.Value.ContentLength > 16 * 1024 * 1024) throw new InvalidDataException("Private key-ring recovery bound exceeded.");
            var response = await privateKeyRing.DownloadStreamingAsync(new BlobDownloadOptions { Conditions = new() { IfMatch = properties.Value.ETag } }, ct);
            await using var input = response.Value.Content;
            await using var keyStaging = WorkspaceArchive.PrivateTemporaryFile();
            await WorkspaceArchive.CopyBoundedAsync(input, keyStaging, 16 * 1024 * 1024, ct);
            if (keyStaging.Length != properties.Value.ContentLength) throw new InvalidDataException("Private key-ring recovery length mismatch.");
            keyStaging.Position = 0; var hash = Convert.ToHexString(await SHA256.HashDataAsync(keyStaging, ct));
            keyStaging.Position = 0; await keyStaging.CopyToAsync(privateKeyOutput!, ct);
            keys = new(keyStaging.Length, hash);
        }
        staged.Position = 0; await staged.CopyToAsync(output, ct);
        return new(receipt, keys);
    }

    public static async Task<WorkspaceArchiveReceipt> RestoreAsync(AzureWorkspace destination, Stream input, CancellationToken ct = default)
    {
        await using var package = await WorkspaceArchive.OpenAsync(input, ct);
        await ValidateAsync(package, ct); // Domain checks precede even target reservation.
        return await destination.ImportArchiveAsync(package, ct);
    }

    // Previously archived legacy rows preserve evidence, NOT runtime behavior.
    // All current domain rows must form a complete, consistent identity graph before activation.
    public static async Task ValidateAsync(WorkspaceArchive package, CancellationToken ct = default)
    {
        if (package.Manifest.Records.Any(x => x.Key == "legacy-catalog" || x.Key!.StartsWith("legacy-sql:", StringComparison.Ordinal)) &&
            !package.Manifest.Records.Any(x => x.Key == "migration-gate")) throw new InvalidDataException("SQL staging archive lacks its required migration gate.");
        var topics = new Dictionary<Guid, (long Revision, string? Source, DateTime? InlineDate)>();
        var markedTopics = new HashSet<Guid>();
        var demoTopics = new HashSet<Guid>();
        var newsDates = new Dictionary<Guid, DateTime>();
        var locations = new Dictionary<Guid, CloudLocationRecord>(); var episodes = new Dictionary<Guid, CloudEpisodeRecord>();
        var inboxPositions = new Dictionary<Guid, long>();
        var sources = new Dictionary<string, CloudSourceRecord>(StringComparer.Ordinal); var completions = new List<CloudCompletionRecord>();
        var processing = new List<ProcessingDiagnostics>(); CloudCurrentRecord? current = null;
        var pictureTopics = new HashSet<Guid>();
        var pictureInputs = new HashSet<Guid>();
        var headlineTopics = new HashSet<Guid>();
        var duplicateLinks = new List<DuplicateLinks>();
        foreach (var entry in package.Manifest.Records)
        {
            var key = entry.Key!;
            // No deserialization/reserialization of unknown operational payloads: retain exact original bytes.
            var bytes = await package.ReadRecordAsync(entry, ct);
            if (key == "migration-gate")
            {
                var gate = Decode<CloudMigrationGate>(bytes, "Ready", "Gaps");
                if (!gate.Ready || gate.Gaps is null || gate.Gaps.Count != 0) throw new InvalidDataException("Unresolved operational migration mappings prohibit activation.");
            }
            else if (key.StartsWith("topic:", StringComparison.Ordinal))
            {
                var row = Decode<CloudTopicRecord>(bytes, "Id", "OriginalContent", "Title", "FinalContent", "Source", "SourceUniqueId", "Revision", "Attachments");
                if (key != CloudRecords.TopicKey(row.Id) || row.Id == Guid.Empty || row.Revision < 1 || row.OriginalContent is null || row.FinalContent is null || row.Source is null || row.Attachments is null ||
                    row.SourceUniqueId is { Length: 0 or > 512 } || !topics.TryAdd(row.Id, (row.Revision, row.SourceUniqueId, row.NewsDateUtc))) throw new InvalidDataException("Invalid Topic recovery identity.");
                if (row.NewsDateUtc is DateTime inline && !new CloudNewsDate(row.Id, inline).IsValid) throw new InvalidDataException("Invalid inline Topic news date.");
                var attachmentIds = new HashSet<Guid>();
                foreach (var attachment in row.Attachments)
                    if (attachment.Id == Guid.Empty || !attachmentIds.Add(attachment.Id) || attachment.FileName is null || attachment.MediaType is null || attachment.MediaType.Length > 255 ||
                        !Enum.IsDefined(attachment.Kind) || attachment.ByteLength < 0) throw new InvalidDataException("Invalid Topic attachment metadata.");
                if (row.Attachments.Any(PreparationInput.IsPicture)) pictureTopics.Add(row.Id);
            }
            else if (key.StartsWith(CloudPictureInput.Prefix, StringComparison.Ordinal))
            {
                var row = Decode<CloudPictureInput>(bytes, "TopicId", "Text");
                if (!row.IsValid || key != CloudPictureInput.Key(row.TopicId) || !pictureInputs.Add(row.TopicId))
                    throw new InvalidDataException("Invalid picture input record.");
            }
            else if (key.StartsWith(CloudNewsDate.Prefix, StringComparison.Ordinal))
            {
                var row = Decode<CloudNewsDate>(bytes, "TopicId", "NewsDateUtc");
                if (!row.IsValid || key != CloudNewsDate.Key(row.TopicId) || !newsDates.TryAdd(row.TopicId, row.NewsDateUtc))
                    throw new InvalidDataException("Invalid Topic news date record.");
            }
            else if (key.StartsWith(CloudDemoFlag.Prefix, StringComparison.Ordinal))
            {
                var row = Decode<CloudDemoFlag>(bytes, "TopicId");
                if (row.TopicId == Guid.Empty || key != CloudDemoFlag.Key(row.TopicId) || !demoTopics.Add(row.TopicId))
                    throw new InvalidDataException("Invalid Topic demo record.");
            }
            else if (key.StartsWith(CloudTopicMarker.Prefix, StringComparison.Ordinal))
            {
                var row = Decode<CloudTopicMarker>(bytes, "TopicId", "Marker");
                if (!row.IsValid || key != CloudTopicMarker.Key(row.TopicId) || !markedTopics.Add(row.TopicId))
                    throw new InvalidDataException("Invalid Topic marker record.");
            }
            else if (key.StartsWith("location:", StringComparison.Ordinal))
            {
                var row = Decode<CloudLocationRecord>(bytes, "TopicId", "Folder", "EpisodeId", "EpisodeOrder");
                var folder = row.Folder is SystemFolder f && Enum.IsDefined(f) && row.EpisodeId is null && row.EpisodeOrder is null;
                var episode = row.Folder is null && row.EpisodeId is not null && row.EpisodeOrder >= 0;
                if (key != CloudRecords.LocationKey(row.TopicId) || (!folder && !episode) || !locations.TryAdd(row.TopicId, row)) throw new InvalidDataException("Invalid Topic location recovery identity.");
            }
            else if (key.StartsWith(CloudRecords.InboxPositionPrefix, StringComparison.Ordinal))
            {
                var row = Decode<CloudInboxPosition>(bytes, "TopicId", "Position");
                if (key != CloudRecords.InboxPositionKey(row.TopicId) || row.Position < 0 || !inboxPositions.TryAdd(row.TopicId, row.Position))
                    throw new InvalidDataException("Invalid Inbox recovery position.");
            }
            else if (key.StartsWith("episode:", StringComparison.Ordinal))
            {
                var row = Decode<CloudEpisodeRecord>(bytes, "Id", "BroadcastDate", "Theme", "Aired", "Revision");
                if (key != CloudRecords.EpisodeKey(row.Id) || row.Id == Guid.Empty || row.Revision < 1 || !episodes.TryAdd(row.Id, row)) throw new InvalidDataException("Invalid Episode recovery identity.");
            }
            else if (key == CloudNewsReportService.WordingKey)
            {
                var wording = Decode<NewsReportWording>(bytes, "Opening", "Closing", "Revision");
                if (!wording.IsValid || wording.Revision < 1) throw new InvalidDataException("Invalid news report wording.");
            }
            else if (key.StartsWith("report-headline:", StringComparison.Ordinal))
            {
                var h = Decode<ReportHeadline>(bytes, "TopicId", "TitleHash", "IncludeTitle");
                if (!h.IsValid || key != ReportHeadline.Key(h.TopicId) || !headlineTopics.Add(h.TopicId)) throw new InvalidDataException("Invalid report headline decision.");
            }
            else if (key.StartsWith(DuplicateLinks.Prefix, StringComparison.Ordinal))
            {
                var links = Decode<DuplicateLinks>(bytes, "TopicId", "AttemptId", "TargetIds");
                if (!links.IsValid || key != DuplicateLinks.Key(links.TopicId)) throw new InvalidDataException("Invalid duplicate link identity.");
                duplicateLinks.Add(links);
            }
            else if (key == "current")
            {
                current = Decode<CloudCurrentRecord>(bytes, "Generation", "EpisodeId");
                if (current.Generation < 1) throw new InvalidDataException("Invalid current Episode generation.");
            }
            else if (key.StartsWith("source:", StringComparison.Ordinal))
            {
                var row = Decode<CloudSourceRecord>(bytes, "SourceUniqueId", "TopicId");
                if (string.IsNullOrEmpty(row.SourceUniqueId) || row.SourceUniqueId.Length > 512 || key != SourceKey(row.SourceUniqueId) || !sources.TryAdd(row.SourceUniqueId, row))
                    throw new InvalidDataException("Invalid source uniqueness recovery identity.");
            }
            else if (key.StartsWith("processing:", StringComparison.Ordinal))
            {
                var row = Decode<ProcessingDiagnostics>(bytes, "TopicId", "AttemptId", "AttemptNumber", "LeaseUntilUtc", "RetryAtUtc", "FailureCount", "Stage", "Error", "UpdatedAtUtc");
                if (key != CloudRecords.ProcessingKey(row.TopicId) || row.AttemptNumber < 0 || row.FailureCount < 0 || !Enum.IsDefined(row.Stage) ||
                    (row.Error is ProcessingError error && !Enum.IsDefined(error)) || (row.AttemptId is null) != (row.LeaseUntilUtc is null) ||
                    row.UpdatedAtUtc.Kind != DateTimeKind.Utc || (row.LeaseUntilUtc is DateTime lease && lease.Kind != DateTimeKind.Utc) ||
                    (row.RetryAtUtc is DateTime retry && retry.Kind != DateTimeKind.Utc)) throw new InvalidDataException("Invalid processing recovery state.");
                processing.Add(row);
            }
            else if (key.StartsWith("completion:", StringComparison.Ordinal))
            {
                var row = Decode<CloudCompletionRecord>(bytes, "AttemptId", "TopicId", "SourceUniqueId", "Title", "FinalFolder", "CreatedAtUtc", "ReviewToken", "TopicRevision");
                if (key != CloudRecords.CompletionKey(row.AttemptId) || row.AttemptId == Guid.Empty || row.TopicRevision < 1 ||
                    row.FinalFolder is not (SystemFolder.Inbox or SystemFolder.Review or SystemFolder.Duplicates or SystemFolder.ParsingErrors) ||
                    row.CreatedAtUtc.Kind != DateTimeKind.Utc || (row.ReviewToken is string token && !Guid.TryParseExact(token, "N", out _))) throw new InvalidDataException("Invalid completion recovery state.");
                completions.Add(row);
            }
        }
        if (!topics.Keys.ToHashSet().SetEquals(locations.Keys)) throw new InvalidDataException("Topic and location recovery counts disagree.");
        if (!pictureInputs.IsSubsetOf(pictureTopics)) throw new InvalidDataException("Picture input recovery requires a Topic with a picture.");
        if (demoTopics.Any(id => !topics.ContainsKey(id))) throw new InvalidDataException("Topic demo recovery reference is missing.");
        if (markedTopics.Any(id => !topics.ContainsKey(id))) throw new InvalidDataException("Topic marker recovery reference is missing.");
        foreach (var (id, date) in newsDates)
            if (!topics.TryGetValue(id, out var topic) || topic.InlineDate is DateTime inline && inline != date)
                throw new InvalidDataException("Topic news date recovery reference is inconsistent.");
        if (inboxPositions.Keys.Any(id => locations.GetValueOrDefault(id)?.Folder != SystemFolder.Inbox) ||
            inboxPositions.Values.Distinct().Count() != inboxPositions.Count)
            throw new InvalidDataException("Recovered Inbox membership/order is inconsistent.");
        var positions = new HashSet<(Guid, long)>();
        foreach (var row in locations.Values)
            if (row.EpisodeId is Guid episode && (!episodes.ContainsKey(episode) || !positions.Add((episode, row.EpisodeOrder!.Value))))
                throw new InvalidDataException("Recovered Episode membership/order is inconsistent.");
        if (current?.EpisodeId is Guid currentId && !episodes.ContainsKey(currentId)) throw new InvalidDataException("Current Episode recovery reference is missing.");
        foreach (var (id, topic) in topics)
            if (topic.Source is string source && (!sources.TryGetValue(source, out var row) || row.TopicId != id)) throw new InvalidDataException("Topic source uniqueness index is missing.");
        foreach (var (source, row) in sources)
            if (!topics.TryGetValue(row.TopicId, out var topic) || topic.Source != source) throw new InvalidDataException("Source uniqueness reference is inconsistent.");
        foreach (var row in processing)
            if (!topics.ContainsKey(row.TopicId)) throw new InvalidDataException("Processing Topic recovery reference is missing.");
        if (headlineTopics.Any(id => !topics.ContainsKey(id))) throw new InvalidDataException("Report headline Topic recovery reference is missing.");
        foreach (var row in completions)
            if (!topics.TryGetValue(row.TopicId, out var topic) || topic.Revision < row.TopicRevision) throw new InvalidDataException("Completion Topic recovery reference is inconsistent.");
        var completionLinks = completions.Where(c => DuplicateLinks.IsRelevant(c.FinalFolder)).ToDictionary(c => c.AttemptId, c => c.TopicId);
        foreach (var links in duplicateLinks)
            if (!DuplicateLinks.IsRelevant(locations.GetValueOrDefault(links.TopicId)?.Folder) ||
                links.AttemptId is Guid attempt && completionLinks.GetValueOrDefault(attempt) != links.TopicId)
                throw new InvalidDataException("Duplicate link recovery reference is inconsistent.");
    }

    internal static string SourceKey(string sourceId) => "source:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId)));
    private static T Decode<T>(byte[] bytes, params string[] required) where T : class
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            foreach (var name in required) if (!doc.RootElement.TryGetProperty(name, out _)) throw new InvalidDataException("Missing recovery schema field.");
            return JsonSerializer.Deserialize<T>(bytes, Strict) ?? throw new InvalidDataException("Invalid recovery record schema.");
        }
        catch (JsonException) { throw new InvalidDataException("Invalid recovery record schema."); }
    }
}
