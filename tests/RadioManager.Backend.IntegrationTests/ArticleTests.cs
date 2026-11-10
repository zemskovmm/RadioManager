using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;

static class ArticleTests
{
    const string Original = "The fictional town of Alderwick opened a library on Tuesday. The council said it cost 2 million dollars. Officials say it may serve 5,000 residents, but that estimate is not confirmed.";
    // Actual synthetic Editorial response from assessment 53; no private configuration retained.
    const string Captured = "The fictional town of Alderwick opened a new library on Tuesday. The council reported that the project cost 2 million dollars.\n\nOfficials estimate the library may serve around 5,000 residents, although this figure has not been confirmed.";
    internal static async Task Run(string cs, string root, Action<string> pass)
    {
        var sources = new[] { new PreparationSource("submission", Original) };
        var news = new ExtractedNews(Original, [Original], [], [Original], [new("submission", Original)]);
        foreach (var article in new[] {
            Original.Replace("The council said it cost 2 million dollars.", "According to the council, it cost $2 million."),
            Original.Replace("The council said", "The council reported"),
            Original.Replace("but that estimate is not confirmed", "although that estimate has not been confirmed") })
            await Exercise(Original, article, true);
        await Exercise(LivePreparationSmoke.CorrectionOriginal, LivePreparationSmoke.CorrectionExpected, true);
        foreach (var (article, reason) in new[] {
            (Captured, "Added around broadens the numerical estimate; project cost is not an established source description. The reviewer cannot establish necessary equivalent wording."),
            (Original + " The library aims to improve access.", "The source gives no purpose or community benefit for the library."),
            (Original.Replace("it cost", "construction cost"), "A reported cost does not establish a construction-only cost."),
            (Original.Replace("may serve", "will serve"), "Will strengthens the uncertain service estimate into a prediction."),
            (Original.Replace("may serve", "serves").Replace(", but that estimate is not confirmed", ""), "The candidate drops both the possibility and unconfirmed estimate qualifications."),
            (Original.Replace("not confirmed", "confirmed"), "The candidate reverses explicit negation of confirmation."),
            (Original.Replace("The council said", "Researchers proved"), "The candidate substitutes the speaker and claims proof rather than a council report."),
            (Original.Replace("opened", "closed"), "The candidate reverses the opening event into a closure.") })
        {
            // These candidates must reach independent assessment, not a lexical veto.
            SourceFidelity.Article(news, article);
            await Exercise(Original, article, false, reason);
        }
        pass("article MySQL independent review: natural attribution/currency/grammar publish; actual captured approximation/cost and purpose/uncertainty/negation/attribution/event changes reach review and remain unpublished");
        foreach (var article in new[] {
            Original.Replace("2 million", "3 million"), Original.Replace("2 million", "2 billion"),
            Original.Replace("2 million", "2"), Original.Replace("dollars", "euros"),
            Original.Replace("dollars", "US dollars"), Original.Replace("5,000", "50,000") })
        {
            Invalid(() => SourceFidelity.Article(news, article));
            // Recheck invariants on final source-aligned passages, even if a reviewer falsely
            // labels changed quantities equivalent. Structural correspondence is not approval.
            Invalid(() => SourceFidelity.Review(new([new(article, news.Evidence, "Equivalent", "Controlled deliberately false approval of changed factual quantity or unit.")], []), sources, article, null));
            await Exercise(Original, article, false, mechanical: true);
        }
        const string measured = "The pipe is 2 kilometres long and weighs 3 kilograms.";
        await Exercise(measured, "The pipe is 2 km long and weighs 3 kg.", true);
        await Exercise(measured, measured.Replace("kilometres", "miles"), false, mechanical: true);
        var measureNews = new ExtractedNews(measured, [measured], [], [], [new("submission", measured)]);
        Invalid(() => SourceFidelity.Review(new([new(measured.Replace("kilograms", "grams"), measureNews.Evidence, "Equivalent", "Controlled deliberately false approval of changed measurement units.")], []), [new("submission", measured)], measured.Replace("kilograms", "grams"), null));
        pass("article initial and aligned-passage guards reject numeric/scale/unit/currency changes; equivalent currency and measurement notation pass without treating structure as semantic approval");

        async Task Exercise(string source, string article, bool accepted, string reason = "The controlled reviewer independently finds the spelling, grammar or notation change equivalent with source attribution, quantities and uncertainty preserved.", bool mechanical = false)
        {
            var topics = new TopicService(cs, new ManagedAttachmentStore(root));
            var processing = new ProcessingService(cs);
            var item = (await topics.CreateAsync(new(source, "Human article title", "", "article regression"))).Topic;
            var attempt = (await processing.TryClaimAsync(item.Id, TimeSpan.FromSeconds(30)))!;
            using var handler = new ControlledModel { Override = (step, data) => {
                if (step == "Editorial") return JsonSerializer.Serialize(new NewsArticle(article));
                if (step != "Fidelity") return null;
                using var input = JsonDocument.Parse(data);
                var review = ControlledModel.Verification(input.RootElement);
                return JsonSerializer.Serialize(review with { Article = [review.Article[0] with { Relation = accepted ? "Equivalent" : "Unsupported", Reason = reason }] });
            } };
            using var http = new HttpClient(handler);
            var outcome = await PreparationTests.Service(cs, root, http).PrepareAsync(attempt);
            var saved = (await topics.GetAsync(item.Id))!;
            Check(saved.Id == item.Id && saved.OriginalContent == source && saved.Title == "Human article title", "identity and originals");
            Check(mechanical ? !handler.Calls.ContainsKey("Fidelity") : handler.Calls.GetValueOrDefault("Fidelity") == 1, "review boundary");
            Check(accepted ? outcome.PublishedTopic is not null && saved.FinalContent == article && saved.Location.Folder == SystemFolder.Inbox
                : outcome.Error == ProcessingError.InvalidResult && outcome.PublishedTopic is null && saved.FinalContent == "" && saved.Location.Folder == SystemFolder.ParsingErrors, "publication boundary");
            if (!accepted)
            {
                await using var sql = new MySqlConnection(cs); await sql.OpenAsync();
                await using var cmd = new MySqlCommand("SELECT COUNT(*) FROM PreparationStages WHERE TopicId=@id AND Stage='Fidelity'", sql);
                cmd.Parameters.AddWithValue("@id", item.Id.ToString());
                Check(Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 0, "rejected review never reusable");
            }
        }
    }
    static void Invalid(Action action) { try { action(); } catch (InvalidPreparationException) { return; } throw new Exception("Changed article invariant accepted"); }
    static void Check(bool valid, string label) { if (!valid) throw new Exception("Article regression failed: " + label); }
}
