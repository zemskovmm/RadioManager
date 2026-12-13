namespace RadioManager.Backend;

// Text-only evidence is not a duplicate decision or a complete semantic check.
public sealed record TextSearchHit(Guid? TopicId, Guid? EpisodeId, string? Title, TopicLocation? Location,
    string? EpisodeTheme, DateOnly? EpisodeDate, bool? EpisodeIsCurrent, IReadOnlyList<string> MatchedFields, int Score);
public sealed record TextSearchResults(IReadOnlyList<TextSearchHit> Hits, bool SemanticCoverageComplete = false);

public sealed record HybridSearchHit(TextSearchHit Material, double Rank, double? SemanticScore);
public sealed record HybridSearchDiagnostics(string SemanticAvailability, bool SemanticCoverageComplete,
    bool CandidatesBounded, bool QueryTruncated, int RejectedPoints, string Coverage = "Current complete coverage is unproven; inserts, edits and undiscovered material may be absent.");
public sealed record HybridSearchResults(IReadOnlyList<HybridSearchHit> Hits, HybridSearchDiagnostics Diagnostics);

public readonly record struct SearchLocationCount(int Matched, int Total);

// Counts and IDs describe the same immutable workspace snapshot. Missing locations have zero topics.
public sealed record WorkspaceSearchResults(IReadOnlySet<Guid> TopicIds, IReadOnlySet<Guid> EpisodeIds,
    IReadOnlyDictionary<SystemFolder, SearchLocationCount> FolderCounts,
    IReadOnlyDictionary<Guid, SearchLocationCount> EpisodeCounts, HybridSearchDiagnostics Diagnostics);
