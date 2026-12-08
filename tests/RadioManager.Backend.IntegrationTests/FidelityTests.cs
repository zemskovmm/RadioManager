using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;

static class FidelityTests
{
    public static async Task Run(string cs, string root, Action<string> pass)
    {
        await HeadlineTests.Run(cs, root, pass);
        await ArticleTests.Run(cs, root, pass);
        const string original = "The fictional town of Alderwick opened a library on Tuesday. The council said it cost 2 million dollars. Officials say it may serve 5,000 residents, but that estimate is not confirmed.";
        var topics = new TopicService(cs, new ManagedAttachmentStore(root));
        var processing = new ProcessingService(cs);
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
        var libraryTable = SourcePassages.Create([new("submission", ExtractionDiagnostic.Original)]);
        var libraryWire = new ExtractionWire(libraryTable[0].PassageId, [new(libraryTable[0].PassageId, false)], []);
        var libraryResult = TextPreparationService.ResolveExtraction(PreparationAgents.Parse<ExtractionWire>(JsonSerializer.Serialize(libraryWire)), libraryTable);
        TextPreparationService.ValidateExtraction(libraryResult, [], [new("submission", ExtractionDiagnostic.Original)]);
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
        pass("grounded MySQL rejection: both observed articles, invented purpose, cost specificity, numbers, attribution, uncertainty, headline and fabricated/mismatched evidence");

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
            var item = (await topics.CreateAsync(new(source, null, "", "fidelity-positive"))).Topic;
            var attempt = (await processing.TryClaimAsync(item.Id, TimeSpan.FromSeconds(30)))!;
            using var handler = new ControlledModel { Override = (step, data) => step == "Headline" ? JsonSerializer.Serialize(ControlledModel.Headline(data, clean)) : step == "Editorial" ? JsonSerializer.Serialize(new NewsArticle(summary)) : null };
            using var http = new HttpClient(handler);
            var outcome = await PreparationTests.Service(cs, root, http).PrepareAsync(attempt);
            Check(outcome.PublishedTopic is { Location.Folder: SystemFolder.Inbox } && outcome.PublishedTopic.FinalContent == "Unconfirmed lead: " + summary && outcome.PublishedTopic.OriginalContent == source, "positive concise copy-edit retains lead uncertainty");
        }
        pass("grounded MySQL successes: ordinary spelling, grammar insertion/removal, natural wording, clean article, supported purpose and uncertainty");

        const string longSource = "Alderwick opened a new library on Tuesday following three years of renovation work at the former town hall.";
        const string shortTitle = "Alderwick opens library";
        var shortItem = (await topics.CreateAsync(new(longSource, null, "", "fidelity-short"))).Topic;
        var shortAttempt = (await processing.TryClaimAsync(shortItem.Id, TimeSpan.FromSeconds(30)))!;
        using (var handler = new ControlledModel { Override = (step, data) => step == "Headline" ? JsonSerializer.Serialize(ControlledModel.Headline(data, shortTitle)) : null })
        using (var http = new HttpClient(handler))
        {
            var outcome = await PreparationTests.Service(cs, root, http).PrepareAsync(shortAttempt);
            Check(outcome.PublishedTopic?.Title == shortTitle && outcome.PublishedTopic.FinalContent == "Unconfirmed lead: " + longSource && handler.Calls["Fidelity"] == 1, "short entailed headline independently reviewed against longer unconfirmed lead");
        }
        pass("grounded MySQL short headline from longer certain statement without whole-fact token equality");

        foreach (var verdict in new[] { "supported", "unsupported", "other-title", "invalid-evidence", "malformed", "editorial-malformed" })
        {
            var item = (await topics.CreateAsync(new(longSource, null, "", "fidelity-split"))).Topic;
            var attempt = (await processing.TryClaimAsync(item.Id, TimeSpan.FromSeconds(30)))!;
            using var handler = new ControlledModel { Override = (step, data) => {
                if (step == "Headline") return JsonSerializer.Serialize(ControlledModel.Headline(data, shortTitle));
                if (verdict == "editorial-malformed" && step == "Editorial") return "{}";
                if (step != "Fidelity") return null;
                if (verdict == "malformed") return "{}";
                using var doc = JsonDocument.Parse(data);
                var review = ControlledModel.Verification(doc.RootElement);
                return JsonSerializer.Serialize(review with {
                    Article = [review.Article[0] with { Relation = "Unsupported", Reason = "The controlled reviewer has rejected the aggregate summary." }],
                    Headline = [verdict switch {
                        "unsupported" => review.Headline[0] with { Relation = "Unsupported" },
                        "other-title" => review.Headline[0] with { Text = "Council rejects library plan" },
                        "invalid-evidence" => review.Headline[0] with { Evidence = [new("made-up", longSource)] },
                        _ => review.Headline[0]
                    }]
                });
            } };
            using var http = new HttpClient(handler);
            var outcome = await PreparationTests.Service(cs, root, http).PrepareAsync(attempt);
            var saved = (await topics.GetAsync(item.Id))!;
            Check(outcome.Error is null && saved.Location.Folder == SystemFolder.Inbox && saved.OriginalContent == longSource
                && saved.Title == (verdict == "supported" ? shortTitle : longSource)
                && saved.FinalContent.StartsWith("Unconfirmed submitted note:") && handler.Calls.GetValueOrDefault("Fidelity") == (verdict == "editorial-malformed" ? 0 : 1),
                "aggregate rejection retains only an independently supported exact title: " + verdict);
            var diagnostics = await processing.GetLatestPreparationDiagnosticsAsync(item.Id);
            Check(diagnostics.Single(d => d.Step == PreparationStep.Headline).Code == PreparationDiagnosticCode.Validated
                && diagnostics.Single(d => d.Step == (verdict == "editorial-malformed" ? PreparationStep.Editorial : PreparationStep.Fidelity)).Code == (verdict switch {
                    "supported" => PreparationDiagnosticCode.UnsupportedArticle,
                    "unsupported" => PreparationDiagnosticCode.UnsupportedTitle,
                    "malformed" or "editorial-malformed" => PreparationDiagnosticCode.MalformedModelOutput,
                    _ => PreparationDiagnosticCode.EvidenceMismatch
                }) && diagnostics.Single(d => d.Step == PreparationStep.TitleRecovery).Code == (verdict == "supported"
                    ? PreparationDiagnosticCode.RecoveredReviewedTitle : PreparationDiagnosticCode.RecoveredSourceClaim), "closed fidelity and recovery reasons: " + verdict);
            Check(!diagnostics.Any(d => d.Description.Contains("controlled reviewer", StringComparison.OrdinalIgnoreCase)),
                "display descriptions never include the reviewer reason");
            await using var connection = new MySqlConnection(cs); await connection.OpenAsync();
            await using var tx = await connection.BeginTransactionAsync();
            var titleDecision = await ReportHeadline.ReadAsync(connection, tx, saved.Id, default);
            Check(titleDecision is { IncludeTitle: false } && titleDecision.Matches(saved), "the private title stays excluded from listener copy: " + verdict);
        }
        pass("aggregate summary rejection preserves an independently supported title only with exact candidate and source evidence");

        foreach (var corruption in new[] { "unsupported", "uncertain", "quote", "source", "coverage", "output", "bare" })
            await Reject("Fidelity", (_, data) =>
            {
                using var doc = JsonDocument.Parse(data);
                var review = ControlledModel.Verification(doc.RootElement);
                var passage = review.Article[0];
                return JsonSerializer.Serialize(review with { Article = corruption switch {
                    "unsupported" => [passage with { Relation = "Unsupported", Reason = "The candidate adds a purpose not present in the source." }],
                    "uncertain" => [passage with { Relation = "Uncertain", Reason = "Cannot establish that this wording preserves the original meaning." }],
                    "quote" => [passage with { Evidence = [new("submission", original + " Invented evidence.")] }],
                    "source" => [passage with { Evidence = [new("invented-source", original)] }],
                    "coverage" => [passage with { Evidence = [] }],
                    "output" => [passage with { Text = "A different article." }],
                    _ => [passage with { Reason = "Approved" }]
                } });
            }, "independent fidelity " + corruption);
        pass("grounded MySQL semantic disagreement, uncertain support, fabricated verification evidence, missing coverage and bare approval all fail closed");

        // Same protected words/numbers, opposite event: only the independent semantic
        // responsibility can reject this, not the lexical invariant checks.
        var reversed = (await topics.CreateAsync(new(original, "Human event title", "", "fidelity-event"))).Topic;
        var reversedAttempt = (await processing.TryClaimAsync(reversed.Id, TimeSpan.FromSeconds(30)))!;
        using (var handler = new ControlledModel { Override = (step, data) => {
            if (step == "Editorial") return JsonSerializer.Serialize(new NewsArticle(ControlledModel.CompactAll(original.Replace("opened", "closed"))));
            if (step != "Fidelity") return null;
            using var doc = JsonDocument.Parse(data);
            var review = ControlledModel.Verification(doc.RootElement);
            return JsonSerializer.Serialize(review with { Article = [review.Article[0] with { Relation = "Unsupported", Reason = "The source says the library opened; the candidate says it closed, reversing the event." }] });
        } })
        using (var http = new HttpClient(handler))
        {
            var outcome = await PreparationTests.Service(cs, root, http).PrepareAsync(reversedAttempt);
            var saved = (await topics.GetAsync(reversed.Id))!;
            Check(handler.Calls["Fidelity"] == 1 && outcome.Error is null && saved.FinalContent.StartsWith("Unconfirmed submitted note:")
                && !saved.FinalContent.Contains("closed") && saved.Title == "Human event title" && saved.OriginalContent == original, "semantic event reversal replaces candidate after invariant checks pass");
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
                var result = await PreparationTests.Service(cs, root, http).PrepareAsync(legacyAttempt);
                Check(result.PublishedTopic?.Title == legacy.OriginalContent && handler.Calls["Extraction"] == 1 && handler.Calls["Headline"] == 1 && handler.Calls["Editorial"] == 1, "old validated contracts cannot bypass upgraded checks");
            }
        }
        pass("grounded contract upgrade invalidates actual previous model/source dependency identities and cached unsupported results");

        var draft = (await topics.CreateAsync(new("The goverment opened the centre.", "Human cache title", "", "fidelity-cache"))).Topic;
        var draftAttempt = (await processing.TryClaimAsync(draft.Id, TimeSpan.FromSeconds(30)))!;
        await using (var sql = new MySqlConnection(cs))
        {
            await sql.OpenAsync();
            await using var trigger = new MySqlCommand("CREATE TRIGGER fidelity_publication_failure BEFORE UPDATE ON Topics FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='controlled interruption'", sql);
            await trigger.ExecuteNonQueryAsync();
            try
            {
                using var handler = new ControlledModel(); using var http = new HttpClient(handler);
                try { await PreparationTests.Service(cs, root, http).PrepareAsync(draftAttempt); throw new Exception("Expected publication interruption"); }
                catch (MySqlException) { }
            }
            finally { trigger.CommandText = "DROP TRIGGER fidelity_publication_failure"; await trigger.ExecuteNonQueryAsync(); }
        }
        using (var handler = new ControlledModel { Override = (step, _) => step == "Editorial" ? JsonSerializer.Serialize(new NewsArticle("The government opened the centre.")) : null })
        using (var http = new HttpClient(handler))
        {
            var outcome = await PreparationTests.Service(cs, root, http).PrepareAsync(draftAttempt, new PreparationRunOptions { RerunSteps = [PreparationStep.Editorial] });
            Check(outcome.PublishedTopic?.FinalContent == "Unconfirmed lead: The government opened the centre." && !handler.Calls.ContainsKey("Extraction") && handler.Calls["Fidelity"] == 1, "changed candidate invalidates previously successful fidelity cache");
        }
        pass("changed article rerun invalidates durable successful fidelity result while preserving reusable extraction");

        async Task Reject(string badStep, Func<string, string, string> response, string label, string? title = "Human title", string source = original)
        {
            var item = (await topics.CreateAsync(new(source, title, "", "fidelity-negative"))).Topic;
            var attempt = (await processing.TryClaimAsync(item.Id, TimeSpan.FromSeconds(30)))!;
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
            using var http = new HttpClient(handler);
            var outcome = await PreparationTests.Service(cs, root, http).PrepareAsync(attempt);
            var saved = (await topics.GetAsync(item.Id))!;
            Check(outcome.Error is null && outcome.PublishedTopic is not null && saved.Id == item.Id
                && saved.FinalContent.StartsWith("Unconfirmed submitted note:") && saved.Title == title
                && saved.OriginalContent == source && saved.Location.Folder == SystemFolder.Inbox, label);
            await using var sql = new MySqlConnection(cs); await sql.OpenAsync();
            await using var command = new MySqlCommand("SELECT COUNT(*) FROM PreparationStages WHERE TopicId=@id AND Stage=@stage", sql);
            command.Parameters.AddWithValue("@id", item.Id.ToString()); command.Parameters.AddWithValue("@stage", badStep);
            var candidateCount = Convert.ToInt32(await command.ExecuteScalarAsync());
            // A candidate can pass structural/invariant checks and be rejected by the later semantic
            // responsibility. Its durable draft never bypasses the required matching Fidelity result.
            if (candidateCount != 0)
            {
                Check(badStep is "Headline" or "Editorial", "rejected extraction/review cannot become reusable intermediate");
                command.Parameters["@stage"].Value = "Fidelity";
                Check(Convert.ToInt32(await command.ExecuteScalarAsync()) == 0, "rejected candidate has no reusable fidelity approval");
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
