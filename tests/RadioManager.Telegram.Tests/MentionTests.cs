using System.Text;
using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;
using RadioManager.Telegram;
using SkiaSharp;

internal static class MentionTests
{
    internal static async Task<int> Run(string parentMysql, string root)
    {
        var database = "rmmention_" + Guid.NewGuid().ToString("N");
        var privateRoot = Path.Combine(root, database);
        await using var admin = new MySqlConnection(parentMysql); await admin.OpenAsync();
        await new MySqlCommand($"CREATE DATABASE `{database}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin", admin).ExecuteNonQueryAsync();
        var mysql = new MySqlConnectionStringBuilder(parentMysql) { Database = database }.ConnectionString;
        var count = 0;
        void Check(bool ok, string label) { if (!ok) throw new Exception(label); count++; Console.WriteLine("PASS mention: " + label); }
        async Task<object?> Value(string sql)
        { await using var c = new MySqlConnection(mysql); await c.OpenAsync(); await using var command = new MySqlCommand(sql, c); return await command.ExecuteScalarAsync(); }
        async Task<long> Number(string sql) => Convert.ToInt64(await Value(sql));
        long next = 1900;
        JsonElement Message(string text = "Ordinary group conversation", string type = "group", bool caption = false, object? entities = null,
            bool image = false, bool voice = false, long sender = 42, Dictionary<string, object?>? extra = null, long? id = null)
        {
            var messageId = id ?? next++;
            var message = new Dictionary<string, object?>
            {
                ["message_id"] = messageId, ["chat"] = new { id = type == "private" ? 42 : -1900, type },
                ["from"] = new { id = sender, is_bot = false, first_name = "Reader" }, [caption ? "caption" : "text"] = text
            };
            if (entities is not null) message[caption ? "caption_entities" : "entities"] = entities;
            if (image) message["photo"] = new[] { new { file_id = "mentionpng", width = 24, height = 24 } };
            if (voice) message["voice"] = new { file_id = "mentionwav", mime_type = "audio/wav" };
            if (extra is not null) foreach (var field in extra) message[field.Key] = field.Value;
            return JsonSerializer.SerializeToElement(new { update_id = messageId, message });
        }
        object Mention(string text) => new { type = "mention", offset = text.IndexOf('@'), length = "@test_bot".Length };
        long Id(JsonElement update) => update.GetProperty("update_id").GetInt64();
        string Source(JsonElement update) => "telegram:" + update.GetProperty("message").GetProperty("chat").GetProperty("id").GetInt64() + ":" + Id(update);
        async Task NoRecords(IEnumerable<JsonElement> updates)
        {
            var entries = updates.ToArray();
            var ids = string.Join(',', entries.Select(Id));
            foreach (var table in new[] { "TelegramOrigins", "TelegramSubmissionReceipts" })
                Check(await Number($"SELECT COUNT(*) FROM {table} WHERE MessageId IN ({ids})") == 0, "ignored inputs leave no " + table + " rows");
            Check(await Number("SELECT COUNT(*) FROM Topics WHERE SourceUniqueId IN (" + string.Join(',', entries.Select(u => "'" + Source(u) + "'")) + ")") == 0,
                "ignored inputs leave no Topics");
        }
        try
        {
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
                Directory.CreateDirectory(privateRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            else Directory.CreateDirectory(privateRoot);
            await SchemaMigrator.ApplyAsync(mysql);
            await using var server = new ControlledTelegram();
            using var api = new TelegramApi(ControlledTelegram.Token, server.Origin);
            var users = new Dictionary<long, string> { [42] = "editor-one" };
            var settings = new TelegramSettings(ControlledTelegram.Token, 123456, mysql, privateRoot, users, new Uri("https://console.example.test"));
            var topics = new TopicService(mysql, new ManagedAttachmentStore(privateRoot));
            using var bitmap = new SKBitmap(24, 24); bitmap.Erase(SKColors.White);
            using var pngImage = SKImage.FromBitmap(bitmap); using var png = pngImage.Encode(SKEncodedImageFormat.Png, 90);
            server.MediaFiles["mentionpng"] = png.ToArray();
            using var wav = new MemoryStream();
            using (var writer = new BinaryWriter(wav, Encoding.ASCII, true))
            {
                writer.Write("RIFF"u8); writer.Write(32036); writer.Write("WAVEfmt "u8); writer.Write(16);
                writer.Write((short)1); writer.Write((short)1); writer.Write(16000); writer.Write(32000);
                writer.Write((short)2); writer.Write((short)16); writer.Write("data"u8); writer.Write(32000); writer.Write(new byte[32000]);
            }
            server.MediaFiles["mentionwav"] = wav.ToArray();
            // No classifier, query interpreter, speech or vision provider is configured.
            TelegramIntake New() => new(settings, api, topics, currentUsers: () => users);
            var intake = New(); await intake.Initialize(default);
            (int, int, int, int) Effects() => (server.SendCalls, server.FileRequests.Count, server.Answers.Count, server.MarkupEdits.Count);
            var quiet = (0, 0, 0, 0);
            var ignored = new List<(string Label, JsonElement Update)>
            {
                ("untagged group message is silent and downloads nothing", Message()),
                ("untagged supergroup", Message(type: "supergroup")),
                ("untagged image", Message("", caption: true, image: true)),
                ("untagged voice", Message("", voice: true)),
                ("untagged mixed media", Message("Ordinary caption", caption: true, image: true, voice: true)),
                ("bare group command", Message("/add_news A headline")),
                ("bare caption command with media", Message("/add_news A headline", caption: true, image: true, voice: true)),
                ("other addressed command", Message("/add_news@other_bot A headline", entities: new[] { new { type = "bot_command", offset = 0, length = "/add_news@other_bot".Length } })),
                ("addressed command username prefix", Message("/add_news@test_bot_extra A headline")),
                ("addressed command must be a full token", Message("/add_news@test_bot/extra A headline")),
                ("addressed command must be first", Message("Please /add_news@test_bot A headline")),
                ("raw username without entity", Message("@test_bot A headline")),
                ("raw caption username without entity", Message("@test_bot A headline", caption: true, image: true)),
                ("another bot mention", Message("@other_bot A headline", entities: new[] { new { type = "mention", offset = 0, length = "@other_bot".Length } })),
                ("mention username prefix", Message("@test_bot_extra A headline", entities: new[] { new { type = "mention", offset = 0, length = "@test_bot_extra".Length } })),
                ("mention username suffix", Message("@test_bot2 A headline", entities: new[] { new { type = "mention", offset = 0, length = "@test_bot2".Length } })),
                ("code is not a mention", Message("@test_bot A headline", entities: new[] { new { type = "code", offset = 0, length = "@test_bot".Length } })),
                ("wrong numeric mention identity", Message("Named bot", entities: new[] { new { type = "text_mention", offset = 0, length = 5, user = new { id = 999, username = "test_bot" } } })),
                ("reply to this bot is not a tag", Message(extra: new() { ["reply_to_message"] = new { message_id = 1, from = new { id = 123456, is_bot = true }, text = "@test_bot", entities = new[] { Mention("@test_bot") } } })),
                ("quoted mention is not a tag", Message(extra: new() { ["quote"] = new { text = "@test_bot", entities = new[] { Mention("@test_bot") }, position = 0 } })),
                ("forwarded origin is not a tag", Message(extra: new() { ["forward_origin"] = new { type = "user", date = 1, sender_user = new { id = 123456, is_bot = true, first_name = "@test_bot", username = "test_bot" } } })),
                ("text entities cannot authorize caption", Message("@test_bot A caption", caption: true, image: true, extra: new() { ["entities"] = new[] { Mention("@test_bot") } })),
                ("caption entities cannot authorize text", Message("@test_bot A headline", extra: new() { ["caption_entities"] = new[] { Mention("@test_bot") } })),
                ("code-point rather than UTF-16 offset", Message("😀 @test_bot A headline", entities: new[] { new { type = "mention", offset = 2, length = "@test_bot".Length } }))
            };
            foreach (var (label, entity) in new (string, object)[]
            {
                ("negative offset", new { type = "mention", offset = -1, length = 9 }),
                ("negative length", new { type = "mention", offset = 0, length = -1 }),
                ("empty length", new { type = "mention", offset = 0, length = 0 }),
                ("offset past end", new { type = "mention", offset = 99, length = 9 }),
                ("length past end", new { type = "mention", offset = 0, length = 99 }),
                ("overflowing range", new { type = "mention", offset = 1, length = int.MaxValue }),
                ("oversized offset", new { type = "mention", offset = long.MaxValue, length = 9 }),
                ("string offset", new { type = "mention", offset = "0", length = 9 }),
                ("string length", new { type = "mention", offset = 0, length = "9" }),
                ("null offset", new { type = "mention", offset = (int?)null, length = 9 }),
                ("boolean length", new { type = "mention", offset = 0, length = true }),
                ("missing offset", new { type = "mention", length = 9 }),
                ("missing length", new { type = "mention", offset = 0 }),
                ("numeric mention without valid range", new { type = "text_mention", offset = 0, length = 99, user = new { id = 123456 } }),
                ("string mentioned identity", new { type = "text_mention", offset = 0, length = 9, user = new { id = "123456" } }),
                ("nonobject mentioned user", new { type = "text_mention", offset = 0, length = 9, user = 123456 }),
                ("nonstring entity type", new { type = 123, offset = 0, length = 9 })
            })
                ignored.Add(("malformed " + label, Message("@test_bot", entities: new[] { entity })));
            ignored.Add(("nonarray entities", Message("@test_bot", entities: new { type = "mention", offset = 0, length = 9 })));
            ignored.Add(("nonobject entities", Message("@test_bot", entities: new object?[] { null, 7, "mention", Array.Empty<object>(), new { } })));
            ignored.Add(("malformed caption range", Message("@test_bot", caption: true, image: true, voice: true,
                entities: new[] { new { type = "mention", offset = 0, length = int.MaxValue } })));
            foreach (var (label, update) in ignored)
            {
                var result = await intake.Handle(update, default);
                Check(result.Outcome == "ignored-group-message" && result.Topic is null && Effects() == quiet, label);
            }
            await NoRecords(ignored.Select(item => item.Update));
            Check(await Number("SELECT COUNT(*) FROM TopicAttachments") == 0 && !Directory.EnumerateFileSystemEntries(privateRoot).Any(),
                "ignored media creates no attachment metadata or managed files");

            // Round-trip every ignored shape through the real durable inbox, not only Handle.
            await using (var owner = new TelegramInbox(mysql, settings.BotId))
            {
                await owner.Open(default);
                foreach (var batch in ignored.Select(item => item.Update).Chunk(20))
                {
                    await owner.Persist(JsonSerializer.SerializeToElement(batch), default);
                    Check(await owner.Offset(default) == batch.Max(Id) + 1, "persisted ignored batch advances durable offset");
                    await intake.Drain(owner, default);
                    Check((await owner.Pending(default)).Count == 0 && Effects() == quiet, "all ignored entries finish without downloads or replies");
                }
                Check(await Number("SELECT COUNT(*) FROM TelegramUpdates WHERE Outcome='ignored-group-message' AND TopicId IS NULL AND Attempts=0 AND RetryAt IS NULL") == ignored.Count,
                    "ignored inbox entries have terminal outcomes without retries or Topics");
            }
            var firstIgnored = ignored[0].Update;
            var firstId = Id(firstIgnored);
            var offset = ignored.Max(item => Id(item.Update)) + 1;
            var restarted = New(); await restarted.Initialize(default);
            await using (var owner = new TelegramInbox(mysql, settings.BotId))
            {
                await owner.Open(default);
                // Even a newly tagged duplicate cannot replace the durable original or revive a terminal receipt.
                await owner.Persist(JsonSerializer.SerializeToElement(new[] { firstIgnored,
                    Message("@test_bot Changed replay", entities: new[] { Mention("@test_bot") }, id: firstId + 1) }), default);
                await owner.Persist(JsonSerializer.SerializeToElement(new[] { Message("@test_bot Changed replay", entities: new[] { Mention("@test_bot") }, id: firstId) }), default);
                await restarted.Drain(owner, default);
                Check(await owner.Offset(default) == offset && (await owner.Pending(default)).Count == 0 && Effects() == quiet,
                    "restart and duplicate delivery cannot reprocess terminal ignored entries");
                Check((string)(await Value($"SELECT Payload FROM TelegramUpdates WHERE UpdateId={firstId}"))! == firstIgnored.GetRawText(),
                    "ignored receipt retains the exact original payload despite changed replay");
            }
            await NoRecords(ignored.Select(item => item.Update));

            // Unrelated group conversation cannot block eligible submissions in the same batch.
            var conversation = Enumerable.Range(0, 8).Select(_ => Message()).ToArray();
            var news = Enumerable.Range(0, 3).Select(_ => Message("@test_bot Local headline", entities: new[] { Mention("@test_bot") })).ToArray();
            await using (var owner = new TelegramInbox(mysql, settings.BotId))
            {
                await owner.Open(default);
                await owner.Persist(JsonSerializer.SerializeToElement(conversation.Concat(news).ToArray()), default);
                await restarted.Drain(owner, default);
                Check((await owner.Pending(default)).Count == 0 &&
                    await Number($"SELECT COUNT(*) FROM TelegramUpdates WHERE UpdateId IN ({string.Join(',', conversation.Select(Id))}) AND Outcome='ignored-group-message'") == conversation.Length &&
                    await Number($"SELECT COUNT(*) FROM TelegramUpdates WHERE UpdateId IN ({string.Join(',', news.Select(Id))}) AND TopicId IS NOT NULL") == news.Length,
                    "one bounded inbox drain ignores unrelated conversation and saves tagged submissions without inference configuration");
            }
            await NoRecords(conversation);

            var original = "😀 Bulletin for @TeSt_BoT\n  Bridge may open.\nhttps://example.test/source";
            var textUpdate = Message(original, entities: new object[] { Mention(original), new { type = "text_link", offset = 3, length = 8, url = "https://example.test/hidden" } });
            var accepted = await restarted.Handle(textUpdate, default);
            Check(accepted.Topic is not null, "case-insensitive exact text mention after emoji saves directly");
            var stored = (await topics.GetAsync(accepted.Topic!.Value))!;
            Check(stored.OriginalContent == original + "\nhttps://example.test/hidden" && stored.SourceUniqueId == Source(textUpdate) &&
                stored.Location.Folder == SystemFolder.RawInput && stored.Source.Contains("id 42") && stored.Source.Contains("editor-one"),
                "accepted text preserves exact mention, whitespace, links and source identity in Raw Input");

            var caption = "😀 @test_bot  A short caption\nwith original spacing.";
            var mediaUpdate = Message(caption, type: "supergroup", caption: true, entities: new[] { Mention(caption) }, image: true, voice: true);
            accepted = await restarted.Handle(mediaUpdate, default);
            Check(accepted.Topic is not null && server.FileRequests.Order().SequenceEqual(new[] { "mentionpng", "mentionwav" }),
                "supergroup caption mention after emoji saves both originals with no interpretation capability");
            stored = (await topics.GetAsync(accepted.Topic!.Value))!;
            Check(stored.OriginalContent == caption && stored.Attachments.Count == 2, "accepted caption is not stripped or replaced by derived media meaning");
            foreach (var attachment in stored.Attachments)
            {
                await using var file = await topics.OpenAttachmentAsync(stored.Id, attachment.Id); using var bytes = new MemoryStream(); await file.CopyToAsync(bytes);
                Check(bytes.ToArray().SequenceEqual(server.MediaFiles[attachment.Kind == AttachmentKind.OriginalImage ? "mentionpng" : "mentionwav"]),
                    "mention-admitted physical original bytes are retained: " + attachment.Kind);
            }
            foreach (var isCaption in new[] { false, true })
            {
                var numeric = Message("Named bot: local headline", caption: isCaption,
                    entities: new[] { new { type = "text_mention", offset = 0, length = 9, user = new { id = 123456, first_name = "Not the username" } } });
                Check((await restarted.Handle(numeric, default)).Topic is not null,
                    "numeric bot identity admits " + (isCaption ? "caption" : "text") + " without username matching");
            }
            foreach (var isCaption in new[] { false, true })
            {
                var command = "/ADD_NEWS@TeSt_BoT  Explicit original\nsecond line";
                var update = Message(command, type: "supergroup", caption: isCaption);
                var before = Effects(); accepted = await restarted.Handle(update, default);
                Check(accepted.Topic is not null && Effects() == before, "addressed full command in " + (isCaption ? "caption" : "text") + " needs no command entity and bypasses inference");
                Check((await topics.GetAsync(accepted.Topic!.Value))!.OriginalContent == command, "addressed command survives exactly in OriginalContent");
            }
            var privateText = Message("Private headline without a tag", type: "private");
            accepted = await restarted.Handle(privateText, default);
            Check(accepted.Topic is not null && (await topics.GetAsync(accepted.Topic.Value))!.OriginalContent == "Private headline without a tag",
                "private plain text remains eligible without entities");
            var beforeCommand = Effects();
            accepted = await restarted.Handle(Message("/add_news Private explicit original", type: "private"), default);
            Check(accepted.Topic is not null && Effects() == beforeCommand && (await topics.GetAsync(accepted.Topic.Value))!.OriginalContent == "/add_news Private explicit original",
                "private bare command remains eligible and bypasses inference");

            var unauthorized = Message("@test_bot Unauthorized headline", entities: new[] { Mention("@test_bot") }, image: true, voice: true, sender: 999);
            var beforeUnauthorized = Effects();
            var denied = await restarted.Handle(unauthorized, default);
            Check(denied.Outcome == "unauthorized-or-unsupported" && denied.Topic is null && Effects() == beforeUnauthorized,
                "a correct bot tag never authorizes an unapproved sender or triggers media work");
            await NoRecords(new[] { unauthorized });
            return count;
        }
        finally
        {
            using var pool = new MySqlConnection(mysql); MySqlConnection.ClearPool(pool);
            try { await new MySqlCommand($"DROP DATABASE `{database}`", admin).ExecuteNonQueryAsync(); }
            finally { if (Directory.Exists(privateRoot)) Directory.Delete(privateRoot, true); }
        }
    }

}
