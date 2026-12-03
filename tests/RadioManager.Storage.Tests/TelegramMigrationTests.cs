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
            await using var source = new MySqlConnection(settings.ConnectionString); await source.OpenAsync();
            async Task Sql(string sql, params (string Name, object? Value)[] values)
            {
                await using var command = new MySqlCommand(sql, source);
                foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
                await command.ExecuteNonQueryAsync();
            }
            // Build the real predecessor forward from its embedded SQL; never remove an applied migration.
            await Sql("CREATE TABLE SchemaVersions (Version INT PRIMARY KEY, Sha256 CHAR(64) NOT NULL) ENGINE=InnoDB");
            for (var version = 1; version <= 14; version++)
            {
                var script = Migration(version);
                foreach (var statement in script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) await Sql(statement);
                await Sql("INSERT INTO SchemaVersions VALUES (@version,@hash)", ("version", version), ("hash", CloudTelegramRecords.Hash(script)));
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
            async Task Topic(Guid topic, Guid attempt, long message, string folder, string? token, long revision, long? report, string? delivery = "Sent", string? completionFolder = null)
            {
                await Sql("INSERT INTO Topics VALUES (@id,'Original legacy news','Legacy title','Prepared legacy text','Editor / Telegram',@source,@revision)",
                    ("id", topic.ToString("D")), ("source", "telegram:71:" + message), ("revision", revision));
                await Sql("INSERT INTO TopicLocations VALUES (@id,@folder,NULL,NULL)", ("id", topic.ToString("D")), ("folder", folder));
                await Sql("INSERT INTO TelegramOrigins VALUES (@source,900,71,@message,71,'editor')", ("source", "telegram:71:" + message), ("message", message));
                await Sql("INSERT INTO TelegramUpdates (BotId,UpdateId,Payload,Outcome,InternalUser,TopicId) VALUES (900,@update,@payload,'persisted','editor',@topic)",
                    ("update", update), ("payload", Payload(update++, message, "/add_news Original legacy news")), ("topic", topic.ToString("D")));
                await Sql("INSERT INTO ProcessingCompletions VALUES (@attempt,@topic,@source,'Legacy title',@folder,UTC_TIMESTAMP(6))",
                    ("attempt", attempt.ToString("D")), ("topic", topic.ToString("D")), ("source", "telegram:71:" + message), ("folder", completionFolder ?? (token is null ? "Inbox" : "Review")));
                if (token is not null)
                    await Sql("INSERT INTO TelegramReviewContexts VALUES (@attempt,@token,1)", ("attempt", attempt.ToString("D")), ("token", token));
                if (delivery is not null)
                    await Sql("INSERT INTO TelegramCompletionDelivery (AttemptId,BotId,State,ResponseMessageId,ResponseChatId) VALUES (@attempt,900,@state,@report,@chat)",
                        ("attempt", attempt.ToString("D")), ("state", delivery), ("report", report), ("chat", report is null ? null : 71));
            }
            async Task LaterAttempt(Guid topic, Guid attempt, long message, string folder)
            {
                await Sql("INSERT INTO ProcessingCompletions VALUES (@attempt,@topic,@source,'Later edited snapshot',@folder,TIMESTAMPADD(SECOND,1,UTC_TIMESTAMP(6)))",
                    ("attempt", attempt.ToString("D")), ("topic", topic.ToString("D")), ("source", "telegram:71:" + message), ("folder", folder));
                await Sql("INSERT INTO TelegramCompletionDelivery (AttemptId,BotId) VALUES (@attempt,900)", ("attempt", attempt.ToString("D")));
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
            var queued = Guid.NewGuid(); var queuedAttempt = Guid.NewGuid(); var laterAttempt = Guid.NewGuid(); var afterSent = Guid.NewGuid();
            var undiscovered = Guid.NewGuid(); var undiscoveredAttempt = Guid.NewGuid(); var nonReadyAttempt = Guid.NewGuid();
            var afterUndiscovered = Guid.NewGuid();
            await Topic(queued, queuedAttempt, 15, "Review", null, 9, null, "Pending");
            await Topic(undiscovered, undiscoveredAttempt, 16, "Inbox", null, 1, null, delivery: null);
            await LaterAttempt(undiscovered, afterUndiscovered, 16, "Inbox");
            await LaterAttempt(queued, laterAttempt, 15, "Review");
            await Sql("INSERT INTO TelegramReviewContexts VALUES (@attempt,@token,3)",
                ("attempt", laterAttempt.ToString("D")), ("token", Guid.NewGuid().ToString("N")));
            await LaterAttempt(delivered, afterSent, 11, "Inbox");
            await LaterAttempt(queued, nonReadyAttempt, 15, "Duplicates");
            var tiedTopic = Guid.NewGuid(); var tiedInbox = Guid.NewGuid(); var tiedReview = Guid.NewGuid();
            await Topic(tiedTopic, tiedInbox, 17, "Review", null, 9, null, "Pending");
            await LaterAttempt(tiedTopic, tiedReview, 17, "Review");
            await Sql("INSERT INTO TelegramReviewContexts VALUES (@attempt,@token,3)",
                ("attempt", tiedReview.ToString("D")), ("token", Guid.NewGuid().ToString("N")));
            await Sql("UPDATE ProcessingCompletions SET CompletedAt=TIMESTAMP('2025-01-01 00:00:00.123456') WHERE TopicId=@topic", ("topic", tiedTopic.ToString("D")));
            async Task<Guid> FailPreparation(Guid id, long message)
            {
                var sourceId = "telegram:71:" + message;
                // This database is intentionally still on 014. Record the predecessor's committed
                // terminal state rather than invoking a current writer against an unmigrated schema.
                await Sql("INSERT INTO Topics VALUES (@id,'Unparsed news',NULL,'','Editor / Telegram',@source,3)", ("id", id.ToString("D")), ("source", sourceId));
                await Sql("INSERT INTO TopicLocations VALUES (@id,'Parsing Errors',NULL,NULL)", ("id", id.ToString("D")));
                await Sql("INSERT INTO TelegramOrigins VALUES (@source,900,71,@message,71,'editor')", ("source", sourceId), ("message", message));
                await Sql("INSERT INTO TelegramUpdates (BotId,UpdateId,Payload,Outcome,InternalUser,TopicId) VALUES (900,@update,@payload,'persisted','editor',@topic)",
                    ("update", update), ("payload", Payload(update++, message, "/add_news Unparsed news")), ("topic", id.ToString("D")));
                var attempt = Guid.NewGuid();
                await Sql("INSERT INTO ProcessingWork (TopicId,AttemptNumber,FailureCount,Stage,ErrorCode,UpdatedAt) VALUES (@id,1,1,'Failed','ModelUnavailable',UTC_TIMESTAMP(6))", ("id", id.ToString("D")));
                await Sql("INSERT INTO ProcessingCompletions (AttemptId,TopicId,SourceUniqueId,Title,FinalFolder) VALUES (@attempt,@id,@source,NULL,'ParsingErrors')",
                    ("attempt", attempt.ToString("D")), ("id", id.ToString("D")), ("source", sourceId));
                return attempt;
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
            await Routing(24, "ambiguous", null, Guid.NewGuid().ToString("N"), "Pending", null, "Unsent old prompt");
            await Sql("INSERT INTO TelegramUpdates (BotId,UpdateId,Payload) VALUES (900,124,@prompt),(900,125,@unhandled)",
                ("prompt", Payload(124, 24, "Unsent old prompt")), ("unhandled", Payload(125, 25, "Uncommitted old message")));
            await Routing(44, "news", null, Guid.NewGuid().ToString("N"), "Pending", null, "Permanently rejected old attachment");
            await Routing(45, "query", null, Guid.NewGuid().ToString("N"), "Pending", null, "Old unauthorized query");
            foreach (var (message, outcome) in new[] { (44L, "attachment-rejected"), (45L, "query-unauthorized") })
                await Sql("INSERT INTO TelegramUpdates (BotId,UpdateId,Payload,Outcome) VALUES (900,@update,@payload,@outcome)",
                    ("update", 100 + message), ("payload", Payload(100 + message, message, message == 44 ? "Permanently rejected old attachment" : "Old unauthorized query")),
                    ("outcome", outcome));
            // MySQL intake can settle a replay without a query interpretation or clarification decision.
            const string retiredQuery = "Retired query without interpretation", retiredPrompt = "Retired clarification before classification";
            await Routing(46, "query", null, Guid.NewGuid().ToString("N"), "Pending", null, retiredQuery);
            await Routing(47, null, null, Guid.NewGuid().ToString("N"), "Pending", null, retiredPrompt);
            var retiredUpdates = new (long Id, string Payload, string Outcome, string? User, long? Message)[]
            {
                (146, Payload(146, 46, retiredQuery), "query-retired", "editor", 46),
                (147, Payload(147, 47, retiredPrompt), "clarification-retired", "editor", 47),
                (247, Callback(247, "old-retired", "cl:" + clarificationToken + ":a", 6020), "clarification-retired", null, null)
            };
            foreach (var (id, payload, outcome, user, _) in retiredUpdates)
                await Sql("INSERT INTO TelegramUpdates (BotId,UpdateId,Payload,Outcome,InternalUser,Attempts) VALUES (900,@id,@payload,@outcome,@user,2)",
                    ("id", id), ("payload", payload), ("outcome", outcome), ("user", user));
            await Sql("INSERT INTO TelegramUpdates (BotId,UpdateId,Payload) VALUES (900,346,@query),(900,347,@prompt)",
                ("query", Payload(346, 46, retiredQuery)), ("prompt", Payload(347, 47, retiredPrompt)));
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
            check(!converter.Gaps.Any(g => g.Table == "TelegramUpdates" && g.Code == "unsupported-update-outcome"),
                "MySQL intake's query-retired and clarification-retired are supported terminal migration values");
            check(plan.Report.CutoverAllowed && converter.Gaps.Count == 0 && plan.Report.SourceRows["SchemaVersions"] == 14 &&
                !plan.Report.SourceRows.ContainsKey("TelegramSubmissionReceipts"), "populated exact 014 Telegram fixture has complete per-row runtime conversion receipts" +
                (plan.Report.CutoverAllowed ? "" : ": " + string.Join(", ", converter.Gaps.Select(g => g.Table + "/" + g.Code)) + "; " +
                    string.Join(", ", plan.Report.Gaps.Select(g => g.Table + "/" + g.Condition))));
            var target = await Empty(); await plan.ImportIntoEmptyAsync(target);
            var snapshot = await target.ReadAsync();
            var firstReady = await snapshot.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(queuedAttempt));
            var laterReady = await snapshot.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(laterAttempt));
            check(firstReady is { TopicRevision: 9, FinalFolder: SystemFolder.Inbox } && laterReady is { TopicRevision: 3, FinalFolder: SystemFolder.Review } &&
                firstReady.CreatedAtUtc < laterReady.CreatedAtUtc, "migration produces the immutable earlier Inbox despite its larger import-time revision");
            check(!snapshot.Keys("telegram-legacy-ready:" + CloudTelegramRecords.Hash("telegram:71:17")).Any() &&
                await snapshot.GetAsync<CloudTelegramDelivery>(CompletionKey(tiedInbox)) is { State: "Rejected" } &&
                await snapshot.GetAsync<CloudTelegramDelivery>(CompletionKey(tiedReview)) is { State: "Rejected" } &&
                !snapshot.Keys("signal:telegram:" + CompletionKey(tiedInbox)).Any() && !snapshot.Keys("signal:telegram:" + CompletionKey(tiedReview)).Any(),
                "014 refuses to reserve a send when historical Inbox and Review share the exact timestamp and their revisions are not comparable");
            check(await snapshot.GetAsync<CloudTelegramDelivery>(CompletionKey(afterUndiscovered)) is { State: "Rejected" } &&
                await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + CompletionKey(afterUndiscovered)) is null,
                "014 does not substitute a later queued report for a first ready snapshot that had no delivery intent");
            check(!snapshot.Keys("telegram-send:900:accepted~").Any() &&
                (await snapshot.GetAsync<LegacyReadyReadback>("telegram-legacy-ready:" + CloudTelegramRecords.Hash("telegram:71:15")))?.AttemptId == queuedAttempt &&
                await snapshot.GetAsync<CloudTelegramDelivery>(CompletionKey(queuedAttempt)) is { State: "Pending" } &&
                await snapshot.GetAsync<CloudTelegramDelivery>(CompletionKey(laterAttempt)) is { State: "Rejected", Diagnostic: "superseded-ready-attempt" } &&
                await snapshot.GetAsync<CloudTelegramDelivery>(CompletionKey(afterSent)) is { State: "Rejected", Diagnostic: "superseded-ready-attempt" } &&
                await snapshot.GetAsync<CloudTelegramDelivery>(CompletionKey(nonReadyAttempt)) is { State: "Rejected", Diagnostic: "not-ready-outcome" } &&
                await snapshot.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(undiscoveredAttempt)) is { FinalFolder: SystemFolder.Inbox } &&
                await snapshot.GetAsync<CloudTelegramDelivery>(CompletionKey(undiscoveredAttempt)) is null,
                "014 imports only its once-only eligible pending ready report; no retrospective receipts or undiscovered sends");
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
            check(retry.Text == "Exact old answer" && retry.State == "Rejected" && pace.NotBeforeUtc > plan.Report.SnapshotUtc &&
                await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + DeliveryKey(30, "query")) is null &&
                (await snapshot.GetAsync<CloudTelegramSource>(SourceKey(30)))?.QueryRequest == request,
                "legacy query snapshots and pacing survive, but an unsent obsolete query has no wake");
            check(await snapshot.GetAsync<CloudTelegramDelivery>(DeliveryKey(24, "clarification")) is { State: "Rejected", Diagnostic: "legacy-clarification-retired" } &&
                await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + DeliveryKey(24, "clarification")) is null &&
                await snapshot.GetAsync<CloudTelegramUpdate>(UpdateKey(125)) is { Outcome: "legacy-update-retired" },
                "an old prompt or uncommitted old update cannot become a post-cutover submission");
            check(await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + SourceKey(22)) is not null &&
                await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + SourceKey(21)) is not null,
                "known pending news and committed orphan confirmation reconstruct independent source work intents");
            check((await snapshot.GetAsync<CloudTelegramSource>(SourceKey(44))) is { State: "Done", Outcome: "attachment-rejected" } &&
                (await snapshot.GetAsync<CloudTelegramSource>(SourceKey(45))) is { State: "Done", Outcome: "query-unauthorized" } &&
                await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + SourceKey(44)) is null &&
                await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + SourceKey(45)) is null,
                "completed permanent failures and authorization denials do not awaken or invent a missing query interpretation");
            foreach (var (id, payload, outcome, user, message) in retiredUpdates)
                check(await snapshot.GetAsync<CloudTelegramUpdate>(UpdateKey(id)) is { } saved && saved.Outcome == outcome && saved.Payload == payload &&
                    await snapshot.GetAsync<CloudTelegramMigratedUpdateMetadata>("telegram-update-metadata:900:" + id.ToString("D20", CultureInfo.InvariantCulture)) is { Attempts: 2 } detail &&
                    detail.Outcome == outcome && detail.InternalUser == user && detail.TopicId is null &&
                    !snapshot.Keys("signal:telegram:" + UpdateKey(id)).Any() && (message is not long m ||
                        await snapshot.GetAsync<CloudTelegramSource>(SourceKey(m)) is { State: "Done", TopicId: null, RetryAtUtc: null } retainedSource &&
                        retainedSource.Outcome == outcome && !snapshot.Keys("signal:telegram:" + SourceKey(m)).Any()),
                    $"populated update {id} retains exact {outcome} history with no post-cutover wake");
            foreach (var (id, outcome) in new[] { (346L, "query-retired"), (347L, "clarification-retired") })
                check(await snapshot.GetAsync<CloudTelegramUpdate>(UpdateKey(id)) is { RetryAtUtc: null } replay && replay.Outcome == outcome &&
                    !snapshot.Keys("signal:telegram:" + UpdateKey(id)).Any() &&
                    await snapshot.GetAsync<CloudTelegramMigratedUpdateMetadata>("telegram-update-metadata:900:" + id.ToString("D20", CultureInfo.InvariantCulture)) is { Outcome: null },
                    $"pending replay {id} preserves its raw ledger and inherits the settled source retirement without a wake");
            var staged = (await snapshot.GetAsync<CloudTelegramMediaRecord>("telegram-media:900:71:20"))!;
            await using (var physical = await target.OpenAttachmentAsync(info.Id))
            {
                using var copy = new MemoryStream(); await physical.CopyToAsync(copy);
                check(staged.Originals.Single() == info && copy.ToArray().SequenceEqual(originals),
                    "SQL binary staging imports exact original bytes and metadata into immutable Blob storage");
            }
            using var transport = new OfflineTelegram(); using var http = new HttpClient(transport);
            var options = new CloudTelegramOptions(900, "radio_test", "synthetic", () => new Dictionary<long, string> { [71] = "editor", [72] = "other" },
                new Uri("https://console.example.test"));
            using var runtime = new CloudTelegramRuntime(target, options, http);
            await runtime.DrainAsync();
            var topics = await (await target.ReadAsync()).ListAsync<CloudTopicRecord>("topic:");
            check(topics.Count(t => t.SourceUniqueId == "telegram:71:21") == 1 && topics.Count(t => t.SourceUniqueId == "telegram:71:22") == 1,
                "migrated pending sources recover without a webhook, duplicate Topic or external AI");
            var count = topics.Count;
            await runtime.AcceptAsync(900, 1, Payload(1, 10, "/add_news altered duplicate"));
            await runtime.AcceptAsync(900, 10001, Payload(10001, 10, "/add_news Original legacy news"));
            await runtime.AcceptAsync(900, 10002, Payload(10002, 31, "Count prepared news"));
            await runtime.DrainAsync();
            check((await (await target.ReadAsync()).ListAsync<CloudTopicRecord>("topic:")).Count == count && transport.Bodies.Count == 0,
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
            await runtime.AcceptAsync(900, 10012, Payload(10012, 24, "Unsent old prompt"));
            await runtime.AcceptAsync(900, 10013, Payload(10013, 30, "Count prepared news"));
            await runtime.AcceptAsync(900, 10014, Payload(10014, 23, "Declined lead"));
            await runtime.AcceptAsync(900, 10015, Payload(10015, 46, retiredQuery));
            await runtime.AcceptAsync(900, 10016, Payload(10016, 47, retiredPrompt));
            await runtime.AcceptAsync(900, 10017, Callback(10017, "old-retired", "cl:" + clarificationToken + ":a", 6020));
            await runtime.DrainAsync();
            topics = await (await target.ReadAsync()).ListAsync<CloudTopicRecord>("topic:");
            var retiredSourceIds = new[] { "telegram:71:20", "telegram:71:23", "telegram:71:24", "telegram:71:25", "telegram:71:30", "telegram:71:46", "telegram:71:47" };
            check(topics.Count(t => t.SourceUniqueId == "telegram:71:21") == 1 && !topics.Any(t => retiredSourceIds.Contains(t.SourceUniqueId)) &&
                transport.Downloads == 0 && transport.Bodies.Count == 0,
                "obsolete cl buttons, uncommitted prompts, old queries and declines remain silent on replay; committed news survives");
            await Unthrottle(target);
            await runtime.DrainAsync();
            using (var restarted = new CloudTelegramRuntime(target, options, http)) await restarted.DrainAsync();
            var resumed = await target.ReadAsync();
            check(transport.Bodies.Count == 1 && ReadyBody(transport.Bodies.Single(), 15, queued, "Inbox") &&
                !resumed.Keys("telegram-send:900:accepted~").Any() &&
                await resumed.GetAsync<CloudTelegramDelivery>(CompletionKey(undiscoveredAttempt)) is null &&
                await resumed.GetAsync<CloudTelegramDelivery>(CompletionKey(queuedAttempt)) is { State: "Sent", ResponseChatId: 71 },
                "only the queued 014 ready report reaches the original message, once across restart and without retrospective acceptance");

            var historicalAttempt = await FailPreparation(historicalFailure, 14);
            await Sql("UPDATE ProcessingCompletions SET FinalFolder='Parsing Errors' WHERE AttemptId=@attempt", ("attempt", historicalAttempt.ToString("D")));
            await using (var historical = await CloudMigration.PrepareAsync(settings.ConnectionString, root, new CloudTelegramMigration()))
            {
                check(historical.Report.CutoverAllowed, "historical Parsing Errors completion passes the migration gate");
                var restored = await Empty(); await historical.ImportIntoEmptyAsync(restored);
                var records = await restored.ReadAsync(); var key = CloudTelegramRecords.DeliveryKey(900, historicalAttempt.ToString("D"));
                check(await records.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(historicalAttempt)) is { FinalFolder: SystemFolder.ParsingErrors } &&
                    await records.GetAsync<CloudTelegramDelivery>(key) is null && await records.GetAsync<CloudWorkSignal>("signal:telegram:" + key) is null,
                    "historical Parsing Errors without a delivery row restores only the typed snapshot");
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
            async Task RejectSchema(string message, string scenario)
            {
                try
                {
                    await using var rejected = await CloudMigration.PrepareAsync(settings.ConnectionString, root, new CloudTelegramMigration());
                    throw new Exception("FAILED schema admission: " + scenario);
                }
                catch (InvalidDataException error) when (error.Message == message) { check(true, scenario); }
            }
            await Sql("UPDATE SchemaVersions SET Sha256=REPEAT('0',64) WHERE Version=14");
            await RejectSchema("Source migration history is missing or differs from the supported schema.", "014 with a mismatched recorded checksum is refused");
            await Sql("UPDATE SchemaVersions SET Sha256=@hash WHERE Version=14", ("hash", CloudTelegramRecords.Hash(Migration(14))));
            await Sql("ALTER TABLE TelegramOrigins ADD ExtraField INT NULL");
            await RejectSchema("Source column schema differs from the supported migrations.", "014 with a changed column inventory is refused");
            await Sql("ALTER TABLE TelegramOrigins DROP COLUMN ExtraField");
            await Sql(Migration(15));
            await RejectSchema("Source submission receipt schema and migration history disagree.", "interrupted 015 DDL without recorded history is refused even when empty");
            // Finish the exact 015 predecessor before qualifying the next additive migration below.
            await Sql("INSERT INTO SchemaVersions VALUES (15,@hash)", ("hash", CloudTelegramRecords.Hash(Migration(15))));
            await Sql("ALTER TABLE TelegramSubmissionReceipts ADD ExtraField INT NULL");
            await RejectSchema("Source column schema differs from the supported migrations.", "015 receipt columns are checked, not treated as optional");
            await Sql("ALTER TABLE TelegramSubmissionReceipts DROP COLUMN ExtraField");

            var pendingTopic = Guid.NewGuid(); var pendingReady = Guid.NewGuid(); var pendingLater = Guid.NewGuid();
            var receiptSentTopic = Guid.NewGuid(); var receiptSentReady = Guid.NewGuid();
            var receiptUnknownTopic = Guid.NewGuid(); var receiptUnknownReady = Guid.NewGuid();
            var receiptDeniedTopic = Guid.NewGuid(); var receiptDeniedReady = Guid.NewGuid();
            var pendingReviewToken = Guid.NewGuid().ToString("N");
            await Topic(pendingTopic, pendingReady, 51, "Review", pendingReviewToken, 1, null, delivery: null);
            await LaterAttempt(pendingTopic, pendingLater, 51, "Inbox");
            await Topic(receiptSentTopic, receiptSentReady, 52, "Inbox", null, 1, 7052);
            await Topic(receiptUnknownTopic, receiptUnknownReady, 53, "Review", null, 1, null, "Pending", completionFolder: "Review");
            await Topic(receiptDeniedTopic, receiptDeniedReady, 54, "Inbox", null, 1, null, "Pending");
            async Task Submission(long message, Guid topic, Guid attempt, string state, long? report = null)
                => await Sql("INSERT INTO TelegramSubmissionReceipts (BotId,ChatId,MessageId,TopicId,ReadyAttemptId,State,ResponseMessageId,ResponseChatId,RetryAt,Diagnostic) VALUES (900,71,@message,@topic,@attempt,@state,@report,@chat,CASE WHEN @state='Pending' THEN TIMESTAMPADD(HOUR,1,UTC_TIMESTAMP(6)) END,CASE WHEN @state='Pending' THEN 'remote-rate-limited' END)",
                    ("message", message), ("topic", topic.ToString("D")), ("attempt", attempt.ToString("D")), ("state", state), ("report", report), ("chat", report is null ? null : 71));
            await Submission(51, pendingTopic, pendingReady, "Pending");
            await Submission(52, receiptSentTopic, receiptSentReady, "Sent", 6052);
            await Submission(53, receiptUnknownTopic, receiptUnknownReady, "Sending");
            await Submission(54, receiptDeniedTopic, receiptDeniedReady, "Unauthorized");
            const string addressed = "@radio_test According to @river_reporter, the ferry may not sail.";
            await Sql("UPDATE Topics SET OriginalContent=@text WHERE Id=@id", ("text", addressed), ("id", pendingTopic.ToString("D")));
            await Sql("UPDATE TelegramSubmissionReceipts SET SubmissionAddressing=@value WHERE TopicId=@id",
                ("value", JsonSerializer.Serialize(SubmissionAddressing.Capture(addressed, [new(0, "@radio_test".Length)]))), ("id", pendingTopic.ToString("D")));
            var current = new CloudTelegramMigration();
            await using var currentPlan = await CloudMigration.PrepareAsync(settings.ConnectionString, root, current);
            check(currentPlan.Report.CutoverAllowed && current.Gaps.Count == 0 && currentPlan.Report.SourceRows["SchemaVersions"] == 15 &&
                currentPlan.Report.SourceRows["TelegramSubmissionReceipts"] == 4, "populated 015 accounts for each real SQL receipt");
            var currentTarget = await Empty(); await currentPlan.ImportIntoEmptyAsync(currentTarget);
            check(await new CloudNewsReportService(currentTarget).GetWordingAsync() == NewsReportWording.Default,
                "pre-wording workspace opens with the listener thank-you defaults");
            var imported = await currentTarget.ReadAsync();
            var importedTopics = new CloudTopicService(currentTarget);
            var (addressedTopic, addressing) = await importedTopics.GetForPreparationAsync(pendingTopic);
            var importedOriginal = addressedTopic!.OriginalContent;
            const string edited = "@local_reporter says no decision was made.";
            check(importedOriginal == addressed && addressing?.WithoutAddress(importedOriginal) == "According to @river_reporter, the ferry may not sail." &&
                addressing.WithoutAddress(edited) == edited && (await importedTopics.GetForPreparationAsync(receiptSentTopic)).Addressing is null,
                "015 keeps the validated routing span with its original only; an edited original and receipts without metadata remain untouched");
            var pendingKey = AcceptedKey(51); var readyKey = CompletionKey(pendingReady);
            var delayed = await imported.GetAsync<CloudTelegramDelivery>(pendingKey);
            check(imported.Keys("legacy-sql:TelegramSubmissionReceipts:").Count() == 4 &&
                delayed is { Kind: "accepted", State: "Pending", SourceUniqueId: "telegram:71:51", ReadyAttemptId: var reserved, ChatId: 71,
                    SenderId: 71, InternalUser: "editor", Diagnostic: "remote-rate-limited", RetryAtUtc: DateTime retryAt, Text: "Submission accepted.", Token: null } &&
                reserved == pendingReady && (await imported.GetAsync<CloudWorkSignal>("signal:telegram:" + pendingKey))?.DueAtUtc == retryAt &&
                (await imported.GetAsync<CloudWorkSignal>("signal:telegram:" + readyKey))?.DueAtUtc == retryAt &&
                await imported.GetAsync<CloudTelegramDelivery>(readyKey) is { State: "Pending", Text: "Legacy title\nFinal location: Review" } &&
                await imported.GetAsync<CloudTelegramDelivery>(CompletionKey(pendingLater)) is { State: "Rejected" },
                "015 binds both phases to the exact origin and already reserved Review attempt, retaining immutable base text and the receipt retry deadline");
            check(await imported.GetAsync<CloudTelegramDelivery>(AcceptedKey(52)) is { State: "Sent", ResponseMessageId: 6052, ResponseChatId: 71 } &&
                await imported.GetAsync<CloudTelegramDelivery>(AcceptedKey(53)) is { State: "Uncertain", Diagnostic: "remote-outcome-unknown", ResponseMessageId: null } &&
                await imported.GetAsync<CloudTelegramDelivery>(AcceptedKey(54)) is { State: "Denied" } &&
                await imported.GetAsync<CloudTelegramDelivery>(CompletionKey(receiptDeniedReady)) is { State: "Denied" } &&
                await imported.GetAsync<CloudWorkSignal>("signal:telegram:" + AcceptedKey(52)) is null &&
                await imported.GetAsync<CloudWorkSignal>("signal:telegram:" + AcceptedKey(53)) is null,
                "015 retains sent response identities, normalizes interrupted sends to uncertain, and does not revive denied send bindings");

            using var currentTransport = new OfflineTelegram(); using var currentHttp = new HttpClient(currentTransport);
            async Task DrainUntil(int messages)
            {
                for (var batch = 0; batch < 4 && currentTransport.Bodies.Count < messages; batch++)
                {
                    // Release only the synthetic bot-wide pace between restarted workers, not receipt-specific retry state.
                    await Unthrottle(currentTarget);
                    using var worker = new CloudTelegramRuntime(currentTarget, options, currentHttp);
                    await worker.DrainAsync();
                }
            }
            await DrainUntil(2);
            check(currentTransport.Bodies.Count == 2 && ReadyBody(currentTransport.Bodies.Single(body => Thread(body, 15)), 15, queued, "Inbox") &&
                ReadyBody(currentTransport.Bodies.Single(body => Thread(body, 53)), 53, receiptUnknownTopic, "Review") &&
                !currentTransport.Bodies.Single(body => Thread(body, 53)).TryGetProperty("reply_markup", out _),
                "the delayed receipt blocks its own ready reply, not an older queued report or a tokenless Review after an uncertain receipt (sends: " +
                currentTransport.Bodies.Count + ")");
            await currentTarget.MutateAsync(async (tx, ct) =>
            {
                var row = (await tx.GetAsync<CloudTelegramDelivery>(pendingKey, ct))!;
                tx.Set(pendingKey, row with { RetryAtUtc = null }); return true;
            });
            await DrainUntil(4);
            using (var worker = new CloudTelegramRuntime(currentTarget, options, currentHttp))
            {
                await worker.AcceptAsync(900, 10015, Payload(10015, 51, "/add_news Original legacy news"));
                await worker.DrainAsync();
            }
            var receiptThread = currentTransport.Bodies.Where(body => Thread(body, 51)).ToArray();
            var plain = await (await currentTarget.ReadAsync()).GetAsync<CloudTelegramDelivery>(readyKey);
            check(currentTransport.Bodies.Count == 4 && receiptThread.Length == 2 &&
                receiptThread[0].GetProperty("text").GetString() == "Submission accepted." && !receiptThread[0].TryGetProperty("reply_markup", out _) &&
                ReadyBody(receiptThread[1], 51, pendingTopic, "Review") && !receiptThread[1].TryGetProperty("reply_markup", out _) &&
                plain is { State: "Sent", Text: "Legacy title\nFinal location: Review", ResponseChatId: 71, ResponseMessageId: > 0, Token: null },
                "migrated acceptance and exact linked button-free Review send in order once across replay and worker restart");
            const long forgedReview = 10020;
            using (var worker = new CloudTelegramRuntime(currentTarget, options, currentHttp))
            {
                await worker.AcceptAsync(900, forgedReview, Callback(forgedReview, "undelivered-review-token", "rv:" + pendingReviewToken + ":a", plain!.ResponseMessageId!.Value));
                await worker.DrainAsync();
            }
            check(await (await currentTarget.ReadAsync()).GetAsync<CloudTelegramUpdate>($"telegram-update:900:{forgedReview:D20}") is { Outcome: "review-invalid" } &&
                (await importedTopics.GetAsync(pendingTopic))?.Location.Folder == SystemFolder.Review && currentTransport.Bodies.Count == 4,
                "the formerly queued legacy token cannot authorize the new plain message even with its actual Telegram response identity");

            await Sql(Migration(16));
            await RejectSchema("Source news report wording schema and migration history disagree.", "interrupted wording DDL is not an exact predecessor");
            await Sql("INSERT INTO SchemaVersions VALUES (16,@hash)", ("hash", CloudTelegramRecords.Hash(Migration(16))));
            await using (var preHeadlines = await CloudMigration.PrepareAsync(settings.ConnectionString, root, new CloudTelegramMigration()))
                check(preHeadlines.Report.CutoverAllowed && !preHeadlines.Report.SourceRows.ContainsKey("ReportHeadlines"), "wording-only predecessor imports without fabricating headline provenance");
            await Sql(Migration(18));
            await RejectSchema("Source report headline schema and migration history disagree.", "interrupted headline decision DDL is not an exact predecessor");
            await Sql("INSERT INTO SchemaVersions VALUES (18,@hash)", ("hash", CloudTelegramRecords.Hash(Migration(18))));
            await using (var preDuplicate = await CloudMigration.PrepareAsync(settings.ConnectionString, root, new CloudTelegramMigration()))
                check(preDuplicate.Report.CutoverAllowed && !preDuplicate.Report.SourceRows.ContainsKey("TopicDuplicateLinks"),
                    "report-only predecessor remains importable without fabricated duplicate links");
            await Sql(Migration(19));
            await RejectSchema("Source duplicate link schema and migration history disagree.", "interrupted duplicate-link DDL is not an exact predecessor");
            await SchemaMigrator.ApplyAsync(settings.ConnectionString);
            var sqlReports = new SqlNewsReportService(settings.ConnectionString);
            var defaults = await sqlReports.GetWordingAsync();
            var wording = await sqlReports.SaveWordingAsync(defaults with { Opening = "Спасибо, слушатели!\nHere is the news.", Closing = "" });
            var reportTopics = new TopicService(settings.ConnectionString, new ManagedAttachmentStore(root));
            var reportEpisodes = new EpisodeService(settings.ConnectionString);
            var reportEpisode = await reportEpisodes.SaveVirtualCurrentAsync(await reportEpisodes.GetCurrentAsync(), new DateOnly(2032, 5, 6), "Report fixture", true);
            check(await sqlReports.GenerateAsync(reportEpisode.Id) is null, "MySQL returns no follow-up for an empty aired episode");
            var privateLead = (await reportTopics.CreateAsync(new("Private callback, @radio_test.", null, "", "Controlled source"))).Topic;
            var preparation = new ProcessingService(settings.ConnectionString);
            var privateAttempt = (await preparation.TryClaimAsync(privateLead.Id, TimeSpan.FromMinutes(2)))!;
            const string privateTitle = "Call the producer on 555 0142 before air";
            privateLead = await preparation.PublishAsync(privateAttempt, new("Unconfirmed submitted note: “Private callback”. Supporting details could not be verified.", privateTitle + ".", PreparationDisposition.Inbox));
            privateLead = await reportTopics.SaveAsync(privateLead.Id, new(privateLead.Revision, privateLead.OriginalContent, privateTitle, privateLead.FinalContent));
            var unreviewed = privateTitle.Replace("555 0142", "555.0142") + "\nFirst public summary.";
            privateLead = await reportTopics.SaveAsync(privateLead.Id, new(privateLead.Revision, privateLead.OriginalContent, privateLead.Title, unreviewed));
            var publicLead = (await reportTopics.CreateAsync(new("photo", null, "", "Controlled source"))).Topic;
            const string citation = "https://gazette.example.com/news/verified";
            publicLead = await reportTopics.SaveAsync(publicLead.Id, new(publicLead.Revision, "photo", "Verified headline", "Second public summary. [Gazette](" + citation + ")"));
            var comp = new CompositionService(settings.ConnectionString);
            await comp.MoveToEpisodeAsync(publicLead.Id, publicLead.Revision, reportEpisode);
            const string listenerCopy = "• Verified headline — " + citation;
            check(await sqlReports.GenerateAsync(reportEpisode.Id) == listenerCopy && await sqlReports.GetWordingAsync() == wording,
                "MySQL generates the exact bullet and public citation without summaries or the saved opening");
            privateLead = await comp.MoveToEpisodeAsync(privateLead.Id, privateLead.Revision, (await reportEpisodes.GetAsync(reportEpisode.Id))!);
            check(await EditorialTests.NeedsListenerTitles(sqlReports, reportEpisode.Id, "story 2 (in episode order)") &&
                (await reportTopics.GetAsync(privateLead.Id))!.FinalContent == unreviewed,
                "MySQL refuses a partial copy and retains the private material without disclosing it");
            await using (var withWording = await CloudMigration.PrepareAsync(settings.ConnectionString, root, new CloudTelegramMigration()))
            {
                check(withWording.Report.CutoverAllowed && withWording.Report.SourceRows["NewsReportWording"] == 1, "saved report wording maps to an operational workspace setting");
                var wordingTarget = await Empty(); await withWording.ImportIntoEmptyAsync(wordingTarget);
                var reports = new CloudNewsReportService(wordingTarget);
                check(await reports.GetWordingAsync() == wording, "import preserves multiline opening, blank closing and wording revision");
                check(withWording.Report.SourceRows["ReportHeadlines"] == 2 && await EditorialTests.NeedsListenerTitles(reports, reportEpisode.Id, "story 2 (in episode order)"),
                    "SQL-to-Storage migration preserves both title decisions and does not release a private title");
                var importedComposition = new CloudCompositionService(wordingTarget);
                var importedEpisode = await importedComposition.GetEpisodeAsync(reportEpisode.Id);
                var importedPrivate = importedEpisode.Topics.Single(topic => topic.Id == privateLead.Id);
                await importedComposition.MoveToFolderAsync(importedPrivate.Id, importedPrivate.Revision, SystemFolder.RawInput, importedEpisode.Episode.Revision);
                check(await reports.GenerateAsync(reportEpisode.Id) == listenerCopy, "imported listener-facing title and citation generate exactly the same bullet in Storage");
            }

            await Sql("UPDATE TelegramSubmissionReceipts SET BotId=901 WHERE MessageId=51");
            await Gap("TelegramSubmissionReceipts", "submission-receipt-origin-mismatch");
            await Sql("UPDATE TelegramSubmissionReceipts SET BotId=900,TopicId=@topic WHERE MessageId=51", ("topic", review.ToString("D")));
            await Gap("TelegramSubmissionReceipts", "submission-receipt-topic-mismatch");
            await Sql("UPDATE TelegramSubmissionReceipts SET TopicId=@topic,ReadyAttemptId=@attempt WHERE MessageId=51",
                ("topic", pendingTopic.ToString("D")), ("attempt", queuedAttempt.ToString("D")));
            await Gap("TelegramSubmissionReceipts", "submission-receipt-ready-binding-mismatch");
            await Sql("UPDATE TelegramSubmissionReceipts SET ReadyAttemptId=@attempt WHERE MessageId=51", ("attempt", pendingReady.ToString("D")));
            await Sql("UPDATE TelegramSubmissionReceipts SET ResponseChatId=72 WHERE MessageId=52");
            await Gap("TelegramSubmissionReceipts", "sent-response-binding-missing-or-conflicting");
            await Sql("UPDATE TelegramSubmissionReceipts SET ResponseChatId=71 WHERE MessageId=52");

            await Sql("UPDATE TelegramUpdates SET Outcome='clarification-retired-unknown' WHERE UpdateId=247");
            await Gap("TelegramUpdates", "unsupported-update-outcome");
            await Sql("UPDATE TelegramUpdates SET Outcome='clarification-retired' WHERE UpdateId=247");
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
    private static string CompletionKey(Guid attempt) => CloudTelegramRecords.DeliveryKey(900, attempt.ToString("D"));
    private static string AcceptedKey(long message) => CloudTelegramRecords.DeliveryKey(900, CloudTelegramRecords.AcceptedId(900, 71, message));
    private static Task<bool> Unthrottle(AzureWorkspace workspace) => workspace.MutateAsync((tx, _) =>
    {
        tx.Set("telegram-pacing:900", new CloudTelegramPacing(DateTime.UnixEpoch)); return Task.FromResult(true);
    });
    private static string Migration(int version)
    {
        var assembly = typeof(SchemaMigrator).Assembly;
        var resource = assembly.GetManifestResourceNames().Single(name => name.Contains($".{version:D3}_", StringComparison.Ordinal) && name.EndsWith(".sql", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream); return reader.ReadToEnd();
    }
    private static bool Thread(JsonElement body, long message) => body.GetProperty("chat_id").GetInt64() == 71 &&
        body.TryGetProperty("reply_parameters", out var reply) && reply.GetProperty("message_id").GetInt64() == message &&
        !reply.GetProperty("allow_sending_without_reply").GetBoolean();
    private static bool ReadyBody(JsonElement body, long message, Guid topic, string folder) => Thread(body, message) &&
        body.GetProperty("text").GetString() == $"Legacy title\nFinal location: {folder}\nOpen lead: https://console.example.test/?topic={topic:D}" &&
        body.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean() && !body.TryGetProperty("parse_mode", out _);
    private sealed record LegacyReadyReadback(Guid AttemptId);
    private sealed class OfflineTelegram : HttpMessageHandler
    {
        internal List<JsonElement> Bodies { get; } = [];
        internal int Downloads;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/sendMessage", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Bodies.Add(doc.RootElement.Clone());
                var chat = doc.RootElement.GetProperty("chat_id").GetInt64();
                return Response(JsonSerializer.Serialize(new { ok = true, result = new { message_id = 8000 + Bodies.Count, chat = new { id = chat } } }));
            }
            if (path.EndsWith("/getFile", StringComparison.Ordinal) || path.Contains("/file/", StringComparison.Ordinal))
            { Downloads++; throw new InvalidOperationException("Originals must come from migrated physical bytes."); }
            if (!path.EndsWith("/answerCallbackQuery", StringComparison.Ordinal) && !path.EndsWith("/editMessageReplyMarkup", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected Telegram operation.");
            return Response("{\"ok\":true,\"result\":true}");
        }
        private static HttpResponseMessage Response(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
