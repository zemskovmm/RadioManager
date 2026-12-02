using System.Security.Cryptography;
using System.Text;
using RadioManager.Backend;
using RadioManager.Storage;

// The caller must supply an initialized, isolated real Storage/Azurite workspace.
// No SQL connection, in-memory provider or fabricated Storage responses are used.
public static class EditorialTests
{
    internal static async Task<string?> UseReviewedSummary(INewsReportService reports, Guid episode, Topic topic, string expected)
    {
        try { await reports.GenerateAsync(episode); }
        catch (ReportHeadlineReviewException review) when (review.TopicId == topic.Id && review.Revision == topic.Revision && review.SummaryForReview == expected)
        {
            return await reports.GenerateAsync(episode, reviewed: new Dictionary<Guid, ReportHeadlineChoice>
                { [topic.Id] = new(topic.Revision, false, SummaryReviewed: true) });
        }
        throw new InvalidOperationException("The unreviewed summary unexpectedly entered the report.");
    }

    public static async Task RunAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        var topics = new CloudTopicService(workspace);
        var clock = new EditorialClock();
        var episodes = new CloudEpisodeService(workspace, clock);
        var composition = new CloudCompositionService(workspace);
        var reports = new CloudNewsReportService(workspace);
        var prefix = "editorial:" + Guid.NewGuid().ToString("N") + ":";
        async Task Expect<T>(Func<Task> action, string label) where T : Exception
        {
            try { await action(); }
            catch (T) { check(true, label); return; }
            throw new InvalidOperationException("Expected " + typeof(T).Name + ": " + label);
        }

        var original = Encoding.UTF8.GetBytes("physical original\0voice/image\r\n😀");
        using var voice = new MemoryStream(original);
        using var image = new MemoryStream([0, 255, 1, 128, 32]);
        var intake = await topics.CreateAsync(new("original lead\r\nhttps://example.invalid/", null, "", "sender / channel", prefix + "delivery",
            [new("../../voice.ogg", "audio/ogg", AttachmentKind.OriginalVoice, voice), new("image.png", "image/png", AttachmentKind.OriginalImage, image)]));
        var topic = intake.Topic;
        check(intake.Created && topic.Revision == 1 && topic.Location == new TopicLocation(SystemFolder.RawInput, null, null), "intake creates one Raw Input Topic at revision one");
        check(voice.CanRead && image.CanRead && topic.Attachments.Count == 2, "incoming originals remain caller-owned and both metadata records commit");
        var attachment = topic.Attachments.Single(x => x.Kind == AttachmentKind.OriginalVoice);
        check(attachment.FileName == "../../voice.ogg" && attachment.ByteLength == original.Length && attachment.Sha256 == Convert.ToHexString(SHA256.HashData(original)), "original byte length, SHA256 and display filename round-trip exactly");
        async Task CheckOriginal(string label)
        {
            await using var stream = await topics.OpenAttachmentAsync(topic.Id, attachment.Id);
            using var bytes = new MemoryStream(); await stream.CopyToAsync(bytes);
            check(bytes.ToArray().SequenceEqual(original), label);
        }
        await CheckOriginal("committed original bytes are independently readable");
        await Expect<KeyNotFoundException>(() => topics.OpenAttachmentAsync(Guid.NewGuid(), attachment.Id), "attachment access requires the owning Topic");

        using var unreadDuplicate = new ReadProbeStream([], fail: true);
        var duplicate = await topics.CreateAsync(new("must not replace", "other", "other", "other", prefix + "delivery", [new("x", "text/plain", AttachmentKind.Attachment, unreadDuplicate)]));
        check(!duplicate.Created && duplicate.Topic.Id == topic.Id && !unreadDuplicate.ReadStarted && unreadDuplicate.CanRead, "deduplication precedes reading a duplicate stream, even one that throws");
        using var firstRaceStream = new ReadProbeStream([11, 22]);
        using var secondRaceStream = new ReadProbeStream([33, 44]);
        var deliveries = await Task.WhenAll(
            topics.CreateAsync(new("race", null, "", "source", prefix + "race", [new("first", "x/a", AttachmentKind.Attachment, firstRaceStream)])),
            new CloudTopicService(workspace).CreateAsync(new("race", null, "", "source", prefix + "race", [new("second", "x/a", AttachmentKind.Attachment, secondRaceStream)])));
        check(deliveries.Count(x => x.Created) == 1 && deliveries.Select(x => x.Topic.Id).Distinct().Count() == 1 && firstRaceStream.ReadStarted != secondRaceStream.ReadStarted, "concurrent delivery deduplication commits one Topic and reads only the winning original");
        var absent = await Task.WhenAll(topics.CreateAsync(new("absent", null, "", "source")), topics.CreateAsync(new("empty", null, "", "source", "")));
        check(absent.All(x => x.Created && x.Topic.SourceUniqueId is null) && absent[0].Topic.Id != absent[1].Topic.Id, "multiple missing/empty delivery identifiers are permitted and stored as null");
        var cases = await Task.WhenAll(topics.CreateAsync(new("case", null, "", "source", prefix + "Case")), topics.CreateAsync(new("case", null, "", "source", prefix + "case")));
        check(cases.All(x => x.Created) && cases[0].Topic.Id != cases[1].Topic.Id, "delivery identifiers preserve binary case-sensitive identity");
        var maxId = new string('d', 512);
        var maxIdentifier = await topics.CreateAsync(new("bounded identity", null, "", "source", maxId));
        check(maxIdentifier.Topic.SourceUniqueId == maxId, "maximum delivery identifier round-trips without truncation");
        await Expect<ArgumentException>(() => topics.CreateAsync(new("x", null, "", "source", new string('x', 513))), "delivery identifier length validation remains 512 characters");
        using var invalidMetadata = new ReadProbeStream([], fail: true);
        await Expect<ArgumentException>(() => topics.CreateAsync(new("x", null, "", "source", Attachments: [new("x", new string('m', 256), AttachmentKind.Attachment, invalidMetadata)])), "attachment media-type bound is validated before reading bytes");
        check(!invalidMetadata.ReadStarted && invalidMetadata.CanRead, "rejected metadata leaves caller-owned input untouched");
        var beforeFailure = await workspace.ReadAsync();
        var topicCountBeforeFailure = beforeFailure.Keys("topic:").Count();
        var sourceCountBeforeFailure = beforeFailure.Keys("source:").Count();
        using var partial = new MemoryStream([9, 8, 7]);
        using var failed = new ReadProbeStream([], fail: true);
        await Expect<IOException>(() => topics.CreateAsync(new("failed", null, "", "source", prefix + "failure", [new("durable first", "x/a", AttachmentKind.Attachment, partial), new("broken", "x/a", AttachmentKind.Attachment, failed)])), "a failed original prevents partial Topic/source visibility");
        var afterFailure = await workspace.ReadAsync();
        check(afterFailure.Keys("topic:").Count() == topicCountBeforeFailure && afterFailure.Keys("source:").Count() == sourceCountBeforeFailure, "failed intake publishes neither a partial Topic nor its source receipt");
        var retry = await topics.CreateAsync(new("retry", null, "", "source", prefix + "failure"));
        check(retry.Created, "failed intake did not reserve the delivery identifier");
        await CheckOriginal("a failed different upload does not delete referenced originals");

        var beforeSave = topic;
        var signalBeforeSave = await (await workspace.ReadAsync()).GetAsync<CloudWorkSignal>("signal:prepare:" + topic.Id.ToString("D"));
        topic = await topics.SaveAsync(topic.Id, new(topic.Revision, new string('o', 120_000), "Manual", new string('f', 180_000)));
        check(topic.Revision == beforeSave.Revision + 1 && topic.OriginalContent.Length == 120_000 && topic.FinalContent.Length == 180_000 && topic.Source == beforeSave.Source && topic.SourceUniqueId == beforeSave.SourceUniqueId && topic.Location == beforeSave.Location, "large editorial saves have no AI summary/Table-property cap and preserve provenance/location");
        var savedSnapshot = await topics.GetAsync(topic.Id);
        check(savedSnapshot is not null && savedSnapshot.FinalContent == topic.FinalContent && savedSnapshot.OriginalContent == topic.OriginalContent, "large editorial fields read back through real immutable Blob-backed records");
        check(await (await workspace.ReadAsync()).GetAsync<CloudWorkSignal>("signal:prepare:" + topic.Id.ToString("D")) == signalBeforeSave, "manual save does not create or refresh preparation work");
        await Expect<EditorialConflictException>(() => topics.SaveAsync(topic.Id, new(beforeSave.Revision, "stale", null, "stale")), "stale editor cannot overwrite a committed save");
        var saveRace = await Task.WhenAll(Try(() => topics.SaveAsync(topic.Id, new(topic.Revision, "winner one", "one", "final one"))), Try(() => new CloudTopicService(workspace).SaveAsync(topic.Id, new(topic.Revision, "winner two", "two", "final two"))));
        check(saveRace.Count(x => x is null) == 1 && saveRace.Count(x => x is EditorialConflictException) == 1, "concurrent editors produce exactly one commit and one stale conflict");
        topic = (await topics.GetAsync(topic.Id))!;
        await Expect<ProcessingEntryProhibitedException>(() => composition.MoveToFolderAsync(topic.Id, topic.Revision, SystemFolder.AiProcessing), "prepared material cannot silently enter processing");
        await CheckOriginal("editorial corrections do not mutate physical originals");

        var slot = await episodes.GetCurrentAsync();
        check(slot.Episode is null, "isolated fixture begins with a virtual current slot");
        var createRace = await Task.WhenAll(episodes.CreateCurrentAsync(slot.Generation), new CloudEpisodeService(workspace, clock).CreateCurrentAsync(slot.Generation));
        check(createRace.Count(x => x.Created) == 1 && createRace[0].Episode.Id == createRace[1].Episode.Id && createRace.All(x => x.Episode.Revision == 1 && x.Episode.IsCurrent), "concurrent explicit creation shares one lazy current identity without revision increments");
        var episode = createRace[0].Episode;
        await Expect<EpisodeNotAiredException>(() => reports.GenerateAsync(episode.Id), "report service refuses an unaired episode even if requested directly");
        await Expect<EpisodeConflictException>(() => episodes.SaveVirtualCurrentAsync(slot, null, "stale", false), "a stale virtual edit cannot target the newly persisted current episode");
        await Expect<EpisodeConflictException>(() => episodes.AirCurrentAsync(slot), "a stale virtual airing cannot roll over a newly persisted episode");
        episode = await episodes.SaveAsync(episode.Id, new(episode.Revision, null, null, false));
        check(episode.Theme is null && episode.BroadcastDate is null && episode.Revision == 2, "null theme/date round-trip without coercing unset to blank");
        episode = await episodes.SaveAsync(episode.Id, new(episode.Revision, null, "", false));
        check(episode.Theme == "", "explicitly blank theme remains distinct from null");
        var oldEpisode = episode;
        episode = await episodes.SaveAsync(episode.Id, new(episode.Revision, null, null, true));
        check(episode.Aired && !episode.IsCurrent && episode.Theme is null && episode.BroadcastDate == clock.LocalDate && episode.Revision == oldEpisode.Revision + 1, "first airing uses injected local date, retains null theme and makes history");
        var nextSlot = await episodes.GetCurrentAsync();
        check(nextSlot.Episode is null && nextSlot.Generation == slot.Generation + 1, "airing advances the logical slot once to virtual empty current");
        await Expect<EpisodeConflictException>(() => episodes.SaveAsync(episode.Id, new(oldEpisode.Revision, null, "stale", false)), "stale episode edit conflicts after airing");
        episode = await episodes.SaveAsync(episode.Id, new(episode.Revision, episode.BroadcastDate, "manual", false));
        episode = await episodes.SaveAsync(episode.Id, new(episode.Revision, episode.BroadcastDate, "manual", true));
        check(!episode.IsCurrent && episode.BroadcastDate == clock.LocalDate && (await episodes.GetCurrentAsync()).Generation == nextSlot.Generation, "historical aired toggles preserve date and never promote history or roll the current slot");
        var second = await episodes.SaveVirtualCurrentAsync(nextSlot, new DateOnly(2001, 2, 3), null, false);
        var airedSecond = await episodes.AirCurrentAsync(new(nextSlot.Generation, second));
        check(airedSecond.HistoricalEpisode.BroadcastDate == new DateOnly(2001, 2, 3) && airedSecond.HistoricalEpisode.Theme is null && airedSecond.Current.Episode is null, "air action preserves existing date and returns the next virtual slot");
        var emptyAired = await episodes.AirCurrentAsync(airedSecond.Current);
        check(emptyAired.HistoricalEpisode.Aired && !emptyAired.HistoricalEpisode.IsCurrent && emptyAired.HistoricalEpisode.Revision == 2, "airing a virtual empty episode persists history at revision two");
        await Expect<EpisodeConflictException>(() => episodes.CreateCurrentAsync(nextSlot.Generation), "obsolete slot generation cannot create a new current episode");

        var moved = await composition.MoveToEpisodeAsync(topic.Id, topic.Revision, episode);
        check(moved.Id == topic.Id && moved.Revision == topic.Revision + 1 && moved.Location == new TopicLocation(null, episode.Id, 0), "historical append moves rather than copies and begins order zero");
        var contents = await composition.GetEpisodeAsync(episode.Id);
        check(contents.Episode.Revision == episode.Revision + 1 && contents.Topics.Single().Id == topic.Id, "membership move bumps destination revision once");
        await Expect<EpisodeConflictException>(() => composition.RemoveToInboxAsync(moved.Id, moved.Revision, episode.Revision), "stale source composition revision prevents removal");
        await Expect<EpisodeConflictException>(() => composition.MoveToEpisodeAsync(moved.Id, moved.Revision, contents.Episode), "an episode member requires an explicit observed source revision even for a no-op");
        var noOp = await composition.MoveToEpisodeAsync(moved.Id, moved.Revision, contents.Episode, contents.Episode.Revision);
        check(noOp.Revision == moved.Revision && (await episodes.GetAsync(episode.Id))!.Revision == contents.Episode.Revision, "same-location no-op preserves Topic and episode revisions");
        var historicalEdit = await topics.SaveAsync(moved.Id, new(moved.Revision, "historical original correction", null, "historical manual material"));
        check(historicalEdit.Location == moved.Location && (await episodes.GetAsync(episode.Id))!.Revision == contents.Episode.Revision, "historical editorial save remains editable without changing composition revision");
        var wording = await reports.GetWordingAsync();
        var updatedWording = await reports.SaveWordingAsync(wording with { Opening = "", Closing = "Until our next broadcast!" });
        await Expect<NewsReportWordingConflictException>(() => reports.SaveWordingAsync(wording), "a stale presenter cannot overwrite newer report wording");
        var freshReports = new CloudNewsReportService(workspace);
        var beforeReport = await workspace.ReadAsync();
        check(await freshReports.GetWordingAsync() == updatedWording && await freshReports.GenerateAsync(episode.Id) == "historical manual material\n\nUntil our next broadcast!" &&
            (await workspace.ReadAsync()).Generation == beforeReport.Generation, "regenerating reads saved editorial text and sign-off, omits the blank opening, and commits nothing");
        const string offAir = "Call the producer on 555 0142 before air";
        const string fallback = "Unconfirmed submitted note: “" + offAir + "”. Supporting details could not be verified.";
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, offAir, offAir + ".", fallback));
        check(await reports.GenerateAsync(episode.Id) == "Supporting details could not be verified.\n\nUntil our next broadcast!" &&
            (await topics.GetAsync(historicalEdit.Id))!.FinalContent == fallback, "neither the private fallback quote nor its submission-derived headline enters the recap; the saved lead is untouched");
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, historicalEdit.OriginalContent, offAir, historicalEdit.FinalContent));
        check(await freshReports.GenerateAsync(episode.Id) == "Supporting details could not be verified.\n\nUntil our next broadcast!" &&
            (await topics.GetAsync(historicalEdit.Id))!.FinalContent == fallback, "removing the final period from a private headline never puts the callback in listener copy");
        const string dottedCallback = "Call the producer on 555.0142 before air\nThe public briefing is on Friday.";
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, offAir, offAir, dottedCallback));
        var noSummaryApproval = new Dictionary<Guid, ReportHeadlineChoice> { [historicalEdit.Id] = new(historicalEdit.Revision, false) };
        check(await Try(() => freshReports.GenerateAsync(episode.Id, reviewed: noSummaryApproval)) is ReportHeadlineReviewException pending &&
            pending.SummaryForReview == dottedCallback && pending.Headline == "" && pending.Revision == historicalEdit.Revision,
            "a reformatted private callback cannot enter the report without reviewing the full saved summary; its known-private title is not offered");
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, offAir, offAir, "The public briefing is on Friday."));
        var staleApproval = new Dictionary<Guid, ReportHeadlineChoice> { [historicalEdit.Id] = noSummaryApproval[historicalEdit.Id] with { SummaryReviewed = true } };
        await Expect<ReportHeadlineReviewException>(() => freshReports.GenerateAsync(episode.Id, reviewed: staleApproval), "the previous revision's summary approval cannot release a changed summary");
        check(await UseReviewedSummary(reports, episode.Id, historicalEdit, historicalEdit.FinalContent) == "The public briefing is on Friday.\n\nUntil our next broadcast!", "a body-only correction cannot republish a retained private fallback headline");
        const string listenerSummary = "The briefing may move, pending approval.\n\nhttps://news.example.test/briefing";
        var withHeading = offAir + "\r\n\r\n" + listenerSummary;
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, offAir, offAir, withHeading));
        check(await UseReviewedSummary(freshReports, episode.Id, historicalEdit, listenerSummary) == listenerSummary + "\n\nUntil our next broadcast!" &&
            (await topics.GetAsync(historicalEdit.Id))!.FinalContent == withHeading, "a private first line stays out of listener copy without changing the saved summary, qualification or source");
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, offAir, null, withHeading));
        check(await UseReviewedSummary(freshReports, episode.Id, historicalEdit, listenerSummary) == listenerSummary + "\n\nUntil our next broadcast!", "clearing the title field does not publish its private copy in the saved summary");
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, offAir, offAir, offAir));
        check(await freshReports.GenerateAsync(episode.Id) == "Supporting details could not be verified.\n\nUntil our next broadcast!", "a summary consisting only of a private headline cannot become a story");
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, offAir, offAir, listenerSummary + "\nAside: “" + offAir + "”."));
        await Expect<ReportSummaryNeededException>(() => freshReports.GenerateAsync(episode.Id), "an excluded headline inside a paragraph requires an edit rather than copying or clipping the paragraph");
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, offAir, null, historicalEdit.FinalContent));
        await Expect<ReportSummaryNeededException>(() => freshReports.GenerateAsync(episode.Id), "clearing a private title does not release a quoted callback still identifiable from the original");
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, "", null, historicalEdit.FinalContent));
        var titleOnly = new Dictionary<Guid, ReportHeadlineChoice> { [historicalEdit.Id] = new(historicalEdit.Revision, false) };
        await Expect<ReportHeadlineReviewException>(() => freshReports.GenerateAsync(episode.Id, reviewed: titleOnly), "a headline-only choice cannot approve summary text when the old private title cannot be identified");
        // The voice/image originals on this topic can supply a fallback headline even when its caption was empty.
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, "", offAir, "The public briefing is on Friday."));
        check(await UseReviewedSummary(reports, episode.Id, historicalEdit, historicalEdit.FinalContent) == "The public briefing is on Friday.\n\nUntil our next broadcast!", "a retained off-air media headline is not public evidence after a body-only correction");
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, "", offAir + "!", historicalEdit.FinalContent));
        await Expect<ReportHeadlineReviewException>(() => freshReports.GenerateAsync(episode.Id), "editing a previously private title after correcting the summary still requires a listener decision");
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, "", null, historicalEdit.FinalContent));
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, "", "Briefing on Friday", historicalEdit.FinalContent));
        await Expect<ReportHeadlineReviewException>(() => freshReports.GenerateAsync(episode.Id), "clearing and re-entering the headline does not reset its private origin");
        var confirmed = new Dictionary<Guid, ReportHeadlineChoice> { [historicalEdit.Id] = new(historicalEdit.Revision, true, SummaryReviewed: true) };
        check(await freshReports.GenerateAsync(episode.Id, reviewed: confirmed) == "Briefing on Friday\nThe public briefing is on Friday.\n\nUntil our next broadcast!", "a presenter can explicitly use the reviewed summary and rewritten editorial headline for this report");
        var districts = string.Join(", ", Enumerable.Range(1, 80).Select(i => $"district {i}"));
        var qualified = $"The ferry timetable could change. The proposal covers {districts}, but only if the independent inspection is approved.";
        var bareSource = "\n\nhttps://news.example.test/bulletin/" + new string('a', 130);
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, offAir, null, qualified + bareSource));
        check(await UseReviewedSummary(reports, episode.Id, historicalEdit, qualified + bareSource) == qualified + bareSource + "\n\nUntil our next broadcast!", "a valid two-sentence summary keeps its final condition and complete bare publisher URL even when attribution takes it over 1200 characters");
        const string lead = "The ferry may return.\nFunding is not yet confirmed.";
        const string references = "\n\n**Web research references**\n\n- Regional bulletin — https://news.example.test/ferry";
        var longNotes = string.Concat(Enumerable.Repeat("Discuss the earlier timetable. ", 50));
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, historicalEdit.OriginalContent, "The ferry may return.", lead + references + "\n\n## Presenter notes\n" + longNotes));
        await Expect<ReportHeadlineReviewException>(() => reports.GenerateAsync(episode.Id, reviewed: confirmed), "a repeated headline with unknown origin still requires a current decision");
        confirmed[historicalEdit.Id] = new(historicalEdit.Revision, true, SummaryReviewed: true);
        check(await reports.GenerateAsync(episode.Id, reviewed: confirmed) == lead + references + "\n\nUntil our next broadcast!", "report omits marked presenter notes, states an approved repeated headline just once, and retains the qualification and references");
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, offAir, null, lead + "\n\n## Presenter notes\n" + offAir + references));
        await Expect<ReportSummaryNeededException>(() => reports.GenerateAsync(episode.Id), "research attribution placed inside a private aside is not silently dropped or copied with the notes");
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, offAir, null, lead + "\n\n## Presenter notes\n" + offAir + bareSource));
        await Expect<ReportSummaryNeededException>(() => reports.GenerateAsync(episode.Id), "a bare publisher URL inside private notes also requires an explicit editorial boundary");
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, offAir, "The ferry may return.", lead + "\n" + longNotes + "The operator has since withdrawn the proposal." + bareSource));
        await Expect<ReportSummaryNeededException>(() => reports.GenerateAsync(episode.Id), "oversized unmarked notes require an editorial summary rather than clipping a late correction or its attribution");
        var removed = await composition.RemoveToInboxAsync(historicalEdit.Id, historicalEdit.Revision, contents.Episode.Revision);
        check(removed.Location == new TopicLocation(SystemFolder.Inbox, null, null) && (await episodes.GetAsync(episode.Id))!.Revision == contents.Episode.Revision + 1, "episode removal returns same Topic to Inbox and bumps source once");
        await Expect<EditorialConflictException>(() => composition.RemoveToInboxAsync(removed.Id, removed.Revision, contents.Episode.Revision + 1), "remove-to-inbox requires episode membership");
        var moveRace = await Task.WhenAll(Try(() => composition.MoveToFolderAsync(removed.Id, removed.Revision, SystemFolder.Review)), Try(() => new CloudCompositionService(workspace).MoveToFolderAsync(removed.Id, removed.Revision, SystemFolder.Duplicates)));
        check(moveRace.Count(x => x is null) == 1 && moveRace.Count(x => x is EditorialConflictException) == 1, "competing moves preserve one location with one revision winner");

        var appendSlot = await episodes.GetCurrentAsync();
        var firstAppend = await composition.AppendToCurrentAsync(absent[0].Topic.Id, absent[0].Topic.Revision, appendSlot);
        var currentContents = await composition.GetCurrentAsync();
        check(currentContents.Current.Generation == appendSlot.Generation && currentContents.Current.Episode is { Revision: 2, IsCurrent: true } && currentContents.Topics.Single().Id == firstAppend.Id && firstAppend.Location.EpisodeOrder == 0, "first append lazily persists current identity and atomically bumps its composition");
        await Expect<EpisodeConflictException>(() => composition.AppendToCurrentAsync(absent[1].Topic.Id, absent[1].Topic.Revision, appendSlot), "old virtual append cannot target the current episode another action materialized");
        var secondAppend = await composition.AppendToCurrentAsync(absent[1].Topic.Id, absent[1].Topic.Revision, currentContents.Current);
        check(secondAppend.Location.EpisodeOrder == 1 && secondAppend.Location.EpisodeId == firstAppend.Location.EpisodeId, "subsequent current append retains identity and appends at maximum order plus one");
        await Expect<EpisodeConflictException>(() => composition.AppendToCurrentAsync(retry.Topic.Id, retry.Topic.Revision, currentContents.Current), "persisted-current append rejects stale episode revision");
        var observedForAirRace = await episodes.GetCurrentAsync();
        var appendAirRace = await Task.WhenAll(Try(() => composition.AppendToCurrentAsync(retry.Topic.Id, retry.Topic.Revision, observedForAirRace)), Try(() => episodes.AirCurrentAsync(observedForAirRace)));
        check(appendAirRace.Count(x => x is null) == 1 && appendAirRace.Count(x => x is EpisodeConflictException) == 1, "append versus airing has exactly one observed-slot winner and cannot redirect a stale action");
        var folderContents = await composition.GetFolderAsync(SystemFolder.RawInput);
        check(folderContents.Select(x => x.Id).SequenceEqual(folderContents.OrderBy(x => x.Id.ToString("D"), StringComparer.Ordinal).Select(x => x.Id)), "system folder ordering is stable ordinal UUID ascending");
        await Expect<ArgumentOutOfRangeException>(() => composition.GetFolderAsync((SystemFolder)999), "unknown folder values are rejected");

        var processing = (await topics.CreateAsync(new("preserved original", "human title", "", "source"))).Topic;
        processing = await composition.MoveToFolderAsync(processing.Id, processing.Revision, SystemFolder.AiProcessing);
        var active = new ProcessingDiagnostics(processing.Id, Guid.NewGuid(), 7, DateTime.UtcNow.AddMinutes(2), DateTime.UtcNow.AddMinutes(3), 4, ProcessingStage.Preparing, ProcessingError.ModelUnavailable, DateTime.UtcNow);
        await workspace.MutateAsync((tx, _) => { tx.Set(CloudRecords.ProcessingKey(processing.Id), active with { UpdatedAtUtc = tx.UtcNow }); return Task.FromResult(true); });
        await Expect<EditingProhibitedException>(() => topics.SaveAsync(processing.Id, new(processing.Revision - 1, "bad", null, "bad")), "processing edit prohibition takes precedence over stale revision");
        processing = await composition.MoveToFolderAsync(processing.Id, processing.Revision, SystemFolder.RawInput);
        var cancelled = await (await workspace.ReadAsync()).GetAsync<ProcessingDiagnostics>(CloudRecords.ProcessingKey(processing.Id));
        check(cancelled is { AttemptId: null, LeaseUntilUtc: null, RetryAtUtc: null, Stage: ProcessingStage.Cancelled } && cancelled.AttemptNumber == active.AttemptNumber && cancelled.FailureCount == active.FailureCount && cancelled.Error == active.Error, "moving out cancels ownership/retry while retaining diagnostic counters and error");
        check(processing.OriginalContent == "preserved original" && processing.Title == "human title", "cancellation preserves original and human title");
        var signal = await (await workspace.ReadAsync()).GetAsync<CloudWorkSignal>("signal:prepare:" + processing.Id.ToString("D"));
        check(signal is null, "manual cancellation removes the preparation notification instead of reopening stopped work");
        processing = await composition.MoveToFolderAsync(processing.Id, processing.Revision, SystemFolder.Inbox);
        processing = await composition.MoveToFolderAsync(processing.Id, processing.Revision, SystemFolder.RawInput);
        var resumed = await workspace.ReadAsync();
        signal = await resumed.GetAsync<CloudWorkSignal>("signal:prepare:" + processing.Id.ToString("D"));
        var waiting = await resumed.GetAsync<ProcessingDiagnostics>(CloudRecords.ProcessingKey(processing.Id));
        check(signal is { Kind: "prepare" } && signal.Id == processing.Id.ToString("D") && waiting is { Stage: ProcessingStage.Waiting, AttemptId: null }
            && waiting.AttemptNumber == active.AttemptNumber && waiting.FailureCount == active.FailureCount,
            "explicit reentry restores durable preparation intent without erasing diagnostic history");

        // Seed a large composition through the public authoritative transaction API, then use real services.
        // A single reorder changes >100 logical records; no product cap or Table batch truncation is acceptable.
        var largeId = Guid.NewGuid();
        var memberIds = Enumerable.Range(0, 121).Select(_ => Guid.NewGuid()).ToArray();
        await workspace.MutateAsync((tx, _) =>
        {
            tx.Set(CloudRecords.EpisodeKey(largeId), new CloudEpisodeRecord(largeId, null, null, false, 1));
            for (var i = 0; i < memberIds.Length; i++) CloudRecords.SetTopic(tx, new(memberIds[i], "original " + i, null, "final " + i, "fixture", null, 1, new(null, largeId, i), []));
            return Task.FromResult(true);
        });
        var before = await composition.GetEpisodeAsync(largeId);
        var frozen = await workspace.ReadAsync();
        var reverse = memberIds.Reverse().ToArray();
        var reordered = await composition.ReorderAsync(before.Episode, reverse);
        check(reordered.Topics.Count == memberIds.Length && reordered.Topics.Select(x => x.Id).SequenceEqual(reverse) && reordered.Topics.Select(x => x.Location.EpisodeOrder).SequenceEqual(Enumerable.Range(0, memberIds.Length).Select(x => (long?)x)), "121-member reorder publishes all members in compact exact order");
        check(reordered.Episode.Revision == before.Episode.Revision + 1 && reordered.Topics.All(x => x.Revision == 2), "large reorder increments each Topic once and episode once");
        check((await CloudRecords.TopicAsync(frozen, memberIds[0]))!.Location.EpisodeOrder == 0 && (await CloudRecords.EpisodeAsync(frozen, largeId))!.Revision == 1, "a reader pinned before multi-batch reorder retains one immutable coherent snapshot");
        var roundTrip = await composition.GetEpisodeAsync(largeId);
        check(roundTrip.Topics.Select(x => x.Id).SequenceEqual(reverse) && roundTrip.Topics.All(x => x.Revision == 2), "fresh reader observes the complete committed large reorder");
        await Expect<ArgumentException>(() => composition.ReorderAsync(roundTrip.Episode, [memberIds[0], memberIds[0]]), "reorder rejects duplicate members before writing");
        await Expect<EpisodeConflictException>(() => composition.ReorderAsync(roundTrip.Episode, reverse[..^1]), "reorder rejects incomplete membership");
        await Expect<EpisodeConflictException>(() => composition.ReorderAsync(before.Episode, memberIds), "stale composition cannot reorder after publication");
        var race = await Task.WhenAll(Try(() => composition.ReorderAsync(roundTrip.Episode, memberIds)), Try(() => new CloudCompositionService(workspace).ReorderAsync(roundTrip.Episode, reverse)));
        check(race.Count(x => x is null) == 1 && race.Count(x => x is EpisodeConflictException) == 1, "competing large reorder requests serialize to one winner and one stale conflict");
        var afterRace = await composition.GetEpisodeAsync(largeId);
        check(afterRace.Episode.Revision == roundTrip.Episode.Revision + 1 && afterRace.Topics.All(x => x.Revision == 3), "large reorder race never double-increments members or episode");
        var late = (await topics.CreateAsync(new("late", null, "", "fixture"))).Topic;
        await composition.MoveToEpisodeAsync(late.Id, late.Revision, afterRace.Episode);
        await Expect<EpisodeConflictException>(() => composition.ReorderAsync(afterRace.Episode, afterRace.Topics.Select(x => x.Id).ToArray()), "append invalidates previously observed exact reorder membership");
        var listed = await episodes.ListAsync();
        check(listed.Where(x => !x.IsCurrent).Select(x => x.Id).SequenceEqual(listed.Where(x => !x.IsCurrent).OrderByDescending(x => x.BroadcastDate).ThenBy(x => x.Id.ToString("D"), StringComparer.Ordinal).Select(x => x.Id)), "historical navigation sorts date descending, undated last and UUID ascending");
        await CheckOriginal("original bytes survive episode changes, races and large commits");
        // The receiving bot's validated address spans can change punctuation in its fallback title.
        const string callback = "Call the producer on 555 0142 before air, @radio_test.";
        var address = SubmissionAddressing.Capture(callback, [new(callback.IndexOf(','), ", @radio_test".Length)]);
        var routed = (await topics.CreateAsync(new(callback, null, "", "Telegram", "telegram:313:100"))).Topic;
        var privateTitle = address.WithoutAddress(callback);
        var processor = new CloudProcessingService(workspace);
        var attempt = (await processor.TryClaimAsync(routed.Id, TimeSpan.FromMinutes(2)))!;
        routed = await processor.PublishAsync(attempt, new(fallback, privateTitle, PreparationDisposition.Inbox));
        const string publicText = "The briefing starts on Friday.\n\nhttps://news.example.test/briefing";
        routed = await topics.SaveAsync(routed.Id, new(routed.Revision, callback, routed.Title, publicText));
        var target = (await episodes.AirCurrentAsync(await episodes.GetCurrentAsync())).HistoricalEpisode;
        routed = await composition.MoveToEpisodeAsync(routed.Id, routed.Revision, target);
        var routedReport = await UseReviewedSummary(reports, target.Id, routed, publicText);
        var routingSafe = privateTitle == offAir + "." && routedReport!.Contains(publicText) && !routedReport.Contains(offAir);
        using var photo = new MemoryStream([1, 2, 3]);
        var broadcast = (await topics.CreateAsync(new("photo", null, "", "Telegram", "telegram:313:101", [new("local.png", "image/png", AttachmentKind.OriginalImage, photo)]))).Topic;
        broadcast = await topics.SaveAsync(broadcast.Id, new(broadcast.Revision, "photo", "Verified ferry timetable", publicText));
        await composition.MoveToEpisodeAsync(broadcast.Id, broadcast.Revision, (await episodes.GetAsync(target.Id))!);
        var mediaReport = await UseReviewedSummary(reports, target.Id, routed, publicText);
        check(routingSafe && mediaReport!.Contains("Verified ferry timetable\n" + publicText),
            $"report preserves headline provenance: private address-stripped fallback omitted={routingSafe}; independently edited Telegram media headline included={mediaReport!.Contains("Verified ferry timetable\n" + publicText)}");
        var old = (await topics.GetAsync(routed.Id))!;
        await workspace.MutateAsync((tx, _) => { tx.Delete("report-headline:" + old.Id.ToString("D")); return Task.FromResult(true); });
        await Expect<ReportHeadlineReviewException>(() => reports.GenerateAsync(target.Id), "an older unknown headline never enters listener copy by default");
        var priorChoices = new Dictionary<Guid, ReportHeadlineChoice> { [old.Id] = new(old.Revision, true) };
        old = await topics.SaveAsync(old.Id, new(old.Revision, callback, old.Title, publicText + " The time is provisional."));
        await Expect<ReportHeadlineReviewException>(() => reports.GenerateAsync(target.Id, reviewed: priorChoices), "a report-only headline choice cannot authorize a different saved revision");
        var untitled = (await topics.CreateAsync(new("Producer only", null, fallback, "Controlled source"))).Topic;
        untitled = await topics.SaveAsync(untitled.Id, new(untitled.Revision, untitled.OriginalContent, null, dottedCallback));
        var otherEpisode = (await episodes.AirCurrentAsync(await episodes.GetCurrentAsync())).HistoricalEpisode;
        await composition.MoveToEpisodeAsync(untitled.Id, untitled.Revision, otherEpisode);
        await Expect<ReportHeadlineReviewException>(() => reports.GenerateAsync(otherEpisode.Id), "removing the fallback label on an originally untitled private story still requires review");
        await InboxOrderInterleaving(workspace, check);
    }

    private static async Task InboxOrderInterleaving(AzureWorkspace workspace, Action<bool, string> check)
    {
        var connection = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_STORAGE")!;
        var reopened = AzureWorkspace.FromConnectionString(connection, workspace.Name, "radiomanagertests");
        ICompositionService first = new CloudCompositionService(workspace), second = new CloudCompositionService(reopened);
        var topics = new CloudTopicService(workspace);
        async Task<Guid[]> Inbox(ICompositionService composition) => (await composition.GetFolderAsync(SystemFolder.Inbox)).Select(t => t.Id).ToArray();
        async Task<Topic> Arrive(string title)
        {
            var raw = (await topics.CreateAsync(new("original", title, "prepared", "source"))).Topic;
            return await first.MoveToFolderAsync(raw.Id, raw.Revision, SystemFolder.Inbox);
        }

        await Arrive("One"); await Arrive("Two"); await Arrive("Three");
        var baseline = await Inbox(first);
        var reverse = baseline.Reverse().ToArray();
        await first.ReorderInboxAsync(baseline, reverse);
        check((await Inbox(second)).SequenceEqual(reverse), "reverse Inbox order is durable across independent Storage clients");
        check(await Try(() => second.ReorderInboxAsync(baseline, baseline)) is EditorialConflictException,
            "stale Inbox order is rejected even when membership is unchanged");
        var rotate = reverse.Skip(1).Append(reverse[0]).ToArray();
        var writers = await Task.WhenAll(Try(() => first.ReorderInboxAsync(reverse, baseline)), Try(() => second.ReorderInboxAsync(reverse, rotate)));
        check(writers.Count(e => e is null) == 1 && writers.Count(e => e is EditorialConflictException) == 1,
            "competing Inbox reorders have exactly one committed winner");
        var ranked = writers[0] is null ? baseline : rotate;
        var before = (await topics.GetAsync(ranked[0]))!;
        var edited = await topics.SaveAsync(before.Id, new(before.Revision, before.OriginalContent, "An editorial edit", before.FinalContent));
        var arrival = await Arrive("New Inbox item");
        check(await Try(() => second.ReorderInboxAsync(ranked, reverse)) is EditorialConflictException &&
            (await Inbox(second)).SequenceEqual(ranked.Append(arrival.Id)), "new Inbox arrival follows ranked items and invalidates stale membership");
        var moved = await second.AppendToCurrentAsync(edited.Id, edited.Revision, (await second.GetCurrentAsync()).Current);
        var episode = (await second.GetCurrentAsync()).Current.Episode!;
        await second.RemoveToInboxAsync(moved.Id, moved.Revision, episode.Revision);
        var after = await second.GetFolderAsync(SystemFolder.Inbox);
        check(after.Select(t => t.Id).SequenceEqual(ranked.Skip(1).Concat(new[] { edited.Id, arrival.Id }.Order())) &&
            after.Single(t => t.Id == edited.Id).Title == edited.Title, "return from an episode cannot restore an old Inbox rank or erase edited fields");
    }

    private static async Task<Exception?> Try(Func<Task> action)
    {
        try { await action(); return null; }
        catch (Exception error) { return error; }
    }

    private sealed class EditorialClock : TimeProvider
    {
        public DateOnly LocalDate => new(2032, 4, 6);
        public override DateTimeOffset GetUtcNow() => new(2032, 4, 5, 23, 30, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone("Editorial +02", TimeSpan.FromHours(2), "Editorial +02", "Editorial +02");
    }

    private sealed class ReadProbeStream(byte[] content, bool fail = false) : MemoryStream(content)
    {
        public bool ReadStarted { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted = true;
            if (fail) throw new IOException("Deliberately unreadable original.");
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
