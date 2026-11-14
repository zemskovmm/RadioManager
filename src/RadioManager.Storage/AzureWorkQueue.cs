using System.Security.Cryptography;
using System.Text.Json;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Azure.Storage.Queues.Specialized;

namespace RadioManager.Storage;

public enum QueueRunResult { Empty, Completed, Quarantined }

// A KEDA trigger starts the process; it neither receives nor acknowledges its queue messages.
public sealed class AzureWorkQueue
{
    private sealed record Wake(int version, string workspace);
    private readonly AzureWorkspace workspace;
    private readonly TimeSpan visibility;
    public AzureWorkQueue(AzureWorkspace workspace, TimeSpan? visibility = null)
    {
        this.workspace = workspace; this.visibility = visibility ?? TimeSpan.FromMinutes(5);
        if (this.visibility < TimeSpan.FromSeconds(3) || this.visibility > TimeSpan.FromMinutes(30))
            throw new ArgumentOutOfRangeException(nameof(visibility));
    }

    public Task WakeAsync(TimeSpan delay, CancellationToken ct = default)
    {
        if (delay < TimeSpan.Zero || delay >= TimeSpan.FromDays(7)) throw new ArgumentOutOfRangeException(nameof(delay));
        return workspace.Queue.SendMessageAsync(JsonSerializer.Serialize(new Wake(1, workspace.Name)), delay, TimeSpan.FromDays(7), ct);
    }

    public async Task<QueueRunResult> RunOnceAsync(Func<CancellationToken, Task> cycle, CancellationToken ct = default)
    {
        var messages = (await workspace.Queue.ReceiveMessagesAsync(1, visibility, ct)).Value;
        if (messages.Length == 0) return QueueRunResult.Empty;
        var message = messages[0];
        if (!Valid(message.Body) || message.DequeueCount > 5)
        {
            var poison = workspace.Queue.GetParentQueueServiceClient().GetQueueClient("poison");
            // Keep bounded rejection evidence before settlement, not arbitrarily large/untrusted content.
            // JSON escaping can otherwise expand a valid-sized input past the queue service's 64 KiB limit.
            await poison.SendMessageAsync(JsonSerializer.Serialize(new { version = 1, message.MessageId,
                reason = Valid(message.Body) ? "execution-retries-exhausted" : "invalid-envelope",
                byteLength = message.Body.ToMemory().Length, sha256 = Convert.ToHexString(SHA256.HashData(message.Body.ToMemory().Span)) }),
                TimeSpan.Zero, TimeSpan.FromDays(7), ct);
            await workspace.Queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, ct);
            return QueueRunResult.Quarantined;
        }
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var renewStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var receipt = message.PopReceipt;
        var lost = false;
        var renewal = Renew();
        try
        {
            // Business attempt/receipt fencing remains mandatory even with a valid queue visibility lease.
            await cycle(operation.Token);
            renewStop.Cancel(); await renewal;
            if (lost) throw new InvalidOperationException("Queue visibility ownership was lost.");
            await workspace.Queue.DeleteMessageAsync(message.MessageId, receipt, ct);
            return QueueRunResult.Completed;
        }
        finally
        {
            renewStop.Cancel(); await renewal;
            // On failure, leave the message unacknowledged. Visibility expiry and durable signals recover it.
        }
        async Task Renew()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(visibility / 3, renewStop.Token);
                    var result = await workspace.Queue.UpdateMessageAsync(message.MessageId, receipt, message.Body, visibility, renewStop.Token);
                    receipt = result.Value.PopReceipt;
                }
            }
            catch (OperationCanceledException) when (renewStop.IsCancellationRequested) { }
            catch (Exception) { lost = true; operation.Cancel(); }
        }
    }

    private bool Valid(BinaryData body)
    {
        if (body.ToMemory().Length > 1024) return false;
        try
        {
            using var doc = JsonDocument.Parse(body.ToMemory(), new JsonDocumentOptions { MaxDepth = 4 });
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 2 &&
                root.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var v) && v == 1 &&
                root.TryGetProperty("workspace", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() == workspace.Name;
        }
        catch (JsonException) { return false; }
    }
}
