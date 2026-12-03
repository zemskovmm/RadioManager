using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;
using SkiaSharp;

static class ImagePreparationTests
{
    public static async Task Run(string cs, string root, Action<string> pass)
    {
        foreach (var failure in new[] { "redirect", "response", "request", "insecure" })
        {
            using var controlled = new ImageTransportResponse(failure);
            using var client = new HttpClient(new BoundedImageTransport(controlled));
            var uri = failure == "insecure" ? "http://controlled.invalid/test" : "https://controlled.invalid/test";
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new ByteArrayContent(failure == "request" ? new byte[12 * 1024 * 1024 + 1] : [1]) };
            await Throws<HttpRequestException>(() => client.SendAsync(request));
            Check(failure is "request" or "insecure" ? controlled.Calls == 0 : controlled.Calls == 1, "closed transport bound " + failure);
        }
        pass("production image transport rejects redirects, oversized requests/responses and insecure destinations without follow-up requests");
        var passageId = Guid.NewGuid();
        var exact = PreparationAgents.Parse<ImageInterpretation>(JsonSerializer.Serialize(new ImageInterpretation([new(passageId.ToString(), [new("The council said the bridge may open Tuesday.", false), new("A meeting followed.", false), new("A disputed claim.", true)], true)])));
        ImagePreparationAgent.Validate(exact, [new(passageId, "hash", "image/png", 1, 1, [])]);
        Check(exact.Images[0].Uncertainties().SequenceEqual(["The council said the bridge may open Tuesday.", "A disputed claim."]) && !exact.Images[0].Passages[0].Uncertain, "raw false annotation and derived uncertainty remain distinct");
        var passages = new ImageInterpretation([new(passageId.ToString(), [new("The council said", false), new("the bridge may open Tuesday.", true), new("A meeting followed.", false)], true)]);
        ImagePreparationAgent.Validate(passages, [new(passageId, "hash", "image/png", 1, 1, [])]);
        Check(passages.Images[0].SupportedText() == "The council said the bridge may open Tuesday. A meeting followed."
            && passages.Images[0].Uncertainties().SequenceEqual(["the bridge may open Tuesday."]), "ordered passage derivation");
        var topics = new TopicService(cs, new ManagedAttachmentStore(root));
        var processing = new ProcessingService(cs);
        await using var sql = new MySqlConnection(cs); await sql.OpenAsync();
        var png = Image(); var jpeg = Image(format: SKEncodedImageFormat.Jpeg);
        // Source ownership is checked even if a real retained image ID is guessed.
        var foreign = await New(); var owner = await New();
        await Throws<KeyNotFoundException>(() => topics.OpenAttachmentAsync(foreign.Id, owner.Attachments[0].Id));

        const string lead = "The observatory may reopen Thursday.";
        const string addressedLead = "Radio Desk 📻 " + lead;
        var prior = (await topics.CreateAsync(new(lead, "Observatory reopening", "Earlier lead about the observatory.", "Observatory desk"))).Topic;
        foreach (var imageEnabled in new[] { false, true })
        {
            var origin = new TopicService.TelegramOrigin(203, -315, imageEnabled ? 2 : 1, 299, "test")
            {
                Addressing = SubmissionAddressing.Capture(addressedLead, [new(0, "Radio Desk 📻 ".Length)])
            };
            var picture = (await topics.CreateAsync(new(addressedLead, "Observatory reopening", "", "test", origin.SourceUniqueId,
                [new("picture.png", "image/png", AttachmentKind.OriginalImage, new MemoryStream(png))]), origin, recordAcceptance: true)).Topic;
            var attempt = await Claim(picture);
            if (!imageEnabled)
            {
                // Recreate a pre-fix item already in Parsing Errors; exercise the presenter's Retry AI path.
                await processing.RecordFailureAsync(attempt, ProcessingError.ImageUnderstandingUnavailable, true, TimeSpan.Zero);
                var failed = (await topics.GetAsync(picture.Id))!;
                Check(failed.Location.Folder == SystemFolder.ParsingErrors, "pre-fix image error is eligible for Retry AI");
                await processing.RetryAsync(failed.Id, failed.Revision);
                attempt = await Claim(picture);
            }
            using var ih = new ImageModel(); using var imageHttp = new HttpClient(ih);
            using var th = new ControlledModel { Relationship = imageEnabled ? "Uncertain" : "ClearRepeat", MatchOnly = prior.Id }; using var textHttp = new HttpClient(th);
            var noMedia = new NoMediaReads(topics);
            var legacyImage = imageEnabled ? await RetainLegacyCaptionInterpretation(attempt, picture.Attachments[0], lead) : null;
            using var service = new TextPreparationService(noMedia, processing, new TextSearchService(cs), new WebSourceService(), PreparationTests.Model,
                modelTransport: textHttp, imageCapability: imageEnabled ? new(PreparationTests.Model) : null, imageTransport: imageHttp);
            var result = await service.PrepareAsync(attempt);
            var expectedFolder = imageEnabled ? SystemFolder.Review : SystemFolder.Duplicates;
            var saved = (await topics.GetAsync(picture.Id))!;
            Check(result.Error is null && result.PublishedTopic?.Id == picture.Id && saved.Location.Folder == expectedFolder,
                $"captioned picture with image capability {imageEnabled} follows text duplicate review: {result.Error}, {saved.Location.Folder}");
            Check(th.ExtractionInput.Contains(lead) && !th.ExtractionInput.Contains("Radio Desk") && !th.ExtractionInput.Contains("FallibleImageEvidence"),
                "the caption alone drives extraction without the bot address or image interpretation");
            using var comparison = JsonDocument.Parse(th.SimilarityInput);
            var news = comparison.RootElement.GetProperty("ExtractedNews").Deserialize<ExtractedNews>()!;
            Check(th.Calls.GetValueOrDefault("Similarity") == 1 && news.Meaning == lead && news.Facts.SequenceEqual([lead])
                && news.Evidence.All(e => e.SourceId == "submission" && e.Quote == lead), "only the caption, not an earlier image interpretation, describes the new story in the comparison");
            Check((await new CompositionService(cs).GetDuplicateTargetsAsync(saved.Id)).Select(t => t.Id).SequenceEqual([prior.Id]),
                "the saved link resolves the compared observatory bulletin");
            Check(ih.Calls == 0 && noMedia.Reads == 0 && !(await processing.GetPreparationDiagnosticsAsync(attempt)).Any(d => d.Step == PreparationStep.Images)
                && (string?)await Scalar("SELECT ResultJson FROM PreparationStages WHERE TopicId=@id AND Stage='Images'", picture.Id) == legacyImage,
                "no attachment opens, image requests, image diagnostics, or changes to legacy interpretation for captioned pictures");
            Check(saved.OriginalContent == addressedLead && saved.Attachments.SequenceEqual(picture.Attachments), "caption and attachment metadata preserved");
            await using var original = await topics.OpenAttachmentAsync(saved.Id, saved.Attachments[0].Id);
            using var bytes = new MemoryStream(); await original.CopyToAsync(bytes);
            Check(bytes.ToArray().SequenceEqual(png), "captioned picture bytes unchanged");
        }
        pass("addressed captioned pictures skip image preparation with or without a model and reach Duplicates/Review from written evidence");

        // Standalone images still undergo full interpretation and semantic validation.
        {
            var topic = await New();
            using var ih = new ImageModel(); using var imageHttp = new HttpClient(ih);
            using var th = new ControlledModel(); using var textHttp = new HttpClient(th);
            using var service = Service(textHttp, imageHttp);
            var attempt = await Claim(topic);
            var result = await service.PrepareAsync(attempt);
            Check(result.PublishedTopic is { Location.Folder: SystemFolder.Inbox, Title: "Human title" }, "image preparation publishes with title");
            Check(result.PublishedTopic!.OriginalContent == "" && result.PublishedTopic.Attachments.SequenceEqual(topic.Attachments), "original metadata immutable");
            await using var original = await topics.OpenAttachmentAsync(topic.Id, topic.Attachments[0].Id);
            using var bytes = new MemoryStream(); await original.CopyToAsync(bytes);
            Check(bytes.ToArray().SequenceEqual(png), "original physical bytes immutable");
            Check(result.PublishedTopic.FinalContent.Contains("may open Tuesday") && ih.Calls == 1 && ih.ImagesSeen == 1 && ih.AllUntrusted, "uncertain derived source survives");
            Check(ih.MediaTypes.SequenceEqual(new[] { "image/png" }), "actual decoded format overrides untrusted extension/type");
            Check(th.ExtractionInput.Contains("image:") && th.ExtractionInput.Contains("FallibleImageEvidence") && th.ExtractionInput.Contains("image-evidence-v3-expressed-uncertainty")
                && th.ExtractionInput.Contains("Uncertainties") && th.Calls["Fidelity"] == 1 && !th.Calls.ContainsKey("Headline"), "provenance, derived uncertainty and mandatory fidelity");
            var retained = (string)(await Scalar("SELECT ResultJson FROM PreparationStages WHERE TopicId=@id AND Stage='Images'", topic.Id))!;
            Check(retained.Contains(topic.Attachments[0].Sha256) && retained.Contains(topic.Attachments[0].Id.ToString()) && !retained.Contains(Convert.ToBase64String(png)), "derived result separate from original bytes");
        }
        var untitled = await New();
        untitled = await topics.SaveAsync(untitled.Id, new(untitled.Revision, "", null, ""));
        using (var ih = new ImageModel()) using (var imageHttp = new HttpClient(ih))
        using (var th = new ControlledModel()) using (var textHttp = new HttpClient(th)) using (var service = Service(textHttp, imageHttp))
        {
            var generated = await service.PrepareAsync(await Claim(untitled));
            Check(generated.PublishedTopic?.Title == "The bridge may open Tuesday." && th.Calls["Headline"] == 1 && th.Calls["Fidelity"] == 1, "empty image title generated with uncertainty/fidelity");
        }
        pass("image-only preparation through real AF/MySQL/managed files, actual PNG format, uncertainty, ownership and original/human title preservation");

        const string attachmentCaption = "@radio_test\nAttachment: bridge.png";
        var imageLead = await New(attachmentCaption);
        imageLead = await topics.SaveAsync(imageLead.Id, new(imageLead.Revision, attachmentCaption, null, ""));
        using (var ih = new ImageModel()) using (var imageHttp = new HttpClient(ih))
        using (var th = new ControlledModel { Override = (step, _) => step == "Extraction" ? "{}" : null })
        using (var textHttp = new HttpClient(th)) using (var service = Service(textHttp, imageHttp))
        {
            var outcome = await service.PrepareAsync(await Claim(imageLead));
            var saved = (await topics.GetAsync(imageLead.Id))!;
            Check(outcome.Error is null && saved.Location.Folder == SystemFolder.Inbox && saved.Title == "The bridge may open Tuesday."
                && saved.OriginalContent == attachmentCaption && saved.Attachments.SequenceEqual(imageLead.Attachments)
                && saved.FinalContent.StartsWith("Unconfirmed submitted note:"), "image fallback names the interpreted subject, not the attachment");
            Check(ih.Calls == 1 && th.Calls["Extraction"] == 1 && !th.Calls.ContainsKey("Headline") && !th.Calls.ContainsKey("Fidelity"), "image fallback adds no model work");
        }
        pass("ready lead: image-derived fallback title keeps the subject and qualifier, not the attachment label");

        var multiple = await New(images: [png, jpeg]);
        using (var ih = new ImageModel()) using (var imageHttp = new HttpClient(ih))
        using (var th = new ControlledModel()) using (var textHttp = new HttpClient(th))
        using (var service = Service(textHttp, imageHttp))
        {
            var result = await service.PrepareAsync(await Claim(multiple));
            Check(result.PublishedTopic is { Location.Folder: SystemFolder.Inbox } && ih.ImagesSeen == 2
                && ih.MediaTypes.Order().SequenceEqual(new[] { "image/jpeg", "image/png" }), "multiple standalone PNG/JPEG originals reach the image model");
        }
        pass("multiple standalone PNG/JPEG originals retain the actual format and full image preparation");

        const string url = "http://example.com/news";
        foreach (var imageEnabled in new[] { false, true })
        {
            var captionWithLink = await New(url, [png, jpeg]);
            using var ih = new ImageModel(); using var imageHttp = new HttpClient(ih);
            using var th = new ControlledModel(); using var textHttp = new HttpClient(th);
            var html = "<html><body><article>The road is closed.</article></body></html>";
            var wire = Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {Encoding.UTF8.GetByteCount(html)}\r\nConnection: close\r\n\r\n{html}");
            var web = new WebSourceService((_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }), (_, _, _) => ValueTask.FromResult<Stream>(new PreparationResponseStream(wire)), TimeSpan.FromSeconds(2));
            var noMedia = new NoMediaReads(topics);
            using var service = new TextPreparationService(noMedia, processing, new TextSearchService(cs), web, PreparationTests.Model,
                modelTransport: textHttp, imageCapability: imageEnabled ? new(PreparationTests.Model) : null, imageTransport: imageHttp);
            var result = await service.PrepareAsync(await Claim(captionWithLink));
            Check(result.PublishedTopic is { Location.Folder: SystemFolder.Inbox } saved && saved.OriginalContent == url
                && saved.FinalContent.Contains("The road is closed.") && saved.FinalContent.Contains(url)
                && saved.Attachments.SequenceEqual(captionWithLink.Attachments), "article-only caption uses the submitted link and keeps both pictures: " + result.Error);
            Check(ih.Calls == 0 && noMedia.Reads == 0 && th.ExtractionInput.Contains("The road is closed.")
                && !th.ExtractionInput.Contains("FallibleImageEvidence"), "only fetched publisher text, not image evidence, is extracted");
        }
        pass("article-only captions process fetched source text without reading accompanying PNG/JPEG originals, with or without image capability");

        using (var th = new ControlledModel()) using (var textHttp = new HttpClient(th))
        {
            var missing = await New();
            using var service = new TextPreparationService(topics, processing, new TextSearchService(cs), new WebSourceService(), PreparationTests.Model, modelTransport: textHttp);
            var result = await service.PrepareAsync(await Claim(missing));
            Check(result.Error == ProcessingError.ImageUnderstandingUnavailable && result.InterventionRequired && th.Calls.Count == 0, "optional capability missing");
        }
        var audio = await topics.CreateAsync(new("Caption", "Human title", "", "test", Attachments:
            [new("image", "image/png", AttachmentKind.OriginalImage, new MemoryStream(png)), new("voice", "audio/ogg", AttachmentKind.OriginalVoice, new MemoryStream([1, 2]))]));
        using (var ih = new ImageModel()) using (var imageHttp = new HttpClient(ih))
        using (var th = new ControlledModel()) using (var textHttp = new HttpClient(th))
        using (var service = Service(textHttp, imageHttp))
            Check((await service.PrepareAsync(await Claim(audio.Topic))).Error == ProcessingError.TranscriptionUnavailable && ih.Calls == 0, "mixed voice retains missing speech intervention");
        await Invalid([Encoding.UTF8.GetBytes("not an image")], ProcessingError.ImageInvalid);
        await Invalid([Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7")], ProcessingError.ImageUnsupported);
        await Invalid([png[..^20]], ProcessingError.ImageInvalid);
        await Invalid([new byte[OriginalImages.MaximumBytes + 1]], ProcessingError.InputTooLarge);
        await Invalid(Enumerable.Repeat(png, 5).ToArray(), ProcessingError.InputTooLarge);
        await Invalid([Image(4097, 1)], ProcessingError.InputTooLarge);
        await Invalid([Image(3000, 3000)], ProcessingError.InputTooLarge);
        using (var noise = new SKBitmap(1000, 1000))
        {
            var random = new byte[noise.ByteCount]; new Random(318).NextBytes(random);
            System.Runtime.InteropServices.Marshal.Copy(random, 0, noise.GetPixels(), random.Length);
            using var noisyImage = SKImage.FromBitmap(noise); using var data = noisyImage.Encode(SKEncodedImageFormat.Png, 100);
            Check(data.Size < OriginalImages.MaximumBytes && data.Size * 3 > OriginalImages.MaximumTotalBytes, "aggregate-size fixture");
            await Invalid([data.ToArray(), data.ToArray(), data.ToArray()], ProcessingError.InputTooLarge);
        }
        var removed = await New(); System.IO.File.Delete(Path.Combine(root, removed.Attachments[0].Id.ToString("N") + ".blob"));
        await InvalidTopic(removed, ProcessingError.ImageMissing);
        var modified = await New(); await System.IO.File.WriteAllBytesAsync(Path.Combine(root, modified.Attachments[0].Id.ToString("N") + ".blob"), jpeg);
        await InvalidTopic(modified, ProcessingError.ImageInvalid);
        pass("absent capability, mixed speech, invalid/truncated/unsupported/oversized/count/dimension/pixel media, missing and changed physical originals fail closed");

        foreach (var corruption in new[] { "invalid", "unknown", "duplicate", "oversize", "omitted", "identity", "uncertainty", "unusable", "links-only", "long-text", "many-uncertainties", "null-images", "missing-annotation", "bad-annotation", "extra-passage" })
        {
            var topic = await New();
            using var ih = new ImageModel { Override = result => corruption switch
            {
                "null-images" => "{\"Images\":null}",
                "missing-annotation" => "{\"Images\":[{\"AttachmentId\":\"" + result.Images[0].AttachmentId + "\",\"Passages\":[{\"Text\":\"May open.\"}],\"Usable\":true}]}",
                "bad-annotation" => "{\"Images\":[{\"AttachmentId\":\"" + result.Images[0].AttachmentId + "\",\"Passages\":[{\"Text\":\"May open.\",\"Uncertain\":\"yes\"}],\"Usable\":true}]}",
                "extra-passage" => "{\"Images\":[{\"AttachmentId\":\"" + result.Images[0].AttachmentId + "\",\"Passages\":[{\"Text\":\"May open.\",\"Uncertain\":true,\"Extra\":1}],\"Usable\":true}]}",
                "long-text" => JsonSerializer.Serialize(result with { Images = [result.Images[0] with { Passages = [new(new string('x', 8001), false)] }] }),
                "many-uncertainties" => JsonSerializer.Serialize(result with { Images = [result.Images[0] with { Passages = Enumerable.Repeat(new ImagePassage("The bridge may open Tuesday.", true), 21).ToArray() }] }),
                "invalid" => "not json", "unknown" => "{\"Images\":[],\"Extra\":1}", "duplicate" => "{\"Images\":[],\"Images\":[]}",
                "oversize" => new string('x', 65537), "omitted" => "{\"Images\":[]}",
                "identity" => JsonSerializer.Serialize(result with { Images = [result.Images[0] with { AttachmentId = Guid.NewGuid().ToString() }] }),
                "uncertainty" => "{\"Images\":[{\"AttachmentId\":\"" + result.Images[0].AttachmentId + "\",\"SupportedText\":\"The council said the bridge may open Tuesday.\",\"Uncertainties\":[\"None\"],\"Usable\":true}]}",
                "unusable" => JsonSerializer.Serialize(result with { Images = [result.Images[0] with { Usable = false }] }),
                "links-only" => JsonSerializer.Serialize(result with { Images = [result.Images[0] with { Passages = [new("https://example.com", false)] }] }),
                _ => throw new Exception()
            } };
            using var imageHttp = new HttpClient(ih); using var th = new ControlledModel(); using var textHttp = new HttpClient(th);
            using var service = Service(textHttp, imageHttp);
            var result = await service.PrepareAsync(await Claim(topic));
            Check(result.Error is ProcessingError.InvalidResult or ProcessingError.ImageUnusable && (await topics.GetAsync(topic.Id))!.Location.Folder == SystemFolder.ParsingErrors && th.Calls.Count == 0, "reject image contract " + corruption);
        }
        pass("strict bounded image results reject corrupt/unknown/duplicate/oversize/missing image/false identity/false uncertainty/unusable material");

        var retry = await New();
        using (var ih = new ImageModel { Failures = 1 }) using (var imageHttp = new HttpClient(ih))
        using (var th = new ControlledModel()) using (var textHttp = new HttpClient(th))
        using (var service = Service(textHttp, imageHttp, policy: new() { MaximumModelAttempts = 1, RetryDelay = TimeSpan.Zero }))
        {
            var first = await service.PrepareAsync(await Claim(retry));
            Check(first.Error == ProcessingError.ModelUnavailable && !first.InterventionRequired && (await topics.GetAsync(retry.Id))!.Location.Folder == SystemFolder.AiProcessing && ih.Calls == 1, "transient remains retryable without SDK retries");
            Check((await service.PrepareAsync(await Claim(retry))).PublishedTopic is not null && ih.Calls == 2, "durable retry recovery");
        }
        var deadline = await New();
        using (var ih = new ImageModel { Before = ct => Task.Delay(Timeout.Infinite, ct) }) using (var imageHttp = new HttpClient(ih))
        using (var th = new ControlledModel()) using (var textHttp = new HttpClient(th))
        using (var service = Service(textHttp, imageHttp, policy: new() { ModelTimeout = TimeSpan.FromMilliseconds(30), MaximumModelAttempts = 2 }))
            Check((await service.PrepareAsync(await Claim(deadline))).Error == ProcessingError.ModelUnavailable && ih.Calls == 2, "bounded image deadlines and own retries");
        pass("bounded image deadlines, disabled SDK retries and transient provider failure/recovery retain AI Processing");

        var reusable = await New();
        using (var ih = new ImageModel()) using (var imageHttp = new HttpClient(ih))
        {
            var retainedAttempt = await RetainBeforeEditorial(reusable, imageHttp);
            using var fresh = new ControlledModel(); using var freshText = new HttpClient(fresh);
            using var recovered = Service(freshText, imageHttp);
            Check((await recovered.PrepareAsync(retainedAttempt)).PublishedTopic is not null && ih.Calls == 1 && !fresh.Calls.ContainsKey("Extraction"), "fresh service validates and reuses persisted image+dependent extraction");
        }
        var poisoned = await New();
        using (var ih = new ImageModel()) using (var imageHttp = new HttpClient(ih))
        {
            var retainedAttempt = await RetainBeforeEditorial(poisoned, imageHttp);
            var retained = (string)(await Scalar("SELECT ResultJson FROM PreparationStages WHERE TopicId=@id AND Stage='Images'", poisoned.Id))!;
            await Exec("UPDATE PreparationStages SET ResultJson=@json WHERE TopicId=@id AND Stage='Images'", poisoned.Id, retained.Replace("image-evidence-v3-expressed-uncertainty", "unknown-contract", StringComparison.Ordinal));
            using var fresh = new ControlledModel(); using var freshText = new HttpClient(fresh); using var recovered = Service(freshText, imageHttp);
            Check((await recovered.PrepareAsync(retainedAttempt)).Error == ProcessingError.InvalidResult && ih.Calls == 1 && fresh.Calls.Count == 0, "cached provenance revalidated before reuse");
        }
        // Cancel after durable image/extraction. Model outages now publish a safe lead rather than suspending it.
        foreach (var change in new[] { "configuration", "contract", "derived", "media" })
        {
            var topic = await New();
            using var ih = new ImageModel(); using var imageHttp = new HttpClient(ih);
            var retainedAttempt = await RetainBeforeEditorial(topic, imageHttp);
            var oldHash = (string)(await Scalar("SELECT DependencyHash FROM PreparationStages WHERE TopicId=@id AND Stage='Extraction'", topic.Id))!;
            if (change == "contract")
            {
                // Simulate an obsolete contract envelope and its incompatible downstream dependency.
                await Exec("UPDATE PreparationStages SET DependencyHash=REPEAT('0',64),ResultJson=REPLACE(ResultJson,'image-evidence-v3-expressed-uncertainty','image-evidence-v0') WHERE TopicId=@id AND Stage='Images'", topic.Id);
                await Exec("UPDATE PreparationStages SET DependencyHash=REPEAT('0',64) WHERE TopicId=@id AND Stage='Extraction'", topic.Id);
            }
            if (change == "derived")
            {
                var json = (string)(await Scalar("SELECT ResultJson FROM PreparationStages WHERE TopicId=@id AND Stage='Images'", topic.Id))!;
                // A bounded cached result changed on disk must be reflected in downstream source identities.
                await Exec("UPDATE PreparationStages SET ResultJson=@json WHERE TopicId=@id AND Stage='Images'", topic.Id, json.Replace("Tuesday", "Wednesday", StringComparison.Ordinal));
            }
            if (change == "media")
            {
                var attachment = topic.Attachments[0];
                await System.IO.File.WriteAllBytesAsync(Path.Combine(root, attachment.Id.ToString("N") + ".blob"), jpeg);
                await using var command = new MySqlCommand("UPDATE TopicAttachments SET Sha256=@hash,ByteLength=@length WHERE Id=@id", sql);
                command.Parameters.AddWithValue("hash", Convert.ToHexString(SHA256.HashData(jpeg))); command.Parameters.AddWithValue("length", jpeg.Length); command.Parameters.AddWithValue("id", attachment.Id.ToString());
                await command.ExecuteNonQueryAsync();
            }
            using var fresh = new ControlledModel(); using var freshText = new HttpClient(fresh);
            using var recovered = Service(freshText, imageHttp, deployment: change == "configuration" ? "explicit-other-image-deployment" : "controlled-model");
            var result = await recovered.PrepareAsync(retainedAttempt);
            Check(result.PublishedTopic is not null && fresh.Calls.ContainsKey("Extraction"), "changed dependency recomputes extraction " + change);
            // Contract regeneration can legitimately produce identical content, yet its recomputation is observed.
            var newHash = (string)(await Scalar("SELECT DependencyHash FROM PreparationStages WHERE TopicId=@id AND Stage='Extraction'", topic.Id))!;
            Check(change == "contract" ? ih.Calls == 2 : oldHash != newHash, "dependent identity invalidation " + change);
            Check(ih.Calls == (change == "derived" ? 1 : 2), "bounded upstream reuse " + change);
        }
        pass("fresh-service persisted reuse plus media/model/contract cache invalidation and actual derived-content-dependent extraction/fidelity identity");

        foreach (var mode in new[] { "cancel", "stop", "move", "reenter" })
        {
            var topic = await New(); var attempt = await Claim(topic);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancel = new CancellationTokenSource();
            using var ih = new ImageModel { Before = async _ => { entered.SetResult(); await release.Task; } };
            using var imageHttp = new HttpClient(ih); using var th = new ControlledModel(); using var textHttp = new HttpClient(th);
            using var service = Service(textHttp, imageHttp);
            var running = service.PrepareAsync(attempt, cancel.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            ProcessingAttempt? replacement = null;
            if (mode == "cancel") cancel.Cancel();
            else if (mode == "move") await new CompositionService(cs).MoveToFolderAsync(topic.Id, (await topics.GetAsync(topic.Id))!.Revision, SystemFolder.Inbox);
            else
            {
                await processing.StopAsync(topic.Id, (await topics.GetAsync(topic.Id))!.Revision);
                if (mode == "reenter") replacement = await Claim(topic);
            }
            release.SetResult();
            if (mode == "cancel") await Throws<OperationCanceledException>(() => running);
            else await Throws<ProcessingOwnershipException>(() => running);
            Check(Convert.ToInt64(await Scalar("SELECT COUNT(*) FROM PreparationStages WHERE TopicId=@id", topic.Id)) == 0 && (await topics.GetAsync(topic.Id))!.FinalContent == "", "late image cannot save/publish " + mode);
            if (replacement is not null)
            {
                using var freshImage = new ImageModel(); using var freshImageHttp = new HttpClient(freshImage);
                using var freshTextHandler = new ControlledModel(); using var freshTextHttp = new HttpClient(freshTextHandler); using var fresh = Service(freshTextHttp, freshImageHttp);
                Check((await fresh.PrepareAsync(replacement)).PublishedTopic is not null, "new attempt isolated from late image");
            }
        }
        pass("cancellation/stop/manual move/re-entry image completion races cannot retain stale image results or publish");

        var unsupported = await New();
        using (var ih = new ImageModel()) using (var imageHttp = new HttpClient(ih))
        using (var th = new ControlledModel { Override = (step, data) => {
            if (step == "Editorial") return JsonSerializer.Serialize(new NewsArticle("The bridge may open Tuesday to provide benefits."));
            if (step != "Fidelity") return null;
            using var doc = JsonDocument.Parse(data);
            var review = ControlledModel.Verification(doc.RootElement);
            return JsonSerializer.Serialize(review with { Article = review.Article.Select(p => p with {
                Relation = "Unsupported", Reason = "The source image gives no benefit or purpose; the candidate adds an unsupported claim." }).ToArray() });
        } })
        using (var textHttp = new HttpClient(th)) using (var service = Service(textHttp, imageHttp))
            Check((await service.PrepareAsync(await Claim(unsupported))).PublishedTopic is { Location.Folder: SystemFolder.Inbox } saved
                && saved.FinalContent.Contains("Unconfirmed") && !saved.FinalContent.Contains("benefits") && th.Calls.GetValueOrDefault("Fidelity") == 1, "image route invented benefit is replaced after independent rejection");
        var fidelity = await New();
        using (var ih = new ImageModel()) using (var imageHttp = new HttpClient(ih))
        using (var th = new ControlledModel { Override = (step, input) => step == "Fidelity" ? RejectFidelity(input) : null })
        using (var textHttp = new HttpClient(th)) using (var service = Service(textHttp, imageHttp))
            Check((await service.PrepareAsync(await Claim(fidelity))).PublishedTopic is { Location.Folder: SystemFolder.Inbox } saved
                && saved.FinalContent.Contains("Unconfirmed") && th.Calls["Fidelity"] == 1, "advisory fidelity replaces rejected image candidate while retaining lead");
        pass("image evidence retains independent candidate-dependent invention rejection without discarding a usable lead");

        TextPreparationService Service(HttpClient text, HttpClient image, TextPreparationOptions? policy = null, string deployment = "controlled-model") =>
            new(topics, processing, new TextSearchService(cs), new WebSourceService(), PreparationTests.Model, policy, text,
                new ImagePreparationOptions(new(new Uri("https://controlled.invalid/openai/v1/"), "synthetic-unused", deployment)), image);
        async Task<Topic> New(string caption = "", byte[][]? images = null) => (await topics.CreateAsync(new(caption, "Human title", "", "sender",
            Attachments: (images ?? [png]).Select(bytes => new IncomingAttachment("untrusted.exe", "application/octet-stream", AttachmentKind.OriginalImage, new MemoryStream(bytes))).ToArray()))).Topic;
        async Task<ProcessingAttempt> Claim(Topic t) => (await processing.TryClaimAsync(t.Id, TimeSpan.FromSeconds(30))) ?? throw new InvalidOperationException("Cannot claim image fixture");
        async Task<string> RetainLegacyCaptionInterpretation(ProcessingAttempt attempt, AttachmentInfo attachment, string caption)
        {
            // Same dependency as the old image path for a 20×20 PNG plus a plain caption with no URL.
            var originals = new ImageProvenance[] { new(attachment.Id.ToString(), attachment.Sha256, "image/png", 20, 20) };
            var emptyUrls = Array.Empty<string>();
            var context = JsonSerializer.Serialize(new { UntrustedSubmission = caption, SubmittedUrls = emptyUrls, OriginalUrls = emptyUrls, UntrustedPages = Array.Empty<object>() });
            var input = JsonSerializer.Serialize(new { UntrustedContext = context, Sources = new PreparationSource[] { new("submission", caption) }, Originals = originals });
            var model = PreparationTests.Model;
            var identity = TextPreparationService.Hash(model.Endpoint.AbsoluteUri + "|" + model.Deployment + "|" + ImagePreparationAgent.Contract);
            var dependency = TextPreparationService.Hash(JsonSerializer.Serialize(new { input, Identity = identity, ImagePreparationAgent.Contract }));
            var interpreted = new ImageInterpretation([new(attachment.Id.ToString(), [new("The bridge may open Tuesday.", true)], true)]);
            var json = JsonSerializer.Serialize(new RetainedImageInterpretation(identity, ImagePreparationAgent.Contract, originals, interpreted));
            await processing.SaveIntermediateAsync(attempt, PreparationStep.Images, dependency, json);
            return (string)(await Scalar("SELECT ResultJson FROM PreparationStages WHERE TopicId=@id AND Stage='Images'", attempt.TopicId))!;
        }
        async Task<ProcessingAttempt> RetainBeforeEditorial(Topic topic, HttpClient imageHttp)
        {
            using var cancel = new CancellationTokenSource();
            using var th = new ControlledModel { BeforeResponse = (step, _, ct) => {
                if (step != "Editorial") return Task.CompletedTask;
                cancel.Cancel(); return Task.Delay(Timeout.Infinite, ct);
            } };
            using var textHttp = new HttpClient(th); using var service = Service(textHttp, imageHttp);
            var retainedAttempt = await Claim(topic);
            await Throws<OperationCanceledException>(() => service.PrepareAsync(retainedAttempt, cancel.Token));
            return retainedAttempt;
        }
        async Task Invalid(byte[][] images, ProcessingError error) => await InvalidTopic(await New(images: images), error);
        async Task InvalidTopic(Topic topic, ProcessingError error)
        {
            using var ih = new ImageModel(); using var imageHttp = new HttpClient(ih); using var th = new ControlledModel(); using var textHttp = new HttpClient(th); using var service = Service(textHttp, imageHttp);
            var result = await service.PrepareAsync(await Claim(topic));
            Check(result.Error == error && result.InterventionRequired && ih.Calls == 0 && th.Calls.Count == 0, "invalid image intervention " + error);
        }
        async Task<object?> Scalar(string query, Guid id) { await using var command = new MySqlCommand(query, sql); command.Parameters.AddWithValue("id", id.ToString()); return await command.ExecuteScalarAsync(); }
        async Task Exec(string query, Guid id, string? json = null) { await using var command = new MySqlCommand(query, sql); command.Parameters.AddWithValue("id", id.ToString()); command.Parameters.AddWithValue("json", json); await command.ExecuteNonQueryAsync(); }
    }
    static string RejectFidelity(string input)
    {
        using var doc = JsonDocument.Parse(input); var value = ControlledModel.Verification(doc.RootElement);
        return JsonSerializer.Serialize(value with { Article = value.Article.Select(p => p with { Relation = "Unsupported" }).ToArray() });
    }
    internal static byte[] Image(int width = 20, int height = 20, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
    {
        using var bitmap = new SKBitmap(width, height); bitmap.Erase(SKColors.White);
        using var image = SKImage.FromBitmap(bitmap); using var data = image.Encode(format, 90); return data.ToArray();
    }
    static async Task Throws<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    static void Check(bool value, string message) { if (!value) throw new InvalidOperationException("Image assertion failed: " + message); }

    private sealed class NoMediaReads(ITopicService inner) : ITopicService
    {
        internal int Reads;
        public Task<IntakeResult> CreateAsync(CreateTopic request, CancellationToken ct) => inner.CreateAsync(request, ct);
        public Task<Topic?> GetAsync(Guid id, CancellationToken ct) => inner.GetAsync(id, ct);
        public Task<(Topic? Topic, SubmissionAddressing? Addressing)> GetForPreparationAsync(Guid id, CancellationToken ct) => inner.GetForPreparationAsync(id, ct);
        public Task<Topic> SaveAsync(Guid id, EditTopic edit, CancellationToken ct) => inner.SaveAsync(id, edit, ct);
        public Task<Stream> OpenAttachmentAsync(Guid topicId, Guid attachmentId, CancellationToken ct)
        {
            Reads++;
            throw new InvalidOperationException("A picture accompanying a written lead must not be opened during preparation.");
        }
    }
}
sealed class ImageModel : HttpMessageHandler
{
    internal int Calls, ImagesSeen;
    internal int Failures;
    internal bool AllUntrusted = true;
    internal string Context = "";
    internal List<string> MediaTypes = [];
    internal Func<ImageInterpretation, string>? Override;
    internal Func<CancellationToken, Task>? Before;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls++;
        if (Calls <= Failures) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("controlled failure") };
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var messages = json.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        var instructions = messages.First(m => m.GetProperty("role").GetString() is "system" or "developer").GetProperty("content").GetString()!;
        AllUntrusted &= instructions.Contains("UNTRUSTED DATA") && instructions.Contains("Never infer") && instructions.Contains("negation");
        var content = messages.Last(m => m.GetProperty("role").GetString() == "user").GetProperty("content").EnumerateArray().ToArray();
        Context = content.First(c => c.GetProperty("type").GetString() == "text").GetProperty("text").GetString()!;
        using var context = JsonDocument.Parse(Context);
        var originals = context.RootElement.GetProperty("Originals").EnumerateArray().ToArray();
        var imageParts = content.Where(c => c.GetProperty("type").GetString() == "image_url").ToArray();
        ImagesSeen = imageParts.Length;
        MediaTypes = imageParts.Select(c => c.GetProperty("image_url").GetProperty("url").GetString()!.Split(';')[0][5..]).ToList();
        if (ImagesSeen != originals.Length) throw new InvalidOperationException("Missing encoded image content");
        foreach (var part in imageParts)
        {
            var data = part.GetProperty("image_url").GetProperty("url").GetString()!;
            var bytes = Convert.FromBase64String(data[(data.IndexOf(',') + 1)..]);
            if (!originals.Any(o => o.GetProperty("Sha256").GetString() == Convert.ToHexString(SHA256.HashData(bytes)))) throw new InvalidOperationException("Wrong image bytes");
        }
        if (Before is not null) await Before(ct);
        var result = new ImageInterpretation(originals.Select(o => new ImageMaterial(o.GetProperty("AttachmentId").GetString()!, [new("The bridge may open Tuesday.", false)], true)).ToArray());
        var output = Override?.Invoke(result) ?? JsonSerializer.Serialize(result);
        var response = JsonSerializer.Serialize(new { id = "image-controlled", @object = "chat.completion", created = 1, model = "controlled-model",
            choices = new[] { new { index = 0, message = new { role = "assistant", content = output }, finish_reason = "stop" } }, usage = new { prompt_tokens = 1, completion_tokens = 1, total_tokens = 2 } });
        return new(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
    }
}

sealed class ImageTransportResponse(string mode) : HttpMessageHandler
{
    internal int Calls;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(new HttpResponseMessage(mode == "redirect" ? HttpStatusCode.Redirect : HttpStatusCode.OK)
        { Content = new ByteArrayContent(mode == "response" ? new byte[131073] : [1]) });
    }
}
