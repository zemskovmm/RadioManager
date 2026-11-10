using System.Runtime.InteropServices;
using RadioManager.Backend;

namespace RadioManager.Worker;

internal static class VectorWorker
{
    internal static async Task Run(string connection, string mode)
    {
        string Need(string name) => Environment.GetEnvironmentVariable("RADIOMANAGER_VECTOR_" + name) is { Length: > 0 } value ? value : throw new ArgumentException("Missing private vector configuration.");
        var name = Need("INDEX");
        if (mode == "--vector-rebuild")
        {
            await VectorIndexMaintenance.RequestRebuildAsync(connection, name);
            Console.WriteLine("Vector reconstruction requested; coverage remains incomplete until a full successful sweep."); return;
        }
        using var services = VectorServices.FromEnvironment();
        await using var maintenance = new VectorIndexMaintenance(connection, services.Options, services.Embeddings, services.Store);
        if (mode == "--vector-status")
        {
            var status = await maintenance.GetStatusAsync();
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(status)); return;
        }
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Cancel(); });
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => { context.Cancel = true; stop.Cancel(); });
        await using var runner = new DurableVectorRunner(connection, maintenance, name);
        await runner.StartAsync(stop.Token);
        Console.WriteLine("Private vector maintenance started; textual search still reports incomplete semantic coverage.");
        try { await Task.Delay(Timeout.Infinite, stop.Token); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
}
