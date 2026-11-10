using Microsoft.Extensions.DependencyInjection;
using Quartz;
namespace RadioManager.Worker;

public sealed class DurableVectorRunner : IAsyncDisposable
{
    public const string SchedulerName = "RadioManager.Vector.v1";
    public static readonly JobKey DispatchJob = new("dispatch", "vector-v1");
    public static readonly TriggerKey DispatchTrigger = new("recurring", "vector-v1");
    private readonly ServiceProvider provider;
    private readonly CancellationTokenSource stopping = new();
    private IScheduler? scheduler;
    private int disposed;
    private readonly TimeSpan interval = TimeSpan.FromSeconds(5);
    public DurableVectorRunner(string connectionString, RadioManager.Backend.VectorIndexMaintenance maintenance, string indexName)
    {
        var services = new ServiceCollection();
        services.AddSingleton(maintenance);
        services.AddSingleton(new DispatchLifetime(stopping.Token));
        services.AddQuartz(q =>
        {
            q.ConfigureScheduler(s => { s.InstanceName = SchedulerName + "." + indexName; s.GenerateInstanceId = true; s.IdleWaitTime = TimeSpan.FromSeconds(1); });
            q.UseDefaultThreadPool(maxConcurrency: 1);
            q.UsePersistentStore(store =>
            {
                store.ConfigureStore(s => { s.MisfireThreshold = TimeSpan.FromSeconds(5); s.DbRetryInterval = TimeSpan.FromSeconds(5); });
                store.UseMySqlConnector(db => db.ConnectionString = connectionString);
                store.UseSystemTextJsonSerializer();
                store.UseClustering(cluster => { cluster.CheckinInterval = TimeSpan.FromSeconds(5); cluster.CheckinMisfireThreshold = TimeSpan.FromSeconds(5); });
            });
        });
        provider = services.BuildServiceProvider();
    }
    public async Task StartAsync(CancellationToken ct = default)
    {
        scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler(ct);
        // Stable keys, atomic unique constraints, and race-safe insert. Never overwrite a live trigger at startup.
        // Recurrence is deployment configuration: mismatched nodes fail instead of silently fighting each other.
        var job = JobBuilder.Create<VectorDispatchJob>().WithIdentity(DispatchJob).StoreDurably().Build();
        try { await scheduler.AddJob(job, cancellationToken: ct); } catch (ObjectAlreadyExistsException) { }
        var storedJob = await scheduler.GetJobDetail(DispatchJob, ct);
        if (storedJob is null || !storedJob.Durable || !storedJob.ConcurrentExecutionDisallowed || storedJob.RequestsRecovery
            || storedJob.JobType != typeof(VectorDispatchJob) || storedJob.JobDataMap.Count != 0)
            throw new InvalidOperationException("Persisted dispatch job is incompatible with this worker deployment.");
        var trigger = TriggerBuilder.Create().WithIdentity(DispatchTrigger).ForJob(DispatchJob).StartNow()
            .WithSimpleSchedule(s => s.WithInterval(interval).RepeatForever().WithMisfireInstruction(SimpleTriggerMisfireInstruction.NextWithRemainingCount)).Build();
        try { await scheduler.ScheduleJob(trigger, cancellationToken: ct); } catch (ObjectAlreadyExistsException) { }
        if (await scheduler.GetTrigger(DispatchTrigger, ct) is not ISimpleTrigger existing || existing.RepeatInterval != interval)
            throw new InvalidOperationException("Persisted dispatch interval differs from private configuration. Stop all workers before deployment reconfiguration.");
        await scheduler.Start(ct);
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stopping.Cancel();
        try { if (scheduler is not null) await scheduler.Shutdown(waitForJobsToComplete: true); }
        finally { await provider.DisposeAsync(); stopping.Dispose(); }
    }
}
[DisallowConcurrentExecution]
public sealed class VectorDispatchJob : IJob
{
    private readonly RadioManager.Backend.VectorIndexMaintenance maintenance;
    private readonly DispatchLifetime lifetime;
    public VectorDispatchJob(RadioManager.Backend.VectorIndexMaintenance maintenance, DispatchLifetime lifetime) { this.maintenance = maintenance; this.lifetime = lifetime; }
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        try { await maintenance.RunBatchAsync(linked.Token); }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception) { Console.Error.WriteLine("Vector maintenance: incomplete; retry on next scheduled batch."); }
    }
}
