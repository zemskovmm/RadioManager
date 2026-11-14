using System.Runtime.InteropServices;
using RadioManager.Storage;

namespace RadioManager.Cloud;

public static class CloudConsole
{
    public static async Task<int> RunAsync(string[] args, CancellationToken ct = default,
        Func<AzureWorkspace>? workspaceFactory = null, Func<CloudWorkOptions>? workOptions = null,
        CloudMaintenanceClients? maintenanceClients = null)
    {
        if (args.Length > 0 && CloudMaintenanceConsole.IsCommand(args[0]))
            return await CloudMaintenanceConsole.RunAsync(args, workspaceFactory ?? OpenProductionWorkspace, ct, maintenanceClients);
        if (args.Length != 1 || args[0] is not ("work" or "reconcile" or "initialize"))
        { Console.Error.WriteLine("CloudCommandInvalid"); return 2; }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            deadline.CancelAfter(CloudJobBudget.Read(args[0], Environment.GetEnvironmentVariable));
            var workspace = (workspaceFactory ?? OpenProductionWorkspace)();
            if (args[0] == "initialize")
            {
                // Explicit operator operation after IaC. Do not create queues, Tables, containers or accounts.
                await workspace.InitializeWorkspaceAsync(deadline.Token);
                Console.WriteLine("CloudInitialized"); return 0;
            }
            await workspace.EnsureReadyAsync(deadline.Token);
            if (args[0] == "reconcile")
            {
                await new CloudReconciler(workspace, vectorConfiguration: Environment.GetEnvironmentVariable("RADIOMANAGER_VECTOR_CONFIGURATION"))
                    .ReconcileAsync(deadline.Token);
                Console.WriteLine("CloudReconciled"); return 0;
            }
            // No paid clients or bot/model configuration are needed merely to receive an empty queue.
            var result = await new AzureWorkQueue(workspace).RunOnceAsync(async token =>
            {
                var options = (workOptions ?? (() => CloudWorkOptions.Read(Environment.GetEnvironmentVariable)))();
                using var worker = new CloudWorker(workspace, options,
                    diagnostic: code => Console.Error.WriteLine("Cloud" + code),
                    preparationDiagnostic: code => Console.Error.WriteLine("CloudPreparation" + code));
                await worker.RunBatchAsync(token);
            }, deadline.Token);
            Console.WriteLine(result switch { QueueRunResult.Empty => "CloudQueueEmpty", QueueRunResult.Completed => "CloudWorkCompleted", _ => "CloudQueueQuarantined" });
            return 0;
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("CloudCancelled"); return 1; }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or System.Text.Json.JsonException)
        { Console.Error.WriteLine("CloudConfigurationInvalid"); return 2; }
        catch (Exception) { Console.Error.WriteLine("CloudRuntimeUnavailable"); return 1; }
    }

    private static AzureWorkspace OpenProductionWorkspace()
    {
        if (!Guid.TryParseExact(Environment.GetEnvironmentVariable("AZURE_CLIENT_ID"), "D", out _)) throw new ArgumentException("CloudConfigurationInvalid");
        // Azure.Identity 1.21 supports an exact individual credential selector. Constrain the shared
        // factory's DefaultAzureCredential to managed identity only: no CLI, environment secret,
        // interactive/developer credential or connection-string fallback is usable by this executable.
        Environment.SetEnvironmentVariable("AZURE_TOKEN_CREDENTIALS", "ManagedIdentityCredential");
        return AzureWorkspace.FromEnvironment();
    }
}

public static class CloudSignals
{
    public static async Task<int> MainAsync(string[] args)
    {
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Cancel(); });
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => { context.Cancel = true; stop.Cancel(); });
        try { return await CloudConsole.RunAsync(args, stop.Token); }
        finally { Console.CancelKeyPress -= cancel; }
    }
}
