using System.Globalization;
using RadioManager.Storage;

namespace RadioManager.Backend;

public sealed class CloudRadioQueryService(AzureWorkspace workspace, IHybridSearchService? retrieval = null) : IRadioQueryService
{
    public async Task<string> AnswerAsync(RadioQuery request, CancellationToken ct = default)
    {
        request = RadioQuery.Parse(request.ToJson());
        if (request.Operation == "unsupported") return RadioQueryService.Guidance;
        if (request.Operation == "search")
        {
            var result = await (retrieval ?? new CloudSearchService(workspace)).SearchAsync(request.Text!, 11, ct);
            var answer = Summarize(result.Hits.Select(h => h.Material).ToArray(), "bounded");
            answer += result.Diagnostics.SemanticAvailability.StartsWith("Available", StringComparison.Ordinal)
                ? "\nText and semantic retrieval; semantic coverage is incomplete."
                : "\nTextual fallback only; semantic coverage is incomplete.";
            answer += " Matches use up to eight text terms and bounded candidates; this is not an exhaustive semantic search. Similarity does not establish duplication.";
            if (result.Diagnostics.CandidatesBounded) answer += " Candidate coverage is bounded; narrow your request.";
            answer += $" Archive vector bound: {CloudVectorIndex.MaximumArchiveVectors} current chunks; missing, stale or oversized material may lack semantic evidence.";
            return Stamp(answer, DateTime.UtcNow);
        }
        var snapshot = await workspace.ReadAsync(ct);
        string response;
        if (request.Operation == "locate")
        {
            IReadOnlyList<TextSearchHit> hits;
            if (Guid.TryParse(request.Text, out var id))
            {
                var material = await CloudSearchMaterial.ReadAsync(snapshot, "t:" + id.ToString("D"), null, ct);
                hits = material is null ? [] : [material.Hit];
            }
            else
            {
                var material = await CloudSearchMaterial.ReadAllAsync(snapshot, null, ct);
                hits = CloudSearchMaterial.TextHits(material, request.Text!, topicsOnly: true).Take(11).ToArray();
            }
            response = Summarize(hits, "textual");
            if (!Guid.TryParse(request.Text, out _)) response += "\nTextual fallback only; semantic coverage is incomplete. Matches use up to eight search terms; this is not an exhaustive semantic search.";
        }
        else
        {
            var current = await CloudRecords.CurrentAsync(snapshot, ct);
            var locations = await snapshot.ListAsync<CloudLocationRecord>("location:", ct);
            response = request.Operation switch
            {
                "inbox_count" => $"Prepared Inbox topics: {locations.Count(l => l.Folder == SystemFolder.Inbox)}.",
                "processing_counts" => $"Raw Input topics: {locations.Count(l => l.Folder == SystemFolder.RawInput)}. AI Processing topics: {locations.Count(l => l.Folder == SystemFolder.AiProcessing)}.",
                "current_episode_count" => $"Current-episode topics: {locations.Count(l => current.EpisodeId is not null && l.EpisodeId == current.EpisodeId)}."
                    + (current.EpisodeId is null ? " The current episode is virtual and empty." : $" Episode {current.EpisodeId}."),
                _ => throw new ArgumentException("Query contract rejected.")
            };
        }
        return Stamp(response, snapshot.UtcNow);
    }
    private static string Summarize(IReadOnlyList<TextSearchHit> hits, string kind)
        => (hits.Count == 0 ? "No matching material found." : hits.Count > 10 ? "Showing the first 10 matches; more matches exist. Narrow your request." : $"{hits.Count} matching result(s) in this {kind} lookup:")
            + (hits.Count == 0 ? "" : "\n" + string.Join('\n', hits.Take(10).Select(Describe)));
    private static string Stamp(string answer, DateTime utc) => "Snapshot (UTC " + utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + ")\n" + answer;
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
