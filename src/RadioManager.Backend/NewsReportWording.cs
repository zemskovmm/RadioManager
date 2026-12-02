namespace RadioManager.Backend;

public interface INewsReportService
{
    Task<NewsReportWording> GetWordingAsync(CancellationToken ct = default);
    Task<NewsReportWording> SaveWordingAsync(NewsReportWording edit, CancellationToken ct = default);
    Task<string?> GenerateAsync(Guid episodeId, CancellationToken ct = default, IReadOnlyDictionary<Guid, ReportHeadlineChoice>? reviewed = null);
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

    internal string? Format(EpisodeContents contents, IReadOnlyDictionary<Guid, ReportHeadline>? headlines = null, IReadOnlyDictionary<Guid, ReportHeadlineChoice>? reviewed = null)
    {
        if (!contents.Episode.Aired) throw new EpisodeNotAiredException();
        var stories = contents.Topics.Select((t, i) => Story(t, i + 1, headlines?.GetValueOrDefault(t.Id), reviewed?.GetValueOrDefault(t.Id))).Where(s => s.Length > 0).ToArray();
        return stories.Length == 0 ? null : string.Join("\n\n", stories.Prepend(Opening).Append(Closing).Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    private static string Story(Topic topic, int position, ReportHeadline? headline, ReportHeadlineChoice? choice)
    {
        const string unverified = "Supporting details could not be verified.";
        var title = topic.Title?.Trim() ?? "";
        var text = topic.FinalContent.ReplaceLineEndings("\n").Trim();
        var known = headline?.Matches(topic) == true ? headline : null;
        var include = known?.IncludeTitle;
        if (TextPreparationService.IsSubmissionOnly(text)) return (include == true ? title + "\n" : "") + unverified;
        // Only the presenter can decide what to leave out. Keep the saved public lead and
        // its attribution intact; a character or sentence cutoff can reverse its meaning.
        var lines = text.Split('\n');
        var notes = Array.FindIndex(lines, line => line.Trim().Equals("## Presenter notes", StringComparison.OrdinalIgnoreCase));
        if (notes >= 0)
        {
            // Ambiguous boundaries: ask for an edit rather than leaking an aside or dropping a source.
            if (lines.Skip(notes + 1).Select(line => line.Trim()).Any(line => line.StartsWith("# ") || line.StartsWith("## ") || line == ResearchReferences.FooterHeading.Trim() || WebSourceService.ExtractLinks(line).Count != 0))
                throw new ReportSummaryNeededException(position);
            text = string.Join('\n', lines[..notes]).TrimEnd();
        }
        var references = text.IndexOf(ResearchReferences.FooterHeading, StringComparison.Ordinal);
        var prose = references < 0 ? text : text[..references];
        var body = prose.StartsWith(ResearchReferences.SummaryHeading, StringComparison.Ordinal) ? prose[ResearchReferences.SummaryHeading.Length..] : prose;
        if (body.Length > SourceFidelity.MaxSummaryProse && SourceFidelity.SummaryProse(body, allowCitationLinks: true).Length > SourceFidelity.MaxSummaryProse)
            throw new ReportSummaryNeededException(position);
        // A saved summary can repeat the title. Decide what may appear before deduplicating it.
        var hadSummary = text.Length > 0;
        if (headline is { IncludeTitle: false })
        {
            var excluded = known is not null ? title : headline.MatchesTitle(topic.OriginalContent) ? topic.OriginalContent.Trim() : null;
            text = WithoutHeadline(text, headline.MatchesTitle, excluded, position);
        }
        var decision = choice?.Revision == topic.Revision ? choice : null;
        include ??= decision?.Include;
        // A private heading can be paraphrased or reformatted anywhere in the summary.
        // Only a presenter who reviewed this revision can release its remaining text.
        var uncertain = headline is { IncludeTitle: false } || (known is null && title.Length != 0);
        var reviewSummary = uncertain && text.Length != 0 && decision?.SummaryReviewed != true;
        if (reviewSummary || (title.Length != 0 && include is null))
            throw new ReportHeadlineReviewException(topic.Id, topic.Revision, position, known?.IncludeTitle == false ? "" : title, reviewSummary ? text : null);
        if (known is null && include == false && title.Length != 0)
            text = WithoutHeadline(text, line => line == title, title, position);
        if (title.Length != 0 && include == true && text != title && !text.StartsWith(title + "\n", StringComparison.Ordinal))
            return text.Length == 0 ? title : title + "\n" + text;
        return text.Length == 0 && (hadSummary || title.Length != 0) ? unverified : text;
    }

    private static string WithoutHeadline(string text, Func<string, bool> matches, string? excluded, int position)
    {
        var lines = text.Split('\n');
        var first = lines[0].Trim();
        if (matches(first))
        {
            excluded ??= first;
            text = text[lines[0].Length..].TrimStart('\n');
        }
        // Only a standalone heading can be removed without interpreting the remaining prose.
        // An embedded repeat may be part of a caveat or a citation: ask for an edit instead.
        if (text.Split('\n').Any(line => matches(line.Trim())) || excluded is { Length: > 0 } && text.Contains(excluded, StringComparison.OrdinalIgnoreCase))
            throw new ReportSummaryNeededException(position, "contains an excluded headline within its summary");
        return text;
    }
}

public sealed class EpisodeNotAiredException() : InvalidOperationException("This episode is not marked aired.");
public sealed record ReportHeadlineChoice(long Revision, bool Include, bool SummaryReviewed = false);
public sealed class ReportHeadlineReviewException(Guid topicId, long revision, int position, string headline, string? summaryForReview = null) : Exception(summaryForReview is null
    ? $"Story {position}: decide whether this headline is suitable for listeners."
    : $"Story {position}: check the full summary for off-air details before using it, or cancel and edit the story.")
{
    public Guid TopicId { get; } = topicId;
    public long Revision { get; } = revision;
    public string Headline { get; } = headline;
    public string? SummaryForReview { get; } = summaryForReview;
}
public sealed class ReportSummaryNeededException(int position, string reason = "needs a short listener summary") : InvalidOperationException($"Story {position} {reason}. Edit its saved text, keeping its qualifications and sources, then generate again.");
public sealed class NewsReportWordingConflictException() : Exception("Report wording changed elsewhere. Reload before saving.");
