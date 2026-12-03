using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Specialized;
using MySqlConnector;
using RadioManager.Storage;

namespace RadioManager.Web;

internal sealed class StorageReadiness(PrivateSettings settings, IServiceProvider services) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (settings.AzureStorage)
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                // Read-only runtime qualification; deployment owns all containers, tables, queues and
                // initial workspace provisioning. Never initialize/repair storage on application start.
                await services.GetRequiredService<AzureWorkspace>().EnsureReadyAsync(deadline.Token).WaitAsync(deadline.Token);
                await services.GetRequiredService<BlobClient>().GetParentBlobContainerClient()
                    .GetPropertiesAsync(cancellationToken: deadline.Token).WaitAsync(deadline.Token);
            }
            catch (Exception)
            {
                throw new InvalidOperationException("Azure Storage readiness failed. Check provisioned workspace/resources, private keys container and managed-identity RBAC; details suppressed.");
            }
            return;
        }
        var local = settings.LocalStorage!;
        try
        {
            // Read-only schema readiness; web runtime never invokes SchemaMigrator or Quartz.
            using var connection = new MySqlConnection(local.Connection);
            await connection.OpenAsync(cancellationToken);
            using var command = new MySqlCommand("SELECT TopicId, Folder, EpisodeId, EpisodeOrder FROM TopicLocations LIMIT 0; SELECT Id, Revision FROM Topics LIMIT 0; SELECT Id FROM Episodes LIMIT 0; SELECT EpisodeId, Revision FROM EpisodeRevisions LIMIT 0; SELECT TopicId FROM ProcessingWork LIMIT 0; SELECT Id, Deltas FROM TeamAccessState LIMIT 0; SELECT Id, Opening, Closing, Revision FROM NewsReportWording LIMIT 0; SELECT TopicId, Position FROM InboxPositions LIMIT 0; SELECT TopicId,TitleHash,IncludeTitle FROM ReportHeadlines LIMIT 0; SELECT TopicId,AttemptId,TargetIds FROM TopicDuplicateLinks LIMIT 0;", connection);
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.NextResultAsync(cancellationToken)) { }
            foreach (var directory in new[] { local.Keys, local.Attachments })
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
