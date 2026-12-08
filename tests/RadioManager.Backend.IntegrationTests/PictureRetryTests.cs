using RadioManager.Backend;

static class PictureRetryTests
{
    public static async Task Run(ITopicService topics, ICompositionService composition, IProcessingService processing,
        Action<bool, string> check, Func<Guid, Task<bool>>? signalled = null)
    {
        var lease = TimeSpan.FromMinutes(1);
        using var bytes = new MemoryStream(Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7"));
        var picture = (await topics.CreateAsync(new("", null, "", "Photo desk", Attachments: [new("bridge.gif", "image/gif", AttachmentKind.OriginalImage, bytes)]))).Topic;
        var old = (await processing.TryClaimAsync(picture.Id, lease))!;
        var held = await processing.RetainPictureAsync(old);
        var errors = await composition.MoveToFolderAsync(held.Id, held.Revision, SystemFolder.ParsingErrors);
        var corrected = await topics.SaveAsync(errors.Id, new(errors.Revision, "The bridge may reopen on Friday.", null, ""));
        try { await processing.RetryAsync(errors.Id, errors.Revision); throw new Exception("A stale retry succeeded."); }
        catch (EditorialConflictException) { }

        // Moving the corrected Topic by hand is not Retry AI.
        var raw = await composition.MoveToFolderAsync(corrected.Id, corrected.Revision, SystemFolder.RawInput);
        check(await processing.TryClaimAsync(raw.Id, lease) is null && (signalled is null || !await signalled(raw.Id)),
            "manual return to Raw Input does not schedule an awaiting-text photo");
        errors = await composition.MoveToFolderAsync(raw.Id, raw.Revision, SystemFolder.ParsingErrors);
        var retried = await processing.RetryAsync(errors.Id, errors.Revision);
        check(retried.Location.Folder == SystemFolder.RawInput && (signalled is null || await signalled(retried.Id)) &&
            (await processing.DiscoverEligibleAsync(100)).Contains(retried.Id), "Retry AI makes the corrected photo discoverable in Raw Input");
        var next = await processing.TryClaimAsync(retried.Id, lease) ?? throw new Exception("Corrected photo could not be claimed.");
        try { await processing.PublishAsync(old, new("Stale.", "Old", PreparationDisposition.Inbox)); throw new Exception("A stale owner published."); }
        catch (ProcessingOwnershipException) { }
        var published = await processing.PublishAsync(next, new("Prepared copy.", "Bridge update", PreparationDisposition.Inbox));
        check(published.Id == held.Id && published.Location.Folder == SystemFolder.Inbox && published.OriginalContent == corrected.OriginalContent &&
            published.Attachments.SequenceEqual(held.Attachments), "the new retry owner prepares the same corrected photo");
    }
}