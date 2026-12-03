using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;

static class DuplicateLinkTests
{
    public static async Task RunAsync(string connection, ITopicService topics, Action<string> pass)
    {
        var processing = new ProcessingService(connection);
        ICompositionService composition = new CompositionService(connection);
        var target = await Create("Retained target");
        var alternative = await Create("Another considered story");
        var subject = await Create("Duplicate lead");
        var attempt = await Claim(subject.Id);
        var review = await processing.PublishAsync(attempt, new("Saved copy", "Prepared title", PreparationDisposition.Review,
            DuplicateTargetIds: [alternative.Id, subject.Id, Guid.NewGuid(), target.Id, alternative.Id]));
        ICompositionService reopened = new CompositionService(connection);
        Check(review.Location.Folder == SystemFolder.Review && (await Links(review.Id)).SequenceEqual([alternative.Id, target.Id]),
            "committed Review keeps only real, distinct non-self candidates in order");
        var renamed = await topics.SaveAsync(target.Id, new(target.Revision, target.OriginalContent, "Renamed title", target.FinalContent));
        await composition.MoveToFolderAsync(renamed.Id, renamed.Revision, SystemFolder.Inbox);
        Check((await reopened.GetDuplicateTargetsAsync(review.Id)).Last() is { Title: "Renamed title", Location.Folder: SystemFolder.Inbox },
            "identity-based target survives rename and movement");
        await Reject<ArgumentException>(() => composition.FileDuplicateAsync(review.Id, review.Revision, SystemFolder.Duplicates, review.Id));
        await Reject<KeyNotFoundException>(() => composition.FileDuplicateAsync(review.Id, review.Revision, SystemFolder.Duplicates, Guid.NewGuid()));
        await Reject<InvalidOperationException>(() => composition.MoveToFolderAsync(review.Id, review.Revision, SystemFolder.Duplicates));
        Check((await topics.GetAsync(review.Id)) is { } unchanged && unchanged.Location == review.Location && unchanged.Revision == review.Revision &&
            (await Links(review.Id)).SequenceEqual([alternative.Id, target.Id]), "invalid or ambiguous choices leave the current revision, folder and links untouched");
        var rejected = await composition.FileDuplicateAsync(review.Id, review.Revision, SystemFolder.Duplicates, target.Id);
        Check(rejected.Revision == review.Revision + 1 && rejected.Location.Folder == SystemFolder.Duplicates &&
            rejected.OriginalContent == review.OriginalContent && (await Links(rejected.Id)).SequenceEqual([target.Id]), "explicit rejection chooses one candidate and moves once");
        await Reject<EditorialConflictException>(() => composition.FileDuplicateAsync(review.Id, review.Revision, SystemFolder.Duplicates, alternative.Id));
        await processing.RegenerateAsync(rejected.Id, rejected.Revision);
        var successor = await Claim(rejected.Id);
        await Reject<ProcessingOwnershipException>(() => processing.PublishAsync(attempt,
            new("Expired work", "Stale title", PreparationDisposition.Duplicates, DuplicateTargetIds: [alternative.Id])));
        var publishedAgain = await processing.PublishAsync(successor, new("Fresh copy", "Retained title", PreparationDisposition.Review));
        Check((await Links(publishedAgain.Id)).Length == 0, "regeneration and fenced stale publication cannot revive old targets");
        pass("duplicate links: committed real Review candidates, live target identity, manual choice and stale-attempt fencing in MySQL");

        var old = await Create("Historic lead");
        var historical = await Claim(old.Id);
        var json = JsonSerializer.Serialize(new SimilarityReview([new(target.Id.ToString(), "Uncertain", false, "Possible repeat"),
            new(alternative.Id.ToString(), "Unrelated", false, "Different event")]));
        await processing.SaveIntermediateAsync(historical, PreparationStep.Similarity, new string('A', 64), json);
        await processing.RecordPreparationDiagnosticAsync(historical, PreparationStep.Similarity, PreparationDiagnosticCode.SemanticCheckIncomplete);
        var oldReview = await processing.PublishAsync(historical, new("Saved old copy", "Saved headline", PreparationDisposition.Review));
        await using var db = new MySqlConnection(connection); await db.OpenAsync();
        await using (var remove = new MySqlCommand("DELETE FROM TopicDuplicateLinks WHERE TopicId=@id", db))
        {
            remove.Parameters.AddWithValue("id", old.Id.ToString());
            Check(await remove.ExecuteNonQueryAsync() == 1, "predecessor fixture has no committed duplicate record");
        }
        Check((await Links(old.Id)).SequenceEqual([target.Id]), "existing legacy Review reads the linked validated attempt, not unrelated matches");
        var oldDup = await composition.MoveToFolderAsync(old.Id, oldReview.Revision, SystemFolder.Duplicates);
        Check((await Links(old.Id)).SequenceEqual([target.Id]), "grandfathered rejection retains unambiguous historical match");
        // A pre-link manual move kept the Review verdict, but not the original the presenter meant.
        await using (var remove = new MySqlCommand("DELETE FROM TopicDuplicateLinks WHERE TopicId=@id", db))
        {
            remove.Parameters.AddWithValue("id", old.Id.ToString());
            Check(await remove.ExecuteNonQueryAsync() == 1, "legacy manual move fixture has no recorded choice");
        }
        Check((await Links(old.Id)).Length == 0, "a historical move without a recorded original cannot turn a Review suggestion into a confirmed duplicate");
        var movedOut = await composition.MoveToFolderAsync(old.Id, oldDup.Revision, SystemFolder.Inbox);
        await Reject<InvalidOperationException>(() => composition.MoveToFolderAsync(old.Id, movedOut.Revision, SystemFolder.Duplicates));
        Check((await topics.GetAsync(old.Id)) is { Location.Folder: SystemFolder.Inbox } unmoved && unmoved.Revision == movedOut.Revision,
            "new filing cannot reuse legacy evidence after the story leaves that filing");
        await using (var seed = new MySqlCommand("UPDATE TopicLocations SET Folder='Duplicates' WHERE TopicId=@id; UPDATE Topics SET Revision=Revision+1 WHERE Id=@id", db))
        {
            seed.Parameters.AddWithValue("id", old.Id.ToString());
            await seed.ExecuteNonQueryAsync();
        }
        var missing = (await topics.GetAsync(old.Id))!;
        var same = await composition.MoveToFolderAsync(old.Id, missing.Revision, SystemFolder.Duplicates);
        Check(same.Revision == missing.Revision && (await Links(old.Id)).Length == 0, "an already-filed legacy Duplicate is readable without a target or a write");
        var repaired = await composition.FileDuplicateAsync(old.Id, missing.Revision, SystemFolder.Duplicates, alternative.Id);
        Check(repaired.Revision == missing.Revision + 1 && repaired.Location == missing.Location &&
            (await Links(old.Id)).SequenceEqual([alternative.Id]), "same-folder repair commits the chosen target and increments revision");
        pass("duplicate links: MySQL historical evidence, compatibility rejection, clearing and same-folder repair");

        var disappearing = await Create("Original removed during filing");
        var pending = await Create("Lead with an original about to disappear");
        pending = await processing.PublishAsync(await Claim(pending.Id), new("Saved copy", "Prepared title", PreparationDisposition.Review,
            DuplicateTargetIds: [disappearing.Id]));
        Check((await Links(pending.Id)).SequenceEqual([disappearing.Id]), "race starts with a linked Review");
        await using var deletion = await db.BeginTransactionAsync();
        await using (var remove = new MySqlCommand("DELETE FROM ReportHeadlines WHERE TopicId=@id; DELETE FROM TopicLocations WHERE TopicId=@id; DELETE FROM Topics WHERE Id=@id", db, deletion))
        {
            remove.Parameters.AddWithValue("id", disappearing.Id.ToString());
            await remove.ExecuteNonQueryAsync();
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var filing = composition.MoveToFolderAsync(pending.Id, pending.Revision, SystemFolder.Duplicates, cancellationToken: deadline.Token);
        await using var observer = new MySqlConnection(connection); await observer.OpenAsync(deadline.Token);
        await using var waiting = new MySqlCommand("SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE DB=DATABASE() AND INFO LIKE 'SELECT TopicId FROM TopicLocations WHERE TopicId IN (%) FOR SHARE'", observer);
        while (Convert.ToInt32(await waiting.ExecuteScalarAsync(deadline.Token)) == 0) await Task.Delay(20, deadline.Token);
        await deletion.CommitAsync(deadline.Token);
        await Reject<InvalidOperationException>(() => filing);
        Check((await topics.GetAsync(pending.Id)) is { Location.Folder: SystemFolder.Review } still && still.Revision == pending.Revision &&
            await topics.GetAsync(disappearing.Id) is null && (await Links(pending.Id)).Length == 0,
            "target removal that wins the lock leaves the subject in Review at its original revision");
        pass("duplicate links: recheck the still-existing original under the MySQL writer transaction");

        async Task<Topic> Create(string text) => (await topics.CreateAsync(new(text, null, "", "Controlled source"))).Topic;
        async Task<ProcessingAttempt> Claim(Guid id) => (await processing.TryClaimAsync(id, TimeSpan.FromMinutes(2)))!;
        async Task<Guid[]> Links(Guid id) => (await reopened.GetDuplicateTargetsAsync(id)).Select(t => t.Id).ToArray();
    }

    private static void Check(bool success, string message)
    { if (!success) throw new InvalidOperationException("Duplicate links: " + message); }

    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected refusal: " + typeof(T).Name);
    }
}