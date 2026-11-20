using RadioManager.Backend;
using RadioManager.Storage;

internal static class CloudTeamAccessTests
{
    internal static async Task RunAsync(AzureWorkspace workspace, AzureWorkspace restoreTarget, Action<bool, string> check)
    {
        ITeamAccessStore Open(TeamAccess seed) => new CloudTeamAccessStore(workspace, seed);
        await TeamAccessStoreTests.RunAsync(Open, check);

        using var archive = new MemoryStream();
        var receipt = await CloudBackup.ExportAsync(workspace, archive);
        check(receipt.Workspace is { Records: 0, Generation: 0 }, "editorial backups do not contain team access or advance its workspace generation");

        var targetSeed = new TeamAccess(["restore-owner@example.test", "revoked@example.test"], []);
        var targetStore = new CloudTeamAccessStore(restoreTarget, targetSeed);
        await targetStore.ChangeAsync("restore-owner@example.test", "web", "revoked@example.test", null, false);
        await targetStore.ChangeAsync("restore-owner@example.test", "telegram", "99", "Retained", true);

        // A checksummed logical archive can contain an attacker-chosen record that
        // resembles ACL state. This must not grant API access or undo a revocation.
        await workspace.MutateAsync((tx, _) =>
        {
            tx.Set("team-access", new { Web = new Dictionary<string, bool> { ["injected@example.test"] = true, ["revoked@example.test"] = true },
                Telegram = new Dictionary<long, string> { [101] = "Injected" } });
            return Task.FromResult(true);
        });
        using var forged = new MemoryStream();
        await workspace.ExportArchiveAsync(forged);
        forged.Position = 0;
        await using var package = await WorkspaceArchive.OpenAsync(forged);
        await restoreTarget.ImportArchiveAsync(package);
        var after = await new CloudTeamAccessStore(restoreTarget, targetSeed).ReadAsync();
        check(after.Emails.SequenceEqual(targetSeed.Emails.Take(1)) && after.TelegramUsers.Count == 1 && after.TelegramUsers[99] == "Retained",
            "even raw archive import cannot grant access, overwrite ACL state, or resurrect revoked seeds");
        check(!(await new CloudTeamAccessStore(restoreTarget, targetSeed).ReadAsync()).Approves("parallel@example.test"),
            "access grants are isolated by workspace");
    }
}
