using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;

namespace RadioManager.Telegram;

internal sealed class TelegramMedia(TelegramSettings settings, TelegramApi api)
{
    private const int OrdinaryLimit = 12 * 1024 * 1024;

    // Cutover is read-only for staged history. Never re-interpret, purge, or replace its originals.
    internal async Task<List<IncomingAttachment>?> Originals(JsonElement update, TopicService.TelegramOrigin origin, CancellationToken ct)
    {
        await using var connection = new MySqlConnection(settings.MySql); await connection.OpenAsync(ct);
        await using var read = new MySqlCommand("SELECT SourceHash,Originals FROM TelegramRoutingMedia WHERE BotId=@bot AND ChatId=@chat AND MessageId=@id", connection);
        read.Parameters.AddWithValue("bot", origin.BotId); read.Parameters.AddWithValue("chat", origin.ChatId); read.Parameters.AddWithValue("id", origin.MessageId);
        await using var r = await read.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(update.GetRawText())));
        if (r.GetString(0) != hash || r.IsDBNull(1)) throw new TelegramFailure("media-original-unavailable", permanent: true);
        var sources = JsonSerializer.Deserialize<SubmissionOriginal[]>((byte[])r[1]);
        if (sources is null || sources.Length is < 1 or > 2 || sources.Sum(s => (long)s.Bytes.Length) > OrdinaryLimit ||
            sources.Any(s => s.Info.ByteLength != s.Bytes.Length || s.Info.Sha256 != Convert.ToHexString(SHA256.HashData(s.Bytes))))
            throw new TelegramFailure("media-original-rejected", permanent: true);
        return sources.Select(s => new IncomingAttachment(s.Info.FileName, s.Info.MediaType, s.Info.Kind, new MemoryStream(s.Bytes, false))).ToList();
    }

    internal async Task<List<IncomingAttachment>> Download(JsonElement message, bool explicitNews, CancellationToken ct)
    {
        var files = new List<IncomingAttachment>();
        var remaining = explicitNews ? 2 * TelegramApi.FileLimit : OrdinaryLimit;
        async Task Add(JsonElement file, string name, string media, AttachmentKind kind)
        {
            var limit = Math.Min(TelegramApi.FileLimit, remaining);
            if (file.TryGetProperty("file_size", out var size) && (size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out var length) || length > limit || length < 0))
                throw new TelegramFailure("attachment-size-rejected", permanent: true);
            if (TelegramIntake.Text(file, "file_id") is not { Length: > 0 and <= 512 } id || string.IsNullOrWhiteSpace(id))
                throw new TelegramFailure("attachment-id-rejected", permanent: true);
            var bytes = await api.Download(id, ct);
            if (bytes.Length > limit) throw new TelegramFailure("attachment-size-rejected", permanent: true);
            remaining -= bytes.Length;
            files.Add(new(name, media, kind, new MemoryStream(bytes, writable: false)));
        }
        try
        {
            if (message.TryGetProperty("photo", out var photos))
            {
                if (photos.ValueKind != JsonValueKind.Array || photos.GetArrayLength() is < 1 or > 20)
                    throw new TelegramFailure("photo-renditions-rejected", permanent: true);
                (JsonElement Element, long Area) best = (default, -1);
                foreach (var photo in photos.EnumerateArray())
                {
                    if (!TelegramIntake.Number(photo, "width", out var width) || width is <= 0 or > int.MaxValue ||
                        !TelegramIntake.Number(photo, "height", out var height) || height is <= 0 or > int.MaxValue)
                        throw new TelegramFailure("photo-renditions-rejected", permanent: true);
                    var area = width * height;
                    if (area > best.Area) best = (photo, area);
                }
                await Add(best.Element, "image.jpg", "image/jpeg", AttachmentKind.OriginalImage);
            }
            if (message.TryGetProperty("voice", out var voice))
            {
                if (voice.ValueKind != JsonValueKind.Object) throw new TelegramFailure("attachment-id-rejected", permanent: true);
                var (name, media) = TelegramIntake.Text(voice, "mime_type") switch
                {
                    "audio/mpeg" => ("voice.mp3", "audio/mpeg"),
                    "audio/mp4" => ("voice.m4a", "audio/mp4"),
                    _ => ("voice.ogg", "audio/ogg")
                };
                await Add(voice, name, media, AttachmentKind.OriginalVoice);
            }
            return files;
        }
        catch { foreach (var file in files) await file.Content.DisposeAsync(); throw; }
    }
}
