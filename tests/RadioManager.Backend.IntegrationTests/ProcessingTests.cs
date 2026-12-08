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
        await PictureRetryTests.Run(topics, composition, processing, (ok, message) => { Check(ok, message); pass(message); });
        await DuplicateLinkTests.RunAsync(cs, topics, pass);
        var pictureBytes = Encoding.UTF8.GetBytes("exact retained picture bytes");
        const string pictureSource = "telegram:-1042:99";
        var picture = (await topics.CreateAsync(new("Attachment: story.png", "Presenter title", "", "Photo sender", pictureSource,
            [new("story.png", "image/png", AttachmentKind.OriginalImage, new MemoryStream(pictureBytes))]))).Topic;
        await using var intakePicture = new MySqlCommand("""
            INSERT INTO TelegramOrigins VALUES (@source,42,-1042,99,9,'test');
            INSERT INTO TelegramSubmissionReceipts (BotId,ChatId,MessageId,TopicId) VALUES (42,-1042,99,@id)
            """, sql);
        intakePicture.Parameters.AddWithValue("source", pictureSource);
        intakePicture.Parameters.AddWithValue("id", picture.Id.ToString());
        await intakePicture.ExecuteNonQueryAsync();
        var pictureAttempt = (await processing.TryClaimAsync(picture.Id, lease))!;
        var heldPicture = await processing.RetainPictureAsync(pictureAttempt);
        var pictureReader = new ProcessingService(cs);
        var pictureWork = await pictureReader.GetDiagnosticsAsync(picture.Id);
        Check(heldPicture.Location.Folder == SystemFolder.RawInput && heldPicture.Id == picture.Id && heldPicture.Revision == picture.Revision + 2 &&
            heldPicture.Title == picture.Title && heldPicture.FinalContent == "" && heldPicture.OriginalContent == picture.OriginalContent &&
            heldPicture.Source == picture.Source && heldPicture.SourceUniqueId == picture.SourceUniqueId && heldPicture.Attachments.SequenceEqual(picture.Attachments),
            "picture retention returns the same unprepared Topic, with its saved fields and original metadata");
        Check(pictureWork is { Stage: ProcessingStage.AwaitingText, AttemptId: null, AttemptNumber: 1, LeaseUntilUtc: null, RetryAtUtc: null, FailureCount: 0, Error: null },
            "picture retention ends ownership without completing or failing the attempt");
        await using var pictureReceipt = new MySqlCommand("""
            SELECT COUNT(*) FROM TelegramSubmissionReceipts WHERE TopicId=@id AND ReadyAttemptId IS NULL
                AND NOT EXISTS (SELECT 1 FROM ProcessingCompletions WHERE TopicId=@id)
            """, sql);
        pictureReceipt.Parameters.AddWithValue("id", picture.Id.ToString());
        Check(Convert.ToInt32(await pictureReceipt.ExecuteScalarAsync()) == 1, "picture retention leaves the accepted receipt without ready and creates no completion");
        await Throws<ProcessingOwnershipException>(() => pictureReader.RetainPictureAsync(pictureAttempt));
        await Fenced(pictureAttempt);
        var pictureEdit = await topics.SaveAsync(picture.Id, new(heldPicture.Revision, "A written lead added by the presenter.", heldPicture.Title, heldPicture.FinalContent));
        Check(pictureEdit.Location.Folder == SystemFolder.RawInput && !(await pictureReader.DiscoverEligibleAsync(100)).Contains(picture.Id) &&
            await pictureReader.TryClaimAsync(picture.Id, lease) is null && await pictureReader.GetDiagnosticsAsync(picture.Id) == pictureWork,
            "saving text is editorial-only; a reopened picture hold stays quiet until explicitly regenerated");
        var pictureQueued = await pictureReader.RegenerateAsync(picture.Id, pictureEdit.Revision);
        Check(pictureQueued.Location.Folder == SystemFolder.AiProcessing && (await pictureReader.DiscoverEligibleAsync(100)).Contains(picture.Id),
            "ordinary explicit regeneration clears the picture hold");
        var pictureSuccessor = (await pictureReader.TryClaimAsync(picture.Id, lease))!;
        await Throws<ProcessingOwnershipException>(() => pictureReader.RetainPictureAsync(pictureAttempt));
        var preparedPicture = await pictureReader.PublishAsync(pictureSuccessor, new("A written story.", null, PreparationDisposition.Inbox));
        using (var stream = await topics.OpenAttachmentAsync(preparedPicture.Id, preparedPicture.Attachments.Single().Id))
        using (var copy = new MemoryStream())
        {
            await stream.CopyToAsync(copy);
            Check(preparedPicture.Location.Folder == SystemFolder.Inbox && preparedPicture.Id == picture.Id && preparedPicture.Title == picture.Title &&
                preparedPicture.OriginalContent == pictureEdit.OriginalContent && copy.ToArray().SequenceEqual(pictureBytes),
                "the fresh owner prepares the same Topic and preserves the exact original picture bytes");
        }
        pass("picture retention is durable and quiet in MySQL; save and explicit regeneration continue the same Topic");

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
            var held = await processing.PublishAsync(attempt, new("Retained body.", disposition == PreparationDisposition.Inbox ? null : "\t\u00a0", disposition,
                DuplicateTargetIds: [unresolved.Id, Guid.NewGuid(), untitled.Id]));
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
            await using var filing = new MySqlCommand("SELECT COUNT(*) FROM PreparationStages WHERE TopicId=@id AND AttemptId=@attempt AND Stage='TitleRecovery'", sql);
            filing.Parameters.AddWithValue("id", held.Id.ToString());
            filing.Parameters.AddWithValue("attempt", attempt.AttemptId.ToString());
            Check(Convert.ToInt32(await filing.ExecuteScalarAsync()) == 1, "a reopened hold retains its filing decision from the exact preparation attempt");
            await Throws<EditorialConflictException>(() => reopened.ResolveTitleAsync(held.Id, held.Revision - 1, "Stale title"));
            await Throws<ArgumentException>(() => reopened.ResolveTitleAsync(held.Id, held.Revision, " \t\u00a0"));
            await Throws<ArgumentException>(() => reopened.ResolveTitleAsync(held.Id, held.Revision, new string('x', 501)));
            var resolved = await reopened.ResolveTitleAsync(held.Id, held.Revision, "Presenter's headline");
            await Throws<EditorialConflictException>(() => processing.ResolveTitleAsync(held.Id, held.Revision, "Late replacement"));
            var saved = (await topics.GetAsync(held.Id))!;
            Check(saved.Revision == held.Revision + 1 && saved.Revision == resolved.Revision && saved.Location.Folder.ToString() == disposition.ToString() &&
                saved.Title == "Presenter's headline" && saved.OriginalContent == held.OriginalContent && saved.FinalContent == held.FinalContent && saved.Attachments.SequenceEqual(held.Attachments),
                "supplying a title preserves the held material and recorded filing: " + disposition);
            var targets = (await composition.GetDuplicateTargetsAsync(held.Id)).Select(t => t.Id);
            Check(targets.SequenceEqual(disposition == PreparationDisposition.Inbox ? [] : new[] { unresolved.Id }), "retained filing keeps only the surviving target");
            var ready = await receipt.ExecuteScalarAsync();
            Check(Convert.ToInt32(await completed.ExecuteScalarAsync()) == 1 && (disposition == PreparationDisposition.Duplicates ? ready is DBNull : Guid.Parse(ready!.ToString()!) == attempt.AttemptId),
                "exactly one completion; only Inbox/Review can bind ready");
        }
        pass("processing title gate holds all dispositions with retained copy, no ready completion, and stale writers fenced");
        pass("supplying a held title files once with the existing comparison and the normal Telegram ready rules");

        var legacyTopic = await New();
        var oldAttempt = (await processing.TryClaimAsync(legacyTopic.Id, lease))!;
        var activeRevision = (await topics.GetAsync(legacyTopic.Id))!.Revision;
        await Throws<EditorialConflictException>(() => processing.ResolveTitleAsync(legacyTopic.Id, activeRevision, "Cannot finish active work"));
        var firstHold = await processing.PublishAsync(oldAttempt, new("First body.", null, PreparationDisposition.Inbox));
        await processing.RegenerateTextAndTitleAsync(legacyTopic.Id, firstHold.Revision);
        var next = (await processing.TryClaimAsync(legacyTopic.Id, lease))!;
        var privateBody = "Unconfirmed submitted note: “A private submission.”. Supporting details could not be verified.";
        var nextHold = await processing.PublishAsync(next, new(privateBody, null, PreparationDisposition.Inbox));
        await Throws<EditorialConflictException>(() => processing.ResolveTitleAsync(legacyTopic.Id, firstHold.Revision, "Wrong attempt"));
        // A predecessor released its attempt without the new filing envelope. Do not trust an unrelated stage or assume new news.
        await using (var remove = new MySqlCommand("DELETE FROM PreparationStages WHERE TopicId=@id AND Stage='TitleRecovery'", sql))
        { remove.Parameters.AddWithValue("id", legacyTopic.Id.ToString()); Check(await remove.ExecuteNonQueryAsync() == 1, "install legacy hold shape"); }
        var winners = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => Win(() => new ProcessingService(cs).ResolveTitleAsync(legacyTopic.Id, nextHold.Revision, "Internal title " + i))));
        var oldSaved = (await topics.GetAsync(legacyTopic.Id))!;
        await using (var tx = await sql.BeginTransactionAsync())
            Check(winners.Count(w => w) == 1 && oldSaved.Location.Folder == SystemFolder.Review && oldSaved.FinalContent == privateBody &&
                await ReportHeadline.ReadAsync(sql, tx, legacyTopic.Id, default) is { IncludeTitle: false } provenance && provenance.Matches(oldSaved),
                "only one presenter completes the earlier hold; ambiguous history goes to Review and a submission title stays private");
        pass("legacy hold recovery, private headline provenance, active/stale rejection and competing presenters");

        var ambiguous = await New();
        var ambiguousOwner = (await processing.TryClaimAsync(ambiguous.Id, lease))!;
        var ambiguousHold = await processing.PublishAsync(ambiguousOwner, new("Saved copy.", null, PreparationDisposition.Inbox));
        await using (var damage = new MySqlCommand("UPDATE PreparationStages SET ResultJson=@json WHERE TopicId=@id AND Stage='TitleRecovery'", sql))
        {
            damage.Parameters.AddWithValue("id", ambiguous.Id.ToString());
            damage.Parameters.AddWithValue("json", """{"Disposition":1,"Disposition":0,"TargetIds":[]}""");
            Check(await damage.ExecuteNonQueryAsync() == 1, "install conflicting filing evidence");
        }
        Check((await processing.ResolveTitleAsync(ambiguous.Id, ambiguousHold.Revision, "Presenter title")).Location.Folder == SystemFolder.Review,
            "contradictory filing instructions cannot authorize Inbox even at the right revision");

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
