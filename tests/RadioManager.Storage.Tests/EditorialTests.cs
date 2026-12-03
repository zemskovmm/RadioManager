using System.Security.Cryptography;
using System.Text;
using RadioManager.Backend;
using RadioManager.Storage;

// The caller must supply an initialized, isolated real Storage/Azurite workspace.
// No SQL connection, in-memory provider or fabricated Storage responses are used.
public static class EditorialTests
{
    internal static async Task<bool> NeedsListenerTitles(INewsReportService reports, Guid episode, string expected)
    {
        try { await reports.GenerateAsync(episode); }
        catch (ReportTitlesNeededException diagnostic) { return diagnostic.Message == "No report generated. No public headline is recorded for " + expected + ". A title shown in the console may be private or may have no record that it can be shared."; }
        return false;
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
        await Expect<TitleRequiredException>(() => composition.RemoveToInboxAsync(historicalEdit.Id, historicalEdit.Revision, contents.Episode.Revision),
            "untitled historical material cannot return to Inbox");
        var wording = await reports.GetWordingAsync();
        var updatedWording = await reports.SaveWordingAsync(wording with { Opening = "", Closing = "Until our next broadcast!" });
        await Expect<NewsReportWordingConflictException>(() => reports.SaveWordingAsync(wording), "a stale presenter cannot overwrite newer report wording");
        var freshReports = new CloudNewsReportService(workspace);
        check(await freshReports.GetWordingAsync() == updatedWording, "saved wording still round-trips independently of the listener list");
        await ListenerBulletList(workspace, freshReports, emptyAired.HistoricalEpisode, check);
        historicalEdit = await topics.SaveAsync(historicalEdit.Id, new(historicalEdit.Revision, historicalEdit.OriginalContent, "The ferry may return.", historicalEdit.FinalContent));
        var removed = await composition.RemoveToInboxAsync(historicalEdit.Id, historicalEdit.Revision, contents.Episode.Revision);
        check(removed.Location == new TopicLocation(SystemFolder.Inbox, null, null) && (await episodes.GetAsync(episode.Id))!.Revision == contents.Episode.Revision + 1, "episode removal returns same Topic to Inbox and bumps source once");
        await Expect<EditorialConflictException>(() => composition.RemoveToInboxAsync(removed.Id, removed.Revision, contents.Episode.Revision + 1), "remove-to-inbox requires episode membership");
        var moveRace = await Task.WhenAll(Try(() => composition.MoveToFolderAsync(removed.Id, removed.Revision, SystemFolder.Review)), Try(() => new CloudCompositionService(workspace).FileDuplicateAsync(removed.Id, removed.Revision, SystemFolder.Duplicates, absent[1].Topic.Id)));
        check(moveRace.Count(x => x is null) == 1 && moveRace.Count(x => x is EditorialConflictException) == 1, "competing moves preserve one location with one revision winner");

        var appendSlot = await episodes.GetCurrentAsync();
        var noTitle = absent[0].Topic;
        var beforeRejection = (await workspace.ReadAsync()).Generation;
        await Expect<TitleRequiredException>(() => composition.AppendToCurrentAsync(noTitle.Id, noTitle.Revision, appendSlot), "untitled append cannot materialize the virtual current episode");
        await Expect<TitleRequiredException>(() => composition.MoveToFolderAsync(noTitle.Id, noTitle.Revision, SystemFolder.Inbox), "untitled Raw Input cannot enter Inbox");
        check((await episodes.GetCurrentAsync()) == appendSlot && (await workspace.ReadAsync()).Generation == beforeRejection,
            "rejected admission leaves the authoritative manifest and virtual slot unchanged");
        var accepted = await topics.SaveAsync(noTitle.Id, new(noTitle.Revision, noTitle.OriginalContent, "A saved title", ""));
        var firstAppend = await composition.AppendToCurrentAsync(accepted.Id, accepted.Revision, appendSlot);
        var currentContents = await composition.GetCurrentAsync();
        check(currentContents.Current.Generation == appendSlot.Generation && currentContents.Current.Episode is { Revision: 2, IsCurrent: true } && currentContents.Topics.Single().Id == firstAppend.Id && firstAppend.Location.EpisodeOrder == 0, "first append lazily persists current identity and atomically bumps its composition");
        await Expect<EpisodeConflictException>(() => composition.AppendToCurrentAsync(absent[1].Topic.Id, absent[1].Topic.Revision, appendSlot), "old virtual append cannot target the current episode another action materialized");
        noTitle = await topics.SaveAsync(absent[1].Topic.Id, new(absent[1].Topic.Revision, absent[1].Topic.OriginalContent, " \t\u00a0", ""));
        await Expect<TitleRequiredException>(() => composition.MoveToEpisodeAsync(noTitle.Id, noTitle.Revision, currentContents.Current.Episode!), "generic move also rejects whitespace into persisted current");
        var review = await composition.MoveToFolderAsync(noTitle.Id, noTitle.Revision, SystemFolder.Review);
        await Expect<TitleRequiredException>(() => composition.MoveToFolderAsync(review.Id, review.Revision, SystemFolder.Inbox), "editorial Review acceptance needs a saved title");
        review = await topics.SaveAsync(review.Id, new(review.Revision, review.OriginalContent, "Repaired title", ""));
        var secondAppend = await composition.AppendToCurrentAsync(review.Id, review.Revision, currentContents.Current);
        check(secondAppend.Location.EpisodeOrder == 1 && secondAppend.Location.EpisodeId == firstAppend.Location.EpisodeId, "subsequent current append retains identity and appends at maximum order plus one");
        var renamed = await topics.SaveAsync(secondAppend.Id, new(secondAppend.Revision, secondAppend.OriginalContent, "Replacement", secondAppend.FinalContent));
        await Expect<EditorialConflictException>(() => topics.SaveAsync(renamed.Id, new(secondAppend.Revision, "stale", null, "stale")), "stale clearing remains a revision conflict");
        await Expect<TitleRequiredException>(() => topics.SaveAsync(renamed.Id, new(renamed.Revision, "ignored", "", "ignored")), "authoritative save rejects clearing a current episode title");
        check(await topics.GetAsync(renamed.Id) is { Title: "Replacement" } currentCopy && currentCopy.Revision == renamed.Revision && currentCopy.FinalContent == renamed.FinalContent,
            "the replacement and body survive refusal without consuming a revision");
        await Expect<EpisodeConflictException>(() => composition.AppendToCurrentAsync(retry.Topic.Id, retry.Topic.Revision, currentContents.Current), "persisted-current append rejects stale episode revision");
        var next = await topics.SaveAsync(retry.Topic.Id, new(retry.Topic.Revision, retry.Topic.OriginalContent, "Another title", ""));
        var observedForAirRace = await episodes.GetCurrentAsync();
        var appendAirRace = await Task.WhenAll(Try(() => composition.AppendToCurrentAsync(next.Id, next.Revision, observedForAirRace)), Try(() => episodes.AirCurrentAsync(observedForAirRace)));
        check(appendAirRace.Count(x => x is null) == 1 && appendAirRace.Count(x => x is EpisodeConflictException) == 1, "append versus airing has exactly one observed-slot winner and cannot redirect a stale action");
        // Keep the title admission fixtures out of later report-specific episodes, regardless of which action won the race.
        foreach (var id in new[] { firstAppend.Id, secondAppend.Id, next.Id })
        {
            var fixture = (await topics.GetAsync(id))!;
            if (fixture.Location.EpisodeId is Guid episodeId)
                await composition.MoveToFolderAsync(id, fixture.Revision, SystemFolder.RawInput, (await episodes.GetAsync(episodeId))!.Revision);
        }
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

        await RegenerateInProcessing(workspace, topics, check);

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
        // A prepared private fallback can survive headline punctuation, body edits, or a later rename.
        const string offAir = "Call the producer on 555 0142 before air";
        const string callback = offAir + ", @radio_test.";
        var address = SubmissionAddressing.Capture(callback, [new(callback.IndexOf(','), ", @radio_test".Length)]);
        var routed = (await topics.CreateAsync(new(callback, null, "", "Telegram", "telegram:313:100"))).Topic;
        var privateTitle = address.WithoutAddress(callback);
        var processor = new CloudProcessingService(workspace);
        var attempt = (await processor.TryClaimAsync(routed.Id, TimeSpan.FromMinutes(2)))!;
        routed = await processor.PublishAsync(attempt, new("Unconfirmed submitted note: “" + offAir + "”. Supporting details could not be verified.", privateTitle, PreparationDisposition.Inbox));
        var target = airedSecond.HistoricalEpisode;
        routed = await composition.MoveToEpisodeAsync(routed.Id, routed.Revision, target);
        check(privateTitle == offAir + "." && await NeedsListenerTitles(reports, target.Id, "story 1 (in episode order)"),
            "the original private fallback blocks the whole report without offering its text");
        var privateBody = privateTitle.Replace("555 0142", "555.0142") + "\nThe briefing starts on Friday.";
        routed = await topics.SaveAsync(routed.Id, new(routed.Revision, callback, offAir, privateBody));
        check(await NeedsListenerTitles(reports, target.Id, "story 1 (in episode order)"), "correcting private title punctuation and repeating it in a saved body does not make it public");
        routed = await topics.SaveAsync(routed.Id, new(routed.Revision, callback, null, privateBody));
        check(await NeedsListenerTitles(reports, target.Id, "story 1 (in episode order)"), "clearing a private title does not release its saved body as a substitute");
        routed = await topics.SaveAsync(routed.Id, new(routed.Revision, callback, "Briefing starts Friday", privateBody));
        check(await NeedsListenerTitles(reports, target.Id, "story 1 (in episode order)"), "clearing and rewriting a formerly private title does not create public provenance");

        using var photo = new MemoryStream([1, 2, 3]);
        var broadcast = (await topics.CreateAsync(new("photo", null, "", "Telegram", "telegram:313:101", [new("local.png", "image/png", AttachmentKind.OriginalImage, photo)]))).Topic;
        broadcast = await topics.SaveAsync(broadcast.Id, new(broadcast.Revision, "photo", "Verified ferry timetable", "A saved summary."));
        await composition.MoveToEpisodeAsync(broadcast.Id, broadcast.Revision, (await episodes.GetAsync(target.Id))!);
        var legacy = (await topics.CreateAsync(new("Old producer note", "Unclassified old title", "Old summary", "Controlled source"))).Topic;
        await workspace.MutateAsync((tx, _) => { tx.Delete("report-headline:" + legacy.Id.ToString("D")); return Task.FromResult(true); });
        await composition.MoveToEpisodeAsync(legacy.Id, legacy.Revision, (await episodes.GetAsync(target.Id))!);
        var untitled = (await topics.CreateAsync(new("Producer only", null, "An untitled saved summary.", "Controlled source"))).Topic;
        await composition.MoveToEpisodeAsync(untitled.Id, untitled.Revision, (await episodes.GetAsync(target.Id))!);
        var beforeFailedReport = await workspace.ReadAsync();
        check(await NeedsListenerTitles(reports, target.Id, "stories 1, 3, 4 (in episode order)"), "one non-disclosing diagnostic lists every private, unclassified or missing title in saved order");
        check((await workspace.ReadAsync()).Generation == beforeFailedReport.Generation && (await topics.GetAsync(routed.Id))!.FinalContent == privateBody,
            "an incomplete follow-up commits nothing and leaves the saved private material untouched");
        var programme = await composition.GetEpisodeAsync(target.Id);
        var publicStory = programme.Topics.Single(t => t.Id == broadcast.Id);
        publicStory = await composition.RemoveToInboxAsync(publicStory.Id, publicStory.Revision, programme.Episode.Revision);
        check(await NeedsListenerTitles(reports, target.Id, "any of the 3 stories in this episode"), "when every story lacks a shareable headline, explain it once without enumerating the entire episode");
        await composition.MoveToEpisodeAsync(publicStory.Id, publicStory.Revision, (await episodes.GetAsync(target.Id))!);
        foreach (var id in new[] { routed.Id, legacy.Id, untitled.Id })
        {
            var member = (await topics.GetAsync(id))!;
            await composition.MoveToFolderAsync(id, member.Revision, SystemFolder.RawInput, (await episodes.GetAsync(target.Id))!.Revision);
        }
        check(await reports.GenerateAsync(target.Id) == "• Verified ferry timetable", "independently edited Telegram media title prints without copying the saved body or local attachment");
        await InboxOrderInterleaving(workspace, check);
    }

    private static async Task RegenerateInProcessing(AzureWorkspace workspace, CloudTopicService topics, Action<bool, string> check)
    {
        var preparation = new CloudProcessingService(workspace);
        var story = (await topics.CreateAsync(new("Saved original", "manual title", "old body", "source"))).Topic;
        var ordinary = await preparation.RegenerateAsync(story.Id, story.Revision);
        check(ordinary.Title == story.Title && ordinary.FinalContent == "", "ordinary regeneration retains the manual title");
        var lease = TimeSpan.FromMinutes(2);
        var first = (await preparation.TryClaimAsync(story.Id, lease))!;
        var hash = new string('b', 64);
        foreach (var step in new[] { PreparationStep.Extraction, PreparationStep.Headline, PreparationStep.Editorial })
            await preparation.SaveIntermediateAsync(first, step, hash, "{}");
        check(await Try(() => preparation.RegenerateTextAndTitleAsync(story.Id, story.Revision)) is EditorialConflictException
            && (await topics.GetAsync(story.Id))!.Title == story.Title
            && await preparation.ReadIntermediateAsync(first, PreparationStep.Headline, hash) == "{}",
            "stale explicit regeneration retains title, work and cache");
        var results = await Task.WhenAll(Try(() => preparation.RegenerateTextAndTitleAsync(story.Id, ordinary.Revision)),
            Try(() => new CloudProcessingService(workspace).RegenerateTextAndTitleAsync(story.Id, ordinary.Revision)));
        check(results.Count(x => x is null) == 1 && results.Count(x => x is EditorialConflictException) == 1,
            "concurrent explicit regeneration accepts only one observed revision");
        var requeued = (await topics.GetAsync(story.Id))!;
        var wake = await (await workspace.ReadAsync()).GetAsync<CloudWorkSignal>("signal:prepare:" + story.Id.ToString("D"));
        check(requeued.Id == story.Id && requeued.Revision == ordinary.Revision + 1 && requeued.Location == ordinary.Location
            && requeued.Title is null && requeued.FinalContent == "" && requeued.OriginalContent == story.OriginalContent
            && wake is { Kind: "prepare" } && await preparation.GetDiagnosticsAsync(story.Id) is { Stage: ProcessingStage.Waiting, AttemptId: null, LeaseUntilUtc: null, RetryAtUtc: null },
            "same-Topic regeneration persists cleared fields and atomically resets ownership and signals replacement work");
        var claims = await Task.WhenAll(preparation.TryClaimAsync(story.Id, lease), new CloudProcessingService(workspace).TryClaimAsync(story.Id, lease));
        var next = claims.OfType<ProcessingAttempt>().Single();
        check(next != first && await preparation.ReadIntermediateAsync(next, PreparationStep.Extraction, hash) == "{}"
            && await preparation.ReadIntermediateAsync(next, PreparationStep.Headline, hash) is null && await preparation.ReadIntermediateAsync(next, PreparationStep.Editorial, hash) is null,
            "a single new token retains extraction but not stale headline or editorial results");
        check(await Try(() => new CloudCompositionService(workspace).MoveToFolderAsync(requeued.Id, requeued.Revision, SystemFolder.Inbox)) is TitleRequiredException
            && (await preparation.GetDiagnosticsAsync(requeued.Id))?.AttemptId == next.AttemptId,
            "refused manual Inbox movement leaves the active preparation token intact");
        check(await Try(() => preparation.SaveIntermediateAsync(first, PreparationStep.Headline, hash, "{}")) is ProcessingOwnershipException
            && await Try(() => preparation.PublishAsync(first, new("stale", "stale", PreparationDisposition.Inbox))) is ProcessingOwnershipException,
            "the replaced token can neither refill the cache nor publish after a new claim");
        var done = await preparation.PublishAsync(next, new("fresh body", "fresh title", PreparationDisposition.Inbox));
        check(done.Id == story.Id && done.Title == "fresh title" && done.FinalContent == "fresh body" && done.Location.Folder == SystemFolder.Inbox,
            "the replacement publishes freshly supplied copy on the original Topic");
    }

    private static async Task ListenerBulletList(AzureWorkspace workspace, INewsReportService reports, Episode emptyAired, Action<bool, string> check)
    {
        check(await reports.GenerateAsync(emptyAired.Id) is null, "an empty aired episode does not invent a listener follow-up");
        var topics = new CloudTopicService(workspace);
        var composition = new CloudCompositionService(workspace);
        const string article = "https://gazette.example.com/news/ferry";
        var linked = (await topics.CreateAsync(new("Sender comment: " + article, "The ferry may return",
            "The operator discusses a return.\n\nhttps://bulletin.example.org/news/research\n\n" + article +
            "\n\n## Presenter notes\nDo not read this out.\nhttps://private.example.org/not-for-listeners", "Controlled source"))).Topic;
        var unlinked = (await topics.CreateAsync(new("Producer only: https://other.example.com/callback", "Bridge opens Friday",
            """
            A saved summary with an inline URL (not a citation) https://gazette.example.com/callback.
            [internal](https://press.internal/news/bridge)
            [loopback](http://127.0.0.1/news/bridge)
            [credentials](https://user:password@gazette.example.com/news/bridge)
            [token](https://gazette.example.com/news/bridge?token=fixture-only)
            [private path](https://gazette.example.com/%70rivate/bridge)
            [attachment](https://gazette.example.com/topics/fake/attachments/fixture)
            [media file](https://gazette.example.com/assets/bridge%2Epng)
            [media path](https://gazette.example.com/videos/bridge)
            [media host](https://youtu.be/fixture)
            ![remote photo](https://images.example.com/bridge)
            ```
            https://notes.example.com/bridge
            ```
            ## Presenter notes
            https://private.example.org/callback
            """, "Controlled source"))).Topic;
        await composition.MoveToEpisodeAsync(linked.Id, linked.Revision, emptyAired);
        await composition.MoveToEpisodeAsync(unlinked.Id, unlinked.Revision, (await composition.GetEpisodeAsync(emptyAired.Id)).Episode);
        var before = await composition.GetEpisodeAsync(emptyAired.Id);
        await composition.ReorderAsync(before.Episode, [unlinked.Id, linked.Id]);
        var snapshot = await workspace.ReadAsync();
        check(await reports.GenerateAsync(emptyAired.Id) == "• Bridge opens Friday\n• The ferry may return — " + article,
            "follow-up is exactly one bullet per story in saved order and prefers the cited submitted article over another citation");
        check((await workspace.ReadAsync()).Generation == snapshot.Generation, "generating the follow-up does not commit anything");

        linked = (await topics.GetAsync(linked.Id))!;
        await topics.SaveAsync(linked.Id, new(linked.Revision, article, "Ferry trial starts Saturday", "One sentence without a citation."));
        check(await reports.GenerateAsync(emptyAired.Id) == "• Bridge opens Friday\n• Ferry trial starts Saturday — " + article,
            "generating again reads the current saved title and uses a vetted bare original as the only article link");

        unlinked = (await topics.GetAsync(unlinked.Id))!;
        foreach (var heading in new[] { "## **Presenter notes**", "### _Presenter_ **notes:** ###", "**Presenter notes**" })
        {
            unlinked = await topics.SaveAsync(unlinked.Id, new(unlinked.Revision, unlinked.OriginalContent, unlinked.Title,
                "A public summary without an article link.\n\n" + heading + "\n[Call sheet](https://gazette.example.com/crew/saturday)"));
            check(await reports.GenerateAsync(emptyAired.Id) == "• Bridge opens Friday\n• Ferry trial starts Saturday — " + article,
                "a link found only in off-air notes must not enter the listener report: " + heading);
        }
        const string researchLink = "https://bulletin.example.org/story/bridge-opening";
        await topics.SaveAsync(unlinked.Id, new(unlinked.Revision, unlinked.OriginalContent, unlinked.Title,
            "A saved briefing.\n\n**Web research references**\n\n- [Regional bulletin](<" + researchLink + ">) — ` " + researchLink + " `"));
        check(await reports.GenerateAsync(emptyAired.Id) == "• Bridge opens Friday — " + researchLink + "\n• Ferry trial starts Saturday — " + article,
            "the saved research footer can supply the public article without exporting attribution text");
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
        check(await Try(() => topics.SaveAsync(edited.Id, new(edited.Revision, "ignored", " \t", "ignored"))) is TitleRequiredException
            && await topics.GetAsync(edited.Id) is { Title: "An editorial edit" } retained && retained.Revision == edited.Revision && retained.FinalContent == edited.FinalContent,
            "Inbox refuses clearing the title and retains the replacement");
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
