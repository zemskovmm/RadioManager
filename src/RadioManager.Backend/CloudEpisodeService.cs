using RadioManager.Storage;

namespace RadioManager.Backend;

public sealed class CloudEpisodeService(AzureWorkspace workspace, TimeProvider? timeProvider = null) : IEpisodeService
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<CurrentEpisode> GetCurrentAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await workspace.ReadAsync(cancellationToken);
        var slot = await CloudRecords.CurrentAsync(snapshot, cancellationToken);
        return new(slot.Generation, slot.EpisodeId is Guid id ? await CloudRecords.EpisodeAsync(snapshot, id, cancellationToken) : null);
    }

    public async Task<Episode?> GetAsync(Guid id, CancellationToken cancellationToken = default)
        => await CloudRecords.EpisodeAsync(await workspace.ReadAsync(cancellationToken), id, cancellationToken);

    public async Task<IReadOnlyList<Episode>> ListAsync(CancellationToken cancellationToken = default)
        => await ListAsync(await workspace.ReadAsync(cancellationToken), cancellationToken);

    internal static async Task<IReadOnlyList<Episode>> ListAsync(WorkspaceSnapshot snapshot, CancellationToken cancellationToken)
    {
        var current = await CloudRecords.CurrentAsync(snapshot, cancellationToken);
        var episodes = await snapshot.ListAsync<CloudEpisodeRecord>("episode:", cancellationToken);
        return episodes.Select(e => new Episode(e.Id, e.BroadcastDate, e.Theme, e.Aired, e.Revision, current.EpisodeId == e.Id))
            .OrderByDescending(e => e.IsCurrent).ThenByDescending(e => e.BroadcastDate).ThenBy(e => e.Id.ToString("D"), StringComparer.Ordinal).ToArray();
    }

    public Task<EpisodeCreation> CreateCurrentAsync(long expectedGeneration, CancellationToken cancellationToken = default)
        => workspace.MutateAsync(async (tx, ct) =>
        {
            var slot = await CloudRecords.CurrentAsync(tx, ct);
            if (slot.Generation != expectedGeneration) throw new EpisodeConflictException();
            if (slot.EpisodeId is Guid id)
                return new EpisodeCreation(await CloudRecords.EpisodeAsync(tx, id, ct) ?? throw new InvalidDataException("Current Episode is missing."), false);
            return new EpisodeCreation(InsertCurrent(tx, slot), true);
        }, cancellationToken);

    public Task<Episode> SaveVirtualCurrentAsync(CurrentEpisode observed, DateOnly? date, string? theme, bool aired, CancellationToken cancellationToken = default)
        => workspace.MutateAsync(async (tx, ct) =>
        {
            var slot = await CloudRecords.CurrentAsync(tx, ct);
            if (observed.Episode is not null || slot.Generation != observed.Generation || slot.EpisodeId is not null) throw new EpisodeConflictException();
            var episode = InsertCurrent(tx, slot);
            return Save(tx, episode, new(episode.Revision, date, theme, aired), slot);
        }, cancellationToken);

    public Task<Episode> SaveAsync(Guid id, EditEpisode edit, CancellationToken cancellationToken = default)
        => workspace.MutateAsync(async (tx, ct) =>
        {
            var slot = await CloudRecords.CurrentAsync(tx, ct);
            var episode = await CloudRecords.EpisodeAsync(tx, id, ct) ?? throw new KeyNotFoundException("Episode not found.");
            if (episode.Revision != edit.ExpectedRevision) throw new EpisodeConflictException();
            return Save(tx, episode, edit, slot);
        }, cancellationToken);

    public Task<EpisodeAiring> AirCurrentAsync(CurrentEpisode observed, CancellationToken cancellationToken = default)
        => workspace.MutateAsync(async (tx, ct) =>
        {
            var slot = await CloudRecords.CurrentAsync(tx, ct);
            if (slot.Generation != observed.Generation || slot.EpisodeId != observed.Episode?.Id) throw new EpisodeConflictException();
            var episode = slot.EpisodeId is Guid id
                ? await CloudRecords.EpisodeAsync(tx, id, ct) ?? throw new InvalidDataException("Current Episode is missing.")
                : InsertCurrent(tx, slot);
            if (observed.Episode is not null && episode.Revision != observed.Episode.Revision) throw new EpisodeConflictException();
            var saved = Save(tx, episode, new(episode.Revision, episode.BroadcastDate, episode.Theme, true), slot);
            return new EpisodeAiring(saved, new(checked(slot.Generation + 1), null));
        }, cancellationToken);

    private Episode Save(WorkspaceTransaction tx, Episode episode, EditEpisode edit, CloudCurrentRecord slot)
    {
        var date = edit.BroadcastDate;
        if (edit.Aired && date is null) date = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        // InsertCurrent can materialize the observed virtual slot in this transaction.
        var current = episode.IsCurrent;
        var saved = new Episode(episode.Id, date, edit.Theme, edit.Aired, checked(episode.Revision + 1), current && !edit.Aired);
        tx.Set(CloudRecords.EpisodeKey(episode.Id), new CloudEpisodeRecord(saved.Id, saved.BroadcastDate, saved.Theme, saved.Aired, saved.Revision));
        if (current && edit.Aired) tx.Set("current", new CloudCurrentRecord(checked(slot.Generation + 1), null));
        return saved;
    }

    internal static Episode InsertCurrent(WorkspaceTransaction tx, CloudCurrentRecord slot)
    {
        if (slot.EpisodeId is not null) throw new InvalidOperationException("The current slot is already persisted.");
        var id = Guid.NewGuid();
        tx.Set(CloudRecords.EpisodeKey(id), new CloudEpisodeRecord(id, null, null, false, 1));
        tx.Set("current", slot with { EpisodeId = id });
        return new(id, null, null, false, 1, true);
    }

    internal static async Task BumpAsync(WorkspaceTransaction tx, Guid id, CancellationToken ct)
    {
        var episode = await tx.GetAsync<CloudEpisodeRecord>(CloudRecords.EpisodeKey(id), ct) ?? throw new InvalidDataException("Topic Episode is missing.");
        tx.Set(CloudRecords.EpisodeKey(id), episode with { Revision = checked(episode.Revision + 1) });
    }
}
