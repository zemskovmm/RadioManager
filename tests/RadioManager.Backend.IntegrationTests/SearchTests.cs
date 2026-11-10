using MySqlConnector;
using RadioManager.Backend;

static class SearchTests
{
    public static async Task Run(string connectionString, string root, Action<string> pass)
    {
        var topics = new TopicService(connectionString, new ManagedAttachmentStore(root));
        var search = new TextSearchService(connectionString);
        await using var sql = new MySqlConnection(connectionString); await sql.OpenAsync();
        var ids = new List<Guid>();
        string[] folders = ["Raw Input", "AI Processing", "Inbox", "Review", "Duplicates", "Parsing Errors"];
        foreach (var folder in folders)
        {
            var t = (await topics.CreateAsync(new("needle original café", "needle title", "needle prepared", "needle source"))).Topic;
            ids.Add(t.Id);
            await using var move = new MySqlCommand("UPDATE TopicLocations SET Folder=@folder WHERE TopicId=@id", sql);
            move.Parameters.AddWithValue("folder", folder); move.Parameters.AddWithValue("id", t.Id.ToString()); await move.ExecuteNonQueryAsync();
        }
        var results = await search.SearchAsync("needle", 100);
        Check(ids.All(id => results.Hits.Any(h => h.TopicId == id)), "all folders");
        Check(results.Hits.Where(h => ids.Contains(h.TopicId ?? Guid.Empty)).All(h => h.MatchedFields.Contains("original") && h.MatchedFields.Contains("prepared") && h.MatchedFields.Contains("source") && h.MatchedFields.Contains("title")), "field evidence");
        Check((await search.SearchAsync("café")).Hits.Any(h => ids.Contains(h.TopicId ?? Guid.Empty)), "unicode");
        Check((await search.SearchAsync("%_!")).Hits.Count == 0, "punctuation");
        var first = await search.SearchAsync("needle", 2); var again = await search.SearchAsync("needle", 2);
        Check(first.Hits.Select(h => h.TopicId).SequenceEqual(again.Hits.Select(h => h.TopicId)) && first.Hits.Count == 2, "bounded deterministic");
        Check(!(await search.SimilarityCandidatesAsync(ids[0])).Hits.Any(h => h.TopicId == ids[0]), "subject exclusion");
        var before = (await topics.GetAsync(ids[0]))!;
        var saved = await topics.SaveAsync(ids[0], new(before.Revision, "changedunique", "new title", "new content"));
        await using (var move = new MySqlCommand("UPDATE TopicLocations SET Folder='Inbox' WHERE TopicId=@id", sql)) { move.Parameters.AddWithValue("id", ids[0].ToString()); await move.ExecuteNonQueryAsync(); }
        var changed = (await search.SearchAsync("changedunique")).Hits.Single(h => h.TopicId == ids[0]);
        Check(changed.Location?.Folder == SystemFolder.Inbox && !(await search.SearchAsync("prepared", 100)).Hits.Any(h => h.TopicId == ids[0]), "edits and moves reflected");
        var after = (await topics.GetAsync(ids[0]))!; Check(after.Revision == saved.Revision && after.OriginalContent == saved.OriginalContent && after.Location == changed.Location, "read only");
        var episode = Guid.NewGuid();
        await using (var insert = new MySqlCommand("INSERT INTO Episodes (Id,Theme,BroadcastDate) VALUES (@id,'uniquetheme','2031-04-17')", sql)) { insert.Parameters.AddWithValue("id", episode.ToString()); await insert.ExecuteNonQueryAsync(); }
        Check((await search.SearchAsync("uniquetheme")).Hits.Any(h => h.TopicId is null && h.EpisodeId == episode && h.EpisodeIsCurrent == false), "episode metadata");
        Check((await search.SearchAsync("2031 04 17")).Hits.Any(h => h.EpisodeId == episode), "episode date");
        await using (var move = new MySqlCommand("UPDATE TopicLocations SET Folder=NULL,EpisodeId=@episode,EpisodeOrder=0 WHERE TopicId=@id", sql)) { move.Parameters.AddWithValue("episode", episode.ToString()); move.Parameters.AddWithValue("id", ids[1].ToString()); await move.ExecuteNonQueryAsync(); }
        var historical = (await search.SearchAsync("uniquetheme")).Hits.Single(h => h.TopicId == ids[1]);
        Check(historical.Location?.EpisodeId == episode && historical.EpisodeIsCurrent == false, "historical topic location");
        var current = (await new EpisodeService(connectionString).GetCurrentAsync()).Episode!;
        await using (var move = new MySqlCommand("UPDATE TopicLocations SET Folder=NULL,EpisodeId=@episode,EpisodeOrder=9999 WHERE TopicId=@id", sql)) { move.Parameters.AddWithValue("episode", current.Id.ToString()); move.Parameters.AddWithValue("id", ids[2].ToString()); await move.ExecuteNonQueryAsync(); }
        Check((await search.SearchAsync("needle", 100)).Hits.Any(h => h.TopicId == ids[2] && h.EpisodeIsCurrent == true && h.Location?.EpisodeId == current.Id), "current topic location");
        Check(!results.SemanticCoverageComplete, "text-only coverage");
        pass("text search and fallback on MySQL");
    }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException("Search: " + message); }
}
