using System.Net;
using System.Text.Json;
using AngleSharp.Html.Parser;
using RadioManager.Backend;
using RadioManager.Storage;
using RadioManager.Telegram;

internal static class PublicEpisodeHostTests
{
    internal static async Task<Guid> RunAsync(AzureWorkspace workspace, Topic outside,
        Func<string, HttpMethod?, Task<HttpResponseMessage>> send, Action<bool, string> check)
    {
        var topics = new CloudTopicService(workspace);
        var composition = new CloudCompositionService(workspace);
        var episodes = new CloudEpisodeService(workspace);
        const string url = "https://gazette.example.com/news/harbour";
        const string saved = "The harbour will reopen. Fares rose **3.5%**.\n\nLast line of the saved bulletin.";
        var edition = await episodes.SaveVirtualCurrentAsync(await episodes.GetCurrentAsync(), new(2026, 11, 24), "Harbour edition", true);
        const string delivery = "telegram:42:71";
        var story = (await topics.CreateAsync(new($"Private intake witness. Source: {url}", "Harbour bulletin", saved, "internal-source@fixture.test", delivery,
            [new("private-call-sheet.txt", "text/plain", AttachmentKind.Attachment, new MemoryStream([1, 2, 3]))]))).Topic;
        await workspace.MutateAsync((tx, _) =>
        {
            const string key = "telegram-source:12345:42:71";
            var message = new { message_id = 71, chat = new { id = 42 }, from = new { id = 42, is_bot = false, first_name = "Private Given Name", username = "nightdesk" }, text = story.OriginalContent };
            var payload = JsonSerializer.Serialize(new { message });
            tx.Set(CloudTelegramRecords.OriginKey(delivery), new CloudTelegramOrigin(delivery, 12345, 42, 71, 42, "Internal fixture member"));
            tx.Set(key, new CloudTelegramSource(key, 12345, 42, 71, 42, "Internal fixture member", payload, CloudTelegramRecords.Hash(payload), new string('b', 32), tx.UtcNow)
                { State = "Done", Outcome = "persisted", TopicId = story.Id });
            return Task.FromResult(true);
        });
        await topics.SetMarkerAsync(story.Id, story.Revision, TopicMarker.Violet);
        await topics.SetNeedsDemoAsync(story.Id, story.Revision, true);
        story = await composition.MoveToEpisodeAsync(story.Id, story.Revision, edition);
        var withheld = (await topics.CreateAsync(new(url + "\nOff-air: https://desk.example.org/briefings/interview", "Ferry update",
            "Opening that must not become a teaser.\n\n[Story](" + url + ")\n[Producer notes](https://desk.example.org/briefings/rehearsal)\n\n## Presenter notes\nStudio call at ten.", "private desk"))).Topic;
        withheld = await composition.MoveToEpisodeAsync(withheld.Id, withheld.Revision, (await composition.GetEpisodeAsync(edition.Id)).Episode);
        var history = await episodes.SaveVirtualCurrentAsync(await episodes.GetCurrentAsync(), new(2026, 11, 23), "Unaired archive", true);
        await episodes.SaveAsync(history.Id, new(history.Revision, history.BroadcastDate, history.Theme, false));
        var empty = await episodes.SaveVirtualCurrentAsync(await episodes.GetCurrentAsync(), new(2026, 11, 22), "Empty archive", true);
        var missingTitle = await episodes.SaveVirtualCurrentAsync(await episodes.GetCurrentAsync(), new(2026, 11, 20), "Earlier archive", true);
        var untitled = (await topics.CreateAsync(new("No publishable prose.", null, "", "Fixture desk"))).Topic;
        await composition.MoveToEpisodeAsync(untitled.Id, untitled.Revision, missingTitle);

        var generation = (await workspace.ReadAsync()).Generation;
        string PathOf(Guid id) => $"/episodes/{id:D}";
        async Task<string> Page(string path)
        {
            using var response = await send(path, null);
            check(response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType == "text/html" && response.Headers.CacheControl?.NoStore == true, "visitor receives static no-store HTML: " + path);
            var raw = await response.Content.ReadAsStringAsync();
            var decoded = WebUtility.HtmlDecode(raw);
            foreach (var secret in new[] { outside.Id.ToString(), outside.Title!, outside.OriginalContent, outside.Attachments.Single().FileName,
                "Private intake witness", "internal-source@fixture.test", delivery, "Internal fixture member", "Private Given Name", "private-call-sheet.txt", story.Attachments.Single().Id.ToString(),
                "desk.example.org", "Opening that must not become a teaser", "Studio call at ten", "team@example.test", "Workflow diagnostics", "folder-count", "<form", "<script", "<!--Blazor", "_blazor", "_framework", "OriginalContent", "/attachments/" })
                check(!decoded.Contains(secret, StringComparison.OrdinalIgnoreCase), "visitor markup excludes private data and interactive state");
            return raw;
        }
        var current = await Page("/episodes");
        check(current.Contains("Current episode") && current.Contains("No stories") && current.Contains(PathOf(history.Id)) && current.Contains("Unaired archive"), "virtual current and unaired history are both discoverable");
        var page = await Page(PathOf(edition.Id));
        check(WebUtility.HtmlDecode(page).Split("@nightdesk", StringSplitOptions.None).Length == 2, "the real verified Telegram sender appears exactly once, without fallback identity fields");
        check(page.Contains("data-marker=\"Violet\"") && page.Contains("aria-label=\"Needs demo\"") && page.Contains("aria-label=\"Has attachments\""), "public cards retain tint and presence-only status indicators");
        var firstCard = page.IndexOf($"data-topic-id=\"{story.Id}\"", StringComparison.Ordinal);
        check(firstCard >= 0 && page.IndexOf($"data-topic-id=\"{withheld.Id}\"", StringComparison.Ordinal) > firstCard && WebUtility.HtmlDecode(page).Contains(saved), "the ordered cards and complete public body come from the same episode");
        check(page.Contains("Body not available publicly") && page.Contains($"href=\"{url}\"") && page.Contains($"href=\"#story-{story.Id}\"") && page.Contains(PathOf(edition.Id) + "/report"), "withheld body is explained and eligible links and native story anchors remain");
        check(!(await Page(PathOf(history.Id))).Contains(PathOf(history.Id) + "/report"), "unaired historical edition renders without a report");
        check((await Page(PathOf(missingTitle.Id))).Contains("Untitled"), "a historical untitled story is visible without inventing a title");
        using (var report = await send(PathOf(edition.Id) + "/report", null))
            check(report.StatusCode == HttpStatusCode.OK && report.Content.Headers.ContentType?.MediaType == "text/plain" &&
                await report.Content.ReadAsStringAsync() == $"• Harbour bulletin — {url}\n• Ferry update — {url}", "anonymous report is the exact complete aired listener text");
        using (var css = await send("/episodes/cards.css", null))
        {
            var source = await File.ReadAllBytesAsync("src/RadioManager.Web/wwwroot/console.css");
            check(css.StatusCode == HttpStatusCode.OK && css.Content.Headers.ContentType?.MediaType == "text/css" &&
                (await css.Content.ReadAsByteArrayAsync()).SequenceEqual(source), "only the fixed shared card stylesheet is aliased");
        }
        using (var unavailable = await send(PathOf(missingTitle.Id) + "/report", null))
            check(unavailable.StatusCode == HttpStatusCode.Conflict && await unavailable.Content.ReadAsStringAsync() == "The report is not available.", "untitled report is neutral and never partial");
        using (var noContent = await send(PathOf(empty.Id) + "/report", null))
            check(noContent.StatusCode == HttpStatusCode.NoContent && await noContent.Content.ReadAsStringAsync() == "", "an empty aired report has no made-up news");
        foreach (var path in new[] { PathOf(story.Id), PathOf(outside.Id), PathOf(outside.Id) + "/report", PathOf(history.Id) + "/report" })
        {
            using var absent = await send(path, null);
            check(absent.StatusCode == HttpStatusCode.NotFound && await absent.Content.ReadAsStringAsync() == "", "a topic cannot be resolved as an episode, nor can unaired material be a report");
        }
        await CheckReadOnly(send, PathOf(edition.Id), check);
        check((await workspace.ReadAsync()).Generation == generation && (await episodes.GetCurrentAsync()).Episode is null, "all visitor requests including writes denied and virtual current reads cause no workspace commits");
        const string direction = "Producer notes: ask the quay desk for the cue";
        withheld = await topics.SaveAsync(withheld.Id, new(withheld.Revision, withheld.OriginalContent, direction, withheld.FinalContent));
        generation = (await workspace.ReadAsync()).Generation;
        var privatePage = WebUtility.HtmlDecode(await Page(PathOf(edition.Id)));
        check(privatePage.Contains(story.Title!) && privatePage.Contains(withheld.Id.ToString()) && !privatePage.Contains("ask the quay desk") && !privatePage.Contains("Untitled"),
            "a presenter directive is absent from both card and detail without dropping the story");
        using (var refused = await send(PathOf(edition.Id) + "/report", null))
            check(refused.StatusCode == HttpStatusCode.Conflict && await refused.Content.ReadAsStringAsync() == "The report is not available.",
                "one explicit off-air title withholds the entire aired report, even though its neighbour is public");
        check((await workspace.ReadAsync()).Generation == generation, "refusing a public report does not edit the story");
        const string neutralTitle = "Ferry update: the presenter notes that the transmitter went off air";
        await topics.SaveAsync(withheld.Id, new(withheld.Revision, withheld.OriginalContent, neutralTitle, withheld.FinalContent));
        using var correctedPage = new HtmlParser().ParseDocument(await Page(PathOf(edition.Id)));
        var detail = correctedPage.GetElementById($"story-{withheld.Id:D}");
        check(detail is not null && detail.QuerySelector("h2")?.TextContent == neutralTitle && detail.QuerySelector("p")?.TextContent == "Body not available publicly"
            && detail.QuerySelector(".public-body") is null, "the corrected story shows its neutral title and withholds its marked body in the detail view");
        using (var restored = await send(PathOf(edition.Id) + "/report", null))
            check(restored.StatusCode == HttpStatusCode.OK && await restored.Content.ReadAsStringAsync() == $"• Harbour bulletin — {url}\n• {neutralTitle} — {url}",
                "saving a non-directive title restores every original bullet in order without a sharing decision");
        var contents = await composition.GetEpisodeAsync(edition.Id);
        story = await composition.RemoveToInboxAsync(story.Id, story.Revision, contents.Episode.Revision);
        var afterRemoval = await Page(PathOf(edition.Id));
        check(!afterRemoval.Contains(story.Id.ToString()) && !afterRemoval.Contains("Harbour bulletin") && afterRemoval.Contains("Ferry update"), "removing one story immediately removes its public card and body");
        await composition.AppendToCurrentAsync(story.Id, story.Revision, await episodes.GetCurrentAsync());
        var storedCurrent = (await episodes.GetCurrentAsync()).Episode!;
        generation = (await workspace.ReadAsync()).Generation;
        check((await Page("/episodes")).Contains(story.Id.ToString()) && (await Page(PathOf(storedCurrent.Id))).Contains("Harbour bulletin"), "populated current is readable by landing and episode ID");
        check((await workspace.ReadAsync()).Generation == generation, "populated current reads cause no workspace commits");
        var reading = await new PublicEpisodeReader(workspace).OpenAsync();
        var firstPart = await reading.CurrentAsync();
        await episodes.AirCurrentAsync(await episodes.GetCurrentAsync());
        check(firstPart.Episode?.Id == storedCurrent.Id && !(await reading.HistoryAsync()).Any(e => e.Id == storedCurrent.Id),
            "a rollover during a visitor read cannot list the displayed current edition a second time as history");
        check((await Page("/episodes")).Contains(PathOf(storedCurrent.Id)), "a new visitor read sees the rolled-over edition in history");
        return edition.Id;
    }

    internal static async Task CheckReadOnly(Func<string, HttpMethod?, Task<HttpResponseMessage>> send, string editionPath, Action<bool, string> check)
    {
        foreach (var path in new[] { "/episodes", editionPath, editionPath + "/report", "/episodes/cards.css" })
            foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
            {
                using var result = await send(path, method);
                check(result.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Redirect
                    && result.Headers.Location?.OriginalString != "/episodes", "no reader write handler: " + method + " " + path);
            }
    }
}
