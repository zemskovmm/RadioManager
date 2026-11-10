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
        foreach (var (title, selected, accepted) in new[] {
            ("Alderwick opens library", opening, true),
            ("The council said it cost 2 million dollars", cost, true),
            ("Officials say it may serve 5,000 residents; estimate not confirmed", estimate, true),
            ("Alderwick opens library for community benefit", opening, false),
            ("Alderwick closes library", opening, false),
            ("Library opens in Alderwick at $2 million cost; it may serve 5,000 residents, estimate not confirmed", original, false),
            ("Library cost $2 million", cost, false), // observed live candidate loses attribution and adds currency specificity
            ("The council said it cost $2 million", cost, false),
            ("The council said it cost 2 million US dollars", cost, false),
            ("The council said it cost 3 million dollars", cost, false),
            ("The council said it cost 2 billion dollars", cost, false),
            ("The council said it cost 2 dollars", cost, false),
            ("It cost 2 million dollars", cost, false),
            ("Officials say it will serve 5,000 residents", estimate, false),
            ("Officials say it may serve 5,000 residents", estimate, false),
            ("Officials say it may serve 5,000 residents; estimate confirmed", estimate, false) })
        {
            await Exercise(title, selected, accepted);
        }
        await Exercise("Alderwick opens library", opening, false, semanticDisagreement: true);
        // A lexically plausible changed relationship still needs independent semantic review.
        await Exercise("Tuesday opens Alderwick library", opening, false, semanticDisagreement: true);
        pass("source-bound headline MySQL: short opening omits unrelated cost/uncertain estimate; attributed estimate succeeds; observed $ candidate, specificity, scale, attribution, negation, purpose and event changes rejected; independent semantic disagreement blocks publication");

        foreach (var corruption in new[] { "missing", "unknown", "duplicate", "null", "fabricated", "legacy", "wrongtype", "other-source" })
            await Exercise("Alderwick opens library", opening, false, corruption: corruption);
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
            Check(result.PublishedTopic is not null && LivePreparationSmoke.HasExpectedCorrection(persisted.FinalContent)
                && !LivePreparationSmoke.HasExpectedCorrection(LivePreparationSmoke.CorrectionOriginal)
                && persisted.OriginalContent == LivePreparationSmoke.CorrectionOriginal && persisted.Title == "Bridge opening"
                && !handler.Calls.ContainsKey("Headline") && handler.Calls["Fidelity"] == 1, "actual correction smoke requires expected clean prose, retains original and human title");
        }
        pass("controlled correction smoke article actually fixes councel/say/open; unchanged erroneous input fails expected-wording assertion; MySQL originals and human title exact");

        async Task Exercise(string title, string selection, bool accepted, bool semanticDisagreement = false, string? corruption = null)
        {
            var topic = (await topics.CreateAsync(new(original, null, "", "headline claims"))).Topic;
            var attempt = (await processing.TryClaimAsync(topic.Id, TimeSpan.FromSeconds(30)))!;
            using var handler = new ControlledModel { Override = (step, data) => {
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
                ? result.PublishedTopic is not null && saved.Title == title && saved.Location.Folder == SystemFolder.Inbox && handler.Calls["Fidelity"] == 1
                : result.Error == ProcessingError.InvalidResult && saved.Title is null && saved.FinalContent == "" && saved.Location.Folder == SystemFolder.ParsingErrors), title + ": " + corruption);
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
