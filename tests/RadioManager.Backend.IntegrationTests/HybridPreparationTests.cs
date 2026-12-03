using MySqlConnector;
using RadioManager.Backend;
using RadioManager.Worker;

internal static class HybridPreparationTests
{
    internal static async Task Run(string adminString, Uri endpoint)
    {
        var name = "rmprep_" + Guid.NewGuid().ToString("N");
        var root = Path.Combine(Path.GetTempPath(), name); Directory.CreateDirectory(root);
        await using var admin = new MySqlConnection(adminString); await admin.OpenAsync();
        await Sql(admin, $"CREATE DATABASE `{name}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin");
        var cs = new MySqlConnectionStringBuilder(adminString) { Database = name }.ConnectionString;
        var options = new VectorOptions { IndexName = "rmv_" + name[..24], Model = "controlled", ModelDigest = new string('a', 64), Dimensions = 3 };
        using var http = new HttpClient();
        var store = new QdrantVectorStore(http, endpoint, options);
        var embedding = new Embedding();
        await using var maintenance = new VectorIndexMaintenance(cs, options, embedding, store);
        try
        {
            await SchemaMigrator.ApplyAsync(cs);
            await SchemaMigrator.ApplyAsync(cs); // restart-safe deployment
            await using var sql = new MySqlConnection(cs); await sql.OpenAsync();
            var topics = new TopicService(cs, new ManagedAttachmentStore(root));
            var processing = new ProcessingService(cs);
            var evidence = (await topics.CreateAsync(new("A public reading facility starts welcoming visitors.", "Earlier report", "Retained earlier facts", "Agency"))).Topic;
            // Simulate a predecessor filing so the semantic-only fixture still has exactly one candidate.
            await Sql(sql, "UPDATE TopicLocations SET Folder='Duplicates' WHERE TopicId=@id; UPDATE Topics SET Revision=Revision+1 WHERE Id=@id", ("id", evidence.Id.ToString()));
            evidence = (await topics.GetAsync(evidence.Id))!;
            await Sweep();
            var retrieval = new HybridSearchService(cs, options, embedding, store);
            TextPreparationService Service(HttpClient model, HybridSearchService? search = null) => new(topics, processing, search ?? retrieval, new WebSourceService(), PreparationTests.Model, modelTransport: model);
            async Task<Topic> New(string? content = null) => (await topics.CreateAsync(new(content ?? Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), "", ""))).Topic;
            foreach (var relationship in new[] { "ClearRepeat", "SubstantiveUpdate", "Uncertain" })
            {
                var item = await New();
                var attempt = (await processing.TryClaimAsync(item.Id, TimeSpan.FromSeconds(30)))!;
                using var handler = new ControlledModel { Relationship = relationship }; using var model = new HttpClient(handler);
                var result = await Service(model).PrepareAsync(attempt);
                Check(result.PublishedTopic?.Location.Folder == (relationship == "ClearRepeat" ? SystemFolder.Duplicates : relationship == "Uncertain" ? SystemFolder.Review : SystemFolder.Inbox), "semantic-only evidence outcome " + relationship);
                Check(handler.Calls.GetValueOrDefault("Similarity") == 1 && handler.SimilarityInput.Contains(evidence.Id.ToString()) && handler.SimilarityInput.Contains("Retained earlier facts") && handler.SimilarityInput.Contains("\"Folder\":4") && !handler.SimilarityInput.Contains(item.Id.ToString()) && !handler.SimilarityInput.Contains("SemanticScore") && !handler.SimilarityInput.Contains("\"Rank\""), "review receives current body/location, excludes subject and scores");
                var diagnostic = (await processing.GetPreparationDiagnosticsAsync(attempt)).Single(d => d.Step == PreparationStep.Similarity);
                Check(diagnostic is { Code: PreparationDiagnosticCode.SemanticCheckIncomplete, SemanticCoverageComplete: false, Retrieval.SemanticAvailability: "AvailableCoverageUnproven" }, "fenced persisted successful retrieval still incomplete");
                Check((await processing.GetLatestPreparationDiagnosticsAsync(item.Id)).Single(d => d.Step == PreparationStep.Similarity).Retrieval == diagnostic.Retrieval, "latest diagnostic preserves bounded retrieval evidence");
            }
            // Production durable scheduling claims new work and uses the same hybrid service without maintenance running.
            var queued = await New();
            using (var handler = new ControlledModel { Relationship = "Uncertain" })
            using (var model = new HttpClient(handler))
            {
                var dispatch = new DispatchOptions { BatchSize = 1, Concurrency = 1, Interval = TimeSpan.FromSeconds(1) };
                await using var runner = new DurablePreparationRunner(cs, new PreparationDispatcher(processing, Service(model), dispatch, new TextPreparationOptions()), dispatch);
                await runner.StartAsync();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while ((await topics.GetAsync(queued.Id))!.Location.Folder != SystemFolder.Review) await Task.Delay(30, deadline.Token);
                Check(handler.Calls.GetValueOrDefault("Similarity") == 1 && handler.SimilarityInput.Contains(evidence.Id.ToString()), "production durable preparation runner claims semantic-only evidence without maintenance process");
            }
            // Text remains independently usable for every optional retrieval failure.
            foreach (var failure in new[] { "absent", "outage", "rebuild", "mismatch", "long" })
            {
                var item = await New(evidence.OriginalContent + (failure == "long" ? new string('x', 1000) : ""));
                var attempt = (await processing.TryClaimAsync(item.Id, TimeSpan.FromSeconds(30)))!;
                HybridSearchService selected = failure switch
                {
                    "absent" => new(cs),
                    "outage" => new(cs, options, embedding, new QdrantVectorStore(http, new Uri("http://127.0.0.1:1"), options)),
                    "mismatch" => new(cs, options with { ModelDigest = new string('b', 64) }, embedding, store),
                    _ => retrieval
                };
                var completed = (await maintenance.GetStatusAsync())!.LastCompletedUtc;
                if (failure == "rebuild") await VectorIndexMaintenance.RequestRebuildAsync(cs, options.IndexName);
                using var handler = new ControlledModel { Relationship = "SubstantiveUpdate" }; using var model = new HttpClient(handler);
                Check((await Service(model, selected).PrepareAsync(attempt)).PublishedTopic?.Location.Folder == SystemFolder.Inbox && handler.Calls.GetValueOrDefault("Similarity") == 1, "textual preparation survives " + failure);
                var d = (await processing.GetPreparationDiagnosticsAsync(attempt)).Single(d => d.Step == PreparationStep.Similarity);
                Check(d.Retrieval?.SemanticAvailability == (failure == "absent" ? "NotConfigured" : failure == "outage" ? "UnavailableOrIncompatible" : failure == "long" ? "QueryTooLong" : "IndexNotReady") && !d.SemanticCoverageComplete, "fallback diagnostic " + failure);
                if (failure == "rebuild") await Sql(sql, "UPDATE VectorIndexes SET RebuildRequested=FALSE,LastCompletedUtc=@completed WHERE IndexName=@index", ("index", options.IndexName), ("completed", completed!));
            }
            // Cached clear-repeat must be reconsidered when actual evidence changes after interrupted publication.
            var recovering = await New(); var recovery = (await processing.TryClaimAsync(recovering.Id, TimeSpan.FromSeconds(30)))!;
            await Sql(sql, "CREATE TRIGGER prep_hybrid_fail BEFORE UPDATE ON Topics FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='controlled interruption'");
            try
            {
                using var handler = new ControlledModel { Relationship = "ClearRepeat" }; using var model = new HttpClient(handler);
                await Throws<MySqlException>(() => Service(model).PrepareAsync(recovery));
            }
            finally { await Sql(sql, "DROP TRIGGER prep_hybrid_fail"); }
            evidence = await topics.SaveAsync(evidence.Id, new(evidence.Revision, evidence.OriginalContent, "Changed title", "Substantive fresh facts"));
            evidence = await new CompositionService(cs).MoveToFolderAsync(evidence.Id, evidence.Revision, SystemFolder.Review);
            using (var handler = new ControlledModel())
            using (var model = new HttpClient(handler))
            {
                var result = await Service(model).PrepareAsync(recovery);
                Check(result.PublishedTopic?.Location.Folder == SystemFolder.Inbox && handler.Calls.GetValueOrDefault("Similarity") == 0 && !handler.Calls.ContainsKey("Extraction"), "stale vector rejects changed evidence and cannot reuse cached duplicate judgment");
                Check((await processing.GetPreparationDiagnosticsAsync(recovery)).Single(d => d.Step == PreparationStep.Similarity).Retrieval!.RejectedPoints > 0, "stale vector rejection retained in preparation diagnostic");
            }
            await Sweep();
            var fresh = await New(); var freshAttempt = (await processing.TryClaimAsync(fresh.Id, TimeSpan.FromSeconds(30)))!;
            using (var handler = new ControlledModel { Relationship = "SubstantiveUpdate" })
            using (var model = new HttpClient(handler))
            {
                Check((await Service(model).PrepareAsync(freshAttempt)).PublishedTopic?.Location.Folder == SystemFolder.Inbox && handler.SimilarityInput.Contains("Substantive fresh facts") && handler.SimilarityInput.Contains("\"Folder\":3"), "repaired evidence reloaded from current MySQL location/body");
            }
            // Paused embedding: cancellation and an obsolete attempt must never publish or persist diagnostics.
            foreach (var obsolete in new[] { false, true })
            {
                var item = await New(); var attempt = (await processing.TryClaimAsync(item.Id, TimeSpan.FromSeconds(30)))!;
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                embedding.BeforeQuery = async ct => { entered.SetResult(); await release.Task.WaitAsync(ct); };
                using var cancel = new CancellationTokenSource(); using var handler = new ControlledModel(); using var model = new HttpClient(handler);
                var running = Service(model).PrepareAsync(attempt, cancel.Token);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (obsolete)
                {
                    var current = (await topics.GetAsync(item.Id))!; await processing.StopAsync(item.Id, current.Revision);
                    _ = await processing.TryClaimAsync(item.Id, TimeSpan.FromSeconds(30)); release.SetResult();
                    await Throws<ProcessingOwnershipException>(() => running);
                }
                else { cancel.Cancel(); await Throws<OperationCanceledException>(() => running); }
                embedding.BeforeQuery = null;
                Check((await topics.GetAsync(item.Id))!.FinalContent == "" && (await processing.GetPreparationDiagnosticsAsync(attempt)).All(d => d.Retrieval is null), "semantic work cannot publish or record late evidence " + (obsolete ? "obsolete attempt" : "cancellation"));
            }
            // Remove indexed evidence without repairing Qdrant; no stale/deleted candidate reaches review.
            await Sql(sql, "DELETE FROM ReportHeadlines WHERE TopicId=@id; DELETE FROM TopicLocations WHERE TopicId=@id", ("id", evidence.Id.ToString()));
            await Sql(sql, "DELETE FROM Topics WHERE Id=@id", ("id", evidence.Id.ToString()));
            var deleted = await New(); var deletedAttempt = (await processing.TryClaimAsync(deleted.Id, TimeSpan.FromSeconds(30)))!;
            using (var handler = new ControlledModel())
            using (var model = new HttpClient(handler))
            {
                await Service(model).PrepareAsync(deletedAttempt);
                Check(!handler.SimilarityInput.Contains(evidence.Id.ToString()) && (await processing.GetPreparationDiagnosticsAsync(deletedAttempt)).Single(d => d.Step == PreparationStep.Similarity).Retrieval!.RejectedPoints > 0, "deleted indexed evidence never reaches preparation review");
            }
            var snapshot = await topics.GetAsync(fresh.Id);
            await Sweep();
            Check(await topics.GetAsync(fresh.Id) is { Location.Folder: SystemFolder.Inbox } after && after.Revision == snapshot!.Revision && after.FinalContent == snapshot.FinalContent, "index repair never reprocesses or relocates published material");
            var config = new Dictionary<string, string> { ["INDEX"] = options.IndexName, ["MODEL"] = options.Model, ["DIGEST"] = options.ModelDigest, ["DIMENSIONS"] = "3", ["OLLAMA"] = "http://127.0.0.1:1", ["QDRANT"] = endpoint.ToString() };
            using var shared = VectorServices.FromEnvironment(k => config.GetValueOrDefault(k));
            Check(shared.Options.Identity == options.Identity, "shared private retrieval/maintenance configuration has identical representation");
            Console.WriteLine("PASS hybrid preparation production workflow checks against actual MySQL/Qdrant (controlled embeddings/model responses)");
            async Task Sweep()
            {
                var start = (await maintenance.GetStatusAsync())?.LastCompletedUtc;
                var remaining = start is null ? 1 : 2;
                for (var i = 0; i < 100; i++)
                {
                    await maintenance.RunBatchAsync(); var status = (await maintenance.GetStatusAsync())!;
                    if (status.LastCompletedUtc is not null && status.LastCompletedUtc != start && status.IncompleteMaterials == 0)
                    { if (--remaining == 0) return; start = status.LastCompletedUtc; }
                }
                throw new InvalidOperationException("Preparation fixture sweep bound exceeded");
            }
        }
        finally
        {
            await using var sql = new MySqlConnection(cs); await sql.OpenAsync();
            await using var cmd = new MySqlCommand("SELECT CollectionName FROM VectorCollections WHERE IndexName=@index", sql); cmd.Parameters.AddWithValue("index", options.IndexName);
            var collections = new List<string>(); await using (var r = await cmd.ExecuteReaderAsync()) while (await r.ReadAsync()) collections.Add(r.GetString(0));
            await maintenance.DisposeAsync(); foreach (var collection in collections) await store.DeleteCollectionAsync(collection, default);
            MySqlConnection.ClearAllPools(); await Sql(admin, $"DROP DATABASE `{name}`"); Directory.Delete(root, true);
        }
    }
    private sealed class Embedding : IVectorEmbedding
    {
        internal Func<CancellationToken, Task>? BeforeQuery;
        public Task ValidateIdentityAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<float[]> EmbedDocumentAsync(string text, CancellationToken ct) => Task.FromResult(new[] { 1f, 0f, 0f });
        public async Task<float[]> EmbedQueryAsync(string text, CancellationToken ct) { if (BeforeQuery is not null) await BeforeQuery(ct); return [1f, 0f, 0f]; }
    }
    private static void Check(bool condition, string label) { if (!condition) throw new InvalidOperationException(label); Console.WriteLine("PASS preparation hybrid " + label); }
    private static async Task Throws<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    private static async Task Sql(MySqlConnection c, string text, params (string, object)[] args) { await using var cmd = new MySqlCommand(text, c); foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value); await cmd.ExecuteNonQueryAsync(); }
}
