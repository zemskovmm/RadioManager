using RadioManager.Backend;

internal static class TeamAccessStoreTests
{
    internal static readonly TeamAccess Bootstrap = new(["owner@example.test", "second@example.test", "OWNER@example.test"],
        new() { [42] = "Configured", [84] = "Other" });

    internal static async Task RunAsync(Func<TeamAccess, ITeamAccessStore> open, Action<bool, string> check)
    {
        const string owner = "owner@example.test", second = "second@example.test", added = "added@example.test";
        var editor = open(Bootstrap);
        var telegramOnly = open(new([], Bootstrap.TelegramUsers));
        var bootstrap = await editor.ReadAsync();
        check(bootstrap.Emails.Length == 2 && bootstrap.Approves("OWNER@example.test") && !bootstrap.Approves(null)
            && !bootstrap.Approves("Owner <owner@example.test>") && bootstrap.TelegramUsers.Count == 2,
            "seed membership is explicit and email identities are case-insensitive");
        await Reject<UnauthorizedAccessException>(() => editor.ChangeAsync("outsider@example.test", "web", added, null, true));
        check(!(await editor.ReadAsync()).Approves(added), "an unapproved actor cannot make the first grant");
        await editor.ChangeAsync("OWNER@example.test", "web", added, null, true);
        check((await telegramOnly.ReadAsync()).TelegramUsers.OrderBy(x => x.Key).SequenceEqual(bootstrap.TelegramUsers.OrderBy(x => x.Key)),
            "first web edit preserves independent configured Telegram access for a partial reader");
        await open(Bootstrap).ChangeAsync(added, "telegram", "4567890123", "Person._@-1", true);
        check((await telegramOnly.ReadAsync()).TelegramUsers.GetValueOrDefault(4567890123) == "Person._@-1",
            "a new web member can grant Telegram access with a 64-bit ID across store instances");
        await Reject<InvalidOperationException>(() => editor.ChangeAsync(added, "telegram", "42", "Reassigned", true));
        await Reject<InvalidOperationException>(() => editor.ChangeAsync(added, "telegram", "4567890123", "Reassigned", true));
        check((await telegramOnly.ReadAsync()).TelegramUsers[42] == "Configured" && (await telegramOnly.ReadAsync()).TelegramUsers[4567890123] == "Person._@-1",
            "neither configured nor newly granted Telegram IDs can be silently remapped");
        await open(new(Bootstrap.Emails, [])).ChangeAsync(added, "telegram", "42", null, false);
        check(!(await telegramOnly.ReadAsync()).TelegramUsers.ContainsKey(42) && (await editor.ReadAsync()).Approves(added),
            "Telegram revocation persists as a tombstone even when the writer did not seed that identity");
        await editor.ChangeAsync(added, "telegram", "42", "ExplicitReplacement", true);
        check((await telegramOnly.ReadAsync()).TelegramUsers.GetValueOrDefault(42) == "ExplicitReplacement",
            "an explicitly revoked Telegram ID can be granted again");
        await editor.ChangeAsync(added, "web", "SECOND@example.test", null, false);
        await Reject<UnauthorizedAccessException>(() => open(Bootstrap).ChangeAsync(second, "telegram", "42", null, false));
        var reopened = await open(Bootstrap).ReadAsync();
        check(!reopened.Approves(second) && reopened.TelegramUsers[42] == "ExplicitReplacement" && reopened.TelegramUsers[84] == "Other",
            "a revoked configured web actor cannot edit through stale credentials and Telegram stays independent");
        check((await open(new([], [])).ReadAsync()).Approves(added) && !(await open(new([], [])).ReadAsync()).Approves(owner),
            "explicit grants are shared but runtime seeds are not copied into the durable store");
        foreach (var (channel, identifier, name, grant) in new (string, string, string?, bool)[]
        {
            ("WEB", owner, null, true), ("web", "Name <n@example.test>", null, true), ("web", new string('a', 254) + "@example.test", null, true),
            ("telegram", "0", "Name", true), ("telegram", "-123", "Name", true), ("telegram", "+123", "Name", true),
            ("telegram", "0123", "Name", true), ("telegram", "9223372036854775808", "Name", true), ("telegram", "123", null, true),
            ("telegram", "123", "Name\n", true), ("telegram", "123", new string('a', 129), true),
        }) await Reject<ArgumentException>(() => editor.ChangeAsync(owner, channel, identifier, name, grant));
        check((await editor.ReadAsync()).Emails.SequenceEqual(reopened.Emails) && !(await editor.ReadAsync()).TelegramUsers.ContainsKey(123),
            "malformed and oversized access changes are refused without side effects");

        // Two different instances attempting to remove themselves must leave exactly one administrator.
        var outcomes = await Task.WhenAll(RemoveSelf(open(Bootstrap), owner), RemoveSelf(open(Bootstrap), added));
        var final = await open(Bootstrap).ReadAsync();
        check(outcomes.Count(allowed => allowed) == 1 && final.Emails.Length == 1, "concurrent web removals cannot remove the last member");
        await Reject<InvalidOperationException>(() => editor.ChangeAsync(final.Emails.Single(), "web", final.Emails.Single(), null, false));
        await Task.WhenAll(
            open(Bootstrap).ChangeAsync(final.Emails.Single(), "web", "parallel@example.test", null, true),
            open(Bootstrap).ChangeAsync(final.Emails.Single(), "telegram", "123", "Parallel", true));
        var after = await open(Bootstrap).ReadAsync();
        check(after.Emails.Length == 2 && after.Approves("parallel@example.test") && after.TelegramUsers[123] == "Parallel", "concurrent grants preserve both independent decisions");

        static async Task<bool> RemoveSelf(ITeamAccessStore store, string actor)
        {
            try { await store.ChangeAsync(actor, "web", actor, null, false); return true; }
            catch (InvalidOperationException) { return false; }
        }
    }

    internal static async Task Reject<T>(Func<Task> change) where T : Exception
    {
        try { await change(); }
        catch (T) { return; }
        throw new Exception("Expected access operation to be rejected with " + typeof(T).Name);
    }
}
