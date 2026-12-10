using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using RadioManager.Backend;
using RadioManager.Cloud;
using RadioManager.Storage;
using RadioManager.Telegram;

public static class CloudRuntimeTests
{
    private const string OriginKey = "RadioManager__PublicOrigin";
    private const string ConsoleOrigin = "https://console.example.test";

    // The suite runner owns and provisions a disposable real Azurite workspace. No production auth bypass.
    public static async Task RunAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        // These cases deliberately leave preparation jobs for a future wake. Keep them out of the shared runtime cases.
        var connection = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_STORAGE")
            ?? throw new InvalidOperationException("Use the isolated Storage fixture.");
        var receiptWorkspace = AzureWorkspace.FromConnectionString(connection, "runtime-held-receipts", "radiomanagertests");
        await receiptWorkspace.InitializeAsync();
        await RetryWithHeldModelAsync(receiptWorkspace, check);
        var inFlightWorkspace = AzureWorkspace.FromConnectionString(connection, "runtime-inflight-receipt", "radiomanagertests");
        await inFlightWorkspace.InitializeAsync();
        await FinishPreparationWithInFlightReceiptAsync(inFlightWorkspace, check);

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
        var transports = new CloudWorkerTransports { Preparation = modelHttp, Telegram = telegramHttp, Embeddings = embedHttp };
        const string sourceId = "telegram:77:10";
        var one = (await topics.CreateAsync(new("Fictional Rowan may leave Northstar.", "Human title one", "", "synthetic runtime", sourceId))).Topic;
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
        foreach (var input in new[] { one, two })
        {
            var published = await topics.GetAsync(input.Id);
            check(published is not null && published.Id == input.Id && published.Title == input.Title
                && published.OriginalContent == input.OriginalContent && published.FinalContent == input.OriginalContent,
                "cloud runtime: the restarted worker publishes the full written story under its original identity and human title");
        }
        check(model.Calls.Contains("Extraction") && !model.Calls.Overlaps(["Headline", "Editorial", "Fidelity"]),
            "cloud runtime: a human-titled written story needs extraction, not generated copy or a model review of human wording");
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

        // A predecessor completion with a Telegram origin can finish without backfilling an acceptance.
        const long legacyBot = 12344;
        var completion = (await (await workspace.ReadAsync()).ListAsync<CloudCompletionRecord>("completion:"))
            .Single(c => c.TopicId == one.Id && c.FinalFolder == SystemFolder.Inbox);
        var deliveryKey = CloudTelegramRecords.DeliveryKey(legacyBot, completion.AttemptId.ToString("D"));
        Task SetLegacyOrigin(long originalMessage) => workspace.MutateAsync((tx, _) =>
        {
            tx.Set(CloudTelegramRecords.OriginKey(sourceId), new CloudTelegramOrigin(sourceId, legacyBot, 77, originalMessage, 42, "editor"));
            CloudRecords.Signal(tx, "delivery", completion.AttemptId.ToString("D"));
            return Task.FromResult(true);
        });
        await SetLegacyOrigin(11);
        await CloudTelegramRecovery.ReconcileAsync(workspace);
        var mismatched = await workspace.ReadAsync();
        check(await mismatched.GetAsync<CloudTelegramDelivery>(deliveryKey) is null &&
            !mismatched.Keys("signal:delivery:" + completion.AttemptId.ToString("D")).Any(),
            "cloud runtime: a Telegram origin pointing at a different original message cannot queue a ready reply");
        await SetLegacyOrigin(10);
        check(await CloudConsole.RunAsync(["reconcile"], workspaceFactory: () => workspace, workOptions: Forbidden) == 0 && telegram.Calls == 0,
            "cloud runtime: storage-only reconciliation of a committed Telegram completion makes no Bot API call");
        var legacyReceiptKey = CloudTelegramRecords.DeliveryKey(legacyBot, CloudTelegramRecords.AcceptedId(legacyBot, 77, 10));
        var legacySnapshot = await workspace.ReadAsync();
        check(await legacySnapshot.GetAsync<CloudTelegramDelivery>(deliveryKey) is { State: "Pending" } &&
            await legacySnapshot.GetAsync<CloudTelegramDelivery>(legacyReceiptKey) is null,
            "cloud runtime: storage-only restart recovers committed completion delivery without inventing a receipt");
        using (var worker = new CloudWorker(workspace, Options(revised, legacyBot), transports)) await worker.RunBatchAsync();
        check(await (await workspace.ReadAsync()).GetAsync<CloudTelegramDelivery>(deliveryKey) is { State: "Sent", ResponseChatId: 77 } &&
            telegram.Attempts is [{ Status: HttpStatusCode.OK } legacy] &&
            IsReply(legacy.Body, 77, 10, $"{completion.Title}\nFinal location: {completion.FinalFolder}\nOpen lead: {ConsoleOrigin}/?topic={completion.TopicId:D}"),
            "cloud runtime: a fresh worker sends the immutable historical ready snapshot to the exact original message");

        // Lose the webhook notification, then reject the first real receipt with Telegram's exact 429 contract.
        const long bot = 12345, sender = 42, chat = 42, message = 500, update = 1500;
        const string original = "A fictional committee may reopen the Southshore library next week.";
        const string address = "📻 News desk";
        const string submitted = address + ": " + original;
        var intake = new CloudTelegramUpdateStore(workspace, bot, "synthetic_bot", new Dictionary<long, string> { [sender] = "editor" });
        string Payload(long updateId) => JsonSerializer.Serialize(new { update_id = updateId, message = new { message_id = message,
            from = new { id = sender, is_bot = false }, chat = new { id = chat, type = "private" }, text = submitted,
            entities = new[] { new { type = "text_mention", offset = 0, length = address.Length, user = new { id = bot } } } } });
        var receiptKey = CloudTelegramRecords.DeliveryKey(bot, CloudTelegramRecords.AcceptedId(bot, chat, message));
        await intake.AcceptAsync(bot, update, Payload(update));
        await workspace.Queue.ClearMessagesAsync();
        var updateKey = $"telegram-update:{bot}:{update:D20}";
        await workspace.MutateAsync((tx, _) => { tx.Delete("signal:telegram:" + updateKey); return Task.FromResult(true); });
        check(await CloudConsole.RunAsync(["reconcile"], workspaceFactory: () => workspace, workOptions: Forbidden) == 0 &&
            await (await workspace.ReadAsync()).GetAsync<CloudWorkSignal>("signal:telegram:" + updateKey) is not null && telegram.Calls == 1,
            "cloud runtime: credential-free reconcile restores a lost accepted-update wake without sending it");

        // Use a separate synthetic bot for this conversation to start without predecessor pacing.
        telegram.ThrottleNext = true;
        bool? preparationSawThrottle = null;
        model.Before = async ct =>
        {
            preparationSawThrottle ??= await (await workspace.ReadAsync(ct)).GetAsync<CloudTelegramDelivery>(receiptKey, ct)
                is { State: "Pending", Diagnostic: "telegram-throttled" };
        };
        try
        {
            using var worker = new CloudWorker(workspace, options, transports);
            check(await worker.RunOnceAsync() == QueueRunResult.Completed, "cloud runtime: fresh queue worker consumes the repaired intake notification");
        }
        finally { model.Before = null; }
        var throttled = await workspace.ReadAsync();
        var receipt = await throttled.GetAsync<CloudTelegramDelivery>(receiptKey);
        var lead = (await throttled.ListAsync<CloudTopicRecord>("topic:")).Single(t => t.SourceUniqueId == $"telegram:{chat}:{message}");
        var prepared = (await throttled.ListAsync<CloudCompletionRecord>("completion:")).Single(c => c.TopicId == lead.Id);
        var readyKey = CloudTelegramRecords.DeliveryKey(bot, prepared.AttemptId.ToString("D"));
        var receiptWake = await throttled.GetAsync<CloudWorkSignal>("signal:telegram:" + receiptKey);
        var readyWake = await throttled.GetAsync<CloudWorkSignal>("signal:telegram:" + readyKey);
        var pace = await throttled.GetAsync<CloudTelegramPacing>($"telegram-pacing:{bot}");
        check(receipt is { State: "Pending", Diagnostic: "telegram-throttled" } &&
            telegram.Attempts.Skip(1).ToArray() is [{ Status: HttpStatusCode.TooManyRequests } first] && IsReply(first.Body, chat, message, "Submission accepted."),
            "cloud runtime: the initial receipt receives a controlled HTTP 429, with no other HTTP send");
        check(preparationSawThrottle == true, "cloud runtime: the first model request sees the persisted receipt throttle before preparation");
        check(lead.OriginalContent == submitted && lead.FinalContent == original,
            "cloud runtime: the addressed story retains the exact written body and untouched intake");
        check(model.Calls.Contains("Headline") && prepared.Title == original.TrimEnd('.') && prepared.FinalFolder is SystemFolder.Inbox or SystemFolder.Review
            && (await processing.GetLatestPreparationDiagnosticsAsync(lead.Id)).Any(d => d.Step == PreparationStep.Fidelity && d.Code == PreparationDiagnosticCode.Validated),
            "cloud runtime: the filed story has an independently checked generated title, not a recovery from a failed model response");
        check(receipt is { RetryAtUtc: DateTime due } && receipt.ReadyAttemptId == prepared.AttemptId && due > throttled.UtcNowLowerBound &&
            receiptWake?.DueAtUtc == due && readyWake?.DueAtUtc >= due && pace?.NotBeforeUtc >= due,
            "cloud runtime: the ready outbox wake and bot-wide pacing remain deferred to the receipt retry deadline");
        using (var early = new CloudWorker(workspace, options, transports)) await early.RunBatchAsync();
        check(telegram.Calls == 2, "cloud runtime: restarting before the throttle deadline issues neither a retry nor an overtaking ready reply");

        // Advance only the fixture's persisted retry/pacing clock; the fresh worker still owns and sends both requests.
        await workspace.MutateAsync(async (tx, ct) =>
        {
            var savedReceipt = (await tx.GetAsync<CloudTelegramDelivery>(receiptKey, ct))!;
            var elapsed = tx.UtcNowLowerBound.AddMinutes(-1);
            tx.Set(receiptKey, savedReceipt with { RetryAtUtc = elapsed });
            tx.Set($"telegram-pacing:{bot}", new CloudTelegramPacing(elapsed));
            return true;
        });
        using (var restarted = new CloudWorker(workspace, options, transports)) await restarted.RunBatchAsync();
        for (var i = 0; i < 4 && telegram.Calls < 4; i++)
        {
            await Task.Delay(1200);
            using var pacedWorker = new CloudWorker(workspace, options, transports);
            await pacedWorker.RunBatchAsync();
        }
        await intake.AcceptAsync(bot, update + 1, Payload(update + 1));
        using (var replay = new CloudWorker(workspace, options, transports)) await replay.RunBatchAsync();
        var delivered = await workspace.ReadAsync();
        check(await delivered.GetAsync<CloudTelegramDelivery>(receiptKey) is { State: "Sent", ResponseChatId: chat } &&
            await delivered.GetAsync<CloudTelegramDelivery>(readyKey) is { State: "Sent", ResponseChatId: chat } &&
            telegram.Attempts.Skip(1).ToArray() is [_, { Status: HttpStatusCode.OK } accepted, { Status: HttpStatusCode.OK } ready] &&
            IsReply(accepted.Body, chat, message, "Submission accepted.") && !accepted.Body.TryGetProperty("reply_markup", out _) &&
            IsReply(ready.Body, chat, message, $"{prepared.Title}\nFinal location: {prepared.FinalFolder}\nOpen lead: {ConsoleOrigin}/?topic={lead.Id:D}") &&
            !delivered.Keys("signal:telegram:" + receiptKey).Any() && !delivered.Keys("signal:telegram:" + readyKey).Any(),
            "cloud runtime: receipt is first successful HTTP reply, then exactly one ready reply; replay leaves both settled");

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

        // Speech and research remain independent; retired picture settings are ignored even when left on.
        var privateConfig = new Dictionary<string, string?>
        {
            ["RADIOMANAGER_MODEL_ENDPOINT"] = "https://model.invalid/openai/v1/", ["RADIOMANAGER_MODEL_KEY"] = "synthetic",
            ["RADIOMANAGER_MODEL_DEPLOYMENT"] = "prepare", ["RADIOMANAGER_TELEGRAM_TOKEN"] = "12345:" + new string('x', 30),
            ["RADIOMANAGER_TELEGRAM_USERNAME"] = "synthetic_bot", ["RADIOMANAGER_TELEGRAM_USERS"] = "{\"42\":\"editor\"}",
            [OriginKey] = ConsoleOrigin,
            ["RADIOMANAGER_RESEARCH_ENABLED"] = "false", ["RADIOMANAGER_IMAGE_ENABLED"] = "true",
            ["RADIOMANAGER_IMAGE_ENDPOINT"] = "not-a-url", ["RADIOMANAGER_VOICE_ENABLED"] = "true",
            ["RADIOMANAGER_VOICE_ENDPOINT"] = "https://speech.invalid/v1/audio/transcriptions", ["RADIOMANAGER_VOICE_KEY"] = "synthetic",
            ["RADIOMANAGER_VOICE_MODEL"] = "speech", ["RADIOMANAGER_VOICE_FFMPEG"] = "/synthetic/not-executed/ffmpeg"
        };
        foreach (var (label, value) in new (string, string?)[]
        {
            ("missing", null), ("HTTP", "http://console.example.test"), ("path", ConsoleOrigin + "/x"),
            ("userinfo", "https://actor@console.example.test"), ("query", ConsoleOrigin + "/?x"), ("fragment", ConsoleOrigin + "/#x")
        })
        {
            privateConfig[OriginKey] = value;
            var rejected = false;
            try { CloudWorkOptions.Read(privateConfig.GetValueOrDefault); }
            catch (ArgumentException error) { rejected = error.Message == "CloudConfigurationInvalid"; }
            check(rejected, "cloud runtime: invalid " + label + " presenter origin fails worker settings with a closed diagnostic");
        }
        privateConfig[OriginKey] = ConsoleOrigin;
        var features = CloudWorkOptions.Read(name => name.StartsWith("RADIOMANAGER_IMAGE_", StringComparison.Ordinal)
            ? throw new InvalidOperationException("Retired image configuration must not be read.") : privateConfig.GetValueOrDefault(name));
        check(features.Telegram.PublicOrigin == new Uri(ConsoleOrigin), "cloud runtime: validated presenter origin reaches the Telegram worker unchanged");
        check(features.Speech?.Model == "speech" && features.ResearchModel is null && features.Embeddings is null,
            "cloud runtime: retired image settings are not read and independent speech/research settings survive cloud composition");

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

        await ReceiptsWhilePreparingAsync(workspace, check);
        await ReceiptRetryDoesNotStarveAsync(workspace, check);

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

    private static async Task RetryWithHeldModelAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        const long bot = 981234, chat = 901722;
        long[] messages = [92001, 92002, 92003];
        var options = Options(null, bot, modelTimeoutSeconds: 80);
        await QueueSubmissionsAsync(workspace, options.Telegram, chat, messages);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = 0;
        using var telegram = new TelegramHttp { ResponseStatus = _ => Interlocked.Increment(ref sends) == 1
            ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK };
        using var telegramHttp = new HttpClient(telegram);
        using var modelHttp = new HttpClient(new ModelHttp { Before = async token =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        } });
        using var worker = new CloudWorker(workspace, options, new() { Telegram = telegramHttp, Preparation = modelHttp });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var run = worker.RunOnceAsync(stop.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), stop.Token);
            var start = Stopwatch.GetTimestamp();
            int settled;
            do
            {
                var snapshot = await workspace.ReadAsync(stop.Token);
                var rows = await snapshot.ListAsync<CloudTelegramDelivery>($"telegram-send:{bot}:", stop.Token);
                settled = messages.Count(id => rows.Any(r => r.Id == CloudTelegramRecords.AcceptedId(bot, chat, id)
                    && r is { Kind: "accepted", State: "Sent", ResponseChatId: chat }));
                if (settled < messages.Length) await Task.Delay(200, stop.Token);
            } while (settled < messages.Length && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(40));
            var attempts = telegram.Attempts;
            var rejections = attempts.Count(a => a.Status == HttpStatusCode.ServiceUnavailable);
            check(!run.IsCompleted && settled == messages.Length && rejections == 1 && attempts.Length == messages.Length + 1 &&
                messages.All(id => attempts.Count(a => a.Status == HttpStatusCode.OK &&
                    IsReply(a.Body, chat, id, "Submission accepted.")) == 1),
                $"cloud runtime: 503 receipts settle once before the held preparation is released (settled {settled}/{messages.Length}, 503s {rejections})");
            check(attempts[0].Status == HttpStatusCode.ServiceUnavailable && attempts.Zip(attempts.Skip(1)).All(pair =>
                Stopwatch.GetElapsedTime(pair.First.Started, pair.Second.Started) >=
                    TimeSpan.FromSeconds(pair.First.Status == HttpStatusCode.ServiceUnavailable ? 5 : 1)),
                "cloud runtime: concurrent receipts honor the bot-wide rejection deadline and ordinary send spacing");
        }
        finally { release.TrySetResult(); await run; }
    }

    private static async Task FinishPreparationWithInFlightReceiptAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        const long bot = 981235, chat = 901723;
        var options = Options(null, bot, modelTimeoutSeconds: 80);
        await QueueSubmissionsAsync(workspace, options.Telegram, chat, [92011, 92012, 92013]);

        var modelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseModel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendStarted = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = 0;
        using var telegram = new TelegramHttp
        {
            ResponseStatus = _ => Interlocked.Increment(ref sends) == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK,
            BeforeResponse = async (body, token) =>
            {
                if (sends == 2) throw new HttpRequestException("Synthetic loss of an already-issued send response.");
                if (sends != 3) return;
                sendStarted.TrySetResult(body.GetProperty("reply_parameters").GetProperty("message_id").GetInt64());
                await releaseSend.Task.WaitAsync(token);
            }
        };
        using var telegramHttp = new HttpClient(telegram);
        using var modelHttp = new HttpClient(new ModelHttp { Before = async token =>
        {
            modelStarted.TrySetResult();
            await releaseModel.Task.WaitAsync(token);
        } });
        using var worker = new CloudWorker(workspace, options, new() { Telegram = telegramHttp, Preparation = modelHttp });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var run = worker.RunOnceAsync(stop.Token);
        string ReceiptKey(long id) => CloudTelegramRecords.DeliveryKey(bot, CloudTelegramRecords.AcceptedId(bot, chat, id));
        try
        {
            await modelStarted.Task.WaitAsync(TimeSpan.FromSeconds(20), stop.Token);
            var sending = await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(20), stop.Token);
            var lost = telegram.Attempts[1].Body.GetProperty("reply_parameters").GetProperty("message_id").GetInt64();
            releaseModel.TrySetResult();
            while (!(await (await workspace.ReadAsync(stop.Token)).ListAsync<CloudCompletionRecord>("completion:", stop.Token)).Any())
                await Task.Delay(100, stop.Token);
            // Leave time for the dispatch task to return after publishing completion. The send is still held.
            await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(1), stop.Token));
            var snapshot = await workspace.ReadAsync(stop.Token);
            check(!run.IsCompleted && await snapshot.GetAsync<CloudTelegramDelivery>(ReceiptKey(sending), stop.Token) is { State: "Sending" },
                "cloud runtime: successful preparation does not cancel or bypass an in-flight receipt send");
            releaseSend.TrySetResult();
            var completed = await run;
            snapshot = await workspace.ReadAsync(stop.Token);
            check(completed == QueueRunResult.Completed &&
                await snapshot.GetAsync<CloudTelegramDelivery>(ReceiptKey(sending), stop.Token) is { State: "Sent", ResponseChatId: chat },
                "cloud runtime: the worker joins and settles the in-flight receipt before acknowledging its wake");
            check(await snapshot.GetAsync<CloudTelegramDelivery>(ReceiptKey(lost), stop.Token) is
                { State: "Uncertain", Diagnostic: "remote-outcome-unknown", ResponseMessageId: null } &&
                !snapshot.Keys("signal:telegram:" + ReceiptKey(lost)).Any() && telegram.Attempts.Count(a =>
                    IsReply(a.Body, chat, lost, "Submission accepted.")) == 1,
                "cloud runtime: a lost response during preparation is quarantined and never blindly retried in the final drain");
        }
        finally { releaseModel.TrySetResult(); releaseSend.TrySetResult(); await run; }
    }

    private static async Task ReceiptsWhilePreparingAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        const long bot = 12346, chat = 721;
        var options = Options(null, bot, modelTimeoutSeconds: 80);
        var messages = Enumerable.Range(710, 11).Select(i => (long)i).ToArray();
        await QueueSubmissionsAsync(workspace, options.Telegram, chat, messages);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var model = new ModelHttp { Before = async token => { entered.TrySetResult(); await release.Task.WaitAsync(token); } };
        using var modelHttp = new HttpClient(model);
        using var telegram = new TelegramHttp(); using var telegramHttp = new HttpClient(telegram);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var worker = new CloudWorker(workspace, options, new() { Preparation = modelHttp, Telegram = telegramHttp });
        var run = worker.RunOnceAsync(stop.Token);
        try
        {
            // The worker may finish the entire paced burst before it starts the model.
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(60), stop.Token);
            var started = Stopwatch.GetTimestamp();
            var settled = 0;
            while (true)
            {
                var snapshot = await workspace.ReadAsync(stop.Token);
                var receipts = await snapshot.ListAsync<CloudTelegramDelivery>($"telegram-send:{bot}:", stop.Token);
                settled = receipts.Count(r => r is { Kind: "accepted", State: "Sent", ResponseChatId: chat });
                if (settled == messages.Length || Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(36)) break;
                await Task.Delay(200, stop.Token);
            }
            check(settled == messages.Length && !run.IsCompleted,
                $"cloud runtime: the entire committed burst settles while the same worker's preparation transport is held (observed {settled}/{messages.Length})");
            var attempts = telegram.Attempts;
            check(attempts.Length == messages.Length && messages.All(id => attempts.Count(a =>
                a.Status == HttpStatusCode.OK && IsReply(a.Body, chat, id, "Submission accepted.") && !a.Body.TryGetProperty("reply_markup", out _)) == 1) &&
                attempts.Zip(attempts.Skip(1)).All(pair => Stopwatch.GetElapsedTime(pair.First.Started, pair.Second.Started) >= TimeSpan.FromSeconds(1)),
                "cloud runtime: the accepted burst replies to each original exactly once and observes bot-wide pacing");
        }
        finally
        {
            release.TrySetResult();
            await run;
        }
        var saved = (await (await workspace.ReadAsync()).ListAsync<CloudTopicRecord>("topic:"))
            .Where(t => messages.Any(id => t.SourceUniqueId == $"telegram:{chat}:{id}")).ToArray();
        check(await run == QueueRunResult.Completed && saved.Length == messages.Length && saved.Count(t => t.FinalContent.Length > 0) == 1,
            "cloud runtime: the single queue worker terminates and prepares only its configured one-topic batch");
    }

    private static async Task ReceiptRetryDoesNotStarveAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        const long bot = 12347, chat = 722;
        var options = Options(null, bot);
        long[] messages = [715, 716];
        await QueueSubmissionsAsync(workspace, options.Telegram, chat, messages);
        long? refusedMessage = null;
        using var telegram = new TelegramHttp { ResponseStatus = body =>
        {
            var original = body.GetProperty("reply_parameters").GetProperty("message_id").GetInt64();
            refusedMessage ??= original;
            return original == refusedMessage ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
        } };
        using var telegramHttp = new HttpClient(telegram);
        using var modelHttp = new HttpClient(new ModelHttp());
        using var worker = new CloudWorker(workspace, options, new() { Preparation = modelHttp, Telegram = telegramHttp });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await worker.RunOnceAsync(stop.Token);
        var failed = refusedMessage.GetValueOrDefault();
        var healthy = messages.Single(id => id != failed);
        string ReceiptKey(long id) => CloudTelegramRecords.DeliveryKey(bot, CloudTelegramRecords.AcceptedId(bot, chat, id));
        var snapshot = await workspace.ReadAsync(stop.Token);
        var retry = await snapshot.GetAsync<CloudTelegramDelivery>(ReceiptKey(failed), stop.Token);
        var signal = await snapshot.GetAsync<CloudWorkSignal>("signal:telegram:" + ReceiptKey(failed), stop.Token);
        var untilDue = retry?.RetryAtUtc - snapshot.UtcNowLowerBound;
        check(telegram.Attempts is [{ Status: HttpStatusCode.ServiceUnavailable } first] && IsReply(first.Body, chat, failed, "Submission accepted.") &&
            retry is { State: "Pending", Diagnostic: "telegram-rejected-retry" } && signal?.DueAtUtc == retry.RetryAtUtc &&
            untilDue > TimeSpan.Zero && untilDue <= TimeSpan.FromSeconds(7),
            "cloud runtime: a known receipt rejection terminates the batch without spinning and retains its actual retry deadline");

        // Wait for the real persisted deadline; do not rewrite pacing or retry state to arrange the result.
        await Task.Delay(untilDue!.Value + TimeSpan.FromSeconds(1), stop.Token);
        await worker.RunBatchAsync(stop.Token);
        snapshot = await workspace.ReadAsync(stop.Token);
        var healthyReplies = telegram.Attempts.Count(a => a.Status == HttpStatusCode.OK && IsReply(a.Body, chat, healthy, "Submission accepted."));
        check(healthyReplies == 1 && await snapshot.GetAsync<CloudTelegramDelivery>(ReceiptKey(healthy), stop.Token) is { State: "Sent" } &&
            await snapshot.GetAsync<CloudTelegramDelivery>(ReceiptKey(failed), stop.Token) is { State: "Pending" },
            $"cloud runtime: an eligible receipt is not starved by an older repeatedly rejected receipt (healthy receipts: {healthyReplies}/1)");
    }

    private static async Task QueueSubmissionsAsync(AzureWorkspace workspace, CloudTelegramOptions options, long chat, long[] messages)
    {
        const long sender = 42;
        var intake = new CloudTelegramUpdateStore(workspace, options.BotId, options.Username, options.CurrentApproved());
        await workspace.Queue.ClearMessagesAsync();
        foreach (var message in messages)
            await intake.AcceptAsync(options.BotId, message, JsonSerializer.Serialize(new { update_id = message, message = new
            {
                message_id = message, from = new { id = sender, is_bot = false }, chat = new { id = chat, type = "private" },
                text = $"/add_news Fictional council {message} may restore its park."
            } }));
    }

    private static CloudWorkOptions Options(CloudVectorConfiguration? vectors, long bot = 12345, int modelTimeoutSeconds = 5) => new()
    {
        Model = new(new Uri("https://model.invalid/openai/v1/"), "synthetic-key", "synthetic-deployment"),
        Telegram = new(bot, "synthetic_bot", $"{bot}:" + new string('x', 30), () => new Dictionary<long, string> { [42] = "editor" }, new Uri(ConsoleOrigin)),
        Dispatch = new() { BatchSize = 1, Concurrency = 1 }, Preparation = new() { Lease = TimeSpan.FromSeconds(120), ModelTimeout = TimeSpan.FromSeconds(modelTimeoutSeconds), MaximumModelAttempts = 1 },
        Embeddings = vectors
    };
    private static async Task Throws<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception("Expected closed rejection: " + typeof(T).Name); }

    private static bool IsReply(JsonElement body, long chat, long message, string text) => body.GetProperty("chat_id").GetInt64() == chat &&
        body.GetProperty("text").GetString() == text && !body.TryGetProperty("parse_mode", out _) &&
        body.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean() &&
        body.TryGetProperty("reply_parameters", out var reply) && reply.GetProperty("message_id").GetInt64() == message &&
        !reply.GetProperty("allow_sending_without_reply").GetBoolean();

    private sealed record SendAttempt(JsonElement Body, HttpStatusCode Status, long Started);
    private sealed class TelegramHttp : HttpMessageHandler
    {
        public bool ThrottleNext;
        public Func<JsonElement, HttpStatusCode>? ResponseStatus;
        public Func<JsonElement, CancellationToken, Task>? BeforeResponse;
        private readonly ConcurrentQueue<SendAttempt> attempts = new();
        public SendAttempt[] Attempts => attempts.ToArray();
        public int Calls => attempts.Count;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var started = Stopwatch.GetTimestamp();
            if (!request.RequestUri!.AbsolutePath.EndsWith("/sendMessage", StringComparison.Ordinal)) throw new Exception("Unexpected synthetic bot route");
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = doc.RootElement.Clone();
            var status = ThrottleNext ? HttpStatusCode.TooManyRequests : ResponseStatus?.Invoke(body) ?? HttpStatusCode.OK;
            attempts.Enqueue(new(body, status, started));
            ThrottleNext = false;
            if (BeforeResponse is not null) await BeforeResponse(body, ct);
            if (status == HttpStatusCode.TooManyRequests)
            {
                var throttle = Json(new { ok = false, error_code = 429, parameters = new { retry_after = 60 } });
                throttle.StatusCode = status; return throttle;
            }
            if (status != HttpStatusCode.OK)
            {
                var rejection = Json(new { ok = false, error_code = (int)status });
                rejection.StatusCode = status; return rejection;
            }
            return Json(new { ok = true, result = new { message_id = 44 + Calls, chat = new { id = body.GetProperty("chat_id").GetInt64() } } });
        }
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
            var step = instructions.Contains("Independently compare") ? "Fidelity" : instructions.Contains("Extract central") ? "Extraction" :
                instructions.Contains("Generate a short factual") ? "Headline" : instructions.Contains("Compare extracted") ? "Similarity" : "Editorial";
            Calls.Add(step);
            if (Before is not null) await Before(ct);
            object output;
            if (step == "Extraction")
            {
                var table = input.GetProperty("PassageTable").EnumerateArray().ToArray();
                output = new { MeaningPassageId = table[0].GetProperty("PassageId").GetString(), Passages = table.Select(p => new { PassageId = p.GetProperty("PassageId").GetString(), ExpressedUncertainty = true }).ToArray(), References = Array.Empty<string>() };
            }
            else if (step == "Headline")
            {
                var claim = input.GetProperty("ClaimTable")[0];
                output = new NewsHeadline(claim.GetProperty("Text").GetString()!.TrimEnd('.'), [claim.GetProperty("ClaimId").GetString()!]);
            }
            else if (step == "Editorial") output = new NewsArticle(input.GetProperty("ExtractedNews").GetProperty("Meaning").GetString()!);
            else if (step == "Fidelity")
            {
                const string reason = "Controlled alignment retains uncertainty and the same fictional event.";
                var headline = input.TryGetProperty("GeneratedTitle", out var title) ? title.GetString() : null;
                SourceEvidence[] headlineEvidence = headline is null ? [] : input.GetProperty("HeadlineClaimTable").EnumerateArray().Take(1)
                    .Select(c => new SourceEvidence(c.GetProperty("SourceId").GetString()!, c.GetProperty("Text").GetString()!)).ToArray();
                if (!input.TryGetProperty("Article", out var article)) output = new FidelityPassage(headline!, headlineEvidence, "Supported", reason);
                else
                {
                    var evidence = input.GetProperty("Sources").EnumerateArray().Where(s => !string.IsNullOrWhiteSpace(s.GetProperty("Text").GetString()))
                        .Select(s => new SourceEvidence(s.GetProperty("SourceId").GetString()!, s.GetProperty("Text").GetString()!)).ToArray();
                    output = new FidelityReview([new(article.GetString()!, evidence, "Equivalent", reason)],
                        headline is null ? [] : [new(headline, headlineEvidence, "Supported", reason)]);
                }
            }
            else output = new SimilarityReview(input.GetProperty("CurrentPersistedCandidates").EnumerateArray().Select(c => new SimilarityJudgment(c.GetProperty("Id").GetString()!, "Unrelated", false, "Synthetic unrelated comparison.")).ToArray());
            return Json(new { id = "synthetic", @object = "chat.completion", created = 1, model = "synthetic", choices = new[] { new { index = 0, message = new { role = "assistant", content = JsonSerializer.Serialize(output) }, finish_reason = "stop" } }, usage = new { prompt_tokens = 1, completion_tokens = 1, total_tokens = 2 } });
        }
    }
    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}
