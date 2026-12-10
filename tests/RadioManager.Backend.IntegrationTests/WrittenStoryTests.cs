using RadioManager.Backend;
using RadioManager.Storage;

static class WrittenStoryTests
{
    internal static async Task Run(AzureWorkspace workspace, Action<string> pass)
    {
        var topics = new CloudTopicService(workspace);
        var jobs = new CloudProcessingService(workspace);
        var lease = TimeSpan.FromMinutes(1);
        var picture = ImagePreparationTests.Image();
        const string caption = "@newsdesk reports the crossing may reopen.\r\n\r\n**Última línea:** not confirmed.\r\nAttachment: image.jpg  ";
        const string address = "@newsdesk:";
        var message = address + " " + caption;
        var captioned = (await topics.CreateAsync(new(message, "Human title", "", "Photo desk", "telegram:-1042:50",
            [new("image.jpg", "image/jpeg", AttachmentKind.OriginalImage, new MemoryStream(picture))]))).Topic;
        var spans = SubmissionAddressing.Capture(message, [new(0, address.Length)]) with { NoPhotoFilenameAppended = true };
        await workspace.MutateAsync((tx, _) => { tx.Set(SubmissionAddressing.Key(captioned.Id), spans); return Task.FromResult(true); });
        using var model = new ControlledModel();
        using var http = new HttpClient(model);
        using var pipeline = PreparationTests.Service(workspace, http);
        var captionEdit = await topics.SaveAsync(captioned.Id, new(captioned.Revision, message, captioned.Title, "Later editorial draft."));
        await jobs.RegenerateAsync(captioned.Id, captionEdit.Revision);
        await Prepare(captioned.Id);
        var saved = (await topics.GetAsync(captioned.Id))!;
        var (input, addressing) = await topics.GetForPreparationAsync(saved.Id);
        Check(input is not null && SubmittedStory.Text(input, addressing) == caption && saved.OriginalContent == message && saved.FinalContent == caption
            && !model.Calls.ContainsKey("Editorial") && !model.Calls.ContainsKey("Fidelity"), "an addressed photo retains the real subject, filename-like caption, spacing and human title");
        Check(SubmittedStory.Text(saved with { OriginalContent = caption }, spans) == caption, "stale offsets never strip words from changed text");
        foreach (var references in new[] { "  https://paper.invalid/news", "<https://paper.invalid/news>\r\n[Second source](https://other.invalid/story)", "  " })
            Check(SubmittedStory.Text(saved with { OriginalContent = references }, null) is null, "references alone are not supplied prose");
        pass("private recovery selector and saved photo caption agree exactly; verified routing goes, subject mentions and literal filename text stay");

        const string evidence = "Original image: crossing.png";
        const string correction = "  @newsdesk says the crossing may reopen.\r\n\r\nAttachment: crossing.png\r\n**Service remains provisional.**  ";
        var photo = (await topics.CreateAsync(new(evidence, null, "", "Photo desk", Attachments:
            [new("crossing.png", "image/png", AttachmentKind.OriginalImage, new MemoryStream(picture))]))).Topic;
        using var unusedModel = new ControlledModel();
        using (var photoHttp = new HttpClient(unusedModel)) using (var initial = PreparationTests.Service(workspace, photoHttp))
            await initial.PrepareAsync((await jobs.TryClaimAsync(photo.Id, lease))!);
        var held = (await topics.GetAsync(photo.Id))!;
        Check(held.Location.Folder == SystemFolder.RawInput && held.FinalContent == "" && held.Title is null && unusedModel.Calls.IsEmpty
            && (await jobs.GetDiagnosticsAsync(held.Id))?.Stage == ProcessingStage.AwaitingText, "a picture alone is retained without inference");
        var edited = await topics.SaveAsync(held.Id, new(held.Revision, held.OriginalContent, null, correction));
        Check((await topics.GetAsync(held.Id))?.FinalContent == correction && await jobs.TryClaimAsync(held.Id, lease) is null,
            "ordinary save retains the correction without starting work");
        await jobs.RegenerateAsync(held.Id, edited.Revision);
        await Prepare(held.Id);
        saved = (await topics.GetAsync(held.Id))!;
        await using var retained = await topics.OpenAttachmentAsync(saved.Id, saved.Attachments.Single().Id);
        using var copy = new MemoryStream(); await retained.CopyToAsync(copy);
        Check(saved.OriginalContent == evidence && saved.FinalContent == correction && saved.Title == "@newsdesk says the crossing may reopen."
            && saved.Location.Folder == SystemFolder.Inbox && copy.ToArray().SequenceEqual(picture) && !model.Calls.ContainsKey("Editorial"),
            "only explicit regeneration prepares the supplied picture text and leaves the original material intact");
        pass("picture-only hold, quiet saved body and explicit regeneration exercise the real preparation pipeline without touching evidence");

        var early = (await topics.CreateAsync(new(address, "Harbour timetable", "", "Photo desk", "telegram:-1042:51",
            [new("image.jpg", "image/jpeg", AttachmentKind.OriginalImage, new MemoryStream(picture))]))).Topic;
        await workspace.MutateAsync((tx, _) => { tx.Set(SubmissionAddressing.Key(early.Id), SubmissionAddressing.Capture(address, [new(0, address.Length)])); return Task.FromResult(true); });
        const string earlyText = "  The harbour may extend its hours.\r\n\r\n**A decision is due Friday.**  ";
        var earlyEdit = await topics.SaveAsync(early.Id, new(early.Revision, early.OriginalContent, early.Title, earlyText));
        Check(await jobs.TryClaimAsync(early.Id, lease) is null && await jobs.GetDiagnosticsAsync(early.Id) is null,
            "saving the first body before the worker arrives does not start preparation");
        await jobs.RegenerateAsync(early.Id, earlyEdit.Revision);
        await Prepare(early.Id);
        var reopened = (await new CloudTopicService(workspace).GetAsync(early.Id))!;
        Check(reopened.FinalContent == earlyText && reopened.Location.Folder == SystemFolder.Inbox && reopened.Title == early.Title
            && reopened.OriginalContent == address && reopened.Attachments.SequenceEqual(early.Attachments),
            "regenerating before the first worker claim must file the exact presenter body and preserve the original photo and address");
        pass("an addressed photo can be given its first story before or after a worker sees it");

        var oversized = new string('λ', 65000) + "\r\n\r\n**Exact last line.**  ";
        var large = (await topics.CreateAsync(new(oversized, null, "", ""))).Topic;
        using var sizeModel = new ControlledModel();
        using (var sizeHttp = new HttpClient(sizeModel)) using (var bounded = PreparationTests.Service(workspace, sizeHttp))
            await bounded.PrepareAsync((await jobs.TryClaimAsync(large.Id, lease))!);
        saved = (await topics.GetAsync(large.Id))!;
        Check(saved.Location.Folder == SystemFolder.AiProcessing && saved.Title is null && saved.FinalContent == oversized
            && saved.OriginalContent == oversized && !sizeModel.Calls.ContainsKey("Extraction") && !sizeModel.Calls.ContainsKey("Headline")
            && (await jobs.GetLatestPreparationDiagnosticsAsync(large.Id)).Any(d => d.Code == PreparationDiagnosticCode.ModelInputTooLarge),
            "a retained story over the model limit stays whole on a safe-title hold without an oversized request");
        await jobs.ResolveTitleAsync(saved.Id, saved.Revision, "Presenter's title");
        Check((await topics.GetAsync(saved.Id))?.FinalContent == oversized, "resolving the large story leaves every word intact");
        pass("oversized accepted prose survives the model limit, title hold and explicit resolution");

        async Task Prepare(Guid id) => await pipeline.PrepareAsync((await jobs.TryClaimAsync(id, lease))!);
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
