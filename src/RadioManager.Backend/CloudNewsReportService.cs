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
        return ListenerFollowUp.Format(episode.Topics);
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
