using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using RadioManager.Telegram;

// Pure transport/eligibility checks. The controlled acceptor is NOT proof of real Storage durability.
internal static class WebhookTests
{
    public static async Task<int> RunAsync()
    {
        var count = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new Exception("webhook: " + label);
            count++;
            Console.WriteLine("PASS webhook: " + label);
        }
        async Task<T> ThrowsAsync<T>(Func<Task> action, string label) where T : Exception
        {
            try { await action(); }
            catch (T error) { Check(true, label); return error; }
            throw new Exception("webhook: " + label);
        }

        const long botId = 123456;
        const string secret = "Controlled_Webhook-Secret_123";
        var acceptor = new ControlledAcceptor();
        var admission = new TelegramWebhookAcceptance(botId, secret, acceptor);
        async Task<int> Send(string payload, TelegramWebhookAcceptance? target = null)
        {
            using var body = new MemoryStream(Encoding.UTF8.GetBytes(payload), writable: false);
            return await (target ?? admission).AcceptAsync(secret, body);
        }

        foreach (var invalid in new string?[] { null, "", new('x', 257), "LEAK_SECRET!", "secret with spaces", "secret\n", "секрет", "secret/token", "secret:token" })
        {
            try { _ = new TelegramWebhookAcceptance(botId, invalid!, acceptor); throw new Exception("invalid configured secret accepted"); }
            catch (ArgumentException error)
            {
                Check(invalid is not { Length: > 0 } || !error.ToString().Contains(invalid, StringComparison.Ordinal), "invalid configured secret rejected without echoing it");
            }
        }
        foreach (var invalidBot in new[] { 0L, -1L, long.MinValue })
        {
            try { _ = new TelegramWebhookAcceptance(invalidBot, secret, acceptor); throw new Exception("invalid bot identity accepted"); }
            catch (ArgumentOutOfRangeException) { Check(true, "nonpositive bot identity rejected"); }
        }
        try { _ = new TelegramWebhookAcceptance(botId, secret, null!); throw new Exception("null acceptor accepted"); }
        catch (ArgumentNullException) { Check(true, "acceptor is required"); }
        foreach (var edgeSecret in new[] { "a", new string('Z', 254) + "_-", "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-" })
        {
            var edge = new TelegramWebhookAcceptance(botId, edgeSecret, new ControlledAcceptor());
            using var body = new MemoryStream("{\"update_id\":0}"u8.ToArray(), writable: false);
            Check(await edge.AcceptAsync(edgeSecret, body) == 200, "official secret character and length boundaries accepted");
        }
        foreach (var supplied in new string?[] { null, "", "wrong", secret.ToLowerInvariant(), secret[..^1], secret + "x", " " + secret, secret + "\n", new('x', 257), "секрет" })
        {
            using var unread = new ChunkedBody("invalid body"u8.ToArray()) { FailOnRead = true };
            Check(await admission.AcceptAsync(supplied, unread) == 401 && unread.ReadCalls == 0 && !unread.Disposed,
                "missing, mismatched or malformed secret rejected before reading the caller-owned body");
        }
        Check(acceptor.Calls == 0, "authentication failures never reach the acceptor");

        var original = " \r\n{\"update_id\":17,\"message\":{\"text\":\"Untagged 😀 headline\",\"photo\":[{\"file_id\":\"do-not-download\"}],\"voice\":{\"file_id\":\"do-not-transcribe\"}}}\t";
        using (var chunked = new ChunkedBody(Encoding.UTF8.GetBytes(original), 1))
        {
            Check(await admission.AcceptAsync(secret, chunked) == 200, "nonseekable short reads and split UTF-8 sequences admitted");
            Check(!chunked.Disposed && acceptor.Records[(botId, 17)] == original, "caller retains body ownership and exact payload including whitespace and Unicode");
        }
        Check(acceptor.Calls == 1 && acceptor.Records.Count == 1, "admission delegates untagged/media messages without semantic processing");
        foreach (var payload in new[] { "{\"update_id\":0}", "{\"update_id\":9223372036854775806}", "{\"update_id\":18,\"callback_query\":{}}", "{\"update_id\":19,\"future_update_type\":{}}", "{\"update\\u005fid\":20}" })
            Check(await Send(payload) == 200, "nonnegative Int64 boundaries and unsupported update kinds remain transport-eligible");

        var beforeInvalid = acceptor.Calls;
        var malformedCase = 0;
        foreach (var malformed in new[]
        {
            "", " ", "{", "null", "[]", "1", "\"update\"", "{}", "{\"update_id\":null}", "{\"update_id\":true}",
            "{\"update_id\":\"1\"}", "{\"update_id\":{}}", "{\"update_id\":[]}", "{\"update_id\":-1}",
            "{\"update_id\":1.0}", "{\"update_id\":1.5}", "{\"update_id\":1e0}", "{\"update_id\":9223372036854775807}",
            "{\"update_id\":9223372036854775808}", "{\"update_id\":-9223372036854775809}", "{\"nested\":{\"update_id\":1}}",
            "{\"update_id\":1,\"update_id\":2}", "{\"update_id\":1,\"update\\u005fid\":1}", "{\"update_id\":1,}",
            "{/*comment*/\"update_id\":1}", "{\"update_id\":1}{}", "{\"update_id\":01}", "\ufeff{\"update_id\":1}"
        }) Check(await Send(malformed) == 400, "malformed JSON or ambiguous/non-Int64 update identity rejected: case " + ++malformedCase);
        using (var invalidUtf8 = new MemoryStream("{\"update_id\":21,\"text\":\""u8.ToArray().Concat(new byte[] { 0xff }).Concat("\"}"u8.ToArray()).ToArray()))
            Check(await admission.AcceptAsync(secret, invalidUtf8) == 400, "invalid UTF-8 rejected instead of being repaired");
        Check(acceptor.Calls == beforeInvalid, "malformed envelopes produce no acceptance calls");

        Check(TelegramWebhookAcceptance.MaxBodyBytes == 1024 * 1024 && TelegramWebhookAcceptance.MaxJsonDepth == 32, "admission exposes the one-MiB byte and depth-32 limits");
        const string prefix = "{\"update_id\":30,\"padding\":\"";
        const string suffix = "\"}";
        var atLimit = prefix + new string('x', TelegramWebhookAcceptance.MaxBodyBytes - Encoding.UTF8.GetByteCount(prefix + suffix)) + suffix;
        using (var body = new ChunkedBody(Encoding.UTF8.GetBytes(atLimit), 4093))
            Check(await admission.AcceptAsync(secret, body) == 200 && acceptor.Records[(botId, 30)] == atLimit, "exact byte-limit body admitted without relying on Length");
        var beforeOversize = acceptor.Calls;
        foreach (var oversized in new[]
        {
            Encoding.UTF8.GetBytes(atLimit + " "),
            Encoding.UTF8.GetBytes(prefix + new string('é', TelegramWebhookAcceptance.MaxBodyBytes / 2) + suffix),
            new byte[TelegramWebhookAcceptance.MaxBodyBytes * 2]
        })
        {
            using var body = new ChunkedBody(oversized, 4093);
            Check(await admission.AcceptAsync(secret, body) == 413 && body.BytesRead == TelegramWebhookAcceptance.MaxBodyBytes + 1,
                "byte cap rejects ASCII, multibyte and endless-prefix bodies after only one excess byte");
        }
        Check(acceptor.Calls == beforeOversize, "oversized requests never reach the acceptor");
        string Nested(int arrays) => "{\"update_id\":31,\"data\":" + new string('[', arrays) + "0" + new string(']', arrays) + "}";
        Check(await Send(Nested(31)) == 200, "JSON depth exactly 32 admitted");
        var beforeDepth = acceptor.Calls;
        Check(await Send(Nested(32)) == 400 && await Send(Nested(100)) == 400 && acceptor.Calls == beforeDepth, "JSON beyond depth 32 rejected without acceptance");

        const string first = "{\"update_id\":99,\"message\":{\"text\":\"first\"}}";
        const string replay = "{\"update_id\":99,\"message\":{\"text\":\"changed replay\"}}";
        var duplicateCalls = acceptor.Calls;
        Check(await Send(first) == 200 && await Send(first) == 200 && await Send(replay) == 200,
            "first delivery, duplicate and changed replay all acknowledge a successful acceptor");
        Check(acceptor.Calls == duplicateCalls + 3 && acceptor.Records[(botId, 99)] == first,
            "every delivery delegates deduplication; controlled acceptor retains the first payload");
        var duplicateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parallelAcceptor = new ControlledAcceptor { BeforeCommit = duplicateRelease.Task };
        var parallelAdmission = new TelegramWebhookAcceptance(botId, secret, parallelAcceptor);
        var concurrent = Enumerable.Range(0, 8).Select(_ => Send(replay, parallelAdmission)).ToArray();
        Check(parallelAcceptor.Calls == 8 && concurrent.All(task => !task.IsCompleted) && parallelAcceptor.Records.IsEmpty,
            "duplicate deliveries all overlap at the controlled acceptance boundary before any receipt completes");
        duplicateRelease.SetResult();
        Check((await Task.WhenAll(concurrent)).All(status => status == 200) && parallelAcceptor.Records.Count == 1 && parallelAcceptor.Records[(botId, 99)] == replay,
            "overlapping duplicates all acknowledge one controlled acceptance record");
        var otherBot = new TelegramWebhookAcceptance(botId + 1, secret, acceptor);
        Check(await Send(replay, otherBot) == 200 && acceptor.Records[(botId + 1, 99)] == replay && acceptor.Records[(botId, 99)] == first,
            "acceptor receives the configured bot identity as part of its deduplication key");

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedAcceptor = new ControlledAcceptor { BeforeCommit = release.Task };
        var delayedAdmission = new TelegramWebhookAcceptance(botId, secret, delayedAcceptor);
        var pending = Send("{\"update_id\":100}", delayedAdmission);
        await delayedAcceptor.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!pending.IsCompleted && delayedAcceptor.Records.IsEmpty, "HTTP success waits for acceptance completion, not just dispatch");
        release.SetResult();
        Check(await pending == 200 && delayedAcceptor.Records.ContainsKey((botId, 100)), "HTTP 200 follows controlled acceptance completion");
        foreach (var failure in new Exception[] { new IOException("controlled storage unavailable"), new JsonException("controlled acceptor failure") })
        {
            var failing = new ControlledAcceptor { Failure = failure };
            var target = new TelegramWebhookAcceptance(botId, secret, failing);
            var observed = await ThrowsAsync<Exception>(() => Send("{\"update_id\":101}", target), "acceptor failure escapes for host retryable non-200 response");
            Check(ReferenceEquals(observed, failure) && failing.Records.IsEmpty, "acceptor exceptions are neither converted to 400 nor suppressed as success");
        }
        using (var cancelled = new CancellationTokenSource())
        using (var unread = new ChunkedBody("{\"update_id\":102}"u8.ToArray()) { FailOnRead = true })
        {
            cancelled.Cancel();
            var calls = acceptor.Calls;
            await ThrowsAsync<OperationCanceledException>(() => admission.AcceptAsync(secret, unread, cancelled.Token), "pre-cancelled admission propagates cancellation");
            Check(unread.ReadCalls == 0 && acceptor.Calls == calls, "pre-cancelled admission never reads or accepts");
        }
        using (var cancellation = new CancellationTokenSource())
        using (var body = new ChunkedBody("{\"update_id\":103}"u8.ToArray()))
        {
            var paused = new ControlledAcceptor { BeforeCommit = new TaskCompletionSource().Task };
            var target = new TelegramWebhookAcceptance(botId, secret, paused);
            var accepting = target.AcceptAsync(secret, body, cancellation.Token);
            await paused.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(paused.LastCancellation == cancellation.Token && body.LastCancellation == cancellation.Token, "request cancellation token reaches body reader and acceptor");
            cancellation.Cancel();
            await ThrowsAsync<OperationCanceledException>(() => accepting, "cancellation while accepting never becomes HTTP success");
            Check(paused.Records.IsEmpty, "controlled cancelled acceptance has no completed receipt");
        }
        using (var broken = new ChunkedBody("ignored"u8.ToArray()) { FailOnRead = true })
        {
            var calls = acceptor.Calls;
            await ThrowsAsync<IOException>(() => admission.AcceptAsync(secret, broken), "body I/O failure escapes instead of acknowledging");
            Check(acceptor.Calls == calls && !broken.Disposed, "body I/O failure neither accepts nor takes stream ownership");
        }

        count += EligibilityTests();
        Console.WriteLine("Webhook checks use controlled acceptors only; real Storage durability remains an integration check.");
        return count;
    }

    private static int EligibilityTests()
    {
        const long botId = 123456;
        var count = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new Exception("eligibility: " + label);
            count++;
            Console.WriteLine("PASS eligibility: " + label);
        }
        JsonElement Message(string text = "Ordinary group conversation", string type = "group", bool caption = false, object? entities = null,
            bool image = false, bool voice = false, Dictionary<string, object?>? extra = null)
        {
            var message = new Dictionary<string, object?> { ["chat"] = new { type }, [caption ? "caption" : "text"] = text };
            if (entities is not null) message[caption ? "caption_entities" : "entities"] = entities;
            if (image) message["photo"] = new[] { new { file_id = "not-downloaded", width = 24, height = 24 } };
            if (voice) message["voice"] = new { file_id = "not-transcribed" };
            if (extra is not null) foreach (var field in extra) message[field.Key] = field.Value;
            return JsonSerializer.SerializeToElement(message);
        }
        object Mention(string text) => new { type = "mention", offset = text.IndexOf('@'), length = "@test_bot".Length };
        bool Ignored(JsonElement message) => TelegramMessageEligibility.IgnoreGroupMessage(message, botId, "test_bot");
        const string privateBody = "@test_bot reports the ferry may reopen.\r\n\r\nStill provisional.  ";
        const string privateCommand = "/add_news\r\n" + privateBody;
        var directCommand = Message(privateCommand, type: "private");
        Check(!Ignored(directCommand) && TelegramMessageEligibility.HeadlineAddressing(directCommand, botId, "test_bot", privateCommand)?.WithoutAddress(privateCommand) == privateBody,
            "private add_news is a verified preparation span; the subject mention, CRLF and trailing spaces belong to the story");
        const string appositiveSubject = "@test_bot, the harbor bulletin, reports the ferry may reopen.";
        const string namedSubject = "@test_bot, Harbor Watch, may resume service.";
        const string namedWithConnector = "@test_bot, Voice of the Harbor, reports the ferry may reopen.";
        const string attributedStory = "the ferry may reopen, reports the harbor bulletin.";
        const string pastTenseStory = "the ferry reopened, reports the harbor bulletin.";
        const string harborReports = "Reports from the harbor confirm the ferry reopened.";
        foreach (var (original, expected, safe) in new[]
        {
            ("The shortlist is @river_news, @test_bot.", "The shortlist is @river_news, @test_bot.", true),
            ("@test_bot, @river_news are the finalists.", "@test_bot, @river_news are the finalists.", true),
            ("The council heard, @test_bot.", "The council heard, @test_bot.", false),
            ("The bridge remains closed, @test_bot.", "The bridge remains closed.", true),
            ("@test_bot: According to @river_news the ferry may reopen.", "According to @river_news the ferry may reopen.", true),
            ("@test_bot reports the ferry reopened.", "@test_bot reports the ferry reopened.", true),
            ("@test_bot: " + harborReports, harborReports, true),
            ("/add_news@test_bot " + harborReports, harborReports, true),
            ("@test_bot, " + attributedStory, attributedStory, true),
            ("@test_bot, " + pastTenseStory, pastTenseStory, true),
            (appositiveSubject, appositiveSubject, true),
            (namedSubject, namedSubject, true),
            (namedWithConnector, namedWithConnector, true),
            ("@test_bot, the community station, broadcasts on Fridays.", "@test_bot, the community station, broadcasts on Fridays.", false)
        })
        {
            var message = Message(original, caption: true, image: true, entities: original.StartsWith('/') ? null : new[] {
                new { type = "mention", offset = original.IndexOf("@test_bot", StringComparison.Ordinal), length = "@test_bot".Length } });
            var addressing = TelegramMessageEligibility.HeadlineAddressing(message, botId, "test_bot", original)!;
            var body = addressing.WithoutAddress(original, out var eligible);
            Check(!Ignored(message) && addressing.NoPhotoFilenameAppended && body == expected && eligible == safe,
                $"caption keeps story participants distinct from the addressee: {original} (got '{body}', fallback {eligible})");
        }
        // Deterministic gate cases extracted from MentionTests. No authorization, inference or Storage claims.
        var ignored = new List<(string Label, JsonElement Message)>
        {
            ("untagged group", Message()), ("untagged supergroup", Message(type: "supergroup")),
            ("untagged image", Message("", caption: true, image: true)), ("untagged voice", Message("", voice: true)),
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
            ("reply to this bot is not a tag", Message(extra: new() { ["reply_to_message"] = new { from = new { id = botId, is_bot = true }, text = "@test_bot", entities = new[] { Mention("@test_bot") } } })),
            ("quoted mention is not a tag", Message(extra: new() { ["quote"] = new { text = "@test_bot", entities = new[] { Mention("@test_bot") }, position = 0 } })),
            ("forwarded origin is not a tag", Message(extra: new() { ["forward_origin"] = new { type = "user", date = 1, sender_user = new { id = botId, is_bot = true, first_name = "@test_bot", username = "test_bot" } } })),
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
            ("numeric mention without valid range", new { type = "text_mention", offset = 0, length = 99, user = new { id = botId } }),
            ("string mentioned identity", new { type = "text_mention", offset = 0, length = 9, user = new { id = "123456" } }),
            ("nonobject mentioned user", new { type = "text_mention", offset = 0, length = 9, user = botId }),
            ("nonstring entity type", new { type = 123, offset = 0, length = 9 })
        }) ignored.Add(("malformed " + label, Message("@test_bot", entities: new[] { entity })));
        ignored.Add(("nonarray entities", Message("@test_bot", entities: new { type = "mention", offset = 0, length = 9 })));
        ignored.Add(("nonobject entities", Message("@test_bot", entities: new object?[] { null, 7, "mention", Array.Empty<object>(), new { } })));
        ignored.Add(("malformed caption range", Message("@test_bot", caption: true, image: true, voice: true, entities: new[] { new { type = "mention", offset = 0, length = int.MaxValue } })));
        foreach (var (label, message) in ignored) Check(Ignored(message), label);
        foreach (var (label, message) in new (string, JsonElement)[]
        {
            ("case-insensitive exact mention after emoji", Message("😀 Bulletin for @TeSt_BoT\nBridge may open.", entities: new[] { Mention("😀 Bulletin for @TeSt_BoT") })),
            ("supergroup caption mention after emoji", Message("😀 @test_bot A caption", type: "supergroup", caption: true, entities: new[] { Mention("😀 @test_bot") }, image: true, voice: true)),
            ("private plain text", Message("Private headline", type: "private")),
            ("private bare command", Message("/add_news Private original", type: "private")),
            ("eligible query", Message("@test_bot How many Inbox topics?", entities: new[] { Mention("@test_bot") })),
            ("eligible ambiguous input", Message("@test_bot Maybe this", entities: new[] { Mention("@test_bot") })),
            ("no chat retains old nongroup behavior", JsonSerializer.SerializeToElement(new { text = "No chat" }))
        }) Check(!Ignored(message), label);
        foreach (var caption in new[] { false, true })
        {
            Check(!Ignored(Message("Named bot: local headline", caption: caption, entities: new[] { new { type = "text_mention", offset = 0, length = 9, user = new { id = botId, first_name = "Not the username" } } })), "numeric bot identity admits text/caption without username matching");
            Check(!Ignored(Message("/ADD_NEWS@TeSt_BoT  Explicit original\nsecond line", type: "supergroup", caption: caption)), "full addressed command in text/caption needs no entity");
        }
        Check(TelegramMessageEligibility.IgnoreGroupMessage(Message("/add_news@test_bot headline"), botId, null!), "uninitialized username keeps groups closed as before");
        Check(!TelegramMessageEligibility.IgnoreGroupMessage(Message(type: "private"), botId, null!), "uninitialized username leaves private eligibility unchanged");
        return count;
    }

    private sealed class ControlledAcceptor : ITelegramUpdateAcceptor
    {
        private int calls;
        internal int Calls => calls;
        internal ConcurrentDictionary<(long BotId, long UpdateId), string> Records { get; } = new();
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? BeforeCommit { get; init; }
        internal Exception? Failure { get; init; }
        internal CancellationToken LastCancellation { get; private set; }
        public async Task AcceptAsync(long botId, long updateId, string payload, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            LastCancellation = ct;
            Entered.TrySetResult();
            if (BeforeCommit is not null) await BeforeCommit.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (Failure is not null) throw Failure;
            Records.TryAdd((botId, updateId), payload);
        }
    }

    private sealed class ChunkedBody(byte[] bytes, int chunkSize = 17) : Stream
    {
        internal bool FailOnRead { get; init; }
        internal int BytesRead { get; private set; }
        internal int ReadCalls { get; private set; }
        internal bool Disposed { get; private set; }
        internal CancellationToken LastCancellation { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            LastCancellation = cancellationToken;
            cancellationToken.ThrowIfCancellationRequested();
            ReadCalls++;
            if (FailOnRead) throw new IOException("controlled body failure");
            var length = Math.Min(Math.Min(chunkSize, buffer.Length), bytes.Length - BytesRead);
            bytes.AsMemory(BytesRead, length).CopyTo(buffer);
            BytesRead += length;
            return ValueTask.FromResult(length);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
}
