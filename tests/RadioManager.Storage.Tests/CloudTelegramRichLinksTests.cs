using RadioManager.Backend;
using RadioManager.Storage;
using RadioManager.Telegram;

public static partial class CloudTelegramTests
{
    internal static async Task RichLinksAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        using var telegram = new TelegramHttp(); using var client = new HttpClient(telegram);
        using var runtime = new CloudTelegramRuntime(workspace, Options(Bot), client);
        var topics = new CloudTopicService(workspace);
        var shows = new CloudCompositionService(workspace);
        var episodes = new CloudEpisodeService(workspace);
        const string article = "https://gazette.example.com/news/harbour";
        const string desk = "https://bulletin.example.org/news/background";
        const string appLink = "tg://resolve?domain=example";
        const string first = "📻 The harbour reopens. Read more\r\n\r\nProducer-only: desk copy";
        const string second = "Producer-only: desk copy\r\n\r\n📻 Read more about the harbour.";
        const string visible = "The harbour reopens.";
        static object Link(string text, string label, string url) => new { type = "text_link", offset = text.IndexOf(label, StringComparison.Ordinal), length = label.Length, url };

        async Task<Topic> Submit(int id, string body, bool caption, object[] entities, object[]? otherField = null)
        {
            var payload = Payload(id, id, caption ? null : body, caption: caption ? body : null,
                photo: caption ? new[] { new { file_id = "photo", width = 24, height = 24, file_size = 3 } } : null,
                entities: caption ? otherField : entities, captionEntities: caption ? entities : otherField,
                from: id == 1 ? new { id = Editor, is_bot = false, first_name = "Presenter", username = "nightdesk" } : null);
            await runtime.AcceptAsync(Bot, id, payload);
            await runtime.DrainAsync(default, waitForPacing: true);
            var receipt = await (await workspace.ReadAsync()).GetAsync<CloudTelegramSource>($"telegram-source:{Bot}:{Editor}:{id}");
            if (receipt?.TopicId is not Guid topicId || receipt.Payload != payload) throw new Exception("No byte-for-byte rich submission receipt.");
            return (await topics.GetAsync(topicId))!;
        }

        var fresh = await Submit(1, first, false, [Link(first, "Read more", article), Link(first, "desk copy", desk)]);
        var photo = await Submit(2, second, true, [Link(second, "desk copy", desk), Link(second, "Read more", article), Link(second, "📻", appLink)]);
        var captionOriginal = photo.OriginalContent;
        photo = await topics.SaveAsync(photo.Id, new(photo.Revision, captionOriginal, "Photo bulletin", desk));
        fresh = await topics.SaveAsync(fresh.Id, new(fresh.Revision, fresh.OriginalContent, "Current intake", visible));
        foreach (var item in new[] { fresh, photo }) await shows.AppendToCurrentAsync(item.Id, item.Revision, await episodes.GetCurrentAsync());
        var aired = (await episodes.AirCurrentAsync(await episodes.GetCurrentAsync())).HistoricalEpisode;
        var generation = (await workspace.ReadAsync()).Generation;
        var report = await new CloudNewsReportService(workspace).GenerateAsync(aired.Id);
        var visitor = (await (await new PublicEpisodeReader(workspace).OpenAsync()).EpisodeAsync(aired.Id))!;
        check(visitor.Stories.Select(s => s.Sender).SequenceEqual(["@nightdesk", null]) &&
            (await shows.GetEpisodeAsync(aired.Id)).Topics.Select(t => t.SenderLabel).SequenceEqual(["@nightdesk", null]),
            "presenter and visitor see only the verified submitting username, never the display name");
        check(report == $"• Current intake — {article}\n• Photo bulletin — {article}" && visitor.Stories.Select(s => s.Id).SequenceEqual([fresh.Id, photo.Id]) &&
            visitor.Stories.All(s => s.ArticleLinks.SequenceEqual([article])) && visitor.Stories[0].Body == visible && visitor.Stories[1].Body is null,
            "both report and visitor keep the rich article at its label and veto a private caption link copied into the body");
        check((await workspace.ReadAsync()).Generation == generation && (await topics.GetAsync(photo.Id))!.OriginalContent == captionOriginal &&
            (await ReadBytes(workspace, photo.Attachments.Single().Id)).SequenceEqual(telegram.FileBytes),
            "reading the just-aired caption changes neither its original nor its photo or the workspace");

        // The page is intentionally unavailable (.invalid fails the production URL policy before DNS).
        // A bare rich reference must take exactly the same article fallback as a bare URL, not publish its label.
        const string unavailable = "https://paper.invalid/news/harbour";
        const string reference = "/add_news Read more";
        const string words = "  Read more about the 📻 ferry here.\r\n\r\nThe timetable may change.  ";
        var richOnly = await Submit(3, reference, false, [Link(reference, "Read more", unavailable)]);
        var plainUrl = await Submit(4, unavailable, false, []);
        var prose = await Submit(5, "/add_news " + words, true, [Link("/add_news " + words, "here", unavailable)]);
        var literalLabel = await Submit(6, "Read more", false, []);
        var jobs = new CloudProcessingService(workspace);
        using var rejected = new HttpClient(new UnavailableTextModel());
        using var prepare = new TextPreparationService(topics, jobs, new CloudSearchService(workspace), new WebSourceService(),
            new(new Uri("https://model.invalid/"), "synthetic", "unavailable"), new() { MaximumModelAttempts = 1 }, rejected);
        async Task<Topic> Prepare(Topic item)
        {
            await prepare.PrepareAsync((await jobs.TryClaimAsync(item.Id, TimeSpan.FromMinutes(1)))!);
            return (await topics.GetAsync(item.Id))!;
        }
        var bare = await Prepare(richOnly); var ordinary = await Prepare(plainUrl); var written = await Prepare(prose);
        var (captionInput, addressing) = await topics.GetForPreparationAsync(photo.Id);
        check(bare.Title is null && bare.FinalContent == ordinary.FinalContent && bare.FinalContent.StartsWith("Unconfirmed lead retained", StringComparison.Ordinal) &&
            bare.Location.Folder == SystemFolder.AiProcessing && (await jobs.GetLatestPreparationDiagnosticsAsync(bare.Id)).Any(d => d.Code == PreparationDiagnosticCode.FetchIncomplete) &&
            written.FinalContent == words && SubmittedStory.Text(literalLabel, null) == "Read more" && SubmittedStory.Text(captionInput!, addressing) == second,
            "only a validated reference label takes the bare-article path; real story text, CRLF, and an ordinary Read more survive preparation");

        const string shown = "https://wire.example.com/news/visible";
        const string mixed = "📻 Story; details: " + shown + ". Source.";
        const string wrong = "https://bulletin.example.org/news/other-field";
        const string cut = "https://bulletin.example.org/news/split-character";
        var ambiguous = await Submit(7, mixed, true,
            [Link(mixed, "Source", article), Link(mixed, shown, desk), new { type = "url", offset = mixed.IndexOf(shown, StringComparison.Ordinal), length = shown.Length },
             new { type = "text_link", offset = 1, length = 1, url = cut }], [Link(mixed, "Source", wrong)]);
        // A presenter copying a URL into the body cannot legitimize an unbound target.
        ambiguous = await topics.SaveAsync(ambiguous.Id, new(ambiguous.Revision, ambiguous.OriginalContent, "Mixed receipt", string.Join('\n', wrong, cut, desk)));
        await shows.AppendToCurrentAsync(ambiguous.Id, ambiguous.Revision, await episodes.GetCurrentAsync());
        var mixedEpisode = (await episodes.AirCurrentAsync(await episodes.GetCurrentAsync())).HistoricalEpisode;
        var mixedReport = await new CloudNewsReportService(workspace).GenerateAsync(mixedEpisode.Id);
        var mixedStory = (await (await new PublicEpisodeReader(workspace).OpenAsync()).EpisodeAsync(mixedEpisode.Id))!.Stories.Single();
        check(mixedReport == $"• Mixed receipt — {shown} {article}" && mixedStory.ArticleLinks.SequenceEqual([shown, article]) && mixedStory.Body is null,
            "a wrong field, split UTF-16 span or two conflicting click targets cannot authorize a destination; independently supplied articles stay public");

        const string trailing = "Read the ferry bulletin. @radio_test";
        var marked = await Submit(8, trailing, false, [Link(trailing, "bulletin", unavailable),
            new { type = "mention", offset = trailing.IndexOf('@'), length = "@radio_test".Length }]);
        var (withReceipt, span) = await topics.GetForPreparationAsync(marked.Id);
        check(SubmittedStory.Text(withReceipt!, span) == "Read the ferry bulletin.", "a routing span following a rich label belongs to its wire-text offsets");
        await workspace.MutateAsync((tx, _) => { tx.Delete($"telegram-source:{Bot}:{Editor}:8"); return Task.FromResult(true); });
        var (withoutReceipt, oldSpan) = await topics.GetForPreparationAsync(marked.Id);
        check(SubmittedStory.Text(withoutReceipt!, oldSpan) == marked.OriginalContent, "without a matching rich receipt, raw Telegram offsets never cut different Markdown characters");

        const string offAirLabel = "Producer-only";
        var offAir = await Prepare(await Submit(9, offAirLabel, false, [Link(offAirLabel, offAirLabel, unavailable)]));
        var sourceStage = (await jobs.GetLatestPreparationDiagnosticsAsync(offAir.Id)).Single(d => d.Step == PreparationStep.Sources);
        check(offAir.Title is null && sourceStage.Code == PreparationDiagnosticCode.Validated,
            "an off-air label on a bare rich reference is retained for the evidence check instead of fetching its destination");

        const string handle = "@radio_test";
        const string vocative = "the ferry may reopen, reports the harbor bulletin.";
        const string subject = handle + ", the harbor bulletin, reports the ferry may reopen.";
        // The leading mention is the subject; the trailing display name is an actual recipient.
        const string tailName = "Radio Desk";
        const string linkedWire = subject + " " + tailName;
        var tailOffset = linkedWire.Length - tailName.Length;
        var linked = await Submit(12, linkedWire, false, [new { type = "mention", offset = 0, length = handle.Length },
            Link(linkedWire, subject[(handle.Length + 2)..], unavailable),
            new { type = "text_mention", offset = tailOffset, length = tailName.Length, user = new { id = Bot } }]);
        var linkedEdit = await topics.SaveAsync(linked.Id, new(linked.Revision, linked.OriginalContent, "Harbour desk", "Presenter edit."));
        var (linkedInput, linkedRoute) = await topics.GetForPreparationAsync(linked.Id);
        var linkedDraft = SubmittedStory.Text(linkedInput!, linkedRoute);
        var linkedResult = await Prepare(await jobs.RegenerateAsync(linked.Id, linkedEdit.Revision));
        check(linkedDraft == subject && linkedResult.FinalContent == subject && linkedResult.OriginalContent == linked.OriginalContent,
            "rich addressing keeps the grammatical subject and removes only the trailing recipient");

        foreach (var (id, text, expected) in new[] { (10, handle + ", " + vocative, vocative), (11, subject, subject) })
        {
            var submitted = await Submit(id, text, false, [new { type = "mention", offset = 0, length = handle.Length }]);
            var edited = await topics.SaveAsync(submitted.Id, new(submitted.Revision, text, "Harbour desk", "Keep this presenter edit until explicitly regenerated."));
            var before = (await workspace.ReadAsync()).Generation;
            var (input, route) = await topics.GetForPreparationAsync(edited.Id);
            var draft = SubmittedStory.Text(input!, route);
            var afterDraft = await workspace.ReadAsync();
            var queued = await jobs.RegenerateAsync(edited.Id, edited.Revision);
            var filed = await Prepare(queued);
            check(afterDraft.Generation == before && draft == expected && filed.FinalContent == expected && filed.OriginalContent == text,
                "draft recovery and explicit regeneration agree on the new submission: " + (id == 10 ? "direct address" : "grammatical subject"));
        }
    }

    private sealed class UnavailableTextModel : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest));
    }
}