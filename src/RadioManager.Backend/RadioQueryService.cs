using System.Data;
using System.Text.Json;
using MySqlConnector;

namespace RadioManager.Backend;

// A closed, read-only capability contract. SQL and recipients are never model output.
public sealed record RadioQuery(string Operation, string? Text)
{
    public static RadioQuery Parse(string json)
    {
        if (json.Length is 0 or > 2048) throw new ArgumentException("Query contract rejected.");
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 });
            var fields = doc.RootElement.EnumerateObject().ToArray();
            if (fields.Length != 2 || fields.Count(f => f.Name == "operation") != 1 || fields.Count(f => f.Name == "text") != 1) throw new ArgumentException();
            var operation = doc.RootElement.GetProperty("operation").GetString();
            var text = doc.RootElement.GetProperty("text").GetString();
            if (operation is not ("search" or "locate" or "inbox_count" or "current_episode_count" or "processing_counts" or "unsupported")) throw new ArgumentException();
            if (operation is "search" or "locate")
            {
                if (string.IsNullOrWhiteSpace(text) || text.Length > 256 || text.Any(char.IsControl) || !text.Any(char.IsLetterOrDigit)) throw new ArgumentException();
            }
            else if (text is not null) throw new ArgumentException();
            return new(operation, text);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        { throw new ArgumentException("Query contract rejected."); }
    }
    public string ToJson() => JsonSerializer.Serialize(new { operation = Operation, text = Text });
}

public sealed class RadioQueryService(string connectionString, IHybridSearchService? retrieval = null) : IRadioQueryService
{
    public const string Guidance = "I can search Radio Manager material, locate a topic by title or ID, count prepared Inbox/current-episode topics, or show separate Raw Input and AI Processing counts. Please specify one of these and include search words or a topic title/ID when needed.";
    public async Task<string> AnswerAsync(RadioQuery request, CancellationToken ct = default)
    {
        // Validate callers as well as model output.
        request = RadioQuery.Parse(request.ToJson());
        if (request.Operation == "unsupported") return Guidance;
        if (request.Operation == "search")
        {
            var results = await (retrieval ?? new HybridSearchService(connectionString)).SearchAsync(request.Text!, 11, ct);
            var hits = results.Hits;
            var searchAnswer = (hits.Count == 0 ? "No matching material found." : hits.Count > 10 ? "Showing the first 10 matches; more matches exist. Narrow your request." : $"{hits.Count} matching result(s) in this bounded lookup:") +
                (hits.Count == 0 ? "" : "\n" + string.Join("\n", hits.Take(10).Select(h => Describe(h.Material))));
            var semanticAvailable = results.Diagnostics.SemanticAvailability.StartsWith("Available", StringComparison.Ordinal);
            searchAnswer += semanticAvailable ? "\nText and semantic retrieval; semantic coverage is incomplete." : "\nTextual fallback only; semantic coverage is incomplete.";
            searchAnswer += " Matches use up to eight text terms and bounded candidates; this is not an exhaustive semantic search. Similarity does not establish duplication.";
            if (results.Diagnostics.CandidatesBounded) searchAnswer += " Candidate coverage is bounded; narrow your request.";
            return Stamp(searchAnswer);
        }
        await using var c = new MySqlConnection(connectionString); await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        string answer;
        if (request.Operation == "locate")
        {
            IReadOnlyList<TextSearchHit> hits;
            if (Guid.TryParse(request.Text, out var id))
            {
                await using var cmd = new MySqlCommand("SELECT t.Title,l.Folder,l.EpisodeId,l.EpisodeOrder,e.Theme,e.BroadcastDate,COALESCE(ce.EpisodeId=e.Id,FALSE) FROM Topics t JOIN TopicLocations l ON l.TopicId=t.Id LEFT JOIN Episodes e ON e.Id=l.EpisodeId JOIN CurrentEpisode ce ON ce.Singleton=1 WHERE t.Id=@id", c, tx);
                cmd.Parameters.AddWithValue("id", id.ToString());
                await using var r = await cmd.ExecuteReaderAsync(ct);
                hits = await r.ReadAsync(ct) ? [new(id, r.IsDBNull(2) ? null : r.GetGuid(2), r.IsDBNull(0) ? null : r.GetString(0),
                    new(r.IsDBNull(1) ? null : (SystemFolder)Array.IndexOf(TopicService.FolderNames, r.GetString(1)), r.IsDBNull(2) ? null : r.GetGuid(2), r.IsDBNull(3) ? null : r.GetInt64(3)),
                    r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : DateOnly.FromDateTime(r.GetDateTime(5)), r.GetBoolean(6), [], 0)] : [];
            }
            else hits = (await new TextSearchService(connectionString).SearchSnapshotAsync(request.Text!, 11, true, c, tx, ct)).Hits;
            var lines = hits.Take(10).Select(Describe);
            answer = (hits.Count == 0 ? "No matching material found." : hits.Count > 10 ? "Showing the first 10 matches; more matches exist. Narrow your request." : $"{hits.Count} matching result(s) in this textual lookup:") +
                (hits.Count == 0 ? "" : "\n" + string.Join("\n", lines));
            if (!Guid.TryParse(request.Text, out _))
                answer += "\nTextual fallback only; semantic coverage is incomplete. Matches use up to eight search terms; this is not an exhaustive semantic search.";
        }
        else
        {
            // One statement establishes a single snapshot of every count and the logical current slot.
            await using var cmd = new MySqlCommand("SELECT (SELECT COUNT(*) FROM TopicLocations WHERE Folder='Inbox'),(SELECT COUNT(*) FROM TopicLocations WHERE Folder='Raw Input'),(SELECT COUNT(*) FROM TopicLocations WHERE Folder='AI Processing'),(SELECT COUNT(*) FROM TopicLocations l WHERE l.EpisodeId=ce.EpisodeId),ce.EpisodeId FROM CurrentEpisode ce WHERE Singleton=1", c, tx);
            await using var r = await cmd.ExecuteReaderAsync(ct); await r.ReadAsync(ct);
            answer = request.Operation switch
            {
                "inbox_count" => $"Prepared Inbox topics: {r.GetInt64(0)}.",
                "processing_counts" => $"Raw Input topics: {r.GetInt64(1)}. AI Processing topics: {r.GetInt64(2)}.",
                _ => $"Current-episode topics: {r.GetInt64(3)}." + (r.IsDBNull(4) ? " The current episode is virtual and empty." : $" Episode {r.GetGuid(4)}.")
            };
        }
        await tx.CommitAsync(ct);
        return Stamp(answer);
    }
    private static string Stamp(string answer) => "Snapshot (UTC " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + ")\n" + answer;
    private static string Describe(TextSearchHit hit)
    {
        var location = hit.EpisodeId is { } episode
            ? $"{(hit.EpisodeIsCurrent == true ? "Current" : "Historical")} episode {episode}" + (hit.EpisodeDate is { } date ? $" ({date:yyyy-MM-dd})" : "") + (string.IsNullOrWhiteSpace(hit.EpisodeTheme) ? "" : ": " + Clean(hit.EpisodeTheme, 50))
            : hit.Location?.Folder is { } folder ? TopicService.FolderNames[(int)folder] : "Unknown location";
        return (hit.TopicId is { } topic ? $"Topic {topic}: {Clean(hit.Title, 100)} — " : "Episode — ") + location;
    }
    private static string Clean(string? value, int limit)
    {
        var text = string.Concat((value ?? "Untitled news").Select(c => char.IsControl(c) ? ' ' : c));
        if (string.IsNullOrWhiteSpace(text)) return "Untitled news";
        if (text.Length <= limit) return text;
        var length = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
        return text[..length] + "…";
    }
}
