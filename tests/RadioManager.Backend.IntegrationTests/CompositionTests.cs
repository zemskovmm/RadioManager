using System.Diagnostics;
using System.Text;
using MySqlConnector;
using RadioManager.Backend;

static class CompositionTests
{
    public static async Task Run(string cs, string root, Action<string> pass)
    {
        var topics = new TopicService(cs, new ManagedAttachmentStore(root));
        var episodes = new EpisodeService(cs);
        var service = new CompositionService(cs);
        await using var sql = new MySqlConnection(cs); await sql.OpenAsync();
        await InboxOrderInterleaving(cs, root, pass);
        // Finish any predecessor test's current episode and begin with a virtual slot.
        await episodes.AirCurrentAsync(await episodes.GetCurrentAsync());
        var virtualCurrent = await service.GetCurrentAsync();
        var count = await Scalar("SELECT COUNT(*) FROM Episodes");
        Check(virtualCurrent.Topics.Count == 0 && virtualCurrent.Current.Episode is null, "virtual empty contents");
        foreach (var missing in new[] { null, "", " \t\u00a0" })
        {
            var raw = (await topics.CreateAsync(new("needs a title", missing, "", "source"))).Topic;
            await Throws<TitleRequiredException>(() => service.AppendToCurrentAsync(raw.Id, raw.Revision, virtualCurrent.Current));
            await Throws<TitleRequiredException>(() => service.MoveToFolderAsync(raw.Id, raw.Revision, SystemFolder.Inbox));
            var review = await service.MoveToFolderAsync(raw.Id, raw.Revision, SystemFolder.Review);
            await Throws<TitleRequiredException>(() => service.MoveToFolderAsync(review.Id, review.Revision, SystemFolder.Inbox));
            Check((await topics.GetAsync(raw.Id)) is { Location.Folder: SystemFolder.Review } retained && retained.Title == missing && retained.Revision == review.Revision,
                "untitled Raw Input and Review admission rejections do not alter saved material");
        }
        await service.GetCurrentAsync();
        Check((await service.GetCurrentAsync()).Current == virtualCurrent.Current && await Scalar("SELECT COUNT(*) FROM Episodes") == count,
            "read and rejected append never materialize the virtual episode");
        var first = (await topics.CreateAsync(new("original", "title", "markdown", "source", "composition:original",
            [new("original.bin", "application/octet-stream", AttachmentKind.OriginalImage, new MemoryStream(Encoding.UTF8.GetBytes("unchanged bytes")))]))).Topic;
        // A trigger failure occurs after lazy episode creation and location assignment: all database writes roll back.
        await Exec("CREATE TRIGGER composition_fail BEFORE UPDATE ON Topics FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic composition failure'");
        await Throws<MySqlException>(() => service.AppendToCurrentAsync(first.Id, first.Revision, virtualCurrent.Current));
        await Exec("DROP TRIGGER composition_fail");
        Check((await service.GetCurrentAsync()).Current == virtualCurrent.Current && await Scalar("SELECT COUNT(*) FROM Episodes") == count, "lazy creation rollback");
        await Exec("CREATE TRIGGER composition_wait BEFORE UPDATE ON Topics FOR EACH ROW SET NEW.Title=IF(SLEEP(5)=0,NEW.Title,NEW.Title)");
        using (var midTransaction = new CancellationTokenSource())
        {
            var interruptedMove = service.AppendToCurrentAsync(first.Id, first.Revision, virtualCurrent.Current, cancellationToken: midTransaction.Token);
            var deadline = Stopwatch.StartNew();
            while (await Scalar("SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE STATE='User sleep' AND INFO LIKE 'UPDATE Topics SET Revision%'") == 0 && deadline.Elapsed < TimeSpan.FromSeconds(3))
                await Task.Delay(10);
            var reachedUpdate = deadline.Elapsed < TimeSpan.FromSeconds(3);
            midTransaction.Cancel();
            await Throws<OperationCanceledException>(() => interruptedMove);
            Check(reachedUpdate, "cancellation injected after lazy insertion and location update");
        }
        await Exec("DROP TRIGGER composition_wait");
        Check((await service.GetCurrentAsync()).Current == virtualCurrent.Current && await Scalar("SELECT COUNT(*) FROM Episodes") == count, "cancelled lazy materialization rolls back");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await Throws<OperationCanceledException>(() => service.AppendToCurrentAsync(first.Id, first.Revision, virtualCurrent.Current, cancellationToken: cancelled.Token));
        }
        Check((await topics.GetAsync(first.Id))!.Revision == first.Revision, "cancelled operation unchanged");
        var newcomers = await Task.WhenAll(Enumerable.Range(0, 12).Select(async i => (await topics.CreateAsync(new("concurrent " + i, "title " + i, "", "test"))).Topic));
        var additions = await Task.WhenAll(newcomers.Select(t => Win(() => service.AppendToCurrentAsync(t.Id, t.Revision, virtualCurrent.Current))));
        Check(additions.Count(x => x) == 1 && await Scalar("SELECT COUNT(*) FROM Episodes") == count + 1, "concurrent first adds have one observed-slot winner");
        var current = await service.GetCurrentAsync();
        first = await service.AppendToCurrentAsync(first.Id, first.Revision, current.Current);
        current = await service.GetCurrentAsync();
        var second = newcomers.First(x => x.Id != current.Topics[0].Id);
        second = await service.AppendToCurrentAsync(second.Id, second.Revision, current.Current);
        current = await service.GetCurrentAsync();
        Check(current.Topics.Count == 3 && first.Location.EpisodeId == current.Current.Episode!.Id, "first add materialization and append");
        Check((await service.GetFolderAsync(SystemFolder.RawInput)).Any(t => newcomers.Any(n => n.Id == t.Id)), "folder retrieval");
        pass("composition virtual reads, lazy rollback/cancellation and concurrent first additions");

        var late = (await topics.CreateAsync(new("untitled", null, "", "test"))).Topic;
        await Throws<TitleRequiredException>(() => service.MoveToEpisodeAsync(late.Id, late.Revision, current.Current.Episode!));
        await Throws<TitleRequiredException>(() => topics.SaveAsync(first.Id, new(first.Revision, "not saved", " \t", "not saved")));
        Check((await topics.GetAsync(first.Id)) is { } currentStory && currentStory.Revision == first.Revision && currentStory.Title == first.Title
            && currentStory.FinalContent == first.FinalContent && (await service.GetCurrentAsync()).Current == current.Current,
            "invalid move and save leave persisted current episode and story unchanged");

        var snapshot = await service.GetEpisodeAsync(current.Current.Episode!.Id);
        var originalOrder = snapshot.Topics.Select(t => t.Id).ToArray();
        await Throws<ArgumentException>(() => service.ReorderAsync(snapshot.Episode, [originalOrder[0], originalOrder[0], originalOrder[1]]));
        await Throws<EpisodeConflictException>(() => service.ReorderAsync(snapshot.Episode, originalOrder.Take(2).ToArray()));
        await Throws<EpisodeConflictException>(() => service.ReorderAsync(snapshot.Episode, [originalOrder[0], originalOrder[1], Guid.NewGuid()]));
        Check((await service.GetEpisodeAsync(snapshot.Episode.Id)).Episode.Revision == snapshot.Episode.Revision, "invalid reorder does not advance revision");
        // Fail after parked positions have begun changing, then confirm full order/revision rollback.
        await Exec("CREATE TRIGGER reorder_fail BEFORE UPDATE ON Topics FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic reorder failure'");
        await Throws<MySqlException>(() => service.ReorderAsync(snapshot.Episode, originalOrder.Reverse().ToArray()));
        await Exec("DROP TRIGGER reorder_fail");
        var unchanged = await service.GetEpisodeAsync(snapshot.Episode.Id);
        Check(unchanged.Episode == snapshot.Episode && unchanged.Topics.Select(x => x.Id).SequenceEqual(originalOrder), "parked order rollback");
        snapshot = await service.ReorderAsync(snapshot.Episode, originalOrder.Reverse().ToArray());
        Check(snapshot.Topics.Select(t => t.Id).SequenceEqual(originalOrder.Reverse()) && snapshot.Topics.Select(t => t.Location.EpisodeOrder).SequenceEqual(new long?[] { 0, 1, 2 }), "same-episode safe swaps");
        await Throws<EpisodeConflictException>(() => service.ReorderAsync(unchanged.Episode, originalOrder));
        await Throws<EpisodeConflictException>(() => episodes.SaveAsync(unchanged.Episode.Id, new(unchanged.Episode.Revision, null, "stale", false)));
        pass("exact membership, collision-free reorder and failed/stale reorder rollback");

        var beforeAiring = await service.GetCurrentAsync();
        var historical = (await episodes.AirCurrentAsync(beforeAiring.Current)).HistoricalEpisode;
        var remaining = newcomers.First(t => !originalOrder.Contains(t.Id));
        await Throws<EpisodeConflictException>(() => service.AppendToCurrentAsync(remaining.Id, remaining.Revision, beforeAiring.Current));
        await Throws<EpisodeConflictException>(() => service.AppendToCurrentAsync(remaining.Id, remaining.Revision, virtualCurrent.Current));
        Check((await service.GetCurrentAsync()).Current.Episode is null, "stale add never creates successor");
        first = (await topics.GetAsync(first.Id))!;
        first = await service.AppendToCurrentAsync(first.Id, first.Revision, (await service.GetCurrentAsync()).Current, historical.Revision);
        historical = (await episodes.GetAsync(historical.Id))!;
        var freshCurrent = (await service.GetCurrentAsync()).Current.Episode!;
        first = await service.MoveToEpisodeAsync(first.Id, first.Revision, historical, freshCurrent.Revision);
        historical = (await episodes.GetAsync(historical.Id))!;
        first = await service.RemoveToInboxAsync(first.Id, first.Revision, historical.Revision);
        Check(first.Location.Folder == SystemFolder.Inbox && first.SourceUniqueId == "composition:original" && first.Source == "source" && first.OriginalContent == "original" && first.FinalContent == "markdown", "moves retain Topic fields");
        foreach (var folder in new[] { SystemFolder.RawInput, SystemFolder.Review, SystemFolder.Duplicates, SystemFolder.ParsingErrors, SystemFolder.Inbox })
            first = folder == SystemFolder.Duplicates
                ? await service.FileDuplicateAsync(first.Id, first.Revision, folder, late.Id)
                : await service.MoveToFolderAsync(first.Id, first.Revision, folder);
        var oldTitle = first;
        first = await topics.SaveAsync(first.Id, new(first.Revision, first.OriginalContent, "replacement title", first.FinalContent));
        await Throws<EditorialConflictException>(() => topics.SaveAsync(first.Id, new(oldTitle.Revision, "stale", null, "stale")));
        await Throws<TitleRequiredException>(() => topics.SaveAsync(first.Id, new(first.Revision, "not saved", " \t", "not saved")));
        Check((await topics.GetAsync(first.Id)) is { } inbox && inbox.Revision == first.Revision && inbox.Title == "replacement title"
            && inbox.OriginalContent == first.OriginalContent && inbox.FinalContent == first.FinalContent, "replacement is retained after rejected Inbox saves");
        await Exec("UPDATE Topics SET Title=NULL WHERE Id=@id", first.Id); // Preserve/repair a predecessor's invalid Inbox row.
        first = await topics.SaveAsync(first.Id, new(first.Revision, first.OriginalContent, first.Title, first.FinalContent));
        Check(first.Title == "replacement title" && first.Location.Folder == SystemFolder.Inbox, "a legacy Inbox row can be repaired in place");
        var historicalStory = await service.MoveToEpisodeAsync(late.Id, late.Revision, (await episodes.GetAsync(historical.Id))!);
        historicalStory = await topics.SaveAsync(historicalStory.Id, new(historicalStory.Revision, "historical edited", "", "historical notes"));
        historical = (await episodes.GetAsync(historical.Id))!;
        await Throws<TitleRequiredException>(() => service.RemoveToInboxAsync(historicalStory.Id, historicalStory.Revision, historical.Revision));
        Check((await topics.GetAsync(historicalStory.Id)) is { Title: "", FinalContent: "historical notes" } savedHistory && savedHistory.Location == historicalStory.Location,
            "historical blank edits are allowed, but returning that story to Inbox is not");
        historicalStory = await topics.SaveAsync(historicalStory.Id, new(historicalStory.Revision, historicalStory.OriginalContent, "historical title repaired", historicalStory.FinalContent));
        await service.RemoveToInboxAsync(historicalStory.Id, historicalStory.Revision, historical.Revision);
        pass("title admission, saved replacement, historical editing and repair before returning to Inbox");
        await Throws<ProcessingEntryProhibitedException>(() => service.MoveToFolderAsync(first.Id, first.Revision, SystemFolder.AiProcessing));
        using (var stream = await topics.OpenAttachmentAsync(first.Id, first.Attachments.Single().Id))
        using (var reader = new StreamReader(stream)) Check(await reader.ReadToEndAsync() == "unchanged bytes", "attachment bytes retained");
        pass("historical/current/folder movement, removal, stale generation and prepared-content entry barrier");

        var raceTopic = first;
        var moves = await Task.WhenAll(Win(() => service.MoveToFolderAsync(raceTopic.Id, raceTopic.Revision, SystemFolder.Review)), Win(() => service.FileDuplicateAsync(raceTopic.Id, raceTopic.Revision, SystemFolder.Duplicates, late.Id)));
        Check(moves.Count(x => x) == 1, "conflicting moves one winner");
        first = (await topics.GetAsync(first.Id))!;
        raceTopic = first;
        var saveMove = await Task.WhenAll(Win(() => topics.SaveAsync(raceTopic.Id, new(raceTopic.Revision, raceTopic.OriginalContent, "race title", raceTopic.FinalContent))), Win(() => service.MoveToFolderAsync(raceTopic.Id, raceTopic.Revision, SystemFolder.ParsingErrors)));
        Check(saveMove.Count(x => x) == 1, "editorial save versus movement one winner");
        // All composition operations share the metadata revision, so exactly one stale observed action wins.
        var observedEpisode = (await service.GetCurrentAsync()).Current.Episode!;
        raceTopic = (await topics.GetAsync(first.Id))!;
        var metadataRace = await Task.WhenAll(Win(() => service.MoveToEpisodeAsync(raceTopic.Id, raceTopic.Revision, observedEpisode)), Win(() => episodes.SaveAsync(observedEpisode.Id, new(observedEpisode.Revision, null, "metadata race", false))));
        Check(metadataRace.Count(x => x) == 1, "composition versus metadata one winner");
        var airingObservation = await episodes.GetCurrentAsync();
        var spare = newcomers.First(t => t.Id == remaining.Id);
        var airingRace = await Task.WhenAll(Win(() => service.AppendToCurrentAsync(spare.Id, spare.Revision, airingObservation)), Win(() => episodes.AirCurrentAsync(airingObservation)));
        Check(airingRace.Count(x => x) == 1, "composition versus airing one winner");
        var reorderSnapshot = await service.GetEpisodeAsync(historical.Id);
        var reorderTopic = reorderSnapshot.Topics[0];
        var reorderRace = await Task.WhenAll(Win(() => service.ReorderAsync(reorderSnapshot.Episode, reorderSnapshot.Topics.Select(x => x.Id).Reverse().ToArray())), Win(() => service.MoveToFolderAsync(reorderTopic.Id, reorderTopic.Revision, SystemFolder.Inbox, reorderSnapshot.Episode.Revision)));
        Check(reorderRace.Count(x => x) == 1, "reorder versus movement one winner");
        // Concurrent additions to a persisted current use one shared observed composition revision.
        var persisted = await episodes.CreateCurrentAsync((await episodes.GetCurrentAsync()).Generation);
        var candidates = newcomers.Where(t => !originalOrder.Contains(t.Id) && t.Id != spare.Id).Take(2).ToArray();
        var addRace = await Task.WhenAll(candidates.Select(t => Win(() => service.MoveToEpisodeAsync(t.Id, t.Revision, persisted.Episode))));
        Check(addRace.Count(x => x) == 1, "persisted concurrent additions one winner");
        var beforeAddReorder = await service.GetEpisodeAsync(persisted.Episode.Id);
        var notAdded = candidates.Single(t => !beforeAddReorder.Topics.Any(x => x.Id == t.Id));
        var addReorderRace = await Task.WhenAll(Win(() => service.ReorderAsync(beforeAddReorder.Episode, beforeAddReorder.Topics.Select(x => x.Id).ToArray())), Win(() => service.MoveToEpisodeAsync(notAdded.Id, notAdded.Revision, beforeAddReorder.Episode)));
        Check(addReorderRace.Count(x => x) == 1, "addition versus reorder one winner");
        Check(await Scalar("SELECT COUNT(*) FROM Topics") == await Scalar("SELECT COUNT(*) FROM TopicLocations"), "exactly one location per Topic");
        Check(await Scalar("SELECT COUNT(*) FROM (SELECT EpisodeId,EpisodeOrder FROM TopicLocations WHERE EpisodeId IS NOT NULL GROUP BY EpisodeId,EpisodeOrder HAVING COUNT(*)>1) x") == 0, "unique episode ordering");
        var final = await service.GetEpisodeAsync(persisted.Episode.Id);
        using var child = new Process { StartInfo = new(Environment.ProcessPath!) { UseShellExecute = false } };
        child.StartInfo.ArgumentList.Add("--composition-reopen"); child.StartInfo.ArgumentList.Add(root); child.StartInfo.ArgumentList.Add(final.Episode.Id.ToString());
        child.StartInfo.ArgumentList.Add(final.Topics.Count.ToString());
        child.StartInfo.Environment["RADIOMANAGER_TEST_MYSQL"] = cs;
        child.Start(); await child.WaitForExitAsync(); Check(child.ExitCode == 0, "fresh-process lineup retrieval");
        pass("conflicting movement/save/add/reorder/metadata/airing races and fresh-process contents");
        await RegenerateInProcessing(cs, topics, pass);

        async Task<long> Scalar(string command) { await using var cmd = new MySqlCommand(command, sql); return Convert.ToInt64(await cmd.ExecuteScalarAsync()); }
        async Task Exec(string command, Guid? id = null) { await using var cmd = new MySqlCommand(command, sql); if (id is not null) cmd.Parameters.AddWithValue("id", id.ToString()); await cmd.ExecuteNonQueryAsync(); }
    }

    private static async Task RegenerateInProcessing(string cs, TopicService topics, Action<string> pass)
    {
        var processing = new ProcessingService(cs);
        var subject = (await topics.CreateAsync(new("Saved original", "manual title", "old body", "source", "regenerate:original",
            [new("original.bin", "application/octet-stream", AttachmentKind.OriginalImage, new MemoryStream([1, 2, 3]))]))).Topic;
        var ordinary = await processing.RegenerateAsync(subject.Id, subject.Revision);
        Check(ordinary.Title == subject.Title && ordinary.FinalContent == "", "ordinary regeneration preserves a human headline");
        var lease = TimeSpan.FromMinutes(2);
        var old = (await processing.TryClaimAsync(subject.Id, lease))!;
        var hash = new string('a', 64);
        foreach (var step in new[] { PreparationStep.Extraction, PreparationStep.Headline, PreparationStep.Editorial })
            await processing.SaveIntermediateAsync(old, step, hash, "{}");
        await Throws<EditorialConflictException>(() => processing.RegenerateTextAndTitleAsync(subject.Id, subject.Revision));
        Check((await topics.GetAsync(subject.Id))!.Title == subject.Title && await processing.ReadIntermediateAsync(old, PreparationStep.Headline, hash) == "{}",
            "stale regeneration retains both the title and active work/cache");
        var reset = await processing.RegenerateTextAndTitleAsync(subject.Id, ordinary.Revision);
        Check(reset.Id == subject.Id && reset.Location == ordinary.Location && reset.Revision == ordinary.Revision + 1
            && reset.Title is null && reset.FinalContent == "" && reset.OriginalContent == subject.OriginalContent && reset.Attachments.SequenceEqual(subject.Attachments),
            "in-place explicit regeneration clears the editorial fields without replacing the Topic or original");
        Check(await processing.GetDiagnosticsAsync(subject.Id) is { AttemptId: null, LeaseUntilUtc: null, RetryAtUtc: null, Stage: ProcessingStage.Waiting },
            "explicit regeneration releases active ownership and retry state");
        await Throws<EditorialConflictException>(() => processing.RegenerateTextAndTitleAsync(subject.Id, ordinary.Revision));
        var claims = await Task.WhenAll(processing.TryClaimAsync(subject.Id, lease), new ProcessingService(cs).TryClaimAsync(subject.Id, lease));
        var replacement = claims.OfType<ProcessingAttempt>().Single();
        Check(replacement.AttemptId != old.AttemptId && await processing.ReadIntermediateAsync(replacement, PreparationStep.Extraction, hash) == "{}"
            && await processing.ReadIntermediateAsync(replacement, PreparationStep.Headline, hash) is null
            && await processing.ReadIntermediateAsync(replacement, PreparationStep.Editorial, hash) is null,
            "a single new attempt reuses extraction but not headline or editorial material");
        await Throws<TitleRequiredException>(() => new CompositionService(cs).MoveToFolderAsync(reset.Id, reset.Revision, SystemFolder.Inbox));
        Check((await processing.GetDiagnosticsAsync(reset.Id))?.AttemptId == replacement.AttemptId,
            "a refused move into Inbox is not a processing cancellation");
        await Throws<ProcessingOwnershipException>(() => processing.PublishAsync(old, new("stale", "stale", PreparationDisposition.Inbox)));
        await Throws<ProcessingOwnershipException>(() => processing.SaveIntermediateAsync(old, PreparationStep.Headline, hash, "{}"));
        var published = await processing.PublishAsync(replacement, new("new body", "new title", PreparationDisposition.Inbox));
        Check(published.Id == subject.Id && published.Title == "new title" && published.FinalContent == "new body" && published.Location.Folder == SystemFolder.Inbox,
            "only the new claimant can publish on the same Topic");
        await using var original = await topics.OpenAttachmentAsync(subject.Id, subject.Attachments.Single().Id);
        using var copy = new MemoryStream(); await original.CopyToAsync(copy);
        Check(copy.ToArray().SequenceEqual(new byte[] { 1, 2, 3 }), "regeneration preserves physical original bytes");
        pass("in-Processing regeneration advances revision, fences old writes, selectively clears cache and retains originals");
    }

    private static async Task InboxOrderInterleaving(string cs, string root, Action<string> pass)
    {
        var topics = new TopicService(cs, new ManagedAttachmentStore(root));
        ICompositionService first = new CompositionService(cs), second = new CompositionService(cs);
        async Task<Guid[]> Inbox(ICompositionService composition) => (await composition.GetFolderAsync(SystemFolder.Inbox)).Select(t => t.Id).ToArray();
        async Task<Topic> Arrive(string title)
        {
            var raw = (await topics.CreateAsync(new("original", title, "prepared", "source"))).Topic;
            return await first.MoveToFolderAsync(raw.Id, raw.Revision, SystemFolder.Inbox);
        }

        await Arrive("One"); await Arrive("Two"); await Arrive("Three");
        var baseline = await Inbox(first);
        var reverse = baseline.Reverse().ToArray();
        var a = (await topics.GetAsync(reverse[0]))!;
        await first.ReorderInboxAsync(baseline, reverse);
        Check((await Inbox(second)).SequenceEqual(reverse), "reverse Inbox order is durable across composition instances");
        await Throws<EditorialConflictException>(() => second.ReorderInboxAsync(baseline, baseline));
        await Throws<EditorialConflictException>(() => second.ReorderInboxAsync(reverse, [.. reverse.Skip(1), reverse[1]]));
        await Throws<EditorialConflictException>(() => second.ReorderInboxAsync(reverse, [.. reverse.Skip(1), Guid.NewGuid()]));
        Check((await Inbox(second)).SequenceEqual(reverse), "stale and malformed Inbox permutations do not change order");

        await using var sql = new MySqlConnection(cs); await sql.OpenAsync();
        async Task Exec(string statement) { await using var cmd = new MySqlCommand(statement, sql); await cmd.ExecuteNonQueryAsync(); }
        await Exec("CREATE TRIGGER reject_inbox_position BEFORE INSERT ON InboxPositions FOR EACH ROW SET NEW.Position=IF(NEW.Position=1,-1,NEW.Position)");
        try { await Throws<MySqlException>(() => first.ReorderInboxAsync(reverse, baseline)); }
        finally { await Exec("DROP TRIGGER reject_inbox_position"); }
        Check((await Inbox(second)).SequenceEqual(reverse), "MySQL rolls back already-written and deleted ranks when a later insert fails");

        var edited = await topics.SaveAsync(a.Id, new(a.Revision, a.OriginalContent, "An editorial edit", a.FinalContent));
        var arrival = await Arrive("New Inbox item");
        await Throws<EditorialConflictException>(() => second.ReorderInboxAsync(reverse, baseline));
        Check((await Inbox(second)).SequenceEqual(reverse.Append(arrival.Id)), "new Inbox arrival appears after ranked items and invalidates stale membership");
        var left = await second.MoveToFolderAsync(edited.Id, edited.Revision, SystemFolder.Review);
        await Throws<EditorialConflictException>(() => first.ReorderInboxAsync([.. reverse, arrival.Id], [.. baseline, arrival.Id]));
        await second.MoveToFolderAsync(left.Id, left.Revision, SystemFolder.Inbox);
        var reopened = await second.GetFolderAsync(SystemFolder.Inbox);
        Check(reopened.Select(t => t.Id).SequenceEqual(reverse.Skip(1).Concat(new[] { a.Id, arrival.Id }.Order()))
            && reopened.Single(t => t.Id == a.Id).Title == edited.Title, "returning Inbox member has no old rank and keeps its editorial edit");
        pass("Inbox reorder persists atomically across presenters, rejects stale order/membership, and drops former ranks");
    }
    private static async Task<bool> Win(Func<Task> action) { try { await action(); return true; } catch (EpisodeConflictException) { return false; } catch (EditorialConflictException) { return false; } }
    private static async Task Throws<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    private static void Check(bool value, string description) { if (!value) throw new InvalidOperationException("Assertion failed: " + description); }
}
