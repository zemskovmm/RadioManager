using System.Diagnostics;
using MySqlConnector;
using RadioManager.Backend;
using RadioManager.Worker;

static class RunnerTests
{
    private static readonly DispatchOptions Dispatch = new() { BatchSize = 2, Concurrency = 1, Interval = TimeSpan.FromSeconds(1) };
    private static readonly TextPreparationOptions Policy = new() { Lease = TimeSpan.FromSeconds(3), RetryDelay = TimeSpan.FromSeconds(2), MaximumModelAttempts = 1, MaximumProcessingFailures = 2 };
    internal static DurablePreparationRunner Runner(string cs, string root, HttpClient http, Action<RunnerDiagnostic>? diagnostic = null, DispatchOptions? dispatch = null)
        => new(cs, Dispatcher(cs, root, http, diagnostic, dispatch), dispatch ?? Dispatch);
    private static PreparationDispatcher Dispatcher(string cs, string root, HttpClient http, Action<RunnerDiagnostic>? diagnostic = null, DispatchOptions? dispatch = null)
        => new(new ProcessingService(cs), PreparationTests.Service(cs, root, http, Policy), dispatch ?? Dispatch, Policy, diagnostic);
    internal static async Task Child(string cs, string root, string marker, string mode)
    {
        using var handler = new ControlledModel { BeforeResponse = async (step, _, ct) =>
        {
            if (mode == "crash" && step == "Editorial") { await System.IO.File.WriteAllTextAsync(marker, "ready", ct); await Task.Delay(Timeout.Infinite, ct); }
        } };
        using var http = new HttpClient(handler);
        await using var runner = Runner(cs, root, http);
        await runner.StartAsync();
        if (mode == "crash") await Task.Delay(Timeout.Infinite);
        else
        {
            await Until(async () => { await using var c = new MySqlConnection(cs); await c.OpenAsync(); return Convert.ToInt64(await new MySqlCommand("SELECT COUNT(*) FROM TopicLocations l LEFT JOIN ProcessingWork w ON w.TopicId=l.TopicId WHERE l.Folder IN ('AI Processing','Raw Input') AND (w.Stage IS NULL OR w.Stage<>'NeedsTitle')", c).ExecuteScalarAsync()) == 0; }, 40);
            await System.IO.File.WriteAllTextAsync(marker, "recovered");
        }
    }
    internal static async Task Run(string adminString, Action<string> pass)
    {
        var name = "rmtest_runner_" + Guid.NewGuid().ToString("N");
        var root = Path.Combine(Path.GetTempPath(), name); Directory.CreateDirectory(root);
        var cs = new MySqlConnectionStringBuilder(adminString) { Database = name }.ConnectionString;
        await using var admin = new MySqlConnection(adminString); await admin.OpenAsync();
        await Sql(admin, $"CREATE DATABASE `{name}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin");
        try
        {
            await SchemaMigrator.ApplyAsync(cs);
            await using var sql = new MySqlConnection(cs); await sql.OpenAsync();
            var topics = new TopicService(cs, new ManagedAttachmentStore(root));
            var processing = new ProcessingService(cs);
            var composition = new CompositionService(cs);
            var dispatch = 0;
            async Task<Topic> New(string final = "") => (await topics.CreateAsync(new($"Flock {Interlocked.Increment(ref dispatch)} reaches Alder Fen.", null, final, "controlled source"))).Topic;
            async Task MoveAway(Topic t) { var current = (await topics.GetAsync(t.Id))!; await composition.MoveToFolderAsync(t.Id, current.Revision, SystemFolder.Review); }
            async Task<long> Count(string table) => Convert.ToInt64(await new MySqlCommand("SELECT COUNT(*) FROM " + table, sql).ExecuteScalarAsync());

            var raw = await New();
            var unowned = await New(); unowned = await composition.MoveToFolderAsync(unowned.Id, unowned.Revision, SystemFolder.AiProcessing);
            var expired = await New(); await processing.TryClaimAsync(expired.Id, TimeSpan.FromMilliseconds(1));
            var due = await New(); var a = (await processing.TryClaimAsync(due.Id, TimeSpan.FromSeconds(30)))!; await processing.RecordFailureAsync(a, ProcessingError.ModelUnavailable, false, TimeSpan.Zero);
            var live = await New(); await processing.TryClaimAsync(live.Id, TimeSpan.FromMinutes(1));
            var future = await New(); a = (await processing.TryClaimAsync(future.Id, TimeSpan.FromSeconds(30)))!; await processing.RecordFailureAsync(a, ProcessingError.ModelUnavailable, false, TimeSpan.FromMinutes(1));
            var prepared = await New("manual article");
            var elsewhere = await New(); await MoveAway(elsewhere);
            await Task.Delay(10);
            var eligible = (await processing.DiscoverEligibleAsync(100)).ToHashSet();
            Check(eligible.SetEquals(new[] { raw.Id, unowned.Id, expired.Id, due.Id }), "authoritative exact eligibility");
            var rotations = new HashSet<Guid>();
            for (var i = 0; i < 4; i++) rotations.UnionWith(await processing.DiscoverEligibleAsync(1));
            Check(rotations.SetEquals(eligible), "bounded circular fairness without claims");
            foreach (var t in new[] { raw, unowned, expired, due, live, future, prepared }) await MoveAway(t);
            pass("runner discovery: MySQL time, locations/content/lease/retry exclusions and durable circular fairness");

            using var model = new ControlledModel(); using var http = new HttpClient(model);
            var batch = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => New()));
            await Task.WhenAll(Dispatcher(cs, root, http).DispatchAsync(default), Dispatcher(cs, root, http).DispatchAsync(default));
            Check(batch.Count(t => topics.GetAsync(t.Id).GetAwaiter().GetResult()!.FinalContent.Length != 0) == 4, "overlapping bounded dispatchers publish four unique items");
            Check(await Count("ProcessingWork WHERE AttemptNumber>1 AND TopicId IN (SELECT Id FROM Topics WHERE FinalContent<>'')") == 0, "no duplicate claims");
            pass("bounded overlapping dispatchers use exclusive application claims and production Agent Framework publication");

            // One actual Quartz firing handles only one bounded batch and serializes model execution.
            foreach (var t in batch) if ((await topics.GetAsync(t.Id))!.FinalContent.Length == 0) await MoveAway(t);
            var boundedBatch = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => New()));
            var active = 0; var maximum = 0;
            using (var slow = new ControlledModel { BeforeResponse = async (_, _, ct) =>
            {
                var count = Interlocked.Increment(ref active); maximum = Math.Max(maximum, count);
                try { await Task.Delay(50, ct); } finally { Interlocked.Decrement(ref active); }
            } })
            using (var slowHttp = new HttpClient(slow))
            await using (var runner = Runner(cs, root, slowHttp, dispatch: Dispatch with { Interval = TimeSpan.FromSeconds(10) }))
            {
                await runner.StartAsync();
                await Until(async () => { var states = await Task.WhenAll(boundedBatch.Select(t => topics.GetAsync(t.Id))); return states.Count(t => t!.FinalContent.Length > 0) == 2; });
                await Task.Delay(200);
                var states = await Task.WhenAll(boundedBatch.Select(t => topics.GetAsync(t.Id)));
                Check(states.Count(t => t!.FinalContent.Length > 0) == 2 && maximum == 1, "actual Quartz batch and concurrency bounds");
            }
            foreach (var t in boundedBatch) if ((await topics.GetAsync(t.Id))!.FinalContent.Length == 0) await MoveAway(t);
            // Explicit test deployment reconfiguration with all workers stopped; production startup never overwrites it.
            await Sql(sql, "DELETE FROM QRTZ_SIMPLE_TRIGGERS"); await Sql(sql, "DELETE FROM QRTZ_TRIGGERS");
            pass("actual Quartz dispatch enforces batch size and model concurrency bounds");
            await using (var runner = Runner(cs, root, http))
            {
                await runner.StartAsync();
                var automatic = await New(); await Until(async () => (await topics.GetAsync(automatic.Id))!.Location.Folder == SystemFolder.Inbox);
                Check(await Count("QRTZ_JOB_DETAILS") == 1 && await Count("QRTZ_TRIGGERS") == 1 && await Count("QRTZ_SIMPLE_TRIGGERS") == 1, "real durable scheduler rows");
                await SchemaMigrator.ApplyAsync(cs);
                await Sql(sql, "DELETE FROM SchemaVersions WHERE Version=5"); await SchemaMigrator.ApplyAsync(cs);
                Check(await Count("QRTZ_JOB_DETAILS") == 1 && await Count("QRTZ_SIMPLE_TRIGGERS") == 1, "DDL replay preserves schedule");
            }
            var persisted = Convert.ToInt64(await new MySqlCommand("SELECT TIMES_TRIGGERED FROM QRTZ_SIMPLE_TRIGGERS", sql).ExecuteScalarAsync());
            Check(persisted > 0, "scheduler executed persisted trigger");
            var restartItem = await New();
            await using (var one = Runner(cs, root, http))
            await using (var two = Runner(cs, root, http))
            {
                await Task.WhenAll(one.StartAsync(), two.StartAsync());
                await Until(async () => (await topics.GetAsync(restartItem.Id))!.FinalContent.Length > 0);
                Check(await Count("QRTZ_JOB_DETAILS") == 1 && await Count("QRTZ_TRIGGERS") == 1, "concurrent registration stable identities");
                Check(Convert.ToInt64(await new MySqlCommand("SELECT TIMES_TRIGGERED FROM QRTZ_SIMPLE_TRIGGERS", sql).ExecuteScalarAsync()) > persisted, "persisted trigger advances after restart");
            }
            pass("actual Quartz automatic pickup, persisted job/trigger executions, concurrent startup and non-destructive migration/restart");

            var outageLead = await New();
            using (var failing = new ControlledModel { BeforeResponse = (_, _, _) => throw new HttpRequestException("secret provider details must never be persisted") })
            using (var badHttp = new HttpClient(failing))
            await using (var runner = Runner(cs, root, badHttp))
            {
                await runner.StartAsync();
                await Until(async () => (await topics.GetAsync(outageLead.Id))!.FinalContent.Length > 0);
                var saved = (await topics.GetAsync(outageLead.Id))!;
                // Shared source text yields real candidates; the same outage makes their
                // assessment unusable, so the normal conservative destination is Review.
                Check(saved.Location.Folder == SystemFolder.Review && failing.Calls.ContainsKey("Similarity")
                    && saved.FinalContent.StartsWith("Unconfirmed submitted note:")
                    && !saved.FinalContent.Contains("secret provider") && (await processing.GetDiagnosticsAsync(outageLead.Id))!.FailureCount == 0,
                    "Quartz model outage keeps lead usable without a terminal retry loop or private diagnostics");
            }
            pass("Quartz model-outage fallback publishes a usable unconfirmed lead rather than retrying optional enrichment into Parsing Errors");

            // Keep real due/backoff/exhaustion coverage for a technical storage failure that
            // prevents safe completion, rather than the superseded optional-model gate.
            var retry = await New();
            await Sql(sql, "CREATE TRIGGER runner_retry_fail BEFORE INSERT ON PreparationStages FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='private retry detail'");
            try
            {
                await using var runner = Runner(cs, root, http); await runner.StartAsync();
                await Until(async () => (await processing.GetDiagnosticsAsync(retry.Id))?.FailureCount == 1);
                var first = (await processing.GetDiagnosticsAsync(retry.Id))!;
                Check(first.RetryAtUtc.HasValue && first.AttemptId is null && !(await processing.DiscoverEligibleAsync(100)).Contains(retry.Id), "future retry excluded");
                await Task.Delay(300); Check((await processing.GetDiagnosticsAsync(retry.Id))!.AttemptNumber == 1, "no hot retry");
                await Until(async () => (await topics.GetAsync(retry.Id))!.Location.Folder == SystemFolder.ParsingErrors);
                Check((await processing.GetDiagnosticsAsync(retry.Id)) is { AttemptNumber: 2, FailureCount: 2, Error: ProcessingError.UnexpectedFailure }, "due technical retry exhausts correctly");
            }
            finally { await Sql(sql, "DROP TRIGGER IF EXISTS runner_retry_fail"); }
            pass("Quartz due-retry pickup, future exclusion, bounded backoff and exhausted unsafe-storage failure routing");

            // Unexpected deterministic storage failure crosses the workflow boundary and takes an owned retry path.
            await Sql(sql, "CREATE TRIGGER runner_fail BEFORE INSERT ON PreparationStages FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='private detail'");
            var unexpected = await New();
            var codes = new System.Collections.Concurrent.ConcurrentBag<RunnerDiagnostic>();
            try
            {
                await using var runner = Runner(cs, root, http, codes.Add); await runner.StartAsync();
                await Until(async () => (await processing.GetDiagnosticsAsync(unexpected.Id))?.FailureCount == 1);
                Check((await processing.GetDiagnosticsAsync(unexpected.Id))!.Error == ProcessingError.UnexpectedFailure && codes.Contains(RunnerDiagnostic.UnexpectedFailure), "sanitized owned error path");
                await Sql(sql, "DROP TRIGGER runner_fail");
                await Until(async () => (await topics.GetAsync(unexpected.Id))!.FinalContent.Length > 0);
            }
            finally { await Sql(sql, "DROP TRIGGER IF EXISTS runner_fail"); }
            pass("unexpected workflow exception: closed diagnostics, owned delayed retry and recovery");

            foreach (var action in new[] { "stop", "move", "new-attempt" })
            {
                var race = await New(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var paused = new ControlledModel { BeforeResponse = async (step, _, _) => { if (step == "Editorial") { entered.TrySetResult(); await release.Task; } } };
                using var pausedHttp = new HttpClient(paused);
                await using var runner = Runner(cs, root, pausedHttp);
                try
                {
                    await runner.StartAsync(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    var observed = (await topics.GetAsync(race.Id))!;
                    Topic moved;
                    if (action == "move") moved = await composition.MoveToFolderAsync(race.Id, observed.Revision, SystemFolder.Review);
                    else moved = await processing.StopAsync(race.Id, observed.Revision);
                    if (action == "new-attempt")
                    {
                        var fresh = (await processing.TryClaimAsync(race.Id, TimeSpan.FromSeconds(30)))!;
                        await processing.PublishAsync(fresh, new("Fresh human-controlled attempt result", "Fresh headline", PreparationDisposition.Inbox));
                    }
                    release.TrySetResult();
                    await Task.Delay(300);
                    var result = (await topics.GetAsync(race.Id))!;
                    Check(action == "new-attempt" ? result.FinalContent == "Fresh human-controlled attempt result" : result.FinalContent == "" && result.Location == moved.Location, "late runner result fenced after " + action);
                    // Stop is eligible again; shut down before another dispatch and remove it explicitly.
                }
                finally { release.TrySetResult(); }
                await runner.DisposeAsync();
                if ((await topics.GetAsync(race.Id))!.FinalContent.Length == 0) await MoveAway(race);
            }
            pass("running Quartz stop/manual move/new-attempt races reject late workflow publication");

            var graceful = await New(); var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var waiting = new ControlledModel { BeforeResponse = async (step, _, ct) => { if (step == "Extraction") { cancelling.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); } } })
            using (var waitingHttp = new HttpClient(waiting))
            {
                var runner = Runner(cs, root, waitingHttp); await runner.StartAsync(); await cancelling.Task.WaitAsync(TimeSpan.FromSeconds(15));
                await runner.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                Check((await topics.GetAsync(graceful.Id))!.FinalContent == "" && (await processing.GetDiagnosticsAsync(graceful.Id))!.FailureCount == 0, "graceful cancellation leaves recoverable lease");
            }
            await using (var runner = Runner(cs, root, http)) { await runner.StartAsync(); await Until(async () => (await topics.GetAsync(graceful.Id))!.FinalContent.Length > 0); }
            pass("graceful running-model cancellation and lease-expiry recovery without terminalizing work");

            var heldInput = (await topics.CreateAsync(new("@news_source", null, "", "controlled source"))).Topic;
            var heldAttempt = (await processing.TryClaimAsync(heldInput.Id, TimeSpan.FromSeconds(30)))!;
            var held = await processing.PublishAsync(heldAttempt, new("Submitted note has no headline.", null, PreparationDisposition.Inbox));
            var hold = await processing.GetDiagnosticsAsync(held.Id);
            Check(hold is { Stage: ProcessingStage.NeedsTitle }, "restart fixture is held for an explicit title retry");

            var crash = await New(); var marker = Path.Combine(root, "crash.marker");
            using (var child = StartChild(cs, root, marker, "crash"))
            {
                await Until(() => Task.FromResult(System.IO.File.Exists(marker)), 30); child.Kill(entireProcessTree: true); await child.WaitForExitAsync();
            }
            var crashedAttempt = (await processing.GetDiagnosticsAsync(crash.Id))!.AttemptId;
            Check(crashedAttempt.HasValue && (await topics.GetAsync(crash.Id))!.FinalContent == "", "crashed process retained unfinished ownership");
            Check(await Count("QRTZ_JOB_DETAILS") == 1 && await Count("QRTZ_TRIGGERS") >= 1, "crash retained scheduler data");
            System.IO.File.Delete(marker);
            using (var child = StartChild(cs, root, marker, "recover"))
            {
                var output = child.StandardOutput.ReadToEndAsync(); var errors = child.StandardError.ReadToEndAsync();
                try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(55)); }
                catch { if (!child.HasExited) child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); throw; }
                await output;
                Check(child.ExitCode == 0 && System.IO.File.Exists(marker), "fresh process Quartz recovery: " + (await errors).Split('\n')[0]);
            }
            Check((await topics.GetAsync(crash.Id))!.FinalContent.Length > 0 && (await processing.GetDiagnosticsAsync(crash.Id))!.AttemptNumber == 2, "fresh attempt publishes after process death");
            pass("hard-killed preparation process and fresh-process persisted Quartz/lease recovery");
            var reopenedHold = (await topics.GetAsync(held.Id))!;
            Check(reopenedHold.Location.Folder == SystemFolder.AiProcessing && reopenedHold.Revision == held.Revision && reopenedHold.FinalContent == held.FinalContent &&
                await processing.GetDiagnosticsAsync(held.Id) == hold, "fresh Quartz process drains other work without restarting the title hold");
            pass("Quartz process restart leaves the title hold untouched while other work completes");

            // Make authoritative Topic storage unavailable during a live model call, with queued work too.
            var activeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var activeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pausedOnce = 0;
            using (var outageModel = new ControlledModel { BeforeResponse = async (step, _, ct) =>
            {
                if (step == "Extraction" && Interlocked.Exchange(ref pausedOnce, 1) == 0) { activeEntered.TrySetResult(); await activeRelease.Task.WaitAsync(ct); }
            } })
            using (var outageHttp = new HttpClient(outageModel))
            await using (var runner = Runner(cs, root, outageHttp))
            {
                await runner.StartAsync();
                var interrupted = await New(); await activeEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                var queued = await New();
                await Sql(sql, "RENAME TABLE Topics TO TopicsUnavailable");
                try
                {
                    activeRelease.TrySetResult(); await Task.Delay(2200);
                    Check(await Count("TopicsUnavailable WHERE OCTET_LENGTH(FinalContent)=0") >= 2, "database failure preserves unprepared editorial work");
                }
                finally { await Sql(sql, "RENAME TABLE TopicsUnavailable TO Topics"); activeRelease.TrySetResult(); }
                await Until(async () => (await topics.GetAsync(queued.Id))!.FinalContent.Length > 0 && (await topics.GetAsync(interrupted.Id))!.FinalContent.Length > 0, 30);
                Check((await processing.GetDiagnosticsAsync(interrupted.Id))!.AttemptNumber == 2, "new attempt recovers database-interrupted workflow");
            }
            pass("authoritative database-table failure/recovery preserves active/pending work and resumes automatic preparation");
            Check(await Count("QRTZ_JOB_DETAILS WHERE JOB_DATA IS NOT NULL AND LENGTH(JOB_DATA)>0") == 0, "no private job payload");
            // Exercise the actual private host entry point, with no eligible topics and no inference request.
            var hostStart = new ProcessStartInfo(Path.Combine(Path.GetDirectoryName(typeof(DurablePreparationRunner).Assembly.Location)!, "RadioManager.Worker"))
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            hostStart.Environment["RADIOMANAGER_MYSQL"] = cs; hostStart.Environment["RADIOMANAGER_ATTACHMENTS"] = root;
            hostStart.Environment["RADIOMANAGER_MODEL_ENDPOINT"] = "https://controlled.invalid/openai/v1/";
            hostStart.Environment["RADIOMANAGER_MODEL_KEY"] = "synthetic-unused"; hostStart.Environment["RADIOMANAGER_MODEL_DEPLOYMENT"] = "controlled-model";
            hostStart.Environment["RADIOMANAGER_DISPATCH_SECONDS"] = "1";
            hostStart.Environment["RADIOMANAGER_VECTOR_INDEX"] = "rmv_host_fixture";
            hostStart.Environment["RADIOMANAGER_VECTOR_MODEL"] = "controlled";
            hostStart.Environment["RADIOMANAGER_VECTOR_DIGEST"] = new string('a', 64);
            hostStart.Environment["RADIOMANAGER_VECTOR_QDRANT"] = "http://127.0.0.1:1";
            hostStart.Environment["RADIOMANAGER_VECTOR_OLLAMA"] = "http://127.0.0.1:1";
            Check((await processing.DiscoverEligibleAsync(1)).Count == 0, "host fixture has no eligible inference work");
            foreach (var imageEnabled in new[] { "false", "true" })
            {
                hostStart.Environment["RADIOMANAGER_VOICE_ENABLED"] = imageEnabled;
                hostStart.Environment["RADIOMANAGER_VOICE_ENDPOINT"] = "https://controlled.invalid/v1/audio/transcriptions";
                hostStart.Environment["RADIOMANAGER_VOICE_KEY"] = "synthetic-unused";
                hostStart.Environment["RADIOMANAGER_VOICE_MODEL"] = "explicit-transcription-capability";
                hostStart.Environment["RADIOMANAGER_VOICE_FFMPEG"] = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_FFMPEG") ?? "/opt/homebrew/bin/ffmpeg";
                hostStart.Environment["RADIOMANAGER_IMAGE_ENABLED"] = imageEnabled;
                hostStart.Environment["RADIOMANAGER_IMAGE_ENDPOINT"] = "https://controlled.invalid/openai/v1/";
                hostStart.Environment["RADIOMANAGER_IMAGE_KEY"] = "synthetic-unused";
                hostStart.Environment["RADIOMANAGER_IMAGE_DEPLOYMENT"] = "explicit-image-capability";
            using (var host = Process.Start(hostStart)!)
            {
                Check(await host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) == "Private preparation worker started.", "production private host starts");
                var signal = new ProcessStartInfo("/bin/kill") { UseShellExecute = false }; signal.ArgumentList.Add("-TERM"); signal.ArgumentList.Add(host.Id.ToString());
                using var sender = Process.Start(signal)!; await sender.WaitForExitAsync();
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); Check(host.ExitCode == 0, "production SIGTERM exits gracefully");
            }
            }
            hostStart.Environment["RADIOMANAGER_VOICE_ENABLED"] = "true";
            hostStart.Environment.Remove("RADIOMANAGER_VOICE_KEY");
            using (var invalid = Process.Start(hostStart)!)
            {
                await invalid.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Check(invalid.ExitCode == 1 && (await invalid.StandardError.ReadToEndAsync()).Contains("details suppressed"), "incomplete enabled voice host fails closed");
            }
            pass("production private worker starts with image/voice capabilities disabled/enabled against persisted schema and handles SIGTERM without inference");
        }
        finally { MySqlConnection.ClearAllPools(); await Sql(admin, $"DROP DATABASE `{name}`"); Directory.Delete(root, true); }
    }
    private static Process StartChild(string cs, string root, string marker, string mode)
    {
        var p = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") p.ArgumentList.Add(typeof(RunnerTests).Assembly.Location);
        p.ArgumentList.Add("--runner-child"); p.ArgumentList.Add(root); p.ArgumentList.Add(marker); p.ArgumentList.Add(mode);
        p.Environment["RADIOMANAGER_TEST_MYSQL"] = cs;
        return Process.Start(p)!;
    }
    private static async Task Until(Func<Task<bool>> condition, int seconds = 20)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!await condition()) await Task.Delay(50, timeout.Token);
    }
    private static async Task Sql(MySqlConnection c, string text) { await using var cmd = new MySqlCommand(text, c); await cmd.ExecuteNonQueryAsync(); }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException("Runner assertion failed: " + message); }
}
