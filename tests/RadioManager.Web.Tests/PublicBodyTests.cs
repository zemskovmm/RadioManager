using RadioManager.Backend;
using RadioManager.Storage;

internal static class PublicBodyTests
{
    private const string Article = "https://gazette.example.com/news/harbour";
    private const string Briefing = "https://desk.example.org/edition/briefing";

    internal static async Task RunAsync(AzureWorkspace workspace)
    {
        var id = Guid.NewGuid();
        var examples = Examples().ToArray();
        var stories = examples.Select((e, i) => new Topic(Guid.NewGuid(), e.Original, $"Bulletin {i}", e.Saved,
            "private source", null, 1, new(null, id, i), [])).ToArray();
        await workspace.MutateAsync((tx, _) =>
        {
            tx.Set(CloudRecords.EpisodeKey(id), new CloudEpisodeRecord(id, null, "Public body fixture", true, 1));
            foreach (var story in stories) CloudRecords.SetTopic(tx, story);
            return Task.FromResult(true);
        });
        var reader = await new PublicEpisodeReader(workspace).OpenAsync();
        var projected = (await reader.EpisodeAsync(id))!.Stories.ToDictionary(s => s.Id);
        if (projected.Count != stories.Length) throw new InvalidOperationException("Public body fixture lost stories.");
        var report = (await new CloudNewsReportService(workspace).GenerateAsync(id))!.Split('\n');
        if (report.Length != stories.Length) throw new InvalidOperationException("Incomplete listener report.");
        var failures = new List<string>();
        for (var i = 0; i < examples.Length; i++)
        {
            var actual = projected[stories[i].Id];
            if (examples[i].PublicBody != actual.Body) failures.Add("Body: " + examples[i].Label);
            if (!examples[i].Links.SequenceEqual(actual.ArticleLinks)) failures.Add("Links: " + examples[i].Label);
            var links = examples[i].Links;
            if (report[i] != "• " + stories[i].Title + (links.Length == 0 ? "" : " — " + string.Join(' ', links)))
                failures.Add("Report: " + examples[i].Label);
        }
        if (failures.Count != 0) throw new InvalidOperationException("Public projection mismatch:\n" + string.Join('\n', failures));
        Console.WriteLine($"PASS public body and article-link contracts ({examples.Length} persisted stories).");
    }

    private sealed record Example(string Label, string Original, string Saved, string? PublicBody, string[] Links);

    private static IEnumerable<Example> Examples()
    {
        const string story = "## Harbour update\r\n\r\n> “El ferry volverá”, dijo Ana.\r\n\r\n" +
            "- **Friday:** provisional.\r\n- [Read the bulletin](" + Article + ").\r\nLast line.  \r\n";
        yield return new("safe Markdown, quotation, citation and final line", $"Private: {Briefing}", story, story, [Article]);
        const string figures = "> The U.S. market rose 3.5%, closing at $4.20 a share.";
        yield return new("a quotation with ordinary figures is not a bare host", "Private original-only text.", figures, figures, []);
        const string ordinary = "The cost was 4.20 euros. The split was 50/50; @nightdesk described the delay.";
        yield return new("ordinary decimals, ratios and prose mentions survive in saved news", "Unrelated intake", ordinary, ordinary, []);
        const string fares = "The return fare ($4.20) rose slightly (up 3.5%).";
        yield return new("parenthesized fares and figures survive verbatim", Article, fares, fares, [Article]);
        yield return new("a fare does not authorize an unlisted timetable address", Article, fares + " Timetables (ferry.example.org).", null, [Article]);
        const string styled = "Fares rose **3.5%**, to (_$4.20_). The old split was ~~50/50~~.";
        yield return new("ordinary Markdown figures survive verbatim", Article, styled, styled, [Article]);
        foreach (var destination in new[] { "**3.5**.example.org", "**3.5%**/crew", "**127.0.0.1**", "notebook.example.org" })
            yield return new("styled figures never authorize an unlisted destination: " + destination, Article, styled + " See " + destination, null, [Article]);
        const string sameDestination = "Read [the bulletin](https://GAZETTE.example.com:443/news/harbour).";
        yield return new("the raw body never prints an unapproved spelling of a vetted article", Article, sameDestination, null, [Article]);
        const string repo = "https://github.com/radio-fixture/story-source";
        yield return new("a clean public repository link does not declassify literal attribution in the body", repo, repo + "?utm_source=weekly_digest", null, [repo]);
        yield return new("a private heading with no URL withholds even the opening", Article,
            "An innocuous lead.\n\n## **Presenter notes**\nA private rehearsal cue.", null, [Article]);
        foreach (var note in new[] { "> ## **Presenter notes**\n> Rehearsal at ten.", "- Call sheet\nMeet the producer at ten.",
            "“Off-air: rehearse at ten.”", "`Producer only: rehearse at ten.`", "**Presenter**  **notes:** rehearsal cue" })
            yield return new("formatting does not declassify a note: " + note, Article, "Public lead.\n\n" + note, null, [Article]);

        foreach (var caption in new[] { "Producer notes", "**Presenter** **note**", "Bulletin — **off-air:** rehearsal cue" })
            yield return new("a marked citation vetoes its own destination, not a neighbouring citation: " + caption, Briefing,
                $"[{caption}]({Briefing}) and [Public bulletin]({Article})", null, [Article]);
        foreach (var marked in new[] { $"> [Producer notes]({Briefing})", $"`[Presenter note]({Briefing})`" })
            yield return new("a quoted or code-formatted private caption still vetoes a copied URL", marked + "\n" + Article,
                $"Read [the rehearsal]({Briefing}).", null, [Article]);
        yield return new("a producer heading vetoes even a copy in the other field", $"{Article}\n### **Producer notes**\n{Briefing}",
            $"Read [the rehearsal]({Briefing}).", null, [Article]);
        yield return new("a standalone producer label followed by its URL remains a private citation", $"{Briefing}\n{Article}",
            $"**Producer notes** <{Briefing}>", null, [Article]);
        const string ordinaryNotes = "The presenter notes that the ferry went off air. Read [a history of producer notes](" + Briefing + ").";
        yield return new("ordinary mentions do not designate a private note", "", ordinaryNotes, ordinaryNotes, [Briefing]);


        yield return new("blank never falls back to original", "Original-only prose.", " \t\r\n", null, []);
        var privateLiteral = Briefing + "_(winter)!";
        var appended = WebSourceService.ExtractLinks(privateLiteral).Single();
        yield return new("an intake-normalized off-air URL is still private", $"{Article}\nOff-air: [desk](<{privateLiteral}>)",
            $"A plausible story.\n\n{appended}", null, [Article]);
        yield return new("a fenced presenter briefing stays private when its link is copied into the story",
            $"```text\nPresenter notes\n{privateLiteral}\n```\n{Article}", $"The ferry returns on Friday.\n\n{appended}", null, [Article]);
        // A report ignores examples in code and HTML. Their private meaning still vetoes a copy in the body.
        foreach (var marked in new[] { $"Off-air: `{privateLiteral}`", $"## Presenter notes\n<a href='{privateLiteral}'>desk</a>" })
            yield return new("a marked original vetoes the copied destination even in markup", marked, $"A plausible story.\n\n{appended}", null, []);
        var apostrophe = Briefing + "-O'Reilly";
        yield return new("an apostrophe inside a marked destination is not a closing quote", $"Off-air: `{apostrophe}`", $"[Bulletin](<{apostrophe}>)", null, []);
        yield return new("a marked scheme-relative source is not public under HTTPS", "Off-air: [desk](//desk.example.org/edition/briefing)",
            $"[Bulletin]({Briefing})", null, []);
        yield return new("a quoted presenter-notes heading can never publish the private citation that follows", Article,
            $"Opening.\n\n> ## Presenter notes\n[Briefing]({Briefing})", null, [Article]);
        yield return new("a presenter-notes heading copied as HTML cannot publish its briefing URL", $"<h2>Presenter notes</h2>\n<a href='{Briefing}'>Rehearsal</a>",
            $"An otherwise public opening.\n\n{Briefing}", null, []);
        yield return new("a different private original URL does not veto this story", $"Source: {Article}\nOff-air: `{Briefing}`", story, story, [Article]);
        yield return new("a marked destination in the body also vetoes the submitted link", $"{Article}\n{Briefing}",
            $"Read the update. [Private]({Briefing})", null, [Article]);
        const string citation = "https://news.ycombinator.com/item?id=42";
        const string quoted = "> The bulletin cited the archive.\n\nSources: <" + citation + ">\nThe same article: " + citation + "!";
        yield return new("vetted public article IDs survive quotes and sentence punctuation", citation, quoted, quoted, [citation]);

        foreach (var path in new[] { Article + "/" + Briefing, Article + "/private/../update" })
            yield return new("a vetted host cannot hide another destination or a discarded path", "", $"[Bulletin]({path})", null, []);

        foreach (var destination in new[] {
            "[desk](../crew)", "[desk](roster)", "[desk](12345)", "[desk][guest]\n[guest]: #crew", "![photo](image)",
            "```\n" + Briefing + "\n```", "> " + Briefing, "Open `mailto:desk`.", "See tg:resolve.", "Open //127.1/roster.",
            "See 127.0.0.1:8000", "[numeric](http://2130706433/roster)", "Open /topics/fixture/attachments/fixture.",
            "<a href='roster'>Desk</a>", $"[Archive]({Article}?token=fixture)", $"[Label {Briefing}]({Article})",
            $"[Label\\](hidden {Briefing}]({Article})", "See ?draft=crew", "See #desk-roster", "`url(crew)`",
            "Encoded path: &#47;desk&#47;roster", "Encoded path: %2Fdesk%2Froster", "`href='crew'`", "Host: ::1", "Server: 2130706433:8000" })
            yield return new("unvetted or ambiguous destination: " + destination, Article, "An ordinary opening.\n" + destination, null, [Article]);
    }
}
