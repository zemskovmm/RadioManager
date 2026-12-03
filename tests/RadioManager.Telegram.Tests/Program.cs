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
    }
    await using var server = new ControlledTelegram();
    using var api = new TelegramApi(token, server.Origin);
    var settings = new TelegramSettings(token, 123456, mysql, root, new Dictionary<long, string> { [42] = "editor-one" }, new Uri("https://console.example.test"));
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
    const string originKey = "RadioManager__PublicOrigin";
    const string trustedOrigin = "https://console.example.test";
    valid[originKey] = trustedOrigin;
    var configuration = TelegramSettings.Read(valid.GetValueOrDefault);
    Check(configuration.Approved[42] == "editor-one" && configuration.PublicOrigin == new Uri(trustedOrigin), "independent Telegram identity and trusted presenter origin configuration");
    foreach (var key in valid.Keys)
    {
        var removed = valid[key]; valid[key] = null;
        try { TelegramSettings.Read(valid.GetValueOrDefault); throw new Exception("missing configuration accepted: " + key); }
        catch (ArgumentException) { Check(true, "missing configuration rejected: " + key); }
        valid[key] = removed;
    }
    foreach (var (kind, bad) in new[] { ("HTTP", "http://console.example.test"), ("path", "https://console.example.test/x"),
        ("credentials", "https://actor@console.example.test"), ("query", "https://console.example.test/?x"), ("fragment", "https://console.example.test/#x") })
    {
        valid[originKey] = bad;
        try { TelegramSettings.Read(valid.GetValueOrDefault); throw new Exception("invalid origin accepted: " + kind); }
        catch (ArgumentException ex) { Check(!ex.Message.Contains(bad, StringComparison.Ordinal), "invalid origin rejected without including supplied " + kind); }
    }
    valid[originKey] = trustedOrigin;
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
        await inbox.Persist(Batch(TelegramTestMessages.Tag(Message(1, 1, sender: 99, extra: image + ",\"forward_origin\":{\"type\":\"user\",\"sender_user\":{\"id\":42}}")), Message(2, 2, extra: ",\"sender_chat\":{\"id\":42}"), Message(3, 3, "a question about news"), Message(4, 4, "/add_news@other_bot story")), default);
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
        var parallel = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => intake.Handle(Message(900 + i, 9, extra: image), default)));
        Check(parallel[0].Topic is Guid raceId && parallel.All(r => r.Topic == raceId) && Directory.GetFiles(root).Length == 4 &&
            await Number($"SELECT COUNT(*) FROM TelegramSubmissionReceipts WHERE BotId=123456 AND ChatId=-100 AND MessageId=9 AND TopicId='{raceId}'") == 1, "concurrent intake deliveries use atomic shared uniqueness with no duplicate physical originals");
        var twoMembers = new Dictionary<long, string> { [42] = "editor-one", [43] = "editor-two" };
        var competingIntake = new TelegramIntake(settings, api, topics, currentUsers: () => twoMembers);
        await competingIntake.Initialize(default);
        var beforeConflict = server.FileRequests.Count;
        var conflicting = await competingIntake.Handle(Message(999, 5, sender: 43, extra: image, caption: original), default);
        Check(conflicting.Topic is null && server.FileRequests.Count == beforeConflict &&
            await Number($"SELECT COUNT(*) FROM TelegramSubmissionReceipts WHERE BotId=123456 AND ChatId=-100 AND MessageId=5 AND TopicId='{created.Id}'") == 1 &&
            (await Find(5)).Attachments.SequenceEqual(created.Attachments), "different approved sender cannot claim or overwrite an existing authenticated source");
        var checkpoint = await inbox.Offset(default);
        await Sql("CREATE TRIGGER reject_telegram BEFORE INSERT ON TelegramUpdates FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic persistence failure'");
        try { await inbox.Persist(Batch(Message(10, 10)), default); throw new Exception("trigger accepted"); } catch (MySqlException) { }
        Check(await inbox.Offset(default) == checkpoint && await Number("SELECT COUNT(*) FROM TelegramUpdates WHERE UpdateId=10") == 0, "failed update persistence cannot advance polling checkpoint");
        await Sql("DROP TRIGGER reject_telegram");
        await inbox.Persist(Batch(Message(10, 10, extra: ",\"voice\":{\"file_id\":\"voice\"}")), default);
        var attachmentRows = await Number("SELECT COUNT(*) FROM TopicAttachments");
        await Sql("CREATE TRIGGER reject_topic BEFORE INSERT ON TopicAttachments FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='private content synthetic failure'");
        await intake.Drain(inbox, default);
        Check(await inbox.Offset(default) == 11 && await Number("SELECT COUNT(*) FROM TelegramUpdates WHERE UpdateId=10 AND Outcome IS NULL AND Attempts=1") == 1, "attachment save failure retains retryable update behind the checkpoint");
        Check(await Number("SELECT COUNT(*) FROM Topics WHERE SourceUniqueId='telegram:-100:10'") == 0 &&
            await Number("SELECT COUNT(*) FROM TelegramOrigins WHERE SourceUniqueId='telegram:-100:10'") == 0 &&
            await Number("SELECT COUNT(*) FROM TelegramSubmissionReceipts WHERE BotId=123456 AND ChatId=-100 AND MessageId=10") == 0 &&
            await Number("SELECT COUNT(*) FROM TopicAttachments") == attachmentRows && TelegramTestMessages.Thread(server, -100, 10).Length == 0,
            "failed attachment metadata save publishes no Topic, origin, attachment reference or acceptance receipt");
        await Sql("DROP TRIGGER reject_topic");
    }
    await Sql("UPDATE TelegramUpdates SET RetryAt=NULL");
    await using (var restarted = new TelegramInbox(mysql, settings.BotId))
    {
        await restarted.Open(default); await intake.Drain(restarted, default);
        var recovered = await Find(10);
        Check(recovered.OriginalContent.Contains("story") && recovered.Attachments.Count == 1 && await restarted.Offset(default) == 11 &&
            await Number($"SELECT COUNT(*) FROM TelegramSubmissionReceipts WHERE BotId=123456 AND ChatId=-100 AND MessageId=10 AND TopicId='{recovered.Id}' AND State='Pending'") == 1,
            "restart resumes failed attachment save at the same checkpoint and commits its original and receipt together");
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
    // Reapply only the additive origin migration to one accepted durable update; keep other committed origins intact.
    await Sql("DELETE FROM TelegramOrigins WHERE SourceUniqueId='telegram:-100:5'; DELETE FROM SchemaVersions WHERE Version=7");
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
    async Task Complete(Topic topic, PreparationDisposition disposition = PreparationDisposition.Inbox, params Guid[] targets)
    {
        var attempt = (await processing.TryClaimAsync(topic.Id, TimeSpan.FromMinutes(2)))!;
        await processing.PublishAsync(attempt, new("Prepared article.", "<b>*Plain title*</b>", disposition, DuplicateTargetIds: targets));
    }
    Task<long> Receipt(long source, string condition) => Number($"SELECT COUNT(*) FROM TelegramSubmissionReceipts WHERE BotId=123456 AND ChatId=-100 AND MessageId={source} AND {condition}");
    Task<long> Delivery(Guid topicId, string condition) => Number($"SELECT COUNT(*) FROM TelegramCompletionDelivery d JOIN ProcessingCompletions e ON e.AttemptId=d.AttemptId WHERE d.BotId=123456 AND e.TopicId='{topicId}' AND {condition}");
    JsonElement[] Thread(long source) => TelegramTestMessages.Thread(server, -100, source);
    async Task Unthrottle() => await Sql("UPDATE TelegramNotificationState SET NotBefore=NULL WHERE BotId=123456");
    async Task Drain(long owner) { await Unthrottle(); await notification.Drain(owner, default); }
    async Task DrainUntil(long owner, Func<Task<bool>> condition, string label)
    {
        for (var i = 0; i < 20 && !await condition(); i++) await Drain(owner);
        if (!await condition()) throw new Exception("Delivery did not settle: " + label);
    }
    async Task SettleReceipt(long owner, long source)
    {
        await DrainUntil(owner, async () => await Receipt(source, "State='Sent'") == 1, "receipt " + source);
        Check(Thread(source) is [var receipt] && TelegramTestMessages.IsReceipt(receipt), "committed receipt precedes preparation/send failure injection: " + source);
    }
    async Task PreparedBridge(long identity, long source, string? headline, Func<long, JsonElement> update)
    {
        var bridgeUpdate = update(source);
        var original = bridgeUpdate.GetProperty("message").GetProperty("text").GetString();
        var bridgeId = (await intake.Handle(bridgeUpdate, default)).Topic!.Value;
        await SettleReceipt(identity, source);
        Check((await topics.GetAsync(bridgeId))!.Location.Folder == SystemFolder.RawInput, "acceptance is observable before the preparer even claims the source");
        var bridgeAttempt = (await processing.TryClaimAsync(bridgeId, TimeSpan.FromMinutes(2)))!;
        using var refusal = new ReadyLeadModelRefusal();
        using var modelDown = new HttpClient(refusal);
        using var prepare = new TextPreparationService(topics, processing, new TextSearchService(mysql), new WebSourceService(),
            new PreparationModelOptions(new Uri("https://model.invalid/v1/"), "synthetic", "fixture"),
            new TextPreparationOptions { MaximumModelAttempts = 1 }, modelTransport: modelDown);
        var prepared = await prepare.PrepareAsync(bridgeAttempt);
        var bridge = (await topics.GetAsync(bridgeId))!;
        Check(refusal.Calls > 0 && prepared.Error is null, "real preparer used the source fallback after a controlled model outage");
        Check(bridge.OriginalContent == original, "preparation keeps the exact routing tag and attribution in the original");
        Check(bridge.Title == headline,
            $"prepared headline must contain only the story, not its Telegram address; actual {JsonSerializer.Serialize(bridge.Title)}");
        if (headline is null)
        {
            Check(bridge.Location.Folder == SystemFolder.AiProcessing && !string.IsNullOrWhiteSpace(bridge.FinalContent) &&
                (await processing.GetDiagnosticsAsync(bridgeId))?.Stage == ProcessingStage.NeedsTitle,
                "an incomplete submission stays in Processing with its prepared text and no invented headline");
            await Drain(identity);
            Check(await Receipt(source, "State='Sent' AND ReadyAttemptId IS NULL") == 1 && Thread(source) is [var receipt] && TelegramTestMessages.IsReceipt(receipt),
                "a title hold keeps the acceptance receipt without earning or sending a ready reply");
        }
        else
        {
            Check(bridge.Location.Folder is SystemFolder.Inbox or SystemFolder.Review, "a titled fallback reaches a ready folder");
            await DrainUntil(identity, async () => await Delivery(bridgeId, "d.State='Sent'") == 1, "actual prepared bridge headline");
            var readyText = $"{headline}\nFinal location: {bridge.Location.Folder}\nOpen lead: https://console.example.test/?topic={bridgeId:D}";
            Check(Thread(source) is [var acceptedBridge, var readyBridge] && TelegramTestMessages.IsReceipt(acceptedBridge) &&
                TelegramTestMessages.IsThreadedPlain(readyBridge) && readyBridge.GetProperty("text").GetString() == readyText,
                "real preparer, committed outbox and HTTP serializer deliver the exact headline and protected link in order");
        }
        Check((await intake.Handle(update(source + 1), default)).Topic == bridgeId,
            "same chat/message with a changed update ID returns the same Topic");
        var before = server.SendCalls;
        await Drain(identity);
        Check(server.SendCalls == before && Thread(source).Length == (headline is null ? 1 : 2), "changed-update replay sends neither phase again");
    }
    await using (var owner = new TelegramInbox(mysql, settings.BotId))
    {
        await owner.Open(default); var ownerId = await owner.OwnerId(default);
        var retryTopic = await Incoming(200);
        var retry = (await processing.TryClaimAsync(retryTopic.Id, TimeSpan.FromMinutes(2)))!;
        await processing.RecordFailureAsync(retry, ProcessingError.ModelUnavailable, false, TimeSpan.Zero);
        Check(await Number($"SELECT COUNT(*) FROM ProcessingCompletions WHERE TopicId='{retryTopic.Id}'") == 0, "internal retry produces no terminal event");
        var cancelled = (await processing.TryClaimAsync(retryTopic.Id, TimeSpan.FromMinutes(2)))!;
        var active = (await topics.GetAsync(retryTopic.Id))!;
        await processing.StopAsync(active.Id, active.Revision);
        try { await processing.PublishAsync(cancelled, new("Stale", "Stale", PreparationDisposition.Inbox)); throw new Exception("stale published"); } catch (ProcessingOwnershipException) { }
        Check(await Number($"SELECT COUNT(*) FROM ProcessingCompletions WHERE TopicId='{retryTopic.Id}'") == 0, "cancellation and stale publication produce no event");
        await SettleReceipt(ownerId, 200);
        // Pending intake bookkeeping, but durable authenticated origin already exists.
        await owner.Persist(Batch(Message(201, 201)), default);
        var early = await Incoming(201); await Complete(early);
        Check(await Number("SELECT COUNT(*) FROM TelegramUpdates WHERE UpdateId=201 AND TopicId IS NULL") == 1 && await Number($"SELECT COUNT(*) FROM ProcessingCompletions WHERE TopicId='{early.Id}'") == 1, "completion commits before inbox Topic bookkeeping");
        var edited = (await topics.GetAsync(early.Id))!;
        await topics.SaveAsync(edited.Id, new(edited.Revision, edited.OriginalContent, "Changed after completion", edited.FinalContent));
        edited = (await topics.GetAsync(early.Id))!;
        await new CompositionService(mysql).MoveToFolderAsync(edited.Id, edited.Revision, SystemFolder.RawInput);
        var reviewTopic = await Incoming(202); await Complete(reviewTopic, PreparationDisposition.Review);
        var duplicate = await Incoming(203); await Complete(duplicate, PreparationDisposition.Duplicates, early.Id);
        var failed = await Incoming(204); var failure = (await processing.TryClaimAsync(failed.Id, TimeSpan.FromMinutes(2)))!;
        await processing.RecordFailureAsync(failure, ProcessingError.ModelUnavailable, true, TimeSpan.Zero);
        await intake.Drain(owner, default); // Repeated delivery after terminal outcome.
        await DrainUntil(ownerId, async () => await Delivery(early.Id, "d.State='Sent'") == 1 && await Delivery(reviewTopic.Id, "d.State='Sent'") == 1 &&
            await Receipt(203, "State='Sent'") == 1 && await Receipt(204, "State='Sent'") == 1, "initial submissions");
        foreach (var (folder, id, sourceMessage) in new[] { ("Inbox", early.Id, 201L), ("Review", reviewTopic.Id, 202L) })
        {
            var expected = $"<b>*Plain title*</b>\nFinal location: {folder}\nOpen lead: https://console.example.test/?topic={id:D}";
            var thread = Thread(sourceMessage);
            Check(thread is [var accepted, var ready] && TelegramTestMessages.IsReceipt(accepted) && TelegramTestMessages.IsThreadedPlain(ready) &&
                ready.GetProperty("text").GetString() == expected && !ready.TryGetProperty("reply_markup", out _),
                folder + " sends acceptance first, then immutable headline/folder and exact Topic link to the same original");
            Check(await Receipt(sourceMessage, $"TopicId='{id}' AND State='Sent' AND ResponseMessageId>0 AND ResponseChatId=-100") == 1 &&
                await Delivery(id, "d.State='Sent' AND d.ResponseMessageId>0 AND d.ResponseChatId=-100") == 1 &&
                await Number($"SELECT COUNT(*) FROM TelegramSubmissionReceipts s JOIN TelegramCompletionDelivery d ON d.AttemptId=s.ReadyAttemptId WHERE s.TopicId='{id}' AND s.ResponseMessageId<>d.ResponseMessageId") == 1,
                folder + " stores distinct returned identities with the ready attempt bound to this receipt and Topic");
        }
        foreach (var (folder, id, sourceMessage) in new[] { ("Duplicates", duplicate.Id, 203L), ("Parsing Errors", failed.Id, 204L) })
        {
            Check(Thread(sourceMessage) is [var receipt] && TelegramTestMessages.IsReceipt(receipt) &&
                !server.Sent.Any(x => x.GetProperty("text").GetString()!.Split('\n').Contains("Final location: " + folder)) &&
                await Number($"SELECT COUNT(*) FROM ProcessingCompletions WHERE TopicId='{id}' AND FinalFolder='{folder.Replace(" ", "")}'") == 1,
                folder + " keeps its terminal snapshot with no threaded or top-level follow-up");
        }
        var sentBefore = server.SendCalls; await Drain(ownerId);
        Check(server.SendCalls == sentBefore, "repeated outbox discovery sends neither phase again");
        var awaitingDecision = (await topics.GetAsync(reviewTopic.Id))!;
        Check(await Number($"SELECT COUNT(*) FROM ProcessingCompletions e JOIN TelegramReviewContexts r ON r.AttemptId=e.AttemptId WHERE e.TopicId='{reviewTopic.Id}'") == 0 &&
            awaitingDecision.Location.Folder == SystemFolder.Review, "fresh Review completion has no callback context and remains in Review without any sender action");
        await new CompositionService(mysql).MoveToFolderAsync(awaitingDecision.Id, awaitingDecision.Revision, SystemFolder.Inbox);
        await Drain(ownerId);
        Check((await topics.GetAsync(reviewTopic.Id))?.Location.Folder == SystemFolder.Inbox && Thread(202).Length == 2,
            "Web's editorial accept operation moves the same Review Topic without a third reply");
        var corrected = (await topics.GetAsync(failed.Id))!;
        await processing.RegenerateAsync(corrected.Id, corrected.Revision);
        await Complete((await topics.GetAsync(failed.Id))!);
        await DrainUntil(ownerId, async () => await Delivery(failed.Id, "d.State='Sent' AND e.FinalFolder='Inbox'") == 1, "first ready after correction");
        Check(Thread(204) is [var originalReceipt, var firstReady] && TelegramTestMessages.IsReceipt(originalReceipt) &&
            firstReady.GetProperty("text").GetString()!.EndsWith($"\nFinal location: Inbox\nOpen lead: https://console.example.test/?topic={failed.Id:D}"),
            "first Inbox outcome after Parsing Errors earns one ready reply without a second receipt");
        // A failed event insert must roll back publication as well.
        var atomic = await Incoming(205); var atomicAttempt = (await processing.TryClaimAsync(atomic.Id, TimeSpan.FromMinutes(2)))!;
        await SettleReceipt(ownerId, 205);
        await Sql("CREATE TRIGGER reject_completion BEFORE INSERT ON ProcessingCompletions FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic event failure'");
        try { await processing.PublishAsync(atomicAttempt, new("Article", "Title", PreparationDisposition.Inbox)); throw new Exception("event failure ignored"); } catch (MySqlException) { }
        Check((await topics.GetAsync(atomic.Id))!.Location.Folder == SystemFolder.AiProcessing && (await topics.GetAsync(atomic.Id))!.FinalContent == "", "event storage failure rolls back publication fields and location");
        await Sql("DROP TRIGGER reject_completion");
        await processing.PublishAsync(atomicAttempt, new("Article", "Title", PreparationDisposition.Inbox));
        server.SendModes.Enqueue("uncertain"); await Drain(ownerId);
        Check(await Delivery(atomic.Id, "d.State='Uncertain' AND d.Diagnostic='remote-outcome-unknown'") == 1 && Thread(205).Length == 2,
            "malformed response after ready dispatch preserves uncertain outcome for that attempt");
        sentBefore = server.SendCalls; await Drain(ownerId);
        Check(server.SendCalls == sentBefore, "uncertain ready response is never blindly replayed");

        var throttle = await Incoming(206); await Complete(throttle); // Ready is queued before the receipt has settled.
        server.SendModes.Enqueue("throttle"); await Drain(ownerId);
        Check(Thread(206) is [var throttledReceipt] && TelegramTestMessages.IsReceipt(throttledReceipt) &&
            await Receipt(206, "State='Pending' AND Diagnostic='telegram-throttled' AND RetryAt>UTC_TIMESTAMP(6)") == 1,
            "confirmed receipt throttling persists retry_after and does not send ready first");
        var other = await Incoming(207); await Complete(other);
        sentBefore = server.SendCalls; await notification.Drain(ownerId, default);
        Check(server.SendCalls == sentBefore && Thread(207).Length == 0, "receipt retry_after also throttles other pending sources");
        await Unthrottle(); await notification.Drain(ownerId, default);
        Check(Thread(206).Length == 1 && await Delivery(throttle.Id, "d.State='Sent'") == 0,
            "ready stays blocked by the pending receipt even when bot-wide pacing is cleared");
        await Sql("UPDATE TelegramSubmissionReceipts SET RetryAt=TIMESTAMPADD(SECOND,-1,UTC_TIMESTAMP(6)) WHERE BotId=123456 AND ChatId=-100 AND MessageId=206");
        await DrainUntil(ownerId, async () => await Delivery(throttle.Id, "d.State='Sent'") == 1 && await Delivery(other.Id, "d.State='Sent'") == 1, "retries after due time");
        Check(Thread(206) is [_, var retried, var readyAfterRetry] && TelegramTestMessages.IsReceipt(retried) &&
            readyAfterRetry.GetProperty("text").GetString()!.EndsWith($"/?topic={throttle.Id:D}") &&
            Thread(207) is [var otherReceipt, _] && TelegramTestMessages.IsReceipt(otherReceipt),
            "safe retry sends acceptance successfully before ready, independently for each source");

        var revoked = await Incoming(208); await SettleReceipt(ownerId, 208); await Complete(revoked);
        approvedNow.Clear(); sentBefore = server.SendCalls;
        await Drain(ownerId);
        Check(server.SendCalls == sentBefore && await Delivery(revoked.Id, "d.State='Unauthorized'") == 1, "sender removed from current explicit mapping cannot receive a ready reply");
        approvedNow[42] = "editor-one";
        await Drain(ownerId);
        Check(server.SendCalls == sentBefore, "reapproval does not revive a denied ready reply");

        var missing = await Incoming(209); await SettleReceipt(ownerId, 209); await Complete(missing);
        server.SendModes.Enqueue("missing-reply"); sentBefore = server.SendCalls;
        await Drain(ownerId); await Drain(ownerId);
        Check(await Delivery(missing.Id, "d.State='Rejected' AND d.Diagnostic='telegram-rejected'") == 1 &&
            server.SendCalls == sentBefore + 1 && Thread(209) is [_, var rejectedReply] && TelegramTestMessages.IsThreadedPlain(rejectedReply),
            "missing original is terminal rejection: no unthreaded retry or other destination");

        var slow = await Incoming(210); await SettleReceipt(ownerId, 210); await Complete(slow); await Unthrottle(); server.SendModes.Enqueue("slow");
        sentBefore = server.SendCalls;
        using (var cancellation = new CancellationTokenSource())
        {
            var sending = notification.Drain(ownerId, cancellation.Token);
            await Wait(() => Task.FromResult(Thread(210).Length == 2));
            await notification.Drain(ownerId, default);
            Check(server.SendCalls == sentBefore + 1 && await Delivery(slow.Id, "d.State='Sending'") == 1,
                "concurrent drain cannot resend or quarantine the active ready send");
            cancellation.Cancel();
            try { await sending; } catch (OperationCanceledException) { }
        }
        Check(await Delivery(slow.Id, "d.State='Uncertain'") == 1 && Thread(210).Length == 2, "cancellation after ready dispatch retains ambiguity without replay");
        var interrupted = await Incoming(211); await SettleReceipt(ownerId, 211); await Complete(interrupted); await Unthrottle();
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel(); sentBefore = server.SendCalls;
            try { await notification.Drain(ownerId, cancellation.Token); } catch (OperationCanceledException) { }
            Check(server.SendCalls == sentBefore && Thread(211).Length == 1, "cancellation before delivery dispatch sends nothing");
        }
        // Simulate a process dying after durable Sending, with no locally persisted response.
        await Sql($"INSERT INTO TelegramCompletionDelivery (AttemptId,BotId,State) SELECT AttemptId,123456,'Sending' FROM ProcessingCompletions WHERE TopicId='{interrupted.Id}' ON DUPLICATE KEY UPDATE State='Sending'");
    }
    await Unthrottle();
    // Restart the actual production host loop after event commit; no direct notification Drain call.
    await Complete(await Incoming(212));
    using (var stop = new CancellationTokenSource())
    {
        var running = intake.Run(stop.Token);
        await Wait(async () => await Number("SELECT COUNT(*) FROM TelegramCompletionDelivery d JOIN ProcessingCompletions e ON e.AttemptId=d.AttemptId WHERE e.SourceUniqueId='telegram:-100:212' AND d.State='Sent'") == 1);
        Check(await Delivery((await Find(211)).Id, "d.State='Uncertain'") == 1 && Thread(211).Length == 1 &&
            Thread(212) is [var restoredReceipt, var restoredReady] && TelegramTestMessages.IsReceipt(restoredReceipt) &&
            restoredReady.GetProperty("text").GetString()!.Contains($"/?topic={(await Find(212)).Id:D}"),
            "restart quarantines interrupted ready Sending and delivers another committed receipt then ready reply");
        // Force a slow acceptance and prove poll processing is independent of the send.
        server.SendModes.Enqueue("slow"); await Incoming(213);
        await Wait(() => Task.FromResult(Thread(213).Length == 1));
        server.PollBatches.Enqueue(Batch(Message(214, 214)));
        await Wait(async () => await Number("SELECT COUNT(*) FROM Topics WHERE SourceUniqueId='telegram:-100:214'") == 1);
        Check(await Receipt(213, "State='Sending'") == 1 && Thread(213).Length == 1,
            "production host polls and commits a new source while acceptance of another is in flight");
        stop.Cancel(); try { await running; } catch (OperationCanceledException) { }
    }
    await using (var owner = new TelegramInbox(mysql, settings.BotId))
    {
        await owner.Open(default); var identity = await owner.OwnerId(default);
        var responseWrite = await Incoming(216); await SettleReceipt(identity, 216); await Complete(responseWrite); await Unthrottle();
        await Sql("CREATE TRIGGER reject_response BEFORE UPDATE ON TelegramCompletionDelivery FOR EACH ROW BEGIN IF NEW.State='Sent' THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic response storage failure'; END IF; END");
        try { await notification.Drain(identity, default); throw new Exception("response persistence failure ignored"); } catch (MySqlException) { }
        Check(await Delivery(responseWrite.Id, "d.State='Sending'") == 1 && Thread(216).Length == 2, "failed successful-response persistence retains durable ready dispatch boundary");
        await Sql("DROP TRIGGER reject_response");
        var before = server.SendCalls; await notification.Drain(identity, default);
        Check(server.SendCalls == before && await Delivery(responseWrite.Id, "d.State='Uncertain'") == 1, "local result-write failure is quarantined without replaying accepted remote send");
        try { await notification.Drain(identity + 1, default); throw new Exception("nonowner sent"); } catch (TelegramFailure) { }
        Check(server.SendCalls == before, "notification work requires current single-poller ownership");

        var unknown = await Incoming(217); await Complete(unknown);
        server.SendModes.Enqueue("uncertain"); await Drain(identity);
        var unknownThread = Thread(217);
        Check(await Receipt(217, "State='Uncertain' AND ResponseMessageId IS NULL") == 1 && unknownThread.Length >= 1 &&
            TelegramTestMessages.IsReceipt(unknownThread[0]), "lost acceptance response is quarantined after the actual threaded request");
        await DrainUntil(identity, async () => await Delivery(unknown.Id, "d.State='Sent'") == 1, "ready after settled uncertain acceptance");
        await Drain(identity);
        Check(Thread(217) is [_, var ready] && ready.GetProperty("text").GetString()!.EndsWith($"/?topic={unknown.Id:D}"),
            "settled uncertain acceptance never retries but permits one ready attempt");

        var remapped = await Incoming(218); await Complete(remapped);
        var changedAfterClaim = false;
        var guarded = new TelegramNotifications(settings, api, () =>
        {
            using var c = new MySqlConnection(mysql); c.Open();
            using var claim = new MySqlCommand("SELECT COUNT(*) FROM TelegramSubmissionReceipts WHERE BotId=123456 AND ChatId=-100 AND MessageId=218 AND State='Sending'", c);
            changedAfterClaim |= Convert.ToInt32(claim.ExecuteScalar()) == 1;
            return changedAfterClaim ? new Dictionary<long, string> { [42] = "different-editor" } : approvedNow;
        });
        before = server.SendCalls;
        await Unthrottle(); await guarded.Drain(identity, default);
        await Drain(identity);
        Check(changedAfterClaim && await Receipt(218, "State='Unauthorized'") == 1 && await Delivery(remapped.Id, "d.State='Sent'") == 0 &&
            server.SendCalls == before && Thread(218).Length == 0,
            "authorization remapped after receipt claim prevents dispatch; restoring approval cannot revive receipt or ready");

        var regenerate = await Find(212);
        await processing.RegenerateAsync(regenerate.Id, regenerate.Revision);
        await Complete((await topics.GetAsync(regenerate.Id))!);
        before = server.SendCalls;
        await Drain(identity);
        Check(await Number($"SELECT COUNT(*) FROM ProcessingCompletions WHERE TopicId='{regenerate.Id}'") == 2 &&
            await Delivery(regenerate.Id, "d.State='Sent'") == 1 && server.SendCalls == before && Thread(212).Length == 2,
            "regeneration captures another terminal event but cannot send a third message");
    }
    Check(diagnostics.All(d => d is "submission-retry" or "attachment-rejected" or "intake-retry" or "notification-retry"), "all intake and reporting diagnostics retain closed vocabulary");
    server.SendModes.Enqueue("transient");
    var transientReport = await api.Send(-100, "Synthetic report", default);
    Check(transientReport is { State: "Pending", Diagnostic: "telegram-rejected-retry", DelaySeconds: 5 }, "confirmed transient rejection is safe to retry without inventing a terminal processing outcome");
    Check(TelegramNotifications.Format("\0", "ParsingErrors").StartsWith("Untitled news") && TelegramNotifications.Format(new string('x', 499) + "😀", "Inbox").Length < 550,
        "plain report title bounds preserve fallback and Unicode boundary");
    count += await ReviewTests.Run(mysql, root, server, api);
    count += await MediaRoutingTests.Run(mysql, root, server, api);
    count += await RoutingTests.Run(mysql, root);
    count += await QueryTests.Run(mysql, root);
    if (Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_QDRANT") is { } qdrant)
        count += await HybridQueryTests.Run(mysql, root, new Uri(qdrant));
    else Console.WriteLine("SKIP backend hybrid retrieval integration: disposable Qdrant endpoint absent.");
    await using (var owner = new TelegramInbox(mysql, settings.BotId))
    {
        await owner.Open(default);
        var identity = await owner.OwnerId(default);
        const string bridge = "Riverside bridge may reopen on Friday.";
        await PreparedBridge(identity, 88001, bridge, id => TelegramTestMessages.Tag(Message(id, 88001, bridge)));
        const string attributed = "According to @river_reporter, the footbridge may stay closed.";
        await PreparedBridge(identity, 88003, attributed, id => Message(id, 88003, "@test_bot " + attributed,
            extra: ",\"entities\":[{\"type\":\"mention\",\"offset\":0,\"length\":9}]"));
        const string footbridge = "The footbridge may stay closed";
        await PreparedBridge(identity, 88005, footbridge, id => TelegramTestMessages.Tag(Message(id, 88005, footbridge + ",")));
        const string ferry = "The ferry will sail Friday. Weather permitting.";
        await PreparedBridge(identity, 88007, ferry, id => TelegramTestMessages.Tag(Message(id, 88007, ferry)));
        await PreparedBridge(identity, 88009, footbridge, id => TelegramTestMessages.Tag(Message(id, 88009, footbridge)));
        const string credit = "The permit went to";
        await PreparedBridge(identity, 88011, credit + " @test_bot", id => TelegramTestMessages.Tag(Message(id, 88011, credit)));
        await PreparedBridge(identity, 88013, null, id => TelegramTestMessages.Tag(Message(id, 88013, "The council heard")));
        const string named = "The witness named Dr. @river_reporter";
        await PreparedBridge(identity, 88015, named, id => Message(id, 88015, "@test_bot " + named,
            extra: ",\"entities\":[{\"type\":\"mention\",\"offset\":0,\"length\":9}]"));
    }
    Console.WriteLine($"PASS {count} Telegram checks on actual MySQL and controlled HTTP server");
}
finally
{
    MySqlConnection.ClearAllPools(); await new MySqlCommand($"DROP DATABASE `{database}`", admin).ExecuteNonQueryAsync(); Directory.Delete(root, true);
}

sealed class ReadyLeadModelRefusal : HttpMessageHandler
{
    internal int Calls { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") });
    }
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
    public ConcurrentQueue<JsonElement> Sent { get; } = new();
    public Action<string>? BeforeFile { get; set; }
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
                Sent.Enqueue(doc.RootElement.Clone()); var id = Interlocked.Increment(ref sends);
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
                if (mode == "missing-reply") { context.Response.StatusCode = 400; await Write(new { ok = false, error_code = 400, description = "Bad Request: message to be replied not found" }); return; }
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
                FileRequests.Add(id); BeforeFile?.Invoke(id);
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
