using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;
using RadioManager.Telegram;

internal static class RoutingTests
{
    internal static async Task<int> Run(string parentMysql, string root)
    {
        var database = "rmrouting_" + Guid.NewGuid().ToString("N");
        await using var admin = new MySqlConnection(parentMysql); await admin.OpenAsync();
        await new MySqlCommand($"CREATE DATABASE `{database}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin", admin).ExecuteNonQueryAsync();
        var mysql = new MySqlConnectionStringBuilder(parentMysql) { Database = database }.ConnectionString;
        var count = 0;
        void Check(bool ok, string label) { if (!ok) throw new Exception(label); count++; Console.WriteLine("PASS routing: " + label); }
        async Task<object?> Sql(string sql, params (string Name, object Value)[] parameters)
        {
            await using var c = new MySqlConnection(mysql); await c.OpenAsync();
            await using var cmd = new MySqlCommand(sql, c);
            foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
            return await cmd.ExecuteScalarAsync();
        }
        async Task<long> Number(string sql) => Convert.ToInt64(await Sql(sql));
        JsonElement Message(long update, long id, string text) => JsonSerializer.SerializeToElement(new
        {
            update_id = update, message = new { message_id = id, chat = new { id = 42, type = "private" }, from = new { id = 42, is_bot = false }, text }
        });
        try
        {
            await SchemaMigrator.ApplyAsync(mysql);
            await using var server = new ControlledTelegram();
            using var api = new TelegramApi(ControlledTelegram.Token, server.Origin);
            var users = new Dictionary<long, string> { [42] = "editor-one" };
            var settings = new TelegramSettings(ControlledTelegram.Token, 123456, mysql, root, users, new Uri("https://console.example.test"));
            var topics = new TopicService(mysql, new ManagedAttachmentStore(root));
            var notification = new TelegramNotifications(settings, api, () => users);
            var intake = new TelegramIntake(settings, api, topics);
            await intake.Initialize(default);
            async Task Drain(TelegramInbox owner)
            {
                await Sql("UPDATE TelegramNotificationState SET NotBefore=NULL WHERE BotId=123456");
                await notification.Drain(await owner.OwnerId(default), default);
            }

            var submissions = new[] { (701L, "How many Inbox topics?"), (702L, "Maybe this"), (703L, "/not_a_bot_command council note") };
            foreach (var (id, original) in submissions)
            {
                var handled = await intake.Handle(Message(id, id, original), default);
                var saved = handled.Topic is Guid topicId ? await topics.GetAsync(topicId) : null;
                Check(saved is { Location.Folder: SystemFolder.RawInput } && saved.OriginalContent == original && saved.SourceUniqueId == $"telegram:42:{id}",
                    "private input saves verbatim in Raw Input without a classifier: " + original);
                var replay = await intake.Handle(Message(id + 100, id, "Different payload in redelivery"), default);
                Check(replay.Topic == saved!.Id && (await topics.GetAsync(saved.Id))!.OriginalContent == original &&
                    await Number($"SELECT COUNT(*) FROM TelegramSubmissionReceipts WHERE BotId=123456 AND ChatId=42 AND MessageId={id} AND TopicId='{saved.Id}' AND State='Pending'") == 1,
                    "changed update ID retains the same source Topic, original and pending receipt: " + id);
            }
            Check(server.SendCalls == 0, "submission commit is separate from paced receipt delivery");
            // An already committed new receipt survives restart; the fresh poller/deliverer does the sending.
            var restarted = new TelegramIntake(settings, api, topics);
            await restarted.Initialize(default);
            await using var owner = new TelegramInbox(mysql, settings.BotId);
            await owner.Open(default);
            for (var i = 0; i < submissions.Length + 1; i++) await Drain(owner);
            Check(server.Sent.Count == submissions.Length && submissions.All(item =>
                TelegramTestMessages.Thread(server, 42, item.Item1) is [var receipt] && TelegramTestMessages.IsReceipt(receipt)),
                "private questions and tiny notes produce one threaded acceptance each, with no prompt, answer or keyboard");

            // Shape the durable state left by the former router, including an unsent answer/prompt and expired staged bytes.
            foreach (var (id, text, route, token, decision, delivery) in new[]
            {
                (710L, "How many topics?", "query", new string('a', 32), (string?)null, "Pending"),
                (711L, "Maybe save this", "ambiguous", new string('b', 32), "declined", "Sent"),
                (712L, "An outdated prompt", "ambiguous", new string('c', 32), (string?)null, "Sent"),
                (713L, "An unsent prompt", "ambiguous", new string('d', 32), (string?)null, "Pending")
            })
            {
                await Sql("""
                    INSERT INTO TelegramRouting (BotId,ChatId,MessageId,SenderId,InternalUser,Payload,Route,Token,Decision,Delivery,CreatedAt,ResponseMessageId,ResponseChatId)
                    VALUES (123456,42,@id,42,'editor-one',@payload,@route,@token,@decision,@delivery,TIMESTAMPADD(DAY,-2,UTC_TIMESTAMP(6)),
                        IF(@delivery='Sent',@id+1000,NULL),IF(@delivery='Sent',42,NULL))
                    """, ("id", id), ("payload", Message(id, id, text).GetRawText()), ("route", route), ("token", token),
                    ("decision", (object?)decision ?? DBNull.Value), ("delivery", delivery));
            }
            await Sql("""
                INSERT INTO TelegramQueries (BotId,ChatId,MessageId,RequestJson,AnswerText,SnapshotAt)
                VALUES (123456,42,710,'{"operation":"inbox_count","text":null}','Queued predecessor answer',UTC_TIMESTAMP(6));
                INSERT INTO TelegramRoutingMedia (BotId,ChatId,MessageId,SourceHash,Originals)
                VALUES (123456,42,712,REPEAT('a',64),X'CAFE');
                """);
            var before = server.SendCalls;
            await Drain(owner);
            Check(server.SendCalls == before, "dispatch cannot flush queued predecessor answers or clarification prompts before any replay");
            var replays = Enumerable.Range(710, 4).Select(id => Message(id + 1000, id, "Changed text on replay")).ToArray();
            var obsolete = JsonSerializer.SerializeToElement(new
            {
                update_id = 2000, callback_query = new { id = "old-controls", data = "cl:" + new string('c', 32) + ":a",
                    from = new { id = 42, is_bot = false }, message = new { message_id = 1712, from = new { id = 123456, is_bot = true }, chat = new { id = 42 } } }
            });
            await owner.Persist(JsonSerializer.SerializeToElement(replays.Append(obsolete).ToArray()), default);
            await restarted.Drain(owner, default);
            await Drain(owner);
            Check(await Number("SELECT COUNT(*) FROM Topics WHERE SourceUniqueId IN ('telegram:42:710','telegram:42:711','telegram:42:712','telegram:42:713')") == 0 &&
                await Number("SELECT COUNT(*) FROM TelegramSubmissionReceipts WHERE BotId=123456 AND ChatId=42 AND MessageId BETWEEN 710 AND 713") == 0 &&
                (await owner.Pending(default)).Count == 0 && server.SendCalls == before,
                "cutover replay and obsolete clarification controls create no Topic, receipt, answer or prompt");
            Check(await Number("SELECT COUNT(*) FROM TelegramRouting WHERE BotId=123456 AND ChatId=42 AND MessageId=711 AND Decision='declined' AND ResponseMessageId=1711 AND ResponseChatId=42") == 1 &&
                await Number("SELECT COUNT(*) FROM TelegramRoutingMedia WHERE BotId=123456 AND ChatId=42 AND MessageId=712 AND Originals=X'CAFE'") == 1,
                "cutover retains predecessor decision, response identity and staged originals");

            var processing = new ProcessingService(mysql);
            async Task<Guid> Legacy(long id, string state, PreparationDisposition disposition, params Guid[] targets)
            {
                var source = $"telegram:42:{id}";
                var saved = (await topics.CreateAsync(new("Legacy original " + id, null, "", "Legacy source", source))).Topic;
                await Sql("INSERT INTO TelegramOrigins (SourceUniqueId,BotId,ChatId,MessageId,SenderId,InternalUser) VALUES (@source,123456,42,@id,42,'editor-one')",
                    ("source", source), ("id", id));
                var attempt = (await processing.TryClaimAsync(saved.Id, TimeSpan.FromMinutes(2)))!;
                await processing.PublishAsync(attempt, new("Legacy article", "Legacy headline " + id, disposition, DuplicateTargetIds: targets));
                await Sql("""
                    INSERT INTO TelegramCompletionDelivery (AttemptId,BotId,State,ResponseMessageId,ResponseChatId)
                    VALUES (@attempt,123456,@state,IF(@state='Sent',9876,NULL),IF(@state='Sent',42,NULL))
                    """, ("attempt", attempt.AttemptId.ToString()), ("state", state));
                return saved.Id;
            }
            var legacy = await Legacy(720, "Pending", PreparationDisposition.Inbox);
            await Legacy(721, "Sent", PreparationDisposition.Inbox);
            await Legacy(722, "Uncertain", PreparationDisposition.Inbox);
            await Legacy(723, "Pending", PreparationDisposition.Duplicates, legacy);
            await Legacy(724, "Unauthorized", PreparationDisposition.Inbox);
            await Legacy(725, "Pending", PreparationDisposition.Inbox);
            await Sql("UPDATE TelegramOrigins SET BotId=999 WHERE SourceUniqueId='telegram:42:725'");
            before = server.SendCalls;
            await Drain(owner); await Drain(owner);
            Check(server.SendCalls == before + 1 && TelegramTestMessages.Thread(server, 42, 720) is [var legacyReady] &&
                TelegramTestMessages.IsThreadedPlain(legacyReady) && legacyReady.GetProperty("text").GetString() ==
                    $"Legacy headline 720\nFinal location: Inbox\nOpen lead: https://console.example.test/?topic={legacy:D}" &&
                await Number("SELECT COUNT(*) FROM TelegramSubmissionReceipts WHERE BotId=123456 AND ChatId=42 AND MessageId BETWEEN 720 AND 725") == 0,
                "already pending historical Inbox report finishes once without backfilling acceptance or reopening other deliveries");
            Check(await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery d JOIN ProcessingCompletions e ON e.AttemptId=d.AttemptId WHERE e.SourceUniqueId='telegram:42:721' AND d.State='Sent' AND d.ResponseMessageId=9876 AND d.ResponseChatId=42") == 1 &&
                await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery d JOIN ProcessingCompletions e ON e.AttemptId=d.AttemptId WHERE e.SourceUniqueId='telegram:42:722' AND d.State='Uncertain'") == 1 &&
                await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery d JOIN ProcessingCompletions e ON e.AttemptId=d.AttemptId WHERE e.SourceUniqueId='telegram:42:724' AND d.State='Unauthorized'") == 1,
                "cutover preserves historical sent, uncertain and denied delivery states and original returned identity");
            Check(await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery d JOIN ProcessingCompletions e ON e.AttemptId=d.AttemptId WHERE e.SourceUniqueId IN ('telegram:42:723','telegram:42:725') AND d.State<>'Pending'") == 2 &&
                TelegramTestMessages.Thread(server, 42, 725).Length == 0, "legacy non-ready and wrong-bot origins retire without dispatch");
            return count;
        }
        finally
        {
            using var pool = new MySqlConnection(mysql); MySqlConnection.ClearPool(pool);
            await new MySqlCommand($"DROP DATABASE `{database}`", admin).ExecuteNonQueryAsync();
        }
    }
}
