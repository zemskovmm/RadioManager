using System.Net;
using System.Text;
using System.Text.Json;
using RadioManager.Backend;
using RadioManager.Storage;
using RadioManager.Telegram;

public static class CloudTelegramTests
{
    public static async Task RunAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        var users = new Dictionary<long, string> { [71] = "editor" };
        const string webEditor = "cloud-editor@example.test";
        var teamEditor = new CloudTeamAccessStore(workspace, new([webEditor], users));
        var teamReader = new CloudTeamAccessStore(workspace, new([], users));
        using var telegram = new TelegramHttp(); using var telegramClient = new HttpClient(telegram);
        using var model = new ModelHttp(); using var modelClient = new HttpClient(model);
        var options = new CloudTelegramOptions(900, "radio_test", "synthetic", () => users);
        using var runtime = new CloudTelegramRuntime(workspace, new CloudTopicService(workspace), new Answers(), options,
            new(new Uri("https://model.invalid/v1/"), "synthetic", "controlled"), telegramTransport: telegramClient,
            classifierTransport: modelClient, queryTransport: modelClient, teamAccess: teamReader);
        var admission = new CloudTelegramUpdateStore(workspace, 900, "radio_test", teamReader);
        async Task Accept(long update, long message, string text, string kind = "private", object? photo = null, long sender = 71)
            => await admission.AcceptAsync(900, update, JsonSerializer.Serialize(new { update_id = update, message = new { message_id = message,
                from = new { id = sender, is_bot = false, first_name = "Editor" }, chat = new { id = 71, type = kind }, text, photo } }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }), default);
        async Task Drain()
        {
            await runtime.DrainAsync();
            for (var i = 0; i < 8 && (await (await workspace.ReadAsync()).ListAsync<CloudTelegramDelivery>("telegram-send:900:")).Any(d => d.State == "Pending"); i++)
            { await Task.Delay(1200); await runtime.DrainAsync(); }
        }
        await Accept(1, 1, "/add_news silent", "supergroup");
        await Drain();
        check(model.Calls == 0 && telegram.Sends == 0 && !(await workspace.ReadAsync()).Keys("telegram-update:").Any(), "untagged group is silent before durable wake, media or model work");
        await Accept(2, 2, "/add_news First lead"); await Drain();
        await Accept(2, 2, "/add_news altered delivery"); await Accept(3, 2, "/add_news First lead"); await Drain();
        var topics = await (await workspace.ReadAsync()).ListAsync<CloudTopicRecord>("topic:");
        check(topics.Count == 1 && topics[0].OriginalContent == "/add_news First lead" && topics[0].SourceUniqueId == "telegram:71:2", "explicit news and duplicate updates preserve original with one topic and no classifier");
        check(model.Calls == 0, "explicit submission bypasses intention inference");
        check(!(await workspace.ReadAsync()).Keys("signal:telegram:").Any(), "completed explicit intake retires all Telegram wakes without deleting accepted history");
        model.Route = "query";
        await Accept(4, 4, "How many Inbox topics?"); await Drain();
        check((await (await workspace.ReadAsync()).ListAsync<CloudTopicRecord>("topic:")).Count == 1 && telegram.Texts.Contains("Inbox contains 0 prepared topics."), "query uses closed interpreted request and durable answer without a topic");
        model.Route = "ambiguous";
        await Accept(5, 5, "Perhaps this?"); await Drain();
        var clarification = (await (await workspace.ReadAsync()).ListAsync<CloudTelegramDelivery>("telegram-send:900:")).Single(d => d.Kind == "clarification");
        check(clarification.State == "Sent", "ambiguity records one confirmed clarification");
        var before = telegram.Sends; await Drain(); check(telegram.Sends == before, "clarification is not resent on drain replay");
        async Task Callback(long update, string query, string data, long report)
            => await runtime.AcceptAsync(900, update, JsonSerializer.Serialize(new { update_id = update, callback_query = new { id = query, data,
                from = new { id = 71, is_bot = false }, message = new { message_id = report, from = new { id = 900, is_bot = true }, chat = new { id = 71 } } } }), default);
        var clarificationSourceKey = "telegram-source:900:71:5";
        var clarificationSource = (await (await workspace.ReadAsync()).GetAsync<CloudTelegramSource>(clarificationSourceKey))!;
        await workspace.MutateAsync(async (tx, ct) =>
        {
            tx.Set(clarificationSourceKey, clarificationSource with { State = "Working", Owner = "concurrent-clarification-owner", LeaseUntilUtc = tx.UtcNow.AddMinutes(5) });
            await Task.CompletedTask; return true;
        });
        await Callback(50, "busy-clarify", "cl:" + clarification.Token + ":a", clarification.ResponseMessageId!.Value); await Drain();
        var busySource = (await (await workspace.ReadAsync()).GetAsync<CloudTelegramSource>(clarificationSourceKey))!;
        check(busySource is { State: "Working", Owner: "concurrent-clarification-owner", Decision: null } &&
            (await (await workspace.ReadAsync()).GetAsync<CloudTelegramUpdate>("telegram-update:900:" + 50L.ToString("D20")))?.Outcome is null,
            "clarification callback cannot rewrite an active source owner and remains durably retryable");
        await workspace.MutateAsync(async (tx, ct) =>
        {
            tx.Set(clarificationSourceKey, clarificationSource);
            var key = "telegram-update:900:" + 50L.ToString("D20");
            var row = (await tx.GetAsync<CloudTelegramUpdate>(key, ct))!;
            tx.Set(key, row with { RetryAtUtc = tx.UtcNow.AddMinutes(-5) }); return true;
        });
        await Callback(6, "clarify", "cl:" + clarification.Token + ":a", clarification.ResponseMessageId!.Value); await Drain();
        await Callback(7, "clarify", "cl:" + clarification.Token + ":a", clarification.ResponseMessageId.Value); await Drain();
        check((await (await workspace.ReadAsync()).ListAsync<CloudTopicRecord>("topic:")).Count == 2, "confirmed clarification and callback replay create exactly one independent topic");
        var subject = topics[0]; var attempt = Guid.NewGuid(); var reviewToken = Guid.NewGuid().ToString("N");
        await workspace.MutateAsync(async (tx, ct) =>
        {
            tx.Set(CloudRecords.LocationKey(subject.Id), new CloudLocationRecord(subject.Id, SystemFolder.Review, null, null));
            tx.Set(CloudRecords.CompletionKey(attempt), new CloudCompletionRecord(attempt, subject.Id, subject.SourceUniqueId, "Published title", SystemFolder.Review, tx.UtcNow, reviewToken, subject.Revision));
            await Task.CompletedTask; return true;
        });
        await Drain();
        var report = (await (await workspace.ReadAsync()).GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(900, attempt.ToString("D"))))!;
        check(report.State == "Sent" && report.Text == "Published title\nFinal location: Review", "completion publishes immutable title and folder with confirmed report identity");
        await Callback(8, "review", "rv:" + reviewToken + ":a", report.ResponseMessageId!.Value); await Drain();
        await Callback(9, "review", "rv:" + reviewToken + ":a", report.ResponseMessageId.Value); await Drain();
        var topic = await new CloudTopicService(workspace).GetAsync(subject.Id);
        check(topic is { Revision: 2, Location.Folder: SystemFolder.Inbox }, "Review action and replay receipt atomically move exactly once");
        await Callback(10, "review-stale", "rv:" + reviewToken + ":r", report.ResponseMessageId.Value); await Drain();
        check((await new CloudTopicService(workspace).GetAsync(subject.Id))?.Location.Folder == SystemFolder.Inbox, "stale Review cannot reverse a completed editorial move");
        telegram.Unknown = true; model.Route = "ambiguous";
        await Accept(11, 11, "Another ambiguity"); await Drain();
        var unknown = (await (await workspace.ReadAsync()).ListAsync<CloudTelegramDelivery>("telegram-send:900:")).Single(d => d.Kind == "clarification" && d.Token != clarification.Token);
        before = telegram.Sends; await Drain();
        check(unknown.State == "Uncertain" && telegram.Sends == before, "unknown remote send acceptance is quarantined and never automatically resent");
        await workspace.MutateAsync(async (tx, ct) =>
        {
            tx.Set(CloudTelegramRecords.DeliveryKey(900, "active"), new CloudTelegramDelivery("active", 900, "query", 71, 71, "editor", "active", null, tx.UtcNow)
                { State = "Sending", Owner = "other-active", LeaseUntilUtc = tx.UtcNow.AddMinutes(5) });
            tx.Set(CloudTelegramRecords.DeliveryKey(900, "expired"), new CloudTelegramDelivery("expired", 900, "query", 71, 71, "editor", "expired", null, tx.UtcNow)
                { State = "Sending", Owner = "other-expired", LeaseUntilUtc = tx.UtcNow.AddMinutes(-5) });
            await Task.CompletedTask; return true;
        });
        await runtime.ReconcileAsync();
        var snapshot = await workspace.ReadAsync();
        check((await snapshot.GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(900, "active")))?.State == "Sending" &&
            (await snapshot.GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(900, "expired")))?.State == "Uncertain", "reconciliation fences only expired send owners, never another active sender");
        telegram.Unknown = false;
        await Accept(12, 12, "/add_news image", photo: new[] { new { file_id = "photo", width = 1, height = 1, file_size = 3 } }); await Drain();
        var image = (await (await workspace.ReadAsync()).ListAsync<CloudTopicRecord>("topic:")).Single(t => t.SourceUniqueId == "telegram:71:12");
        await using var bytes = await workspace.OpenAttachmentAsync(image.Attachments.Single().Id);
        using var copied = new MemoryStream(); await bytes.CopyToAsync(copied);
        check(copied.ToArray().SequenceEqual(new byte[] { 1, 2, 3 }), "staged Telegram physical originals survive topic publication in Blob storage");
        model.Route = "news"; var modelBefore = model.Calls;
        await Accept(13, 13, "Bridge opens tomorrow"); await Drain();
        check((await (await workspace.ReadAsync()).ListAsync<CloudTopicRecord>("topic:")).Any(t => t.SourceUniqueId == "telegram:71:13") && model.Calls == modelBefore + 1,
            "informal headline-like implicit news uses actual classifier and persists one lead");
        modelBefore = model.Calls;
        await Accept(14, 14, "/add_news@radio_test Group lead", "supergroup"); await Drain();
        check((await (await workspace.ReadAsync()).ListAsync<CloudTopicRecord>("topic:")).Any(t => t.SourceUniqueId == "telegram:71:14") && model.Calls == modelBefore,
            "own addressed group command is eligible and bypasses classifier");
        await Accept(15, 15, "@other_bot no", "supergroup"); await Accept(16, 16, "/add_news@radio_test_suffix no", "group"); await Drain();
        check(!(await workspace.ReadAsync()).Keys("telegram-update:900:").Any(k => k.EndsWith("00000000000000000015") || k.EndsWith("00000000000000000016")), "other bot tags and username prefixes never create paid work");
        // A confirmed Telegram rejection may retry, but the closed request and answer remain snapshots.
        model.Route = "query"; telegram.RejectOnce = 429;
        await Accept(17, 17, "Count Inbox"); await runtime.DrainAsync();
        var queryRow = (await (await workspace.ReadAsync()).ListAsync<CloudTelegramSource>("telegram-source:900:")).Single(s => s.MessageId == 17);
        var pendingQuery = (await (await workspace.ReadAsync()).GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(900, "query~" + CloudTelegramRecords.Hash(queryRow.Key))))!;
        modelBefore = model.Calls; var answerBefore = queryRow.Answer;
        await Drain();
        queryRow = (await (await workspace.ReadAsync()).ListAsync<CloudTelegramSource>("telegram-source:900:")).Single(s => s.MessageId == 17);
        var retryQuery = (await (await workspace.ReadAsync()).GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(900, pendingQuery.Id)))!;
        check(retryQuery.State == "Sent" && model.Calls == modelBefore && queryRow.Answer == answerBefore, "confirmed throttle retries only durable query delivery, not interpretation or answer snapshot");
        telegram.RejectOnce = 403;
        await Accept(18, 18, "Count Inbox again"); await Drain();
        var terminal = (await (await workspace.ReadAsync()).ListAsync<CloudTelegramDelivery>("telegram-send:900:")).Single(d => d.Kind == "query" && d.State == "Rejected");
        before = telegram.Sends; await Drain();
        check(terminal.Diagnostic == "telegram-rejected" && telegram.Sends == before, "terminal confirmed rejection is never retried");
        await workspace.MutateAsync(async (tx, ct) =>
        {
            tx.Set(CloudTelegramRecords.DeliveryKey(900, "revoked"), new CloudTelegramDelivery("revoked", 900, "query", 71, 71, "editor", "denied", null, tx.UtcNow));
            await Task.CompletedTask; return true;
        });
        await Accept(53, 53, "Queued before revocation");
        await teamEditor.ChangeAsync(webEditor, "telegram", "71", null, grant: false);
        before = telegram.Sends; modelBefore = model.Calls;
        await Accept(54, 54, "/add_news revoked sender");
        await Drain();
        var revokedSnapshot = await workspace.ReadAsync();
        check((await revokedSnapshot.GetAsync<CloudTelegramUpdate>("telegram-update:900:" + 53L.ToString("D20")))?.Outcome == "unauthorized-or-unsupported" &&
            await revokedSnapshot.GetAsync<CloudTelegramUpdate>("telegram-update:900:" + 54L.ToString("D20")) is null && model.Calls == modelBefore,
            "persisted revocation silently blocks admission and terminalizes accepted work before inference");
        await teamEditor.ChangeAsync(webEditor, "telegram", "71", "editor", grant: true); await Drain();
        check((await (await workspace.ReadAsync()).GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(900, "revoked")))?.State == "Denied" && telegram.Sends == before,
            "revoked sender cannot receive pending output and later reapproval cannot replay denied output");
        // Simulate an interrupted provider process using its exact durable Started marker and an expired source owner.
        model.Route = "news"; await Accept(19, 19, "Possible interrupted lead");
        var accepted = (await (await workspace.ReadAsync()).ListAsync<CloudTelegramUpdate>("telegram-update:900:")).Single(u => u.UpdateId == 19);
        await workspace.MutateAsync(async (tx, ct) =>
        {
            tx.Set("telegram-source:900:71:19", new CloudTelegramSource("telegram-source:900:71:19", 900, 71, 19, 71, "editor", accepted.Payload, CloudTelegramRecords.Hash(accepted.Payload), Guid.NewGuid().ToString("N"), tx.UtcNow)
                { State = "Working", Owner = "interrupted", LeaseUntilUtc = tx.UtcNow.AddMinutes(-5), ModelWorkStarted = "classifier" });
            await Task.CompletedTask; return true;
        });
        modelBefore = model.Calls; await Drain();
        check(model.Calls == modelBefore && !(await (await workspace.ReadAsync()).ListAsync<CloudTopicRecord>("topic:")).Any(t => t.SourceUniqueId == "telegram:71:19"),
            "expired inference owner with uncertain provider completion is clarified without rerunning inference");
        // A late successful send response belongs to the old owner, not to a reconciled uncertain delivery.
        model.Route = "ambiguous"; telegram.BlockNext = true;
        await Accept(20, 20, "Late remote response"); await Task.Delay(2500);
        var running = runtime.DrainAsync(); await telegram.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var inFlight = (await (await workspace.ReadAsync()).ListAsync<CloudTelegramDelivery>("telegram-send:900:")).Single(d => d.State == "Sending" && d.Owner != "other-active");
        await workspace.MutateAsync(async (tx, ct) => { tx.Set(CloudTelegramRecords.DeliveryKey(900, inFlight.Id), inFlight with { LeaseUntilUtc = tx.UtcNow.AddMinutes(-5) }); await Task.CompletedTask; return true; });
        await runtime.ReconcileAsync(); telegram.Release.TrySetResult();
        try { await running; check(false, "expired old sender result must be rejected"); } catch (WorkspaceLeaseExpiredException) { }
        check((await (await workspace.ReadAsync()).GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(900, inFlight.Id)))?.State == "Uncertain",
            "late old-owner successful HTTP result cannot overwrite quarantined delivery");
        using var imageHandler = new ImageHttp(); using var imageTransport = new HttpClient(imageHandler);
        using var bitmap = new SkiaSharp.SKBitmap(24, 24); bitmap.Erase(SkiaSharp.SKColors.White);
        using var pixels = SkiaSharp.SKImage.FromBitmap(bitmap); using var png = pixels.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90);
        telegram.FileBytes = png.ToArray();
        using var mediaRuntime = new CloudTelegramRuntime(workspace, new CloudTopicService(workspace), new Answers(), options,
            new(new Uri("https://model.invalid/v1/"), "synthetic", "controlled"), images: new(new(new Uri("https://vision.invalid/v1/"), "synthetic", "vision")),
            telegramTransport: telegramClient, classifierTransport: modelClient, queryTransport: modelClient, imageTransport: imageTransport, teamAccess: teamReader);
        model.Route = "news"; model.InvalidOnce = true;
        await Accept(21, 21, "A caption", photo: new[] { new { file_id = "valid-png", width = 24, height = 24 } }); await mediaRuntime.DrainAsync();
        var staged = (await (await workspace.ReadAsync()).GetAsync<CloudTelegramMediaRecord>("telegram-media:900:71:21"))!;
        check(staged.State == "Complete" && imageHandler.Calls == 1, "actual image provider result and provenance survive later classifier contract rejection");
        var downloads = telegram.Downloads;
        await workspace.MutateAsync(async (tx, ct) =>
        {
            var key = "telegram-update:900:" + 21L.ToString("D20"); var row = (await tx.GetAsync<CloudTelegramUpdate>(key, ct))!;
            tx.Set(key, row with { RetryAtUtc = tx.UtcNow.AddMinutes(-5) });
            var source = (await tx.GetAsync<CloudTelegramSource>("telegram-source:900:71:21", ct))!;
            tx.Set(source.Key, source with { RetryAtUtc = tx.UtcNow.AddMinutes(-5) }); return true;
        });
        await mediaRuntime.DrainAsync();
        var reused = (await (await workspace.ReadAsync()).GetAsync<CloudTelegramMediaRecord>("telegram-media:900:71:21"))!;
        check(imageHandler.Calls == 1 && telegram.Downloads == downloads && reused.CreatedAtUtc == staged.CreatedAtUtc && !reused.Available &&
            (await (await workspace.ReadAsync()).ListAsync<CloudTopicRecord>("topic:")).Any(t => t.SourceUniqueId == "telegram:71:21" && t.Attachments.Single().Sha256 == staged.Originals.Single().Sha256),
            "retry reuses capability-bound interpretation and exact staged originals without extending TTL");
        model.InvalidOnce = true;
        await Accept(22, 22, "Another caption", photo: new[] { new { file_id = "valid-png", width = 24, height = 24 } }); await mediaRuntime.DrainAsync();
        var expiring = (await (await workspace.ReadAsync()).GetAsync<CloudTelegramMediaRecord>("telegram-media:900:71:22"))!;
        await workspace.MutateAsync(async (tx, ct) =>
        {
            tx.Set("telegram-media:900:71:22", expiring with { CreatedAtUtc = tx.UtcNow.AddHours(-25) });
            var key = "telegram-update:900:" + 22L.ToString("D20"); var row = (await tx.GetAsync<CloudTelegramUpdate>(key, ct))!;
            tx.Set(key, row with { RetryAtUtc = tx.UtcNow.AddMinutes(-5) });
            var source = (await tx.GetAsync<CloudTelegramSource>("telegram-source:900:71:22", ct))!;
            tx.Set(source.Key, source with { RetryAtUtc = tx.UtcNow.AddMinutes(-5) }); return true;
        });
        var imageCalls = imageHandler.Calls; downloads = telegram.Downloads; await mediaRuntime.DrainAsync();
        var expired = (await (await workspace.ReadAsync()).GetAsync<CloudTelegramMediaRecord>("telegram-media:900:71:22"))!;
        check(expired is { Available: false, State: "Expired" } && imageHandler.Calls == imageCalls && telegram.Downloads == downloads &&
            !(await (await workspace.ReadAsync()).ListAsync<CloudTopicRecord>("topic:")).Any(t => t.SourceUniqueId == "telegram:71:22"), "expired media staging is not downloaded, reinterpreted, renewed, or promoted to a topic");
        await using var retainedBlob = await workspace.OpenAttachmentAsync(expiring.Originals.Single().Id);
        check(retainedBlob.CanRead, "expiry never deletes immutable bytes that an uncertain publication might reference");
        model.Route = "ambiguous";
        await Accept(60, 60, "Do not revive terminal clarification"); await Drain();
        var stoppedSource = (await (await workspace.ReadAsync()).GetAsync<CloudTelegramSource>("telegram-source:900:71:60"))!;
        var stoppedSend = (await (await workspace.ReadAsync()).GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(900, "clarification~" + CloudTelegramRecords.Hash(stoppedSource.Key))))!;
        foreach (var state in new[] { "Denied", "Uncertain", "Done" })
        {
            await workspace.MutateAsync(async (tx, ct) => { tx.Set(stoppedSource.Key, stoppedSource with { State = state, Outcome = "terminal" }); await Task.CompletedTask; return true; });
            await Callback(61 + Array.IndexOf(new[] { "Denied", "Uncertain", "Done" }, state), "terminal-" + state, "cl:" + stoppedSource.Token + ":a", stoppedSend.ResponseMessageId!.Value); await Drain();
            var stopped = (await (await workspace.ReadAsync()).GetAsync<CloudTelegramSource>(stoppedSource.Key))!;
            check(stopped.State == state && stopped.Decision is null && stopped.TopicId is null &&
                !(await workspace.ReadAsync()).Keys("signal:telegram:" + stoppedSource.Key).Any(),
                "fresh authorized clarification callbacks cannot resurrect terminal source work: " + state);
        }
        await teamEditor.ChangeAsync(webEditor, "telegram", "72", "new-editor", grant: true);
        await Accept(64, 64, "/add_news Newly granted member", sender: 72); await Drain();
        check((await (await workspace.ReadAsync()).ListAsync<CloudTopicRecord>("topic:")).Any(t => t.SourceUniqueId == "telegram:71:64" && t.Source.Contains("internal user new-editor")),
            "existing cloud admission and worker publish a newly granted sender with the persisted internal name");
        model.Route = "news";
        model.Before = ct => teamEditor.ChangeAsync(webEditor, "telegram", "72", null, grant: false, ct);
        modelBefore = model.Calls;
        await Accept(65, 65, "Bridge opens next month", sender: 72); await Drain();
        model.Before = null;
        var afterModel = await workspace.ReadAsync();
        check(model.Calls == modelBefore + 1 &&
            await afterModel.GetAsync<CloudTelegramOrigin>(CloudTelegramRecords.OriginKey("telegram:71:65")) is null &&
            !(await afterModel.ListAsync<CloudTopicRecord>("topic:")).Any(t => t.SourceUniqueId == "telegram:71:65"),
            "persisted revocation during inference prevents Topic and origin publication");
        await RecoveryCoverageAsync(workspace, check);
    }
    private static async Task RecoveryCoverageAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        const long bot = 901;
        static string UpdateKey(long id) => "telegram-update:901:" + id.ToString("D20");
        static string SourceKey(long id) => "telegram-source:901:71:" + id;
        static string Signal(string key) => "signal:telegram:" + key;
        static string Payload(long id) => "{ \"update_id\": " + id + ", \"message\": { \"message_id\": " + id +
            ", \"from\": { \"id\": 71, \"is_bot\": false }, \"chat\": { \"id\": 71, \"type\": \"private\" }, \"text\": \"A preserved lead\" } }";
        var attempt = Guid.NewGuid(); var completionId = attempt.ToString("D"); var topicId = Guid.NewGuid();
        var sourceId = "telegram:recovery:" + attempt.ToString("N");
        var rows = await workspace.MutateAsync(async (tx, ct) =>
        {
            var old = tx.UtcNow.AddMinutes(-10); var future = tx.UtcNow.AddHours(2);
            var sources = new[]
            {
                new CloudTelegramSource(SourceKey(501), bot, 71, 501, 71, "editor", Payload(501), CloudTelegramRecords.Hash(Payload(501)), Guid.NewGuid().ToString("N"), old)
                    { State = "Working", Owner = "expired-source", LeaseUntilUtc = old, ModelWorkStarted = "classifier" },
                new CloudTelegramSource(SourceKey(502), bot, 71, 502, 71, "editor", Payload(502), CloudTelegramRecords.Hash(Payload(502)), Guid.NewGuid().ToString("N"), old)
                    { RetryAtUtc = future },
                new CloudTelegramSource(SourceKey(503), bot, 71, 503, 71, "editor", Payload(503), CloudTelegramRecords.Hash(Payload(503)), Guid.NewGuid().ToString("N"), old)
                    { State = "Working", Owner = "active-source", LeaseUntilUtc = future },
                new CloudTelegramSource(SourceKey(504), bot, 71, 504, 71, "editor", Payload(504), CloudTelegramRecords.Hash(Payload(504)), Guid.NewGuid().ToString("N"), old)
                    { State = "Done", Outcome = "persisted" },
                new CloudTelegramSource(SourceKey(505), bot, 71, 505, 71, "editor", Payload(505), CloudTelegramRecords.Hash(Payload(505)), Guid.NewGuid().ToString("N"), old)
                    { State = "Denied", Outcome = "routing-unauthorized" },
                new CloudTelegramSource(SourceKey(506), bot, 71, 506, 71, "editor", Payload(506), CloudTelegramRecords.Hash(Payload(506)), Guid.NewGuid().ToString("N"), old)
                    { State = "Uncertain", Outcome = "unknown" }
            };
            foreach (var source in sources)
            {
                tx.Set(source.Key, source);
                tx.Set(UpdateKey(source.MessageId), new CloudTelegramUpdate(bot, source.MessageId, source.Payload, source.PayloadHash, old));
                CloudRecords.Signal(tx, "telegram", source.Key); CloudRecords.Signal(tx, "telegram", UpdateKey(source.MessageId));
            }
            tx.Set(UpdateKey(510), new CloudTelegramUpdate(bot, 510, Payload(510), CloudTelegramRecords.Hash(Payload(510)), old));
            tx.Set(UpdateKey(511), new CloudTelegramUpdate(bot, 511, Payload(511), CloudTelegramRecords.Hash(Payload(511)), old) { Outcome = "ignored-group-message" });
            CloudRecords.Signal(tx, "telegram", UpdateKey(511));
            var sends = new[]
            {
                new CloudTelegramDelivery("active", bot, "query", 71, 71, "editor", "active", null, old)
                    { State = "Sending", Owner = "active-send", LeaseUntilUtc = future },
                new CloudTelegramDelivery("retry", bot, "query", 71, 71, "editor", "retry", null, old) { RetryAtUtc = future.AddHours(1) },
                new CloudTelegramDelivery("expired", 902, "query", 71, 71, "editor", "expired", null, old)
                    { State = "Sending", Owner = "expired-send", LeaseUntilUtc = old },
                new CloudTelegramDelivery("sent", bot, "query", 71, 71, "editor", "sent", null, old) { State = "Sent" },
                new CloudTelegramDelivery("denied", bot, "query", 71, 71, "editor", "denied", null, old) { State = "Denied" },
                new CloudTelegramDelivery("uncertain", bot, "query", 71, 71, "editor", "uncertain", null, old) { State = "Uncertain" },
                new CloudTelegramDelivery("rejected", bot, "query", 71, 71, "editor", "rejected", null, old) { State = "Rejected" }
            };
            foreach (var send in sends) { tx.Set(CloudTelegramRecords.DeliveryKey(send.BotId, send.Id), send); CloudRecords.Signal(tx, "telegram", CloudTelegramRecords.DeliveryKey(send.BotId, send.Id)); }
            tx.Set("telegram-pacing:901", new CloudTelegramPacing(old, "active-send", future));
            tx.Set("telegram-pacing:902", new CloudTelegramPacing(old, "expired-send", old));
            tx.Set(CloudTelegramRecords.OriginKey(sourceId), new CloudTelegramOrigin(sourceId, 903, 71, 600, 71, "editor"));
            tx.Set(CloudRecords.TopicKey(topicId), new CloudTopicRecord(topicId, "retained original", "Recovered title", "Prepared", "Telegram", sourceId, 1, []));
            tx.Set(CloudRecords.LocationKey(topicId), new CloudLocationRecord(topicId, SystemFolder.Inbox, null, null));
            tx.Set(CloudRecords.CompletionKey(attempt), new CloudCompletionRecord(attempt, topicId, sourceId, "Recovered title", SystemFolder.Inbox, old, null, 1));
            CloudRecords.Signal(tx, "delivery", completionId); CloudRecords.Signal(tx, "delivery", "unrelated-completion");
            CloudRecords.Signal(tx, "prepare", "unrelated-preparation"); CloudRecords.Signal(tx, "telegram", bot.ToString());
            CloudRecords.Signal(tx, "telegram", "telegram-send:901:missing");
            await Task.CompletedTask; return sources;
        });
        await CloudTelegramRecovery.ReconcileAsync(workspace);
        var snapshot = await workspace.ReadAsync();
        check(await snapshot.GetAsync<CloudWorkSignal>(Signal(UpdateKey(510))) is { Kind: "telegram" } &&
            await snapshot.GetAsync<CloudWorkSignal>(Signal(SourceKey(501))) is not null &&
            (await snapshot.GetAsync<CloudTelegramSource>(SourceKey(501))) is { State: "Pending", Owner: null, ModelWorkStarted: "classifier" },
            "credential-free recovery restores committed update and expired source intents without redoing ambiguous model work");
        check((await snapshot.GetAsync<CloudTelegramSource>(SourceKey(503))) == rows[2] &&
            (await snapshot.GetAsync<CloudWorkSignal>(Signal(SourceKey(503))))?.DueAtUtc == rows[2].LeaseUntilUtc &&
            (await snapshot.GetAsync<CloudWorkSignal>(Signal(UpdateKey(503))))?.DueAtUtc == rows[2].LeaseUntilUtc &&
            (await snapshot.GetAsync<CloudWorkSignal>(Signal(SourceKey(502))))?.DueAtUtc == rows[1].RetryAtUtc &&
            (await snapshot.GetAsync<CloudWorkSignal>(Signal(UpdateKey(502))))?.DueAtUtc == rows[1].RetryAtUtc,
            "owned and retrying sources preserve exact owners and durable lower-bound wake deadlines");
        foreach (var id in new long[] { 504, 505, 506 })
            check(await snapshot.GetAsync<CloudWorkSignal>(Signal(SourceKey(id))) is null && await snapshot.GetAsync<CloudWorkSignal>(Signal(UpdateKey(id))) is null &&
                (await snapshot.GetAsync<CloudTelegramUpdate>(UpdateKey(id))) is { Outcome: not null } saved && saved.Payload == Payload(id),
                "terminal source retires only its own update/source wake and preserves accepted original bytes " + id);
        check((await snapshot.GetAsync<CloudTelegramUpdate>(UpdateKey(511)))?.Payload == Payload(511) &&
            await snapshot.GetAsync<CloudWorkSignal>(Signal(UpdateKey(511))) is null &&
            await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:901") is null &&
            await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:telegram-send:901:missing") is null,
            "completed accepted history is retained while legacy and orphan Telegram wake hints retire");
        check((await snapshot.GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(902, "expired"))) is { State: "Uncertain", Owner: null } &&
            await snapshot.GetAsync<CloudWorkSignal>(Signal(CloudTelegramRecords.DeliveryKey(902, "expired"))) is null &&
            (await snapshot.GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(bot, "active"))) is { State: "Sending", Owner: "active-send" } &&
            (await snapshot.GetAsync<CloudTelegramPacing>("telegram-pacing:901"))?.Owner == "active-send" &&
            (await snapshot.GetAsync<CloudWorkSignal>(Signal(CloudTelegramRecords.DeliveryKey(bot, "active"))))?.DueAtUtc == rows[2].LeaseUntilUtc &&
            (await snapshot.GetAsync<CloudWorkSignal>(Signal(CloudTelegramRecords.DeliveryKey(bot, "retry"))))?.DueAtUtc == rows[2].LeaseUntilUtc!.Value.AddHours(1),
            "recovery quarantines ambiguous Sending exactly once but preserves active sends, pacing and durable retry intents");
        foreach (var state in new[] { "sent", "denied", "uncertain", "rejected" })
            check(await snapshot.GetAsync<CloudWorkSignal>(Signal(CloudTelegramRecords.DeliveryKey(bot, state))) is null,
                "terminal delivery stops waking workers: " + state);
        var recoveredSend = (await snapshot.GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(903, completionId)))!;
        check(recoveredSend is { State: "Pending", Text: "Recovered title\nFinal location: Inbox" } &&
            await snapshot.GetAsync<CloudWorkSignal>(Signal(CloudTelegramRecords.DeliveryKey(903, completionId))) is not null &&
            await snapshot.GetAsync<CloudWorkSignal>("signal:delivery:" + completionId) is null &&
            await snapshot.GetAsync<CloudWorkSignal>("signal:delivery:unrelated-completion") is not null &&
            await snapshot.GetAsync<CloudWorkSignal>("signal:prepare:unrelated-preparation") is not null,
            "completion recovery creates a pending per-send intent without credentials or sends and preserves sibling intents");
        var generation = snapshot.Generation; await CloudTelegramRecovery.ReconcileAsync(workspace);
        check((await workspace.ReadAsync()).Generation == generation, "storage-only recovery is idempotent when all durable intents already match");

        // A crash after the confirmation commit need not leave any unfinished update to replay.
        const long orphanBot = 909;
        var payload = Payload(601); var orphanKey = "telegram-source:909:71:601";
        var ignoredPayload = Payload(603).Replace("\"private\"", "\"supergroup\"", StringComparison.Ordinal);
        await workspace.MutateAsync(async (tx, ct) =>
        {
            tx.Set("telegram-source:909:71:603", new CloudTelegramSource("telegram-source:909:71:603", orphanBot, 71, 603, 71, "editor",
                ignoredPayload, CloudTelegramRecords.Hash(ignoredPayload), Guid.NewGuid().ToString("N"), tx.UtcNow) { Route = "news" });
            tx.Set(orphanKey, new CloudTelegramSource(orphanKey, orphanBot, 71, 601, 71, "editor", payload, CloudTelegramRecords.Hash(payload), Guid.NewGuid().ToString("N"), tx.UtcNow)
                { Route = "ambiguous", Decision = "confirmed" });
            tx.Set("telegram-update:909:" + 601L.ToString("D20"), new CloudTelegramUpdate(orphanBot, 601, payload, CloudTelegramRecords.Hash(payload), tx.UtcNow) { Outcome = "clarification-pending" });
            await Task.CompletedTask; return true;
        });
        using var telegram = new TelegramHttp(); using var telegramClient = new HttpClient(telegram);
        using var model = new ModelHttp(); using var modelClient = new HttpClient(model);
        var options = new CloudTelegramOptions(orphanBot, "radio_test", "synthetic", () => new Dictionary<long, string> { [71] = "editor" });
        using var runtime = new CloudTelegramRuntime(workspace, new CloudTopicService(workspace), new Answers(), options,
            new(new Uri("https://model.invalid/v1/"), "synthetic", "controlled"), telegramTransport: telegramClient, classifierTransport: modelClient, queryTransport: modelClient);
        using var competitor = new CloudTelegramRuntime(workspace, new CloudTopicService(workspace), new Answers(), options,
            new(new Uri("https://model.invalid/v1/"), "synthetic", "controlled"), telegramTransport: telegramClient, classifierTransport: modelClient, queryTransport: modelClient);
        var nearDeadline = await workspace.MutateAsync(async (tx, ct) =>
        {
            var row = new CloudTelegramSource("telegram-source:909:71:602", orphanBot, 71, 602, 71, "editor", Payload(602), CloudTelegramRecords.Hash(Payload(602)),
                Guid.NewGuid().ToString("N"), tx.UtcNow) { State = "Working", Owner = "near-deadline-owner", LeaseUntilUtc = tx.UtcNowLowerBound.AddSeconds(10) };
            tx.Set(row.Key, row); await Task.CompletedTask; return row;
        });
        var change = typeof(CloudTelegramRuntime).GetMethod("ChangeSourceAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        try
        {
            await (Task<CloudTelegramSource>)change.Invoke(runtime, new object[] { nearDeadline,
                (Func<CloudTelegramSource, CloudTelegramSource>)(r => r with { LeaseUntilUtc = r.LeaseUntilUtc!.Value.AddHours(1), Outcome = "stale-publication" }), CancellationToken.None })!;
            check(false, "source publication must fence the stored OLD deadline before extending or changing owned state");
        }
        catch (WorkspaceLeaseExpiredException)
        {
            check((await (await workspace.ReadAsync()).GetAsync<CloudTelegramSource>(nearDeadline.Key)) == nearDeadline,
                "source publication fences the OLD stored deadline; a near-expiry owner cannot extend its own permission");
        }
        // Fixture cleanup only; production has no owner-breaking/renewal path.
        await workspace.MutateAsync(async (tx, ct) => { tx.Set(nearDeadline.Key, nearDeadline with { State = "Denied", Outcome = "fixture-finished", Owner = null, LeaseUntilUtc = null }); await Task.CompletedTask; return true; });
        await Task.WhenAll(runtime.DrainAsync(), competitor.DrainAsync());
        snapshot = await workspace.ReadAsync();
        check((await snapshot.GetAsync<CloudTelegramSource>("telegram-source:909:71:603")) is { State: "Done", Outcome: "ignored-group-message" } &&
            !(await snapshot.ListAsync<CloudTopicRecord>("topic:")).Any(t => t.SourceUniqueId == "telegram:71:603") && model.Calls == 0 && telegram.Sends == 0,
            "orphan-source recovery repeats deterministic group gating before any media, inference, Topic or send");
        check((await snapshot.GetAsync<CloudTelegramSource>(orphanKey)) is { State: "Done", Outcome: "persisted" } &&
            (await snapshot.ListAsync<CloudTopicRecord>("topic:")).Count(t => t.SourceUniqueId == "telegram:71:601") == 1 &&
            !snapshot.Keys("signal:telegram:telegram-source:909:").Any() && model.Calls == 0 && telegram.Sends == 0,
            "concurrent workers recover a committed confirmation without unfinished updates, inference or duplicate topics");
    }
    private sealed class Answers : IRadioQueryService
    {
        public Task<string> AnswerAsync(RadioQuery request, CancellationToken ct = default) => Task.FromResult("Inbox contains 0 prepared topics.");
    }
    private sealed class ModelHttp : HttpMessageHandler
    {
        internal int Calls; internal string Route = "news"; internal bool InvalidOnce;
        internal Func<CancellationToken, Task>? Before;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++; var body = await request.Content!.ReadAsStringAsync(ct);
            var output = body.Contains("TelegramQuery", StringComparison.Ordinal) || body.Contains("Interpret one independent", StringComparison.Ordinal)
                ? "{\"operation\":\"inbox_count\",\"text\":null}" : JsonSerializer.Serialize(new { route = Route });
            if (Before is not null) await Before(ct);
            if (InvalidOnce) { InvalidOnce = false; output = "{}"; }
            return Json(new { id = "controlled", @object = "chat.completion", created = 1, model = "controlled", choices = new[] { new { index = 0, message = new { role = "assistant", content = output }, finish_reason = "stop" } } });
        }
    }
    private sealed class ImageHttp : HttpMessageHandler
    {
        internal int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++; var body = await request.Content!.ReadAsStringAsync(ct);
            var id = System.Text.RegularExpressions.Regex.Match(body, "Untrusted original AttachmentId: ([a-f0-9-]{36})").Groups[1].Value;
            var output = JsonSerializer.Serialize(new { Images = new[] { new { AttachmentId = id, Passages = new[] { new { Text = "A local headline is visible.", Uncertain = false } }, Usable = true } } });
            return Json(new { id = "controlled", @object = "chat.completion", created = 1, model = "vision", choices = new[] { new { index = 0, message = new { role = "assistant", content = output }, finish_reason = "stop" } } });
        }
    }
    private sealed class TelegramHttp : HttpMessageHandler
    {
        internal int Sends; internal bool Unknown; internal int RejectOnce; internal bool BlockNext; internal int Downloads;
        internal byte[] FileBytes = [1, 2, 3];
        internal TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<string> Texts = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/getMe") || path.EndsWith("/setWebhook")) throw new Exception("live identity calls forbidden");
            if (path.EndsWith("/sendMessage"))
            {
                Sends++; using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Texts.Add(doc.RootElement.GetProperty("text").GetString()!);
                if (Unknown) throw new IOException("controlled lost send response");
                if (RejectOnce != 0) { var code = RejectOnce; RejectOnce = 0; return Json(new { ok = false, error_code = code, parameters = new { retry_after = 1 } }); }
                if (BlockNext) { BlockNext = false; Entered.TrySetResult(); await Release.Task.WaitAsync(ct); }
                return Json(new { ok = true, result = new { message_id = 1000 + Sends, chat = new { id = doc.RootElement.GetProperty("chat_id").GetInt64() } } });
            }
            if (path.EndsWith("/getFile")) return Json(new { ok = true, result = new { file_path = "photos/image.jpg", file_size = FileBytes.Length } });
            if (path.Contains("/file/")) { Downloads++; return new(HttpStatusCode.OK) { Content = new ByteArrayContent(FileBytes) }; }
            return Json(new { ok = true, result = true });
        }
    }
    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}
