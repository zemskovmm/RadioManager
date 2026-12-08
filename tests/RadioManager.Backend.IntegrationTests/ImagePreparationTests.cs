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
        // A displayable format outside the retired PNG/JPEG-only preparation decoder.
        var gif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");
        var configuredImage = new ImagePreparationOptions(PreparationTests.Model);
        var invalidImage = new ImagePreparationOptions(new(new Uri("http://controlled.invalid/openai/v1/"), "", ""));
        const string filename = "bridge.png";
        const string writtenLater = "The city may reopen the footbridge on Friday.";
        const string unboundReceiptCount = "SELECT COUNT(*) FROM TelegramSubmissionReceipts WHERE TopicId=@id AND ReadyAttemptId IS NULL";
        const string completionCount = "SELECT COUNT(*) FROM ProcessingCompletions WHERE TopicId=@id";
        var foreign = (await topics.CreateAsync(new("Unrelated note", null, "", "test"))).Topic;

        foreach (var (original, title, imageCapability, messageId) in new (string, string?, ImagePreparationOptions?, int)[]
        {
            ("", null, null, 1),
            (filename, "Presenter's title", configuredImage, 2),
            ("/add_news@RadioDesk\n@RadioDesk\nAttachment: scene.gif", null, invalidImage, 3),
            ("/add_news\nAttachment: bridge reopening.jpg", null, null, 901),
            ("/add_news Attachment: \"old river bridge reopening.jpg\"", null, null, 902),
            ("Attachment: \"bridge.jpg\"", null, null, 903)
        })
        {
            var (file, bytes, mediaType) = messageId switch
            {
                3 => ("scene.gif", gif, "image/gif"),
                901 or 902 => ("image.jpg", jpeg, "image/jpeg"), // Telegram supplies this name, not the sender's.
                903 => ("bridge.jpg", jpeg, "image/jpeg"),
                _ => (filename, png, "image/png")
            };
            var attachment = new IncomingAttachment(file, mediaType, messageId == 3 ? AttachmentKind.Attachment : AttachmentKind.OriginalImage, new MemoryStream(bytes));
            var origin = new TopicService.TelegramOrigin(203, -315, messageId, 299, "test");
            var picture = (await topics.CreateAsync(new(original, title, "", "test", origin.SourceUniqueId,
                [attachment]), origin, recordAcceptance: true)).Topic;
            var attempt = await Claim(picture);
            ProcessingAttempt? predecessor = null;
            string? legacyCache = null;
            if (messageId == 2)
            {
                predecessor = attempt;
                legacyCache = await RetainLegacyInterpretation(attempt, picture.Attachments[0], original);
                await processing.RecordPreparationDiagnosticAsync(attempt, PreparationStep.Images, PreparationDiagnosticCode.ModelUnavailable);
                await processing.RecordFailureAsync(attempt, ProcessingError.ModelUnavailable, false, TimeSpan.FromMinutes(1));
                await using var age = new MySqlCommand("UPDATE ProcessingWork SET UpdatedAt=UTC_TIMESTAMP(6)-INTERVAL 1 DAY, RetryAt=UTC_TIMESTAMP(6)-INTERVAL 1 DAY WHERE TopicId=@id", sql);
                age.Parameters.AddWithValue("id", picture.Id.ToString());
                Check(await age.ExecuteNonQueryAsync() == 1 && (await processing.DiscoverEligibleAsync(100)).Contains(picture.Id),
                    "aged historical image retry starts out eligible");
                attempt = await Claim(picture);
            }
            var previousWork = (await processing.GetDiagnosticsAsync(picture.Id))!;
            var previousCompletions = await Count(completionCount, picture.Id);
            Check(await Count(unboundReceiptCount, picture.Id) == 1, "photo submission has an acceptance receipt before preparation");
            var noMedia = new PreparationAttachmentReads(topics);
            var research = new ControlledResearch("photo-only", NewsResearchStatus.Unavailable, []);
            using var ih = new ImageModel(); using var imageHttp = new HttpClient(ih);
            using var th = new ControlledModel(); using var textHttp = new HttpClient(th);
            using var service = new TextPreparationService(noMedia, processing, new TextSearchService(cs), new WebSourceService(), PreparationTests.Model,
                modelTransport: textHttp, imageCapability: imageCapability, imageTransport: imageHttp, research: research);
            var result = await service.PrepareAsync(attempt);
            var saved = (await topics.GetAsync(picture.Id))!;
            Check(result.Error is null && !result.InterventionRequired && result.PublishedTopic?.Id == picture.Id
                && saved.Location.Folder == SystemFolder.RawInput,
                $"picture-only submission returns the same Topic to Raw Input without intervention (case {messageId}): {result.Error}, {saved.Location.Folder}");
            Check(result.PublishedTopic is { Location.Folder: SystemFolder.RawInput, FinalContent: "" }
                && saved.Title == title && result.PublishedTopic.Title == title && saved.FinalContent == "" && saved.OriginalContent == original
                && saved.Attachments.SequenceEqual(picture.Attachments), "no invented article or title; human title, original text and attachment identity preserved");
            Check(noMedia.UnexpectedReads == 0 && ih.Calls == 0 && th.Calls.Count == 0 && research.Calls == 0,
                "holding for text makes no attachment, image, text model or research call");
            var held = (await processing.GetDiagnosticsAsync(saved.Id))!;
            Check(held.Stage.ToString() == "AwaitingText" && held is { AttemptId: null, LeaseUntilUtc: null, RetryAtUtc: null, Error: null }
                && held.AttemptNumber == previousWork.AttemptNumber && held.FailureCount == previousWork.FailureCount,
                "awaiting text is not an active lease, retry or new failure");
            Check(!(await processing.DiscoverEligibleAsync(100)).Contains(saved.Id) && await processing.TryClaimAsync(saved.Id, TimeSpan.FromSeconds(30)) is null
                && (await processing.GetDiagnosticsAsync(saved.Id)) == held && (await topics.GetAsync(saved.Id))!.Revision == saved.Revision,
                "discovery and direct claims cannot restart the held picture");
            Check(await Count(unboundReceiptCount, picture.Id) == 1 && await Count(completionCount, picture.Id) == previousCompletions,
                "no new completion or ready notification binding for a picture-only submission");
            Check(await LegacyCache(picture.Id) == legacyCache && (await processing.GetPreparationDiagnosticsAsync(attempt)).All(d => d.Step != PreparationStep.Images),
                "photo hold neither produces nor consumes a saved interpretation");
            if (predecessor is not null)
                Check((await processing.GetPreparationDiagnosticsAsync(predecessor)).Any(d => d is { Step: PreparationStep.Images, Code: PreparationDiagnosticCode.ModelUnavailable }),
                    "earlier image failure remains in its attempt history");
            await Throws<KeyNotFoundException>(() => topics.OpenAttachmentAsync(foreign.Id, saved.Attachments[0].Id));
            await CheckBytes(saved, file, bytes);

            if (original.Length != 0) continue;
            var edited = await topics.SaveAsync(saved.Id, new(saved.Revision, writtenLater, null, ""));
            Check(edited.Location.Folder == SystemFolder.RawInput && edited.OriginalContent == writtenLater
                && !(await processing.DiscoverEligibleAsync(100)).Contains(edited.Id), "editing the held Topic does not schedule preparation");
            var requested = await processing.RegenerateAsync(edited.Id, edited.Revision);
            var resumed = await service.PrepareAsync(await Claim(requested));
            var prepared = (await topics.GetAsync(saved.Id))!;
            Check(resumed.Error is null && resumed.PublishedTopic?.Id == saved.Id && prepared.Location.Folder == SystemFolder.Inbox
                && prepared.Title == writtenLater && prepared.FinalContent.Contains(writtenLater) && prepared.OriginalContent == writtenLater,
                "explicit preparation uses the new written lead and qualifies it without copying the Topic");
            Check(noMedia.UnexpectedReads == 0 && ih.Calls == 0 && th.Calls.GetValueOrDefault("Extraction") == 1 && research.Calls == 1
                && research.Lead == writtenLater, "only the added text drives preparation and research");
            Check(prepared.Attachments.SequenceEqual(picture.Attachments), "explicit preparation leaves attachment metadata untouched");
            await CheckBytes(prepared, filename, png);
        }
        pass("picture-only, filename and routing-label submissions stay editable without inference, retry or ready binding; explicit preparation uses added text on the same Topic");

        var captionMessage = 910;
        const string directCaption = "The footbridge may reopen.\nAttachment: see map.jpg";
        foreach (var (caption, declaredLabel, telegram) in new[] {
            ("#JasperFire", "", true), ("Attachment: archive.png", "", false),
            ("Attachment: see map.png", "", true),
            ("Attachment: see map.jpg", "", true),
            (directCaption, "", true),
            ("The footbridge may reopen after inspection.", "\nAttachment: \"bridge.png\"", false),
            ("The footbridge may reopen after inspection.", "\nAttachment: bridge reopening.jpg", true),
            ("Attachment: The findings are provisional; see diagram.png", "", true),
            ("Attachment: Reopening depends on the inspection in diagram.png", "", true) })
        {
            string? extraction = null;
            foreach (var withPicture in new[] { false, true })
            {
                var original = withPicture ? caption + declaredLabel : caption;
                var origin = telegram ? new TopicService.TelegramOrigin(203, -315, ++captionMessage, 299, "test") : null;
                if (origin is not null && withPicture && caption == directCaption)
                    origin = origin with { Addressing = SubmissionAddressing.Capture(original, []) with { NoPhotoFilenameAppended = true } };
                var request = new CreateTopic(original, null, "", "Field desk", origin?.SourceUniqueId,
                    withPicture ? [telegram ? Original("image.jpg", "image/jpeg", jpeg) : Original(filename, "image/png", png)] : []);
                var input = (origin is null ? await topics.CreateAsync(request) : await topics.CreateAsync(request, origin, recordAcceptance: true)).Topic;
                var research = new ControlledResearch("short caption", NewsResearchStatus.Unavailable, []);
                using var model = new ControlledModel(); using var http = new HttpClient(model);
                var originals = new PreparationAttachmentReads(topics);
                using var service = new TextPreparationService(originals, processing, new TextSearchService(cs), new WebSourceService(),
                    PreparationTests.Model, modelTransport: http, research: research);
                await service.PrepareAsync(await Claim(input));
                if (!withPicture) extraction = model.ExtractionInput;
                Check(research.Lead == caption && model.Calls.GetValueOrDefault("Extraction") == 1 && model.ExtractionInput == extraction
                    && originals.UnexpectedReads == 0, $"written caption '{caption}' reaches the same text preparation with picture={withPicture}");
            }
        }
        pass("written Telegram captions, qualifications and references to other files get the same preparation as text alone, even with a separate photo label");

        const string desk = "Kittiwake";
        const string subjectTitle = "Kittiwake spectrograph";
        const string lead = "Kittiwake spectrograph faces tentative recommissioning.";
        const string addressedLead = "Radio Desk 📻 " + lead;
        // The model sees only the top 25 hits. Give both witnesses a distinctive shared search
        // term in every scored Topic field, not a random tie with other suites' generic notes.
        var prior = (await topics.CreateAsync(new(lead, subjectTitle, "Earlier lead about Kittiwake.", desk))).Topic;
        var unrelated = (await topics.CreateAsync(new("Kittiwake is the setting of a fictional screenplay.",
            "Kittiwake screenplay", "Casting has started for the Kittiwake screenplay.", desk))).Topic;
        foreach (var imageEnabled in new[] { false, true })
        {
            var relationship = imageEnabled ? "Uncertain" : "ClearRepeat";
            var expectedFolder = imageEnabled ? SystemFolder.Review : SystemFolder.Duplicates;
            var textOnly = (await topics.CreateAsync(new(lead, subjectTitle, "", desk))).Topic;
            using var baseline = new ControlledModel { Relationship = relationship, MatchOnly = prior.Id };
            using var baselineHttp = new HttpClient(baseline);
            using var baselineService = new TextPreparationService(topics, processing, new TextSearchService(cs), new WebSourceService(), PreparationTests.Model, modelTransport: baselineHttp);
            var baselineResult = await baselineService.PrepareAsync(await Claim(textOnly));
            Check(baselineResult.Error is null && baselineResult.PublishedTopic?.Location.Folder == expectedFolder, "text-only comparison control");

            var origin = new TopicService.TelegramOrigin(203, -315, imageEnabled ? 5 : 4, 299, "test")
            {
                Addressing = SubmissionAddressing.Capture(addressedLead, [new(0, "Radio Desk 📻 ".Length)])
            };
            var picture = (await topics.CreateAsync(new(addressedLead, subjectTitle, "", desk, origin.SourceUniqueId,
                [Original(filename, "image/png", png)]), origin, recordAcceptance: true)).Topic;
            var historical = await Claim(picture);
            var legacyCache = await RetainLegacyInterpretation(historical, picture.Attachments[0], lead);
            await processing.RecordPreparationDiagnosticAsync(historical, PreparationStep.Images, PreparationDiagnosticCode.InterventionRequired);
            await processing.RecordFailureAsync(historical, ProcessingError.ImageUnderstandingUnavailable, true, TimeSpan.Zero);
            var failed = (await topics.GetAsync(picture.Id))!;
            Check(failed.Location.Folder == SystemFolder.ParsingErrors, "old captioned picture error is eligible for Retry AI");
            await processing.RetryAsync(failed.Id, failed.Revision);
            var attempt = await Claim(picture);
            using var ih = new ImageModel(); using var imageHttp = new HttpClient(ih);
            using var th = new ControlledModel { Relationship = relationship, MatchOnly = prior.Id }; using var textHttp = new HttpClient(th);
            var noMedia = new PreparationAttachmentReads(topics);
            var research = new ControlledResearch("caption", NewsResearchStatus.Unavailable, []);
            using var service = new TextPreparationService(noMedia, processing, new TextSearchService(cs), new WebSourceService(), PreparationTests.Model,
                modelTransport: textHttp, imageCapability: imageEnabled ? configuredImage : null, imageTransport: imageHttp, research: research);
            var result = await service.PrepareAsync(attempt);
            var saved = (await topics.GetAsync(picture.Id))!;
            Check(result.Error is null && result.PublishedTopic?.Id == picture.Id && saved.Location.Folder == expectedFolder
                && saved.Title == baselineResult.PublishedTopic!.Title && saved.FinalContent == baselineResult.PublishedTopic.FinalContent,
                $"captioned picture with legacy image capability {imageEnabled} follows the text-only result: {result.Error}, {saved.Location.Folder}");
            Check(th.ExtractionInput.Contains(lead) && !th.ExtractionInput.Contains("Radio Desk") && !th.ExtractionInput.Contains("FallibleImageEvidence")
                && research.Calls == 1 && research.Lead == lead, "caption alone drives research and extraction without routing address or image interpretation");
            using var comparison = JsonDocument.Parse(th.SimilarityInput);
            using var baselineComparison = JsonDocument.Parse(baseline.SimilarityInput);
            var newsJson = comparison.RootElement.GetProperty("ExtractedNews");
            var news = newsJson.Deserialize<ExtractedNews>()!;
            Check(th.Calls.GetValueOrDefault("Similarity") == 1 && news.Meaning == lead && news.Facts.SequenceEqual([lead])
                && news.Evidence.SequenceEqual([new SourceEvidence("submission", lead)])
                && JsonElement.DeepEquals(newsJson, baselineComparison.RootElement.GetProperty("ExtractedNews")),
                "new story has the same written comparison evidence with and without a picture");
            Check(comparison.RootElement.GetProperty("CurrentPersistedCandidates").EnumerateArray().Any(c => c.GetProperty("Id").GetGuid() == unrelated.Id),
                "the unrelated comparison witness reached the model");
            Check((await new CompositionService(cs).GetDuplicateTargetsAsync(saved.Id)).Select(t => t.Id).SequenceEqual([prior.Id]),
                "only the compared original is linked");
            Check(ih.Calls == 0 && noMedia.UnexpectedReads == 0 && (await processing.GetPreparationDiagnosticsAsync(attempt)).All(d =>
                    d.Step != PreparationStep.Images && d.Code != PreparationDiagnosticCode.InterventionRequired)
                && await LegacyCache(picture.Id) == legacyCache, "no attachment opens, image requests, image diagnostics, or changes to legacy interpretation");
            // Completed work may retain its previous error code for diagnostic history.
            Check((await processing.GetDiagnosticsAsync(saved.Id)) is { Stage: ProcessingStage.Completed, AttemptId: null, LeaseUntilUtc: null, RetryAtUtc: null }
                && (await processing.GetPreparationDiagnosticsAsync(historical)).Any(d => d is { Step: PreparationStep.Images, Code: PreparationDiagnosticCode.InterventionRequired }),
                "the retired error is historical, not the current caption preparation state");
            Check(saved.OriginalContent == addressedLead && saved.Attachments.SequenceEqual(picture.Attachments), "caption and attachment metadata preserved");
            await CheckBytes(saved, filename, png);
        }
        pass("real written captions retry past historical image failures and match text-only Duplicates/Review evidence without opening pictures or reusing the image cache");

        const string url = "http://example.com/news";
        foreach (var imageEnabled in new[] { false, true })
        {
            var captionWithLink = (await topics.CreateAsync(new(url, "Human title", "", "test", Attachments:
                [Original("road.png", "image/png", png), Original("road.jpg", "image/jpeg", jpeg)]))).Topic;
            using var ih = new ImageModel(); using var imageHttp = new HttpClient(ih);
            using var th = new ControlledModel(); using var textHttp = new HttpClient(th);
            var html = "<html><body><article>The road is closed.</article></body></html>";
            var wire = Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {Encoding.UTF8.GetByteCount(html)}\r\nConnection: close\r\n\r\n{html}");
            var web = new WebSourceService((_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }), (_, _, _) => ValueTask.FromResult<Stream>(new PreparationResponseStream(wire)), TimeSpan.FromSeconds(2));
            var noMedia = new PreparationAttachmentReads(topics);
            using var service = new TextPreparationService(noMedia, processing, new TextSearchService(cs), web, PreparationTests.Model,
                modelTransport: textHttp, imageCapability: imageEnabled ? configuredImage : null, imageTransport: imageHttp);
            var result = await service.PrepareAsync(await Claim(captionWithLink));
            var saved = (await topics.GetAsync(captionWithLink.Id))!;
            Check(result.Error is null && result.PublishedTopic?.Id == saved.Id && saved.Location.Folder == SystemFolder.Inbox
                && saved.Title == "Human title" && saved.OriginalContent == url && saved.FinalContent.Contains("The road is closed.") && saved.FinalContent.Contains(url)
                && saved.Attachments.SequenceEqual(captionWithLink.Attachments), "article-only caption uses the submitted link and keeps both pictures: " + result.Error);
            Check(ih.Calls == 0 && noMedia.UnexpectedReads == 0 && th.ExtractionInput.Contains("The road is closed.")
                && !th.ExtractionInput.Contains("FallibleImageEvidence"), "only fetched publisher text, not image evidence, is extracted");
            await CheckBytes(saved, "road.png", png);
            await CheckBytes(saved, "road.jpg", jpeg);
        }
        pass("article-only captions process fetched source text without reading accompanying PNG/JPEG originals, with or without legacy image capability");

        var museum = (await topics.CreateAsync(new("Museum pottery exhibit.", "Ceramics", "New pottery on display.", "Culture desk",
            Attachments: [Original("lithium.png", "image/png", png)]))).Topic;
        var mineral = (await topics.CreateAsync(new("Lithium", "Lithium", "", "Lithium"))).Topic;
        using var outage = new ControlledModel { Override = (step, _) => step == "Similarity" ? "{}" : null };
        using var outageHttp = new HttpClient(outage);
        using var preparer = new TextPreparationService(topics, processing, new TextSearchService(cs), new WebSourceService(),
            PreparationTests.Model, modelTransport: outageHttp);
        await preparer.PrepareAsync(await Claim(mineral));
        var first = (await topics.GetAsync(mineral.Id))!;
        Check(first.Location.Folder == SystemFolder.Inbox && !outage.Calls.ContainsKey("Similarity"), "without the filename label the museum is not a candidate");
        var photo = (await topics.CreateAsync(new("Attachment: lithium.png", null, "", "Photo desk",
            Attachments: [Original("lithium.png", "image/png", png)]))).Topic;
        await preparer.PrepareAsync(await Claim(photo));
        Check(await topics.GetAsync(photo.Id) is { Location.Folder: SystemFolder.RawInput, Title: null, FinalContent: "" }, "the filename-only photo is held in Raw Input");
        var withHeldPhoto = await Refile(first);
        var photoTargets = await new CompositionService(cs).GetDuplicateTargetsAsync(mineral.Id);
        Check(withHeldPhoto.Location.Folder == SystemFolder.Inbox && photoTargets.Count == 0 && !outage.Calls.ContainsKey("Similarity"),
            $"a held photo is not evidence for a later story: folder {withHeldPhoto.Location.Folder}, linked to photo {photoTargets.Any(t => t.Id == photo.Id)}");
        var sender = new TopicService.TelegramOrigin(203, -315, 940, 299, "test");
        var telegramPhoto = (await topics.CreateAsync(new("/add_news\nAttachment: lithium sample.jpg", null, "", "Photo desk", sender.SourceUniqueId,
            [Original("image.jpg", "image/jpeg", jpeg)]), sender, recordAcceptance: true)).Topic;
        await preparer.PrepareAsync(await Claim(telegramPhoto));
        Check(await topics.GetAsync(telegramPhoto.Id) is { Location.Folder: SystemFolder.RawInput, FinalContent: "" }, "a Telegram-declared filename stays on the held photo");
        await topics.SaveAsync(museum.Id, new(museum.Revision, museum.OriginalContent + "\nAttachment: lithium.png", museum.Title, museum.FinalContent));
        var second = await Refile(withHeldPhoto);
        Check(second.Location.Folder == SystemFolder.Inbox && !outage.Calls.ContainsKey("Similarity"), "a prior attachment label alone cannot trigger similarity Review");
        Check((await new CompositionService(cs).GetDuplicateTargetsAsync(second.Id)).Count == 0, "no duplicate link was filed for a filename alone");
        pass("filing stays in Inbox without duplicate links for a held photo, a Telegram-declared filename, or a filename added to a prior written story");

        async Task<Topic> Refile(Topic topic)
        {
            await processing.RegenerateAsync(topic.Id, topic.Revision);
            await preparer.PrepareAsync(await Claim(topic));
            return (await topics.GetAsync(topic.Id))!;
        }
        static IncomingAttachment Original(string file, string mediaType, byte[] bytes) => new(file, mediaType, AttachmentKind.OriginalImage, new MemoryStream(bytes));
        async Task<ProcessingAttempt> Claim(Topic t) => (await processing.TryClaimAsync(t.Id, TimeSpan.FromSeconds(30))) ?? throw new InvalidOperationException("Cannot claim image fixture");
        async Task CheckBytes(Topic saved, string file, byte[] expected)
        {
            await using var original = await topics.OpenAttachmentAsync(saved.Id, saved.Attachments.Single(a => a.FileName == file).Id);
            using var bytes = new MemoryStream(); await original.CopyToAsync(bytes);
            Check(bytes.ToArray().SequenceEqual(expected), "retained original bytes unchanged: " + file);
        }
        async Task<string> RetainLegacyInterpretation(ProcessingAttempt attempt, AttachmentInfo attachment, string caption)
        {
            // Old image-stage dependency for a 20×20 PNG without a source URL; no diagnostic or inference run is needed to seed it.
            const string contract = "image-evidence-v3-expressed-uncertainty";
            var originals = new ImageProvenance[] { new(attachment.Id.ToString(), attachment.Sha256, "image/png", 20, 20) };
            var emptyUrls = Array.Empty<string>();
            var context = JsonSerializer.Serialize(new { UntrustedSubmission = caption, SubmittedUrls = emptyUrls, OriginalUrls = emptyUrls, UntrustedPages = Array.Empty<object>() });
            var input = JsonSerializer.Serialize(new { UntrustedContext = context, Sources = new PreparationSource[] { new("submission", caption) }, Originals = originals });
            var model = PreparationTests.Model;
            var identity = TextPreparationService.Hash(model.Endpoint.AbsoluteUri + "|" + model.Deployment + "|" + contract);
            var dependency = TextPreparationService.Hash(JsonSerializer.Serialize(new { input, Identity = identity, Contract = contract }));
            var interpreted = new ImageInterpretation([new(attachment.Id.ToString(), [new("The bridge may open Tuesday.", true)], true)]);
            var json = JsonSerializer.Serialize(new RetainedImageInterpretation(identity, contract, originals, interpreted));
            await processing.SaveIntermediateAsync(attempt, PreparationStep.Images, dependency, json);
            return await LegacyCache(attempt.TopicId) ?? throw new InvalidOperationException("Missing image cache seeded by fixture");
        }
        async Task<object?> Scalar(string query, Guid id) { await using var command = new MySqlCommand(query, sql); command.Parameters.AddWithValue("id", id.ToString()); return await command.ExecuteScalarAsync(); }
        async Task<long> Count(string query, Guid id) => Convert.ToInt64(await Scalar(query, id));
        async Task<string?> LegacyCache(Guid id) => (string?)await Scalar("SELECT CONCAT(AttemptId, ':', DependencyHash, ':', ResultJson) FROM PreparationStages WHERE TopicId=@id AND Stage='Images'", id);
    }
    internal static byte[] Image(int width = 20, int height = 20, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
    {
        using var bitmap = new SKBitmap(width, height); bitmap.Erase(SKColors.White);
        using var image = SKImage.FromBitmap(bitmap); using var data = image.Encode(format, 90); return data.ToArray();
    }
    static async Task Throws<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    static void Check(bool value, string message) { if (!value) throw new InvalidOperationException("Image assertion failed: " + message); }
}

sealed class PreparationAttachmentReads(ITopicService inner, Guid? allowedAttachment = null) : ITopicService
{
    internal int AllowedReads, UnexpectedReads;
    public Task<IntakeResult> CreateAsync(CreateTopic request, CancellationToken ct) => inner.CreateAsync(request, ct);
    public Task<Topic?> GetAsync(Guid id, CancellationToken ct) => inner.GetAsync(id, ct);
    public Task<(Topic? Topic, SubmissionAddressing? Addressing)> GetForPreparationAsync(Guid id, CancellationToken ct) => inner.GetForPreparationAsync(id, ct);
    public Task<Topic> SaveAsync(Guid id, EditTopic edit, CancellationToken ct) => inner.SaveAsync(id, edit, ct);
    public Task<Stream> OpenAttachmentAsync(Guid topicId, Guid attachmentId, CancellationToken ct)
    {
        if (attachmentId == allowedAttachment)
        {
            AllowedReads++;
            return inner.OpenAttachmentAsync(topicId, attachmentId, ct);
        }
        UnexpectedReads++;
        throw new InvalidOperationException("A display-only attachment must not be opened during preparation.");
    }
}
sealed class ImageModel : HttpMessageHandler
{
    internal int Calls;
    internal Func<ImageInterpretation, string>? Override;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls++;
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var messages = json.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        var instructions = messages.First(m => m.GetProperty("role").GetString() is "system" or "developer").GetProperty("content").GetString()!;
        if (!instructions.Contains("UNTRUSTED DATA") || !instructions.Contains("Never infer") || !instructions.Contains("negation"))
            throw new InvalidOperationException("Missing untrusted image instructions");
        var content = messages.Last(m => m.GetProperty("role").GetString() == "user").GetProperty("content").EnumerateArray().ToArray();
        using var context = JsonDocument.Parse(content.First(c => c.GetProperty("type").GetString() == "text").GetProperty("text").GetString()!);
        var originals = context.RootElement.GetProperty("Originals").EnumerateArray().ToArray();
        var imageParts = content.Where(c => c.GetProperty("type").GetString() == "image_url").ToArray();
        if (imageParts.Length != originals.Length) throw new InvalidOperationException("Missing encoded image content");
        foreach (var part in imageParts)
        {
            var data = part.GetProperty("image_url").GetProperty("url").GetString()!;
            var bytes = Convert.FromBase64String(data[(data.IndexOf(',') + 1)..]);
            if (!originals.Any(o => o.GetProperty("Sha256").GetString() == Convert.ToHexString(SHA256.HashData(bytes)))) throw new InvalidOperationException("Wrong image bytes");
        }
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
