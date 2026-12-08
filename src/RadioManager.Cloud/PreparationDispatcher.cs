using RadioManager.Backend;
namespace RadioManager.Cloud;

public sealed record DispatchOptions
{
    public int BatchSize { get; init; } = 8;
    public int Concurrency { get; init; } = 2;
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(10);
    public void Validate()
    {
        if (BatchSize is < 1 or > 100 || Concurrency is < 1 or > 8 || Concurrency > BatchSize
            || Interval < TimeSpan.FromSeconds(1) || Interval > TimeSpan.FromMinutes(10)) throw new ArgumentException("Invalid bounded dispatch policy.");
    }
}

// Only closed diagnostic codes cross this boundary. No raw exception or model/source/configuration values.
public enum RunnerDiagnostic { DiscoveryUnavailable, AttemptUnavailable, OwnershipLost, UnexpectedFailure, FailureRecordingUnavailable }
public sealed class PreparationDispatcher
{
    private readonly IProcessingService processing;
    private readonly TextPreparationService preparation;
    private readonly DispatchOptions options;
    private readonly TextPreparationOptions policy;
    private readonly Action<RunnerDiagnostic> diagnostic;
    public PreparationDispatcher(IProcessingService processing, TextPreparationService preparation, DispatchOptions options,
        TextPreparationOptions policy, Action<RunnerDiagnostic>? diagnostic = null)
    {
        options.Validate();
        if (policy.RetryDelay < TimeSpan.FromSeconds(1)) throw new ArgumentException("Runner retries require at least one second of backoff.");
        this.processing = processing; this.preparation = preparation; this.options = options; this.policy = policy;
        this.diagnostic = diagnostic ?? (_ => { });
    }
    public async Task DispatchAsync(CancellationToken ct)
    {
        IReadOnlyList<Guid> ids;
        try { ids = await processing.DiscoverEligibleAsync(options.BatchSize, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception) { diagnostic(RunnerDiagnostic.DiscoveryUnavailable); return; }
        await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = options.Concurrency, CancellationToken = ct }, async (id, token) =>
        {
            ProcessingAttempt? attempt;
            try { attempt = await processing.TryClaimAsync(id, policy.Lease, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception) { diagnostic(RunnerDiagnostic.AttemptUnavailable); return; }
            if (attempt is null) return;
            try { await preparation.PrepareAsync(attempt, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { /* Expiry recovers shutdown, without counting it as model failure. */ }
            catch (ProcessingOwnershipException) { diagnostic(RunnerDiagnostic.OwnershipLost); }
            catch (Exception)
            {
                diagnostic(RunnerDiagnostic.UnexpectedFailure);
                // Unexpected service/workflow errors use the same owned bounded retry path. If Storage is unavailable,
                // lease expiry remains the recovery path; never release an unverified or superseded attempt.
                using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    var state = await processing.GetDiagnosticsAsync(id, bounded.Token);
                    await processing.RecordFailureAsync(attempt, ProcessingError.UnexpectedFailure,
                        state!.FailureCount + 1 >= policy.MaximumProcessingFailures, policy.RetryDelay, bounded.Token);
                }
                catch (ProcessingOwnershipException) { diagnostic(RunnerDiagnostic.OwnershipLost); }
                catch (Exception) { diagnostic(RunnerDiagnostic.FailureRecordingUnavailable); }
            }
        });
    }
}