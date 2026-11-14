using System.Net;
using System.Text;
using System.Text.Json;
using RadioManager.Backend;
using RadioManager.Cloud;
using RadioManager.Storage;
using RadioManager.Telegram;
using RadioManager.Worker;

public static class CloudRuntimeTests
{
    // The suite runner owns and provisions a disposable real Azurite workspace. No production auth bypass.
    public static async Task RunAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        var env = new Dictionary<string, string?>();
        string? Read(string key) => env.GetValueOrDefault(key);
        check(CloudVectorServices.OptionalFromEnvironment(Read) is null, "cloud runtime: disabled embeddings require no provider configuration");
        env["RADIOMANAGER_EMBEDDING_ENDPOINT"] = "https://embedding.invalid/v1/embeddings";
        env["RADIOMANAGER_EMBEDDING_KEY"] = "synthetic-not-a-secret";
        env["RADIOMANAGER_EMBEDDING_MODEL"] = "deployment-a";
        env["RADIOMANAGER_EMBEDDING_VERSION"] = "provider-response-model-v2";
        env["RADIOMANAGER_EMBEDDING_DIMENSIONS"] = "8";
        var config = CloudVectorServices.ReadConfiguration(Read)!;
        check(config.Options.Dimensions == 8 && config.ResponseModelVersion == "provider-response-model-v2", "cloud runtime: explicit response model and dimensions, no hardcoded embedding model");
        var identity = config.Options.Identity;
        env["RADIOMANAGER_EMBEDDING_REVISION"] = "operator-declared-deployment-revision-3";
        var revised = CloudVectorServices.ReadConfiguration(Read)!;
        check(identity != revised.Options.Identity, "cloud runtime: declared deployment revision invalidates representation (not verified weights)");
        env["RADIOMANAGER_EMBEDDING_KEY"] = "another-synthetic-key";
        check(CloudVectorServices.ReadConfiguration(Read)!.Options.Identity == revised.Options.Identity, "cloud runtime: credential rotation does not invalidate representation");
        env.Remove("RADIOMANAGER_EMBEDDING_VERSION");
        await Throws<ArgumentException>(() => Task.FromResult(CloudVectorServices.ReadConfiguration(Read)));
        check(true, "cloud runtime: missing explicit embedding version is closed, never chat or guessed-model fallback");
        check(CloudJobBudget.Read("work", _ => null) == TimeSpan.FromSeconds(885) && CloudJobBudget.Read("reconcile", _ => null) == TimeSpan.FromSeconds(225), "cloud runtime: cleanup headroom beneath actual default replica timeouts");
        await Throws<ArgumentException>(() => Task.FromResult(CloudJobBudget.Read("work", _ => "29")));
        check(true, "cloud runtime: unbounded/too-short job lifetime refused");

        var topics = new CloudTopicService(workspace);
        var processing = new CloudProcessingService(workspace);
        var composition = new CloudCompositionService(workspace);
        await workspace.Queue.ClearMessagesAsync();
        check(await CloudConsole.RunAsync(["initialize"], workspaceFactory: () => workspace, workOptions: Forbidden) == 0, "cloud runtime: initialize is explicit Storage-only and idempotent");
        check(await CloudConsole.RunAsync(["reconcile"], workspaceFactory: () => workspace, workOptions: Forbidden) == 0, "cloud runtime: reconciler constructs no bot/model clients and reads no paid credentials");
        await workspace.Queue.ClearMessagesAsync();
        check(await CloudConsole.RunAsync(["work"], workspaceFactory: () => workspace, workOptions: Forbidden) == 0, "cloud runtime: empty actual queue needs no paid clients");
        check(await CloudConsole.RunAsync(["invalid"], workspaceFactory: () => throw new Exception("must not construct")) == 2, "cloud runtime: closed command refusal before any client construction");

        using var model = new ModelHttp(); using var modelHttp = new HttpClient(model);
        using var telegram = new TelegramHttp(); using var telegramHttp = new HttpClient(telegram);
        using var embed = new EmbeddingHttp("provider-response-model-v2"); using var embedHttp = new HttpClient(embed);
        var options = Options(revised);
        var transports = new CloudWorkerTransports { Preparation = modelHttp, Classifier = modelHttp, Telegram = telegramHttp, Embeddings = embedHttp };
        var one = (await topics.CreateAsync(new("Fictional Rowan may leave Northstar.", "Human title one", "", "synthetic runtime"))).Topic;
        var two = (await topics.CreateAsync(new("Fictional Rowan may leave Northstar.", "Human title two", "", "synthetic runtime"))).Topic;
        await workspace.Queue.ClearMessagesAsync(); // Simulated admission enqueue loss; commits remain.
        await workspace.MutateAsync((tx, _) => { tx.Delete("signal:prepare:" + one.Id.ToString("D")); return Task.FromResult(true); });
        var reconciliation = await new CloudReconciler(workspace).ReconcileAsync();
        check(reconciliation.NotificationSent && await Signal(one.Id) is not null, "cloud runtime: restart repairs lost preparation intent from authoritative current work and wakes due work");
        using (var worker = new CloudWorker(workspace, options, transports))
            check(await worker.RunOnceAsync() == QueueRunResult.Completed, "cloud runtime: actual AzureWorkQueue invokes a real bounded preparation batch");
        var saved = new[] { (await topics.GetAsync(one.Id))!, (await topics.GetAsync(two.Id))! };
        check(saved.Count(t => t.Location.Folder == SystemFolder.Inbox) == 1 && saved.Count(t => t.FinalContent.Length == 0) == 1, "cloud runtime: batch size one, no unbounded process-wide drain");
        check(saved.Single(t => t.FinalContent.Length == 0) is { } pending && await Signal(pending.Id) is not null, "cloud runtime: remaining work retains durable intent after notification acknowledgement");
        using (var restarted = new CloudWorker(workspace, options, transports))
            check(await restarted.RunOnceAsync() == QueueRunResult.Completed, "cloud runtime: fresh worker consumes retained notification after restart");
        check((await topics.GetAsync(one.Id))!.FinalContent.Length > 0 && (await topics.GetAsync(two.Id))!.FinalContent.Length > 0
            && model.Calls.Contains("Extraction") && model.Calls.Contains("Editorial") && model.Calls.Contains("Fidelity"), "cloud runtime: actual specialised workflow publishes preserved identities and manual titles through CloudProcessingService");
        check(telegram.Calls == 0, "cloud runtime: non-Telegram origins never cause bot HTTP sends");

        await FinishVectors();
        var savedVectorConfiguration = Environment.GetEnvironmentVariable("RADIOMANAGER_VECTOR_CONFIGURATION");
        try
        {
            Environment.SetEnvironmentVariable("RADIOMANAGER_VECTOR_CONFIGURATION", "disabled:60000000-0000-0000-0000-000000000001");
            check(await CloudConsole.RunAsync(["reconcile"], workspaceFactory: () => workspace) == 0
                && await (await workspace.ReadAsync()).GetAsync<CloudVectorProgress>(CloudReconciler.VectorProgressKey) is { Enabled: false }
                && await (await workspace.ReadAsync()).GetAsync<CloudWorkSignal>(CloudReconciler.VectorSignalKey) is null,
                "cloud runtime: Storage-only configuration disable retires vector wakes without inference");
            Environment.SetEnvironmentVariable("RADIOMANAGER_VECTOR_CONFIGURATION", "enabled:60000000-0000-0000-0000-000000000002");
            check(await CloudConsole.RunAsync(["reconcile"], workspaceFactory: () => workspace) == 0
                && await (await workspace.ReadAsync()).GetAsync<CloudVectorProgress>(CloudReconciler.VectorProgressKey) is { Enabled: true, CompletedContentIdentity: null }
                && await (await workspace.ReadAsync()).GetAsync<CloudWorkSignal>(CloudReconciler.VectorSignalKey) is not null,
                "cloud runtime: enabling embeddings creates durable work even without an editorial change");
            await FinishVectors();
            Environment.SetEnvironmentVariable("RADIOMANAGER_VECTOR_CONFIGURATION", "enabled:60000000-0000-0000-0000-000000000003");
            check(await CloudConsole.RunAsync(["reconcile"], workspaceFactory: () => workspace) == 0
                && await (await workspace.ReadAsync()).GetAsync<CloudVectorProgress>(CloudReconciler.VectorProgressKey) is { CompletedContentIdentity: null },
                "cloud runtime: changed embedding configuration wakes an otherwise complete unchanged archive");
            await FinishVectors();
            var configuredGeneration = (await workspace.ReadAsync()).Generation;
            check(await CloudConsole.RunAsync(["reconcile"], workspaceFactory: () => workspace) == 0
                && (await workspace.ReadAsync()).Generation == configuredGeneration,
                "cloud runtime: unchanged completed embedding configuration does not grow commit history");
        }
        finally { Environment.SetEnvironmentVariable("RADIOMANAGER_VECTOR_CONFIGURATION", savedVectorConfiguration); }
        await new CloudReconciler(workspace).ReconcileAsync();
        await workspace.Queue.ClearMessagesAsync();
        var idleGeneration = (await workspace.ReadAsync()).Generation;
        var idle = await new CloudReconciler(workspace).ReconcileAsync();
        check(!idle.NotificationSent && (await workspace.ReadAsync()).Generation == idleGeneration,
            "cloud runtime: an unchanged idle workspace creates no commit history or work wake");

        // No Telegram keys/model clients are involved in constructing this committed completion's delivery intent.
        var completion = (await (await workspace.ReadAsync()).ListAsync<CloudCompletionRecord>("completion:")).First();
        const string sourceId = "synthetic:telegram:origin";
        await workspace.MutateAsync((tx, _) =>
        {
            tx.Set(CloudRecords.CompletionKey(completion.AttemptId), completion with { SourceUniqueId = sourceId });
            tx.Set(CloudTelegramRecords.OriginKey(sourceId), new CloudTelegramOrigin(sourceId, 12345, 77, 10, 42, "editor"));
            return Task.FromResult(true);
        });
        await new CloudReconciler(workspace).ReconcileAsync();
        var deliveryKey = CloudTelegramRecords.DeliveryKey(12345, completion.AttemptId.ToString("D"));
        check(await (await workspace.ReadAsync()).GetAsync<CloudTelegramDelivery>(deliveryKey) is { State: "Pending" }, "cloud runtime: Storage-only restart recovers committed completion delivery");
        using (var worker = new CloudWorker(workspace, options, transports)) await worker.RunBatchAsync();
        check(await (await workspace.ReadAsync()).GetAsync<CloudTelegramDelivery>(deliveryKey) is { State: "Sent" } && telegram.Calls == 1, "cloud runtime: injected Telegram HTTP executes the real durable outbox on a work batch");

        // An abandoned business lease, not the queue body, determines when a fresh attempt is permissible.
        var abandoned = (await topics.CreateAsync(new("Fictional Rowan may leave Northstar.", "Abandoned", "", "synthetic runtime"))).Topic;
        var old = (await processing.TryClaimAsync(abandoned.Id, TimeSpan.FromSeconds(120)))!;
        var diagnostic = (await processing.GetDiagnosticsAsync(abandoned.Id))!;
        await workspace.MutateAsync((tx, _) =>
        {
            tx.Set(CloudRecords.ProcessingKey(abandoned.Id), diagnostic with { LeaseUntilUtc = tx.UtcNowLowerBound.AddMinutes(-1) });
            tx.Delete("signal:prepare:" + abandoned.Id.ToString("D")); return Task.FromResult(true);
        });
        await workspace.Queue.ClearMessagesAsync();
        await new CloudReconciler(workspace).ReconcileAsync();
        using (var worker = new CloudWorker(workspace, options, transports)) await worker.RunOnceAsync();
        var recovered = (await processing.GetDiagnosticsAsync(abandoned.Id))!;
        check(recovered.AttemptNumber == 2 && recovered.Stage == ProcessingStage.Completed && (await topics.GetAsync(abandoned.Id))!.FinalContent.Length > 0, "cloud runtime: actual queue-to-work restart replaces expired attempt, never trusts notification as work authority");
        await Throws<ProcessingOwnershipException>(() => processing.PublishAsync(old, new("Stale output.", null, PreparationDisposition.Inbox)));
        check(true, "cloud runtime: pre-restart owner remains fenced");

        var future = (await topics.CreateAsync(new("Fictional Rowan may leave Northstar.", "Future retry", "", "synthetic runtime"))).Topic;
        var attempt = (await processing.TryClaimAsync(future.Id, TimeSpan.FromSeconds(120)))!;
        await processing.RecordFailureAsync(attempt, ProcessingError.ModelUnavailable, false, TimeSpan.FromHours(1));
        await FinishVectors();
        await workspace.Queue.ClearMessagesAsync();
        check(!await new CloudReconciler(workspace).ScheduleAsync(false), "cloud runtime: future retry is durable but scheduled reconciler wakes only due work");
        await workspace.MutateAsync((tx, _) => { tx.Delete("cloud-scheduled-wake"); return Task.FromResult(true); });
        check(await new CloudReconciler(workspace).ScheduleAsync(true) && !await new CloudReconciler(workspace).ScheduleAsync(true), "cloud runtime: after-batch delayed wake is retained and deduplicated");
        await composition.MoveToFolderAsync(future.Id, (await topics.GetAsync(future.Id))!.Revision, SystemFolder.Inbox);

        var held = (await topics.CreateAsync(new("Fictional Rowan may leave Northstar.", "Held", "", "synthetic runtime"))).Topic;
        await processing.TryClaimAsync(held.Id, TimeSpan.FromSeconds(120));
        var stopped = await processing.StopAsync(held.Id, (await topics.GetAsync(held.Id))!.Revision);
        await new CloudReconciler(workspace).RepairPreparationAsync();
        check(stopped.Location.Folder == SystemFolder.RawInput && await Signal(held.Id) is null, "cloud runtime: reconciliation never reopens Stop AI held rows");
        using (var worker = new CloudWorker(workspace, options, transports)) await worker.RunBatchAsync();
        check((await topics.GetAsync(held.Id)) is { Location.Folder: SystemFolder.RawInput, FinalContent.Length: 0 },
            "cloud runtime: implicit work discovery must not reopen Stop AI held rows");
        await composition.MoveToFolderAsync(held.Id, stopped.Revision, SystemFolder.Inbox);

        // Editorial saves emit no preparation work; vector reconciliation independently detects their current representation.
        await FinishVectors();
        var beforeVectors = embed.Calls;
        var edited = (await topics.GetAsync(one.Id))!;
        await topics.SaveAsync(edited.Id, new(edited.Revision, edited.OriginalContent, edited.Title, "An independently edited prepared summary."));
        await new CloudReconciler(workspace).ReconcileAsync();
        check(await (await workspace.ReadAsync()).GetAsync<CloudWorkSignal>(CloudReconciler.VectorSignalKey) is not null && await Signal(edited.Id) is null, "cloud runtime: editorial save repairs vector intent, never preparation intent");
        using (var worker = new CloudWorker(workspace, options, transports)) await worker.RunBatchAsync();
        check(embed.Calls > beforeVectors && (await topics.GetAsync(edited.Id))!.FinalContent == "An independently edited prepared summary.", "cloud runtime: vector maintenance catches up without regenerating editorial content");
        using (var mismatchHttp = new HttpClient(new EmbeddingHttp("wrong-provider-model")))
        using (var service = CloudVectorServices.Create(revised, mismatchHttp))
            await Throws<InvalidDataException>(() => service.Embedding.EmbedQueryAsync("synthetic query", CancellationToken.None));
        check(true, "cloud runtime: actual provider response model mismatch refused");

        // Optional capabilities remain independently configurable, including separate model deployments.
        var privateConfig = new Dictionary<string, string?>
        {
            ["RADIOMANAGER_MODEL_ENDPOINT"] = "https://model.invalid/openai/v1/", ["RADIOMANAGER_MODEL_KEY"] = "synthetic",
            ["RADIOMANAGER_MODEL_DEPLOYMENT"] = "prepare", ["RADIOMANAGER_TELEGRAM_TOKEN"] = "12345:" + new string('x', 30),
            ["RADIOMANAGER_TELEGRAM_USERNAME"] = "synthetic_bot", ["RADIOMANAGER_TELEGRAM_USERS"] = "{\"42\":\"editor\"}",
            ["RADIOMANAGER_RESEARCH_ENABLED"] = "false", ["RADIOMANAGER_IMAGE_ENABLED"] = "true",
            ["RADIOMANAGER_IMAGE_ENDPOINT"] = "https://image.invalid/openai/v1/", ["RADIOMANAGER_IMAGE_KEY"] = "synthetic",
            ["RADIOMANAGER_IMAGE_DEPLOYMENT"] = "vision", ["RADIOMANAGER_VOICE_ENABLED"] = "true",
            ["RADIOMANAGER_VOICE_ENDPOINT"] = "https://speech.invalid/v1/audio/transcriptions", ["RADIOMANAGER_VOICE_KEY"] = "synthetic",
            ["RADIOMANAGER_VOICE_MODEL"] = "speech", ["RADIOMANAGER_VOICE_FFMPEG"] = "/synthetic/not-executed/ffmpeg"
        };
        var features = CloudWorkOptions.Read(privateConfig.GetValueOrDefault);
        check(features.Images?.Model.Deployment == "vision" && features.Speech?.Model == "speech" && features.ResearchModel is null
            && features.Embeddings is null, "cloud runtime: independent image/speech/research switches and deployments survive cloud composition");

        // Actual provider cancellation propagates through the queue cycle; its notification is not acknowledged.
        var cancelled = (await topics.CreateAsync(new("Fictional Rowan may leave Northstar.", "Cancelled", "", "synthetic runtime"))).Topic;
        await workspace.Queue.ClearMessagesAsync(); await new AzureWorkQueue(workspace).WakeAsync(TimeSpan.Zero);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.Before = async token => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); };
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        using (var worker = new CloudWorker(workspace, options, transports))
        {
            var run = worker.RunOnceAsync(stop.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); stop.Cancel();
            await Throws<OperationCanceledException>(() => run);
        }
        model.Before = null;
        check((await topics.GetAsync(cancelled.Id))!.FinalContent.Length == 0 && await Signal(cancelled.Id) is not null
            && (await workspace.Queue.GetPropertiesAsync()).Value.ApproximateMessagesCount > 0,
            "cloud runtime: cancellation reaches actual model HTTP, leaves preparation fenced and queue notification unsettled");
        var cancelledCurrent = (await topics.GetAsync(cancelled.Id))!;
        await processing.StopAsync(cancelled.Id, cancelledCurrent.Revision);
        await composition.MoveToFolderAsync(cancelled.Id, (await topics.GetAsync(cancelled.Id))!.Revision, SystemFolder.Inbox);

        var independent = (await topics.CreateAsync(new("Fictional Rowan may leave Northstar.", "Independent", "", "synthetic runtime"))).Topic;
        embed.Fail = true;
        using (var worker = new CloudWorker(workspace, options, transports)) await worker.RunBatchAsync();
        check((await topics.GetAsync(independent.Id))!.FinalContent.Length > 0
            && await (await workspace.ReadAsync()).GetAsync<CloudWorkSignal>(CloudReconciler.VectorSignalKey) is not null,
            "cloud runtime: embedding outage cannot suppress preparation; vector retry intent remains durable");
        embed.Fail = false;
        await FinishVectors();
        var failingPreparation = (await topics.CreateAsync(new("Fictional Rowan may leave Northstar.", "Preparation outage", "", "synthetic runtime"))).Topic;
        var previousEmbeddingCalls = embed.Calls;
        var preparationFailures = 0;
        model.Before = _ => { preparationFailures++; return Task.FromException(new HttpRequestException("synthetic provider outage")); };
        using (var worker = new CloudWorker(workspace, options, transports)) await worker.RunBatchAsync();
        model.Before = null;
        check(preparationFailures > 0 && embed.Calls > previousEmbeddingCalls
            && ((await topics.GetAsync(failingPreparation.Id))!.FinalContent.Length > 0 || await Signal(failingPreparation.Id) is not null),
            "cloud runtime: actual preparation provider failures cannot suppress vector maintenance or abandon unfinished work");
        var previousError = Console.Error;
        using var errors = new StringWriter();
        try
        {
            Console.SetError(errors);
            check(await CloudConsole.RunAsync(["work"], workspaceFactory: () => throw new InvalidOperationException("SENSITIVE_SENTINEL")) == 1,
                "cloud runtime: unexpected failure has closed exit status");
        }
        finally { Console.SetError(previousError); }
        check(errors.ToString().Trim() == "CloudRuntimeUnavailable", "cloud runtime: no exception, source or configuration content escapes error output");

        CloudWorkOptions Forbidden() => throw new Exception("Paid configuration must not be read.");
        async Task<CloudWorkSignal?> Signal(Guid id) => await (await workspace.ReadAsync()).GetAsync<CloudWorkSignal>("signal:prepare:" + id.ToString("D"));
        async Task FinishVectors()
        {
            using var worker = new CloudWorker(workspace, options, transports);
            for (var i = 0; i < 12; i++)
            {
                await worker.RunBatchAsync();
                if (await (await workspace.ReadAsync()).GetAsync<CloudWorkSignal>(CloudReconciler.VectorSignalKey) is null) return;
                await workspace.MutateAsync((tx, _) => { CloudRecords.Signal(tx, "vector", "workspace", tx.UtcNowLowerBound); return Task.FromResult(true); });
            }
            using var debugServices = CloudVectorServices.Create(revised, embedHttp);
            var debug = await new CloudVectorIndex(workspace, debugServices.Embedding, debugServices.Options).RunBatchAsync();
            throw new Exception("Synthetic vector archive did not converge: " + debug.ToString());
        }
    }

    private static CloudWorkOptions Options(CloudVectorConfiguration vectors) => new()
    {
        Model = new(new Uri("https://model.invalid/openai/v1/"), "synthetic-key", "synthetic-deployment"),
        Telegram = new(12345, "synthetic_bot", "12345:" + new string('x', 30), () => new Dictionary<long, string> { [42] = "editor" }),
        Dispatch = new() { BatchSize = 1, Concurrency = 1 }, Preparation = new() { Lease = TimeSpan.FromSeconds(120), ModelTimeout = TimeSpan.FromSeconds(5), MaximumModelAttempts = 1 },
        Embeddings = vectors
    };
    private static async Task Throws<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception("Expected closed rejection: " + typeof(T).Name); }

    private sealed class TelegramHttp : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Calls++; if (!request.RequestUri!.AbsolutePath.EndsWith("/sendMessage", StringComparison.Ordinal)) throw new Exception("Unexpected synthetic bot route"); return Task.FromResult(Json(new { ok = true, result = new { message_id = 44, chat = new { id = 77 } } })); }
    }
    private sealed class EmbeddingHttp(string responseModel) : HttpMessageHandler
    {
        public int Calls;
        public bool Fail;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Fail) return new(HttpStatusCode.ServiceUnavailable) { RequestMessage = request, Content = new StringContent("synthetic unavailable") };
            Calls++; using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (doc.RootElement.GetProperty("input").ValueKind != JsonValueKind.String) throw new Exception("Expected real single-input embedding contract");
            var response = Json(new { model = responseModel, data = new[] { new { index = 0, embedding = new[] { 1f, 0f, 0f, 0f, 0f, 0f, 0f, 0f } } } });
            response.RequestMessage = request; return response;
        }
    }
    private sealed class ModelHttp : HttpMessageHandler
    {
        public readonly HashSet<string> Calls = [];
        public Func<CancellationToken, Task>? Before;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            var instructions = messages.First(m => m.GetProperty("role").GetString() is "system" or "developer").GetProperty("content").GetString()!;
            var data = messages.Last(m => m.GetProperty("role").GetString() == "user").GetProperty("content").GetString()!;
            using var payload = JsonDocument.Parse(data); var input = payload.RootElement;
            var step = instructions.Contains("Independently compare") ? "Fidelity" : instructions.Contains("Extract central") ? "Extraction" : instructions.Contains("Compare extracted") ? "Similarity" : "Editorial";
            Calls.Add(step);
            if (Before is not null) await Before(ct);
            object output;
            if (step == "Extraction")
            {
                var table = input.GetProperty("PassageTable").EnumerateArray().ToArray();
                output = new { MeaningPassageId = table[0].GetProperty("PassageId").GetString(), Passages = table.Select(p => new { PassageId = p.GetProperty("PassageId").GetString(), ExpressedUncertainty = true }).ToArray(), References = Array.Empty<string>() };
            }
            else if (step == "Editorial") output = new NewsArticle("Fictional Rowan may leave Northstar.");
            else if (step == "Fidelity")
            {
                var evidence = input.GetProperty("Sources").EnumerateArray().Where(s => !string.IsNullOrWhiteSpace(s.GetProperty("Text").GetString()))
                    .Select(s => new SourceEvidence(s.GetProperty("SourceId").GetString()!, s.GetProperty("Text").GetString()!)).ToArray();
                output = new FidelityReview([new(input.GetProperty("Article").GetString()!, evidence, "Equivalent", "Controlled alignment retains uncertainty and the same fictional event.")], []);
            }
            else output = new SimilarityReview(input.GetProperty("CurrentPersistedCandidates").EnumerateArray().Select(c => new SimilarityJudgment(c.GetProperty("Id").GetString()!, "Unrelated", false, "Synthetic unrelated comparison.")).ToArray());
            return Json(new { id = "synthetic", @object = "chat.completion", created = 1, model = "synthetic", choices = new[] { new { index = 0, message = new { role = "assistant", content = JsonSerializer.Serialize(output) }, finish_reason = "stop" } }, usage = new { prompt_tokens = 1, completion_tokens = 1, total_tokens = 2 } });
        }
    }
    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}
