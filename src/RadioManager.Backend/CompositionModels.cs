namespace RadioManager.Backend;

public sealed record EpisodeContents(Episode Episode, IReadOnlyList<Topic> Topics);
public sealed record CurrentEpisodeContents(CurrentEpisode Current, IReadOnlyList<Topic> Topics);
public sealed record FolderOverview(IReadOnlyDictionary<SystemFolder, int> Counts, IReadOnlyList<Topic> SelectedTopics);
public sealed class ProcessingEntryProhibitedException() : Exception("Clear FinalContent explicitly with regeneration before processing.");
