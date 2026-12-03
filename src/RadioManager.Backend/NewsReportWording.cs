namespace RadioManager.Backend;

public interface INewsReportService
{
    Task<NewsReportWording> GetWordingAsync(CancellationToken ct = default);
    Task<NewsReportWording> SaveWordingAsync(NewsReportWording edit, CancellationToken ct = default);
    Task<string?> GenerateAsync(Guid episodeId, CancellationToken ct = default);
}

public sealed record NewsReportWording(string Opening, string Closing, long Revision)
{
    public const int MaxLength = 4000;
    public static NewsReportWording Default { get; } = new(
        "Thank you to everyone who listened and took part in the show. Here’s what we covered.",
        "Thanks again for joining us. Until next time!", 0);

    internal bool IsValid => Opening is { Length: <= MaxLength } && Closing is { Length: <= MaxLength } && Revision >= 0;
    internal NewsReportWording NextRevision()
    {
        if (!IsValid) throw new ArgumentException("Invalid news report wording.");
        return this with { Revision = checked(Revision + 1) };
    }
}

internal static class ListenerFollowUp
{
    internal static string Format(IReadOnlyList<Topic> topics, IReadOnlyDictionary<Guid, ReportHeadline> headlines)
    {
        var needsTitle = new List<int>();
        for (var i = 0; i < topics.Count; i++)
        {
            var topic = topics[i];
            // Nonempty legacy (or rewritten formerly private) titles don't establish public provenance.
            if (headlines.GetValueOrDefault(topic.Id) is not { IncludeTitle: true } headline || !headline.Matches(topic))
                needsTitle.Add(i + 1);
        }
        if (needsTitle.Count != 0) throw new ReportTitlesNeededException(needsTitle, topics.Count);

        return string.Join('\n', topics.Select(topic =>
        {
            var title = topic.Title!.Trim().ReplaceLineEndings(" ");
            var link = ReportArticleLink.Find(topic);
            return link is null ? "• " + title : "• " + title + " — " + link;
        }));
    }
}

public sealed class EpisodeNotAiredException() : InvalidOperationException("This episode is not marked aired.");
public sealed class ReportTitlesNeededException : InvalidOperationException
{
    internal ReportTitlesNeededException(IReadOnlyList<int> positions, int storyCount) : base(
        $"No report generated. No public headline is recorded for {AffectedStories(positions, storyCount)}. " +
        "A title shown in the console may be private or may have no record that it can be shared.") { }

    private static string AffectedStories(IReadOnlyList<int> positions, int storyCount) =>
        positions.Count == storyCount && storyCount > 1 ? $"any of the {storyCount} stories in this episode"
        : $"{(positions.Count == 1 ? "story" : "stories")} {string.Join(", ", positions)} (in episode order)";
}
public sealed class NewsReportWordingConflictException() : Exception("Report wording changed elsewhere. Reload before saving.");
