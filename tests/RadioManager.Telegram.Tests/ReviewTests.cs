using System.Text;
using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;
using RadioManager.Telegram;

internal static class ReviewTests
{
    private static JsonElement Submission(long id, string text) => JsonSerializer.SerializeToElement(new
    {
        update_id = id, message = new { message_id = id, chat = new { id = -100, type = "supergroup" }, from = new { id = 42, is_bot = false },
            caption = "/add_news@test_bot " + text, photo = new[] { new { file_id = "image", width = 24, height = 24 } } }
    });

    internal static async Task<int> Run(string mysql, string root, ControlledTelegram server, TelegramApi api)
    {
        var count = 0; long sequence = 3000;
        void Check(bool ok, string label) { if (!ok) throw new Exception(label); count++; Console.WriteLine("PASS " + label); }
        async Task Sql(string sql) { await using var c = new MySqlConnection(mysql); await c.OpenAsync(); await new MySqlCommand(sql, c).ExecuteNonQueryAsync(); }
        async Task<long> Number(string sql) { await using var c = new MySqlConnection(mysql); await c.OpenAsync(); return Convert.ToInt64(await new MySqlCommand(sql, c).ExecuteScalarAsync()); }
        var users = new Dictionary<long, string> { [42] = "editor-one", [43] = "editor-two" };
        var settings = new TelegramSettings(ControlledTelegram.Token, 123456, mysql, root, users, new Uri("https://console.example.test"));
        var topics = new TopicService(mysql, new ManagedAttachmentStore(root)); var processing = new ProcessingService(mysql);
        var composition = new CompositionService(mysql); var service = new TelegramReviewService(mysql, settings.BotId);
        var diagnostics = new List<string>();
        TelegramIntake Intake() => new(settings, api, topics, diagnostics.Add, () => users);
        var intake = Intake(); await intake.Initialize(default);
        var notification = new TelegramNotifications(settings, api, () => users, diagnostics.Add);
        string? User(long sender) => users.GetValueOrDefault(sender);
        async Task Unthrottle() => await Sql("UPDATE TelegramNotificationState SET NotBefore=NULL WHERE BotId=123456");
        TelegramInbox? owner = null;
        async Task<(Topic Topic, TelegramReviewAction Action)> Create(bool accept = true, bool send = true)
        {
            var n = ++sequence;
            var created = (await intake.Handle(Submission(n, "Original Review material " + n), default)).Topic!.Value;
            for (var i = 0; i < 10 && TelegramTestMessages.Thread(server, -100, n).Length == 0; i++)
            {
                await Unthrottle(); await notification.Drain(await owner!.OwnerId(default), default);
            }
            Check(TelegramTestMessages.Thread(server, -100, n) is [var receipt] && TelegramTestMessages.IsReceipt(receipt),
                "Review fixture first receives its acceptance on the original media message: " + n);
            var attempt = (await processing.TryClaimAsync(created, TimeSpan.FromMinutes(2)))!;
            var topic = await processing.PublishAsync(attempt, new("Final article with [source](https://source.test)", "Prepared Review title", PreparationDisposition.Review));
            if (send) { await Unthrottle(); await notification.Drain(await owner!.OwnerId(default), default); }
            await using var c = new MySqlConnection(mysql); await c.OpenAsync();
            await using var cmd = new MySqlCommand("SELECT r.CallbackToken,d.ResponseMessageId FROM TelegramReviewContexts r LEFT JOIN TelegramCompletionDelivery d ON d.AttemptId=r.AttemptId WHERE r.AttemptId=@id", c);
            cmd.Parameters.AddWithValue("id", attempt.AttemptId.ToString());
            await using var reader = await cmd.ExecuteReaderAsync(); await reader.ReadAsync();
            return (topic, new(settings.BotId, "q-" + n, 42, settings.BotId, -100, reader.IsDBNull(1) ? 999999 : reader.GetInt64(1), reader.GetString(0), accept));
        }
        JsonElement Callback(TelegramReviewAction action, long? updateId = null, string? data = null, object? message = null) => JsonSerializer.SerializeToElement(new
        {
            update_id = updateId ?? ++sequence,
            callback_query = new
            {
                id = action.QueryId, from = new { id = action.SenderId, is_bot = false, first_name = "Untrusted", username = "anything" },
                data = data ?? "rv:" + action.Token + (action.Accept ? ":a" : ":r"),
                message = message ?? new { message_id = action.MessageId, chat = new { id = action.ChatId, type = "supergroup" },
                    from = new { id = action.MessageBotId, is_bot = true }, text = "FAKE: topic and revision claims have no authority" }
            }
        });
        async Task Preserve(Topic before, SystemFolder folder, long increments = 1)
        {
            var after = (await topics.GetAsync(before.Id))!;
            Check(after.Location.Folder == folder && after.Revision == before.Revision + increments && after.OriginalContent == before.OriginalContent &&
                after.Title == before.Title && after.FinalContent == before.FinalContent && after.Source == before.Source && after.SourceUniqueId == before.SourceUniqueId &&
                after.Attachments.SequenceEqual(before.Attachments), "Review decision preserves fields, identity and attachment metadata with one revision");
            using var bytes = await topics.OpenAttachmentAsync(after.Id, after.Attachments[0].Id); using var text = new StreamReader(bytes);
            Check(await text.ReadToEndAsync() == "original-image" && await Number($"SELECT COUNT(*) FROM TopicLocations WHERE TopicId='{after.Id}'") == 1,
                "Review decision retains physical original and exactly one location");
        }
        owner = new(mysql, settings.BotId); await owner.Open(default);
        try
        {
            var first = await Create();
            var report = server.Sent.Single(s => s.TryGetProperty("reply_markup", out var markup) && markup.ValueKind == JsonValueKind.Object &&
                markup.GetProperty("inline_keyboard")[0][0].GetProperty("callback_data").GetString() == "rv:" + first.Action.Token + ":a");
            var buttons = report.GetProperty("reply_markup").GetProperty("inline_keyboard").EnumerateArray().SelectMany(r => r.EnumerateArray()).ToArray();
            Check(buttons.Select(b => b.GetProperty("text").GetString()).SequenceEqual(new[] { "Accept news", "Reject as duplicate" }) &&
                buttons.Select(b => b.GetProperty("callback_data").GetString()).SequenceEqual(new[] { "rv:" + first.Action.Token + ":a", "rv:" + first.Action.Token + ":r" }) &&
                buttons.All(b => Encoding.UTF8.GetByteCount(b.GetProperty("callback_data").GetString()!) <= 64), "Review report has exactly the two approved controls within Telegram data bounds");
            Check(server.Sent.Where(s => !s.GetProperty("text").GetString()!.Split('\n').Contains("Final location: Review")).All(s => !s.TryGetProperty("reply_markup", out _)),
                "non-Review completion reports have no controls");
            var sendsBeforeReviewAction = server.SendCalls;
            var accepted = await intake.Handle(Callback(first.Action), default);
            Check(accepted.Outcome == "review-accepted", "actual callback path accepts Review news through shared backend");
            await Preserve(first.Topic, SystemFolder.Inbox);
            await Unthrottle(); await notification.Drain(await owner.OwnerId(default), default);
            Check(server.SendCalls == sendsBeforeReviewAction && TelegramTestMessages.Thread(server, -100, 3001).Length == 2,
                "accepting Review changes the live folder but sends no third chat message");
            var second = await Create(false); var rejected = await intake.Handle(Callback(second.Action), default);
            Check(rejected.Outcome == "review-rejected", "actual callback path rejects Review duplicate through shared backend");
            await Preserve(second.Topic, SystemFolder.Duplicates);
            Check(server.Answers.Any(a => a.GetProperty("text").GetString() == "Moved to Inbox.") && server.Answers.Any(a => a.GetProperty("text").GetString() == "Moved to Duplicates.") &&
                server.Answers.All(a => a.GetProperty("show_alert").GetBoolean() && a.GetProperty("cache_time").GetInt32() == 0) &&
                server.MarkupEdits.All(e => e.GetProperty("reply_markup").GetProperty("inline_keyboard").GetArrayLength() == 0), "English callback alerts and control removal confirm only accepted mutations");
            Check((await intake.Handle(Callback(first.Action), default)).Outcome == "review-already-handled" &&
                (await intake.Handle(Callback(first.Action with { QueryId = "new-conflict", Accept = false }), default)).Outcome == "review-stale" &&
                (await topics.GetAsync(first.Topic.Id))!.Revision == first.Topic.Revision + 1, "repeat callback and later conflicting decision never move twice");
            Check((await intake.Handle(Callback(first.Action with { Accept = false }), default)).Outcome == "review-invalid", "same callback identity with forged action is rejected");
            var concurrent = await Create();
            var results = await Task.WhenAll(service.DecideAsync(concurrent.Action, User), service.DecideAsync(concurrent.Action with { QueryId = "concurrent-reject", Accept = false }, User));
            Check(results.Count(r => r.Outcome is "accepted" or "rejected") == 1 && results.Count(r => r.Outcome == "stale") == 1 &&
                (await topics.GetAsync(concurrent.Topic.Id))!.Revision == concurrent.Topic.Revision + 1, "conflicting concurrent callbacks commit exactly one disposition");
            var repeated = await Create();
            results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => service.DecideAsync(repeated.Action, User)));
            Check(results.Count(r => r.Outcome == "accepted") == 1 && results.Count(r => r.Outcome == "already-handled") == 7, "concurrent identical callback receipts are atomic");
            var protectedTopic = await Create();
            foreach (var forged in new[]
            {
                protectedTopic.Action with { SenderId = 999, QueryId = "unknown-sender" },
                protectedTopic.Action with { MessageBotId = 999, QueryId = "wrong-bot" },
                protectedTopic.Action with { ChatId = 999, QueryId = "wrong-chat" },
                protectedTopic.Action with { MessageId = 999, QueryId = "wrong-message" },
                protectedTopic.Action with { Token = new string('0', 32), QueryId = "unknown-token" },
                protectedTopic.Action with { Token = first.Action.Token, QueryId = "other-topic-token" }
            })
                Check((await intake.Handle(Callback(forged), default)).Outcome is "review-invalid" or "review-unauthorized" &&
                    (await topics.GetAsync(protectedTopic.Topic.Id))!.Revision == protectedTopic.Topic.Revision, "forged or unauthorized callback context cannot mutate");
            foreach (var data in new[] { "", "Inbox", "rv:" + protectedTopic.Action.Token + ":x", "rv:" + new string('z', 32) + ":a", "rv:" + protectedTopic.Action.Token + ":a:extra" })
                Check((await intake.Handle(Callback(protectedTopic.Action with { QueryId = "malformed-" + ++sequence }, data: data), default)).Outcome == "review-invalid", "malformed callback payload rejected with explicit feedback");
            foreach (var bad in new[] { "null", "[]", "42", "{\"id\":\"bad-shape\",\"data\":\"rv:" + protectedTopic.Action.Token + ":a\",\"from\":{\"id\":42,\"is_bot\":false},\"message\":null}" })
                Check((await intake.Handle(JsonSerializer.SerializeToElement(new { callback_query = JsonDocument.Parse(bad).RootElement }), default)).Outcome == "review-invalid", "malformed callback shape terminates without retries or mutation");
            users.Remove(42);
            Check((await intake.Handle(Callback(protectedTopic.Action), default)).Outcome == "review-unauthorized" &&
                (await topics.GetAsync(protectedTopic.Topic.Id))!.Revision == protectedTopic.Topic.Revision, "revoked actual sender fails current authorization independent of Source and Google");
            users[42] = "editor-one";
            Check((await intake.Handle(Callback(protectedTopic.Action), default)).Outcome == "review-invalid" &&
                (await topics.GetAsync(protectedTopic.Topic.Id))!.Revision == protectedTopic.Topic.Revision, "re-approved sender cannot reactivate an earlier denied callback");
            Check((await intake.Handle(Callback(protectedTopic.Action with { QueryId = "other-approved", SenderId = 43 }), default)).Outcome == "review-accepted", "another currently approved team member can resolve Review");
            users[43] = "remapped-editor";
            Check((await intake.Handle(Callback(protectedTopic.Action with { QueryId = "other-approved", SenderId = 43 }), default)).Outcome == "review-invalid", "remapped identity cannot replay prior internal user's accepted receipt");
            const string webEditor = "review-editor@example.test";
            var editorAccess = new SqlTeamAccessStore(mysql, new([webEditor], users));
            var readerAccess = new SqlTeamAccessStore(mysql, new([], users));
            var liveIntake = new TelegramIntake(settings, api, topics, diagnostics.Add, teamAccess: readerAccess);
            await liveIntake.Initialize(default);
            var dynamicReview = await Create();
            var newcomer = dynamicReview.Action with { SenderId = 44, QueryId = "newly-granted" };
            await editorAccess.ChangeAsync(webEditor, "telegram", "44", "new-editor", grant: true);
            Check((await liveIntake.Handle(Callback(newcomer), default)).Outcome == "review-accepted",
                "an already initialized local intake honors a persisted grant through its Review callback");
            var revocationRace = await Create();
            var feedbackBefore = server.Answers.Count;
            var markupBefore = server.MarkupEdits.Count;
            await using (var blocker = new MySqlConnection(mysql))
            {
                await blocker.OpenAsync(); await using var transaction = await blocker.BeginTransactionAsync();
                await using (var gate = new MySqlCommand("SELECT Generation FROM CurrentEpisode WHERE Singleton=1 FOR UPDATE", blocker, transaction))
                    await gate.ExecuteScalarAsync();
                var waiting = liveIntake.Handle(Callback(revocationRace.Action), default);
                await editorAccess.ChangeAsync(webEditor, "telegram", "42", null, grant: false);
                await transaction.CommitAsync();
                Check((await waiting).Outcome == "review-unauthorized" && (await topics.GetAsync(revocationRace.Topic.Id))!.Revision == revocationRace.Topic.Revision &&
                    server.Answers.Count == feedbackBefore && server.MarkupEdits.Count == markupBefore,
                    "persisted revocation while a local Review callback waits for the writer gate prevents mutation and feedback");
            }
            var revokedReport = await Create(send: false);
            var reportsBefore = server.SendCalls;
            await Unthrottle();
            await new TelegramNotifications(settings, api, new TelegramAccess(readerAccess), diagnostics.Add).Drain(await owner!.OwnerId(default), default);
            Check(server.SendCalls == reportsBefore && await Number($"SELECT COUNT(*) FROM TelegramCompletionDelivery d JOIN TelegramReviewContexts r ON r.AttemptId=d.AttemptId WHERE r.CallbackToken='{revokedReport.Action.Token}' AND d.State='Unauthorized'") == 1,
                "local completion outbox denies a revoked configured sender without contacting Telegram");
            await editorAccess.ChangeAsync(webEditor, "telegram", "42", "editor-one", grant: true);
            await editorAccess.ChangeAsync(webEditor, "telegram", "44", null, grant: false);
            var staleEdit = await Create();
            await topics.SaveAsync(staleEdit.Topic.Id, new(staleEdit.Topic.Revision, staleEdit.Topic.OriginalContent, "Human edited", staleEdit.Topic.FinalContent));
            Check((await intake.Handle(Callback(staleEdit.Action), default)).Outcome == "review-stale" && (await topics.GetAsync(staleEdit.Topic.Id))!.Location.Folder == SystemFolder.Review,
                "Web save leaves Review disposition and invalidates old report without AI");
            var staleMove = await Create();
            var moved = await composition.MoveToFolderAsync(staleMove.Topic.Id, staleMove.Topic.Revision, SystemFolder.Inbox);
            await composition.MoveToFolderAsync(moved.Id, moved.Revision, SystemFolder.Review);
            Check((await intake.Handle(Callback(staleMove.Action), default)).Outcome == "review-stale", "move away and back cannot revive an old Review report");
            var newer = await Create();
            await processing.RegenerateAsync(newer.Topic.Id, newer.Topic.Revision);
            var newAttempt = (await processing.TryClaimAsync(newer.Topic.Id, TimeSpan.FromMinutes(2)))!;
            await processing.PublishAsync(newAttempt, new("Newly prepared article", null, PreparationDisposition.Review));
            Check((await intake.Handle(Callback(newer.Action), default)).Outcome == "review-stale", "new processing cycle ending in Review fences prior report");
            var raceEdit = await Create();
            async Task<bool> EditRace()
            {
                try { await topics.SaveAsync(raceEdit.Topic.Id, new(raceEdit.Topic.Revision, raceEdit.Topic.OriginalContent, "Concurrent edit", raceEdit.Topic.FinalContent)); return true; }
                catch (EditorialConflictException) { return false; }
            }
            var editTask = EditRace(); var callbackTask = service.DecideAsync(raceEdit.Action, User);
            await Task.WhenAll(editTask, callbackTask);
            Check((editTask.Result && callbackTask.Result.Outcome == "stale") || (!editTask.Result && callbackTask.Result.Outcome == "accepted"), "concurrent Web edit and callback share optimistic revision fencing");
            var raceMove = await Create();
            async Task<bool> MoveRace()
            {
                try { await composition.MoveToFolderAsync(raceMove.Topic.Id, raceMove.Topic.Revision, SystemFolder.Duplicates); return true; }
                catch (EditorialConflictException) { return false; }
            }
            var moveTask = MoveRace(); callbackTask = service.DecideAsync(raceMove.Action, User); await Task.WhenAll(moveTask, callbackTask);
            Check((moveTask.Result && callbackTask.Result.Outcome == "stale") || (!moveTask.Result && callbackTask.Result.Outcome == "accepted"), "concurrent Web move and callback cannot silently override each other");
            var raceCycle = await Create();
            async Task<bool> CycleRace()
            {
                try { await processing.RegenerateAsync(raceCycle.Topic.Id, raceCycle.Topic.Revision); return true; }
                catch (EditorialConflictException) { return false; }
            }
            var cycleTask = CycleRace(); callbackTask = service.DecideAsync(raceCycle.Action, User); await Task.WhenAll(cycleTask, callbackTask);
            Check((cycleTask.Result && callbackTask.Result.Outcome == "stale") || (!cycleTask.Result && callbackTask.Result.Outcome == "accepted"), "new processing entry races with callback through authoritative current revision");
            var atomic = await Create();
            await Sql("CREATE TRIGGER reject_review_receipt BEFORE INSERT ON TelegramReviewActions FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic receipt failure'");
            try { await intake.Handle(Callback(atomic.Action), default); throw new Exception("receipt failure ignored"); } catch (MySqlException) { }
            Check((await topics.GetAsync(atomic.Topic.Id))!.Revision == atomic.Topic.Revision, "receipt failure atomically rolls back editorial decision");
            await Sql("DROP TRIGGER reject_review_receipt");
            Check((await intake.Handle(Callback(atomic.Action), default)).Outcome == "review-accepted", "failed receipt transaction safely retries original action");
            var loss = await Create(); server.AnswerModes.Enqueue("lost"); server.EditModes.Enqueue("rejected");
            var lossUpdate = Callback(loss.Action);
            await owner.Persist(JsonSerializer.SerializeToElement(new[] { lossUpdate }), default); await intake.Drain(owner, default);
            Check((await topics.GetAsync(loss.Topic.Id))!.Location.Folder == SystemFolder.Inbox && diagnostics.Contains("callback-response-failed") && diagnostics.Contains("callback-controls-failed") &&
                await Number($"SELECT COUNT(*) FROM TelegramUpdates WHERE UpdateId={lossUpdate.GetProperty("update_id").GetInt64()} AND Outcome='review-accepted'") == 1,
                "lost acknowledgment and failed control removal leave accepted mutation and completed update independent");
            Check((await intake.Handle(lossUpdate, default)).Outcome == "review-already-handled" && (await topics.GetAsync(loss.Topic.Id))!.Revision == loss.Topic.Revision + 1,
                "acknowledgment loss never replays a successful editorial mutation");
            var restart = await Create(); var restartUpdate = Callback(restart.Action); var restartId = restartUpdate.GetProperty("update_id").GetInt64();
            await owner.Persist(JsonSerializer.SerializeToElement(new[] { restartUpdate }), default);
            await Sql("CREATE TRIGGER reject_callback_finish BEFORE UPDATE ON TelegramUpdates FOR EACH ROW BEGIN IF NEW.Outcome LIKE 'review-%' THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic bookkeeping failure'; END IF; END");
            await intake.Drain(owner, default);
            Check((await topics.GetAsync(restart.Topic.Id))!.Location.Folder == SystemFolder.Inbox && await Number($"SELECT COUNT(*) FROM TelegramUpdates WHERE UpdateId={restartId} AND Outcome IS NULL") == 1,
                "editorial commit survives failure before durable inbox bookkeeping");
            await Sql("DROP TRIGGER reject_callback_finish; UPDATE TelegramUpdates SET RetryAt=NULL WHERE Outcome IS NULL");
            await owner.DisposeAsync(); owner = new(mysql, settings.BotId); await owner.Open(default);
            intake = Intake(); await intake.Initialize(default); await intake.Drain(owner, default);
            Check((await topics.GetAsync(restart.Topic.Id))!.Revision == restart.Topic.Revision + 1 && await Number($"SELECT COUNT(*) FROM TelegramUpdates WHERE UpdateId={restartId} AND Outcome='review-already-handled'") == 1,
                "fresh poller restart after editorial commit safely finishes retained callback via atomic receipt");
            await owner.Persist(JsonSerializer.SerializeToElement(new[] { restartUpdate }), default); await intake.Drain(owner, default);
            Check((await topics.GetAsync(restart.Topic.Id))!.Revision == restart.Topic.Revision + 1, "replayed durable Telegram update remains single editorial decision");
            var uncertain = await Create(send: false); server.SendModes.Enqueue("uncertain"); await Unthrottle(); var before = server.SendCalls;
            await notification.Drain(await owner.OwnerId(default), default);
            Check((await intake.Handle(Callback(uncertain.Action with { MessageId = server.SendCalls }), default)).Outcome == "review-invalid", "uncertain report with no confirmed message binding cannot authorize a decision");
            var after = server.SendCalls; await Unthrottle(); await notification.Drain(await owner.OwnerId(default), default);
            Check(after > before && server.SendCalls == after && (await topics.GetAsync(uncertain.Topic.Id))!.Revision == uncertain.Topic.Revision, "uncertain Review report is never blindly replayed or relocated");
            Check(diagnostics.All(d => d is "callback-response-failed" or "callback-controls-failed" or "submission-retry"), "callback diagnostics remain closed and secret safe");
        }
        finally { if (owner is not null) await owner.DisposeAsync(); }
        // Exercise the production poll path requesting callbacks and using its existing persisted checkpoint.
        var polledTopic = (await intake.Handle(Submission(99999, "Polled Review"), default)).Topic!.Value;
        var polledAttempt = (await processing.TryClaimAsync(polledTopic, TimeSpan.FromMinutes(2)))!;
        await processing.PublishAsync(polledAttempt, new("Polled article", null, PreparationDisposition.Review));
        await Unthrottle();
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        {
            var running = intake.Run(stop.Token);
            async Task Wait(Func<Task<bool>> predicate) { while (!await predicate()) await Task.Delay(30, stop.Token); }
            await Wait(async () => await Number($"SELECT COUNT(*) FROM TelegramCompletionDelivery WHERE AttemptId='{polledAttempt.AttemptId}' AND State='Sent'") == 1);
            await using var c = new MySqlConnection(mysql); await c.OpenAsync();
            await using var cmd = new MySqlCommand($"SELECT r.CallbackToken,d.ResponseMessageId FROM TelegramReviewContexts r JOIN TelegramCompletionDelivery d ON d.AttemptId=r.AttemptId WHERE r.AttemptId='{polledAttempt.AttemptId}'", c);
            string token; long reportId;
            await using (var r = await cmd.ExecuteReaderAsync()) { await r.ReadAsync(); token = r.GetString(0); reportId = r.GetInt64(1); }
            var action = new TelegramReviewAction(settings.BotId, "production-poll-callback", 42, settings.BotId, -100, reportId, token, false);
            var update = Callback(action, 100000); server.PollBatches.Enqueue(JsonSerializer.SerializeToElement(new[] { update }));
            await Wait(async () => (await topics.GetAsync(polledTopic))!.Location.Folder == SystemFolder.Duplicates);
            await Wait(async () => await Number("SELECT COUNT(*) FROM TelegramUpdates WHERE UpdateId=100000 AND Outcome='review-rejected'") == 1);
            Check(server.PollRequests.Any(p => p.GetProperty("allowed_updates").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "message", "callback_query" })) &&
                await Number("SELECT NextOffset FROM TelegramPollState WHERE BotId=123456") == 100001, "production host polls callbacks through existing durable inbox and atomic checkpoint");
            stop.Cancel(); try { await running; } catch (OperationCanceledException) { }
        }
        return count;
    }
}
