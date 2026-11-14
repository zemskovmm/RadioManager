using System.Text.Json;
using Azure.Storage.Queues.Specialized;
using RadioManager.Backend;
using RadioManager.Storage;

public static class QueueTests
{
    public static async Task RunAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        var queue = workspace.Queue;
        var poison = queue.GetParentQueueServiceClient().GetQueueClient("poison");
        await poison.CreateIfNotExistsAsync();
        await queue.ClearMessagesAsync(); await poison.ClearMessagesAsync();
        var runner = new AzureWorkQueue(workspace, TimeSpan.FromSeconds(3));
        var calls = 0;
        Task Cycle(CancellationToken ct) { ct.ThrowIfCancellationRequested(); calls++; return Task.CompletedTask; }
        check(await runner.RunOnceAsync(Cycle) == QueueRunResult.Empty && calls == 0, "queue: empty wake queue performs no business cycle");
        await runner.WakeAsync(TimeSpan.Zero);
        check(await runner.RunOnceAsync(Cycle) == QueueRunResult.Completed && calls == 1, "queue: actual notification invokes work once");
        check((await queue.ReceiveMessagesAsync()).Value.Length == 0, "queue: completed work settles its notification");

        await runner.WakeAsync(TimeSpan.Zero);
        try { await runner.RunOnceAsync(_ => throw new IOException("controlled failure")); throw new Exception("FAILED callback failure hidden"); }
        catch (IOException) { }
        check((await queue.ReceiveMessagesAsync()).Value.Length == 0, "queue: failed cycle is not immediately claimed by another worker");
        await Task.Delay(TimeSpan.FromSeconds(4));
        check(await runner.RunOnceAsync(Cycle) == QueueRunResult.Completed && calls == 2, "queue: failed unacknowledged cycle recovers after visibility expires");

        await runner.WakeAsync(TimeSpan.Zero);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var longCycle = runner.RunOnceAsync(async ct => { entered.SetResult(); await finish.Task.WaitAsync(ct); });
        await entered.Task;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4));
            check((await queue.ReceiveMessagesAsync()).Value.Length == 0, "queue: live long cycle renews actual server visibility");
        }
        finally { finish.TrySetResult(); }
        check(await longCycle == QueueRunResult.Completed && (await queue.ReceiveMessagesAsync()).Value.Length == 0,
            "queue: latest renewed pop receipt settles successfully");

        await workspace.MutateAsync(async (tx, ct) => { CloudRecords.Signal(tx, "prepare", "retained"); await Task.CompletedTask; return true; });
        await queue.ClearMessagesAsync();
        var invalidBodies = new[] { "not-json", "{\"version\":2,\"workspace\":\"" + workspace.Name + "\"}",
            "{\"version\":1,\"workspace\":\"other-workspace\"}", "{\"version\":1,\"version\":1,\"workspace\":\"" + workspace.Name + "\"}", new string('"', 40_000) };
        foreach (var invalid in invalidBodies)
        {
            await queue.SendMessageAsync(invalid);
            check(await runner.RunOnceAsync(Cycle) == QueueRunResult.Quarantined && calls == 2, "queue: invalid envelope quarantines without executing work");
        }
        var rejected = (await poison.ReceiveMessagesAsync(10)).Value;
        check(rejected.Length == invalidBodies.Length && rejected.All(m => JsonDocument.Parse(m.Body).RootElement.GetProperty("reason").GetString() == "invalid-envelope"),
            "queue: invalid messages retained in actual poison queue before settlement");
        check((await queue.ReceiveMessagesAsync()).Value.Length == 0, "queue: quarantine settles only invalid notifications");

        await runner.WakeAsync(TimeSpan.Zero);
        for (var i = 0; i < 5; i++)
        {
            var message = (await queue.ReceiveMessagesAsync(1, TimeSpan.FromSeconds(3))).Value.Single();
            await queue.UpdateMessageAsync(message.MessageId, message.PopReceipt, message.Body, TimeSpan.Zero);
        }
        check(await runner.RunOnceAsync(Cycle) == QueueRunResult.Quarantined && calls == 2, "queue: bounded dequeue failures quarantine rather than spin");
        check((await (await workspace.ReadAsync()).GetAsync<CloudWorkSignal>("signal:prepare:retained")) is not null,
            "queue: notification quarantine never deletes authoritative durable work");
        await runner.WakeAsync(TimeSpan.Zero);
        check(await runner.RunOnceAsync(Cycle) == QueueRunResult.Completed && calls == 3,
            "queue: reconciliation notification can resume durable work after poison settlement");
    }
}
