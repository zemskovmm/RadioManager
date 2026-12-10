using RadioManager.Backend;
using RadioManager.Storage;

static class PictureRetryTests
{
    public static async Task Run(AzureWorkspace workspace, AzureWorkspace reopened, Action<bool, string> check)
    {
        var topics = new CloudTopicService(workspace);
        var composition = new CloudCompositionService(workspace);
        var processing = new CloudProcessingService(workspace);
        var lease = TimeSpan.FromMinutes(1);
        const string original = "@photo_desk";
        const string lead = "  @photo_desk reports the bridge may reopen on Friday.\r\n\r\nAttachment: bridge.gif\r\n";
        using var bytes = new MemoryStream(Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7"));
        var untouched = (await topics.CreateAsync(new("Attachment: bridge.gif", null, "", "Photo desk", Attachments:
            [new("bridge.gif", "image/gif", AttachmentKind.OriginalImage, new MemoryStream(bytes.ToArray()))]))).Topic;
        var filedEarly = await composition.MoveToFolderAsync(untouched.Id, untouched.Revision, SystemFolder.ParsingErrors);
        var savedEarly = await topics.SaveAsync(filedEarly.Id, new(filedEarly.Revision, untouched.OriginalContent, null, lead));
        var earlyRetry = await processing.RetryAsync(savedEarly.Id, savedEarly.Revision);
        var reopenedInput = await new CloudTopicService(reopened).GetForPreparationAsync(earlyRetry.Id);
        check(earlyRetry.Location.Folder == SystemFolder.RawInput && earlyRetry.FinalContent == "" && reopenedInput.Topic?.OriginalContent == lead
            && (await processing.DiscoverEligibleAsync(100)).Contains(earlyRetry.Id),
            "Retry AI before a picture's first worker claim preserves the exact saved body and makes it eligible");
        await composition.MoveToFolderAsync(earlyRetry.Id, earlyRetry.Revision, SystemFolder.Rejected);

        var picture = (await topics.CreateAsync(new(original, null, "", "Photo desk", "telegram:-61043:1",
            [new("bridge.gif", "image/gif", AttachmentKind.OriginalImage, bytes)]))).Topic;
        var addressKey = SubmissionAddressing.Key(picture.Id);
        var inputKey = $"picture-input:{picture.Id:D}";
        var signal = $"signal:prepare:{picture.Id:D}";
        await workspace.MutateAsync((tx, _) =>
        {
            tx.Set(addressKey, SubmissionAddressing.Capture(original, [new(0, original.Length)]));
            return Task.FromResult(true);
        });
        var old = (await processing.TryClaimAsync(picture.Id, lease))!;
        var held = await processing.RetainPictureAsync(old);
        var errors = await composition.MoveToFolderAsync(held.Id, held.Revision, SystemFolder.ParsingErrors);
        var corrected = await topics.SaveAsync(errors.Id, new(errors.Revision, original, null, lead));
        var savedGeneration = (await workspace.ReadAsync()).Generation;
        try { await processing.RetryAsync(errors.Id, errors.Revision); throw new Exception("A stale retry succeeded."); }
        catch (EditorialConflictException) { }
        var beforeRetry = await topics.GetForPreparationAsync(picture.Id);
        var quiet = await workspace.ReadAsync();
        check(quiet.Generation == savedGeneration && !quiet.Keys(signal).Any() && !quiet.Keys(inputKey).Any() &&
            beforeRetry.Topic is { OriginalContent: original, FinalContent: lead } && beforeRetry.Addressing?.WithoutAddress(original) == "",
            "saving a corrected body and a stale Retry AI leave the picture's intake and hold untouched");

        // Moving the corrected Topic by hand is not Retry AI.
        var raw = await composition.MoveToFolderAsync(corrected.Id, corrected.Revision, SystemFolder.RawInput);
        var moved = await workspace.ReadAsync();
        check(raw.FinalContent == lead && !moved.Keys(inputKey).Any() && !moved.Keys(signal).Any() &&
            await processing.TryClaimAsync(raw.Id, lease) is null, "manual return to Raw Input neither captures the saved body nor schedules the photo");
        errors = await composition.MoveToFolderAsync(raw.Id, raw.Revision, SystemFolder.ParsingErrors);
        var retried = await processing.RetryAsync(errors.Id, errors.Revision);
        var reader = new CloudTopicService(reopened);
        var worker = new CloudProcessingService(reopened);
        var pending = await reopened.ReadAsync();
        try { await worker.RetryAsync(errors.Id, errors.Revision); throw new Exception("A repeated Retry AI succeeded."); }
        catch (EditorialConflictException) { }
        var (input, addressing) = await reader.GetForPreparationAsync(retried.Id);
        check(input?.OriginalContent == lead && addressing is null && input.Attachments.Count == 0 &&
            (await reopened.ReadAsync()).Generation == pending.Generation,
            "after restart Retry AI supplies the exact presenter text without intake addressing or picture trailers");
        check(retried.Location.Folder == SystemFolder.RawInput && retried.FinalContent == "" && pending.Keys(signal).Any() &&
            (await worker.DiscoverEligibleAsync(100)).Contains(retried.Id), "Retry AI makes the corrected photo discoverable in Raw Input");
        var next = await worker.TryClaimAsync(retried.Id, lease) ?? throw new Exception("Corrected photo could not be claimed.");
        check(await processing.TryClaimAsync(retried.Id, lease) is null, "only one worker can claim the corrected photo");
        try { await processing.PublishAsync(old, new("Stale.", "Old", PreparationDisposition.Inbox)); throw new Exception("A stale owner published."); }
        catch (ProcessingOwnershipException) { }
        var published = await worker.PublishAsync(next, new(input!.OriginalContent, "Bridge update", PreparationDisposition.Inbox));
        var story = (await reader.GetAsync(published.Id))!;
        var filed = await reopened.ReadAsync();
        await using var retained = await reader.OpenAttachmentAsync(story.Id, picture.Attachments.Single().Id);
        using var copy = new MemoryStream(); await retained.CopyToAsync(copy);
        check(story.Id == held.Id && story.Location.Folder == SystemFolder.Inbox && story.OriginalContent == original && story.FinalContent == lead &&
            story.Attachments.SequenceEqual(held.Attachments) && copy.ToArray().SequenceEqual(bytes.ToArray()) &&
            (await filed.GetAsync<SubmissionAddressing>(addressKey))?.WithoutAddress(original) == "" && !filed.Keys(signal).Any() &&
            !filed.Keys(CloudRecords.CompletionKey(old.AttemptId)).Any() && filed.Keys(CloudRecords.CompletionKey(next.AttemptId)).Any(),
            "the new retry owner files the corrected body once with the original caption, addressing and file intact");

        var edited = await topics.SaveAsync(story.Id, new(story.Revision, original, story.Title, "Later editorial notes."));
        var queued = await processing.RegenerateAsync(story.Id, edited.Revision);
        check((await reader.GetForPreparationAsync(story.Id)).Topic?.OriginalContent == lead,
            "regenerating a completed photo does not replace its captured input with later editorial edits");
        await processing.StopAsync(story.Id, queued.Revision);
    }
}