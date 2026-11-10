using MySqlConnector;
using RadioManager.Backend;

static class EpisodeTests
{
    public static async Task Run(string connectionString, Action pass)
    {
        var clock = new FixedTime();
        var service = new EpisodeService(connectionString, clock);
        await using var sql = new MySqlConnection(connectionString);
        await sql.OpenAsync();
        var legacy = await service.GetAsync(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        Check(legacy is { Theme: "legacy", Aired: false, IsCurrent: false, Revision: 1 }, "legacy migration preserves history independently of flag");
        var before = await Count(sql);
        var virtuals = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => new EpisodeService(connectionString).GetCurrentAsync()));
        Check(virtuals.All(x => x.Episode is null && x.Generation == virtuals[0].Generation) && await Count(sql) == before, "virtual reads never persist Episodes");
        var observed = virtuals[0];
        var creations = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => new EpisodeService(connectionString).CreateCurrentAsync(observed.Generation)));
        Check(creations.Count(x => x.Created) == 1 && creations.Select(x => x.Episode.Id).Distinct().Count() == 1 && await Count(sql) == before + 1, "concurrent creation has one identity");
        await Conflict(() => service.AirCurrentAsync(observed)); // Original virtual observation cannot affect a materialized slot.
        var current = await service.GetCurrentAsync();
        var episode = current.Episode!;
        Check(episode is { Theme: null, BroadcastDate: null, Aired: false, IsCurrent: true }, "empty metadata");
        foreach (var theme in new string?[] { "", "manual theme", null })
        {
            episode = await service.SaveAsync(episode.Id, new(episode.Revision, null, theme, false));
            Check((await new EpisodeService(connectionString).GetAsync(episode.Id))!.Theme == theme, "distinct theme round trip");
        }
        var editResults = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            try { await service.SaveAsync(episode.Id, new(episode.Revision, new(2020, 1, 2), "winner " + i, false)); return true; }
            catch (EpisodeConflictException) { return false; }
        }));
        Check(editResults.Count(x => x) == 1, "stale concurrent metadata edits rejected");
        current = await service.GetCurrentAsync();
        before = await Count(sql);
        var airingResults = await Task.WhenAll(Enumerable.Range(0, 16).Select(async _ =>
        {
            try { return await service.AirCurrentAsync(current); }
            catch (EpisodeConflictException) { return null; }
        }));
        Check(airingResults.Count(x => x is not null) == 1 && await Count(sql) == before, "one first airing, no duplicate rows");
        var aired = airingResults.Single(x => x is not null)!.HistoricalEpisode;
        Check(aired.Id == episode.Id && !aired.IsCurrent && aired.Aired && aired.BroadcastDate == new DateOnly(2020, 1, 2), "rollover retains identity and existing date");
        var next = await new EpisodeService(connectionString).GetCurrentAsync();
        Check(next.Episode is null && next.Generation == current.Generation + 1, "durable virtual successor");
        var successor = await service.CreateCurrentAsync(next.Generation);
        await Conflict(() => service.AirCurrentAsync(current));
        await Conflict(() => service.CreateCurrentAsync(current.Generation));
        Check((await service.GetCurrentAsync()).Episode!.Id == successor.Episode.Id && !(await service.GetAsync(successor.Episode.Id))!.Aired, "stale actions never air successor");
        for (var i = 0; i < 4; i++)
        {
            aired = await service.SaveAsync(aired.Id, new(aired.Revision, aired.BroadcastDate, aired.Theme, i % 2 != 0));
            Check(!aired.IsCurrent && aired.BroadcastDate == new DateOnly(2020, 1, 2), "historical flag toggles preserve identity and date");
        }
        // Generic metadata save also performs the atomic first-airing transition.
        var savedAiring = await service.SaveAsync(successor.Episode.Id, new(successor.Episode.Revision, null, "", true));
        Check(!savedAiring.IsCurrent && savedAiring.BroadcastDate == new DateOnly(2031, 6, 7), "injected local today for missing date");
        await Conflict(() => service.SaveAsync(successor.Episode.Id, new(successor.Episode.Revision, null, null, true)));
        next = await service.GetCurrentAsync();
        before = await Count(sql);
        var emptyRaces = await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ =>
        {
            try { return await service.AirCurrentAsync(next); }
            catch (EpisodeConflictException) { return null; }
        }));
        var empty = emptyRaces.Single(x => x is not null)!;
        Check(await Count(sql) == before + 1 && empty.HistoricalEpisode is { Aired: true, IsCurrent: false, Theme: null } && empty.Current.Episode is null, "virtual empty airing persists exactly one historical identity");
        var undated = await service.CreateCurrentAsync(empty.Current.Generation);
        // Simultaneous generic save/air action against one revision also has a single winner.
        var genericRaces = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            try { return await service.SaveAsync(undated.Episode.Id, new(undated.Episode.Revision, new(2010, 1, 1), null, true)); }
            catch (EpisodeConflictException) { return null; }
        }));
        Check(genericRaces.Count(x => x is not null) == 1, "generic first-airing races have one winner");
        var undatedHistory = genericRaces.Single(x => x is not null)!;
        undatedHistory = await service.SaveAsync(undatedHistory.Id, new(undatedHistory.Revision, null, null, false));
        var list = await service.ListAsync();
        Check(list.All(x => !x.IsCurrent) && list.Count == await Count(sql), "all historical identities remain navigable independent of Aired");
        var expected = list.OrderByDescending(x => x.BroadcastDate).ThenBy(x => x.Id.ToString(), StringComparer.Ordinal).Select(x => x.Id);
        Check(list.Select(x => x.Id).SequenceEqual(expected), "reverse date order, undated last, stable UUID ties");
        Check(list.Where(x => x.BroadcastDate is null).Count() >= 2, "absent-date tie exercised");
        var last = await service.CreateCurrentAsync((await service.GetCurrentAsync()).Generation);
        Check((await service.ListAsync())[0].Id == last.Episode.Id, "current navigation first");
        await service.AirCurrentAsync(await service.GetCurrentAsync()); // Leave a virtual slot for the fresh-process assertion.
        // Repeat all migration statements after lifecycle writes: no reset of pointer/generation or revisions.
        var slotBefore = await service.GetCurrentAsync();
        await using (var delete = new MySqlCommand("DELETE FROM SchemaVersions WHERE Version=2", sql)) await delete.ExecuteNonQueryAsync();
        await SchemaMigrator.ApplyAsync(connectionString);
        Check(await service.GetCurrentAsync() == slotBefore && (await service.GetAsync(aired.Id))!.Revision == aired.Revision, "interrupted migration replay preserves lifecycle state");
        pass();
    }
    private static async Task<long> Count(MySqlConnection connection)
    {
        await using var command = new MySqlCommand("SELECT COUNT(*) FROM Episodes", connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
    private static void Check(bool condition, string name) { if (!condition) throw new InvalidOperationException("Assertion failed: " + name); }
    private static async Task Conflict(Func<Task> action)
    {
        try { await action(); } catch (EpisodeConflictException) { return; }
        throw new InvalidOperationException("Expected episode conflict.");
    }
    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2031, 6, 7, 12, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
