using RadioManager.Storage;

namespace RadioManager.Backend;

public sealed class CloudNewsReportService(AzureWorkspace workspace) : INewsReportService
{
    internal const string WordingKey = "news-report-wording";

    public async Task<string?> GenerateAsync(Guid episodeId, CancellationToken ct = default)
    {
        var snapshot = await workspace.ReadAsync(ct);
        var episode = await CloudCompositionService.ReadEpisodeAsync(snapshot, episodeId, ct);
        if (!episode.Episode.Aired) throw new EpisodeNotAiredException();
        if (episode.Topics.Count == 0) return null;
        var headlines = new Dictionary<Guid, ReportHeadline>();
        foreach (var t in episode.Topics)
            if (await snapshot.GetAsync<ReportHeadline>(ReportHeadline.Key(t.Id), ct) is { } saved) headlines.Add(t.Id, saved);
        return ListenerFollowUp.Format(episode.Topics, headlines);
    }

    public async Task<NewsReportWording> GetWordingAsync(CancellationToken ct = default)
        => await ReadWordingAsync(await workspace.ReadAsync(ct), ct);

    private static async Task<NewsReportWording> ReadWordingAsync(WorkspaceSnapshot snapshot, CancellationToken ct)
        => await snapshot.GetAsync<NewsReportWording>(WordingKey, ct) ?? NewsReportWording.Default;

    public Task<NewsReportWording> SaveWordingAsync(NewsReportWording edit, CancellationToken ct = default)
    {
        var saved = edit.NextRevision();
        return workspace.MutateAsync(async (tx, token) =>
        {
            if ((await ReadWordingAsync(tx, token)).Revision != edit.Revision) throw new NewsReportWordingConflictException();
            tx.Set(WordingKey, saved);
            return saved;
        }, ct);
    }
}
