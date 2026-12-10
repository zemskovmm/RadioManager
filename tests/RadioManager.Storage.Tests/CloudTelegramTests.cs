using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RadioManager.Backend;
using RadioManager.Storage;
using RadioManager.Telegram;

public static partial class CloudTelegramTests
{
    private const long Bot = 900;
    private const long Editor = 71;
    private const long Group = -100123;
    private const string Accepted = "Submission accepted.";
    private static readonly Uri PublicOrigin = new("https://console.example.test");
    private static readonly Dictionary<long, string> Users = new() { [Editor] = "editor" };
    private static readonly JsonSerializerOptions Wire = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static async Task RunAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        const string webEditor = "cloud-editor@example.test";
        var teamEditor = new CloudTeamAccessStore(workspace, new([webEditor], Users));
        var teamReader = new CloudTeamAccessStore(workspace, new([], Users));
        using var telegram = new TelegramHttp(); using var client = new HttpClient(telegram);
        var options = Options(Bot);
        using var runtime = new CloudTelegramRuntime(workspace, options, client, teamReader);
        var admission = new CloudTelegramUpdateStore(workspace, Bot, options.Username, teamReader);
        var topics = new CloudTopicService(workspace);
        var processing = new CloudProcessingService(workspace);

        Task Accept(long update, long message, string? text = null, long chat = Editor, string kind = "private", long sender = Editor,
            object? photo = null, string? caption = null, object? entities = null, object? captionEntities = null, object? reply = null,
            object? from = null, object? forward = null)
            => admission.AcceptAsync(Bot, update, Payload(update, message, text, chat, kind, sender, photo, caption, entities, captionEntities, reply, from, forward));
        Task Press(long update, string id, string data, long report) => admission.AcceptAsync(Bot, update, Callback(Bot, update, id, data, report));
        async Task<CloudTelegramDelivery?> Receipt(long message, long chat = Editor) => await (await workspace.ReadAsync())
            .GetAsync<CloudTelegramDelivery>(ReceiptKey(Bot, chat, message));
        async Task<CloudTelegramDelivery?> Report(Guid attempt) => await (await workspace.ReadAsync())
            .GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(Bot, attempt.ToString("D")));
        async Task<Topic> TopicFor(long message, long chat = Editor)
        {
            var row = (await (await workspace.ReadAsync()).ListAsync<CloudTopicRecord>("topic:")).Single(t => t.SourceUniqueId == Source(chat, message));
            return (await topics.GetAsync(row.Id))!;
        }
        async Task<ProcessingAttempt> Publish(Topic topic, string title, PreparationDisposition disposition, params Guid[] targets)
        {
            var attempt = (await processing.TryClaimAsync(topic.Id, TimeSpan.FromMinutes(2)))!;
            await processing.PublishAsync(attempt, new("Prepared article.", title, disposition, DuplicateTargetIds: targets));
            return attempt;
        }
        async Task Drain()
        {
            for (var i = 0; i < 8; i++)
            {
                await runtime.DrainAsync();
                if (!HasTelegramWake(await workspace.ReadAsync(), Bot)) return;
                await Task.Delay(1200);
            }
            throw new Exception("Controlled current-bot delivery did not settle within the drain budget.");
        }

        var photo = new[] { new { file_id = "photo", width = 24, height = 24, file_size = 3 } };
        var ownReply = new { message_id = 44, from = new { id = Bot, is_bot = true, username = options.Username } };
        var beforeAdmission = await workspace.ReadAsync();
        var beforeEnqueue = (await workspace.Queue.GetPropertiesAsync()).Value.ApproximateMessagesCount;
        await Accept(1, 1, "/add_news silent", Group, "supergroup");
        await Accept(101, 101, chat: Group, kind: "group", photo: photo, reply: ownReply);
        await Accept(102, 102, "@other_bot no", Group, "supergroup", entities: Mention(0, 10));
        await Accept(103, 103, "/add_news@radio_test_suffix no", Group, "group");
        await Accept(105, 105, "@radio_test outside entity", Group, "supergroup", entities: Mention(0, 999));
        await Accept(107, 107, "/add_news@radio_test Not an approved sender", Group, "supergroup", sender: 99);
        var ignored = await workspace.ReadAsync();
        check(ignored.Generation == beforeAdmission.Generation && !ignored.Keys("signal:telegram:").Any() &&
            (await workspace.Queue.GetPropertiesAsync()).Value.ApproximateMessagesCount == beforeEnqueue,
            "untagged groups including replies to this bot, bare commands, foreign bots and malformed tags create no retained work or queue notification");
        await Drain();
        check(telegram.FileRequests == 0 && telegram.Bodies.Count == 0, "ignored group media is neither fetched nor answered");

        var sawCommittedQuestion = false;
        telegram.BeforeSend = async (body, _) =>
        {
            if (!RepliesTo(body, Editor, 4)) return;
            var snapshot = await workspace.ReadAsync();
            var saved = (await snapshot.ListAsync<CloudTopicRecord>("topic:")).SingleOrDefault(t => t.SourceUniqueId == Source(Editor, 4));
            sawCommittedQuestion = saved is not null &&
                await snapshot.GetAsync<CloudLocationRecord>(CloudRecords.LocationKey(saved.Id)) is { Folder: SystemFolder.RawInput } &&
                await snapshot.GetAsync<CloudTelegramOrigin>(CloudTelegramRecords.OriginKey(Source(Editor, 4))) is { BotId: Bot, ChatId: Editor, SenderId: Editor, MessageId: 4 } &&
                await snapshot.GetAsync<CloudTelegramDelivery>(ReceiptKey(Bot, Editor, 4)) is { State: "Sending", SourceUniqueId: "telegram:71:4", ReadyAttemptId: null } &&
                !snapshot.Keys("completion:").Any();
        };
        await Accept(4, 4, "How many Inbox topics?");
        await Accept(104, 4, "How many Inbox topics?");
        await Drain();
        telegram.BeforeSend = null;
        var questionTopics = (await (await workspace.ReadAsync()).ListAsync<CloudTopicRecord>("topic:")).Where(t => t.SourceUniqueId == "telegram:71:4").ToArray();
        check(questionTopics is [{ OriginalContent: "How many Inbox topics?" }] &&
            (await topics.GetAsync(questionTopics[0].Id))?.Location.Folder == SystemFolder.RawInput &&
            telegram.Bodies.Select(Text).SequenceEqual(new[] { Accepted }) && IsReply(telegram.Bodies.Single(), Editor, 4, Accepted, keyboard: false),
            "private question replay saves one Raw Input lead and sends only the acceptance receipt before preparation");
        check(sawCommittedQuestion && await Receipt(4) is { State: "Sent", ResponseChatId: Editor, ResponseMessageId: > 0 },
            "the acceptance HTTP boundary sees the committed Topic, original origin and owned receipt before any preparation");

        await Accept(5, 5, "Maybe this", from: new { id = Editor, is_bot = false, first_name = "Éva", last_name = "D’Arcy", username = "nightdesk" });
        await Accept(2, 2, "/add_news First lead", from: new { id = Editor, is_bot = false, username = "nightdesk" },
            forward: new { type = "hidden_user", sender_user_name = "Forwarded Person", date = 1_700_000_000 });
        await Accept(2, 2, "/add_news altered delivery");
        await Accept(3, 2, "/add_news altered replay");
        using (var competitor = new CloudTelegramRuntime(workspace, options, client, teamReader))
            await Task.WhenAll(runtime.DrainAsync(), competitor.DrainAsync());
        await Drain();
        var subject = await TopicFor(2);
        check(subject.SenderLabel == "@nightdesk" && (await TopicFor(5)).SenderLabel == "@nightdesk" && (await TopicFor(4)).SenderLabel is null,
            "only the verified submitting username is visible, even with display or forwarded names");
        check(subject.OriginalContent == "/add_news First lead" && (await TopicFor(5)).OriginalContent == "Maybe this" &&
            Thread(telegram, Editor, 2) is [var first] && IsReply(first, Editor, 2, Accepted, keyboard: false) &&
            Thread(telegram, Editor, 5) is [var brief] && IsReply(brief, Editor, 5, Accepted, keyboard: false),
            "ordinary fragments and explicit submissions preserve originals; concurrent replay creates one receipt per source");
        check(!(await workspace.ReadAsync()).Keys("signal:telegram:").Any(), "completed intake retires Telegram wakes without deleting accepted history");

        await Accept(12, 12, photo: photo);
        await Accept(14, 14, "/add_news@radio_test Group lead", Group, "supergroup");
        await Accept(15, 15, chat: Group, kind: "group", photo: photo, caption: "📻 @radio_test local lead\nAttachment: see platypus.jpg", captionEntities: Mention(3, 11));
        await Accept(16, 16, "News from @radio_test", Group, "supergroup", entities: Mention(10, 11));
        await Drain();
        var image = await TopicFor(12);
        var captioned = await TopicFor(15, Group);
        var comparison = await new CloudSearchService(workspace).SimilarityCandidatesAsync(image.Id, "platypus", 25);
        check(comparison.Hits.Any(h => h.Material.TopicId == captioned.Id && h.Material.MatchedFields.Contains("original")),
            "a verbatim Telegram caption remains written evidence even when its last line resembles a historical JPEG label");
        check(string.IsNullOrEmpty(image.OriginalContent) && image.Location.Folder == SystemFolder.RawInput &&
            image.Attachments is [{ Kind: AttachmentKind.OriginalImage } attachment] && (await ReadBytes(workspace, attachment.Id)).SequenceEqual(telegram.FileBytes) &&
            Thread(telegram, Editor, 12) is [var photoReceipt] && IsReply(photoReceipt, Editor, 12, Accepted, keyboard: false),
            "captionless private photo publishes exact physical original bytes before sending a receipt, without an intake model");
        check((await TopicFor(14, Group)).OriginalContent == "/add_news@radio_test Group lead" &&
            (await TopicFor(15, Group)).Attachments is [{ Kind: AttachmentKind.OriginalImage }] &&
            (await TopicFor(16, Group)).OriginalContent == "News from @radio_test" && telegram.Downloads == 2 &&
            new long[] { 14, 15, 16 }.All(m => Thread(telegram, Group, m) is [var body] && IsReply(body, Group, m, Accepted, keyboard: false)),
            "own addressed command and exact text/caption mentions reach the group source, including a UTF-16 caption offset");

        await Accept(18, 18, photo: new[] { new { file_id = "oversized", width = 1, height = 1, file_size = int.MaxValue } });
        await Drain();
        var failed = await workspace.ReadAsync();
        check(await Receipt(18) is null && Thread(telegram, Editor, 18).Length == 0 && telegram.Downloads == 2 &&
            await failed.GetAsync<CloudTelegramOrigin>(CloudTelegramRecords.OriginKey(Source(Editor, 18))) is null &&
            !(await failed.ListAsync<CloudTopicRecord>("topic:")).Any(t => t.SourceUniqueId == Source(Editor, 18)),
            "a rejected physical original creates no partial Topic, origin or acceptance receipt");

        var duplicate = await Publish(subject, "Published title", PreparationDisposition.Duplicates, (await TopicFor(5)).Id);
        await Drain();
        var afterDuplicate = await workspace.ReadAsync();
        check(await afterDuplicate.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(duplicate.AttemptId)) is { FinalFolder: SystemFolder.Duplicates } &&
            await Report(duplicate.AttemptId) is null && await Receipt(2) is { ReadyAttemptId: null } && Thread(telegram, Editor, 2).Length == 1 &&
            !afterDuplicate.Keys("signal:delivery:" + duplicate.AttemptId.ToString("D")).Any(),
            "Duplicates preserves its completion snapshot without taking the first-ready slot or retaining a send wake");
        await processing.RegenerateAsync(subject.Id, (await topics.GetAsync(subject.Id))!.Revision);
        var parsing = (await processing.TryClaimAsync(subject.Id, TimeSpan.FromMinutes(2)))!;
        await processing.RecordFailureAsync(parsing, ProcessingError.InvalidResult, terminal: true, TimeSpan.Zero);
        await Drain();
        check(await (await workspace.ReadAsync()).GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(parsing.AttemptId)) is { FinalFolder: SystemFolder.ParsingErrors } &&
            await Report(parsing.AttemptId) is null && await Receipt(2) is { ReadyAttemptId: null } && Thread(telegram, Editor, 2).Length == 1,
            "Parsing Errors also preserves its completion snapshot without a ready notification");
        await processing.RetryAsync(subject.Id, (await topics.GetAsync(subject.Id))!.Revision);
        var review = await Publish(subject, "Published title", PreparationDisposition.Review);
        check(await Receipt(2) is { State: "Sent", ReadyAttemptId: var bound } && bound == review.AttemptId,
            "normal preparation publication reserves the first eligible attempt on the existing receipt in Storage");
        var wake = await (await workspace.ReadAsync()).GetAsync<CloudWorkSignal>("signal:delivery:" + review.AttemptId.ToString("D"));
        check(wake is { Kind: "delivery" } && wake.Id == review.AttemptId.ToString("D"),
            "publishing the first ready Telegram submission commits a delivery signal for that attempt");
        await Drain();
        var report = await Report(review.AttemptId);
        var ready = $"Published title\nFinal location: Review\nOpen lead: https://console.example.test/?topic={subject.Id:D}";
        var thread = Thread(telegram, Editor, 2);
        check(report is { State: "Sent", Text: "Published title\nFinal location: Review", Token: null, ResponseMessageId: > 0 } &&
            thread is [var acceptedBody, var readyBody] && IsReply(acceptedBody, Editor, 2, Accepted, keyboard: false) &&
            IsReply(readyBody, Editor, 2, ready, keyboard: false) &&
            await (await workspace.ReadAsync()).GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(review.AttemptId)) is { ReviewToken: null },
            "one acceptance then one button-free Review reply with exact headline, folder, protected Topic link and bound original message");

        var beforeReview = (await topics.GetAsync(subject.Id))!;
        var beforeSends = telegram.Bodies.Count;
        await Press(79, "fabricated-on-plain-report", "rv:" + Guid.NewGuid().ToString("N") + ":a", report!.ResponseMessageId!.Value);
        await Drain();
        check(await (await workspace.ReadAsync()).GetAsync<CloudTelegramUpdate>(UpdateKey(Bot, 79)) is { Outcome: "review-invalid" } &&
            (await topics.GetAsync(subject.Id)) is { Location.Folder: SystemFolder.Review } untouched && untouched.Revision == beforeReview.Revision,
            "a fabricated callback using the real plain Review reply ID alone cannot authorize an editorial action");
        var moved = await new CloudCompositionService(workspace).MoveToFolderAsync(subject.Id, beforeReview.Revision, SystemFolder.Inbox);
        await Drain();
        check(telegram.Bodies.Count == beforeSends, "Web's editorial accept operation moves the Review Topic without a third reply");

        // Historical controls remain actionable only for their exact delivered bot reply. Materialize the old wire
        // payload and capture the actual controlled response; the current sender never produces this payload.
        var legacyTopic = await TopicFor(5);
        var legacyAttempt = await Publish(legacyTopic, "Legacy Review title", PreparationDisposition.Review);
        var legacyToken = Guid.NewGuid().ToString("N");
        var action = "rv:" + legacyToken + ":a";
        using var legacyResponse = await client.PostAsJsonAsync("https://controlled-telegram.test/sendMessage", new
        {
            chat_id = Editor, text = $"Legacy Review title\nFinal location: Review\nOpen lead: https://console.example.test/?topic={legacyTopic.Id:D}",
            reply_parameters = new { message_id = 5, allow_sending_without_reply = false }, link_preview_options = new { is_disabled = true },
            reply_markup = new { inline_keyboard = new[] { new[] { new { text = "Accept news", callback_data = action },
                new { text = "Reject as duplicate", callback_data = "rv:" + legacyToken + ":r" } } } }
        });
        legacyResponse.EnsureSuccessStatusCode();
        var delivered = await legacyResponse.Content.ReadFromJsonAsync<JsonElement>();
        var legacyMessage = delivered.GetProperty("result").GetProperty("message_id").GetInt64();
        await workspace.MutateAsync(async (tx, ct) =>
        {
            var completionKey = CloudRecords.CompletionKey(legacyAttempt.AttemptId);
            var completion = (await tx.GetAsync<CloudCompletionRecord>(completionKey, ct))!;
            tx.Set(completionKey, completion with { ReviewToken = legacyToken });
            var id = legacyAttempt.AttemptId.ToString("D");
            tx.Set(CloudTelegramRecords.DeliveryKey(Bot, id), new CloudTelegramDelivery(id, Bot, "completion", Editor, Editor, "editor",
                "Legacy Review title\nFinal location: Review", legacyToken, completion.CreatedAtUtc)
            { State = "Sent", SourceUniqueId = legacyTopic.SourceUniqueId, ResponseChatId = Editor, ResponseMessageId = legacyMessage });
            tx.Delete("signal:delivery:" + id);
            return true;
        });
        var legacyRevision = (await topics.GetAsync(legacyTopic.Id))!.Revision;
        beforeSends = telegram.Bodies.Count;
        await Press(80, "original-is-not-report", action, 5); await Drain();
        check((await topics.GetAsync(legacyTopic.Id))?.Location.Folder == SystemFolder.Review,
            "Review controls cannot bind to the original user message instead of the returned bot message");
        await Press(81, "review", action, legacyMessage);
        await Press(82, "review", action, legacyMessage);
        await Press(83, "review-stale", "rv:" + legacyToken + ":r", legacyMessage);
        await Drain();
        var legacyMoved = (await topics.GetAsync(legacyTopic.Id))!;
        var inboxNews = await new CloudCompositionService(workspace).GetFolderAsync(SystemFolder.Inbox);
        var unnamed = inboxNews.Single(t => t.Id == subject.Id);
        check(inboxNews.Single(t => t.Id == legacyTopic.Id).SenderLabel == "@nightdesk" && unnamed.SenderLabel == "@nightdesk" &&
            unnamed.Source.Contains("internal user editor", StringComparison.Ordinal) && unnamed.Source.Contains("Forwarded Person", StringComparison.Ordinal),
            "Inbox displays only the submitting username, never the access mapping or forwarded name; Source remains intact");
        check(inboxNews.Single(t => t.Id == legacyTopic.Id).NewsDateUtc == DateTimeOffset.FromUnixTimeSeconds(1_700_000_005).UtcDateTime,
            "Inbox news date uses the original Telegram message date, not delayed preparation or Review acceptance");
        check(legacyMoved.Revision == legacyRevision + 1 && legacyMoved.Location.Folder == SystemFolder.Inbox && telegram.Callbacks > 0 && telegram.Bodies.Count == beforeSends,
            "authorized legacy Review Accept news moves exactly once; callback replay and stale Reject cannot reverse it or send a third message");
        var renamed = await topics.SaveAsync(subject.Id, new(moved.Revision, moved.OriginalContent, "Later headline", moved.FinalContent));
        await processing.RegenerateTextAndTitleAsync(subject.Id, renamed.Revision);
        var later = await Publish(subject, "Regenerated headline", PreparationDisposition.Inbox);
        await Accept(106, 2, "/add_news First lead"); await Drain();
        check((await topics.GetAsync(subject.Id))?.Title == "Regenerated headline" && await Report(later.AttemptId) is null && await Receipt(2) is { ReadyAttemptId: var retained } && retained == review.AttemptId &&
            telegram.Bodies.Count == beforeSends, "later preparations and Telegram replay never overwrite or resend the first ready notification");

        telegram.LoseNext = true;
        await Accept(20, 20, "Lost receipt response", from: new { id = Editor, is_bot = false, first_name = "team@example.test" }); await Drain();
        check(await Receipt(20) is { State: "Uncertain" } && Thread(telegram, Editor, 20).Length == 1,
            "missing acceptance reply is uncertain after one actual HTTP attempt");
        var uncertainSubject = await TopicFor(20);
        var uncertain = await Publish(uncertainSubject, "Lost ready response", PreparationDisposition.Inbox);
        var privateName = (await topics.GetAsync(uncertainSubject.Id))!;
        check(privateName.SenderLabel is null && privateName.Source.Contains("team@example.test", StringComparison.Ordinal),
            "an email supplied as a Telegram display name stays in Source, not in the Inbox byline projection");
        telegram.LoseNext = true;
        await Drain();
        using (var restarted = new CloudTelegramRuntime(workspace, options, client, teamReader))
        {
            await CloudTelegramRecovery.ReconcileAsync(workspace);
            await Accept(120, 20, "Lost receipt response"); await restarted.DrainAsync();
        }
        check(await Receipt(20) is { State: "Uncertain" } && await Report(uncertain.AttemptId) is { State: "Uncertain" } &&
            Thread(telegram, Editor, 20).Select(Text).SequenceEqual(new[] { Accepted, $"Lost ready response\nFinal location: Inbox\nOpen lead: https://console.example.test/?topic={uncertainSubject.Id:D}" }),
            "an uncertain receipt allows its independently due ready attempt, and restart never retries either uncertain phase");

        telegram.RejectNext = 403;
        await Accept(21, 21, "A confirmed forbidden reply"); await Drain();
        await Drain();
        check(await Receipt(21) is { State: "Rejected", Diagnostic: "telegram-rejected" } && Thread(telegram, Editor, 21).Length == 1,
            "terminal Telegram rejection of an acceptance is never retried");

        // Stop waiting for the HTTP response with an expired persisted owner, not by simulating a successful return value.
        telegram.BlockNext = true;
        await Accept(22, 22, "Late remote response");
        await Task.Delay(1200);
        var running = runtime.DrainAsync();
        try
        {
            await telegram.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var inFlight = (await Receipt(22))!;
            check(inFlight is { State: "Sending", Owner: not null }, "in-flight acceptance has a durable owner before remote confirmation");
            await workspace.MutateAsync((tx, _) =>
            {
                tx.Set(ReceiptKey(Bot, Editor, 22), inFlight with { LeaseUntilUtc = tx.UtcNowLowerBound.AddMinutes(-1) });
                return Task.FromResult(true);
            });
            await CloudTelegramRecovery.ReconcileAsync(workspace);
        }
        finally
        {
            telegram.Release.TrySetResult();
            try { await running; } catch (WorkspaceLeaseExpiredException) { }
        }
        check(await Receipt(22) is { State: "Uncertain", ResponseMessageId: null } && Thread(telegram, Editor, 22).Length == 1,
            "a late successful HTTP result cannot overwrite the reconciled expired send owner");

        await teamEditor.ChangeAsync(webEditor, "telegram", "72", "new-editor", grant: true);
        await Accept(64, 64, "Newly granted member", chat: 72, sender: 72); await Drain();
        check((await TopicFor(64, 72)).Source.Contains("internal user new-editor", StringComparison.Ordinal) && await Receipt(64, 72) is { State: "Sent", InternalUser: "new-editor" },
            "cloud admission and sender use a newly granted member's persisted internal name");
        telegram.BeforeDownload = async ct => { await teamEditor.ChangeAsync(webEditor, "telegram", "72", null, grant: false, ct); };
        await Accept(65, 65, chat: 72, sender: 72, photo: photo); await Drain();
        telegram.BeforeDownload = null;
        var afterRevokedDownload = await workspace.ReadAsync();
        check(await Receipt(65, 72) is null && Thread(telegram, 72, 65).Length == 0 &&
            await afterRevokedDownload.GetAsync<CloudTelegramOrigin>(CloudTelegramRecords.OriginKey(Source(72, 65))) is null &&
            !(await afterRevokedDownload.ListAsync<CloudTopicRecord>("topic:")).Any(t => t.SourceUniqueId == Source(72, 65)),
            "persistent revocation during media retrieval prevents publication and receipt despite downloaded bytes");

        // A real download can return after its source owner expires. Blob upload alone does not authorize a receipt.
        const long expiredMessage = 66;
        var beforeDownloads = telegram.Downloads;
        telegram.BeforeDownload = async stop =>
        {
            await workspace.MutateAsync(async (tx, ct) =>
            {
                var sourceKey = $"telegram-source:{Bot}:{Editor}:{expiredMessage}";
                var owner = (await tx.GetAsync<CloudTelegramSource>(sourceKey, ct))!;
                tx.Set(sourceKey, owner with { LeaseUntilUtc = tx.UtcNowLowerBound.AddMinutes(-1) });
                return true;
            }, stop);
        };
        try
        {
            await Accept(expiredMessage, expiredMessage, photo: photo);
            await runtime.DrainAsync();
        }
        finally { telegram.BeforeDownload = null; }
        var fenced = await workspace.ReadAsync();
        check(telegram.Downloads == beforeDownloads + 1 && await Receipt(expiredMessage) is null &&
            Thread(telegram, Editor, expiredMessage).Length == 0 &&
            await fenced.GetAsync<CloudTelegramOrigin>(CloudTelegramRecords.OriginKey(Source(Editor, expiredMessage))) is null &&
            !(await fenced.ListAsync<CloudTopicRecord>("topic:")).Any(t => t.SourceUniqueId == Source(Editor, expiredMessage)),
            "an expired source owner cannot publish downloaded data or send a receipt when its Storage commit is fenced");
        using (var fresh = new CloudTelegramRuntime(workspace, options, client, teamReader)) await fresh.DrainAsync();
        await Drain();
        check((await TopicFor(expiredMessage)).Attachments.Count == 1 && await Receipt(expiredMessage) is { State: "Sent" } &&
            Thread(telegram, Editor, expiredMessage).Length == 1,
            "a fresh source owner can retry that same submission and issue the sole receipt after publication");

        await RevocationAndBindingAsync(workspace, runtime, telegram, teamEditor, webEditor, check);
        await RecoveryCoverageAsync(workspace, check);
        await LegacyReadyChronologyAsync(workspace, check);
        await MalformedLegacyAttemptsAsync(check);
    }

    private static async Task RevocationAndBindingAsync(AzureWorkspace workspace, CloudTelegramRuntime runtime, TelegramHttp telegram,
        CloudTeamAccessStore editor, string webEditor, Action<bool, string> check)
    {
        const long revoking = 53;
        telegram.RejectNext = 429;
        await runtime.AcceptAsync(Bot, revoking, Payload(revoking, revoking, "Saved before revocation"));
        var key = ReceiptKey(Bot, Editor, revoking);
        var snapshot = await workspace.ReadAsync();
        for (var i = 0; i < 4; i++)
        {
            await runtime.DrainAsync();
            snapshot = await workspace.ReadAsync();
            if (await snapshot.GetAsync<CloudTelegramDelivery>(key) is { Diagnostic: "telegram-throttled" }) break;
            await Task.Delay(1200); // A previous send may still own the ordinary one-second pacing window.
        }
        check(await snapshot.GetAsync<CloudTelegramDelivery>(key) is { State: "Pending", RetryAtUtc: not null, Diagnostic: "telegram-throttled" },
            "confirmed throttle leaves the current sender's real receipt pending before revocation");
        var saved = (await snapshot.ListAsync<CloudTopicRecord>("topic:")).Single(t => t.SourceUniqueId == Source(Editor, revoking));
        var processing = new CloudProcessingService(workspace);
        var ready = (await processing.TryClaimAsync(saved.Id, TimeSpan.FromMinutes(2)))!;
        await processing.PublishAsync(ready, new("Prepared despite sender loss.", "Saved before revocation", PreparationDisposition.Inbox));
        await runtime.AcceptAsync(Bot, 54, Payload(54, 54, "Queued before revocation"));
        await editor.ChangeAsync(webEditor, "telegram", "71", null, grant: false);
        await runtime.AcceptAsync(Bot, 55, Payload(55, 55, "Sent by a revoked member"));
        await workspace.MutateAsync(async (tx, ct) =>
        {
            var receipt = (await tx.GetAsync<CloudTelegramDelivery>(key, ct))!;
            tx.Set(key, receipt with { RetryAtUtc = tx.UtcNowLowerBound.AddMinutes(-1) });
            tx.Set($"telegram-pacing:{Bot}", new CloudTelegramPacing(tx.UtcNowLowerBound.AddMinutes(-1)));
            return true;
        });
        var before = telegram.Bodies.Count;
        await runtime.DrainAsync();
        var denied = await workspace.ReadAsync();
        var reportKey = CloudTelegramRecords.DeliveryKey(Bot, ready.AttemptId.ToString("D"));
        check(await denied.GetAsync<CloudTelegramUpdate>(UpdateKey(Bot, 54)) is { Outcome: "unauthorized-or-unsupported" } &&
            await denied.GetAsync<CloudTelegramUpdate>(UpdateKey(Bot, 55)) is null &&
            await denied.GetAsync<CloudTelegramDelivery>(key) is { State: "Denied" } &&
            await denied.GetAsync<CloudTelegramDelivery>(reportKey) is not { State: "Pending" or "Sent" } && telegram.Bodies.Count == before,
            "a revoked sender cannot enqueue new work, complete previously queued intake or receive either pending phase");
        await editor.ChangeAsync(webEditor, "telegram", "71", "editor", grant: true);
        await runtime.DrainAsync();
        check(telegram.Bodies.Count == before && !(await workspace.ReadAsync()).Keys(Signal(reportKey)).Any(),
            "reapproval cannot reopen the denied ready binding or receipt");

        // Both users are currently approved. An otherwise sendable receipt still fails its immutable chat/sender binding.
        await editor.ChangeAsync(webEditor, "telegram", "72", "new-editor", grant: true);
        var forgedKey = ReceiptKey(Bot, Editor, 56);
        await workspace.MutateAsync((tx, _) =>
        {
            const string source = "telegram:71:56";
            tx.Set(CloudTelegramRecords.OriginKey(source), new CloudTelegramOrigin(source, Bot, Editor, 56, Editor, "editor"));
            tx.Set(forgedKey, new CloudTelegramDelivery(CloudTelegramRecords.AcceptedId(Bot, Editor, 56), Bot, "accepted", 72, 72, "new-editor", Accepted, null, tx.UtcNow) { SourceUniqueId = source });
            CloudRecords.Signal(tx, "telegram", forgedKey);
            return Task.FromResult(true);
        });
        await runtime.DrainAsync();
        var fenced = await workspace.ReadAsync();
        check(await fenced.GetAsync<CloudTelegramDelivery>(forgedKey) is { State: "Rejected" } && !fenced.Keys(Signal(forgedKey)).Any() && telegram.Bodies.Count == before,
            "an authorized but cross-chat/cross-sender outbox row is terminally rejected without HTTP or another wake");

        // A matching origin and outbox key are not evidence that a Topic was ever saved.
        var orphanKey = ReceiptKey(Bot, Editor, 57);
        await workspace.MutateAsync((tx, _) =>
        {
            var source = Source(Editor, 57);
            tx.Set(CloudTelegramRecords.OriginKey(source), new CloudTelegramOrigin(source, Bot, Editor, 57, Editor, "editor"));
            tx.Set(orphanKey, new CloudTelegramDelivery(CloudTelegramRecords.AcceptedId(Bot, Editor, 57), Bot, "accepted", Editor, Editor,
                "editor", Accepted, null, tx.UtcNow) { SourceUniqueId = source });
            CloudRecords.Signal(tx, "telegram", orphanKey);
            return Task.FromResult(true);
        });
        await runtime.DrainAsync();
        var orphan = await workspace.ReadAsync();
        check(await orphan.GetAsync<CloudTelegramDelivery>(orphanKey) is { State: "Rejected" } && !orphan.Keys(Signal(orphanKey)).Any() && telegram.Bodies.Count == before,
            "no acceptance reply or retained wake without the matching committed Topic");
    }

    private static async Task RecoveryCoverageAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        const long bot = 901, legacyBot = 903, expiredBot = 902;
        const long committedMessage = 600;
        var payload = Payload(501, 501, "Current unprocessed update");
        var topicId = Guid.NewGuid();
        var legacySource = Source(Editor, committedMessage);
        var oldReady = Guid.NewGuid(); var oldDuplicate = Guid.NewGuid(); var oldFailure = Guid.NewGuid();
        var waiting = Guid.NewGuid(); var alreadyAttempted = Guid.NewGuid();
        string ReadyKey(Guid id) => CloudTelegramRecords.DeliveryKey(legacyBot, id.ToString("D"));
        string LegacyDelivery(string id) => CloudTelegramRecords.DeliveryKey(legacyBot, id);
        string SourceKey(long message) => $"telegram-source:{bot}:{Editor}:{message}";
        string HistoryKey(long message) => $"telegram-source:{legacyBot}:{Editor}:{message}";
        var ignoredSourceKey = $"telegram-source:{legacyBot}:{Group}:603";
        var ignoredPayload = Payload(603, 603, null, Group, "supergroup", photo: new[] { new { file_id = "no-download", width = 1, height = 1 } },
            reply: new { message_id = 44, from = new { id = legacyBot, is_bot = true } });
        var mediaPayload = Payload(604, 604, null, photo: new[] { new { file_id = "staged", width = 1, height = 1 } });
        var expiredPayload = Payload(605, 605, null, photo: new[] { new { file_id = "expired", width = 1, height = 1 } });
        var mediaBytes = new byte[] { 4, 5, 6 };
        var attachmentId = Guid.NewGuid();
        var stored = await workspace.UploadAttachmentAsync(attachmentId, new MemoryStream(mediaBytes, writable: false));
        AttachmentInfo original = new(attachmentId, "image.jpg", "image/jpeg", AttachmentKind.OriginalImage, stored.ByteLength, stored.Sha256);
        var seeded = await workspace.MutateAsync((tx, _) =>
        {
            var past = tx.UtcNowLowerBound.AddMinutes(-10); var future = tx.UtcNow.AddHours(2);
            CloudTelegramSource Row(long id) { var p = Payload(id, id, "Retained source payload"); return new(SourceKey(id), bot, Editor, id, Editor, "editor", p, CloudTelegramRecords.Hash(p), Guid.NewGuid().ToString("N"), past); }
            CloudTelegramSource History(long id, string p) => new(HistoryKey(id), legacyBot, Editor, id, Editor, "editor", p, CloudTelegramRecords.Hash(p), Guid.NewGuid().ToString("N"), past);
            var rows = new[]
            {
                Row(502) with { RetryAtUtc = future },
                Row(503) with { State = "Working", Owner = "active-source", LeaseUntilUtc = future },
                Row(504) with { State = "Done", Outcome = "persisted" },
                Row(505) with { State = "Denied", Outcome = "routing-unauthorized" },
                Row(506) with { State = "Uncertain", Outcome = "unknown" }
            };
            foreach (var row in rows)
            {
                tx.Set(row.Key, row);
                tx.Set(UpdateKey(bot, row.MessageId), new CloudTelegramUpdate(bot, row.MessageId, row.Payload, row.PayloadHash, past));
                CloudRecords.Signal(tx, "telegram", row.Key); CloudRecords.Signal(tx, "telegram", UpdateKey(bot, row.MessageId));
            }
            tx.Set(UpdateKey(bot, 501), new CloudTelegramUpdate(bot, 501, payload, CloudTelegramRecords.Hash(payload), past));
            var decline = History(601, Payload(601, 601, "Historically declined")) with { State = "Done", Route = "ambiguous", Decision = "declined", Outcome = "clarification-declined" };
            var query = History(602, Payload(602, 602, "Historically answered as a query")) with { State = "Done", Route = "query", Answer = "Legacy answer", Outcome = "query-pending" };
            var clarify = History(606, Payload(606, 606, "Historically waiting for an answer")) with { State = "Done", Route = "ambiguous", Outcome = "clarification-pending" };
            foreach (var row in new[] { decline, query, clarify })
            {
                tx.Set(row.Key, row);
                tx.Set(UpdateKey(legacyBot, row.MessageId), new CloudTelegramUpdate(legacyBot, row.MessageId, row.Payload, row.PayloadHash, past) { Outcome = row.Outcome });
                CloudRecords.Signal(tx, "telegram", row.Key); CloudRecords.Signal(tx, "telegram", UpdateKey(legacyBot, row.MessageId));
            }
            tx.Set(ignoredSourceKey, History(603, ignoredPayload) with { Key = ignoredSourceKey, ChatId = Group });
            tx.Set(HistoryKey(604), History(604, mediaPayload) with { DirectSubmission = true, State = "Working", Owner = "interrupted-media", LeaseUntilUtc = past });
            tx.Set(HistoryKey(605), History(605, expiredPayload) with { DirectSubmission = true });
            tx.Set(HistoryKey(607), History(607, Payload(607, 607, "Interrupted former classifier")) with
                { State = "Working", Owner = "interrupted-model", LeaseUntilUtc = past, ModelWorkStarted = "classifier" });
            tx.Set(HistoryKey(608), History(608, Payload(608, 608, "Already confirmed before cutover")) with
                { Route = "ambiguous", Decision = "confirmed" });
            tx.Set($"telegram-media:{legacyBot}:{Editor}:604", new CloudTelegramMediaRecord(CloudTelegramRecords.Hash(mediaPayload), past, [original]));
            tx.Set($"telegram-media:{legacyBot}:{Editor}:605", new CloudTelegramMediaRecord(CloudTelegramRecords.Hash(expiredPayload), past.AddHours(-25), [original]));
            var retained = new[]
            {
                new CloudTelegramDelivery("active", bot, "accepted", Editor, Editor, "editor", Accepted, null, past) { State = "Sending", Owner = "active-send", LeaseUntilUtc = future },
                new CloudTelegramDelivery("retry", bot, "accepted", Editor, Editor, "editor", Accepted, null, past) { RetryAtUtc = future.AddHours(1) },
                new CloudTelegramDelivery("expired", expiredBot, "accepted", Editor, Editor, "editor", Accepted, null, past) { State = "Sending", Owner = "expired-send", LeaseUntilUtc = past },
                new CloudTelegramDelivery("old-query", legacyBot, "query", Editor, Editor, "editor", "Legacy answer", null, past),
                new CloudTelegramDelivery("old-clarify", legacyBot, "clarification", Editor, Editor, "editor", "Is this news?", clarify.Token, past),
                new CloudTelegramDelivery("already-sent", legacyBot, "clarification", Editor, Editor, "editor", "Old delivered question", decline.Token, past) { State = "Sent", ResponseChatId = Editor, ResponseMessageId = 44 },
                new CloudTelegramDelivery("denied", legacyBot, "query", Editor, Editor, "editor", "denied", null, past) { State = "Denied" },
                new CloudTelegramDelivery("uncertain", legacyBot, "query", Editor, Editor, "editor", "uncertain", null, past) { State = "Uncertain" },
                new CloudTelegramDelivery("rejected", legacyBot, "query", Editor, Editor, "editor", "rejected", null, past) { State = "Rejected" }
            };
            foreach (var send in retained)
            {
                var key = CloudTelegramRecords.DeliveryKey(send.BotId, send.Id);
                tx.Set(key, send); CloudRecords.Signal(tx, "telegram", key);
            }
            tx.Set($"telegram-pacing:{bot}", new CloudTelegramPacing(past, "active-send", future));
            tx.Set($"telegram-pacing:{expiredBot}", new CloudTelegramPacing(past, "expired-send", past));
            tx.Set(CloudTelegramRecords.OriginKey(legacySource), new CloudTelegramOrigin(legacySource, legacyBot, Editor, committedMessage, Editor, "editor"));
            tx.Set(CloudRecords.TopicKey(topicId), new CloudTopicRecord(topicId, "retained original", "Recovered title", "Prepared", "Telegram", legacySource, 1, []));
            tx.Set(CloudRecords.LocationKey(topicId), new CloudLocationRecord(topicId, SystemFolder.Inbox, null, null));
            tx.Set("source:" + CloudTelegramRecords.Hash(legacySource), new CloudSourceRecord(legacySource, topicId));
            foreach (var (id, folder) in new[] { (oldReady, SystemFolder.Inbox), (oldDuplicate, SystemFolder.Duplicates), (oldFailure, SystemFolder.ParsingErrors) })
            {
                tx.Set(CloudRecords.CompletionKey(id), new CloudCompletionRecord(id, topicId, legacySource, "Recovered title", folder, past, null, 1));
                CloudRecords.Signal(tx, "delivery", id.ToString("D"));
            }
            tx.Set(ReadyKey(oldFailure), new CloudTelegramDelivery(oldFailure.ToString("D"), legacyBot, "completion", Editor, Editor, "editor", "Old failure report", null, past));
            CloudRecords.Signal(tx, "telegram", ReadyKey(oldFailure));

            // Older workers could complete two ready attempts for one submission while its first send waited.
            var secondId = Guid.NewGuid(); var secondSource = Source(Editor, 609);
            CloudRecords.SetTopic(tx, new Topic(secondId, "Historical news", "Historical title", "Prepared", "Telegram", secondSource, 3, new(SystemFolder.Inbox, null, null), []));
            tx.Set("source:" + CloudTelegramRecords.Hash(secondSource), new CloudSourceRecord(secondSource, secondId));
            tx.Set(CloudTelegramRecords.OriginKey(secondSource), new CloudTelegramOrigin(secondSource, legacyBot, Editor, 609, Editor, "editor"));
            foreach (var (id, revision, state) in new[] { (waiting, 1, "Pending"), (alreadyAttempted, 3, "Uncertain") })
            {
                tx.Set(CloudRecords.CompletionKey(id), new CloudCompletionRecord(id, secondId, secondSource, "Historical title", SystemFolder.Inbox, past, null, revision));
                tx.Set(ReadyKey(id), new CloudTelegramDelivery(id.ToString("D"), legacyBot, "completion", Editor, Editor, "editor", "Historical title", null, past) { State = state });
            }
            CloudRecords.Signal(tx, "telegram", ReadyKey(waiting));
            CloudRecords.Signal(tx, "delivery", "unrelated-completion");
            CloudRecords.Signal(tx, "prepare", "unrelated-preparation"); CloudRecords.Signal(tx, "telegram", bot.ToString());
            CloudRecords.Signal(tx, "telegram", $"telegram-send:{bot}:missing");
            return Task.FromResult((Rows: rows, History: new[] { decline, query, clarify }, Deliveries: retained));
        });
        await CloudTelegramRecovery.ReconcileAsync(workspace);
        var snapshot = await workspace.ReadAsync();
        check(await snapshot.GetAsync<CloudTelegramDelivery>(ReadyKey(waiting)) is { State: "Rejected" } &&
            await snapshot.GetAsync<CloudTelegramDelivery>(ReadyKey(alreadyAttempted)) is { State: "Uncertain" } &&
            !snapshot.Keys(Signal(ReadyKey(waiting))).Any(), "a later historical ready send with unknown outcome suppresses an earlier pending reply on restart");
        check(await snapshot.GetAsync<CloudWorkSignal>(Signal(UpdateKey(bot, 501))) is { Kind: "telegram" } &&
            await snapshot.GetAsync<CloudTelegramUpdate>(UpdateKey(bot, 501)) is { } committed && committed.Payload == payload &&
            await snapshot.GetAsync<CloudTelegramSource>(HistoryKey(604)) is { State: "Pending", Owner: null } && snapshot.Keys(Signal(HistoryKey(604))).Any(),
            "credential-free recovery restores exact accepted bytes and an expired media source's missing wake");
        check(await snapshot.GetAsync<CloudTelegramSource>(SourceKey(503)) == seeded.Rows[1] &&
            (await snapshot.GetAsync<CloudWorkSignal>(Signal(SourceKey(503))))?.DueAtUtc == seeded.Rows[1].LeaseUntilUtc &&
            (await snapshot.GetAsync<CloudWorkSignal>(Signal(UpdateKey(bot, 503))))?.DueAtUtc == seeded.Rows[1].LeaseUntilUtc &&
            (await snapshot.GetAsync<CloudWorkSignal>(Signal(SourceKey(502))))?.DueAtUtc == seeded.Rows[0].RetryAtUtc &&
            (await snapshot.GetAsync<CloudWorkSignal>(Signal(UpdateKey(bot, 502))))?.DueAtUtc == seeded.Rows[0].RetryAtUtc,
            "owned and retrying sources preserve exact owners and durable lower-bound wake deadlines");
        foreach (var row in seeded.Rows.Skip(2))
            check(!snapshot.Keys(Signal(row.Key)).Any() && !snapshot.Keys(Signal(UpdateKey(bot, row.MessageId))).Any() &&
                await snapshot.GetAsync<CloudTelegramUpdate>(UpdateKey(bot, row.MessageId)) is { Outcome: not null } saved && saved.Payload == row.Payload,
                "terminal source retires only its own wakes and preserves accepted original bytes: " + row.MessageId);
        check(!snapshot.Keys($"signal:telegram:{bot}").Any() && !snapshot.Keys(Signal($"telegram-send:{bot}:missing")).Any(),
            "legacy bot-wide and orphan Telegram wake hints retire");
        check(await snapshot.GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(expiredBot, "expired")) is { State: "Uncertain", Owner: null } &&
            !snapshot.Keys(Signal(CloudTelegramRecords.DeliveryKey(expiredBot, "expired"))).Any() &&
            await snapshot.GetAsync<CloudTelegramDelivery>(CloudTelegramRecords.DeliveryKey(bot, "active")) == seeded.Deliveries[0] &&
            (await snapshot.GetAsync<CloudTelegramPacing>($"telegram-pacing:{bot}"))?.Owner == "active-send" &&
            (await snapshot.GetAsync<CloudWorkSignal>(Signal(CloudTelegramRecords.DeliveryKey(bot, "active"))))?.DueAtUtc == seeded.Rows[1].LeaseUntilUtc &&
            (await snapshot.GetAsync<CloudWorkSignal>(Signal(CloudTelegramRecords.DeliveryKey(bot, "retry"))))?.DueAtUtc == seeded.Rows[1].LeaseUntilUtc!.Value.AddHours(1),
            "recovery quarantines expired Sending but preserves active sends, bot-wide pace and durable retry deadlines");
        foreach (var row in seeded.Deliveries.Skip(5))
            check(await snapshot.GetAsync<CloudTelegramDelivery>(LegacyDelivery(row.Id)) == row && !snapshot.Keys(Signal(LegacyDelivery(row.Id))).Any(),
                "terminal legacy delivery stays unchanged and stops waking workers: " + row.State);
        check(await snapshot.GetAsync<CloudTelegramDelivery>(ReadyKey(oldReady)) is { State: "Pending", Text: "Recovered title\nFinal location: Inbox" } &&
            snapshot.Keys(Signal(ReadyKey(oldReady))).Any() && !snapshot.Keys("signal:delivery:" + oldReady.ToString("D")).Any() &&
            snapshot.Keys("signal:delivery:unrelated-completion").Any() && snapshot.Keys("signal:prepare:unrelated-preparation").Any(),
            "storage-only recovery reconstructs immutable legacy ready intent without changing sibling signals");
        var generation = snapshot.Generation;
        await CloudTelegramRecovery.ReconcileAsync(workspace);
        check((await workspace.ReadAsync()).Generation == generation, "storage-only recovery is idempotent at a stable set of intents");

        using var telegram = new TelegramHttp(); using var client = new HttpClient(telegram);
        using var fresh = new CloudTelegramRuntime(workspace, Options(legacyBot), client);
        using var competitor = new CloudTelegramRuntime(workspace, Options(legacyBot), client);
        await fresh.AcceptAsync(legacyBot, 699, Payload(699, committedMessage, "Replay changed text"));
        foreach (var row in seeded.History)
        {
            await fresh.AcceptAsync(legacyBot, row.MessageId, row.Payload); // Same update, then same source under another ID.
            await fresh.AcceptAsync(legacyBot, row.MessageId + 100, Payload(row.MessageId + 100, row.MessageId, "Unapplied replay"));
            await fresh.AcceptAsync(legacyBot, row.MessageId + 200, Callback(legacyBot, row.MessageId + 200, "retired-" + row.MessageId, "cl:" + row.Token + ":a", 44));
        }
        await Task.WhenAll(fresh.DrainAsync(), competitor.DrainAsync());
        for (var i = 0; i < 8 && HasTelegramWake(await workspace.ReadAsync(), legacyBot); i++)
        { await Task.Delay(1200); await fresh.DrainAsync(); }
        await CloudTelegramRecovery.ReconcileAsync(workspace);
        await fresh.DrainAsync();
        snapshot = await workspace.ReadAsync();
        var onWire = Thread(telegram, Editor, committedMessage);
        check(onWire is [var body] && IsReply(body, Editor, committedMessage,
            $"Recovered title\nFinal location: Inbox\nOpen lead: https://console.example.test/?topic={topicId:D}", keyboard: false) &&
            await snapshot.GetAsync<CloudTelegramDelivery>(ReadyKey(oldReady)) is { State: "Sent" } &&
            await snapshot.GetAsync<CloudTelegramDelivery>(ReceiptKey(legacyBot, Editor, committedMessage)) is null &&
            await snapshot.GetAsync<CloudTopicRecord>(CloudRecords.TopicKey(topicId)) is { OriginalContent: "retained original" },
            "fresh worker finishes a legitimate legacy ready report exactly once without backfilling a receipt or changing retained content");
        check(await snapshot.GetAsync<CloudTelegramDelivery>(ReadyKey(oldDuplicate)) is null &&
            await snapshot.GetAsync<CloudTelegramDelivery>(ReadyKey(oldFailure)) is not { State: "Pending" or "Sending" or "Sent" } &&
            !snapshot.Keys(Signal(ReadyKey(oldFailure))).Any() && !snapshot.Keys("signal:delivery:" + oldDuplicate.ToString("D")).Any() &&
            await snapshot.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(oldDuplicate)) is { FinalFolder: SystemFolder.Duplicates } &&
            await snapshot.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(oldFailure)) is { FinalFolder: SystemFolder.ParsingErrors },
            "historical non-ready completions and already queued non-ready reports never send retrospectively");
        foreach (var row in seeded.History)
            check(await snapshot.GetAsync<CloudTelegramSource>(row.Key) == row &&
                (await snapshot.GetAsync<CloudTelegramUpdate>(UpdateKey(legacyBot, row.MessageId)))?.Payload == row.Payload &&
                await snapshot.GetAsync<CloudTelegramOrigin>(CloudTelegramRecords.OriginKey(Source(Editor, row.MessageId))) is null,
                "legacy replays and cl callbacks preserve the original payload and decision without creating Topics: " + row.MessageId);
        check(!HasTelegramWake(snapshot, legacyBot) &&
            telegram.Bodies.Count == 2 && telegram.Bodies.All(b => Text(b) == Accepted || RepliesTo(b, Editor, committedMessage)),
            "obsolete pending query and clarification intents stop waking workers and never reach sendMessage");
        var recoveredTopics = await snapshot.ListAsync<CloudTopicRecord>("topic:");
        check(await snapshot.GetAsync<CloudTelegramSource>(HistoryKey(607)) is { State: "Done", ModelWorkStarted: "classifier", TopicId: null } &&
            !recoveredTopics.Any(t => t.SourceUniqueId == Source(Editor, 607)) &&
            await snapshot.GetAsync<CloudTelegramSource>(HistoryKey(608)) is { State: "Done", Decision: "confirmed" } &&
            recoveredTopics.Count(t => t.SourceUniqueId == Source(Editor, 608)) == 1 &&
            await snapshot.GetAsync<CloudTelegramDelivery>(ReceiptKey(legacyBot, Editor, 608)) is null,
            "interrupted inference is retired while a prior committed confirmation recovers without inventing a historical receipt");
        var recoveredMedia = recoveredTopics.Single(t => t.SourceUniqueId == Source(Editor, 604));
        check(telegram.FileRequests == 0 && telegram.Downloads == 0 && await snapshot.GetAsync<CloudTelegramSource>(ignoredSourceKey) is { Outcome: "ignored-group-message" } &&
            !(await snapshot.ListAsync<CloudTopicRecord>("topic:")).Any(t => t.SourceUniqueId == Source(Group, 603)),
            "orphaned group replies are gated again before downloading, committing or sending, even if bypassing new admission");
        check(recoveredMedia.Attachments is [{ Id: var attachment }] && attachment == attachmentId &&
            Thread(telegram, Editor, 604) is [var mediaReceipt] && IsReply(mediaReceipt, Editor, 604, Accepted, keyboard: false) &&
            await snapshot.GetAsync<CloudTelegramMediaRecord>($"telegram-media:{legacyBot}:{Editor}:604") is { Available: false } &&
            await snapshot.GetAsync<CloudTelegramMediaRecord>($"telegram-media:{legacyBot}:{Editor}:605") is { Available: false, State: "Expired" } &&
            !(await snapshot.ListAsync<CloudTopicRecord>("topic:")).Any(t => t.SourceUniqueId == Source(Editor, 605)) &&
            (await ReadBytes(workspace, original.Id)).SequenceEqual(mediaBytes),
            "interrupted intake reuses staged original identity while expired staging cannot publish or erase immutable bytes");
    }

    private static async Task LegacyReadyChronologyAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        const long bot = 904;
        var stamp = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var reviewToken = Guid.NewGuid().ToString("N");
        var histories = new[]
        {
            // The archived format keeps microseconds but gives Inbox the Topic's import-time revision, not the completion revision.
            (Message: 610L, Imported: true, FirstFolder: SystemFolder.Inbox, FirstAt: stamp.AddMicroseconds(100), LaterAt: stamp.AddMicroseconds(101), FirstRevision: 9L, FirstPending: true),
            (Message: 611L, Imported: true, FirstFolder: SystemFolder.Inbox, FirstAt: stamp, LaterAt: stamp, FirstRevision: 9L, FirstPending: true),
            // A native cloud server time is only precise to the second; its saved revisions are authoritative within that second.
            (Message: 612L, Imported: false, FirstFolder: SystemFolder.Inbox, FirstAt: stamp.AddMilliseconds(200), LaterAt: stamp.AddMilliseconds(100), FirstRevision: 1L, FirstPending: true),
            (Message: 613L, Imported: true, FirstFolder: SystemFolder.Inbox, FirstAt: stamp, LaterAt: stamp.AddSeconds(1), FirstRevision: 9L, FirstPending: false),
            (Message: 614L, Imported: true, FirstFolder: SystemFolder.Review, FirstAt: stamp, LaterAt: stamp, FirstRevision: 1L, FirstPending: true)
        };
        var seeded = await workspace.MutateAsync((tx, _) =>
        {
            var result = new Dictionary<long, (Guid TopicId, CloudCompletionRecord First, CloudCompletionRecord Later)>();
            foreach (var (message, imported, firstFolder, firstAt, laterAt, firstRevision, firstPending) in histories)
            {
                var topic = Guid.NewGuid(); var source = Source(Editor, message);
                CloudRecords.SetTopic(tx, new Topic(topic, "Original lead", "Currently edited title", "Prepared", "Telegram", source, 9,
                    new(SystemFolder.Review, null, null), []));
                tx.Set("source:" + CloudTelegramRecords.Hash(source), new CloudSourceRecord(source, topic));
                tx.Set(CloudTelegramRecords.OriginKey(source), new CloudTelegramOrigin(source, bot, Editor, message, Editor, "editor"));
                var first = new CloudCompletionRecord(Guid.NewGuid(), topic, source, "First saved headline", firstFolder, firstAt,
                    firstFolder == SystemFolder.Review ? Guid.NewGuid().ToString("N") : null, firstRevision);
                var later = new CloudCompletionRecord(Guid.NewGuid(), topic, source, "Later Review headline", SystemFolder.Review, laterAt, reviewToken, 3);
                result.Add(message, (topic, first, later));
                foreach (var row in new[] { first, later })
                {
                    tx.Set(CloudRecords.CompletionKey(row.AttemptId), row);
                    if (imported)
                    {
                        var ordinal = (message - 610) * 2 + (row == first ? 1 : 2);
                        var archived = new CloudLegacyRow("ProcessingCompletions", ordinal,
                        [
                            new("AttemptId", "char(36)", row.AttemptId.ToString("D")), new("TopicId", "char(36)", topic.ToString("D")),
                            new("SourceUniqueId", "varchar(255)", source), new("Title", "text", row.Title),
                            new("FinalFolder", "varchar(32)", row.FinalFolder.ToString()), new("CompletedAt", "datetime(6)", row.CreatedAtUtc.ToString("O"))
                        ]);
                        tx.Set(archived.ArchiveKey, archived);
                    }
                    if (row == first && !firstPending) continue;
                    var id = row.AttemptId.ToString("D"); var key = CloudTelegramRecords.DeliveryKey(bot, id);
                    tx.Set(key, new CloudTelegramDelivery(id, bot, "completion", Editor, Editor, "editor",
                        $"{row.Title}\nFinal location: {row.FinalFolder}", row.ReviewToken, row.CreatedAtUtc) { SourceUniqueId = source });
                    CloudRecords.Signal(tx, "telegram", key);
                }
            }
            return Task.FromResult(result);
        });
        await CloudTelegramRecovery.ReconcileAsync(workspace);
        using var telegram = new TelegramHttp(); using var client = new HttpClient(telegram);
        for (var i = 0; i < 5; i++)
        {
            using var worker = new CloudTelegramRuntime(workspace, Options(bot), client);
            await worker.DrainAsync();
            if (!HasTelegramWake(await workspace.ReadAsync(), bot)) break;
            await Task.Delay(1200);
        }
        await CloudTelegramRecovery.ReconcileAsync(workspace);
        using (var restarted = new CloudTelegramRuntime(workspace, Options(bot), client)) await restarted.DrainAsync();
        var snapshot = await workspace.ReadAsync();
        foreach (var (message, expectedReply, label) in new[]
        {
            (610L, true, "restart sends the earlier imported Inbox report, not the newer Review with a lower saved revision"),
            (611L, false, "tied imported Inbox and Review snapshots cannot authorize a reply using a synthetic revision"),
            (612L, true, "native cloud ready snapshots within one second retain the order of actual revisions"),
            (613L, false, "restart cannot substitute a pending later report for an earlier snapshot without send intent"),
            (614L, false, "exact archived Review timestamp ties do not authorize a report even with distinct revisions and tokens")
        })
        {
            var (topic, first, later) = seeded[message];
            var firstKey = CloudTelegramRecords.DeliveryKey(bot, first.AttemptId.ToString("D"));
            var laterKey = CloudTelegramRecords.DeliveryKey(bot, later.AttemptId.ToString("D"));
            var bodies = Thread(telegram, Editor, message);
            check((expectedReply ? bodies is [var body] && IsReply(body, Editor, message,
                        $"First saved headline\nFinal location: Inbox\nOpen lead: https://console.example.test/?topic={topic:D}", keyboard: false) &&
                    await snapshot.GetAsync<CloudTelegramDelivery>(firstKey) is { State: "Sent", Text: "First saved headline\nFinal location: Inbox" }
                    : bodies.Length == 0 && await snapshot.GetAsync<CloudTelegramDelivery>(firstKey) is null or { State: "Rejected" } &&
                      !snapshot.Keys("telegram-legacy-ready:" + CloudTelegramRecords.Hash(first.SourceUniqueId!)).Any()) &&
                await snapshot.GetAsync<CloudTelegramDelivery>(laterKey) is { State: "Rejected" } &&
                await snapshot.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(first.AttemptId)) == first &&
                await snapshot.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(later.AttemptId)) == later &&
                await snapshot.GetAsync<CloudTelegramDelivery>(ReceiptKey(bot, Editor, message)) is null &&
                !snapshot.Keys(Signal(firstKey)).Any() && !snapshot.Keys(Signal(laterKey)).Any(), label);
        }
        check(telegram.Bodies.Count == 2 && !HasTelegramWake(snapshot, bot), "legacy chronology recovery admits only the two proven first reports across repeated restart");
    }

    private static async Task MalformedLegacyAttemptsAsync(Action<bool, string> check)
    {
        const long bot = 905, ambiguous = 620, independent = 621;
        const string archiveKey = "legacy-sql:ProcessingCompletions:000000000001";
        var storage = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_STORAGE") ?? throw new InvalidOperationException("Use the isolated Storage fixture.");
        async Task<AzureWorkspace> Empty()
        {
            var workspace = AzureWorkspace.FromConnectionString(storage, "history" + Guid.NewGuid().ToString("N")[..16], "radiomanagertests");
            await workspace.InitializeAsync(); return workspace;
        }
        var source = await Empty();
        var attempts = await source.MutateAsync((tx, _) =>
        {
            tx.Set("migration-gate", new CloudMigrationGate(true, []));
            var tied = new List<Guid>();
            foreach (var message in new[] { ambiguous, independent })
            {
                var topic = Guid.NewGuid(); var id = Source(Editor, message);
                CloudRecords.SetTopic(tx, new Topic(topic, "Retained original", "Edited", "Prepared", "Telegram", id, 3, new(SystemFolder.Inbox, null, null), []));
                tx.Set("source:" + CloudTelegramRecords.Hash(id), new CloudSourceRecord(id, topic));
                tx.Set(CloudTelegramRecords.OriginKey(id), new CloudTelegramOrigin(id, bot, Editor, message, Editor, "editor"));
                var stamp = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                for (var revision = 1; revision <= (message == ambiguous ? 2 : 1); revision++)
                {
                    var attempt = Guid.NewGuid();
                    tx.Set(CloudRecords.CompletionKey(attempt), new CloudCompletionRecord(attempt, topic, id, "Saved", SystemFolder.Inbox, stamp, null, revision));
                    CloudRecords.Signal(tx, "delivery", attempt.ToString("D"));
                    if (message == ambiguous) tied.Add(attempt);
                }
            }
            return Task.FromResult(tied);
        });
        var idCell = new { Name = "AttemptId", Value = attempts[0].ToString("D") };
        foreach (var (label, cells) in new (string, object?)[]
        {
            ("empty GUID", new[] { new { Name = "AttemptId", Value = Guid.Empty.ToString("D") } }),
            ("missing cell", Array.Empty<object>()), ("duplicate cells", new[] { idCell, idCell }), ("absent cells", null),
            ("null value", new[] { new { Name = "AttemptId", Value = (string?)null } }),
            ("non-D GUID", new[] { new { Name = "AttemptId", Value = attempts[0].ToString("N") } }),
            ("padded GUID", new[] { new { Name = "AttemptId", Value = " " + Guid.NewGuid().ToString("D") } }),
            ("wrong JSON type", new[] { new { Name = "AttemptId", Value = 123 } })
        })
        {
            var historical = new { Table = "ProcessingCompletions", Ordinal = 1, Cells = cells };
            await source.MutateAsync((tx, _) => { tx.Set(archiveKey, historical); return Task.FromResult(true); });
            await using var archive = WorkspaceArchive.PrivateTemporaryFile();
            await CloudBackup.ExportAsync(source, archive); archive.Position = 0;
            var restored = await Empty(); await CloudBackup.RestoreAsync(restored, archive);
            using var telegram = new TelegramHttp(); using var client = new HttpClient(telegram);
            using (var worker = new CloudTelegramRuntime(restored, Options(bot), client)) await worker.DrainAsync(default, waitForPacing: true);
            var settled = await restored.ReadAsync();
            using (var restart = new CloudTelegramRuntime(restored, Options(bot), client)) await restart.DrainAsync();
            using var evidence = await settled.GetAsync<JsonDocument>(archiveKey);
            check(telegram.Bodies.ToArray() is [var body] && RepliesTo(body, Editor, independent) &&
                attempts.All(id => !settled.Keys(CloudTelegramRecords.DeliveryKey(bot, id.ToString("D"))).Any()) &&
                !settled.Keys("telegram-legacy-ready:" + CloudTelegramRecords.Hash(Source(Editor, ambiguous))).Any() &&
                !settled.Keys($"telegram-send:{bot}:accepted~").Any() && !settled.Keys("signal:delivery:").Any() && !HasTelegramWake(settled, bot) &&
                evidence?.RootElement.GetRawText() == JsonSerializer.Serialize(historical) && (await restored.ReadAsync()).Generation == settled.Generation,
                "malformed archived attempt (" + label + ") withholds ambiguous replay, preserves evidence and allows independent recovery");
        }
    }

    private static CloudTelegramOptions Options(long bot) => new(bot, "radio_test", "synthetic", () => Users, PublicOrigin);
    private static string Payload(long update, long message, string? text, long chat = Editor, string kind = "private", long sender = Editor,
        object? photo = null, string? caption = null, object? entities = null, object? captionEntities = null, object? reply = null,
        object? from = null, object? forward = null) =>
        JsonSerializer.Serialize(new { update_id = update, message = new { message_id = message, date = 1_700_000_000 + message,
            from = from ?? new { id = sender, is_bot = false, first_name = "Editor" }, forward_origin = forward, chat = new { id = chat, type = kind }, text, photo, caption,
            entities, caption_entities = captionEntities, reply_to_message = reply } }, Wire);
    private static string Callback(long bot, long update, string id, string data, long report) =>
        JsonSerializer.Serialize(new { update_id = update, callback_query = new { id, data,
            from = new { id = Editor, is_bot = false }, message = new { message_id = report, from = new { id = bot, is_bot = true }, chat = new { id = Editor } } } });
    private static object Mention(int offset, int length) => new[] { new { type = "mention", offset, length } };
    private static string Source(long chat, long message) => $"telegram:{chat}:{message}";
    private static string UpdateKey(long bot, long id) => $"telegram-update:{bot}:{id:D20}";
    private static string Signal(string key) => "signal:telegram:" + key;
    private static bool HasTelegramWake(WorkspaceSnapshot snapshot, long bot) =>
        new[] { "update", "source", "send" }.Any(kind => snapshot.Keys(Signal($"telegram-{kind}:{bot}:")).Any());
    private static string ReceiptKey(long bot, long chat, long message) => CloudTelegramRecords.DeliveryKey(bot, CloudTelegramRecords.AcceptedId(bot, chat, message));
    private static string? Text(JsonElement body) => body.GetProperty("text").GetString();
    private static bool RepliesTo(JsonElement body, long chat, long message) => body.GetProperty("chat_id").GetInt64() == chat &&
        body.TryGetProperty("reply_parameters", out var reply) && reply.GetProperty("message_id").GetInt64() == message;
    private static JsonElement[] Thread(TelegramHttp telegram, long chat, long message) => telegram.Bodies.Where(b => RepliesTo(b, chat, message)).ToArray();
    private static bool IsReply(JsonElement body, long chat, long message, string text, bool keyboard) => Text(body) == text && RepliesTo(body, chat, message) &&
        !body.GetProperty("reply_parameters").GetProperty("allow_sending_without_reply").GetBoolean() && !body.TryGetProperty("parse_mode", out _) &&
        body.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean() &&
        (keyboard ? body.TryGetProperty("reply_markup", out var markup) && markup.GetProperty("inline_keyboard")[0].GetArrayLength() == 2 :
            !body.TryGetProperty("reply_markup", out _));
    private static async Task<byte[]> ReadBytes(AzureWorkspace workspace, Guid id)
    {
        await using var stream = await workspace.OpenAttachmentAsync(id);
        using var copy = new MemoryStream(); await stream.CopyToAsync(copy); return copy.ToArray();
    }

    private sealed class TelegramHttp : HttpMessageHandler
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<JsonElement> Bodies = new();
        internal int FileRequests, Downloads, Callbacks, RejectNext;
        internal bool LoseNext, BlockNext;
        internal readonly byte[] FileBytes = [1, 2, 3];
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Func<JsonElement, CancellationToken, Task>? BeforeSend;
        internal Func<CancellationToken, Task>? BeforeDownload;
        private int sends;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/sendMessage", StringComparison.Ordinal))
            {
                var id = Interlocked.Increment(ref sends);
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var body = doc.RootElement.Clone(); Bodies.Enqueue(body);
                if (BeforeSend is not null) await BeforeSend(body, ct);
                if (LoseNext) { LoseNext = false; throw new IOException("Controlled lost send response"); }
                if (Interlocked.Exchange(ref RejectNext, 0) is var code and not 0)
                    return Json(new { ok = false, error_code = code, parameters = new { retry_after = 30 } }, (HttpStatusCode)code);
                if (BlockNext) { BlockNext = false; Entered.TrySetResult(); await Release.Task.WaitAsync(ct); }
                return Json(new { ok = true, result = new { message_id = 1000 + id, chat = new { id = body.GetProperty("chat_id").GetInt64() } } });
            }
            if (path.EndsWith("/getFile", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref FileRequests);
                return Json(new { ok = true, result = new { file_path = "photos/image.jpg", file_size = FileBytes.Length } });
            }
            if (path.Contains("/file/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Downloads);
                if (BeforeDownload is not null) await BeforeDownload(ct);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(FileBytes) };
            }
            if (path.EndsWith("/answerCallbackQuery", StringComparison.Ordinal) || path.EndsWith("/editMessageReplyMarkup", StringComparison.Ordinal))
            { Interlocked.Increment(ref Callbacks); return Json(new { ok = true, result = true }); }
            throw new InvalidOperationException("Unexpected Telegram method in the isolated fixture.");
        }
    }
    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}
