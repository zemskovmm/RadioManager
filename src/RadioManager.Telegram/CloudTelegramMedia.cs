using System.Security.Cryptography;
using System.Text.Json;
using RadioManager.Backend;
using RadioManager.Storage;

namespace RadioManager.Telegram;

public sealed record CloudTelegramMediaRecord(string SourceHash, DateTime CreatedAtUtc, IReadOnlyList<AttachmentInfo> Originals)
{
    public bool Available { get; init; } = true;
    public string State { get; init; } = "Staged";
    public string? CapabilityIdentity { get; init; }
    public string? Interpretation { get; init; }
}
public sealed partial class CloudTelegramRuntime
{
    private string MediaKey(CloudTelegramSource source) => "telegram-media:" + BotId + ":" + source.ChatId + ":" + source.MessageId;
    private async Task RequireOwnerAsync(WorkspaceTransaction tx, CloudTelegramSource source, CancellationToken ct)
    {
        var row = await tx.GetAsync<CloudTelegramSource>(source.Key, ct);
        if (row is not { State: "Working" } || row.Owner != source.Owner || row.LeaseUntilUtc is not DateTime until || until <= tx.UtcNowLowerBound) throw new WorkspaceLeaseExpiredException();
        await tx.FenceAsync(until, ct);
        if (!await access.IsCurrentAsync(source.SenderId, source.InternalUser, ct)) throw new TelegramFailure("routing-unauthorized", permanent: true);
    }
    private async Task<CloudTelegramMediaRecord> StageAsync(CloudTelegramSource source, JsonElement update, CancellationToken ct)
    {
        var snapshot = await workspace.ReadAsync(ct);
        var retained = await snapshot.GetAsync<CloudTelegramMediaRecord>(MediaKey(source), ct);
        if (retained is not null)
        {
            if (retained.SourceHash != source.PayloadHash) throw new TelegramFailure("media-source-rejected", permanent: true);
            if (retained.CreatedAtUtc.AddHours(24) <= snapshot.UtcNowLowerBound || !retained.Available)
                return retained with { Available = false, State = "Expired" };
            return retained;
        }
        var message = update.GetProperty("message"); var files = new List<AttachmentInfo>(); long total = 0;
        async Task Download(JsonElement file, string name, string type, AttachmentKind kind)
        {
            if (file.TryGetProperty("file_size", out var size) && (!size.TryGetInt64(out var length) || length > CloudTelegramApi.FileLimit || length < 0)) throw new TelegramFailure("attachment-size-rejected", permanent: true);
            var id = Text(file, "file_id"); if (string.IsNullOrWhiteSpace(id) || id.Length > 512) throw new TelegramFailure("attachment-id-rejected", permanent: true);
            var bytes = await api.Download(id, ct); total += bytes.Length;
            if (total > 12 * 1024 * 1024) throw new TelegramFailure("media-size-rejected", permanent: true);
            var attachmentId = Guid.NewGuid();
            var stored = await workspace.UploadAttachmentAsync(attachmentId, new MemoryStream(bytes, false), ct);
            files.Add(new(attachmentId, name, type, kind, stored.ByteLength, stored.Sha256));
        }
        if (message.TryGetProperty("photo", out var photos) && photos.ValueKind == JsonValueKind.Array && photos.GetArrayLength() > 0)
        {
            if (photos.GetArrayLength() > 20) throw new TelegramFailure("photo-renditions-rejected", permanent: true);
            var photo = photos.EnumerateArray().OrderByDescending(p => (long)p.GetProperty("width").GetInt32() * p.GetProperty("height").GetInt32()).First();
            await Download(photo, "image.jpg", "image/jpeg", AttachmentKind.OriginalImage);
        }
        if (message.TryGetProperty("voice", out var voice) && voice.ValueKind == JsonValueKind.Object)
        {
            var (name, type) = Text(voice, "mime_type") switch { "audio/mpeg" => ("voice.mp3", "audio/mpeg"), "audio/mp4" => ("voice.m4a", "audio/mp4"), _ => ("voice.ogg", "audio/ogg") };
            await Download(voice, name, type, AttachmentKind.OriginalVoice);
        }
        var mediaKeys = snapshot.Keys("telegram-media:").ToHashSet(StringComparer.Ordinal);
        var activeKeys = new List<string>();
        foreach (var key in mediaKeys)
            if (await snapshot.GetAsync<CloudTelegramMediaRecord>(key, ct) is { Available: true } row && row.CreatedAtUtc.AddHours(24) > snapshot.UtcNowLowerBound)
                activeKeys.Add(key);
        if (activeKeys.Count > 32) throw new TelegramFailure("media-staging-full", 60);
        return await workspace.MutateAsync<CloudTelegramMediaRecord>(async (tx, token) =>
        {
            await RequireOwnerAsync(tx, source, token);
            var existing = await tx.GetAsync<CloudTelegramMediaRecord>(MediaKey(source), token);
            if (existing is not null) return existing;
            if (tx.Keys("telegram-media:").Any(k => !mediaKeys.Contains(k))) throw new TelegramFailure("media-staging-changed");
            var active = new List<CloudTelegramMediaRecord>();
            foreach (var key in activeKeys)
                if (await tx.GetAsync<CloudTelegramMediaRecord>(key, token) is { Available: true } row && row.CreatedAtUtc.AddHours(24) > tx.UtcNowLowerBound)
                    active.Add(row);
            if (active.Count >= 32 || active.Sum(m => m.Originals.Sum(a => a.ByteLength)) + total > 128 * 1024 * 1024) throw new TelegramFailure("media-staging-full", 60);
            var result = new CloudTelegramMediaRecord(source.PayloadHash, tx.UtcNow, files);
            tx.Set(MediaKey(source), result); return result;
        }, ct);
    }
    private Task<CloudTelegramMediaRecord> ChangeMediaAsync(CloudTelegramSource source, Func<CloudTelegramMediaRecord, CloudTelegramMediaRecord> change, CancellationToken ct)
        => workspace.MutateAsync(async (tx, token) =>
        {
            await RequireOwnerAsync(tx, source, token);
            var row = await tx.GetAsync<CloudTelegramMediaRecord>(MediaKey(source), token) ?? throw new InvalidDataException("Missing retained media.");
            var result = change(row); tx.Set(MediaKey(source), result); return result;
        }, ct);
    private async Task<SubmissionOriginal[]> OpenOriginalsAsync(CloudTelegramMediaRecord staged, CancellationToken ct)
    {
        if (staged.Originals.Count is < 1 or > 2 || staged.Originals.Sum(a => a.ByteLength) > 12 * 1024 * 1024) throw new TelegramFailure("media-original-rejected", permanent: true);
        var result = new List<SubmissionOriginal>();
        foreach (var info in staged.Originals)
        {
            await using var stream = await workspace.OpenAttachmentAsync(info.Id, ct); using var bytes = new MemoryStream();
            var buffer = new byte[65536]; int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                if (bytes.Length + read > CloudTelegramApi.FileLimit) throw new TelegramFailure("media-original-rejected", permanent: true);
                bytes.Write(buffer, 0, read);
            }
            var value = bytes.ToArray();
            if (value.LongLength != info.ByteLength || Convert.ToHexString(SHA256.HashData(value)) != info.Sha256) throw new TelegramFailure("media-original-rejected", permanent: true);
            result.Add(new(info, value));
        }
        return result.ToArray();
    }
    private async Task<string?> MeaningAsync(CloudTelegramSource source, JsonElement update, CancellationToken ct)
    {
        CloudTelegramMediaRecord staged;
        try { staged = await StageAsync(source, update, ct); }
        catch (OperationCanceledException) { throw; }
        catch (TelegramFailure f) when (f.DelaySeconds > 5) { throw; }
        catch { return null; }
        if (!staged.Available || !hasMediaUnderstanding || staged.State is "Expired" or "Started" or "Failed") return null;
        var originals = await OpenOriginalsAsync(staged, ct);
        if (staged.State == "Complete")
        {
            if (staged.CapabilityIdentity != media.Identity || staged.Interpretation is null) return null;
            try { media.ValidateRetained(originals, staged.Interpretation); return staged.Interpretation; } catch { return null; }
        }
        await ChangeMediaAsync(source, r => r with { State = "Started", CapabilityIdentity = media.Identity }, ct);
        try
        {
            var values = new List<string>();
            foreach (var original in originals)
            {
                values.Add(await media.Interpret(original, ct));
                await ChangeMediaAsync(source, r => r with { Interpretation = JsonSerializer.Serialize(values) }, ct);
            }
            var interpretation = JsonSerializer.Serialize(values); media.ValidateRetained(originals, interpretation);
            await ChangeMediaAsync(source, r => r with { State = "Complete", Interpretation = interpretation }, ct);
            return interpretation;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            await ChangeMediaAsync(source, r => r with { State = "Failed" }, ct); return null;
        }
    }
    private Task<bool> ReleaseMediaAsync(CloudTelegramSource source, CancellationToken ct) => workspace.MutateAsync(async (tx, token) =>
    {
        await RequireOwnerAsync(tx, source, token);
        if (await tx.GetAsync<CloudTelegramMediaRecord>(MediaKey(source), token) is { } row) tx.Set(MediaKey(source), row with { Available = false });
        // Immutable Blob bytes are never deleted, even after an uncertain editorial commit.
        return true;
    }, ct);
}
