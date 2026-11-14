namespace RadioManager.Backend;

public enum NewsResearchStatus { Completed, Unavailable }

// These are candidate public source URLs, not proof that the submitted claim is true.
public sealed record NewsResearchReference(string Title, Uri Url);
public sealed record NewsResearchResult(NewsResearchStatus Status, IReadOnlyList<Uri> Sources,
    string? Summary = null, IReadOnlyList<NewsResearchReference>? References = null);

public interface INewsResearch
{
    string Identity { get; }
    Task<NewsResearchResult> ResearchAsync(string lead, CancellationToken cancellationToken);
}
