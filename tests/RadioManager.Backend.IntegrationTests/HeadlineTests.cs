using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;

static class HeadlineTests
{
    internal static async Task Run(string cs, string root, Action<string> pass)
    {
        const string original = "The fictional town of Alderwick opened a library on Tuesday. The council said it cost 2 million dollars. Officials say it may serve 5,000 residents, but that estimate is not confirmed.";
        const string opening = "The fictional town of Alderwick opened a library on Tuesday.";
        const string cost = "The council said it cost 2 million dollars.";
        const string estimate = "Officials say it may serve 5,000 residents, but that estimate is not confirmed.";
        var topics = new TopicService(cs, new ManagedAttachmentStore(root));
        var processing = new ProcessingService(cs);
        foreach (var (title, selected) in new[] {
            ("Alderwick opens library", opening),
            ("Alderwick opens library", original),
            ("The council said it cost 2 million dollars", cost),
            ("The council said it cost $2 million", cost),
            ("According to the council, it cost $2 million", cost),
            ("Officials say it may serve 5,000 residents; estimate not confirmed", estimate) })
            await Exercise(title, selected, true);
        foreach (var title in new[] {
            "The council said it cost 2 million US dollars", "The council said it cost 2 million USD",
            "The council said it cost €2 million", "The council said it cost 3 million dollars",
            "The council said it cost 2 billion dollars", "The council said it cost 2 dollars" })
            await Exercise(title, cost, false);
        await Exercise("Alderwick closes library", opening, false, semanticDisagreement: true);
        // These are semantic judgments by the independent reviewer, not lexical rules.
        foreach (var (title, selected) in new[] {
            ("Alderwick opens library for community benefit", opening),
            ("Researchers proved it cost 2 million dollars", cost),
            ("Officials say it will serve 5,000 residents", estimate),
            ("Officials say it may serve 5,000 residents; estimate confirmed", estimate),
            ("Library construction cost 2 million dollars", cost) })
            await Exercise(title, selected, false, semanticDisagreement: true);
        await Exercise("Alderwick opens library", opening, false, semanticDisagreement: true);
        // A lexically plausible changed relationship still needs independent semantic review.
        await Exercise("Tuesday opens Alderwick library", opening, false, semanticDisagreement: true);
        // Reproduce the actual private candidate. Passing mechanical checks does not
        // approve its meaning: a separate reviewer may still reject its cost framing.
        await Exercise("Alderwick Opens New Library at $2 Million Cost", original, false, semanticDisagreement: true);
        pass("source-bound headline MySQL: equivalent currency/attribution and short paragraph-supported title pass; quantity/scale/national specificity guards and independent semantic certainty/attribution/purpose/reversal rejection retained");

        foreach (var corruption in new[] { "missing", "unknown", "duplicate", "null", "fabricated", "legacy", "wrongtype", "other-source" })
            await Exercise("Alderwick opens library", opening, false, corruption: corruption);
        await Exercise("Unconfirmed: Alderwick opens library", opening, false);
        await Exercise("Review: Alderwick opens library", opening, false);
        await Exercise("Unconfirmed lead", opening, false);
        await Exercise("Unconfirmed title", opening, false);
        await Exercise("Alderwick opens\nlibrary", opening, false);
        var sources = new[] { new PreparationSource("submission", original) };
        var table = HeadlineClaims.Create(sources);
        var chosen = table.Single(c => c.Text == opening);
        foreach (var bad in new[] { chosen with { Start = -1 }, chosen with { Length = 99999 }, chosen with { Text = "Fabricated source text" }, chosen with { SourceId = "unknown" } })
        {
            try { HeadlineClaims.Resolve(new("Alderwick opens library", [bad.ClaimId]), [bad], sources); throw new Exception("Invalid span accepted"); }
            catch (InvalidPreparationException) { }
        }
        Check(HeadlineClaims.Create(sources).SequenceEqual(table), "deterministic identities");
        var repeated = HeadlineClaims.Create([new("a", opening + "\n\n" + opening), new("b", opening)]);
        Check(repeated.Select(c => c.ClaimId).Distinct().Count() == repeated.Length, "source and position distinguish repeated prose");
        pass("headline wire rejects malformed/fabricated/cross-source selections through production parser and MySQL; deterministic exact spans validate identity, bounds and correspondence");

        var correction = (await topics.CreateAsync(new(LivePreparationSmoke.CorrectionOriginal, "Bridge opening", "", "controlled correction smoke"))).Topic;
        var attempt = (await processing.TryClaimAsync(correction.Id, TimeSpan.FromSeconds(30)))!;
        using (var handler = LivePreparationSmoke.CorrectionModel())
        using (var http = new HttpClient(handler))
        {
            var result = await PreparationTests.Service(cs, root, http).PrepareAsync(attempt);
            var persisted = (await topics.GetAsync(correction.Id))!;
            Check(result.PublishedTopic is not null && LivePreparationSmoke.HasExpectedCorrection(persisted.FinalContent.Replace("Unconfirmed lead: ", "", StringComparison.Ordinal))
                && !LivePreparationSmoke.HasExpectedCorrection(LivePreparationSmoke.CorrectionOriginal)
                && persisted.OriginalContent == LivePreparationSmoke.CorrectionOriginal && persisted.Title == "Bridge opening"
                && !handler.Calls.ContainsKey("Headline") && handler.Calls["Fidelity"] == 1, "actual correction smoke requires expected clean prose, retains original and human title");
        }
        pass("controlled correction smoke article actually fixes councel/say/open; unchanged erroneous input fails expected-wording assertion; MySQL originals and human title exact");

        const string subject = "Riverside bridge may reopen on Friday.";
        const string submitted = "/add_news@radio_test " + subject + "\n@radio_test";
        var prior = (await topics.CreateAsync(new(subject, "Earlier Riverside bridge report", subject, "fixture"))).Topic;
        var lead = (await topics.CreateAsync(new(submitted, null, "", "fixture"))).Topic;
        using (var handler = new ControlledModel { Relationship = "Uncertain", Override = (step, _) => step == "Extraction" ? "{}" : null })
        using (var http = new HttpClient(handler))
        using (var preparer = PreparationTests.Service(cs, root, http))
        {
            var outcome = await preparer.PrepareAsync((await processing.TryClaimAsync(lead.Id, TimeSpan.FromSeconds(30)))!);
            var saved = (await topics.GetAsync(lead.Id))!;
            Check(outcome.Error is null && saved.Location.Folder == SystemFolder.Review
                && handler.Calls.Count == 2 && handler.Calls["Extraction"] == 1 && handler.Calls["Similarity"] == 1
                && handler.SimilarityInput.Contains(prior.Id.ToString()), "fallback takes the ordinary similarity path to Review");
            Check(saved.Title == subject && saved.OriginalContent == submitted
                && saved.FinalContent.StartsWith("Unconfirmed submitted note:"), "Review title is just the news; the body retains its caveat");
            SourceFidelity.Summary(saved.FinalContent);
            await using var connection = new MySqlConnection(cs); await connection.OpenAsync();
            await using var tx = await connection.BeginTransactionAsync();
            var decision = await ReportHeadline.ReadAsync(connection, tx, saved.Id, default);
            Check(decision is { IncludeTitle: false } && decision.Matches(saved), "the saved fallback title has private provenance");
            try { ListenerFollowUp.Format([saved], new Dictionary<Guid, ReportHeadline> { [saved.Id] = decision! }); throw new Exception("A private fallback entered listener copy"); }
            catch (ReportTitlesNeededException ex) { Check(ex.Message == "No report generated. No public headline is recorded for story 1 (in episode order). A title shown in the console may be private or may have no record that it can be shared.", "identify the affected story without disclosing the fallback headline or the submitted excerpt"); }
        }
        pass("ready lead: Review title is the news headline alone");
        await Exercise("Alderwick opens library", opening, true, toReview: true);
        pass("ready lead: independently reviewed headline is also saved unchanged when similarity selects Review");

        const string standalone = "Водяной знак для человека";
        const string paragraph = "Исследователи описали новое применение меток в цифровых публикациях и предложили проверять их обычными средствами. Результаты эксперимента опубликованы только в сообщении авторов, без независимого подтверждения.";
        var paragraphs = new[] { paragraph, paragraph, paragraph.Replace(" их", "", StringComparison.Ordinal).Replace(" только", "", StringComparison.Ordinal) };
        var longNote = standalone + "\n\n" + string.Join("\n\n", paragraphs);
        Check(standalone.Length == 25 && string.Join(' ', paragraphs.Prepend(standalone)).Length == 651, "reported standalone and flattened sizes");
        const string videoCheck = "Если у читателя есть вопросы, он может проверить запись.";
        const string videoBackground = "В статье описаны примеры размещения меток в опубликованных материалах и способы их дальнейшего поиска в той же записи даже при повторном показе.";
        var videoParagraphs = new[] { paragraph, videoBackground, videoCheck, paragraph };
        var noteWithVideoCheck = standalone + "\n\n" + string.Join("\n\n", videoParagraphs);
        Check(string.Join(' ', videoParagraphs.Prepend(standalone)).Length == 651, "reported flattened size including the video-check condition");
        const string anotherHeading = "Оптический фильтр для камеры";
        const string guideHeading = "Печатный справочник для садоводов";
        const string guideBody = "Садовое общество опубликовало справочник о работе с растениями в местном климате.";
        const string guideAside = "Если у читателя есть вопросы о растениях, он может обратиться к редактору.";
        const string englishHeading = "A guide to winter gardens";
        const string historyHeading = "The history of public transport";
        const string order = "The order to evacuate downtown";
        const string exercise = "This was a training exercise only.";
        const string closure = "An announcement of school closures";
        const string scenario = "Teachers wrote the example for a fictional scenario.";
        const string qualifiedClaim = "According to the harbour master, the ferry may resume on Friday only if the pier passes inspection.";
        const string bridgeClaim = "The bridge reopens Friday.";
        const string inspectionContext = "For context, reopening depends on a final safety inspection.";
        var referenceNotes = string.Join(' ', Enumerable.Repeat("the harbour authority publishes local timetables and archive records for residents.", 7));
        var background = "For background, " + referenceNotes;
        var libraryNotes = string.Join(' ', Enumerable.Repeat("The county library maintains historical maps for readers.", 8));
        var busConflict = "The bus authority no longer publishes schedules for residents.\n\nFor context, the bus authority publishes local timetables for residents. " + libraryNotes;
        Check(busConflict.Length > 500, "contradictory reference-style context exceeds the title limit");
        foreach (var (submission, expected) in new (string, string?)[] {
            (noteWithVideoCheck, standalone),
            (anotherHeading + "\n\n" + string.Join("\n\n", videoParagraphs), anotherHeading),
            (guideHeading + "\n\n" + string.Join("\n\n", Enumerable.Repeat(guideBody, 7)) + "\n\n" + guideAside, guideHeading),
            (guideHeading + "\n\n" + guideBody, guideHeading),
            (englishHeading + "\n\nThe garden society published a guide explaining how to care for plants in cold weather.", englishHeading),
            (historyHeading + "\n\nThe museum has collected oral histories and photographs for its latest exhibition. " + libraryNotes, historyHeading),
            (order + "\n\n" + exercise, order + " " + exercise),
            (closure + "\n\n" + scenario + "\n\n" + background, null),
            ("A map of closed schools\n\nThe board circulated the map yesterday. This was an illustration for teachers.",
                "A map of closed schools The board circulated the map yesterday. This was an illustration for teachers."),
            ("Письменный приказ для жителей\n\nЭто было только учебное задание.\n\n" + background, null),
            ("Bridge reopens this Friday\n\nOpening remains contingent on the final inspection and council approval.\n\n" + background, null),
            (bridgeClaim + "\n\n" + inspectionContext + " " + referenceNotes, null),
            (bridgeClaim + "\n\n" + inspectionContext, bridgeClaim + " " + inspectionContext),
            (qualifiedClaim + "\n\n" + background + " The date mentioned above is from a draft timetable.", null),
            (busConflict, null),
            (busConflict.Replace("For context,", "Verification:", StringComparison.Ordinal), null),
            ("All meetings have been cancelled.\n\n" + string.Join(' ', Enumerable.Repeat("Operators meet Monday.", 24)), null),
            ("The date is still provisional.\n\nA further notice is due Monday.", "The date is still provisional. A further notice is due Monday."),
            (qualifiedClaim + "\n\n" + background, null),
            (qualifiedClaim + "\n\nFor context: " + string.Join(' ', Enumerable.Repeat("The library maintains historical maps for readers.", 12)), null),
            (qualifiedClaim + "\n\n#transport", qualifiedClaim),
            (longNote, standalone),
            (standalone + "\n" + string.Join("\n\n", paragraphs), standalone),
            ("Галерея откроется для посетителей\n\n" + string.Join("\n\n", paragraphs) + "\n\n" + videoCheck, null),
            (standalone + "\n\n" + string.Join("\n\n", paragraphs) + "\n\nЕсли проверка пройдёт, будет принят новый стандарт.", null),
            (qualifiedClaim + "\n\nOnly if the operators can return.\n\n" + background, null),
            ("Картинная галерея открывается в пятницу\n\nОпровержение: открытие отменено.\n\n" + string.Join("\n\n", paragraphs), null),
            ("Riverside bridge reopens Friday.\n\nCorrection: it has not passed inspection.", null),
            ("Riverside bridge will reopen Friday\n\nOnly if the safety inspection passes.\n\n" + string.Join("\n\n", paragraphs), null),
            ("Riverside bridge will reopen Friday\n\nThe recent photos are misleading because the bridge is not open to the public.\n\n" + string.Join("\n\n", paragraphs), null),
            ("Riverside bridge will reopen Friday,\n" + string.Join("\n\n", paragraphs), null),
            ("According to\n@harbour_master", null),
            ("Unconfirmed:\nRiverside bridge reopens Friday.", null),
            ("FYI:\r\n@radio_test\r\n#transport\r\nRep. Alvarez said the tram may not run on Tuesday. Operators meet Monday.",
                "Rep. Alvarez said the tram may not run on Tuesday."),
            ("Ternwick council said the water advisory\nwill not end this weekend. A further notice is due Monday.",
                "Ternwick council said the water advisory will not end this weekend."),
            ("Unconfirmed reports say the western runway may stay closed.", "Unconfirmed reports say the western runway may stay closed."),
            ("According to @harbour_master, the ferry may not sail. @radio_test", "According to @harbour_master, the ferry may not sail."),
            ("The borough transferred the permit to @canal_trust.", "The borough transferred the permit to @canal_trust."),
            ("Riverside bridge will reopen Friday. Only if the safety inspection passes.",
                "Riverside bridge will reopen Friday. Only if the safety inspection passes."),
            ("Ferry service will resume. Subject to approval from the harbour master. Operators meet Monday.",
                "Ferry service will resume. Subject to approval from the harbour master."),
            ("The ferry will sail Friday. Weather permitting.", "The ferry will sail Friday. Weather permitting."),
            ("The station will reopen tomorrow. A safety certificate is still required.",
                "The station will reopen tomorrow. A safety certificate is still required."),
            ("Olenport’s mayor said, “The shelter is not opening yet. Plans are still uncertain.”\n@radio_test",
                "Olenport’s mayor said, “The shelter is not opening yet. Plans are still uncertain.”"),
            ("Processing", null),
            ("AI Processing", null),
            ("Processing delays may affect ferry tickets.", "Processing delays may affect ferry tickets."),
            ("@radio_test\n#transport\nAttachment: timetable.pdf", null),
            ("The regional council announced " + new string('x', 500) + ",\nbut said the station will not reopen.", null) })
        {
            var item = (await topics.CreateAsync(new(submission, null, "", "fixture"))).Topic;
            using var handler = new ControlledModel { Override = (step, _) => step == "Extraction" ? "{}" : null };
            using var http = new HttpClient(handler);
            using var preparer = PreparationTests.Service(cs, root, http);
            var claim = (await processing.TryClaimAsync(item.Id, TimeSpan.FromSeconds(30)))!;
            var result = await preparer.PrepareAsync(claim);
            var saved = (await topics.GetAsync(item.Id))!;
            var folder = expected is null ? SystemFolder.AiProcessing : SystemFolder.Inbox;
            Check(result.Error is null && saved.Location.Folder == folder && saved.Title == expected && saved.OriginalContent == submission,
                $"fallback for '{submission}': expected {folder} with {JsonSerializer.Serialize(expected)}, got {saved.Location.Folder} with {JsonSerializer.Serialize(saved.Title)}");
            Check(handler.Calls["Extraction"] == 1 && !handler.Calls.ContainsKey("Headline") && !handler.Calls.ContainsKey("Editorial")
                && !handler.Calls.ContainsKey("Fidelity"), "fallback adds no model work");
            SourceFidelity.Summary(saved.FinalContent);
            var diagnostics = await processing.GetLatestPreparationDiagnosticsAsync(item.Id);
            var recovery = diagnostics.Single(d => d.Step == PreparationStep.TitleRecovery);
            Check(diagnostics.SequenceEqual(await processing.GetPreparationDiagnosticsAsync(claim))
                && diagnostics.Single(d => d.Step == PreparationStep.Extraction).Code == PreparationDiagnosticCode.MalformedModelOutput
                && recovery.Code == (expected is standalone or anotherHeading or guideHeading or englishHeading or historyHeading ? PreparationDiagnosticCode.RecoveredSourceHeading
                    : expected is not null ? PreparationDiagnosticCode.RecoveredSourceClaim
                    : submission is "Processing" or "AI Processing" or "@radio_test\n#transport\nAttachment: timetable.pdf"
                        ? PreparationDiagnosticCode.NoTitleEvidence : PreparationDiagnosticCode.NoSafeTitle), "distinct closed stage and recovery reason");
            if (expected == standalone)
            {
                await using var connection = new MySqlConnection(cs); await connection.OpenAsync();
                await using var tx = await connection.BeginTransactionAsync();
                var decision = await ReportHeadline.ReadAsync(connection, tx, saved.Id, default);
                Check(decision is { IncludeTitle: false } && decision.Matches(saved), "long-note recovery does not approve the title for listener copy");
            }
        }
        pass("bounded headline fallback recovers the 25-unit heading of a 651-unit Russian lead privately, keeps intact qualified claims and holds ambiguous or evidence-free notes with distinct reasons");

        // One written submission, not a heading-only fixture and a separate image-only fixture.
        const string filename = "diagram.png";
        const string label = "Attachment: " + filename;
        var image = ImagePreparationTests.Image();
        string? textOnlyInput = null, textOnlyBody = null;
        var filenameHit = (await topics.CreateAsync(new(filename, "Diagram", "Diagram", "Illustrations"))).Topic.Id;
        foreach (var (originalText, withPicture, hasCaveat) in new[] {
            (noteWithVideoCheck, false, false), (noteWithVideoCheck + "\n" + label, true, false),
            (label + "\n" + noteWithVideoCheck, true, false),
            (noteWithVideoCheck + "\nAttachment: The findings are provisional; see diagram.png", true, true) })
        {
            var item = (await topics.CreateAsync(new(originalText, null, "", "Редакция",
                Attachments: withPicture ? [new(filename, "image/png", AttachmentKind.OriginalImage, new MemoryStream(image))] : []))).Topic;
            var attemptWithText = (await processing.TryClaimAsync(item.Id, TimeSpan.FromSeconds(30)))!;
            var research = new ControlledResearch("pictures-not-sources", NewsResearchStatus.Unavailable, []);
            using var model = new ControlledModel { Override = (step, _) => step == "Extraction" ? "{}" : null };
            using var http = new HttpClient(model);
            using var preparer = new TextPreparationService(topics, processing, new TextSearchService(cs), new WebSourceService(),
                PreparationTests.Model, modelTransport: http, research: research);
            await preparer.PrepareAsync(attemptWithText);
            var saved = (await topics.GetAsync(item.Id))!;
            var recovery = (await processing.GetPreparationDiagnosticsAsync(attemptWithText)).Single(d => d.Step == PreparationStep.TitleRecovery);
            if (!withPicture) (textOnlyInput, textOnlyBody) = (model.ExtractionInput, saved.FinalContent);
            Check(saved.OriginalContent == originalText && saved.Attachments.SequenceEqual(item.Attachments), "the displayed originals are not the filtered news input");
            Check(hasCaveat ? saved.Title is null && saved.Location.Folder == SystemFolder.AiProcessing && recovery.Code == PreparationDiagnosticCode.NoSafeTitle
                : saved.Title == standalone && saved.Location.Folder == SystemFolder.Inbox && recovery.Code == PreparationDiagnosticCode.RecoveredSourceHeading,
                $"written headline with picture={withPicture}, caveat={hasCaveat}: got {saved.Location.Folder} / {saved.Title ?? "no title"} / {recovery.Code}");
            Check(research.Lead == (hasCaveat ? originalText : noteWithVideoCheck) && model.Calls.GetValueOrDefault("Extraction") == 1,
                "research sees the actual written lead, including any substantive caption");
            if (!hasCaveat) Check(model.ExtractionInput == textOnlyInput && saved.FinalContent == textOnlyBody
                && !model.SimilarityInput.Contains(filenameHit.ToString()), "identical text evidence and fallback body; a filename alone supplies no duplicate candidate");
            if (withPicture)
            {
                await using var stored = await topics.OpenAttachmentAsync(saved.Id, saved.Attachments.Single().Id);
                using var copy = new MemoryStream(); await stored.CopyToAsync(copy);
                Check(copy.ToArray().SequenceEqual(image), "the original picture remains available for display");
            }
        }
        pass("same written headline, research, extraction and fallback body with or without a picture; only the filename is omitted, never a substantive caption");

        // The same long note needn't wait if the exact headline was independently supported.
        var ferry = (await topics.CreateAsync(new(qualifiedClaim + "\n\n" + background, null, "", "fixture"))).Topic;
        using (var model = new ControlledModel { Override = (step, data) => {
            if (step == "Headline") return JsonSerializer.Serialize(ControlledModel.Headline(data, qualifiedClaim));
            if (step == "Editorial") return JsonSerializer.Serialize(new NewsArticle(qualifiedClaim));
            if (step != "Fidelity") return null;
            using var doc = JsonDocument.Parse(data);
            var review = ControlledModel.Verification(doc.RootElement);
            return JsonSerializer.Serialize(review with { Article = [review.Article[0] with { Relation = "Unsupported" }],
                Headline = [review.Headline[0] with { Evidence = [new("submission", qualifiedClaim)] }] });
        } })
        using (var http = new HttpClient(model))
        using (var preparer = PreparationTests.Service(cs, root, http))
        {
            await preparer.PrepareAsync((await processing.TryClaimAsync(ferry.Id, TimeSpan.FromSeconds(30)))!);
            var saved = (await topics.GetAsync(ferry.Id))!;
            var diagnostics = await processing.GetLatestPreparationDiagnosticsAsync(ferry.Id);
            Check(saved.Location.Folder == SystemFolder.Inbox && saved.Title == qualifiedClaim && saved.OriginalContent == ferry.OriginalContent
                && saved.FinalContent.StartsWith("Unconfirmed submitted note:") && diagnostics.Single(d => d.Step == PreparationStep.Fidelity).Code == PreparationDiagnosticCode.UnsupportedArticle
                && diagnostics.Single(d => d.Step == PreparationStep.TitleRecovery).Code == PreparationDiagnosticCode.RecoveredReviewedTitle,
                "the independent title verdict, not a background marker, admits the qualified headline");
        }
        pass("unreviewed substantive context is never cut to fit; the same long ferry note files with an independently supported headline despite article rejection");

        const string bot = "@radio_test";
        var tagged = bot + " " + noteWithVideoCheck;
        foreach (var ambiguous in new[] { false, true })
        {
            var origin = new TopicService.TelegramOrigin(123, 123, ambiguous ? 2 : 1, 123, "controlled sender") {
                Addressing = SubmissionAddressing.Capture(tagged, [new(0, bot.Length)]) with { HasAmbiguousAddress = ambiguous }
            };
            var item = (await topics.CreateAsync(new(tagged, null, "", "fixture", origin.SourceUniqueId), origin, recordAcceptance: true)).Topic;
            var claim = (await processing.TryClaimAsync(item.Id, TimeSpan.FromSeconds(30)))!;
            using var model = new ControlledModel { Override = (step, _) => step == "Extraction" ? "{}" : null };
            using var http = new HttpClient(model);
            using var preparer = PreparationTests.Service(cs, root, http);
            await preparer.PrepareAsync(claim);
            var saved = (await topics.GetAsync(item.Id))!;
            Check(saved.OriginalContent == tagged && saved.Title == (ambiguous ? null : standalone)
                && saved.Location.Folder == (ambiguous ? SystemFolder.AiProcessing : SystemFolder.Inbox)
                && (await processing.GetLatestPreparationDiagnosticsAsync(item.Id)).Single(d => d.Step == PreparationStep.TitleRecovery).Code == (ambiguous
                    ? PreparationDiagnosticCode.UnsafeSubmissionAddress : PreparationDiagnosticCode.RecoveredSourceHeading),
                "the leading receiving bot mention uses retained Telegram addressing; ambiguity never becomes a guessed headline");
        }
        pass("bound Telegram addressing recovers the standalone heading without mutating the original and reports a distinct reason for ambiguous routing");

        var detailed = (await topics.CreateAsync(new("Diagnostic envelope fixture", null, "", "fixture"))).Topic;
        var detailedAttempt = (await processing.TryClaimAsync(detailed.Id, TimeSpan.FromSeconds(30)))!;
        var stages = Enum.GetValues<PreparationStep>();
        foreach (var step in stages)
            await processing.RecordPreparationDiagnosticAsync(detailedAttempt, step,
                step == PreparationStep.TitleRecovery ? PreparationDiagnosticCode.NoSafeTitle : PreparationDiagnosticCode.Validated);
        var all = await processing.GetPreparationDiagnosticsAsync(detailedAttempt);
        Check(all.Select(d => d.Step).Order().SequenceEqual(stages) && all.SequenceEqual(await processing.GetLatestPreparationDiagnosticsAsync(detailed.Id))
            && all.Single(d => d.Step == PreparationStep.TitleRecovery).Code == PreparationDiagnosticCode.NoSafeTitle,
            "both read paths include the ninth stage with every previous stage present");
        pass("both MySQL diagnostic read paths include all nine closed stages, including TitleRecovery");

        await PreparationTests.AcquiredHeadlines(cs, root, pass);

        async Task Exercise(string title, string selection, bool accepted, bool semanticDisagreement = false, string? corruption = null, bool toReview = false)
        {
            var topic = (await topics.CreateAsync(new(original, null, "", "headline claims"))).Topic;
            var attempt = (await processing.TryClaimAsync(topic.Id, TimeSpan.FromSeconds(30)))!;
            using var handler = new ControlledModel { Relationship = toReview ? "Uncertain" : "Unrelated", Override = (step, data) => {
                using var doc = JsonDocument.Parse(data);
                if (step == "Headline")
                {
                    var claims = doc.RootElement.GetProperty("ClaimTable").Deserialize<HeadlineClaim[]>()!;
                    var claim = claims.Single(c => c.Text == selection);
                    var wire = new NewsHeadline(title, [claim.ClaimId]);
                    return corruption switch {
                        "missing" => JsonSerializer.Serialize(new { Title = title }),
                        "legacy" => "{\"Title\":\"Alderwick opens library\"}",
                        "unknown" => JsonSerializer.Serialize(wire with { ClaimIds = ["fabricated"] }),
                        "other-source" => JsonSerializer.Serialize(wire with { ClaimIds = [HeadlineClaims.Create([new("other", selection)])[0].ClaimId] }),
                        "duplicate" => JsonSerializer.Serialize(wire with { ClaimIds = [claim.ClaimId, claim.ClaimId] }),
                        "null" => JsonSerializer.Serialize(wire with { ClaimIds = null! }),
                        "wrongtype" => "{\"Title\":\"Alderwick opens library\",\"ClaimIds\":42}",
                        "fabricated" => JsonSerializer.Serialize(new { Title = title, ClaimIds = wire.ClaimIds, Quote = "invented" }),
                        _ => JsonSerializer.Serialize(wire)
                    };
                }
                if (step != "Fidelity") return null;
                var review = ControlledModel.Verification(doc.RootElement);
                // A separate reviewer chooses actual source evidence afresh; the writer's
                // selected IDs are deliberately absent from this review input.
                Check(!doc.RootElement.TryGetProperty("ClaimIds", out _), "writer evidence is not approval");
                return JsonSerializer.Serialize(review with { Headline = [new(title, [new("submission", selection)],
                    semanticDisagreement ? "Unsupported" : "Supported", semanticDisagreement
                        ? "Independent reviewer cannot establish the candidate claim from this source."
                        : "Independent controlled alignment retains the event and all qualifiers relevant to the selected complete sentence.")] });
            } };
            using var http = new HttpClient(handler);
            var result = await PreparationTests.Service(cs, root, http).PrepareAsync(attempt);
            var saved = (await topics.GetAsync(topic.Id))!;
            Check(saved.OriginalContent == original && (accepted
                ? result.PublishedTopic is not null && saved.Title == title && saved.Location.Folder == (toReview ? SystemFolder.Review : SystemFolder.Inbox) && handler.Calls["Fidelity"] == 1
                : result.Error is null && result.PublishedTopic is not null && saved.Title == opening
                    && saved.FinalContent.StartsWith("Unconfirmed submitted note:") && saved.Location.Folder == SystemFolder.Inbox), title + ": " + corruption);
            if (toReview) Check(handler.Calls["Similarity"] == 1 && saved.FinalContent.StartsWith("Unconfirmed lead:"), "ordinary similarity Review retains the article caveat");
            if (semanticDisagreement) Check(handler.Calls["Fidelity"] == 1, "independent review reached");
            if (!accepted)
            {
                await using var sql = new MySqlConnection(cs); await sql.OpenAsync();
                await using var cmd = new MySqlCommand("SELECT COUNT(*) FROM PreparationStages WHERE TopicId=@id AND Stage=@step", sql);
                cmd.Parameters.AddWithValue("@id", topic.Id.ToString());
                cmd.Parameters.AddWithValue("@step", semanticDisagreement ? "Fidelity" : "Headline");
                Check(Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 0, "invalid stage never reusable");
            }
        }
    }
    private static void Check(bool value, string message) { if (!value) throw new Exception("Headline assertion failed: " + message); }
}
