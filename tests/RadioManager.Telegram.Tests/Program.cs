using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;
using RadioManager.Telegram;

if (args.SequenceEqual(["--webhook"]))
{
    Console.WriteLine($"Telegram webhook/eligibility checks passed: {await WebhookTests.RunAsync()}");
    return;
}
var adminString = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_MYSQL") ?? throw new Exception("Isolated test MySQL required.");
var database = "rmtelegram_" + Guid.NewGuid().ToString("N");
var root = Path.Combine(Path.GetTempPath(), database); Directory.CreateDirectory(root);
await using var admin = new MySqlConnection(adminString); await admin.OpenAsync();
await new MySqlCommand($"CREATE DATABASE `{database}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin", admin).ExecuteNonQueryAsync();
var mysql = new MySqlConnectionStringBuilder(adminString) { Database = database }.ConnectionString;
var count = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception(label); count++; Console.WriteLine("PASS " + label); }
async Task Sql(string sql) { await using var c = new MySqlConnection(mysql); await c.OpenAsync(); await new MySqlCommand(sql, c).ExecuteNonQueryAsync(); }
async Task<long> Number(string sql) { await using var c = new MySqlConnection(mysql); await c.OpenAsync(); return Convert.ToInt64(await new MySqlCommand(sql, c).ExecuteScalarAsync()); }
JsonElement Batch(params JsonElement[] items) => JsonSerializer.SerializeToElement(items);
JsonElement Message(long update, long message, string text = "/add_news@test_bot story", long sender = 42, string extra = "", string? caption = null) => JsonDocument.Parse("{\"update_id\":" + update + ",\"message\":{\"message_id\":" + message + ",\"chat\":{\"id\":-100,\"type\":\"supergroup\",\"title\":\"Team\"},\"from\":{\"id\":" + sender + ",\"is_bot\":false,\"first_name\":\"Reader\",\"username\":\"approved_name\"}," + (caption is null ? "\"text\":" + JsonSerializer.Serialize(text) : "\"caption\":" + JsonSerializer.Serialize(caption)) + extra + "}}").RootElement.Clone();
async Task<Topic> Find(long message)
{
    await using var c = new MySqlConnection(mysql); await c.OpenAsync();
    await using var command = new MySqlCommand("SELECT Id FROM Topics WHERE SourceUniqueId=@source", c); command.Parameters.AddWithValue("source", "telegram:-100:" + message);
    var value = await command.ExecuteScalarAsync();
    var id = value is Guid guid ? guid : Guid.Parse((string)value!);
    return (await new TopicService(mysql, new ManagedAttachmentStore(root)).GetAsync(id))!;
}
async Task Wait(Func<Task<bool>> condition)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    while (!await condition()) await Task.Delay(30, timeout.Token);
}
const string token = ControlledTelegram.Token;
try
{
    await SchemaMigrator.ApplyAsync(mysql); await SchemaMigrator.ApplyAsync(mysql);
    // Keep protocol probes separate from the durable-delivery fixture's send identities and counts.
    await using (var protocolServer = new ControlledTelegram())
    using (var protocolApi = new TelegramApi(token, protocolServer.Origin))
    {
        using var transport = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
        using var legacyBody = new StringContent(JsonSerializer.Serialize(new { chat_id = -100, text = "Legacy null markup", link_preview_options = new { is_disabled = true }, reply_markup = (object?)null }), Encoding.UTF8, "application/json");
        using var rejected = await transport.PostAsync(new Uri(protocolServer.Origin, "./bot" + token + "/sendMessage"), legacyBody);
        using var rejection = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Check(rejected.StatusCode == HttpStatusCode.BadRequest && rejection.RootElement.GetProperty("ok").ValueKind == JsonValueKind.False &&
            rejection.RootElement.GetProperty("error_code").GetInt32() == 400 && rejection.RootElement.GetProperty("description").GetString() == "Bad Request: object expected as reply markup",
            "sendMessage protocol rejects legacy JSON-null markup with the exact public API error");
        var plain = await protocolApi.Send(-100, "Plain protocol message", default);
        Check(plain is { State: "Sent", MessageId: > 0, ChatId: -100 }, $"sendMessage ordinary message is accepted (observed {plain.State}, {plain.Diagnostic ?? "no diagnostic"})");
        var plainRequest = protocolServer.Sent.Single(s => s.GetProperty("text").GetString() == "Plain protocol message");
        Check(!plainRequest.TryGetProperty("reply_markup", out _) && !plainRequest.TryGetProperty("parse_mode", out _) &&
            plainRequest.GetProperty("chat_id").GetInt64() == -100 && plainRequest.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean(),
            "sendMessage ordinary message omits markup while preserving chat, plain text and disabled previews");
        foreach (var clarification in new[] { false, true })
        {
            var text = clarification ? "Clarification protocol message" : "Review protocol message";
            var callbackToken = new string('a', 32);
            var sent = await protocolApi.Send(-100, text, default, callbackToken, clarification);
            Check(sent is { State: "Sent", MessageId: > 0, ChatId: -100 }, $"sendMessage {(clarification ? "clarification" : "Review")} object markup is accepted");
            var request = protocolServer.Sent.Single(s => s.GetProperty("text").GetString() == text);
            Check(request.TryGetProperty("reply_markup", out var markup) && markup.ValueKind == JsonValueKind.Object &&
                markup.GetProperty("inline_keyboard").GetArrayLength() == 1 && markup.GetProperty("inline_keyboard")[0].GetArrayLength() == 2 &&
                markup.GetProperty("inline_keyboard")[0].EnumerateArray().Select(b => b.GetProperty("text").GetString()).SequenceEqual(clarification ? new[] { "Yes, save news", "No, discard" } : new[] { "Accept news", "Reject as duplicate" }) &&
                markup.GetProperty("inline_keyboard")[0].EnumerateArray().Select(b => b.GetProperty("callback_data").GetString()).SequenceEqual(new[] { (clarification ? "cl:" : "rv:") + callbackToken + ":a", (clarification ? "cl:" : "rv:") + callbackToken + ":r" }),
                $"sendMessage {(clarification ? "clarification" : "Review")} retains object-valued inline keyboard, labels and callback data");
        }
    }
    await using var server = new ControlledTelegram();
    using var api = new TelegramApi(token, server.Origin);
    var settings = new TelegramSettings(token, 123456, mysql, root, new Dictionary<long, string> { [42] = "editor-one" });
    var topics = new TopicService(mysql, new ManagedAttachmentStore(root));
    count += await MentionTests.Run(mysql, root);
    count += await WebhookTests.RunAsync();
    if (Environment.GetEnvironmentVariable("RADIOMANAGER_TELEGRAM_MENTIONS_ONLY") == "1")
    {
        Console.WriteLine($"Telegram mention-gate tests: {count} checks passed.");
        return;
    }
    if (Environment.GetEnvironmentVariable("RADIOMANAGER_TELEGRAM_MEDIA_ONLY") == "1")
    {
        count += await MediaRoutingTests.Run(mysql, root, server, api);
        Console.WriteLine($"PASS {count} focused media-routing checks on actual MySQL and controlled HTTP server"); return;
    }
    var diagnostics = new List<string>();
    var intake = new TelegramIntake(settings, api, topics, diagnostics.Add);
    await intake.Initialize(default);
    server.BotId = 999;
    try { await intake.Initialize(default); throw new Exception("mismatched bot accepted"); } catch (TelegramFailure) { Check(true, "Bot API identity must match configured credential identity"); }
    server.BotId = settings.BotId;
    await intake.Initialize(default);
    var valid = new Dictionary<string, string?> { ["RADIOMANAGER_TELEGRAM_TOKEN"] = token, ["RADIOMANAGER_MYSQL"] = mysql, ["RADIOMANAGER_ATTACHMENTS"] = root, ["RADIOMANAGER_TELEGRAM_USERS"] = "{\"42\":\"editor-one\"}" };
    Check(TelegramSettings.Read(k => valid.GetValueOrDefault(k)).Approved[42] == "editor-one", "independent Telegram identity configuration");
    foreach (var key in valid.Keys)
    {
        var removed = valid[key]; valid[key] = null;
        try { TelegramSettings.Read(k => valid.GetValueOrDefault(k)); throw new Exception("missing configuration accepted"); } catch (ArgumentException) { count++; }
        valid[key] = removed;
    }
    foreach (var invalid in new[] { "{}", "[]", "{\"0\":\"user\"}", "{\"42\":\"\"}", "{\"42\":\"one\",\"42\":\"two\"}", "{\"name\":\"one\"}" })
    {
        valid["RADIOMANAGER_TELEGRAM_USERS"] = invalid;
        try { TelegramSettings.Read(k => valid.GetValueOrDefault(k)); throw new Exception("invalid users accepted"); } catch (ArgumentException) { count++; }
    }
    Check(true, "missing and malformed allowlists fail closed");
    var start = new ProcessStartInfo(Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT")!, "dotnet")) { RedirectStandardOutput = true, RedirectStandardError = true };
    start.ArgumentList.Add(typeof(TelegramIntake).Assembly.Location);
    foreach (var key in valid.Keys) start.Environment.Remove(key);
    using (var child = Process.Start(start)!)
    {
        var error = await child.StandardError.ReadToEndAsync(); await child.WaitForExitAsync();
        Check(child.ExitCode == 1 && error.Contains("details suppressed") && !error.Contains(token), "production entry point fails closed with redacted diagnostics");
    }
    var image = ",\"photo\":[{\"file_id\":\"small\",\"width\":10,\"height\":10},{\"file_id\":\"image\",\"width\":100,\"height\":100}],\"voice\":{\"file_id\":\"voice\",\"file_name\":\"../../stolen\"}";
    await using (var inbox = new TelegramInbox(mysql, settings.BotId))
    {
        await inbox.Open(default);
        await using (var competitor = new TelegramInbox(mysql, settings.BotId))
        {
            try { await competitor.Open(default); throw new Exception("second poller admitted"); } catch (TelegramFailure) { Check(true, "concurrent hosts enforce single active poller"); }
        }
        try { await inbox.Persist(Batch(Enumerable.Range(1, 21).Select(i => Message(i, i)).ToArray()), default); throw new Exception("oversized batch accepted"); } catch (TelegramFailure) { Check(await inbox.Offset(default) == 0, "oversized batch rejected without advancing polling checkpoint"); }
        await inbox.Persist(Batch(Message(1, 1, sender: 99, extra: image + ",\"forward_origin\":{\"type\":\"user\",\"sender_user\":{\"id\":42}}"), Message(2, 2, extra: ",\"sender_chat\":{\"id\":42}"), Message(3, 3, "a question about news"), Message(4, 4, "/add_news@other_bot story")), default);
        await intake.Drain(inbox, default);
        Check(await Number("SELECT COUNT(*) FROM Topics") == 0 && server.FileRequests.Count == 0, "unknown actual sender, forged username, forwarded identity, sender_chat, implicit and wrong-bot inputs cannot create or download");
        var original = "/add_news@TeSt_BoT  two links https://one.test/a https://two.test/b\nfragment";
        await inbox.Persist(Batch(Message(5, 5, extra: image + ",\"caption_entities\":[{\"type\":\"text_link\",\"url\":\"https://hidden.test/\"}],\"forward_origin\":{\"type\":\"hidden_user\",\"sender_user_name\":\"Original author\"}", caption: original)), default);
        await intake.Drain(inbox, default);
        var created = await Find(5);
        Check(created.OriginalContent == original + "\nhttps://hidden.test/" && created.Location.Folder == SystemFolder.RawInput && created.Attachments.Count == 2, "addressed caption, multiple visible/hidden links and single photo rendition persist as one Raw Input Topic");
        Check(created.Source.Contains("editor-one") && created.Source.Contains("Team") && created.Source.Contains("Original author") && await Number("SELECT COUNT(*) FROM TelegramUpdates WHERE InternalUser='editor-one' AND TopicId IS NOT NULL") == 1, "readable actual/forwarded source context and explicit internal-user association");
        foreach (var file in created.Attachments)
        {
            using var stream = await topics.OpenAttachmentAsync(created.Id, file.Id); using var reader = new StreamReader(stream);
            Check(await reader.ReadToEndAsync() == (file.Kind == AttachmentKind.OriginalImage ? "original-image" : "original-voice"), "managed original " + file.Kind + " bytes visible through shared backend");
        }
        Check(server.FileRequests.Order().SequenceEqual(new[] { "image", "voice" }), "one image rendition, remote name never selects local path");
        await inbox.Persist(Batch(Message(6, 6), Message(7, 7, "/add_news@test_bot separate reply", extra: ",\"reply_to_message\":{\"message_id\":5}"), Message(8, 5, extra: image, caption: original)), default);
        await intake.Drain(inbox, default);
        Check(await Number("SELECT COUNT(*) FROM Topics") == 3 && Directory.GetFiles(root).Length == 2 && (await Find(5)).OriginalContent == created.OriginalContent, "adjacent/reply messages independent and repeated delivery retains exactly one original set");
        var parallel = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => intake.Handle(Message(9, 9, extra: image), default)));
        Check(parallel.Select(p => p.Topic).Distinct().Count() == 1 && Directory.GetFiles(root).Length == 4 && await Number("SELECT COUNT(*) FROM Topics") == 4, "concurrent intake deliveries use atomic shared uniqueness with no duplicate physical originals");
        var checkpoint = await inbox.Offset(default);
        await Sql("CREATE TRIGGER reject_telegram BEFORE INSERT ON TelegramUpdates FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic persistence failure'");
        try { await inbox.Persist(Batch(Message(10, 10)), default); throw new Exception("trigger accepted"); } catch (MySqlException) { }
        Check(await inbox.Offset(default) == checkpoint && await Number("SELECT COUNT(*) FROM TelegramUpdates WHERE UpdateId=10") == 0, "failed update persistence cannot advance polling checkpoint");
        await Sql("DROP TRIGGER reject_telegram");
        await inbox.Persist(Batch(Message(10, 10)), default);
        await Sql("CREATE TRIGGER reject_topic BEFORE INSERT ON Topics FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='private content synthetic failure'");
        await intake.Drain(inbox, default);
        Check(await inbox.Offset(default) == 11 && await Number("SELECT COUNT(*) FROM TelegramUpdates WHERE UpdateId=10 AND Outcome IS NULL AND Attempts=1") == 1, "Topic persistence failure retains durable accepted submission behind checkpoint");
        await Sql("DROP TRIGGER reject_topic");
    }
    await Sql("UPDATE TelegramUpdates SET RetryAt=NULL");
    await using (var restarted = new TelegramInbox(mysql, settings.BotId))
    {
        await restarted.Open(default); await intake.Drain(restarted, default);
        Check((await Find(10)).OriginalContent.Contains("story") && await restarted.Offset(default) == 11, "restart reacquires ownership and resumes pending work without resetting offset");
        await restarted.Persist(Batch(Message(11, 11, extra: ",\"voice\":{\"file_id\":\"oversize\",\"file_size\":20971521}"), Message(12, 12, extra: ",\"voice\":{\"file_id\":\"traversal\"}"), Message(13, 13, extra: ",\"voice\":{\"file_id\":\"redirect\"}"), Message(14, 14, extra: ",\"voice\":{\"file_id\":\"transient\"}"), Message(15, 15, extra: ",\"voice\":{\"file_id\":\"oversize-stream\"}")), default);
        await intake.Drain(restarted, default);
        Check(await Number("SELECT COUNT(*) FROM TelegramUpdates WHERE UpdateId IN (11,12,15) AND Outcome='attachment-rejected'") == 3 && server.RedirectTargetHits == 0, "advertised/streamed oversize and traversal rejected, redirect never followed");
        Check(await Number("SELECT COUNT(*) FROM Topics WHERE SourceUniqueId IN ('telegram:-100:11','telegram:-100:12','telegram:-100:13','telegram:-100:14','telegram:-100:15')") == 0, "failed attachment download creates no partial Topic");
        await Sql("UPDATE TelegramUpdates SET RetryAt=NULL WHERE UpdateId=14"); await intake.Drain(restarted, default);
        Check((await Find(14)).Attachments.Count == 1, "transient attachment failure retries preserved update successfully");
        await restarted.Persist(Batch(Message(16, 16, extra: ",\"voice\":{\"file_id\":\"slow\"}")), default);
        using (var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
        { try { await intake.Drain(restarted, stop.Token); throw new Exception("cancellation ignored"); } catch (OperationCanceledException) { } }
        Check(await Number("SELECT COUNT(*) FROM TelegramUpdates WHERE UpdateId=16 AND Outcome IS NULL AND Attempts=0") == 1, "cancellation does not complete or count failure for pending submission");
    }
    // Exercise actual polling HTTP requests and transactional acceptance, then cancel long polling.
    server.PollBatches.Enqueue(Batch(Message(17, 17, "/add_news@test_bot polled story")));
    await Sql("CREATE TRIGGER poll_failure BEFORE INSERT ON TelegramUpdates FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic persistence failure'");
    using (var stop = new CancellationTokenSource())
    {
        var running = intake.Run(stop.Token);
        await Wait(() => Task.FromResult(server.Offsets.Contains(17)));
        await Task.Delay(300);
        Check(!server.Offsets.Contains(18) && await Number("SELECT COUNT(*) FROM TelegramUpdates WHERE UpdateId=17") == 0, "actual poll cannot acknowledge failed durable receipt");
        await Sql("DROP TRIGGER poll_failure");
        server.PollBatches.Enqueue(Batch(Message(17, 17, "/add_news@test_bot polled story")));
        await Wait(async () => await Number("SELECT COUNT(*) FROM Topics WHERE SourceUniqueId='telegram:-100:17'") == 1);
        // Observe the next confirming HTTP poll before cancellation; Topic commit alone precedes that request.
        await Wait(() => Task.FromResult(server.Offsets.Contains(18)));
        stop.Cancel(); try { await running; } catch (OperationCanceledException) { }
    }
    Check(server.Offsets.Contains(17) && server.Offsets.Contains(18), "production polling uses persisted offset and confirms only after transactional acceptance");
    var polled = await Find(17);
    Check((await new CompositionService(mysql).GetFolderAsync(SystemFolder.RawInput)).Any(t => t.Id == polled.Id), "intake is visible through existing console composition feed");
    Check((await new ProcessingService(mysql).DiscoverEligibleAsync(100)).Contains(polled.Id), "intake shares authoritative storage with preparation discovery");
    await using (var lostOwner = new TelegramInbox(mysql, settings.BotId))
    {
        await lostOwner.Open(default);
        await lostOwner.Persist(Batch(Message(18, 18)), default);
        var owner = await Number("SELECT IS_USED_LOCK('radiomanager-telegram-123456')");
        await new MySqlCommand("KILL CONNECTION " + owner, admin).ExecuteNonQueryAsync();
        try { await lostOwner.Offset(default); throw new Exception("dead owner retained lock"); } catch (Exception ex) when (ex is MySqlException or SocketException or IOException) { }
        await using var replacement = new TelegramInbox(mysql, settings.BotId);
        await replacement.Open(default); await intake.Drain(replacement, default);
        Check((await Find(18)).OriginalContent.Contains("story") && await replacement.Offset(default) == 19, "lost MySQL owner cannot proceed; replacement recovers persisted work and offset");
        var before = await Number("SELECT COUNT(*) FROM Topics"); var filesBefore = Directory.GetFiles(root).Length;
        await Sql("UPDATE TelegramUpdates SET Outcome=NULL WHERE UpdateId=5");
        await intake.Drain(replacement, default);
        Check(await Number("SELECT COUNT(*) FROM Topics") == before && Directory.GetFiles(root).Length == filesBefore, "replay after Topic commit before inbox completion cannot duplicate originals");
    }
    try { await api.Call("oversize-json", new { }, default); throw new Exception("oversize response accepted"); }
    catch (TelegramFailure ex) { Check(ex.Message == "response-size-rejected", "Bot API JSON response byte limit enforced"); }
    var special = await api.Call("getMe", new { }, default); Check(special.GetProperty("id").GetInt64() == 123456, "controlled authenticated Bot API connection");
    try { await api.Call("sensitive-error", new { }, default); throw new Exception("error accepted"); }
    catch (TelegramFailure ex) { Check(!ex.ToString().Contains(token) && !ex.ToString().Contains("SECRET_CONTENT") && ex.InnerException is null, "token, raw response and submitted content redacted from exceptions"); }
    try { await api.Call("throttle", new { }, default); throw new Exception("throttle accepted"); }
    catch (TelegramFailure ex) { Check(ex.DelaySeconds == 7 && ex.Message == "telegram-throttled", "Telegram retry_after honored without raw error leakage"); }
    Check(diagnostics.All(d => d is "submission-retry" or "attachment-rejected" or "intake-retry"), "diagnostics contain closed codes only");
    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35)))
    {
        var watch = Stopwatch.StartNew();
        try { await api.Download("timeout", timeout.Token); throw new Exception("download deadline ignored"); }
        catch (TelegramFailure ex) { Check(ex.Message == "attachment-download-unavailable" && watch.Elapsed >= TimeSpan.FromSeconds(29) && watch.Elapsed < TimeSpan.FromSeconds(34), "actual attachment operation timeout terminates stalled trusted endpoint"); }
    }
    Check(server.SendCalls == 0, "intake itself sends no acknowledgment");
    // Reapply only the additive migration over already accepted legacy inbox data.
    await Sql("DELETE FROM TelegramOrigins; DELETE FROM SchemaVersions WHERE Version=7");
    await SchemaMigrator.ApplyAsync(mysql);
    Check(await Number("SELECT COUNT(*) FROM TelegramOrigins WHERE SourceUniqueId='telegram:-100:5' AND SenderId=42 AND ChatId=-100 AND InternalUser='editor-one'") == 1,
        "additive upgrade backfills authenticated origins from durable accepted updates");
    var processing = new ProcessingService(mysql);
    var approvedNow = new Dictionary<long, string> { [42] = "editor-one" };
    var notification = new TelegramNotifications(settings, api, () => approvedNow, diagnostics.Add);
    async Task<Topic> Incoming(long message)
    {
        var handled = await intake.Handle(Message(message, message), default);
        return (await topics.GetAsync(handled.Topic!.Value))!;
    }
    async Task Complete(Topic topic, PreparationDisposition disposition = PreparationDisposition.Inbox)
    {
        var attempt = (await processing.TryClaimAsync(topic.Id, TimeSpan.FromMinutes(2)))!;
        await processing.PublishAsync(attempt, new("Prepared article.", "<b>*Plain title*</b>", disposition));
    }
    async Task Unthrottle() => await Sql("UPDATE TelegramNotificationState SET NotBefore=NULL; UPDATE TelegramCompletionDelivery SET RetryAt=NULL WHERE State='Pending'");
    await using (var owner = new TelegramInbox(mysql, settings.BotId))
    {
        await owner.Open(default); var ownerId = await owner.OwnerId(default);
        var retryTopic = await Incoming(200);
        var retry = (await processing.TryClaimAsync(retryTopic.Id, TimeSpan.FromMinutes(2)))!;
        await processing.RecordFailureAsync(retry, ProcessingError.ModelUnavailable, false, TimeSpan.Zero);
        Check(await Number("SELECT COUNT(*) FROM ProcessingCompletions") == 0, "internal retry produces no terminal event");
        var cancelled = (await processing.TryClaimAsync(retryTopic.Id, TimeSpan.FromMinutes(2)))!;
        var active = (await topics.GetAsync(retryTopic.Id))!;
        await processing.StopAsync(active.Id, active.Revision);
        try { await processing.PublishAsync(cancelled, new("Stale", "Stale", PreparationDisposition.Inbox)); throw new Exception("stale published"); } catch (ProcessingOwnershipException) { }
        Check(await Number("SELECT COUNT(*) FROM ProcessingCompletions") == 0, "cancellation and stale publication produce no event");
        // Pending intake bookkeeping, but durable authenticated origin already exists.
        await owner.Persist(Batch(Message(201, 201)), default);
        var early = await Incoming(201); await Complete(early);
        Check(await Number("SELECT COUNT(*) FROM TelegramUpdates WHERE UpdateId=201 AND TopicId IS NULL") == 1 && await Number("SELECT COUNT(*) FROM ProcessingCompletions") == 1, "completion commits before inbox Topic bookkeeping");
        var edited = (await topics.GetAsync(early.Id))!;
        await topics.SaveAsync(edited.Id, new(edited.Revision, edited.OriginalContent, "Changed after completion", edited.FinalContent));
        edited = (await topics.GetAsync(early.Id))!;
        await new CompositionService(mysql).MoveToFolderAsync(edited.Id, edited.Revision, SystemFolder.RawInput);
        await Complete(await Incoming(202), PreparationDisposition.Review);
        await Complete(await Incoming(203), PreparationDisposition.Duplicates);
        var failed = await Incoming(204); var failure = (await processing.TryClaimAsync(failed.Id, TimeSpan.FromMinutes(2)))!;
        await processing.RecordFailureAsync(failure, ProcessingError.ModelUnavailable, true, TimeSpan.Zero);
        await intake.Drain(owner, default); // Repeated delivery after terminal outcome.
        await notification.Drain(ownerId, default);
        Check(server.Sent.Count == 4 && server.Sent.All(x => !x.TryGetProperty("parse_mode", out _) && x.GetProperty("chat_id").GetInt64() == -100), "four terminal reports use originating chat and plain content");
        var texts = server.Sent.Select(x => x.GetProperty("text").GetString()!).ToArray();
        Check(new[] { "Inbox", "Review", "Duplicates", "Parsing Errors" }.All(f => texts.Any(t => t.EndsWith("Final location: " + f))) && texts.Any(t => t.StartsWith("<b>*Plain title*</b>\nFinal location: Inbox")), "title/location snapshots survive later edit and movement");
        Check(await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery WHERE State='Sent' AND ResponseMessageId IS NOT NULL AND ResponseChatId=-100") == 4, "successful response message and chat identities persisted");
        var sentBefore = server.SendCalls; await notification.Drain(ownerId, default);
        Check(server.SendCalls == sentBefore && await Number("SELECT COUNT(*) FROM ProcessingCompletions") == 4, "repeated update and event discovery cannot resend terminal reports");
        // A failed event insert must roll back publication as well.
        var atomic = await Incoming(205); var atomicAttempt = (await processing.TryClaimAsync(atomic.Id, TimeSpan.FromMinutes(2)))!;
        await Sql("CREATE TRIGGER reject_completion BEFORE INSERT ON ProcessingCompletions FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic event failure'");
        try { await processing.PublishAsync(atomicAttempt, new("Article", "Title", PreparationDisposition.Inbox)); throw new Exception("event failure ignored"); } catch (MySqlException) { }
        Check((await topics.GetAsync(atomic.Id))!.Location.Folder == SystemFolder.AiProcessing && (await topics.GetAsync(atomic.Id))!.FinalContent == "", "event storage failure rolls back publication fields and location");
        await Sql("DROP TRIGGER reject_completion");
        await processing.PublishAsync(atomicAttempt, new("Article", "Title", PreparationDisposition.Inbox));
        await Unthrottle(); server.SendModes.Enqueue("uncertain"); await notification.Drain(ownerId, default);
        Check(await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery WHERE State='Uncertain' AND Diagnostic='remote-outcome-unknown'") == 1, "malformed response after dispatch preserves uncertain outcome");
        sentBefore = server.SendCalls; await Unthrottle(); await notification.Drain(ownerId, default);
        Check(server.SendCalls == sentBefore, "uncertain remote acceptance is never blindly replayed");
        await Complete(await Incoming(206)); await Unthrottle(); server.SendModes.Enqueue("throttle"); await notification.Drain(ownerId, default);
        await Complete(await Incoming(207)); sentBefore = server.SendCalls; await notification.Drain(ownerId, default);
        Check(server.SendCalls == sentBefore && await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery WHERE State='Pending' AND Diagnostic='telegram-throttled' AND RetryAt>UTC_TIMESTAMP(6)") == 1, "retry_after persists and throttles other pending reports too");
        await Unthrottle(); await notification.Drain(ownerId, default);
        Check(await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery WHERE State='Sent'") == 6, "confirmed throttling safely retries after due time");
        await Complete(await Incoming(208)); await Unthrottle(); approvedNow.Clear(); sentBefore = server.SendCalls;
        await notification.Drain(ownerId, default);
        Check(server.SendCalls == sentBefore && await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery WHERE State='Unauthorized'") == 1, "sender removed from current explicit mapping cannot receive a report");
        approvedNow[42] = "editor-one";
        await Complete(await Incoming(209)); await Unthrottle(); server.SendModes.Enqueue("rejected"); await notification.Drain(ownerId, default);
        Check(await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery WHERE State='Rejected' AND Diagnostic='telegram-rejected'") == 1, "confirmed remote rejection distinct from ambiguous send");
        await Complete(await Incoming(210)); await Unthrottle(); server.SendModes.Enqueue("slow");
        sentBefore = server.SendCalls;
        using (var cancellation = new CancellationTokenSource())
        {
            var sending = notification.Drain(ownerId, cancellation.Token);
            await Wait(() => Task.FromResult(server.SendCalls > sentBefore)); cancellation.Cancel();
            try { await sending; } catch (OperationCanceledException) { }
        }
        Check(await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery WHERE State='Uncertain'") == 2, "cancellation after dispatch retains ambiguity without replay");
        await Complete(await Incoming(211)); await Unthrottle();
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel(); sentBefore = server.SendCalls;
            try { await notification.Drain(ownerId, cancellation.Token); } catch (OperationCanceledException) { }
            Check(server.SendCalls == sentBefore, "cancellation before delivery dispatch sends nothing");
        }
        // Simulate a process dying after durable Sending, with no locally persisted response.
        await Sql("INSERT INTO TelegramCompletionDelivery (AttemptId,BotId,State) SELECT AttemptId,123456,'Sending' FROM ProcessingCompletions WHERE SourceUniqueId='telegram:-100:211'");
    }
    await Unthrottle();
    // Restart the actual production host loop after event commit; no direct notification Drain call.
    await Complete(await Incoming(212));
    using (var stop = new CancellationTokenSource())
    {
        var running = intake.Run(stop.Token);
        await Wait(async () => await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery d JOIN ProcessingCompletions e ON e.AttemptId=d.AttemptId WHERE e.SourceUniqueId='telegram:-100:212' AND d.State='Sent'") == 1);
        Check(await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery WHERE State='Uncertain'") == 3, "restart quarantines interrupted Sending while delivering committed events");
        var before = server.SendCalls;
        server.SendModes.Enqueue("slow"); await Complete(await Incoming(213));
        server.PollBatches.Enqueue(Batch(Message(214, 214)));
        await Wait(async () => await Number("SELECT COUNT(*) FROM Topics WHERE SourceUniqueId='telegram:-100:214'") == 1 && server.SendCalls > before);
        Check(true, "production host polling and intake remain available during uncertain notification outcome");
        stop.Cancel(); try { await running; } catch (OperationCanceledException) { }
    }
    await using (var owner = new TelegramInbox(mysql, settings.BotId))
    {
        await owner.Open(default); var identity = await owner.OwnerId(default);
        await Complete(await Incoming(216)); await Unthrottle();
        await Sql("CREATE TRIGGER reject_response BEFORE UPDATE ON TelegramCompletionDelivery FOR EACH ROW BEGIN IF NEW.State='Sent' THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic response storage failure'; END IF; END");
        try { await notification.Drain(identity, default); throw new Exception("response persistence failure ignored"); } catch (MySqlException) { }
        Check(await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery WHERE State='Sending'") == 1, "failed successful-response persistence retains durable dispatch boundary");
        await Sql("DROP TRIGGER reject_response");
        var before = server.SendCalls; await notification.Drain(identity, default);
        Check(server.SendCalls == before && await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery WHERE State='Sending'") == 0, "local result-write failure is quarantined without replaying accepted message");
        try { await notification.Drain(identity + 1, default); throw new Exception("nonowner sent"); } catch (TelegramFailure) { }
        Check(server.SendCalls == before, "notification work requires current single-poller ownership");
    }
    var regenerate = await Find(212);
    await processing.RegenerateAsync(regenerate.Id, regenerate.Revision);
    await Complete((await topics.GetAsync(regenerate.Id))!);
    Check(await Number("SELECT COUNT(*) FROM ProcessingCompletions WHERE SourceUniqueId='telegram:-100:212'") == 2, "explicitly initiated later processing cycle captures its own terminal event");
    Check(diagnostics.All(d => d is "submission-retry" or "attachment-rejected" or "intake-retry" or "notification-retry"), "all intake and reporting diagnostics retain closed vocabulary");
    server.SendModes.Enqueue("transient");
    var transientReport = await api.Send(-100, "Synthetic report", default);
    Check(transientReport is { State: "Pending", Diagnostic: "telegram-rejected-retry", DelaySeconds: 5 }, "confirmed transient rejection is safe to retry without inventing a terminal processing outcome");
    Check(TelegramNotifications.Format("\0", "ParsingErrors").StartsWith("Untitled news") && TelegramNotifications.Format(new string('x', 499) + "😀", "Inbox").Length < 550,
        "plain report title bounds preserve fallback and Unicode boundary");
    count += await ReviewTests.Run(mysql, root, server, api);
    count += await MediaRoutingTests.Run(mysql, root, server, api);
    count += await RoutingTests.Run(mysql, root, server, api);
    count += await QueryTests.Run(mysql, root, server, api);
    if (Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_QDRANT") is { } qdrant)
        count += await HybridQueryTests.Run(mysql, root, server, api, new Uri(qdrant));
    else Console.WriteLine("SKIP Telegram hybrid integration: disposable Qdrant endpoint absent.");
    Console.WriteLine($"PASS {count} Telegram checks on actual MySQL and controlled HTTP server");
}
finally
{
    MySqlConnection.ClearAllPools(); await new MySqlCommand($"DROP DATABASE `{database}`", admin).ExecuteNonQueryAsync(); Directory.Delete(root, true);
}

sealed class ControlledTelegram : IAsyncDisposable
{
    internal const string Token = "123456:synthetic_private_token_123456";
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;
    public Uri Origin { get; }
    public long BotId { get; set; } = 123456;
    public ConcurrentQueue<JsonElement> PollBatches { get; } = new();
    public ConcurrentBag<long> Offsets { get; } = new();
    public ConcurrentBag<JsonElement> PollRequests { get; } = new();
    public ConcurrentBag<JsonElement> Answers { get; } = new();
    public ConcurrentBag<JsonElement> MarkupEdits { get; } = new();
    public ConcurrentQueue<string> AnswerModes { get; } = new();
    public ConcurrentQueue<string> EditModes { get; } = new();
    public ConcurrentDictionary<string, byte[]> MediaFiles { get; } = new();
    public ConcurrentBag<string> FileRequests { get; } = new();
    private int transient, sends, redirectHits;
    public ConcurrentQueue<string> SendModes { get; } = new();
    public ConcurrentBag<JsonElement> Sent { get; } = new();
    public int SendCalls => sends;
    public int RedirectTargetHits => redirectHits;
    public ControlledTelegram()
    {
        var port = new TcpListener(IPAddress.Loopback, 0); port.Start(); var number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        Origin = new Uri($"http://127.0.0.1:{number}/"); listener.Prefixes.Add(Origin.AbsoluteUri); listener.Start(); loop = Loop();
    }
    private async Task Loop()
    {
        try { while (!stop.IsCancellationRequested) { var context = await listener.GetContextAsync().WaitAsync(stop.Token); _ = Handle(context); } } catch (Exception) when (stop.IsCancellationRequested) { }
    }
    private async Task Handle(HttpListenerContext context)
    {
        try
        {
            var path = context.Request.Url!.AbsolutePath;
            if (!path.StartsWith("/bot" + Token + "/", StringComparison.Ordinal) && !path.StartsWith("/file/bot" + Token + "/", StringComparison.Ordinal))
            { if (path.EndsWith("redirect-target")) Interlocked.Increment(ref redirectHits); context.Response.StatusCode = 401; return; }
            object result;
            if (path.EndsWith("/getMe")) result = new { id = BotId, is_bot = true, username = "test_bot" };
            else if (path.EndsWith("/getUpdates"))
            {
                using var doc = await JsonDocument.ParseAsync(context.Request.InputStream);
                Offsets.Add(doc.RootElement.GetProperty("offset").GetInt64()); PollRequests.Add(doc.RootElement.Clone());
                if (PollBatches.TryDequeue(out var batch)) result = batch;
                else { await Task.Delay(300, stop.Token); result = Array.Empty<object>(); }
            }
            else if (path.EndsWith("/sendMessage"))
            {
                using var doc = await JsonDocument.ParseAsync(context.Request.InputStream);
                Sent.Add(doc.RootElement.Clone()); var id = Interlocked.Increment(ref sends);
                if (doc.RootElement.TryGetProperty("reply_markup", out var markup) && markup.ValueKind != JsonValueKind.Object)
                {
                    context.Response.StatusCode = 400;
                    await Write(new { ok = false, error_code = 400, description = "Bad Request: object expected as reply markup" }); return;
                }
                SendModes.TryDequeue(out var mode);
                if (mode == "slow") await Task.Delay(5000, stop.Token);
                if (mode == "uncertain") { await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("broken-response"), stop.Token); return; }
                if (mode == "throttle") { context.Response.StatusCode = 429; await Write(new { ok = false, error_code = 429, parameters = new { retry_after = 7 } }); return; }
                if (mode == "transient") { context.Response.StatusCode = 503; await Write(new { ok = false, error_code = 503, description = "SECRET_CONTENT" }); return; }
                if (mode == "rejected") { context.Response.StatusCode = 403; await Write(new { ok = false, error_code = 403, description = "SECRET_CONTENT" }); return; }
                result = new { message_id = id, chat = new { id = doc.RootElement.GetProperty("chat_id").GetInt64() } };
            }
            else if (path.EndsWith("/answerCallbackQuery") || path.EndsWith("/editMessageReplyMarkup"))
            {
                using var doc = await JsonDocument.ParseAsync(context.Request.InputStream);
                var answer = path.EndsWith("/answerCallbackQuery");
                (answer ? Answers : MarkupEdits).Add(doc.RootElement.Clone());
                (answer ? AnswerModes : EditModes).TryDequeue(out var mode);
                if (mode == "lost") { await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("broken-response"), stop.Token); return; }
                if (mode == "rejected") { context.Response.StatusCode = 400; await Write(new { ok = false, error_code = 400 }); return; }
                result = true;
            }
            else if (path.EndsWith("/getFile"))
            {
                using var doc = await JsonDocument.ParseAsync(context.Request.InputStream); var id = doc.RootElement.GetProperty("file_id").GetString()!;
                FileRequests.Add(id);
                result = new { file_path = id == "traversal" ? "../private" : "voice/" + id, file_size = MediaFiles.TryGetValue(id, out var mediaBytes) ? mediaBytes.Length : 14 };
            }
            else if (path.Contains("/file/"))
            {
                var id = path.Split('/')[^1];
                if (id == "redirect") { context.Response.StatusCode = 302; context.Response.RedirectLocation = new Uri(Origin, "redirect-target").ToString(); return; }
                if (id == "transient" && Interlocked.Increment(ref transient) == 1) { context.Response.StatusCode = 503; return; }
                if (id == "slow") await Task.Delay(500, stop.Token);
                if (id == "timeout") await Task.Delay(TimeSpan.FromSeconds(40), stop.Token);
                if (id == "oversize-stream")
                {
                    context.Response.SendChunked = true; var block = new byte[65536];
                    for (var i = 0; i < 322; i++) await context.Response.OutputStream.WriteAsync(block, stop.Token);
                    return;
                }
                var bytes = MediaFiles.TryGetValue(id, out var retainedBytes) ? retainedBytes : Encoding.UTF8.GetBytes(id == "image" ? "original-image" : "original-voice");
                await context.Response.OutputStream.WriteAsync(bytes, stop.Token); return;
            }
            else if (path.EndsWith("/oversize-json"))
            { var bytes = new byte[TelegramApi.JsonLimit + 1]; context.Response.ContentLength64 = bytes.Length; await context.Response.OutputStream.WriteAsync(bytes, stop.Token); return; }
            else if (path.EndsWith("/throttle"))
            { context.Response.StatusCode = 429; await Write(new { ok = false, parameters = new { retry_after = 7 }, description = "SECRET_CONTENT" }); return; }
            else if (path.EndsWith("/sensitive-error"))
            { context.Response.StatusCode = 500; await Write(new { ok = false, description = "SECRET_CONTENT " + path }); return; }
            else { if (path.Contains("send")) Interlocked.Increment(ref sends); Interlocked.Increment(ref redirectHits); context.Response.StatusCode = 404; return; }
            await Write(new { ok = true, result });
            async Task Write(object value) { var bytes = JsonSerializer.SerializeToUtf8Bytes(value); context.Response.ContentType = "application/json"; await context.Response.OutputStream.WriteAsync(bytes, stop.Token); }
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
        catch (IOException) { }
        catch (HttpListenerException) { }
        finally { context.Response.Close(); }
    }
    public async ValueTask DisposeAsync() { stop.Cancel(); listener.Close(); await loop; stop.Dispose(); }
}
