using RadioManager.Backend;
using RadioManager.Storage;
using RadioManager.Telegram;
using RadioManager.Worker;

namespace RadioManager.Cloud;

public enum CloudDiagnostic { TelegramUnavailable, PreparationUnavailable, VectorUnavailable, StageTimedOut }

// Injectable HTTP seams never alter Storage authentication or the production authorization/claim predicates.
public sealed class CloudWorkerTransports
{
    public HttpClient? Preparation { get; init; }
    public HttpClient? Telegram { get; init; }
    public HttpClient? Classifier { get; init; }
    public HttpClient? Query { get; init; }
    public HttpClient? Images { get; init; }
    public HttpClient? Speech { get; init; }
    public HttpClient? Research { get; init; }
    public HttpClient? Embeddings { get; init; }
}

public sealed class CloudWorker : IDisposable
{
    private readonly AzureWorkspace workspace;
    private readonly CloudTelegramRuntime telegram;
    private readonly TextPreparationService preparation;
    private readonly PreparationDispatcher dispatcher;
    private readonly CloudVectorIndex? vectors;
    private readonly string? vectorIdentity;
    private readonly CloudVectorServices? vectorServices;
    private readonly Action<CloudDiagnostic> diagnostic;

    public CloudWorker(AzureWorkspace workspace, CloudWorkOptions options, CloudWorkerTransports? transports = null,
        Action<CloudDiagnostic>? diagnostic = null, Action<RunnerDiagnostic>? preparationDiagnostic = null)
    {
        this.workspace = workspace; this.diagnostic = diagnostic ?? (_ => { }); transports ??= new();
        IVectorEmbedding? embedding = null;
        if (options.Embeddings is { } settings)
        {
            vectorServices = CloudVectorServices.Create(settings, transports.Embeddings);
            embedding = vectorServices.Embedding;
            vectorIdentity = vectorServices.Options.Identity + ":" + vectorServices.Embedding.SourceIdentity;
            vectors = new(workspace, embedding, vectorServices.Options);
        }
        var topics = new CloudTopicService(workspace);
        var processing = new CloudProcessingService(workspace);
        var retrieval = new CloudSearchService(workspace, embedding, vectorServices?.Options);
        preparation = new(topics, processing, retrieval, new WebSourceService(), options.Model, options.Preparation,
            transports.Preparation, options.Images, transports.Images, options.Speech, transports.Speech,
            options.ResearchModel is { } research ? new AzureNewsResearch(research, transports.Research) : null);
        dispatcher = new(processing, preparation, options.Dispatch, options.Preparation, preparationDiagnostic);
        var teamAccess = options.TelegramSeed is { } seed ? new CloudTeamAccessStore(workspace, seed) : null;
        telegram = new(workspace, topics, new CloudRadioQueryService(workspace, retrieval), options.Telegram,
            options.ClassifierModel ?? options.Model, options.QueryModel, options.Images, options.Speech,
            transports.Telegram, transports.Classifier, transports.Query, transports.Images, transports.Speech, teamAccess);
    }

    public Task<QueueRunResult> RunOnceAsync(CancellationToken ct = default)
        => new AzureWorkQueue(workspace).RunOnceAsync(RunBatchAsync, ct);

    public async Task RunBatchAsync(CancellationToken ct = default)
    {
        // Independent indexing runs even when Telegram or preparation fails or exhausts its own stage budget.
        var vectorBatch = MaintainVectorsAsync(ct);
        try
        {
            await Stage(telegram.DrainAsync, TimeSpan.FromSeconds(120), CloudDiagnostic.TelegramUnavailable, ct);
            await Stage(dispatcher.DispatchAsync, TimeSpan.FromSeconds(600), CloudDiagnostic.PreparationUnavailable, ct);
            await Stage(telegram.DrainAsync, TimeSpan.FromSeconds(120), CloudDiagnostic.TelegramUnavailable, ct);
        }
        finally { await vectorBatch; }
        ct.ThrowIfCancellationRequested();
        // Acknowledgement is last: remaining intake, retry, completion and vector intents retain a future wake.
        await new CloudReconciler(workspace).ReconcileAsync(ct, scheduleFuture: true);
    }

    private async Task Stage(Func<CancellationToken, Task> action, TimeSpan budget, CloudDiagnostic failure, CancellationToken ct)
    {
        using var stage = CancellationTokenSource.CreateLinkedTokenSource(ct); stage.CancelAfter(budget);
        try { await action(stage.Token); if (stage.IsCancellationRequested) diagnostic(CloudDiagnostic.StageTimedOut); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { diagnostic(CloudDiagnostic.StageTimedOut); }
        catch (Exception) when (!ct.IsCancellationRequested) { diagnostic(failure); }
        ct.ThrowIfCancellationRequested();
    }

    private async Task MaintainVectorsAsync(CancellationToken ct)
    {
        var before = await workspace.ReadAsync(ct);
        var source = await CloudReconciler.ContentIdentityAsync(before, ct);
        var progress = await before.GetAsync<CloudVectorProgress>(CloudReconciler.VectorProgressKey, ct);
        var signal = await before.GetAsync<CloudWorkSignal>(CloudReconciler.VectorSignalKey, ct);
        if (vectors is not null && progress is { Enabled: true } && progress.ObservedContentIdentity == source && progress.RepresentationIdentity == vectorIdentity
            && (progress.CompletedContentIdentity == source || signal?.DueAtUtc > before.UtcNowLowerBound)) return;
        CloudVectorBatchResult? result = null;
        if (vectors is not null)
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct); bounded.CancelAfter(TimeSpan.FromSeconds(40));
            try { result = await vectors.RunBatchAsync(bounded.Token); if (result.Failure is not null) diagnostic(CloudDiagnostic.VectorUnavailable); }
            catch (Exception) when (!ct.IsCancellationRequested) { diagnostic(CloudDiagnostic.VectorUnavailable); }
        }
        ct.ThrowIfCancellationRequested();
        var after = await workspace.ReadAsync(ct);
        var currentSource = await CloudReconciler.ContentIdentityAsync(after, ct);
        await workspace.MutateAsync((tx, _) =>
        {
            // This checkpoint is derived, never authoritative. A concurrent editorial revision has a
            // different content identity and the following/periodic reconciler will dirty it again.
            // Unrelated Telegram receipts must not starve vector progress via a workspace-generation CAS.
            var incomplete = vectors is not null && (result is null || result.HasMore || source != currentSource);
            tx.Set(CloudReconciler.VectorProgressKey, new CloudVectorProgress(currentSource,
                incomplete ? null : currentSource, vectors is not null, vectorIdentity));
            if (incomplete)
                CloudRecords.Signal(tx, "vector", "workspace", tx.UtcNow.AddSeconds(result is null || result.Failure is not null ? 300 : 2));
            else tx.Delete(CloudReconciler.VectorSignalKey);
            return Task.FromResult(true);
        }, ct);
    }

    public void Dispose() { telegram.Dispose(); preparation.Dispose(); vectorServices?.Dispose(); }
}
