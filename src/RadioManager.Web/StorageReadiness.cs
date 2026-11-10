using MySqlConnector;

namespace RadioManager.Web;

internal sealed class StorageReadiness(PrivateSettings settings) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
        // Read-only schema readiness; web runtime never invokes SchemaMigrator or Quartz.
        using var connection = new MySqlConnection(settings.Connection);
        await connection.OpenAsync(cancellationToken);
        using var command = new MySqlCommand("SELECT TopicId, Folder, EpisodeId, EpisodeOrder FROM TopicLocations LIMIT 0; SELECT Id, Revision FROM Topics LIMIT 0; SELECT Id FROM Episodes LIMIT 0; SELECT EpisodeId, Revision FROM EpisodeRevisions LIMIT 0; SELECT TopicId FROM ProcessingWork LIMIT 0;", connection);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.NextResultAsync(cancellationToken)) { }
        foreach (var directory in new[] { settings.Keys, settings.Attachments })
        {
            var probe = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try { await File.WriteAllTextAsync(probe, "", cancellationToken); }
            finally { if (File.Exists(probe)) File.Delete(probe); }
        }
        }
        catch (Exception)
        {
            throw new InvalidOperationException("Storage readiness failed. Check MySQL connectivity/schema SELECT privileges and writable attachment/key directories; details suppressed.");
        }
    }
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
