using System.Text.Json;
using RadioManager.Backend;
using RadioManager.Storage;

static class DuplicateLinkTests
{
    public static async Task RunAsync(AzureWorkspace workspace, string connection, Action<bool, string> check)
    {
        var topics = new CloudTopicService(workspace);
        var processing = new CloudProcessingService(workspace);
        var target = (await topics.CreateAsync(new("First lead", "Target title", "", "Controlled source"))).Topic;
        var subject = (await topics.CreateAsync(new("Similar lead", null, "", "Controlled source"))).Topic;
        var attempt = (await processing.TryClaimAsync(subject.Id, TimeSpan.FromMinutes(2)))!;
        var active = (await topics.GetAsync(subject.Id))!;
        var work = await processing.GetDiagnosticsAsync(subject.Id);
        var marked = await topics.SetMarkerAsync(active.Id, active.Revision, TopicMarker.Indigo);
        check(marked.Marker == TopicMarker.Indigo && marked.Revision == active.Revision && marked.Location == active.Location &&
            marked.OriginalContent == active.OriginalContent && marked.FinalContent == active.FinalContent && marked.Title == active.Title &&
            await processing.GetDiagnosticsAsync(subject.Id) == work,
            "marking a Processing card keeps the original attempt, lease, location, revision and text");
        var review = await processing.PublishAsync(attempt, new("Prepared copy", "Prepared title", PreparationDisposition.Review,
            DuplicateTargetIds: [target.Id, subject.Id, Guid.NewGuid(), target.Id]));
        var reopened = AzureWorkspace.FromConnectionString(connection, workspace.Name, "radiomanagertests");
        var composition = new CloudCompositionService(reopened);
        check(review.Marker == TopicMarker.Indigo && (await composition.GetFolderAsync(SystemFolder.Review)).Single(t => t.Id == subject.Id).Marker == TopicMarker.Indigo &&
            (await new CloudTopicService(reopened).GetAsync(target.Id))?.Marker is null,
            "the original attempt publishes normally and only its marked card reopens with the chosen color");
        check(review.Location.Folder == SystemFolder.Review && (await composition.GetDuplicateTargetsAsync(review.Id)).Select(t => t.Id).SequenceEqual([target.Id]),
            "duplicate links: reopened Review shows only the existing, non-self target of the committed attempt");

        var renamed = await topics.SaveAsync(target.Id, new(target.Revision, target.OriginalContent, "Renamed target", target.FinalContent));
        await composition.MoveToFolderAsync(renamed.Id, renamed.Revision, SystemFolder.Inbox);
        check((await composition.GetDuplicateTargetsAsync(review.Id)).Single() is { Title: "Renamed target", Location.Folder: SystemFolder.Inbox },
            "duplicate links: read resolves the target's current title and folder by immutable identity");
        var other = (await topics.CreateAsync(new("Second lead", "Another target", "", "Controlled source"))).Topic;
        await Reject<ArgumentException>(() => composition.FileDuplicateAsync(review.Id, review.Revision, SystemFolder.Duplicates, review.Id));
        await Reject<KeyNotFoundException>(() => composition.FileDuplicateAsync(review.Id, review.Revision, SystemFolder.Duplicates, Guid.NewGuid()));
        check((await topics.GetAsync(review.Id)) is { } unchanged && unchanged.Revision == review.Revision && unchanged.Location == review.Location &&
            (await composition.GetDuplicateTargetsAsync(review.Id)).Single().Id == target.Id,
            "duplicate links: nonexistent and self-target choices leave revision, location and link unchanged");
        var filed = await composition.FileDuplicateAsync(review.Id, review.Revision, SystemFolder.Duplicates, other.Id);
        await Reject<EditorialConflictException>(() => composition.FileDuplicateAsync(review.Id, review.Revision, SystemFolder.Duplicates, target.Id));
        check(filed.Revision == review.Revision + 1 && filed.Location.Folder == SystemFolder.Duplicates && filed.OriginalContent == review.OriginalContent &&
            (await composition.GetDuplicateTargetsAsync(review.Id)).Single().Id == other.Id,
            "duplicate links: manual choice replaces the candidate and moves once; stale filing cannot replace it");
        var accepted = await composition.MoveToFolderAsync(filed.Id, filed.Revision, SystemFolder.Inbox);
        await composition.MoveToFolderAsync(accepted.Id, accepted.Revision, SystemFolder.Review);
        check((await composition.GetDuplicateTargetsAsync(filed.Id)).Count == 0,
            "duplicate links: moving out and back cannot resurrect the prior relationship");
        var unlinkedReview = (await topics.GetAsync(filed.Id))!;
        await Reject<InvalidOperationException>(() => composition.MoveToFolderAsync(unlinkedReview.Id, unlinkedReview.Revision, SystemFolder.Duplicates));
        check((await topics.GetAsync(filed.Id)) is { Location.Folder: SystemFolder.Review } untouched && untouched.Revision == unlinkedReview.Revision,
            "duplicate links: an unresolved Review cannot be newly filed without a choice");

        var legacy = await Legacy(PreparationDisposition.Review, [new(target.Id.ToString(), "Uncertain", false, "Same location, different details"),
            new(other.Id.ToString(), "SubstantiveUpdate", true, "New development")]);
        var before = (await workspace.ReadAsync()).Generation;
        check((await composition.GetDuplicateTargetsAsync(legacy.Id)).Single().Id == target.Id && (await workspace.ReadAsync()).Generation == before,
            "duplicate links: exact committed legacy evidence recovers the considered match without writing");
        var rejected = await composition.MoveToFolderAsync(legacy.Id, legacy.Revision, SystemFolder.Duplicates);
        check((await composition.GetDuplicateTargetsAsync(rejected.Id)).Single().Id == target.Id,
            "duplicate links: the compatibility rejection preserves an attributable historical target");

        var oldMove = await Legacy(PreparationDisposition.Review, [new(target.Id.ToString(), "Uncertain", false, "Possible repeat")]);
        await workspace.MutateAsync((tx, _) =>
        {
            CloudRecords.SetTopic(tx, oldMove with { Location = new(SystemFolder.Duplicates, null, null), Revision = oldMove.Revision + 1 });
            return Task.FromResult(true);
        });
        check((await composition.GetDuplicateTargetsAsync(oldMove.Id)).Count == 0,
            "duplicate links: a historical move without an original cannot confirm a Review suggestion");
        var oldRepeat = await Legacy(PreparationDisposition.Duplicates, [new(target.Id.ToString(), "ClearRepeat", false, "Same news")]);
        await topics.SetMarkerAsync(oldRepeat.Id, oldRepeat.Revision, TopicMarker.Red);
        await topics.SetMarkerAsync(oldRepeat.Id, oldRepeat.Revision, null);
        check((await topics.GetAsync(oldRepeat.Id)) is { Marker: null } cleared && cleared.Revision == oldRepeat.Revision &&
            (await composition.GetDuplicateTargetsAsync(oldRepeat.Id)).Single().Id == target.Id,
            "duplicate links: marking and clearing a historical automatic repeat preserve its revision-bound original");

        var ambiguous = await Legacy(PreparationDisposition.Review, [new(target.Id.ToString(), "Uncertain", false, "Possible repeat"),
            new(other.Id.ToString(), "Uncertain", false, "Another possible repeat")]);
        check((await composition.GetDuplicateTargetsAsync(ambiguous.Id)).Select(t => t.Id).SequenceEqual([target.Id, other.Id]),
            "duplicate links: a historical Review keeps each validated candidate without choosing one");
        before = (await workspace.ReadAsync()).Generation;
        await Reject<InvalidOperationException>(() => composition.MoveToFolderAsync(ambiguous.Id, ambiguous.Revision, SystemFolder.Duplicates));
        check((await workspace.ReadAsync()).Generation == before &&
            (await composition.GetDuplicateTargetsAsync(ambiguous.Id)).Select(t => t.Id).SequenceEqual([target.Id, other.Id]),
            "duplicate links: ambiguous rejection leaves the committed Review and its candidates untouched");
        var unlinked = await Legacy(PreparationDisposition.Duplicates, []);
        check(await composition.MoveToFolderAsync(unlinked.Id, unlinked.Revision, SystemFolder.Duplicates) is { } same && same.Revision == unlinked.Revision &&
            (await composition.GetDuplicateTargetsAsync(unlinked.Id)).Count == 0,
            "duplicate links: a previously filed unresolved Duplicate remains readable without a write");
        var repaired = await composition.FileDuplicateAsync(unlinked.Id, unlinked.Revision, SystemFolder.Duplicates, other.Id);
        check(repaired.Location == unlinked.Location && repaired.Revision == unlinked.Revision + 1 &&
            (await composition.GetDuplicateTargetsAsync(repaired.Id)).Single().Id == other.Id,
            "duplicate links: same-folder repair records a real choice at a new revision");

        var staleHistory = await Legacy(PreparationDisposition.Duplicates, [new(target.Id.ToString(), "ClearRepeat", false, "Same news")], stale: true);
        check((await composition.GetDuplicateTargetsAsync(staleHistory.Id)).Count == 0,
            "duplicate links: an older stage is not attributed to an unmatching completion attempt");
        var wrongVerdict = await Legacy(PreparationDisposition.Duplicates, [new(target.Id.ToString(), "ClearRepeat", true, "Contradictory comparison")]);
        check((await composition.GetDuplicateTargetsAsync(wrongVerdict.Id)).Count == 0,
            "duplicate links: an invalid historical verdict does not become an active link");

        await using var archive = WorkspaceArchive.PrivateTemporaryFile();
        await CloudBackup.ExportAsync(workspace, archive);
        archive.Position = 0;
        var restored = AzureWorkspace.FromConnectionString(connection, "dup" + Guid.NewGuid().ToString("N")[..16], "radiomanagertests");
        await restored.InitializeAsync();
        await CloudBackup.RestoreAsync(restored, archive);
        var restoredComposition = new CloudCompositionService(restored);
        check((await restoredComposition.GetDuplicateTargetsAsync(rejected.Id)).Single().Id == target.Id &&
            (await restoredComposition.GetDuplicateTargetsAsync(repaired.Id)).Single().Id == other.Id,
            "duplicate links: independent backup and restore preserve both attempt-bound and presenter-chosen associations");

        async Task<Topic> Legacy(PreparationDisposition disposition, SimilarityJudgment[] matches, bool stale = false)
        {
            var raw = (await topics.CreateAsync(new("Retained legacy lead", null, "", "Controlled source"))).Topic;
            var owner = (await processing.TryClaimAsync(raw.Id, TimeSpan.FromMinutes(2)))!;
            var json = JsonSerializer.Serialize(new SimilarityReview(matches));
            await processing.SaveIntermediateAsync(owner, PreparationStep.Similarity, new string('A', 64), json);
            await processing.RecordPreparationDiagnosticAsync(owner, PreparationStep.Similarity, PreparationDiagnosticCode.SemanticCheckIncomplete);
            if (stale)
            {
                await processing.RecordFailureAsync(owner, ProcessingError.UnexpectedFailure, false, TimeSpan.Zero);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                ProcessingAttempt? successor = null;
                while (successor is null)
                {
                    successor = await processing.TryClaimAsync(raw.Id, TimeSpan.FromMinutes(2), deadline.Token);
                    if (successor is null) await Task.Delay(TimeSpan.FromMilliseconds(300), deadline.Token);
                }
                owner = successor;
            }
            var published = await processing.PublishAsync(owner, new("Saved legacy copy", "Legacy title", disposition,
                DuplicateTargetIds: disposition == PreparationDisposition.Duplicates ? [target.Id] : null));
            await workspace.MutateAsync((tx, _) => { tx.Delete($"duplicate-links:{raw.Id:D}"); return Task.FromResult(true); });
            return published;
        }
    }

    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected refusal: " + typeof(T).Name);
    }
}