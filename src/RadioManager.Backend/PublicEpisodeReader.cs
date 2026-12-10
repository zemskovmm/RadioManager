using RadioManager.Storage;

namespace RadioManager.Backend;

public sealed record VisitorEpisodeLabel(Guid Id, DateOnly? Date, string? Theme, bool Aired);
public sealed record VisitorStory(Guid Id, string Title, string? Body, DateTime? NewsDateUtc, string? Sender,
    TopicMarker? Marker, bool NeedsDemo, bool HasAttachments, IReadOnlyList<string> ArticleLinks);
public sealed record VisitorEpisode(VisitorEpisodeLabel? Episode, IReadOnlyList<VisitorStory> Stories);

// Open a fresh view per response. Rollover or a move must not split the navigation and stories
// across commits. Only episode-addressed reads are available from the pinned view.
public sealed class PublicEpisodeReader(AzureWorkspace workspace)
{
    public async Task<PublicEpisodeView> OpenAsync(CancellationToken ct = default) => new(await workspace.ReadAsync(ct));
}

public sealed class PublicEpisodeView
{
    private readonly WorkspaceSnapshot snapshot;
    internal PublicEpisodeView(WorkspaceSnapshot snapshot) => this.snapshot = snapshot;

    public async Task<VisitorEpisode> CurrentAsync(CancellationToken ct = default)
    {
        var slot = await CloudRecords.CurrentAsync(snapshot, ct);
        return slot.EpisodeId is Guid id ? await ReadStoredAsync(id, ct) : new(null, []);
    }

    public async Task<VisitorEpisode?> EpisodeAsync(Guid id, CancellationToken ct = default)
    {
        try { return await ReadStoredAsync(id, ct); }
        catch (KeyNotFoundException) { return null; }
    }

    public async Task<IReadOnlyList<VisitorEpisodeLabel>> HistoryAsync(CancellationToken ct = default) =>
        (await CloudEpisodeService.ListAsync(snapshot, ct)).Where(episode => !episode.IsCurrent).Select(Label).ToArray();

    private async Task<VisitorEpisode> ReadStoredAsync(Guid id, CancellationToken ct)
    {
        var contents = await CloudCompositionService.ReadEpisodeAsync(snapshot, id, ct);
        return Project(contents.Episode, contents.Topics);
    }

    private static VisitorEpisodeLabel Label(Episode episode) => new(episode.Id, episode.BroadcastDate, episode.Theme, episode.Aired);
    private static VisitorEpisode Project(Episode episode, IReadOnlyList<Topic> topics) => new(Label(episode), topics.Select(topic =>
    {
        var links = ReportArticleLink.FindAll(topic).ToArray();
        // Keep the story and its position, but never invent a replacement headline for a saved direction.
        var title = ReportArticleLink.IsPublicTitle(topic) ? topic.Title! : string.IsNullOrWhiteSpace(topic.Title) ? "Untitled" : "";
        return new VisitorStory(topic.Id, title,
            ReportArticleLink.PublicBody(topic.FinalContent, links), topic.NewsDateUtc, topic.SenderLabel, topic.Marker,
            topic.NeedsDemo, topic.Attachments.Count != 0, links);
    }).ToArray());
}
