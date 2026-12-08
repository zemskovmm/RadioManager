using System.Text;
using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;
using RadioManager.Telegram;
using SkiaSharp;

internal static class MediaRoutingTests
{
    internal static async Task<int> Run(string mysql, string root, ControlledTelegram server, TelegramApi api)
    {
        int count = 0;
        void Check(bool value, string name) { if (!value) throw new Exception(name); count++; Console.WriteLine("PASS media routing: " + name); }
        JsonElement Message(long update, int id, bool image, bool voice, bool group = false, string? caption = null)
        {
            var content = new Dictionary<string, object>
            {
                ["message_id"] = id, ["chat"] = new { id = group ? -1700 : 42, type = group ? "group" : "private" },
                ["from"] = new { id = 42, is_bot = false }
            };
            if (image) content["photo"] = new[] { new { file_id = "routingpng", width = 24, height = 24 } };
            if (voice) content["voice"] = new { file_id = "routingwav", mime_type = "audio/wav" };
            if (caption is not null) content["caption"] = caption;
            var message = JsonSerializer.SerializeToElement(new { update_id = update, message = content });
            return group ? TelegramTestMessages.Tag(message) : message;
        }
        using var bitmap = new SKBitmap(24, 24); bitmap.Erase(SKColors.White); using var pngImage = SKImage.FromBitmap(bitmap); using var png = pngImage.Encode(SKEncodedImageFormat.Png, 90);
        server.MediaFiles["routingpng"] = png.ToArray();
        using var wav = new MemoryStream(); using (var w = new BinaryWriter(wav, Encoding.ASCII, true))
        { w.Write("RIFF"u8); w.Write(32036); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(16000); w.Write(32000); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(32000); w.Write(new byte[32000]); }
        server.MediaFiles["routingwav"] = wav.ToArray();
        var users = new Dictionary<long, string> { [42] = "editor-one" };
        var settings = new TelegramSettings(ControlledTelegram.Token, 123456, mysql, root, users, new Uri("https://console.example.test"));
        var topics = new TopicService(mysql, new ManagedAttachmentStore(root));
        var intake = new TelegramIntake(settings, api, topics, currentUsers: () => users);
        await intake.Initialize(default);
        async Task<Topic> Saved(int id, bool image, bool voice, bool group = false)
        {
            var result = await intake.Handle(Message(id, id, image, voice, group), default);
            var saved = result.Topic is Guid topicId ? await topics.GetAsync(topicId) : null;
            Check(saved is { Location.Folder: SystemFolder.RawInput } && saved.SourceUniqueId == $"telegram:{(group ? -1700 : 42)}:{id}" &&
                saved.OriginalContent == (group ? " @test_bot" : "") && saved.Attachments.Count == (image && voice ? 2 : 1),
                group ? "tagged group media saves caption and both originals without interpretation" :
                    "untagged private captionless " + (image ? "photo" : "voice") + " saves without interpretation");
            foreach (var attachment in saved!.Attachments)
            {
                await using var file = await topics.OpenAttachmentAsync(saved.Id, attachment.Id);
                using var bytes = new MemoryStream(); await file.CopyToAsync(bytes);
                Check(bytes.ToArray().SequenceEqual(server.MediaFiles[attachment.Kind == AttachmentKind.OriginalImage ? "routingpng" : "routingwav"]),
                    "managed bytes for " + attachment.Kind + " are identical to source " + id);
            }
            return saved;
        }
        var photo = await Saved(1700, true, false);
        var captioned = await intake.Handle(Message(1703, 1703, true, false, caption: "Field report\nAttachment: see platypus.jpg"), default);
        var comparison = await new HybridSearchService(mysql).SimilarityCandidatesAsync(photo.Id, "platypus", 25);
        Check(captioned.Topic.HasValue && comparison.Hits.Any(h => h.Material.TopicId == captioned.Topic && h.Material.MatchedFields.Contains("original")),
            "a verbatim Telegram caption remains written evidence even when its last line resembles a historical JPEG label");
        await Saved(1701, false, true);
        await Saved(1702, true, true, group: true);
        var replay = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => intake.Handle(Message(1710 + i, 1700, true, false), default)));
        Check(replay.All(result => result.Topic == photo.Id) && (await topics.GetAsync(photo.Id))!.Attachments.SequenceEqual(photo.Attachments),
            "concurrent replay with changed update IDs keeps the same photo and Topic");

        server.BeforeFile = id => { if (id == "routingwav") users[42] = "remapped-editor"; };
        try
        {
            var denied = await intake.Handle(Message(1720, 1720, false, true), default);
            await using var connection = new MySqlConnection(mysql); await connection.OpenAsync();
            await using var read = new MySqlCommand("""
                SELECT (SELECT COUNT(*) FROM Topics WHERE SourceUniqueId='telegram:42:1720') +
                       (SELECT COUNT(*) FROM TelegramSubmissionReceipts WHERE BotId=123456 AND ChatId=42 AND MessageId=1720)
                """, connection);
            Check(users[42] == "remapped-editor" && denied.Topic is null && Convert.ToInt64(await read.ExecuteScalarAsync()) == 0 &&
                TelegramTestMessages.Thread(server, 42, 1720).Length == 0,
                "sender remapped during original acquisition cannot create a Topic or receipt");
        }
        finally { server.BeforeFile = null; users[42] = "editor-one"; }
        return count;
    }
}
