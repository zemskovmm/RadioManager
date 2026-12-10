using System.Text.Json;
using RadioManager.Storage;
using RadioManager.Backend;

static class FidelityTests
{
    internal static void SourcePassagesContract(Action<string> pass)
    {
        const string original = "The fictional town of Alderwick opened a library on Tuesday. The council said it cost 2 million dollars. Officials say it may serve 5,000 residents, but that estimate is not confirmed.";
        var libraryTable = SourcePassages.Create([new("submission", original)]);
        var libraryWire = new ExtractionWire(libraryTable[0].PassageId, [new(libraryTable[0].PassageId, false)], []);
        var libraryResult = TextPreparationService.ResolveExtraction(PreparationAgents.Parse<ExtractionWire>(JsonSerializer.Serialize(libraryWire)), libraryTable);
        TextPreparationService.ValidateExtraction(libraryResult, [], [new("submission", original)]);
        Check(libraryResult.Facts.Single() == original && libraryResult.Meaning == original
            && libraryResult.Uncertainties.Single() == original && libraryResult.Evidence.Single().Quote == original, "exact library source and uncertain estimate derived once");
        var unicodeSources = new[] {
            new PreparationSource("submission", "“Dr. García said it may open!” Café costs €2.50.\r\n\r\nLater central paragraph？"),
            new PreparationSource("https://source.example/story", "Another source: 日本語。 Attribution retained—perhaps tomorrow.") };
        var unicodeTable = SourcePassages.Create(unicodeSources);
        var unicodeWire = new ExtractionWire(unicodeTable[1].PassageId, unicodeTable.Select(p => new PassageSelection(p.PassageId, true)).ToArray(), ["https://source.example/story"]);
        var unicodeResult = TextPreparationService.ResolveExtraction(unicodeWire, unicodeTable);
        TextPreparationService.ValidateExtraction(unicodeResult, ["https://source.example/story"], unicodeSources);
        Check(unicodeResult.Meaning == "Later central paragraph？" && unicodeTable.Length == 3
            && SourcePassages.Create(unicodeSources).SequenceEqual(unicodeTable), "Unicode punctuation paragraphs multiple sources links stable identity");
        foreach (var corrupt in new[] {
            unicodeWire with { Passages = unicodeWire.Passages.Reverse().ToArray() },
            unicodeWire with { Passages = [unicodeWire.Passages[0], unicodeWire.Passages[0], unicodeWire.Passages[2]] },
            unicodeWire with { Passages = unicodeWire.Passages.Take(2).ToArray() },
            unicodeWire with { Passages = [new("submission", true), unicodeWire.Passages[1], unicodeWire.Passages[2]] },
            unicodeWire with { MeaningPassageId = "other source" } })
        {
            try { TextPreparationService.ResolveExtraction(corrupt, unicodeTable); throw new Exception("Invalid table selection accepted"); }
            catch (InvalidPreparationException) { }
        }
        try { SourcePassages.Create([new("submission", new string('x', 4001))]); throw new Exception("Oversized passage accepted"); }
        catch (InvalidPreparationException) { }
        try { SourcePassages.Create([new("submission", string.Join("\n\n", Enumerable.Repeat("Passage.", 101)))]); throw new Exception("Excess passages accepted"); }
        catch (InvalidPreparationException) { }
        pass("source passage resolver preserves exact library estimate, Unicode paragraphs, punctuation, multi-source links; rejects identity/order/coverage and bounds violations");
    }
    public static async Task Run(AzureWorkspace workspace, Action<string> pass)
    {
        const string original = "The fictional town of Alderwick opened a library on Tuesday. The council said it cost 2 million dollars. Officials say it may serve 5,000 residents, but that estimate is not confirmed.";
        var topics = new CloudTopicService(workspace);
        var processing = new CloudProcessingService(workspace);
        var badArticles = new[] {
            "The town of Alderwick has opened a new library costing $2 million. Officials estimate that the library may serve around 5,000 residents, although the exact number is not confirmed. The new facility aims to enhance community access to resources and services. The library officially opened on Tuesday.",
            "The town of Alderwick opened a new library on Tuesday with a construction cost of $2 million. Officials estimate that the facility may serve around 5,000 residents, though this figure has not been confirmed. The new library aims to provide resources and services to the local community.",
            original.Replace("cost 2", "construction cost 2"), original.Replace("2 million", "3 million"),
            original.Replace("may serve", "will serve"), original.Replace("not confirmed", "confirmed"),
            original.Replace("The council said", "Researchers proved"), original + " It will provide community services.",
            original + " The library benefits the community.", original + " The goal is community access.",
            original + " The motivation was higher tourism." };
        foreach (var article in badArticles)
            await Reject("Editorial", (_, _) => JsonSerializer.Serialize(new NewsArticle(article)), "observed or altered article");
        await Reject("Editorial", (_, _) => JsonSerializer.Serialize(new NewsArticle("The station is open on Sunday.")), "dropped contracted negation", source: "The station isn't open on Sunday.");
        foreach (var corruption in new[] { "invented", "number", "quote", "source", "omission", "meaning", "uncertainty" })
            await Reject("Extraction", (_, data) =>
            {
                using var input = JsonDocument.Parse(data);
                var news = ControlledModel.Extraction(input.RootElement);
                return JsonSerializer.Serialize(corruption switch {
                    "invented" => news with { Passages = [new("invented prose", false)] },
                    "number" => news with { Passages = [new(original.Replace("2 million", "3 million"), false)] },
                    "quote" => news with { Passages = [new("fabricated quote", false)] },
                    "source" => news with { Passages = [new("https://fabricated.invalid/", false)] },
                    "omission" => news with { Passages = [] },
                    "meaning" => news with { MeaningPassageId = "unknown" },
                    _ => news with { Passages = [new("uncertainty prose", true)] }
                });
            }, "unsupported extraction " + corruption);
        // The observed omitted-estimate representation remains invalid, even though its
        // evidence contains the full source. Legacy prose is never upgraded into selections.
        await Reject("Extraction", (_, _) => JsonSerializer.Serialize(new {
            MeaningFactIndex = 0, Facts = new[] { "The fictional town of Alderwick opened a library on Tuesday. The council said it cost 2 million dollars." },
            References = Array.Empty<string>(), Uncertainties = new[] { "The service estimate is not confirmed." },
            Evidence = new[] { new SourceEvidence("submission", original) }
        }), "observed omitted-estimate payload");
        pass("grounded Storage rejection: both observed articles, invented purpose, cost specificity, numbers, attribution, uncertainty, headline and fabricated/mismatched evidence");

        foreach (var (source, clean) in new[] {
            ("Teh council have oppenned a libary. Officals say it may serve 5,000 residents, but that estimate is not confirmed.", "The council has opened a library. Officials say it may serve 5,000 residents, but that estimate is not confirmed."),
            ("The goverment has announced a seperate accomodation programme.", "The government has announced a separate accommodation programme."),
            ("It is located town centre.", "It is located in the town centre."),
            ("The new centre is is open to visitors.", "The new centre is open to visitors."),
            ("The council made approval of the plan.", "The council approved the plan."),
            ("According to officials, it may located town centre, but that location is not confirmed.", "According to officials, it may be located in the town centre, but that location is not confirmed."),
            (original, original),
            ("The council said the library aims to provide resources and services to the local community.", "The council said the library aims to provide resources and services to the local community.") })
        {
            var summary = ControlledModel.CompactAll(clean);
            using var voice = await VoiceStoryFixture.CreateAsync(workspace, source, null, "fidelity-positive");
            using var handler = new ControlledModel { Override = (step, data) => step == "Headline" ? JsonSerializer.Serialize(ControlledModel.Headline(data, clean)) : step == "Editorial" ? JsonSerializer.Serialize(new NewsArticle(summary)) : null };
            var (outcome, saved) = await voice.PrepareAsync(handler);
            Check(outcome.PublishedTopic?.Id == voice.Id && saved.Location.Folder == SystemFolder.Inbox && saved.Title == clean
                && saved.FinalContent == "Unconfirmed lead: " + summary && handler.Calls.GetValueOrDefault("Fidelity") == 1, "positive concise copy-edit retains lead uncertainty");
        }
        pass("grounded Storage successes: ordinary spelling, grammar insertion/removal, natural wording, clean article, supported purpose and uncertainty");

        const string longSource = "Alderwick opened a new library on Tuesday following three years of renovation work at the former town hall.";
        const string shortTitle = "Alderwick opens library";
        foreach (var legacyVerdict in new[] { false, true })
        {
            var item = (await topics.CreateAsync(new(longSource, null, "", "fidelity-short"))).Topic;
            var attempt = (await processing.TryClaimAsync(item.Id, TimeSpan.FromSeconds(30)))!;
            var titleOnly = false;
            using var handler = new ControlledModel { Override = (step, data) => {
                if (step == "Headline") return JsonSerializer.Serialize(ControlledModel.Headline(data, shortTitle));
                if (step != "Fidelity") return null;
                using var doc = JsonDocument.Parse(data);
                var input = doc.RootElement;
                titleOnly = !input.TryGetProperty("Article", out _) && !input.TryGetProperty("Sources", out _)
                    && input.GetProperty("GeneratedTitle").GetString() == shortTitle
                    && input.GetProperty("HeadlineClaimTable").Deserialize<HeadlineClaim[]>()!.Any(c => c.SourceId == "submission" && c.Text == longSource);
                if (!legacyVerdict) return null;
                // Both candidates would have support under the derived contract. It is not a title-only verdict.
                SourceEvidence[] evidence = [new("submission", longSource)];
                return JsonSerializer.Serialize(new FidelityReview([new(longSource, evidence, "Equivalent", "The statement matches the source verbatim.")],
                    [new(shortTitle, evidence, "Supported", "The opening in the headline is the event named in the source.")]));
            } };
            using var http = new HttpClient(handler); using var service = PreparationTests.Service(workspace, http);
            var outcome = await service.PrepareAsync(attempt);
            var saved = (await topics.GetAsync(item.Id))!;
            Check(outcome.PublishedTopic?.Id == item.Id && saved.Title == (legacyVerdict ? longSource : shortTitle)
                && saved.OriginalContent == longSource && saved.FinalContent == longSource && titleOnly
                && !handler.Calls.ContainsKey("Editorial") && handler.Calls.GetValueOrDefault("Fidelity") == 1,
                "the written body is never submitted for editorial review; only an independently reviewed candidate can replace its source title");
            Check((await processing.GetLatestPreparationDiagnosticsAsync(item.Id)).Single(d => d.Step == PreparationStep.Fidelity).Code
                == (legacyVerdict ? PreparationDiagnosticCode.MalformedModelOutput : PreparationDiagnosticCode.Validated), "distinct written-title verdicts");
        }
        pass("written prose survives a supported short headline or a rejected legacy aggregate verdict; independent review receives only title evidence");

        const string correction = "Correction: the council says Alderwick's announced library opening has not been confirmed.";
        const string qualifiedTitle = "Council says Alderwick's library opening is unconfirmed";
        foreach (var verdict in new[] { "supported", "pending", "unsupported", "other-title", "invalid-evidence", "malformed", "editorial-malformed" })
        {
            // The very same correction has no safe automatic title when its independent verdict fails.
            var disputed = verdict is "supported" or "pending";
            var candidate = disputed ? qualifiedTitle : shortTitle;
            using var voice = await VoiceStoryFixture.CreateAsync(workspace, disputed ? correction : longSource, null, "fidelity-split");
            using var handler = new ControlledModel { Override = (step, data) => {
                if (step == "Headline") return JsonSerializer.Serialize(ControlledModel.Headline(data, candidate));
                if (verdict == "editorial-malformed" && step == "Editorial") return "{}";
                if (step != "Fidelity") return null;
                if (verdict == "malformed") return "{}";
                using var doc = JsonDocument.Parse(data);
                var review = ControlledModel.Verification(doc.RootElement);
                return JsonSerializer.Serialize(review with {
                    Article = [review.Article[0] with { Relation = "Unsupported", Reason = "The controlled reviewer has rejected the aggregate summary." }],
                    Headline = [verdict switch {
                        "unsupported" or "pending" => review.Headline[0] with { Relation = "Unsupported" },
                        "other-title" => review.Headline[0] with { Text = "Council rejects library plan" },
                        "invalid-evidence" => review.Headline[0] with { Evidence = [new("made-up", longSource)] },
                        _ => review.Headline[0]
                    }]
                });
            } };
            var (outcome, saved) = await voice.PrepareAsync(handler);
            Check(outcome.Error is null && saved.Location.Folder == (verdict == "pending" ? SystemFolder.AiProcessing : SystemFolder.Inbox)
                && saved.Title == (verdict switch { "supported" => candidate, "pending" => null, _ => longSource })
                && saved.FinalContent.StartsWith("Unconfirmed submitted note:") && handler.Calls.GetValueOrDefault("Editorial") == 1
                && handler.Calls.GetValueOrDefault("Fidelity") == (verdict == "editorial-malformed" ? 0 : 1),
                "aggregate rejection retains only an independently supported exact title: " + verdict);
            if (disputed) Check(saved.FinalContent.Contains("has not been confirmed"), "both the filed and held correction retain their qualification");
            var diagnostics = await processing.GetLatestPreparationDiagnosticsAsync(voice.Id);
            Check(diagnostics.Single(d => d.Step == PreparationStep.Headline).Code == PreparationDiagnosticCode.Validated
                && diagnostics.Single(d => d.Step == (verdict == "editorial-malformed" ? PreparationStep.Editorial : PreparationStep.Fidelity)).Code == (verdict switch {
                    "supported" => PreparationDiagnosticCode.UnsupportedArticle,
                    "unsupported" or "pending" => PreparationDiagnosticCode.UnsupportedTitle,
                    "malformed" or "editorial-malformed" => PreparationDiagnosticCode.MalformedModelOutput,
                    _ => PreparationDiagnosticCode.EvidenceMismatch
                }) && diagnostics.Single(d => d.Step == PreparationStep.TitleRecovery).Code == (verdict switch {
                    "supported" => PreparationDiagnosticCode.RecoveredReviewedTitle, "pending" => PreparationDiagnosticCode.NoSafeTitle,
                    _ => PreparationDiagnosticCode.RecoveredSourceClaim }), "closed fidelity and recovery reasons: " + verdict);
            if (verdict == "pending") Check((await processing.GetDiagnosticsAsync(voice.Id)) is { Stage: ProcessingStage.NeedsTitle, Error: null }
                && await processing.TryClaimAsync(voice.Id, TimeSpan.FromSeconds(30)) is null, "a held correction awaits a title, not an unattended retry");
            Check(!diagnostics.Any(d => d.Description.Contains("controlled reviewer", StringComparison.OrdinalIgnoreCase)),
                "display descriptions never include the reviewer reason");
            Check(!(await workspace.ReadAsync()).Keys("report-headline:").Any(), "fidelity recovery does not classify titles: " + verdict);
        }
        pass("a rejected derived summary retains an independently supported title; the same correction without such support keeps its prepared material pending a title");

        foreach (var corruption in new[] { "unsupported", "uncertain", "quote", "source", "coverage", "output", "bare" })
            await Reject("Fidelity", (_, data) =>
            {
                using var doc = JsonDocument.Parse(data);
                var review = ControlledModel.Verification(doc.RootElement);
                var passage = review.Article[0];
                return JsonSerializer.Serialize(review with { Article = corruption switch {
                    "unsupported" => [passage with { Relation = "Unsupported", Reason = "The candidate adds a purpose not present in the source." }],
                    "uncertain" => [passage with { Relation = "Uncertain", Reason = "Cannot establish that this wording preserves the original meaning." }],
                    "quote" => [passage with { Evidence = [passage.Evidence.Single() with { Quote = original + " Invented evidence." }] }],
                    "source" => [passage with { Evidence = [passage.Evidence.Single() with { SourceId = "invented-source" }] }],
                    "coverage" => [passage with { Evidence = [] }],
                    "output" => [passage with { Text = "A different article." }],
                    _ => [passage with { Reason = "Approved" }]
                } });
            }, "independent fidelity " + corruption);
        pass("grounded Storage semantic disagreement, uncertain support, fabricated verification evidence, missing coverage and bare approval all fail closed");

        // Same protected words/numbers, opposite event: only the independent semantic
        // responsibility can reject this, not the lexical invariant checks.
        using var reversed = await VoiceStoryFixture.CreateAsync(workspace, original, "Human event title", "fidelity-event");
        using (var handler = new ControlledModel { Override = (step, data) => {
            if (step == "Editorial") return JsonSerializer.Serialize(new NewsArticle(ControlledModel.CompactAll(original.Replace("opened", "closed"))));
            if (step != "Fidelity") return null;
            using var doc = JsonDocument.Parse(data);
            var review = ControlledModel.Verification(doc.RootElement);
            return JsonSerializer.Serialize(review with { Article = [review.Article[0] with { Relation = "Unsupported", Reason = "The source says the library opened; the candidate says it closed, reversing the event." }] });
        } })
        {
            var (outcome, saved) = await reversed.PrepareAsync(handler);
            Check(handler.Calls["Fidelity"] == 1 && outcome.Error is null && saved.FinalContent.StartsWith("Unconfirmed submitted note:")
                && saved.FinalContent.Contains("opened") && !saved.FinalContent.Contains("closed") && saved.Title == "Human event title", "semantic event reversal replaces candidate after invariant checks pass");
        }
        pass("independent semantic evidence rejects event reversal despite identical protected tokens and numbers");

        // Reconstruct the previous release's actual dependency identity and ungrounded cached payloads.
        foreach (var previousContract in new[] { "contracts-v1", "grounded-copyedit-v2", "evidence-reviewed-edit-v3", "evidence-reviewed-edit-v4-fact-index", "evidence-reviewed-edit-v5-source-passages", "evidence-reviewed-edit-v6-headline-claims", "evidence-reviewed-edit-v7-expressed-uncertainty", "evidence-reviewed-edit-v8-claim-relative-headline" })
        {
            var legacy = (await topics.CreateAsync(new("Legacy cache migration test.", null, "", ""))).Topic;
            var legacyAttempt = (await processing.TryClaimAsync(legacy.Id, TimeSpan.FromSeconds(30)))!;
            var oldData = previousContract == "contracts-v1"
                ? JsonSerializer.Serialize(new { UntrustedSubmission = legacy.OriginalContent, OriginalUrls = Array.Empty<string>(), UntrustedPages = Array.Empty<object>() })
                : JsonSerializer.Serialize(new { UntrustedSubmission = legacy.OriginalContent, OriginalUrls = Array.Empty<string>(), UntrustedPages = Array.Empty<object>(), Sources = new[] { new PreparationSource("submission", legacy.OriginalContent) } });
            var oldModel = TextPreparationService.Hash(PreparationTests.Model.Endpoint.AbsoluteUri + "|" + PreparationTests.Model.Deployment + "|" + previousContract);
            var oldSource = TextPreparationService.Hash(JsonSerializer.Serialize(new { SourceData = oldData, legacy.Title, legacy.Source, Attachments = legacy.Attachments, Identity = oldModel }));
            var oldFacts = JsonSerializer.Serialize(new { Meaning = "Unsupported old fact", Facts = new[] { "Unsupported old fact" }, References = Array.Empty<string>(), Uncertainties = Array.Empty<string>() });
            var oldHeadlineInput = oldFacts;
            if (previousContract == "evidence-reviewed-edit-v5-source-passages")
            {
                // Reproduce the actual v5 wire and headline dependency, not merely a legacy malformed body.
                var oldTable = SourcePassages.Create([new("submission", legacy.OriginalContent)]);
                var oldWire = new ExtractionWire(oldTable[0].PassageId, [new(oldTable[0].PassageId, false)], []);
                oldFacts = JsonSerializer.Serialize(oldWire);
                oldHeadlineInput = JsonSerializer.Serialize(TextPreparationService.ResolveExtraction(oldWire, oldTable));
            }
            await processing.SaveIntermediateAsync(legacyAttempt, PreparationStep.Extraction, oldSource, oldFacts);
            await processing.SaveIntermediateAsync(legacyAttempt, PreparationStep.Headline, TextPreparationService.Hash(oldSource + oldHeadlineInput), JsonSerializer.Serialize(new { Title = "Unsupported old headline" }));
            using (var handler = new ControlledModel())
            using (var http = new HttpClient(handler))
            {
                var result = await PreparationTests.Service(workspace, http).PrepareAsync(legacyAttempt);
                var saved = (await topics.GetAsync(legacy.Id))!;
                Check(result.PublishedTopic?.Id == legacy.Id && saved.Title == legacy.OriginalContent && saved.OriginalContent == legacy.OriginalContent
                    && saved.FinalContent == legacy.OriginalContent && handler.Calls.GetValueOrDefault("Extraction") == 1 && handler.Calls.GetValueOrDefault("Headline") == 1
                    && handler.Calls.GetValueOrDefault("Fidelity") == 1 && !handler.Calls.ContainsKey("Editorial"), "old validated contracts cannot bypass current written-title review");
            }
        }
        pass("grounded contract upgrade invalidates actual previous model/source dependency identities and cached unsupported results");

        async Task Reject(string badStep, Func<string, string, string> response, string label, string? title = "Human title", string source = original)
        {
            using var handler = new ControlledModel { Override = (step, data) => {
                if (step == badStep)
                {
                    var raw = response(step, data);
                    // Preserve the semantic mutation while meeting the new short-summary shape.
                    return badStep == "Editorial" ? JsonSerializer.Serialize(new NewsArticle(ControlledModel.CompactAll(PreparationAgents.Parse<NewsArticle>(raw).Markdown))) : raw;
                }
                if (badStep != "Editorial" || step != "Fidelity") return null;
                using var doc = JsonDocument.Parse(data);
                var review = ControlledModel.Verification(doc.RootElement);
                return JsonSerializer.Serialize(review with { Article = [review.Article[0] with {
                    Relation = "Unsupported", Reason = "Independent controlled reviewer rejects changed meaning, attribution, uncertainty or unsupported additions." }] });
            } };
            TextPreparationOutcome outcome; Topic saved; ProcessingAttempt attempt;
            if (badStep == "Extraction")
            {
                var item = (await topics.CreateAsync(new(source, title, "", "fidelity-negative"))).Topic;
                attempt = (await processing.TryClaimAsync(item.Id, TimeSpan.FromSeconds(30)))!;
                using var http = new HttpClient(handler); using var service = PreparationTests.Service(workspace, http);
                outcome = await service.PrepareAsync(attempt);
                saved = (await topics.GetAsync(item.Id))!;
                Check(saved.FinalContent == source && saved.OriginalContent == source && handler.Calls.GetValueOrDefault("Extraction") == 1
                    && !handler.Calls.ContainsKey("Editorial") && !handler.Calls.ContainsKey("Fidelity"), "a failed extraction cannot replace the written body: " + label);
            }
            else
            {
                using var voice = await VoiceStoryFixture.CreateAsync(workspace, source, title, "fidelity-negative");
                attempt = voice.Attempt;
                (outcome, saved) = await voice.PrepareAsync(handler);
                Check(saved.FinalContent.StartsWith("Unconfirmed submitted note:") && handler.Calls.GetValueOrDefault("Editorial") == 1,
                    "rejected derived candidate is replaced by a safe fallback: " + label);
                SourceFidelity.Summary(saved.FinalContent);
            }
            Check(outcome.Error is null && outcome.PublishedTopic?.Id == attempt.TopicId && saved.Id == attempt.TopicId
                && saved.Title == title && saved.Location.Folder == SystemFolder.Inbox, label);
            var head = await workspace.ReadAsync();
            if (head.Keys($"preparation-stage:{attempt.TopicId:D}:{badStep}").Any())
            {
                Check(badStep is "Headline" or "Editorial", "invalid extraction/review cannot become reusable");
                Check(!head.Keys($"preparation-stage:{attempt.TopicId:D}:Fidelity").Any(), "rejected candidates have no fidelity approval");
            }
            var diagnostics = await processing.GetPreparationDiagnosticsAsync(attempt);
            var diagnostic = diagnostics.Single(d => d.Step == Enum.Parse<PreparationStep>(badStep)
                ? badStep != "Editorial" || d.Code != PreparationDiagnosticCode.Validated
                : badStep == "Editorial" && d.Step == PreparationStep.Fidelity);
            Check(diagnostic.Code == (badStep switch {
                "Extraction" => label == "observed omitted-estimate payload" ? PreparationDiagnosticCode.MalformedModelOutput : PreparationDiagnosticCode.EvidenceMismatch,
                "Fidelity" => label.EndsWith(" unsupported", StringComparison.Ordinal) || label.EndsWith(" uncertain", StringComparison.Ordinal)
                    ? PreparationDiagnosticCode.UnsupportedArticle : label.EndsWith(" bare", StringComparison.Ordinal)
                    ? PreparationDiagnosticCode.MalformedModelOutput : PreparationDiagnosticCode.EvidenceMismatch,
                _ => PreparationDiagnosticCode.UnsupportedArticle
            }), "closed failure diagnostic: " + label);
        }
    }
    static void Check(bool condition, string label) { if (!condition) throw new Exception("Fidelity assertion failed: " + label); }
}
