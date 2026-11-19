using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;
using RadioManager.Storage;
using RadioManager.Telegram;

public static class TelegramMigrationTests
{
    // Invoke explicitly with both owned emulator fixtures. Never fall back to application configuration.
    public static async Task RunAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        _ = workspace;
        var storage = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_STORAGE")
            ?? throw new InvalidOperationException("Telegram migration tests require the owned Storage emulator.");
        var mysql = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_MYSQL")
            ?? throw new InvalidOperationException("Telegram migration tests require the isolated MySQL fixture.");
        var settings = new MySqlConnectionStringBuilder(mysql) { Database = "" };
        if (settings.Server is not ("127.0.0.1" or "localhost" or "::1"))
            throw new InvalidOperationException("Migration tests may only create databases on an explicit loopback fixture.");
        var name = "rm_telegram_migration_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new MySqlConnection(settings.ConnectionString); await admin.OpenAsync();
        await using (var command = new MySqlCommand("CREATE DATABASE `" + name + "` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin", admin))
            await command.ExecuteNonQueryAsync();
        var root = Path.Combine(Path.GetTempPath(), name); Directory.CreateDirectory(root);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            settings.Database = name;
            await SchemaMigrator.ApplyAsync(settings.ConnectionString);
            await using var source = new MySqlConnection(settings.ConnectionString); await source.OpenAsync();
            async Task Sql(string sql, params (string Name, object? Value)[] values)
            {
                await using var command = new MySqlCommand(sql, source);
                foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
                await command.ExecuteNonQueryAsync();
            }
            async Task<AzureWorkspace> Empty()
            {
                var target = AzureWorkspace.FromConnectionString(storage, "tm" + Guid.NewGuid().ToString("N")[..24], "radiomanagertests");
                await target.InitializeAsync(); return target;
            }
            var review = Guid.NewGuid(); var delivered = Guid.NewGuid(); var previouslyAccepted = Guid.NewGuid();
            var reviewAttempt = Guid.NewGuid(); var deliveredAttempt = Guid.NewGuid(); var previousAttempt = Guid.NewGuid();
            var failed = Guid.NewGuid(); var historicalFailure = Guid.NewGuid();
            var reviewToken = Guid.NewGuid().ToString("N"); var previousToken = Guid.NewGuid().ToString("N");
            var clarificationToken = new string('z', 32); var recoveryToken = Guid.NewGuid().ToString("N");
            var declinedToken = Guid.NewGuid().ToString("N");
            var originals = Encoding.UTF8.GetBytes("Actual staged legacy voice bytes\0\u00ff — 原稿");
            var info = new AttachmentInfo(Guid.NewGuid(), "voice.ogg", "audio/ogg", AttachmentKind.OriginalVoice,
                originals.LongLength, Convert.ToHexString(SHA256.HashData(originals)));
            var update = 1L;
            async Task Topic(Guid topic, Guid attempt, long message, string folder, string? token, long revision, long report)
            {
                await Sql("INSERT INTO Topics VALUES (@id,'Original legacy news','Legacy title','Prepared legacy text','Editor / Telegram',@source,@revision)",
                    ("id", topic.ToString("D")), ("source", "telegram:71:" + message), ("revision", revision));
                await Sql("INSERT INTO TopicLocations VALUES (@id,@folder,NULL,NULL)", ("id", topic.ToString("D")), ("folder", folder));
                await Sql("INSERT INTO TelegramOrigins VALUES (@source,900,71,@message,71,'editor')", ("source", "telegram:71:" + message), ("message", message));
                await Sql("INSERT INTO TelegramUpdates (BotId,UpdateId,Payload,Outcome,InternalUser,TopicId) VALUES (900,@update,@payload,'persisted','editor',@topic)",
                    ("update", update), ("payload", Payload(update++, message, "/add_news Original legacy news")), ("topic", topic.ToString("D")));
                await Sql("INSERT INTO ProcessingCompletions VALUES (@attempt,@topic,@source,'Legacy title',@folder,UTC_TIMESTAMP(6))",
                    ("attempt", attempt.ToString("D")), ("topic", topic.ToString("D")), ("source", "telegram:71:" + message), ("folder", token is null ? "Inbox" : "Review"));
                if (token is not null)
                    await Sql("INSERT INTO TelegramReviewContexts VALUES (@attempt,@token,1)", ("attempt", attempt.ToString("D")), ("token", token));
                await Sql("INSERT INTO TelegramCompletionDelivery (AttemptId,BotId,State,ResponseMessageId,ResponseChatId) VALUES (@attempt,900,'Sent',@report,71)",
                    ("attempt", attempt.ToString("D")), ("report", report));
            }
            async Task Routing(long message, string? route, string? decision, string token, string delivery, long? report, string text, bool voice = false)
            {
                await Sql("INSERT INTO TelegramRouting (BotId,ChatId,MessageId,SenderId,InternalUser,Payload,Route,Token,Decision,Delivery,ResponseMessageId,ResponseChatId) VALUES (900,71,@message,71,'editor',@payload,@route,@token,@decision,@delivery,@report,@chat)",
                    ("message", message), ("payload", Payload(100 + message, message, text, voice)), ("route", route), ("token", token),
                    ("decision", decision), ("delivery", delivery), ("report", report), ("chat", report is null ? null : 71));
            }
            await Topic(review, reviewAttempt, 10, "Review", reviewToken, 1, 5010);
            await Topic(delivered, deliveredAttempt, 11, "Inbox", null, 1, 5011);
            await Topic(previouslyAccepted, previousAttempt, 12, "Inbox", previousToken, 2, 5012);
            async Task<Guid> FailPreparation(Guid id, long message)
            {
                var sourceId = "telegram:71:" + message;
                await Sql("INSERT INTO Topics VALUES (@id,'Unparsed news',NULL,'','Editor / Telegram',@source,1)", ("id", id.ToString("D")), ("source", sourceId));
                await Sql("INSERT INTO TopicLocations VALUES (@id,'Raw Input',NULL,NULL)", ("id", id.ToString("D")));
                await Sql("INSERT INTO TelegramOrigins VALUES (@source,900,71,@message,71,'editor')", ("source", sourceId), ("message", message));
                await Sql("INSERT INTO TelegramUpdates (BotId,UpdateId,Payload,Outcome,InternalUser,TopicId) VALUES (900,@update,@payload,'persisted','editor',@topic)",
                    ("update", update), ("payload", Payload(update++, message, "/add_news Unparsed news")), ("topic", id.ToString("D")));
                var processing = new ProcessingService(settings.ConnectionString);
                var attempt = (await processing.TryClaimAsync(id, TimeSpan.FromMinutes(1)))!;
                await processing.RecordFailureAsync(attempt, ProcessingError.ModelUnavailable, terminal: true, TimeSpan.Zero);
                return attempt.AttemptId;
            }
            var failedAttempt = await FailPreparation(failed, 13);
            await Sql("INSERT INTO TelegramCompletionDelivery (AttemptId,BotId,State,ResponseMessageId,ResponseChatId) VALUES (@attempt,900,'Sent',5013,71)",
                ("attempt", failedAttempt.ToString("D")));
            var previousAction = new TelegramReviewAction(900, "old-review", 71, 900, 71, 5012, previousToken, true);
            var previousHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            { previousAction.SenderId, User = "editor", previousAction.MessageBotId, previousAction.ChatId, previousAction.MessageId, previousAction.Token, previousAction.Accept })));
            await Sql("INSERT INTO TelegramReviewActions (BotId,QueryId,RequestHash,Outcome,TopicId) VALUES (900,'old-review',@hash,'accepted',@topic)",
                ("hash", previousHash), ("topic", previouslyAccepted.ToString("D")));
            await Routing(20, "ambiguous", null, clarificationToken, "Sent", 6020, "A preserved spoken lead", voice: true);
            await Routing(21, "ambiguous", "confirmed", recoveryToken, "Sent", 6021, "A confirmed orphan lead");
            await Routing(22, "news", null, Guid.NewGuid().ToString("N"), "Pending", null, "Known news awaiting durable creation");
            await Routing(23, "ambiguous", "declined", declinedToken, "Sent", 6023, "Declined lead");
            await Routing(44, "news", null, Guid.NewGuid().ToString("N"), "Pending", null, "Permanently rejected old attachment");
            await Routing(45, "query", null, Guid.NewGuid().ToString("N"), "Pending", null, "Old unauthorized query");
            foreach (var (message, outcome) in new[] { (44L, "attachment-rejected"), (45L, "query-unauthorized") })
                await Sql("INSERT INTO TelegramUpdates (BotId,UpdateId,Payload,Outcome) VALUES (900,@update,@payload,@outcome)",
                    ("update", 100 + message), ("payload", Payload(100 + message, message, message == 44 ? "Permanently rejected old attachment" : "Old unauthorized query")),
                    ("outcome", outcome));
            await Sql("INSERT INTO TelegramRoutingMedia (BotId,ChatId,MessageId,SourceHash,Originals) VALUES (900,71,20,@hash,@bytes)",
                ("hash", CloudTelegramRecords.Hash(Payload(120, 20, "A preserved spoken lead", voice: true))),
                ("bytes", JsonSerializer.SerializeToUtf8Bytes(new[] { new SubmissionOriginal(info, originals) })));
            var pendingCallback = Callback(221, "old-confirmation-pending", "cl:" + recoveryToken + ":a", 6021);
            var declinedCallback = Callback(223, "old-declined", "cl:" + declinedToken + ":r", 6023);
            foreach (var (payload, outcome, receipt) in new[]
            {
                (pendingCallback, (string?)null, "confirmed-pending"), (declinedCallback, (string?)"clarification-declined", "declined")
            })
            {
                using var doc = JsonDocument.Parse(payload); var callback = doc.RootElement.GetProperty("callback_query");
                await Sql("INSERT INTO TelegramClarificationActions VALUES (900,@query,@hash,@outcome)",
                    ("query", callback.GetProperty("id").GetString()), ("hash", CloudTelegramRecords.Hash(callback.GetRawText())), ("outcome", receipt));
                await Sql("INSERT INTO TelegramUpdates (BotId,UpdateId,Payload,Outcome) VALUES (900,@id,@payload,@outcome)",
                    ("id", doc.RootElement.GetProperty("update_id").GetInt64()), ("payload", payload), ("outcome", outcome));
            }
            const string request = "{\"operation\":\"inbox_count\",\"text\":null}";
            foreach (var (message, state, report) in new[] { (30L, "Pending", (long?)null), (31L, "Sent", (long?)6031), (32L, "Sending", (long?)null) })
            {
                await Routing(message, "query", null, Guid.NewGuid().ToString("N"), "Pending", null, "Count prepared news");
                await Sql("INSERT INTO TelegramQueries (BotId,ChatId,MessageId,RequestJson,AnswerText,SnapshotAt,Delivery,ResponseMessageId,ResponseChatId,RetryAt) VALUES (900,71,@message,@request,'Exact old answer',UTC_TIMESTAMP(6),@state,@report,@chat,CASE WHEN @state='Pending' THEN TIMESTAMPADD(HOUR,1,UTC_TIMESTAMP(6)) ELSE NULL END)",
                    ("message", message), ("request", request), ("state", state), ("report", report), ("chat", report is null ? null : 71));
            }
            await Sql("INSERT INTO TelegramUpdates (BotId,UpdateId,Payload,Attempts,RetryAt) VALUES (900,130,@payload,4,TIMESTAMPADD(HOUR,1,UTC_TIMESTAMP(6)))",
                ("payload", Payload(130, 30, "Count prepared news")));
            await Sql("INSERT INTO TelegramNotificationState VALUES (900,TIMESTAMPADD(MINUTE,30,UTC_TIMESTAMP(6)))");
            await Sql("INSERT INTO TelegramPollState VALUES (900,1000)");
            await using (var blocked = await CloudMigration.PrepareAsync(settings.ConnectionString, root))
                check(!blocked.Report.CutoverAllowed && blocked.Report.Gaps.Any(g => g.Table == "TelegramCompletionDelivery"),
                    "Telegram migration cannot waive runtime mapping with opaque SQL archives");

            var converter = new CloudTelegramMigration();
            await using var plan = await CloudMigration.PrepareAsync(settings.ConnectionString, root, converter);
            check(plan.Report.CutoverAllowed && converter.Gaps.Count == 0, "actual legacy Telegram fixture has complete per-row runtime conversion receipts" +
                (plan.Report.CutoverAllowed ? "" : ": " + string.Join(", ", converter.Gaps.Select(g => g.Table + "/" + g.Code)) + "; " +
                    string.Join(", ", plan.Report.Gaps.Select(g => g.Table + "/" + g.Condition))));
            var target = await Empty(); await plan.ImportIntoEmptyAsync(target);
            var snapshot = await target.ReadAsync();
            var sentKey = CloudTelegramRecords.DeliveryKey(900, deliveredAttempt.ToString("D"));
            check((await snapshot.GetAsync<CloudTelegramDelivery>(sentKey)) is { State: "Sent", ResponseMessageId: 5011, ResponseChatId: 71 } &&
                await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + sentKey) is null,
                "old Sent completion preserves bound response IDs and has no resend wake");
            var failedKey = CloudTelegramRecords.DeliveryKey(900, failedAttempt.ToString("D"));
            check(await snapshot.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(failedAttempt)) is { FinalFolder: SystemFolder.ParsingErrors } &&
                await snapshot.GetAsync<CloudTelegramDelivery>(failedKey) is { State: "Sent", ResponseMessageId: 5013, ResponseChatId: 71,
                    Text: "Untitled news\nFinal location: Parsing Errors", Token: null } &&
                await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + failedKey) is null,
                "actual ParsingErrors completion imports with friendly text and preserves Sent without a resend");
            var uncertainKey = DeliveryKey(32, "query");
            check((await snapshot.GetAsync<CloudTelegramDelivery>(uncertainKey)) is { State: "Uncertain", Diagnostic: "remote-outcome-unknown" } &&
                await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + uncertainKey) is null,
                "old Sending becomes Uncertain without a retry or external-effect replay");
            var retry = (await snapshot.GetAsync<CloudTelegramDelivery>(DeliveryKey(30, "query")))!;
            var pace = (await snapshot.GetAsync<CloudTelegramPacing>("telegram-pacing:900"))!;
            var due = retry.RetryAtUtc > pace.NotBeforeUtc ? retry.RetryAtUtc : pace.NotBeforeUtc;
            check(retry.Text == "Exact old answer" && retry.State == "Pending" &&
                (await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + DeliveryKey(30, "query")))?.DueAtUtc == due &&
                (await snapshot.GetAsync<CloudTelegramSource>(SourceKey(30)))?.QueryRequest == request,
                "legacy query snapshots, pacing and future delivery retries retain exact durable wake deadlines");
            check(await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + SourceKey(22)) is not null &&
                await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + SourceKey(21)) is not null,
                "known pending news and committed orphan confirmation reconstruct independent source work intents");
            check((await snapshot.GetAsync<CloudTelegramSource>(SourceKey(44))) is { State: "Done", Outcome: "attachment-rejected" } &&
                (await snapshot.GetAsync<CloudTelegramSource>(SourceKey(45))) is { State: "Done", Outcome: "query-unauthorized" } &&
                await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + SourceKey(44)) is null &&
                await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + SourceKey(45)) is null,
                "completed permanent failures and authorization denials do not awaken or invent a missing query interpretation");
            var staged = (await snapshot.GetAsync<CloudTelegramMediaRecord>("telegram-media:900:71:20"))!;
            await using (var physical = await target.OpenAttachmentAsync(info.Id))
            {
                using var copy = new MemoryStream(); await physical.CopyToAsync(copy);
                check(staged.Originals.Single() == info && copy.ToArray().SequenceEqual(originals),
                    "SQL binary staging imports exact original bytes and metadata into immutable Blob storage");
            }
            using var transport = new OfflineTelegram(); using var http = new HttpClient(transport);
            using var models = new ForbiddenModel(); using var modelHttp = new HttpClient(models);
            using var runtime = new CloudTelegramRuntime(target, new CloudTopicService(target), new ForbiddenAnswers(),
                new(900, "radio_test", "synthetic", () => new Dictionary<long, string> { [71] = "editor", [72] = "other" }),
                new(new Uri("https://model.invalid/v1/"), "synthetic", "unused"), telegramTransport: http,
                classifierTransport: modelHttp, queryTransport: modelHttp, imageTransport: modelHttp, speechTransport: modelHttp);
            await runtime.DrainAsync();
            var topics = await (await target.ReadAsync()).ListAsync<CloudTopicRecord>("topic:");
            check(topics.Count(t => t.SourceUniqueId == "telegram:71:21") == 1 && topics.Count(t => t.SourceUniqueId == "telegram:71:22") == 1,
                "migrated pending sources recover without a webhook, duplicate Topic or external AI");
            var count = topics.Count;
            await runtime.AcceptAsync(900, 1, Payload(1, 10, "/add_news altered duplicate"));
            await runtime.AcceptAsync(900, 10001, Payload(10001, 10, "/add_news Original legacy news"));
            await runtime.AcceptAsync(900, 10002, Payload(10002, 31, "Count prepared news"));
            await runtime.DrainAsync();
            check((await (await target.ReadAsync()).ListAsync<CloudTopicRecord>("topic:")).Count == count && transport.Sends == 0 && models.Calls == 0,
                "duplicate old update and new update for old source cannot recreate content, rerun classification or resend delivered output");
            await runtime.AcceptAsync(900, 10003, Callback(10003, "new-review", "rv:" + reviewToken + ":a", 5010));
            await runtime.DrainAsync();
            await runtime.AcceptAsync(900, 10004, Callback(10004, "new-review", "rv:" + reviewToken + ":a", 5010));
            await runtime.AcceptAsync(900, 10005, Callback(10005, "old-review", "rv:" + previousToken + ":a", 5012));
            await runtime.DrainAsync();
            check(await new CloudTopicService(target).GetAsync(review) is { Revision: 2, Location.Folder: SystemFolder.Inbox } &&
                await new CloudTopicService(target).GetAsync(previouslyAccepted) is { Revision: 2, Location.Folder: SystemFolder.Inbox } &&
                (await (await target.ReadAsync()).GetAsync<CloudTelegramUpdate>(UpdateKey(10005)))?.Outcome == "review-already-handled",
                "old visible rv buttons and migrated accepted receipts apply/replay exactly once with revision fencing");
            await runtime.AcceptAsync(900, 10006, Callback(10006, "wrong-message", "cl:" + clarificationToken + ":a", 9999));
            await runtime.AcceptAsync(900, 10007, Callback(10007, "wrong-owner", "cl:" + clarificationToken + ":a", 6020, sender: 72));
            await runtime.DrainAsync();
            check(!(await (await target.ReadAsync()).ListAsync<CloudTopicRecord>("topic:")).Any(t => t.SourceUniqueId == "telegram:71:20"),
                "migrated clarification retains sender ownership and confirmed bot/chat/report-message binding");
            await runtime.AcceptAsync(900, 10008, Callback(10008, "new-clarification", "cl:" + clarificationToken + ":a", 6020));
            await runtime.DrainAsync();
            await runtime.AcceptAsync(900, 10009, Callback(10009, "new-clarification", "cl:" + clarificationToken + ":a", 6020));
            await runtime.AcceptAsync(900, 10010, pendingCallback.Replace("\"update_id\":221", "\"update_id\":10010", StringComparison.Ordinal));
            await runtime.AcceptAsync(900, 10011, declinedCallback.Replace("\"update_id\":223", "\"update_id\":10011", StringComparison.Ordinal));
            await runtime.DrainAsync();
            topics = await (await target.ReadAsync()).ListAsync<CloudTopicRecord>("topic:");
            var promoted = topics.Single(t => t.SourceUniqueId == "telegram:71:20");
            check(promoted.Attachments.Single() == info && promoted.OriginalContent == "A preserved spoken lead" &&
                topics.Count(t => t.SourceUniqueId == "telegram:71:21") == 1 && !topics.Any(t => t.SourceUniqueId == "telegram:71:23") &&
                transport.Downloads == 0 && transport.Sends == 0 && models.Calls == 0,
                "old cl buttons, completed/pending receipt replay and staged originals remain faithful without redownload, AI or resends");

            var historicalAttempt = await FailPreparation(historicalFailure, 14);
            await Sql("UPDATE ProcessingCompletions SET FinalFolder='Parsing Errors' WHERE AttemptId=@attempt", ("attempt", historicalAttempt.ToString("D")));
            await using (var historical = await CloudMigration.PrepareAsync(settings.ConnectionString, root, new CloudTelegramMigration()))
            {
                check(historical.Report.CutoverAllowed, "historical Parsing Errors completion passes the migration gate");
                var restored = await Empty(); await historical.ImportIntoEmptyAsync(restored);
                var records = await restored.ReadAsync(); var key = CloudTelegramRecords.DeliveryKey(900, historicalAttempt.ToString("D"));
                check(await records.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(historicalAttempt)) is { FinalFolder: SystemFolder.ParsingErrors } &&
                    await records.GetAsync<CloudTelegramDelivery>(key) is { State: "Pending", Text: "Untitled news\nFinal location: Parsing Errors", Token: null } &&
                    await records.GetAsync<CloudWorkSignal>("signal:telegram:" + key) is not null,
                    "historical Parsing Errors without a delivery row reconstructs a typed completion and durable pending notification");
            }
            foreach (var invalidFolder in new[] { "RawInput", "Mystery", "parsingerrors", "Parsing Errors ", "5" })
            {
                await Sql("UPDATE ProcessingCompletions SET FinalFolder=@folder WHERE AttemptId=@attempt", ("folder", invalidFolder), ("attempt", historicalAttempt.ToString("D")));
                try
                {
                    await using var rejected = await CloudMigration.PrepareAsync(settings.ConnectionString, root, new CloudTelegramMigration());
                    throw new Exception("Invalid completion folder was not rejected at the source reader.");
                }
                catch (InvalidDataException error) when (error.Message == "Unknown source completion folder.")
                { check(true, "unsupported completion folder is refused: '" + invalidFolder + "'"); }
            }
            await Sql("UPDATE ProcessingCompletions SET FinalFolder='Parsing Errors' WHERE AttemptId=@attempt", ("attempt", historicalAttempt.ToString("D")));

            async Task Gap(string table, string code)
            {
                var rejected = new CloudTelegramMigration();
                await using var blocked = await CloudMigration.PrepareAsync(settings.ConnectionString, root, rejected);
                check(!blocked.Report.CutoverAllowed && rejected.Gaps.Any(g => g.Table == table && g.Code == code) &&
                    blocked.Report.Gaps.Any(g => g.Table == table), "incompatible Telegram state blocks cutover with structured mapping gap: " + code);
                var empty = await Empty();
                try { await blocked.ImportIntoEmptyAsync(empty); throw new Exception("Blocked migration activated."); }
                catch (InvalidOperationException) { }
                check((await empty.ReadAsync()).Generation == 0, "mapping gap does not reserve or publish destination: " + code);
                await using var archive = WorkspaceArchive.PrivateTemporaryFile(); await blocked.WriteStagingArchiveAsync(archive); archive.Position = 0;
                await using var package = await WorkspaceArchive.OpenAsync(archive);
                check(package.Manifest.Records.Any(r => r.Key!.StartsWith("telegram-mapping-gap:", StringComparison.Ordinal)),
                    "staging archive retains structured mapping-gap evidence: " + code);
            }
            await Sql("UPDATE TelegramRouting SET Route='unsupported' WHERE MessageId=22");
            await Gap("TelegramRouting", "unsupported-route");
            await Sql("UPDATE TelegramRouting SET Route=NULL WHERE MessageId=22");
            await Gap("TelegramRouting", "classifier-outcome-unknown");
            await Sql("UPDATE TelegramRouting SET Route='news' WHERE MessageId=22");
            await Sql("UPDATE TelegramRoutingMedia SET WorkState='Started' WHERE MessageId=20");
            await Gap("TelegramRoutingMedia", "media-call-outcome-unknown");
            await Sql("UPDATE TelegramRoutingMedia SET WorkState='Staged' WHERE MessageId=20");
            await Sql("UPDATE TelegramQueries SET RequestJson='{\"operation\":\"search\",\"text\":\"news\"}',AnswerText=NULL,SnapshotAt=NULL WHERE MessageId=30");
            await Gap("TelegramRouting", "query-answer-outcome-unknown");
            await Sql("DELETE FROM TelegramQueries WHERE MessageId=30");
            await Gap("TelegramRouting", "query-interpretation-outcome-unknown");
            await using var retained = new MySqlCommand("SELECT COUNT(*) FROM TelegramRoutingMedia WHERE MessageId=20 AND Originals=@bytes AND WorkState='Staged'", source);
            retained.Parameters.AddWithValue("bytes", JsonSerializer.SerializeToUtf8Bytes(new[] { new SubmissionOriginal(info, originals) }));
            check(Convert.ToInt64(await retained.ExecuteScalarAsync(), CultureInfo.InvariantCulture) == 1,
                "all migration and rejection paths leave original SQL media bytes/state untouched");
        }
        finally
        {
            MySqlConnection.ClearAllPools();
            await using var drop = new MySqlCommand("DROP DATABASE `" + name + "`", admin); await drop.ExecuteNonQueryAsync();
            Directory.Delete(root, recursive: true);
        }
    }
    private static string Payload(long update, long message, string text, bool voice = false)
        => JsonSerializer.Serialize(new { update_id = update, message = new { message_id = message,
            from = new { id = 71, is_bot = false, first_name = "Editor" }, chat = new { id = 71, type = "private" }, text,
            voice = voice ? new { file_id = "must-not-download", mime_type = "audio/ogg", file_size = 20 } : null } },
            new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
    private static string Callback(long update, string query, string data, long report, long sender = 71)
        => JsonSerializer.Serialize(new { update_id = update, callback_query = new { id = query, data,
            from = new { id = sender, is_bot = false }, message = new { message_id = report,
                from = new { id = 900, is_bot = true }, chat = new { id = 71 } } } });
    private static string SourceKey(long message) => "telegram-source:900:71:" + message;
    private static string UpdateKey(long update) => "telegram-update:900:" + update.ToString("D20", CultureInfo.InvariantCulture);
    private static string DeliveryKey(long message, string kind) => CloudTelegramRecords.DeliveryKey(900, kind + "~" + CloudTelegramRecords.Hash(SourceKey(message)));
    private sealed class ForbiddenAnswers : IRadioQueryService
    {
        public Task<string> AnswerAsync(RadioQuery query, CancellationToken ct = default)
            => throw new InvalidOperationException("A retained answer must not be regenerated.");
    }
    private sealed class ForbiddenModel : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Calls++; throw new InvalidOperationException("Migration/recovery must not rerun external AI."); }
    }
    private sealed class OfflineTelegram : HttpMessageHandler
    {
        internal int Sends; internal int Downloads;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/sendMessage", StringComparison.Ordinal)) { Sends++; throw new InvalidOperationException("Old sends must not replay."); }
            if (path.EndsWith("/getFile", StringComparison.Ordinal) || path.Contains("/file/", StringComparison.Ordinal))
            { Downloads++; throw new InvalidOperationException("Originals must come from migrated physical bytes."); }
            if (!path.EndsWith("/answerCallbackQuery", StringComparison.Ordinal) && !path.EndsWith("/editMessageReplyMarkup", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected Telegram operation.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"result\":true}", Encoding.UTF8, "application/json") });
        }
    }
}
