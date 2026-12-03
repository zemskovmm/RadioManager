using System.Diagnostics;
using System.Text;
using MySqlConnector;
using RadioManager.Backend;

static class ProcessingTests
{
    public static async Task Run(string cs, string root, Action<string> pass)
    {
        var topics = new TopicService(cs, new ManagedAttachmentStore(root));
        var processing = new ProcessingService(cs);
        var composition = new CompositionService(cs);
        var episodes = new EpisodeService(cs);
        await using var sql = new MySqlConnection(cs); await sql.OpenAsync();
        var lease = TimeSpan.FromSeconds(30);
        await DuplicateLinkTests.RunAsync(cs, topics, pass);
        var unresolved = await New("A repeat without a surviving original");
        var unresolvedAttempt = (await processing.TryClaimAsync(unresolved.Id, lease))!;
        var unresolvedResult = await processing.PublishAsync(unresolvedAttempt, new("Saved copy", null, PreparationDisposition.Duplicates,
            DuplicateTargetIds: [unresolved.Id, Guid.NewGuid()]));
        Check(unresolvedResult is { Location.Folder: SystemFolder.Review, FinalContent: "Saved copy" } &&
            (await composition.GetDuplicateTargetsAsync(unresolved.Id)).Count == 0, "an automatic repeat with no existing original stays in Review");
        foreach (var disposition in Enum.GetValues<PreparationDisposition>())
        {
            var message = 100 + (int)disposition;
            var source = $"telegram:-1042:{message}";
            var untitled = (await topics.CreateAsync(new("Exact untitled original", disposition == PreparationDisposition.Inbox ? null : " \t\u00a0", "", "test", source,
                [new("voice.ogg", "audio/ogg", AttachmentKind.OriginalVoice, new MemoryStream(Encoding.UTF8.GetBytes("held voice")))]))).Topic;
            await using var intake = new MySqlCommand("""
                INSERT INTO TelegramOrigins VALUES (@source,42,-1042,@message,9,'test');
                INSERT INTO TelegramSubmissionReceipts (BotId,ChatId,MessageId,TopicId) VALUES (42,-1042,@message,@id)
                """, sql);
            intake.Parameters.AddWithValue("source", source);
            intake.Parameters.AddWithValue("message", message);
            intake.Parameters.AddWithValue("id", untitled.Id.ToString());
            await intake.ExecuteNonQueryAsync();
            var attempt = (await processing.TryClaimAsync(untitled.Id, lease))!;
            var held = await processing.PublishAsync(attempt, new("Retained body.", disposition == PreparationDisposition.Inbox ? null : "\t\u00a0", disposition));
            Check(held.Location.Folder == SystemFolder.AiProcessing, "title gate takes precedence over " + disposition);
            Check(held.Id == untitled.Id && string.IsNullOrWhiteSpace(held.Title) && held.FinalContent == "Retained body." &&
                held.OriginalContent == untitled.OriginalContent && held.Attachments.SequenceEqual(untitled.Attachments) &&
                held.Revision == untitled.Revision + 2, "title hold stores copy on the original Topic at a new revision");
            using (var stream = await topics.OpenAttachmentAsync(held.Id, held.Attachments.Single().Id))
            using (var reader = new StreamReader(stream)) Check(await reader.ReadToEndAsync() == "held voice", "title hold retains original bytes");
            var reopened = new ProcessingService(cs);
            var hold = await reopened.GetDiagnosticsAsync(held.Id);
            Check(hold is { Stage: ProcessingStage.NeedsTitle, AttemptId: null, LeaseUntilUtc: null, RetryAtUtc: null, FailureCount: 0, Error: null },
                "title hold is unowned, not a technical failure");
            Check(!(await reopened.DiscoverEligibleAsync(100)).Contains(held.Id) && await reopened.TryClaimAsync(held.Id, lease) is null &&
                await reopened.GetDiagnosticsAsync(held.Id) == hold && (await topics.GetAsync(held.Id))!.Revision == held.Revision, "reopened title hold is not requeued or rewritten");
            await Fenced(attempt);
            await using var completed = new MySqlCommand("SELECT COUNT(*) FROM ProcessingCompletions WHERE TopicId=@id", sql);
            completed.Parameters.AddWithValue("id", held.Id.ToString());
            Check(Convert.ToInt32(await completed.ExecuteScalarAsync()) == 0, "title hold creates no completion");
            await using var receipt = new MySqlCommand("SELECT ReadyAttemptId FROM TelegramSubmissionReceipts WHERE TopicId=@id", sql);
            receipt.Parameters.AddWithValue("id", held.Id.ToString());
            Check(await receipt.ExecuteScalarAsync() is DBNull, "title hold does not bind the existing Telegram receipt to a ready attempt");
        }
        pass("processing title gate holds all dispositions with retained copy, no ready completion, and stale writers fenced");

        var preserved = (await topics.CreateAsync(new("exact original\nhttps://example.org/news", "Human title", "", "sender/channel", "processing:original",
            [new("voice.ogg", "audio/ogg", AttachmentKind.OriginalVoice, new MemoryStream(Encoding.UTF8.GetBytes("exact voice")))]))).Topic;
        var claims = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => new ProcessingService(cs).TryClaimAsync(preserved.Id, lease)));
        Check(claims.Count(x => x is not null) == 1, "only one cross-instance claim");
        var first = claims.OfType<ProcessingAttempt>().Single();
        var acquired = (await topics.GetAsync(preserved.Id))!;
        Check(acquired.Location.Folder == SystemFolder.AiProcessing && acquired.Id == preserved.Id, "claim moves same identity");
        await Throws<EditingProhibitedException>(() => topics.SaveAsync(acquired.Id, new(acquired.Revision, "bad", "bad", "bad")));
        await processing.ReportProgressAsync(first, ProcessingStage.Extracting);
        await processing.RenewAsync(first, TimeSpan.FromSeconds(45));
        var diag = (await processing.GetDiagnosticsAsync(first.TopicId))!;
        Check(diag.Stage == ProcessingStage.Extracting && diag.AttemptNumber == 1 && diag.LeaseUntilUtc > diag.UpdatedAtUtc, "durable progress and lease");
        var published = await processing.PublishAsync(first, new("clean factual article", "AI replacement", PreparationDisposition.Inbox));
        Check(published.Title == "Human title" && published.FinalContent == "clean factual article" && published.OriginalContent == preserved.OriginalContent && published.Source == preserved.Source && published.SourceUniqueId == preserved.SourceUniqueId && published.Attachments.SequenceEqual(preserved.Attachments), "publication preserves originals, title and delivery");
        using (var stream = await topics.OpenAttachmentAsync(published.Id, published.Attachments.Single().Id))
        using (var reader = new StreamReader(stream)) Check(await reader.ReadToEndAsync() == "exact voice", "publication retains bytes");
        await Fenced(first);
        await Throws<ProcessingEntryProhibitedException>(() => composition.MoveToFolderAsync(published.Id, published.Revision, SystemFolder.AiProcessing));
        var preparedRaw = await composition.MoveToFolderAsync(published.Id, published.Revision, SystemFolder.RawInput);
        Check(await processing.TryClaimAsync(preparedRaw.Id, lease) is null, "non-empty FinalContent cannot be claimed from raw");
        var regeneration = await processing.RegenerateAsync(preparedRaw.Id, preparedRaw.Revision);
        Check(regeneration.FinalContent == "" && regeneration.Title == preserved.Title && regeneration.OriginalContent == preserved.OriginalContent, "regeneration clears only prepared content");
        var regenerated = (await processing.TryClaimAsync(regeneration.Id, lease))!;
        await Fenced(first);
        published = await processing.PublishAsync(regenerated, new("new article", "new generated title", PreparationDisposition.Review));
        Check(published.Location.Folder == SystemFolder.Review && published.Title == "Human title", "explicit review disposition");
        pass("processing concurrent claim, progress/renewal, publication, preserved original bytes/title and regeneration");

        foreach (var disposition in Enum.GetValues<PreparationDisposition>())
        {
            var t = await New(disposition == PreparationDisposition.Review ? "\t\u00a0" : null);
            if (disposition == PreparationDisposition.Duplicates)
                t = await composition.MoveToFolderAsync(t.Id, t.Revision, SystemFolder.AiProcessing); // explicit empty entry
            var a = (await processing.TryClaimAsync(t.Id, lease))!;
            var result = await processing.PublishAsync(a, new("article", "Generated title", disposition,
                DuplicateTargetIds: disposition == PreparationDisposition.Duplicates ? [preserved.Id] : null));
            Check(result.Title == "Generated title" && result.Location.Folder?.ToString() == disposition.ToString(), "explicit success routing and empty title generation");
        }
        var failureTopic = await New();
        var failureAttempt = (await processing.TryClaimAsync(failureTopic.Id, lease))!;
        await processing.RecordFailureAsync(failureAttempt, ProcessingError.ModelUnavailable, false, TimeSpan.FromMilliseconds(200));
        Check((await topics.GetAsync(failureTopic.Id))!.Location.Folder == SystemFolder.AiProcessing, "recoverable failure retains location");
        diag = (await processing.GetDiagnosticsAsync(failureTopic.Id))!;
        Check(diag.FailureCount == 1 && diag.RetryAtUtc is not null && diag.Error == ProcessingError.ModelUnavailable && diag.Stage == ProcessingStage.Retrying, "bounded retry diagnostics");
        Check(await processing.TryClaimAsync(failureTopic.Id, lease) is null, "retry not prematurely eligible");
        await Fenced(failureAttempt);
        await Task.Delay(250);
        var retryAttempt = (await processing.TryClaimAsync(failureTopic.Id, lease))!;
        Check(retryAttempt.AttemptId != failureAttempt.AttemptId, "retry creates new ownership");
        await processing.RecordFailureAsync(retryAttempt, ProcessingError.InvalidResult, true, TimeSpan.Zero);
        var failed = (await topics.GetAsync(failureTopic.Id))!;
        diag = (await processing.GetDiagnosticsAsync(failed.Id))!;
        Check(failed.Location.Folder == SystemFolder.ParsingErrors && diag.Stage == ProcessingStage.Failed && diag.FailureCount == 2 && diag.AttemptId is null && diag.RetryAtUtc is null, "atomic terminal failure route");
        await Fenced(retryAttempt);
        var retried = await processing.RetryAsync(failed.Id, failed.Revision);
        Check(retried.Location.Folder == SystemFolder.RawInput && retried.Id == failed.Id, "explicit error retry to raw");
        await Throws<EditorialConflictException>(() => processing.RetryAsync(retried.Id, retried.Revision));
        pass("processing success dispositions, deferred recoverable retry, terminal diagnostics and explicit error retry");

        var expiringTopic = await New();
        var expired = (await processing.TryClaimAsync(expiringTopic.Id, TimeSpan.FromMilliseconds(30)))!;
        await Task.Delay(80);
        await Fenced(expired);
        using (var child = new Process { StartInfo = new(Environment.ProcessPath!) { UseShellExecute = false } })
        {
            child.StartInfo.ArgumentList.Add("--processing-recover"); child.StartInfo.ArgumentList.Add(root); child.StartInfo.ArgumentList.Add(expiringTopic.Id.ToString());
            child.StartInfo.Environment["RADIOMANAGER_TEST_MYSQL"] = cs;
            child.Start(); await child.WaitForExitAsync(); Check(child.ExitCode == 0, "fresh-process expired lease recovery");
        }
        diag = (await processing.GetDiagnosticsAsync(expiringTopic.Id))!;
        Check(diag.AttemptNumber == 2 && diag.AttemptId != expired.AttemptId, "restart fences previous attempt");
        await Fenced(expired);
        var recovered = new ProcessingAttempt(expiringTopic.Id, diag.AttemptId!.Value);
        await processing.PublishAsync(recovered, new("recovered article", "Recovered headline", PreparationDisposition.Inbox));
        await Exec("DELETE FROM SchemaVersions WHERE Version=3");
        await SchemaMigrator.ApplyAsync(cs);
        Check((await processing.GetDiagnosticsAsync(expiringTopic.Id))!.AttemptNumber == 2, "forward migration replay retains attempts");
        pass("expired ownership, fresh-process recovery and restart-safe lifecycle migration");

        // Both race orders are exercised by repeated concurrent callers with independent service instances.
        for (var i = 0; i < 8; i++)
        {
            var t = await New(); var a = (await processing.TryClaimAsync(t.Id, lease))!; t = (await topics.GetAsync(t.Id))!;
            var results = await Task.WhenAll(Win(() => new ProcessingService(cs).StopAsync(t.Id, t.Revision)), Win(() => new ProcessingService(cs).PublishAsync(a, new("race article", "Race headline", PreparationDisposition.Inbox))));
            Check(results.Count(x => x) == 1, "stop/publish has one winner"); await Fenced(a);
            t = (await topics.GetAsync(t.Id))!;
            var entered = await processing.RegenerateAsync(t.Id, t.Revision);
            var newer = (await processing.TryClaimAsync(t.Id, lease))!;
            await Fenced(a);
            await processing.PublishAsync(newer, new("new attempt wins", "New headline", PreparationDisposition.Inbox));
        }
        foreach (var target in new[] { "folder", "episode", "virtual" })
        {
            var t = await New("Movement race headline"); var a = (await processing.TryClaimAsync(t.Id, lease))!; t = (await topics.GetAsync(t.Id))!;
            if (target == "virtual") await episodes.AirCurrentAsync(await episodes.GetCurrentAsync());
            var current = await episodes.GetCurrentAsync();
            Episode? destination = target == "episode" ? (await episodes.CreateCurrentAsync(current.Generation)).Episode : null;
            Func<Task> move = target switch
            {
                "folder" => () => composition.MoveToFolderAsync(t.Id, t.Revision, SystemFolder.Review),
                "episode" => () => composition.MoveToEpisodeAsync(t.Id, t.Revision, destination!),
                _ => () => composition.AppendToCurrentAsync(t.Id, t.Revision, current)
            };
            var results = await Task.WhenAll(Win(move), Win(() => processing.PublishAsync(a, new("race article", null, PreparationDisposition.Inbox))));
            Check(results.Count(x => x) == 1, "movement/publish has one winner " + target); await Fenced(a);
        }
        pass("stop/publish and folder/persisted/virtual-episode movement races; late completion after re-entry");

        // Guarantee both serialized outcomes independently of how the concurrent races were scheduled.
        var stoppedTopic = await New();
        var stoppedAttempt = (await processing.TryClaimAsync(stoppedTopic.Id, lease))!;
        stoppedTopic = (await topics.GetAsync(stoppedTopic.Id))!;
        stoppedTopic = await processing.StopAsync(stoppedTopic.Id, stoppedTopic.Revision);
        Check(stoppedTopic.Location.Folder == SystemFolder.RawInput && stoppedTopic.FinalContent == "", "stop wins before publication");
        await Fenced(stoppedAttempt);
        var reenteredAttempt = (await processing.TryClaimAsync(stoppedTopic.Id, lease))!;
        await Fenced(stoppedAttempt);
        var completedTopic = await processing.PublishAsync(reenteredAttempt, new("completed first", "Completed headline", PreparationDisposition.Inbox));
        await Throws<EditorialConflictException>(() => processing.StopAsync(completedTopic.Id, completedTopic.Revision));
        foreach (var destinationKind in new[] { "folder", "episode", "virtual" })
        {
            var t = await New("Re-entry headline");
            var old = (await processing.TryClaimAsync(t.Id, lease))!;
            t = (await topics.GetAsync(t.Id))!;
            if (destinationKind == "folder") t = await composition.MoveToFolderAsync(t.Id, t.Revision, SystemFolder.Review);
            else
            {
                if (destinationKind == "virtual") await episodes.AirCurrentAsync(await episodes.GetCurrentAsync());
                var current = await episodes.GetCurrentAsync();
                t = destinationKind == "virtual"
                    ? await composition.AppendToCurrentAsync(t.Id, t.Revision, current)
                    : await composition.MoveToEpisodeAsync(t.Id, t.Revision, (await episodes.CreateCurrentAsync(current.Generation)).Episode);
            }
            await Fenced(old);
            var sourceRevision = t.Location.EpisodeId is Guid episodeId ? (await episodes.GetAsync(episodeId))!.Revision : (long?)null;
            t = await processing.RegenerateAsync(t.Id, t.Revision, sourceRevision);
            var newer = (await processing.TryClaimAsync(t.Id, lease))!;
            await Fenced(old);
            await processing.PublishAsync(newer, new("new completion", null, PreparationDisposition.Inbox));
        }
        pass("deterministic stop/publication ordering and cancellation/re-entry fencing for every movement destination");

        // Force cancellation to roll back after attempt invalidation, lazy episode creation, and location writes.
        await episodes.AirCurrentAsync(await episodes.GetCurrentAsync());
        var virtualSlot = await episodes.GetCurrentAsync();
        var rollback = await New("Rollback headline"); var live = (await processing.TryClaimAsync(rollback.Id, lease))!; rollback = (await topics.GetAsync(rollback.Id))!;
        var beforeDiag = await processing.GetDiagnosticsAsync(rollback.Id);
        await Exec("CREATE TRIGGER lifecycle_fail BEFORE UPDATE ON Topics FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic lifecycle failure'");
        try
        {
            await Throws<MySqlException>(() => composition.AppendToCurrentAsync(rollback.Id, rollback.Revision, virtualSlot));
            await Throws<MySqlException>(() => processing.PublishAsync(live, new("must roll back", null, PreparationDisposition.Inbox)));
            await Throws<MySqlException>(() => processing.RecordFailureAsync(live, ProcessingError.InvalidResult, true, TimeSpan.Zero));
        }
        finally { await Exec("DROP TRIGGER lifecycle_fail"); }
        Check(await episodes.GetCurrentAsync() == virtualSlot && (await topics.GetAsync(rollback.Id))!.Revision == rollback.Revision && await processing.GetDiagnosticsAsync(rollback.Id) == beforeDiag, "rollback restores token, virtual slot, revisions and diagnostics");
        await processing.RenewAsync(live, lease);
        var moved = await composition.AppendToCurrentAsync(rollback.Id, rollback.Revision, virtualSlot);
        Check(moved.Location.EpisodeId is not null, "processing manual move lazily persists episode");
        await Fenced(live);
        var episode = (await episodes.GetAsync(moved.Location.EpisodeId!.Value))!;
        await Throws<EpisodeConflictException>(() => processing.RegenerateAsync(moved.Id, moved.Revision, episode.Revision - 1));
        var regeneratedEpisode = await processing.RegenerateAsync(moved.Id, moved.Revision, episode.Revision);
        Check(regeneratedEpisode.Location.Folder == SystemFolder.AiProcessing, "regenerate from episode");
        await Throws<EditingProhibitedException>(() => processing.RegenerateAsync(moved.Id, regeneratedEpisode.Revision));
        pass("atomic cancellation/publication/terminal rollback, lazy episode and revision preservation");

        // A statement that starts with a valid lease but finishes after expiry cannot publish.
        var slow = await New(); var shortLease = (await processing.TryClaimAsync(slow.Id, TimeSpan.FromMilliseconds(500)))!;
        await Exec("CREATE TRIGGER lifecycle_slow BEFORE UPDATE ON Topics FOR EACH ROW SET NEW.Title=IF(SLEEP(1)=0,NEW.Title,NEW.Title)");
        try { await Throws<ProcessingOwnershipException>(() => processing.PublishAsync(shortLease, new("late article", null, PreparationDisposition.Inbox))); }
        finally { await Exec("DROP TRIGGER lifecycle_slow"); }
        slow = (await topics.GetAsync(slow.Id))!;
        Check(slow.FinalContent == "" && slow.Location.Folder == SystemFolder.AiProcessing, "expired mid-publication rolls back");
        await Fenced(shortLease);
        await Throws<ArgumentOutOfRangeException>(() => processing.ReportProgressAsync(shortLease, (ProcessingStage)999));
        await Throws<ArgumentOutOfRangeException>(() => processing.RecordFailureAsync(shortLease, (ProcessingError)999, true, TimeSpan.Zero));
        pass("lease expires during publication, no stale renewals/progress/failures and closed diagnostic vocabulary");

        async Task<Topic> New(string? title = null) => (await topics.CreateAsync(new("original", title, "", "test"))).Topic;
        async Task Fenced(ProcessingAttempt a)
        {
            await Throws<ProcessingOwnershipException>(() => processing.PublishAsync(a, new("stale", "bad", PreparationDisposition.Duplicates)));
            await Throws<ProcessingOwnershipException>(() => processing.RenewAsync(a, lease));
            await Throws<ProcessingOwnershipException>(() => processing.ReportProgressAsync(a, ProcessingStage.Preparing));
            await Throws<ProcessingOwnershipException>(() => processing.RecordFailureAsync(a, ProcessingError.UnexpectedFailure, false, TimeSpan.Zero));
            await Throws<ProcessingOwnershipException>(() => processing.RecordFailureAsync(a, ProcessingError.UnexpectedFailure, true, TimeSpan.Zero));
        }
        async Task Exec(string command) { await using var cmd = new MySqlCommand(command, sql); await cmd.ExecuteNonQueryAsync(); }
    }
    private static async Task<bool> Win(Func<Task> action)
    { try { await action(); return true; } catch (EditorialConflictException) { return false; } catch (ProcessingOwnershipException) { return false; } }
    private static async Task Throws<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    private static void Check(bool condition, string name) { if (!condition) throw new InvalidOperationException("Assertion failed: " + name); }
}
