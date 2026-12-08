using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Specialized;
using RadioManager.Storage;

namespace RadioManager.Web;

internal sealed class StorageReadiness(IServiceProvider services) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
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
    }
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
