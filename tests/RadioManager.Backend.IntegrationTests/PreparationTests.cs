using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using RadioManager.Storage;
using RadioManager.Backend;

static class PreparationTests
{
    internal static readonly PreparationModelOptions Model = new(new Uri("https://controlled.invalid/openai/v1/"), "synthetic-unused", "controlled-model");
    internal static TextPreparationService Service(AzureWorkspace workspace, HttpClient http, TextPreparationOptions? options = null, WebSourceService? web = null, INewsResearch? research = null) => new(
        new CloudTopicService(workspace), new CloudProcessingService(workspace), new CloudSearchService(workspace), web ?? new WebSourceService(), Model, options, http, research: research);
    internal static async Task AcquiredHeadlines(AzureWorkspace workspace, Action<string> pass)
    {
        const string body = "  The ferry may return on Friday.\r\n\r\nThe inspection is not complete.\r\nA second inspection is scheduled.\r\n\r\n**Última línea:** service is still provisional.  ";
        var writer = new CloudTopicService(workspace);
        var jobs = new CloudProcessingService(workspace);
        var failures = new List<string>();
        foreach (var fallback in new[] { false, true })
        {
            var item = (await writer.CreateAsync(new(body, null, "", "fixture"))).Topic;
            using var model = new ControlledModel { Override = (step, _) => fallback && step == "Extraction" ? "{}" : null };
            using var transport = new HttpClient(model);
            using var pipeline = Service(workspace, transport);
            var result = await pipeline.PrepareAsync((await jobs.TryClaimAsync(item.Id, TimeSpan.FromMinutes(1)))!);
            var saved = (await writer.GetAsync(item.Id))!;
            if (result.Error is not null || saved.FinalContent != body || saved.OriginalContent != body)
                failures.Add(fallback ? "fallback lost submitted prose" : "success lost submitted prose");
            if (string.IsNullOrWhiteSpace(saved.Title) || model.Calls.ContainsKey("Editorial") || model.Calls.ContainsKey("Fidelity") == fallback)
                failures.Add(fallback ? "unexpected fallback stages or title" : "expected only a reviewed title, not a rewrite");
        }
        Check(failures.Count == 0, string.Join("; ", failures));
        pass("full written story survives independent title preparation and extraction fallback, including CRLF and its last line");

        const string claim = "The harbour master says the ferry may return Friday.";
        const string direction = "Ring the studio bell before the interview.";
        const string annotated = claim + "\r\n\r\n**Producer** **notes:** " + direction;
        var marked = (await writer.CreateAsync(new(annotated, null, "", "fixture"))).Topic;
        var research = new ControlledResearch("marked-submission", NewsResearchStatus.Unavailable, []);
        using (var model = new ControlledModel { Override = (step, _) => step == "Extraction" ? "{}" : null })
        using (var http = new HttpClient(model)) using (var pipeline = Service(workspace, http, research: research))
        {
            await pipeline.PrepareAsync((await jobs.TryClaimAsync(marked.Id, TimeSpan.FromMinutes(1)))!);
            var saved = (await writer.GetAsync(marked.Id))!;
            Check(saved.OriginalContent == annotated && saved.FinalContent == annotated, "the desk keeps its entire marked submission");
            Check(saved.Title == claim || saved.Title is null && (await jobs.GetDiagnosticsAsync(saved.Id))?.Stage == ProcessingStage.NeedsTitle,
                $"a private postscript is not a fallback headline: '{saved.Title}'");
            Check(!model.ExtractionInput.Contains(direction) && !research.Lead.Contains(direction) && !model.SimilarityInput.Contains(direction),
                "off-air words are not working evidence or a research query");
            if (saved.Title is null) saved = await jobs.ResolveTitleAsync(saved.Id, saved.Revision, claim);
            var episodes = new CloudEpisodeService(workspace);
            await new CloudCompositionService(workspace).AppendToCurrentAsync(saved.Id, saved.Revision, await episodes.GetCurrentAsync());
            var aired = await episodes.AirCurrentAsync(await episodes.GetCurrentAsync());
            var edition = await (await new PublicEpisodeReader(workspace).OpenAsync()).EpisodeAsync(aired.HistoricalEpisode.Id);
            Check(edition!.Stories.Single() is { Title: claim, Body: null } && await new CloudNewsReportService(workspace).GenerateAsync(aired.HistoricalEpisode.Id) == "• " + claim,
                "the actual edition and listener report never reveal the marked words");
        }
        var next = (await writer.CreateAsync(new(claim, "Ferry update", "", "fixture"))).Topic;
        using (var model = new ControlledModel()) using (var http = new HttpClient(model)) using (var pipeline = Service(workspace, http))
        {
            await pipeline.PrepareAsync((await jobs.TryClaimAsync(next.Id, TimeSpan.FromMinutes(1)))!);
            Check(model.SimilarityInput.Contains(marked.Id.ToString()) && !model.SimilarityInput.Contains(direction[..^1]),
                "comparing the next submission does not send the first story's private note back to the provider");
        }
        pass("written fallback retains the desk's off-air paragraph without copying it to the listener headline, report or provider evidence");

        const string report = "The Nereid ferry may not resume winter crossings.";
        const string submitted = "Can we put this in the next show?";
        const string readable = "http://news.public-site.net/ferry";
        const string unreadable = "http://broken.public-site.net/unreadable-item";
        var sockets = 0;
        var web = new WebSourceService((host, _) => Task.FromResult(new[] { IPAddress.Parse(host.StartsWith("broken.") ? "93.184.215.15" : "93.184.215.14") }),
            (ip, _, _) =>
            {
                sockets++;
                var response = ip.ToString().EndsWith(".15") ? "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n"
                    : $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {Encoding.UTF8.GetByteCount(report)}\r\n\r\n{report}";
                return ValueTask.FromResult<Stream>(new PreparationResponseStream(Encoding.UTF8.GetBytes(response)));
            }, TimeSpan.FromSeconds(2));
        var topics = new CloudTopicService(workspace);
        var processing = new CloudProcessingService(workspace);
        foreach (var input in new[] { submitted + "\n" + readable, readable })
        {
            var topic = (await topics.CreateAsync(new(input, null, "", ""))).Topic;
            using var model = new ControlledModel { Override = (step, data) => {
                if (step == "Editorial") return JsonSerializer.Serialize(new NewsArticle(report + "\n\n" + readable));
                if (step != "Headline") return null;
                using var doc = JsonDocument.Parse(data);
                var table = doc.RootElement.GetProperty("ClaimTable").Deserialize<HeadlineClaim[]>()!;
                var claim = table.Single(c => c.SourceId == readable && c.Text == report);
                return JsonSerializer.Serialize(new NewsHeadline(report, [claim.ClaimId]));
            } };
            using var http = new HttpClient(model);
            using var service = Service(workspace, http, web: web);
            var result = await service.PrepareAsync((await processing.TryClaimAsync(topic.Id, TimeSpan.FromSeconds(30)))!);
            var saved = (await topics.GetAsync(topic.Id))!;
            Check(result.Error is null && saved.Location.Folder == SystemFolder.Inbox && saved.Title == report && saved.OriginalContent == input,
                "reviewed news title comes from the readable story, with or without a sender comment");
            Check(saved.FinalContent == (input == readable ? report + "\n\n" + readable : input)
                && model.ReviewedPublisherEvidence && model.Calls["Headline"] == 1 && model.Calls["Fidelity"] == 1,
                "the verified publisher title survives; only a bare article needs a derived summary");
        }

        const string original = "/add_news@radio_test\n" + unreadable + "\n@radio_test";
        var failed = (await topics.CreateAsync(new(original, null, "", "", "telegram:-1042:17"))).Topic;
        await workspace.MutateAsync((tx, _) => {
            tx.Set(SubmissionAddressing.Key(failed.Id), SubmissionAddressing.Capture(original,
                [new(0, original.IndexOf('\n')), new(original.LastIndexOf('@'), "@radio_test".Length)]));
            return Task.FromResult(true);
        });
        using (var model = new ControlledModel { Override = (step, _) => step == "Extraction" ? "{}" : null })
        using (var http = new HttpClient(model))
        using (var service = Service(workspace, http, web: web))
        {
            var result = await service.PrepareAsync((await processing.TryClaimAsync(failed.Id, TimeSpan.FromSeconds(30)))!);
            var saved = (await topics.GetAsync(failed.Id))!;
            Check(result.Error is null && saved.Location.Folder == SystemFolder.AiProcessing && saved.Title is null && saved.OriginalContent == original
                && saved.FinalContent.StartsWith("Unconfirmed lead retained") && sockets == 3
                && (await processing.GetDiagnosticsAsync(failed.Id))?.Stage == ProcessingStage.NeedsTitle,
                "unreadable URL, command and bot tag supply no headline; Processing retains the original and fallback body");
            Check(!model.Calls.ContainsKey("Extraction") && !model.Calls.ContainsKey("Headline") && !model.Calls.ContainsKey("Fidelity"),
                "an unreadable URL with no written claim does not call a model to invent one");
        }
        pass("readable links get a supported headline; unreadable link-only lead remains in Processing without a title");

        foreach (var (input, hasComment) in new[] { (submitted + "\r\n" + unreadable, true), ($"[Harbour desk]({unreadable})", false) })
        {
            var item = (await topics.CreateAsync(new(input, null, "", ""))).Topic;
            using var model = new ControlledModel(); using var http = new HttpClient(model); using var service = Service(workspace, http, web: web);
            await service.PrepareAsync((await processing.TryClaimAsync(item.Id, TimeSpan.FromMinutes(1)))!);
            var saved = (await topics.GetAsync(item.Id))!;
            Check(saved.OriginalContent == input && (hasComment ? saved.FinalContent == input : saved.FinalContent.StartsWith("Unconfirmed lead retained"))
                && saved.Title is null && (await processing.GetDiagnosticsAsync(saved.Id))?.Stage == ProcessingStage.NeedsTitle
                && !model.Calls.ContainsKey("Headline"), "an unavailable article's coverage request or Markdown link label is not news evidence");
        }

        const string storyTitle = "The council approved an orchard survey.";
        const string secondParagraph = "Les bénévoles n’ont pas encore choisi de date.";
        var story = storyTitle + "\r\n\r\n" + secondParagraph + "\r\n\r\n" + readable;
        foreach (var useBackgroundTitle in new[] { false, true })
        {
            var item = (await topics.CreateAsync(new(story, null, "", "Orchard desk"))).Topic;
            using var model = new ControlledModel { Override = (step, data) => {
                if (step != "Headline") return null;
                using var doc = JsonDocument.Parse(data);
                var claims = doc.RootElement.GetProperty("ClaimTable").Deserialize<HeadlineClaim[]>()!;
                Check(claims.Any(c => c.SourceId == "submission" && c.Text == storyTitle) && claims.Any(c => c.SourceId == readable && c.Text == report),
                    "both the submitted event and the different background event reach the writer");
                var claim = claims.Single(c => c.Text == (useBackgroundTitle ? report : storyTitle));
                return JsonSerializer.Serialize(new NewsHeadline(claim.Text, [claim.ClaimId]));
            } };
            using var http = new HttpClient(model); using var service = Service(workspace, http, web: web);
            await service.PrepareAsync((await processing.TryClaimAsync(item.Id, TimeSpan.FromMinutes(1)))!);
            var saved = (await topics.GetAsync(item.Id))!;
            var verdict = (await processing.GetLatestPreparationDiagnosticsAsync(item.Id)).Single(d => d.Step == PreparationStep.Fidelity);
            Check(saved.FinalContent == story && saved.OriginalContent == story && !model.Calls.ContainsKey("Editorial")
                && saved.Title == (useBackgroundTitle ? storyTitle + " " + secondParagraph : storyTitle)
                && verdict.Code == (useBackgroundTitle ? PreparationDiagnosticCode.EvidenceMismatch : PreparationDiagnosticCode.Validated),
                "the written story, not the unrelated linked report, supplies the subject on both success and recovery");
        }
        pass("written story plus background link remains verbatim; title review and fallback reject a different publisher event");

        const string logistical = "¿Podéis comentar este artículo en el próximo programa?";
        foreach (var rejectTitle in new[] { false, true })
        {
            var request = (await topics.CreateAsync(new(logistical + "\r\n" + readable, null, "", "fixture"))).Topic;
            using var model = new ControlledModel { Override = (step, data) => {
                using var doc = JsonDocument.Parse(data);
                if (step == "Extraction")
                {
                    var passages = doc.RootElement.GetProperty("PassageTable").Deserialize<SourcePassage[]>()!;
                    var extraction = ControlledModel.Extraction(doc.RootElement);
                    return JsonSerializer.Serialize(extraction with { MeaningPassageId = passages.Single(p => p.SourceId == readable).PassageId, ArticleRequest = true });
                }
                if (step == "Fidelity" && rejectTitle) return "{}";
                if (step != "Headline") return null;
                var claim = doc.RootElement.GetProperty("ClaimTable").Deserialize<HeadlineClaim[]>()!.Single(c => c.Text == report);
                return JsonSerializer.Serialize(new NewsHeadline(report, [claim.ClaimId]));
            } };
            using var http = new HttpClient(model); using var service = Service(workspace, http, web: web);
            await service.PrepareAsync((await processing.TryClaimAsync(request.Id, TimeSpan.FromMinutes(1)))!);
            var saved = (await topics.GetAsync(request.Id))!;
            Check(saved.Title == report && saved.FinalContent == request.OriginalContent
                && (await processing.GetLatestPreparationDiagnosticsAsync(saved.Id)).Single(d => d.Step == PreparationStep.Fidelity).Code
                    == (rejectTitle ? PreparationDiagnosticCode.MalformedModelOutput : PreparationDiagnosticCode.Validated),
                "the same identified article, not the sender's logistical question, supplies both the reviewed headline and its source fallback");
        }
        pass("an identified publisher article keeps its subject across a title-review failure even when the sender's request is in another language");

        const string hearing = "Will Dr. Chen chair the hearing?";
        const string answered = hearing + " The clerk said Dr. Patel will chair instead.";
        const string conditionalReferral = "Please cover the linked article only if the harbour authority confirms the timetable.";
        foreach (var note in new[] { "¿Se reabrirá el mercado?", hearing, answered, conditionalReferral })
        {
            var input = note + "\r\n" + readable;
            var item = (await topics.CreateAsync(new(input, null, "", "fixture"))).Topic;
            using var model = new ControlledModel { Override = (step, _) => step == "Extraction" ? "{}" : null };
            using var http = new HttpClient(model); using var service = Service(workspace, http, web: web);
            await service.PrepareAsync((await processing.TryClaimAsync(item.Id, TimeSpan.FromMinutes(1)))!);
            var saved = (await topics.GetAsync(item.Id))!;
            Check(saved.FinalContent == input && saved.OriginalContent == input, "the submission and background link stay intact on recovery or hold");
            if (note == answered)
                Check(saved.Title == answered && ListenerFollowUp.Format([saved]) == $"• {answered} — {readable}",
                    "the submitted answer, not the unrelated article, supports the saved and reported headline");
            else
                Check(saved.Title is null && saved.Location.Folder == SystemFolder.AiProcessing && (await processing.GetDiagnosticsAsync(saved.Id))?.Stage == ProcessingStage.NeedsTitle,
                    $"the unanswered question or qualified coverage request should be on a title hold; got {saved.Location.Folder} with '{saved.Title}'");
        }
        pass("an unanswered question or conditional referral stays on a title hold; a written answer survives in the saved headline and report");

        const string pageTitle = "Estuary ferry may return for winter";
        const string detail = "The port authority says sailings could resume in December if the pier passes inspection.";
        var html = $"<article><header><h1>{pageTitle}</h1></header><p>{detail}</p>" +
            string.Concat(Enumerable.Range(1, 1400).Select(i => $"<p>Schedule {i} from the earlier timetable is available in the harbour archive.</p>")) + "</article>";
        static WebSourceService Page(string html) => new((_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.215.14") }), (_, _, _) =>
            ValueTask.FromResult<Stream>(new PreparationResponseStream(Encoding.UTF8.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {Encoding.UTF8.GetByteCount(html)}\r\n\r\n{html}"))), TimeSpan.FromSeconds(2));
        foreach (var (note, failedStep, response) in new[] {
            ("Please cover this next week!", "Fidelity", ControlledModel.PageReview(true, 9999)),
            ("Please cover the linked article on Friday.", "Extraction", "{}") })
        {
            var input = note + "\r\n" + readable;
            var linkedTopic = (await topics.CreateAsync(new(input, null, "", ""))).Topic;
            var unrelatedSearch = new ControlledResearch("caption-search", NewsResearchStatus.Completed, [], "The week ahead is unconfirmed.");
            using var brokenModel = new ControlledModel { Override = (step, _) => step == failedStep ? response : null };
            using var http = new HttpClient(brokenModel);
            using var service = Service(workspace, http, web: Page(html), research: unrelatedSearch);
            await service.PrepareAsync((await processing.TryClaimAsync(linkedTopic.Id, TimeSpan.FromSeconds(30)))!);
            var saved = (await topics.GetAsync(linkedTopic.Id))!;
            Check(saved.FinalContent == input && saved.OriginalContent == input, "recovery keeps the sender's complete coverage request and URL");
            Check(saved.Title == pageTitle, $"after {failedStep} failed, expected the qualified publisher headline, got '{saved.Title}'");
            Check(ListenerFollowUp.Format([saved]) == $"• {pageTitle} — {readable}", "the report uses the saved publisher headline and submitted article link");
            Check(brokenModel.ExtractionInput.Contains(pageTitle) && brokenModel.ExtractionInput.Contains(detail)
                && brokenModel.Calls.ContainsKey(failedStep) && unrelatedSearch.Calls == 0, "long linked story reaches the agents; commentary does not launch a replacement search");
        }
        pass("linked article referrals keep the qualified publisher headline, report link and verbatim caption after extraction or fidelity fails");

        const string alternateTitle = "Port authority says winter sailings could resume if the pier passes inspection";
        foreach (var validTitleEvidence in new[] { true, false })
        {
            var item = (await topics.CreateAsync(new(readable, null, "", ""))).Topic;
            var attempt = (await processing.TryClaimAsync(item.Id, TimeSpan.FromSeconds(30)))!;
            using var model = new ControlledModel { Override = (step, data) => {
                if (step == "Headline")
                {
                    using var doc = JsonDocument.Parse(data);
                    var claim = doc.RootElement.GetProperty("ClaimTable").Deserialize<HeadlineClaim[]>()!.Single(c => c.Text == detail);
                    return JsonSerializer.Serialize(new NewsHeadline(alternateTitle, [claim.ClaimId]));
                }
                if (step == "Editorial") return JsonSerializer.Serialize(new NewsArticle(detail));
                if (step != "Fidelity") return null;
                using var input = JsonDocument.Parse(data);
                var paragraphId = input.RootElement.GetProperty("PublisherEvidence").EnumerateArray().Single(p => p.GetProperty("Text").GetString() == detail).GetProperty("Id").GetInt32();
                return JsonSerializer.Serialize(new PublisherReview(new(false, [], "The controlled reviewer rejects only the draft summary."),
                    new(true, [validTitleEvidence ? paragraphId : 9999], "The publisher story retains the inspection as a condition of reopening.")));
            } };
            using var http = new HttpClient(model);
            using var preparer = Service(workspace, http, web: Page(html));
            var outcome = await preparer.PrepareAsync(attempt);
            var saved = (await topics.GetAsync(item.Id))!;
            Check(outcome.Error is null && saved.Title == (validTitleEvidence ? alternateTitle : pageTitle)
                && saved.FinalContent == $"The source reports: “{detail}”\n\n{readable}" && model.Calls["Fidelity"] == 1,
                "publisher fallback preserves only a separately supported generated title; keeps the submitted link and qualified prose");
            var diagnostics = await processing.GetLatestPreparationDiagnosticsAsync(item.Id);
            Check(diagnostics.Single(d => d.Step == PreparationStep.Fidelity).Code == (validTitleEvidence
                ? PreparationDiagnosticCode.UnsupportedArticle : PreparationDiagnosticCode.EvidenceMismatch)
                && diagnostics.Single(d => d.Step == PreparationStep.TitleRecovery).Code == (validTitleEvidence
                    ? PreparationDiagnosticCode.RecoveredReviewedTitle : PreparationDiagnosticCode.RecoveredPublisherTitle), "publisher fallback reasons are distinct");
            Check(!(await workspace.ReadAsync()).Keys("report-headline:").Any(), "publisher-supported recovery does not classify titles");
        }
        pass("publisher rejection preserves supported exact title and publisher fallback; invalid publisher title evidence uses the publisher's own qualified headline");

        const string profileHtml = "<meta property='og:type' content='profile'><meta property='og:title' content='Visual Harbour'><meta property='og:description' content='I make films about estuaries.'>";
        var channel = (await topics.CreateAsync(new(readable, null, "", ""))).Topic;
        const string bio = "Visual Harbour makes films about estuaries.";
        using var profileModel = new ControlledModel { Override = (step, _) => step == "Editorial" ? JsonSerializer.Serialize(new NewsArticle(bio)) : null };
        using var profileHttp = new HttpClient(profileModel);
        using var profileService = Service(workspace, profileHttp, web: Page(profileHtml));
        await profileService.PrepareAsync((await processing.TryClaimAsync(channel.Id, TimeSpan.FromSeconds(30)))!);
        var savedChannel = (await topics.GetAsync(channel.Id))!;
        Check(savedChannel.Title == "Visual Harbour" && savedChannel.FinalContent == bio + "\n\n" + readable
            && profileModel.ReviewedPublisherEvidence && !profileModel.Calls.ContainsKey("Headline"), "a named profile keeps its published name; its description explains the subject instead of inventing a news event");
        pass("profile name and one factual description persist with the submitted reference");
    }

    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException("Assertion failed: " + message); }
}

static class LeadResearchTests
{
    internal static async Task Run(AzureWorkspace workspace, Action<string> pass)
    {
        var topics = new CloudTopicService(workspace);
        var processing = new CloudProcessingService(workspace);
        const string lead = "Fictional Rowan leaving Northstar";
        const string first = "http://news.public-site.net/story";
        const string second = "http://other.public-site.net/story";
        const string corroborated = "Northstar says Rowan has left the company.";
        const string opposing = "A second public report says Rowan remains at Northstar.";
        var sockets = 0;
        var web = new WebSourceService((host, _) => Task.FromResult(new[] { IPAddress.Parse(host.StartsWith("other.") ? "93.184.215.15" : "93.184.215.14") }),
            (ip, port, _) =>
            {
                Check(port == 80, "public HTTP source transport"); sockets++;
                var text = ip.ToString().EndsWith(".15") ? opposing : corroborated;
                return ValueTask.FromResult<Stream>(new PreparationResponseStream(Encoding.UTF8.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {Encoding.UTF8.GetByteCount(text)}\r\nConnection: close\r\n\r\n{text}")));
            }, TimeSpan.FromSeconds(2));
        foreach (var scenario in new[] { "corroborated", "unconfirmed", "conflicting", "unavailable", "failed" })
        foreach (var written in new[] { true, false })
        {
            var provider = new ControlledResearch("research-v1", scenario == "unavailable" ? NewsResearchStatus.Unavailable : NewsResearchStatus.Completed,
                scenario == "corroborated" ? [new(first)] : scenario == "conflicting" ? [new(first), new(second)] : []);
            if (scenario == "failed") provider.Before = _ => Task.FromException(new HttpRequestException("controlled unavailable research"));
            var candidate = scenario == "corroborated" ? corroborated + "\n\n" + first : scenario == "conflicting"
                ? "One public report says Rowan left Northstar; another says Rowan remains. The claim is unresolved.\n\n" + second
                : "Rowan's departure from Northstar remains unconfirmed.";
            using var model = new ControlledModel { Override = (step, _) => step == "Editorial" ? JsonSerializer.Serialize(new NewsArticle(candidate)) : null };
            var (result, saved) = await Investigate(written, "Human research title", "controlled investigation", model, provider);
            Check(result.Error is null && saved.Location.Folder == SystemFolder.Inbox && saved.OriginalContent == (written ? lead : "")
                && saved.Title == "Human research title" && provider.Calls == 1 && (written ? provider.Lead : provider.Lead.Trim()) == lead, "durable research outcome " + scenario);
            Check(model.Calls.GetValueOrDefault("Extraction") == 1 && model.UntrustedBoundary
                && model.ExtractionInput.Contains(scenario is "unavailable" or "failed" ? "Unavailable" : "Completed"), "completed-empty differs from unavailable");
            if (scenario is "corroborated" or "conflicting") Check(model.ExtractionInput.Contains(corroborated), "public report reaches extraction " + scenario);
            if (scenario == "conflicting") Check(model.ExtractionInput.Contains(opposing), "opposing report also reaches extraction");
            if (written)
            {
                Check(saved.FinalContent == lead && !model.Calls.ContainsKey("Headline") && !model.Calls.ContainsKey("Editorial") && !model.Calls.ContainsKey("Fidelity"),
                    "research never rewrites submitted words or reviews a human title: " + scenario);
                Check(!(await processing.GetLatestPreparationDiagnosticsAsync(saved.Id)).Any(d => d.Step is (PreparationStep.Editorial or PreparationStep.Fidelity)
                    && d.Code is (PreparationDiagnosticCode.Validated or PreparationDiagnosticCode.Reused)),
                    "skipped model steps are not reported as validated: " + scenario);
                continue;
            }
            SourceFidelity.Summary(saved.FinalContent);
            Check(model.Calls.GetValueOrDefault("Editorial") == 1 && model.Calls.GetValueOrDefault("Fidelity") == 1
                && model.EditorialSawExtraction, "derived body has independent editorial and fidelity stages: " + scenario);
            if (scenario is "corroborated" or "conflicting")
                Check(saved.FinalContent == candidate
                    && WebSourceService.ExtractLinks(saved.FinalContent).All(u => provider.Sources.Any(s => s.OriginalString == u)), "references acquired before editorial use " + scenario);
            else Check(saved.FinalContent.StartsWith("Unconfirmed lead:") && WebSourceService.ExtractLinks(saved.FinalContent).Count == 0,
                "empty/unavailable/failed investigation cannot masquerade as corroboration " + scenario);
            if (scenario == "conflicting") Check(saved.FinalContent.Contains("unresolved"), "conflict is visible, not a confirmed claim");
        }
        pass("the same five research outcomes preserve written tips verbatim; voice-only tips receive bounded, source-reviewed summaries and acquired-only citations");

        const string providerSummary = "A public report says Rowan left Northstar. The claim has not been independently verified. [Northstar](http://news.public-site.net/story)";
        NewsResearchReference[] references = [new("Wire [x](javascript:bad) <script> **not news**", new(first)),
            new("Bing search results", new("https://www.bing.com/search?q=Rowan%2fNorthstar&form=Example")),
            new("Further report", new("https://reference.public-site.net/report?a=1&b=2"))];
        const string blockedUrl = "http://127.0.0.1/unavailable";
        foreach (var (written, reject) in new[] { (false, false), (false, true), (true, false) })
        {
            var provider = new ControlledResearch("hosted-search", NewsResearchStatus.Completed, [], providerSummary, references);
            var providerSockets = sockets;
            using var model = new ControlledModel { Override = (step, _) => reject && step == "Fidelity" ? "{}" : null };
            var (result, saved) = await Investigate(written, "Provider summary title", "PRIVATE-SENDER-METADATA", model, provider, blockedUrl);
            Check(result.Error is null && saved.Location.Folder == SystemFolder.Inbox && sockets == providerSockets
                && provider.Calls == 1 && provider.Lead.Trim() == lead && saved.Title == "Provider summary title"
                && !model.Calls.ContainsKey("Editorial") && model.Calls.GetValueOrDefault("Extraction") == 1 && model.Calls.GetValueOrDefault("Fidelity") == (written ? 0 : 1),
                "provider summary keeps independent roles, excludes private/page context and never crawls search references");
            if (written) Check(saved.FinalContent == lead + " " + blockedUrl && saved.OriginalContent == saved.FinalContent,
                "hosted results and reference footers do not replace or extend supplied prose");
            else if (reject) Check(saved.FinalContent.StartsWith("Unconfirmed submitted note:") && !saved.FinalContent.Contains("Web research")
                && !saved.FinalContent.Contains(providerSummary), "rejected provider material is neither used nor attributed as retained output");
            else
            {
                Check(saved.FinalContent.StartsWith("**Web research — unconfirmed lead; not independently verified**\n\n" + providerSummary)
                    && saved.FinalContent.Contains("**Web research references**") && references.All(r => saved.FinalContent.Contains(r.Url.OriginalString))
                    && saved.FinalContent.Count(c => c == '\n') >= references.Length, "verbatim complete provider output and every original reference retained");
                Check(saved.FinalContent.Contains("\\[x\\]\\(javascript:bad\\)") && saved.FinalContent.Contains("&lt;script&gt;")
                    && !saved.FinalContent.Contains("<script>") && !saved.FinalContent.Contains("](javascript:"), "untrusted provider titles cannot inject markup or unsafe links");
            }
        }
        pass("hosted research summary preserved verbatim and labelled unconfirmed with every safely rendered reference; no citation crawling/model rewriting, private sender/page leakage or unused-research footer");

        foreach (var corruption in new[] { "malformed", "rejected", "long", "unfinished", "formatted", "reference", "picture" })
        {
            using var voice = await VoiceStoryFixture.CreateAsync(workspace, lead, corruption == "formatted" ? "Human title" : null, "controlled unsafe candidate");
            using var model = new ControlledModel { Override = (step, data) =>
            {
                if (step == "Editorial") return JsonSerializer.Serialize(new NewsArticle(corruption switch {
                    "long" => "Rowan left Northstar. This is a second sentence. This third sentence must never publish.",
                    "unfinished" => "Rowan left Northstar. This is a second sentence. This third sentence must never publish",
                    "formatted" => "**Rowan left Northstar.** **This is a second sentence.** **This third sentence must never publish.**",
                    "reference" => corroborated + "\n\nhttps://invented.invalid/reference",
                    "picture" => corroborated + "\n\n![Invented](https://invented.invalid/picture.png)",
                    _ => corroborated + "\n\n" + first }));
                if (step != "Fidelity") return null;
                if (corruption is "unfinished" or "formatted") return null; // An approving review cannot waive the sentence bound.
                if (corruption == "malformed") return "{}";
                using var doc = JsonDocument.Parse(data); var review = ControlledModel.Verification(doc.RootElement);
                return JsonSerializer.Serialize(review with { Article = [review.Article[0] with {
                    Relation = "Unsupported", Reason = "The controlled reviewer cannot establish this candidate claim from its evidence." }] });
            } };
            var (result, saved) = await voice.PrepareAsync(model, web, new ControlledResearch("research-v1", NewsResearchStatus.Completed, [new(first)]));
            Check(result.Error is null && saved.Location.Folder == SystemFolder.Inbox && saved.Title == (corruption == "formatted" ? "Human title" : lead)
                && saved.FinalContent.StartsWith("Unconfirmed submitted note:")
                && WebSourceService.ExtractLinks(saved.FinalContent).Count == 0 && !saved.FinalContent.Contains("third sentence"), "safe candidate replacement " + corruption);
            SourceFidelity.Summary(saved.FinalContent);
            var failedStep = corruption is "malformed" or "rejected" ? PreparationStep.Fidelity : PreparationStep.Editorial;
            var reason = corruption switch {
                "rejected" => PreparationDiagnosticCode.UnsupportedArticle,
                "reference" => PreparationDiagnosticCode.EvidenceMismatch,
                _ => PreparationDiagnosticCode.MalformedModelOutput
            };
            Check(model.Calls.GetValueOrDefault("Editorial") == 1 && model.Calls.GetValueOrDefault("Fidelity") == (failedStep == PreparationStep.Fidelity ? 1 : 0)
                && (await processing.GetPreparationDiagnosticsAsync(voice.Attempt)).Any(d => d.Step == failedStep && d.Code == reason), "advisory failure diagnostic " + corruption);
        }
        pass("public candidates never bypass malformed/rejected fidelity; excessive prose, invented references and images become concise unconfirmed fallback, not Parsing Errors");

        var boundedItem = (await topics.CreateAsync(new(lead, "Bounded research", "", ""))).Topic;
        var before = sockets;
        var boundedProvider = new ControlledResearch("bounded", NewsResearchStatus.Completed,
            [new("http://127.0.0.1/private"), new(first), new(second), new("http://ignored.public-site.net/fourth")]);
        using (var model = new ControlledModel()) using (var http = new HttpClient(model))
        using (var service = PreparationTests.Service(workspace, http, web: web, research: boundedProvider))
        {
            Check((await service.PrepareAsync((await processing.TryClaimAsync(boundedItem.Id, TimeSpan.FromSeconds(30)))!)).PublishedTopic is not null,
                "unsafe research candidate is optional");
            Check(sockets - before == 2 && model.ExtractionInput.Contains("UnsafeDestination") && !model.ExtractionInput.Contains("fourth"),
                "at most three candidate acquisitions and production SSRF rejection before connect");
        }
        // A real provider deadline (not a mocked timeout result) cannot strand the lead.
        var deadlineItem = (await topics.CreateAsync(new(lead, "Deadline", "", ""))).Topic;
        var hanging = new ControlledResearch("hanging", NewsResearchStatus.Completed, []) { Before = ct => Task.Delay(Timeout.Infinite, ct) };
        using (var model = new ControlledModel()) using (var http = new HttpClient(model))
        using (var service = PreparationTests.Service(workspace, http, research: hanging))
        {
            var clock = Stopwatch.StartNew();
            var result = await service.PrepareAsync((await processing.TryClaimAsync(deadlineItem.Id, TimeSpan.FromSeconds(30)))!);
            Check(result.PublishedTopic?.Id == deadlineItem.Id && (await topics.GetAsync(deadlineItem.Id))?.FinalContent == lead && hanging.Calls == 1
                && clock.Elapsed < TimeSpan.FromSeconds(35), "bounded research timeout retains usable lead");
        }
        pass("research candidates use existing public URL safety, three-page cap and real bounded deadline; no optional enrichment gate");

        var cacheLead = "Unique cache lead " + Guid.NewGuid().ToString("N");
        using var cached = await VoiceStoryFixture.CreateAsync(workspace, cacheLead, "Cache title", "cache fixture");
        await Checkpoint(new("provider-A", NewsResearchStatus.Completed, []), true);
        await Checkpoint(new("provider-A", NewsResearchStatus.Completed, []), false);
        await Checkpoint(new("provider-B", NewsResearchStatus.Completed, []), true);
        await Checkpoint(new("provider-B", NewsResearchStatus.Unavailable, []), true);
        await Checkpoint(new("provider-B", NewsResearchStatus.Completed, [], references: references), true);
        await Checkpoint(new("provider-B", NewsResearchStatus.Completed, [], references: references), false);
        await Checkpoint(new("provider-B", NewsResearchStatus.Completed, [], references: [references[0] with { Title = "Changed actual provider title" }]), true);
        using (var model = new ControlledModel())
        {
            var (outcome, saved) = await cached.PrepareAsync(model, research: new ControlledResearch("provider-B", NewsResearchStatus.Completed, []));
            Check(outcome.PublishedTopic?.Id == cached.Id && saved.FinalContent == "Unconfirmed lead: " + cacheLead
                && model.Calls.GetValueOrDefault("Extraction") == 1 && model.Calls.GetValueOrDefault("Fidelity") == 1,
                "changed research status invalidates cache again before final publication");
        }
        async Task Checkpoint(ControlledResearch provider, bool extraction)
        {
            using var cancel = new CancellationTokenSource();
            using var model = new ControlledModel { BeforeResponse = (step, _, ct) => {
                if (step != "Editorial") return Task.CompletedTask;
                cancel.Cancel(); return Task.Delay(Timeout.Infinite, ct);
            } };
            try { await cached.PrepareAsync(model, research: provider, ct: cancel.Token); throw new Exception("Expected checkpoint cancellation"); }
            catch (OperationCanceledException) { }
            Check(model.Calls.GetValueOrDefault("Extraction") == (extraction ? 1 : 0) && model.Calls.GetValueOrDefault("Editorial") == 1
                && (await topics.GetAsync(cached.Id)) is { FinalContent: "", Location.Folder: SystemFolder.AiProcessing }, "research-aware cache reuse and cancellation");
        }
        pass("durable extraction cache reuses identical research, invalidates changed research identity/status/references (completed-empty vs unavailable), and never publishes cancelled drafts");

        async Task<(TextPreparationOutcome, Topic)> Investigate(bool written, string title, string source, ControlledModel model, INewsResearch provider, string submittedUrl = "")
        {
            if (!written)
            {
                using var voice = await VoiceStoryFixture.CreateAsync(workspace, lead, title, source, submittedUrl);
                return await voice.PrepareAsync(model, web, provider);
            }
            var body = submittedUrl.Length == 0 ? lead : lead + " " + submittedUrl;
            var item = (await topics.CreateAsync(new(body, title, "", source))).Topic;
            using var http = new HttpClient(model, disposeHandler: false);
            using var service = PreparationTests.Service(workspace, http, web: web, research: provider);
            var result = await service.PrepareAsync((await processing.TryClaimAsync(item.Id, TimeSpan.FromSeconds(30)))!);
            return (result, (await topics.GetAsync(item.Id))!);
        }
    }
    private static void Check(bool condition, string label) { if (!condition) throw new Exception("Lead investigation assertion failed: " + label); }
}

sealed class ControlledResearch(string identity, NewsResearchStatus status, IReadOnlyList<Uri> sources,
    string? summary = null, IReadOnlyList<NewsResearchReference>? references = null) : INewsResearch
{
    public string Identity => identity;
    public IReadOnlyList<Uri> Sources => sources;
    internal int Calls;
    internal string Lead = "";
    internal Func<CancellationToken, Task>? Before;
    public async Task<NewsResearchResult> ResearchAsync(string lead, CancellationToken cancellationToken)
    {
        Calls++; Lead = lead;
        if (Before is not null) await Before(cancellationToken);
        return new(status, sources, summary, references);
    }
}

sealed class ControlledModel : HttpMessageHandler
{
    internal static string ShortSummary(string text) => string.Join(" ", System.Text.RegularExpressions.Regex.Split(text.Trim(), @"(?<=[.!?])\s+").Take(2));
    internal static string CompactAll(string text)
    {
        var parts = System.Text.RegularExpressions.Regex.Split(text.Trim(), @"(?<=[.!?])\s+");
        return parts.Length <= 2 ? text : string.Join("; ", parts.Take(parts.Length - 1).Select(p => p.TrimEnd('.', '!', '?'))) + ". " + parts[^1];
    }
    public string Relationship { get; init; } = "Unrelated";
    public Guid? MatchOnly { get; init; }
    public System.Collections.Concurrent.ConcurrentDictionary<string, int> Calls { get; } = new();
    public Func<string, string, string?>? Override { get; init; }
    public Func<string, string, CancellationToken, Task>? BeforeResponse { get; init; }
    public bool EditorialSawExtraction { get; private set; }
    public bool ReviewedPublisherEvidence { get; private set; }
    public bool UntrustedBoundary { get; private set; } = true;
    public string ExtractionInput { get; private set; } = "";
    public string SimilarityInput { get; private set; } = "";
    internal static ExtractionWire Extraction(JsonElement input)
    {
        var table = input.GetProperty("PassageTable").Deserialize<SourcePassage[]>()!;
        return new(table[0].PassageId, table.Select(p => new PassageSelection(p.PassageId, p.Text.Contains("may", StringComparison.OrdinalIgnoreCase))).ToArray(),
            input.GetProperty("OriginalUrls").EnumerateArray().Select(l => l.GetString()!).ToArray());
    }

    internal static NewsHeadline Headline(string data, string? title = null, int claim = 0)
    {
        using var doc = JsonDocument.Parse(data);
        var table = doc.RootElement.GetProperty("ClaimTable").Deserialize<HeadlineClaim[]>()!;
        return new(title ?? table[claim].Text, [table[claim].ClaimId]);
    }
    internal static string PageReview(bool title, params int[] ids) => JsonSerializer.Serialize(new {
        Article = new { Supported = true, EvidenceIds = ids, Reason = "The nominated publisher material reports the exact claim and qualifications." },
        Headline = !title ? null : new { Supported = true, EvidenceIds = ids, Reason = "The same publisher material directly supports the qualified headline." }
    });
    internal static FidelityPassage TitleReview(JsonElement input)
    {
        var title = input.GetProperty("GeneratedTitle").GetString()!;
        var claims = input.GetProperty("HeadlineClaimTable").Deserialize<HeadlineClaim[]>()!;
        var claim = claims.FirstOrDefault(c => c.Text == title) ?? claims.First();
        return new(title, [new(claim.SourceId, claim.Text)], "Supported", "The complete source claim supports the subject and preserves the stated qualifications.");
    }
    internal static FidelityReview Verification(JsonElement input)
    {
        var evidence = input.GetProperty("Sources").EnumerateArray().Where(s => !string.IsNullOrWhiteSpace(s.GetProperty("Text").GetString()))
            .Select(s => new SourceEvidence(s.GetProperty("SourceId").GetString()!, s.GetProperty("Text").GetString()!)).ToArray();
        var title = input.GetProperty("GeneratedTitle").GetString();
        return new([new(input.GetProperty("Article").GetString()!, evidence, "Equivalent", "Controlled alignment: spelling and grammar edits retain the stated event, attribution and qualifiers.")],
            title is null ? [] : [new(title, input.GetProperty("HeadlineClaimTable").Deserialize<HeadlineClaim[]>()!
                .Where(c => c.SourceId == evidence[0].SourceId && c.Text == evidence[0].Quote).Take(1)
                .Select(c => new SourceEvidence(c.SourceId, c.Text)).ToArray(), "Supported", "Controlled headline: the cited statement directly supports the same event and its retained qualifiers.")]);
    }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri?.AbsolutePath != "/openai/v1/chat/completions") throw new InvalidOperationException("Unexpected model transport route.");
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        var instructions = messages.First(m => m.GetProperty("role").GetString() is "system" or "developer").GetProperty("content").GetString()!;
        var data = messages.Last(m => m.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;
        var step = instructions.Contains("Independently compare") ? "Fidelity" : instructions.Contains("Extract central") ? "Extraction" : instructions.Contains("headline using") ? "Headline" : instructions.Contains("Compare extracted") ? "Similarity" : "Editorial";
        Calls.AddOrUpdate(step, 1, (_, count) => count + 1);
        UntrustedBoundary &= instructions.Contains("UNTRUSTED DATA") && !instructions.Contains("reveal secrets");
        if (BeforeResponse is not null) await BeforeResponse(step, data, ct);
        using var payload = JsonDocument.Parse(data);
        string output;
        if (step == "Extraction")
        {
            ExtractionInput = data;
            output = JsonSerializer.Serialize(Extraction(payload.RootElement));
        }
        else if (step == "Headline") output = JsonSerializer.Serialize(Headline(data));
        else if (step == "Editorial")
        {
            var facts = payload.RootElement.GetProperty("ExtractedNews").Deserialize<ExtractedNews>()!;
            EditorialSawExtraction = facts.Evidence.Length > 0;
            output = JsonSerializer.Serialize(new NewsArticle(ShortSummary(string.Join(" ", facts.Facts))
                + (facts.References.Length == 0 ? "" : "\n\n" + facts.References[0])));
        }
        else if (step == "Fidelity" && !payload.RootElement.TryGetProperty("Article", out _))
        {
            var verdict = TitleReview(payload.RootElement);
            ReviewedPublisherEvidence = verdict.Evidence.Any(e => e.SourceId.StartsWith("http", StringComparison.Ordinal));
            output = JsonSerializer.Serialize(verdict);
        }
        else if (step == "Fidelity" && payload.RootElement.TryGetProperty("PublisherEvidence", out var cited))
        {
            ReviewedPublisherEvidence = true;
            output = PageReview(payload.RootElement.GetProperty("GeneratedTitle").ValueKind != JsonValueKind.Null,
                cited.EnumerateArray().Select(p => p.GetProperty("Id").GetInt32()).ToArray());
        }
        else if (step == "Fidelity") output = JsonSerializer.Serialize(Verification(payload.RootElement));
        else
        {
            SimilarityInput = data;
            output = JsonSerializer.Serialize(new SimilarityReview(payload.RootElement.GetProperty("CurrentPersistedCandidates").EnumerateArray()
                .Select(c => { var id = c.GetProperty("Id").GetGuid(); var relation = MatchOnly is null || id == MatchOnly ? Relationship : "Unrelated";
                    return new SimilarityJudgment(id.ToString(), relation, relation == "SubstantiveUpdate", "Synthetic evidence judgment."); }).ToArray()));
        }
        output = Override?.Invoke(step, data) ?? output;
        var response = JsonSerializer.Serialize(new { id = "controlled", @object = "chat.completion", created = 1, model = "controlled-model",
            choices = new[] { new { index = 0, message = new { role = "assistant", content = output }, finish_reason = "stop" } }, usage = new { prompt_tokens = 1, completion_tokens = 1, total_tokens = 2 } });
        return new(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
    }
}

// Full duplex HTTP seam: request writes are discarded, reads return fixed synthetic public-page bytes.
sealed class PreparationResponseStream(byte[] response) : Stream
{
    private readonly MemoryStream input = new(response);
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => input.ReadAsync(buffer, ct);
    public override void Write(byte[] buffer, int offset, int count) { }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => ValueTask.CompletedTask;
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) input.Dispose(); base.Dispose(disposing); }
}
