using Microsoft.Extensions.DependencyInjection;
using Quartz;
namespace RadioManager.Worker;

public sealed class DurablePreparationRunner : IAsyncDisposable
{
    public const string SchedulerName = "RadioManager.Preparation.v1";
    public static readonly JobKey DispatchJob = new("dispatch", "preparation-v1");
    public static readonly TriggerKey DispatchTrigger = new("recurring", "preparation-v1");
    private readonly ServiceProvider provider;
    private readonly CancellationTokenSource stopping = new();
    private IScheduler? scheduler;
    private int disposed;
    private readonly DispatchOptions options;
    public DurablePreparationRunner(string connectionString, PreparationDispatcher dispatcher, DispatchOptions options)
    {
        options.Validate(); this.options = options;
        var services = new ServiceCollection();
        services.AddSingleton(dispatcher);
        services.AddSingleton(new DispatchLifetime(stopping.Token));
        services.AddQuartz(q =>
        {
            q.ConfigureScheduler(s => { s.InstanceName = SchedulerName; s.GenerateInstanceId = true; s.IdleWaitTime = TimeSpan.FromSeconds(1); });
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
        var job = JobBuilder.Create<PreparationDispatchJob>().WithIdentity(DispatchJob).StoreDurably().Build();
        try { await scheduler.AddJob(job, cancellationToken: ct); } catch (ObjectAlreadyExistsException) { }
        var storedJob = await scheduler.GetJobDetail(DispatchJob, ct);
        if (storedJob is null || !storedJob.Durable || !storedJob.ConcurrentExecutionDisallowed || storedJob.RequestsRecovery
            || storedJob.JobType != typeof(PreparationDispatchJob) || storedJob.JobDataMap.Count != 0)
            throw new InvalidOperationException("Persisted dispatch job is incompatible with this worker deployment.");
        var trigger = TriggerBuilder.Create().WithIdentity(DispatchTrigger).ForJob(DispatchJob).StartNow()
            .WithSimpleSchedule(s => s.WithInterval(options.Interval).RepeatForever().WithMisfireInstruction(SimpleTriggerMisfireInstruction.NextWithRemainingCount)).Build();
        try { await scheduler.ScheduleJob(trigger, cancellationToken: ct); } catch (ObjectAlreadyExistsException) { }
        if (await scheduler.GetTrigger(DispatchTrigger, ct) is not ISimpleTrigger existing || existing.RepeatInterval != options.Interval)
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
public sealed record DispatchLifetime(CancellationToken Token);
[DisallowConcurrentExecution]
public sealed class PreparationDispatchJob : IJob
{
    private readonly PreparationDispatcher dispatcher;
    private readonly DispatchLifetime lifetime;
    public PreparationDispatchJob(PreparationDispatcher dispatcher, DispatchLifetime lifetime) { this.dispatcher = dispatcher; this.lifetime = lifetime; }
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        try { await dispatcher.DispatchAsync(linked.Token); }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
    }
}
