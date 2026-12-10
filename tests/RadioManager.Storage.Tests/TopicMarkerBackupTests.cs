using System.Text.Json;
using System.Text.Json.Nodes;
using RadioManager.Backend;
using RadioManager.Storage;

internal static class TopicMarkerBackupTests
{
    private const int RejectedWireValue = 6;

    internal static async Task RunAsync(Func<Task<AzureWorkspace>> empty, Action<bool, string> check)
    {
        await PictureInputAsync(empty, check);
        var source = await empty();
        var topics = new CloudTopicService(source);
        var first = (await topics.CreateAsync(new("Original", "Title", "Notes", "fixture"))).Topic.Id;
        var other = (await topics.CreateAsync(new("Other original", "Other title", "Notes", "fixture"))).Topic.Id;
        var missing = Guid.NewGuid();
        var target = await empty();
        foreach (var (reason, keyId, payload) in new (string, Guid, object)[]
        {
            ("undefined marker", first, new { TopicId = first, Marker = 999 }),
            ("marker key/payload mismatch", first, new { TopicId = other, Marker = 0 }),
            ("orphan marker", missing, new { TopicId = missing, Marker = 0 }),
            ("missing marker field", first, new { TopicId = first }),
            ("null marker field", first, new { TopicId = first, Marker = (int?)null }),
            ("unknown marker field", first, new { TopicId = first, Marker = 0, Extra = true })
        })
        {
            var key = $"topic-marker:{keyId:D}";
            await source.MutateAsync((tx, _) => { tx.Set(key, payload); return Task.FromResult(true); });
            await RefuseArchiveAsync(source, target, reason, check);
            await source.MutateAsync((tx, _) => { tx.Delete(key); return Task.FromResult(true); });
        }
        foreach (var (owner, payload) in new (Guid, object)[] {
            (missing, new { TopicId = missing }), (first, new { TopicId = other }), (first, new { TopicId = first, Enabled = false }) })
        {
            var key = $"topic-demo:{owner:D}";
            await source.MutateAsync((tx, _) => { tx.Set(key, payload); return Task.FromResult(true); });
            await RefuseArchiveAsync(source, target, "invalid demo owner or schema", check);
            await source.MutateAsync((tx, _) => { tx.Delete(key); return Task.FromResult(true); });
        }
        var attempt = Guid.NewGuid();
        var completionKey = CloudRecords.CompletionKey(attempt);
        await source.MutateAsync((tx, _) =>
        {
            tx.Set(completionKey, new CloudCompletionRecord(attempt, first, null, "Title", (SystemFolder)RejectedWireValue, tx.UtcNow, null, 1));
            return Task.FromResult(true);
        });
        await RefuseArchiveAsync(source, target, "Rejected as an automatic completion folder", check);
        await source.MutateAsync((tx, _) => { tx.Delete(completionKey); return Task.FromResult(true); });
        var firstKey = CloudRecords.TopicKey(first);
        var inline = (await (await source.ReadAsync()).GetAsync<JsonObject>(firstKey))!;
        inline["Marker"] = 0;
        await source.MutateAsync((tx, _) => { tx.Set(firstKey, inline); return Task.FromResult(true); });
        await RefuseArchiveAsync(source, target, "marker embedded in the strict Topic payload", check);
        inline.Remove("Marker"); inline["NeedsDemo"] = true;
        await source.MutateAsync((tx, _) => { tx.Set(firstKey, inline); return Task.FromResult(true); });
        await RefuseArchiveAsync(source, target, "demo embedded in the strict Topic payload", check);
        await RoundTripAsync(empty, check);
    }

    private static async Task RoundTripAsync(Func<Task<AzureWorkspace>> empty, Action<bool, string> check)
    {
        var source = await empty();
        var id = Guid.NewGuid();
        var topicKey = CloudRecords.TopicKey(id);
        var markerKey = $"topic-marker:{id:D}";
        var predecessor = new { Id = id, OriginalContent = "Original lead", Title = "Saved title", FinalContent = "Notes",
            Source = "fixture", SourceUniqueId = (string?)null, Revision = 3L, Attachments = Array.Empty<AttachmentInfo>() };
        await source.MutateAsync((tx, _) =>
        {
            tx.Set(topicKey, predecessor);
            tx.Set(CloudRecords.LocationKey(id), new CloudLocationRecord(id, SystemFolder.Inbox, null, null));
            return Task.FromResult(true);
        });
        async Task<AzureWorkspace> RestoreCopy(AzureWorkspace from)
        {
            using var archive = new MemoryStream();
            await CloudBackup.ExportAsync(from, archive); archive.Position = 0;
            var copy = await empty(); await CloudBackup.RestoreAsync(copy, archive); return copy;
        }
        var legacy = await RestoreCopy(source);
        var unmarked = (await new CloudTopicService(legacy).GetAsync(id))!;
        check(unmarked.Location.Folder == SystemFolder.Inbox && unmarked.Revision == predecessor.Revision && unmarked.Marker is null &&
            !(await legacy.ReadAsync()).Keys("topic-marker:").Any(), "pre-marker archive restores without adding marker records");

        await new CloudTopicService(legacy).SetMarkerAsync(id, unmarked.Revision, TopicMarker.Red);
        var marked = await RestoreCopy(legacy);
        var red = await (await marked.ReadAsync()).GetAsync<JsonObject>(markerKey);
        check(red?["TopicId"]?.GetValue<Guid>() == id && red["Marker"]?.GetValue<int>() == 0 &&
            (await new CloudTopicService(marked).GetAsync(id))?.Marker == TopicMarker.Red,
            "zero-valued red marker survives restore distinctly from an absent marker");

        await new CloudTopicService(marked).SetMarkerAsync(id, unmarked.Revision, TopicMarker.Indigo);
        var moved = await new CloudCompositionService(marked).MoveToFolderAsync(id, unmarked.Revision, SystemFolder.Rejected);
        var restored = await RestoreCopy(marked);
        var story = (await new CloudCompositionService(restored).GetFolderAsync(SystemFolder.Rejected)).Single();
        var snapshot = await restored.ReadAsync();
        var marker = await snapshot.GetAsync<JsonObject>(markerKey);
        check(story.Id == id && story.Location.Folder == (SystemFolder)RejectedWireValue && story.Revision == moved.Revision && story.Marker == TopicMarker.Indigo &&
            marker?["TopicId"]?.GetValue<Guid>() == id && marker["Marker"]?.GetValue<int>() == 5,
            "manually rejected story and its separate marker survive backup and restore");
        var expected = JsonSerializer.SerializeToNode(predecessor)!.AsObject();
        expected["Revision"] = moved.Revision;
        check(JsonNode.DeepEquals(expected, await snapshot.GetAsync<JsonObject>(topicKey)),
            "marked Topic retains the exact predecessor fields and original material");
    }

    private static async Task PictureInputAsync(Func<Task<AzureWorkspace>> empty, Action<bool, string> check)
    {
        async Task<AzureWorkspace> RestoreCopy(AzureWorkspace from)
        {
            using var archive = new MemoryStream();
            await CloudBackup.ExportAsync(from, archive); archive.Position = 0;
            var copy = await empty(); await CloudBackup.RestoreAsync(copy, archive); return copy;
        }

        var source = await empty();
        var topics = new CloudTopicService(source);
        var processing = new CloudProcessingService(source);
        const string original = "Attachment: crossing.png";
        const string lead = "The crossing may reopen.\r\n\r\n**Update:** one inspection remains.";
        using var image = new MemoryStream("retained picture bytes"u8.ToArray());
        var picture = (await topics.CreateAsync(new(original, "Crossing update", "", "Photo desk", Attachments:
            [new("crossing.png", "image/png", AttachmentKind.Attachment, image)]))).Topic;
        var lease = TimeSpan.FromMinutes(1);
        var held = await processing.RetainPictureAsync((await processing.TryClaimAsync(picture.Id, lease))!);
        var saved = await topics.SaveAsync(held.Id, new(held.Revision, original, held.Title, lead));
        await topics.SetNeedsDemoAsync(saved.Id, saved.Revision, true);

        var waiting = await RestoreCopy(source);
        var jobs = new CloudProcessingService(waiting);
        var waitingInput = (await new CloudTopicService(waiting).GetForPreparationAsync(held.Id)).Topic;
        check(!(await waiting.ReadAsync()).Keys("picture-input:").Any() && waitingInput is { OriginalContent: original, FinalContent: lead } &&
            (await jobs.GetDiagnosticsAsync(held.Id))?.Stage == ProcessingStage.AwaitingText && await jobs.TryClaimAsync(held.Id, lease) is null,
            "archive without supplemental input restores the quiet photo and its saved body without backfilling a row");

        await jobs.RegenerateAsync(held.Id, saved.Revision);
        var pending = await RestoreCopy(waiting);
        var reader = new CloudTopicService(pending);
        var worker = new CloudProcessingService(pending);
        var story = (await reader.GetAsync(held.Id))!;
        var input = (await reader.GetForPreparationAsync(held.Id)).Topic;
        await using var file = await reader.OpenAttachmentAsync(held.Id, picture.Attachments.Single().Id);
        using var bytes = new MemoryStream(); await file.CopyToAsync(bytes);
        check(story is { Location.Folder: SystemFolder.AiProcessing, OriginalContent: original, FinalContent: "", NeedsDemo: true } && story.Title == held.Title &&
            story.Attachments.SequenceEqual(picture.Attachments) && bytes.ToArray().SequenceEqual(image.ToArray()) && input?.OriginalContent == lead &&
            await worker.TryClaimAsync(held.Id, lease) is not null && await worker.TryClaimAsync(held.Id, lease) is null,
            "pending Regenerate restores the exact picture correction, its physical original and one claimable job");

        var other = (await topics.CreateAsync(new("No picture", null, "Body", "fixture"))).Topic.Id;
        var missing = Guid.NewGuid();
        var target = await empty();
        foreach (var (reason, keyId, payload) in new (string, Guid, object)[]
        {
            ("blank picture input", held.Id, new { TopicId = held.Id, Text = " \t" }),
            ("missing picture text", held.Id, new { TopicId = held.Id }),
            ("unknown picture input field", held.Id, new { TopicId = held.Id, Text = lead, Extra = true }),
            ("picture input key/payload mismatch", other, new { TopicId = held.Id, Text = lead }),
            ("orphan picture input", missing, new { TopicId = missing, Text = lead }),
            ("input on a topic without a picture", other, new { TopicId = other, Text = lead })
        })
        {
            var key = $"picture-input:{keyId:D}";
            await source.MutateAsync((tx, _) => { tx.Set(key, payload); return Task.FromResult(true); });
            await RefuseArchiveAsync(source, target, reason, check);
            await source.MutateAsync((tx, _) => { tx.Delete(key); return Task.FromResult(true); });
        }
    }

    private static async Task RefuseArchiveAsync(AzureWorkspace source, AzureWorkspace target, string reason, Action<bool, string> check)
    {
        using var archive = new MemoryStream();
        await source.ExportArchiveAsync(archive); // Valid raw archive, invalid domain record.
        archive.Position = 0;
        try { await CloudBackup.RestoreAsync(target, archive); throw new Exception($"Restore accepted {reason}."); }
        catch (InvalidDataException) { }
        var snapshot = await target.ReadAsync();
        using var output = new MemoryStream();
        try { await CloudBackup.ExportAsync(source, output); throw new Exception($"Export accepted {reason}."); }
        catch (InvalidDataException) { }
        check(snapshot.Generation == 0 && !snapshot.Keys().Any() && output.Length == 0,
            $"{reason} rejected before writing a backup or activating its restore target");
    }
}