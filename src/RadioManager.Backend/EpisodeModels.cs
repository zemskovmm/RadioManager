namespace RadioManager.Backend;

public sealed record Episode(Guid Id, DateOnly? BroadcastDate, string? Theme, bool Aired, long Revision, bool IsCurrent);
// A null Episode represents the visible, virtual empty current episode. Generation identifies that logical slot.
public sealed record CurrentEpisode(long Generation, Episode? Episode);
public sealed record EditEpisode(long ExpectedRevision, DateOnly? BroadcastDate, string? Theme, bool Aired);
public sealed record EpisodeCreation(Episode Episode, bool Created);
public sealed record EpisodeAiring(Episode HistoricalEpisode, CurrentEpisode Current);
public sealed class EpisodeConflictException() : Exception("The episode or current slot changed. Reload before retrying.");
