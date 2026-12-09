using System.Net;
using System.Text.Json;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using RadioManager.Backend;
using RadioManager.Storage;
using RadioManager.Telegram;

internal static class CloudReviewLeaseTests
{
    public static async Task RunAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        var connection = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_STORAGE")
            ?? throw new InvalidOperationException("Use the isolated Storage fixture.");
        var topics = new CloudTopicService(workspace);
        var subject = (await topics.CreateAsync(new("Original review lead", "Review", "Prepared", "fixture", "review-source"))).Topic;
        var attempt = Guid.NewGuid();
        var reviewToken = Guid.NewGuid().ToString("N");
        await workspace.MutateAsync((tx, _) =>
        {
            tx.Set(CloudRecords.LocationKey(subject.Id), new CloudLocationRecord(subject.Id, SystemFolder.Review, null, null));
            for (var i = 0; i < 8; i++)
            {
                var id = i == 0 ? attempt : Guid.NewGuid();
                tx.Set(CloudRecords.CompletionKey(id), new CloudCompletionRecord(id, subject.Id, subject.SourceUniqueId,
                    new string('t', 65_000), SystemFolder.Review, tx.UtcNow, i == 0 ? reviewToken : Guid.NewGuid().ToString("N"), subject.Revision));
            }
            tx.Set(CloudTelegramRecords.OriginKey(subject.SourceUniqueId!), new CloudTelegramOrigin(subject.SourceUniqueId!, 900, 71, 1, 42, "editor"));
            tx.Set(CloudTelegramRecords.DeliveryKey(900, attempt.ToString("D")), new CloudTelegramDelivery(attempt.ToString("D"),
                900, "completion", 71, 42, "editor", "Review", reviewToken, tx.UtcNow)
                { State = "Sent", ResponseChatId = 71, ResponseMessageId = 88 });
            return Task.FromResult(true);
        });
        using var probe = new LeaseReads(workspace.Name);
        using var http = new HttpClient(probe);
        var observed = AzureWorkspace.FromConnectionString(connection, workspace.Name, "radiomanagertests",
            new BlobClientOptions { Transport = new HttpClientTransport(http) });
        var review = new CloudTelegramReviewService(observed, 900);
        var action = new TelegramReviewAction(900, "bounded-review", 42, 900, 71, 88, reviewToken, true);
        await topics.SetMarkerAsync(subject.Id, subject.Revision, TopicMarker.Orange);
        var result = await review.DecideAsync(action, _ => "editor");
        check(result.Outcome == "accepted" && await topics.GetAsync(subject.Id) is { Location.Folder: SystemFolder.Inbox, Marker: TopicMarker.Orange },
            "cloud Review: marking does not invalidate the Telegram review action; the decision moves the same marked card");
        check(probe.RecordReadsUnderLease == 1 && probe.RecordReadsOutsideLease >= 8,
            "cloud Review: historical completion payloads are read outside the write lease, with one exact revalidation inside");
        probe.Reset();
        check((await review.DecideAsync(action, _ => "editor")).Outcome == "already-handled" && probe.RecordReadsOutsideLease == 0,
            "cloud Review: retained click receipt avoids rescanning history on replay");
        var current = (await topics.GetAsync(subject.Id))!;
        await new CloudCompositionService(workspace).MoveToFolderAsync(subject.Id, current.Revision, SystemFolder.Review);
        current = (await topics.GetAsync(subject.Id))!;
        await workspace.MutateAsync(async (tx, ct) =>
        {
            var completion = (await tx.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(attempt), ct))!;
            tx.Set(CloudRecords.CompletionKey(attempt), completion with { TopicRevision = current.Revision });
            return true;
        });
        probe.BeforeAcquire = async () =>
        {
            await topics.SaveAsync(subject.Id, new(current.Revision, current.OriginalContent, "Manual edit won", current.FinalContent));
        };
        check((await review.DecideAsync(action with { QueryId = "concurrent-edit" }, _ => "editor")).Outcome == "stale"
            && (await topics.GetAsync(subject.Id))!.Location.Folder == SystemFolder.Review,
            "cloud Review: a concurrent editorial change after the pinned lookup wins before mutation");
        var authorized = true;
        probe.BeforeAcquire = () => { authorized = false; return Task.CompletedTask; };
        check((await review.DecideAsync(action with { QueryId = "revoked-before-commit" }, _ => authorized ? "editor" : null)).Outcome == "unauthorized",
            "cloud Review: participant authorization is rechecked inside the actual mutation boundary");
        current = (await topics.GetAsync(subject.Id))!;
        var untitled = await topics.SaveAsync(current.Id, new(current.Revision, current.OriginalContent, " \t\u00a0", current.FinalContent));
        await workspace.MutateAsync(async (tx, ct) =>
        {
            var completion = (await tx.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(attempt), ct))!;
            tx.Set(CloudRecords.CompletionKey(attempt), completion with { TopicRevision = untitled.Revision });
            return true;
        });
        var acceptUntitled = action with { QueryId = "accept-untitled" };
        check(await review.DecideAsync(acceptUntitled, _ => "editor") is { Outcome: "title-required", ClearControls: false }
            && await review.DecideAsync(acceptUntitled, _ => "editor") is { Outcome: "title-required", ClearControls: false }
            && await topics.GetAsync(subject.Id) is { Location.Folder: SystemFolder.Review } unchanged && unchanged.Revision == untitled.Revision,
            "cloud Review: legacy accept and replay refuse an untitled story and leave controls and revision untouched");
        var composition = new CloudCompositionService(workspace);
        var original = (await topics.CreateAsync(new("First possible original", null, "", "fixture"))).Topic;
        var other = (await topics.CreateAsync(new("Second possible original", null, "", "fixture"))).Topic;
        var reject = action with { QueryId = "reject-untitled", Accept = false };
        foreach (var candidates in new[] { Array.Empty<Guid>(), new[] { original.Id, other.Id } })
        {
            await SetCandidates(candidates);
            var blocked = reject with { QueryId = "unresolved-reject-" + candidates.Length };
            check(await review.DecideAsync(blocked, _ => "editor") is { Outcome: "choose-original", ClearControls: false } &&
                await review.DecideAsync(blocked, _ => "editor") is { Outcome: "choose-original", ClearControls: false } &&
                await topics.GetAsync(subject.Id) is { Location.Folder: SystemFolder.Review } kept && kept.Revision == untitled.Revision &&
                (await composition.GetDuplicateTargetsAsync(subject.Id)).Select(t => t.Id).SequenceEqual(candidates),
                "cloud Review: unresolved legacy rejection and replay request an original, preserving revision and candidates: " + candidates.Length);
        }
        using (var telegram = new ReviewFeedback())
        using (var client = new HttpClient(telegram))
        using (var runtime = new CloudTelegramRuntime(workspace, new(900, "fixture_bot", "synthetic", () => new Dictionary<long, string> { [42] = "editor" },
            new Uri("https://console.example.test")), client))
        {
            // Same callback query on two admitted envelopes; only feedback is sent both times.
            const string query = "wire-choose-original";
            foreach (var update in new[] { 701L, 702L })
                await runtime.AcceptAsync(900, update, JsonSerializer.Serialize(new
                {
                    update_id = update, callback_query = new
                    {
                        id = query, data = "rv:" + reviewToken + ":r", from = new { id = 42, is_bot = false },
                        message = new { message_id = 88, chat = new { id = 71 }, from = new { id = 900, is_bot = true } }
                    }
                }));
            await runtime.DrainAsync();
            check(telegram.Calls.Count == 2 && telegram.Calls.All(call => call.Method == "answerCallbackQuery" &&
                call.Body.GetProperty("callback_query_id").GetString() == query &&
                call.Body.GetProperty("text").GetString()!.Contains("choose the original in the console", StringComparison.Ordinal)) &&
                (await topics.GetAsync(subject.Id)) is { Location.Folder: SystemFolder.Review } after && after.Revision == untitled.Revision,
                "cloud Review: replays answer via the real callback adapter without marking controls handled or sending a chat message");
        }
        await SetCandidates([other.Id]);
        probe.BeforeAcquire = () => workspace.MutateAsync((tx, _) =>
        {
            tx.Delete(CloudRecords.TopicKey(other.Id));
            tx.Delete(CloudRecords.LocationKey(other.Id));
            tx.Delete($"signal:prepare:{other.Id:D}");
            return Task.FromResult(true);
        });
        check(await review.DecideAsync(reject with { QueryId = "target-disappeared" }, _ => "editor") is { Outcome: "choose-original", ClearControls: false } &&
            await topics.GetAsync(other.Id) is null && await topics.GetAsync(subject.Id) is { Location.Folder: SystemFolder.Review } still && still.Revision == untitled.Revision,
            "cloud Review: concurrent deletion of the only saved original wins before the actual write lease");
        await SetCandidates([original.Id]);
        check(await review.DecideAsync(reject, _ => "editor") is { Outcome: "rejected", ClearControls: true } &&
            await topics.GetAsync(subject.Id) is { Location.Folder: SystemFolder.Duplicates } rejected && rejected.Title == untitled.Title &&
            (await composition.GetDuplicateTargetsAsync(subject.Id)).Single().Id == original.Id,
            "cloud Review: the same titleless duplicate can still be rejected when it has a known original");

        Task<bool> SetCandidates(Guid[] ids) => workspace.MutateAsync((tx, _) =>
        {
            tx.Set($"duplicate-links:{subject.Id:D}", new { TopicId = subject.Id, AttemptId = attempt, TargetIds = ids });
            return Task.FromResult(true);
        });
    }

    private sealed class ReviewFeedback : HttpMessageHandler
    {
        internal List<(string Method, JsonElement Body)> Calls { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Calls.Add((request.RequestUri!.Segments[^1], body.RootElement.Clone()));
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"result\":true}") };
        }
    }

    private sealed class LeaseReads(string workspace) : DelegatingHandler(new HttpClientHandler())
    {
        private bool held;
        public int RecordReadsUnderLease;
        public int RecordReadsOutsideLease;
        public Func<Task>? BeforeAcquire;
        public void Reset() { RecordReadsUnderLease = 0; RecordReadsOutsideLease = 0; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var lease = request.Headers.TryGetValues("x-ms-lease-action", out var actions) ? actions.Single() : null;
            if (lease == "acquire" && BeforeAcquire is { } before) { BeforeAcquire = null; await before(); }
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/" + workspace + "/records/", StringComparison.Ordinal))
            {
                if (held) Interlocked.Increment(ref RecordReadsUnderLease);
                else Interlocked.Increment(ref RecordReadsOutsideLease);
            }
            var response = await base.SendAsync(request, ct);
            if (response.IsSuccessStatusCode && lease is not null) held = lease == "acquire";
            return response;
        }
    }
}
