using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;

internal static class VectorTests
{
    public static async Task Run(string adminString)
    {
        var endpoint = new Uri(Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_QDRANT") ?? throw new InvalidOperationException("Disposable Qdrant endpoint required."));
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(2) }) { Timeout = TimeSpan.FromSeconds(40) };
        var database = "rmvector_" + Guid.NewGuid().ToString("N");
        var root = Path.Combine(Path.GetTempPath(), database); Directory.CreateDirectory(root);
        await using var admin = new MySqlConnection(adminString); await admin.OpenAsync();
        await Sql(admin, $"CREATE DATABASE `{database}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin");
        var cs = new MySqlConnectionStringBuilder(adminString) { Database = database }.ConnectionString;
        var options = new VectorOptions { IndexName = "rmv_test_" + Guid.NewGuid().ToString("N")[..12], Model = "controlled", ModelDigest = new string('a', 64), Dimensions = 3, BatchSize = 2 };
        var embedding = new Controlled();
        var store = new QdrantVectorStore(http, endpoint, options);
        VectorIndexMaintenance New(VectorOptions? o = null, IVectorEmbedding? e = null, QdrantVectorStore? q = null) => new(cs, o ?? options, e ?? embedding, q ?? store);
        VectorIndexMaintenance? maintenance = null;
        var allCollections = new HashSet<string>();
        var passed = 0;
        void Check(bool condition, string label)
        { if (!condition) throw new InvalidOperationException("Vector test failed: " + label); Console.WriteLine("PASS vector " + label); passed++; }
        async Task Sweep(VectorIndexMaintenance m, int bound = 100)
        {
            var start = (await m.GetStatusAsync())?.LastCompletedUtc;
            var required = start is null ? 1 : 2;
            for (var i = 0; i < bound; i++)
            {
                await m.RunBatchAsync();
                var status = (await m.GetStatusAsync())!;
                if (status.Collection is { } name) allCollections.Add(name);
                if (status.LastCompletedUtc is not null && status.LastCompletedUtc != start && status.IncompleteMaterials == 0)
                {
                    if (--required == 0) return;
                    start = status.LastCompletedUtc;
                }
            }
            throw new InvalidOperationException("Vector sweep did not complete within bounded fixture attempts.");
        }
        async Task<List<JsonElement>> Points(string collection)
        {
            using var response = await http.PostAsJsonAsync(new Uri(endpoint, "collections/" + collection + "/points/scroll"), new { limit = 1000, with_payload = true, with_vector = false });
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.GetProperty("result").GetProperty("points").EnumerateArray().Select(v => v.Clone()).ToList();
        }
        async Task<string> Snapshot(MySqlConnection sql)
        {
            await using var cmd = new MySqlCommand("SELECT t.Id,t.OriginalContent,t.Title,t.FinalContent,t.Source,t.Revision,l.Folder,l.EpisodeId,l.EpisodeOrder FROM Topics t JOIN TopicLocations l ON l.TopicId=t.Id ORDER BY t.Id", sql);
            await using var reader = await cmd.ExecuteReaderAsync(); var values = new List<string>();
            while (await reader.ReadAsync()) values.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i).ToString())));
            return string.Join('\n', values);
        }
        try
        {
            await SchemaMigrator.ApplyAsync(cs);
            await using var sql = new MySqlConnection(cs); await sql.OpenAsync();
            var topics = new TopicService(cs, new ManagedAttachmentStore(root));
            var ids = new List<Guid>();
            for (var i = 0; i < 6; i++)
            {
                var topic = (await topics.CreateAsync(new("original " + i, "Title " + i, "prepared " + i, "source " + i))).Topic;
                ids.Add(topic.Id);
                await Sql(sql, "UPDATE TopicLocations SET Folder=@folder WHERE TopicId=@id", ("folder", TopicService.FolderNames[i]), ("id", topic.Id.ToString()));
            }
            var longMaterial = string.Concat(Enumerable.Range(0, 80).Select(i => $"Library source paragraph number {i:D3}: actual retained facts and uncertainty.\n")) + "TAIL-COVERAGE-MARKER";
            var longTopic = (await topics.CreateAsync(new(longMaterial, "Long library", "", "long source"))).Topic;
            ids.Add(longTopic.Id);
            var historical = Guid.NewGuid(); var current = Guid.NewGuid();
            foreach (var (id, theme, date) in new[] { (historical, "Historical harbour", "2025-01-02"), (current, "Current library", "2026-11-10") })
            {
                await Sql(sql, "INSERT INTO Episodes (Id,Theme,BroadcastDate,Aired) VALUES (@id,@theme,@date,@aired)", ("id", id.ToString()), ("theme", theme), ("date", date), ("aired", id == historical));
                await Sql(sql, "INSERT INTO EpisodeRevisions (EpisodeId) VALUES (@id)", ("id", id.ToString()));
            }
            await Sql(sql, "UPDATE CurrentEpisode SET EpisodeId=@id WHERE Singleton=1", ("id", current.ToString()));
            await Sql(sql, "UPDATE TopicLocations SET Folder=NULL,EpisodeId=@episode,EpisodeOrder=0 WHERE TopicId=@id", ("episode", historical.ToString()), ("id", ids[0].ToString()));
            var before = await Snapshot(sql);
            maintenance = New(); await Sweep(maintenance);
            var first = (await maintenance.GetStatusAsync())!; var points = await Points(first.Collection!);
            Check(first.IndexedMaterials == 9 && first.IncompleteMaterials == 0 && points.Count > 9, "existing topics in every folder and current/historical episodes; long chunks");
            Check(embedding.Inputs.Any(t => t.Contains("TAIL-COVERAGE-MARKER", StringComparison.Ordinal)) && embedding.Inputs.All(t => t.Length <= options.ChunkCharacters), "long input includes tail and bounded complete chunk coverage");
            Check(await Snapshot(sql) == before, "indexing leaves all originals, editorial fields, revisions and locations unchanged");
            await HybridChecks(cs, sql, options, embedding, store, maintenance, topics, ids, historical, current, Check, Sweep, http, endpoint);
            first = (await maintenance.GetStatusAsync())!;
            var calls = embedding.Calls;
            await Sweep(maintenance);
            Check(embedding.Calls == calls && (await Points(first.Collection!)).Count == points.Count, "repeat sweep idempotence without repeated embeddings");
            await using (var successor = New())
            {
                await successor.RunBatchAsync();
                Check((await successor.GetStatusAsync())!.Collection == first.Collection, "clean checkpoint handoff lets other maintenance nodes resume without starvation");
            }

            await Sql(sql, "UPDATE Topics SET Title='edited headline',OriginalContent='corrected original',FinalContent='prepared correction',Source='edited sender',Revision=Revision+1 WHERE Id=@id", ("id", longTopic.Id.ToString()));
            await Sql(sql, "UPDATE Episodes SET Theme='Changed harbour',BroadcastDate='2025-02-03',Aired=FALSE WHERE Id=@id", ("id", historical.ToString()));
            await Sweep(maintenance); points = await Points(first.Collection!);
            Check(points.Count(p => p.GetProperty("payload").GetProperty("material").GetString() == "t:" + longTopic.Id) == 1 && embedding.Inputs.Any(t => t.Contains("edited sender")) && embedding.Inputs.Any(t => t.Contains("Changed harbour")), "text/source/episode edits replace representations and remove obsolete chunks");
            await Sql(sql, "DELETE FROM ReportHeadlines WHERE TopicId=@id; DELETE FROM TopicLocations WHERE TopicId=@id", ("id", ids[1].ToString()));
            await Sql(sql, "DELETE FROM Topics WHERE Id=@id", ("id", ids[1].ToString()));
            await Sweep(maintenance);
            Check(!(await Points(first.Collection!)).Any(p => p.GetProperty("payload").GetProperty("material").GetString() == "t:" + ids[1]), "deleted-record cleanup");

            // A finite sweep cannot be kept open by arrivals beyond its captured upper key.
            var startPass = Convert.ToInt64(await Scalar(sql, "SELECT PassNumber FROM VectorIndexes WHERE IndexName=@index", ("index", options.IndexName)));
            await maintenance.RunBatchAsync(); await maintenance.RunBatchAsync();
            var cursorKey = (string)(await Scalar(sql, "SELECT CursorKey FROM VectorIndexes WHERE IndexName=@index", ("index", options.IndexName)))!;
            var upperKey = (string)(await Scalar(sql, "SELECT PassEndKey FROM VectorIndexes WHERE IndexName=@index", ("index", options.IndexName)))!;
            var lateKeys = new[] { "00000000-0000-0000-0000-000000000002", "ffffffff-ffff-ffff-ffff-ffffffffffff" };
            foreach (var id in lateKeys)
            {
                await Sql(sql, "INSERT INTO Topics (Id,OriginalContent,FinalContent,Source) VALUES (@id,'late synthetic material','','fixture')", ("id", id));
                await Sql(sql, "INSERT INTO TopicLocations (TopicId,Folder) VALUES (@id,'Raw Input')", ("id", id));
            }
            Check(string.CompareOrdinal("t:" + lateKeys[0], cursorKey) < 0 && string.CompareOrdinal("t:" + lateKeys[1], upperKey) > 0, "sweep fixture inserts behind cursor and beyond fixed upper key");
            for (var i = 0; i < 40 && Convert.ToInt64(await Scalar(sql, "SELECT PassNumber FROM VectorIndexes WHERE IndexName=@index", ("index", options.IndexName))) == startPass; i++) await maintenance.RunBatchAsync();
            Check(Convert.ToInt64(await Scalar(sql, "SELECT PassNumber FROM VectorIndexes WHERE IndexName=@index", ("index", options.IndexName))) > startPass, "captured upper key keeps sweep finite despite arrivals");
            await Sweep(maintenance);
            Check((await Points(first.Collection!)).Count(p => lateKeys.Contains(p.GetProperty("payload").GetProperty("material").GetString()![2..])) == 2, "next fair sweep discovers arrivals on both sides of prior cursor");
            foreach (var id in lateKeys)
            {
                await Sql(sql, "DELETE FROM TopicLocations WHERE TopicId=@id", ("id", id));
                await Sql(sql, "DELETE FROM Topics WHERE Id=@id", ("id", id));
            }
            var temporaryEpisode = Guid.NewGuid().ToString();
            await Sql(sql, "INSERT INTO Episodes (Id,Theme,Aired) VALUES (@id,'Temporary historical episode',TRUE)", ("id", temporaryEpisode));
            await Sql(sql, "INSERT INTO EpisodeRevisions (EpisodeId) VALUES (@id)", ("id", temporaryEpisode));
            await Sweep(maintenance);
            await Sql(sql, "DELETE FROM EpisodeRevisions WHERE EpisodeId=@id", ("id", temporaryEpisode));
            await Sql(sql, "DELETE FROM Episodes WHERE Id=@id", ("id", temporaryEpisode));
            await Sweep(maintenance);
            Check(!(await Points(first.Collection!)).Any(p => p.GetProperty("payload").GetProperty("material").GetString() == "e:" + temporaryEpisode), "deleted episode removes its derived representation");

            var changedId = ids[2]; var once = false;
            await Sql(sql, "UPDATE Topics SET Source='before concurrent edit' WHERE Id=@id", ("id", changedId.ToString()));
            embedding.Before = async text =>
            {
                if (!once && text.Contains("before concurrent edit"))
                { once = true; await Sql(sql, "UPDATE Topics SET Source='after concurrent edit' WHERE Id=@id", ("id", changedId.ToString())); }
            };
            // Walk far enough to encounter the racing record, then inspect before the following sweep heals it.
            for (var i = 0; i < 15 && !once; i++) await maintenance.RunBatchAsync();
            Check(once && (await maintenance.GetStatusAsync())!.LastCompletedUtc is null, "edit during embedding cannot publish stale successful coverage");
            embedding.Before = null; await Sweep(maintenance);
            Check(embedding.Inputs.Any(t => t.Contains("after concurrent edit")), "concurrent edit recovered on following fair sweep");

            embedding.FailText = "original 3";
            await Sql(sql, "UPDATE Topics SET Source='force failed item refresh' WHERE Id=@id", ("id", ids[3].ToString()));
            await Sql(sql, "UPDATE Topics SET Source='healthy later item refresh' WHERE Id=@id", ("id", ids[4].ToString()));
            for (var i = 0; i < 18; i++) await maintenance.RunBatchAsync();
            var failed = (await maintenance.GetStatusAsync())!;
            Check(failed.LastCompletedUtc is null && failed.IncompleteMaterials >= 1 && embedding.Inputs.Any(t => t.Contains("healthy later item refresh")), "one failing record remains incomplete without starving others");
            embedding.FailText = null; await Sweep(maintenance);
            Check((await maintenance.GetStatusAsync())!.IncompleteMaterials == 0, "embedding failure recovery");

            await VectorIndexMaintenance.RequestRebuildAsync(cs, options.IndexName);
            Check((await maintenance.GetStatusAsync())!.RebuildRequested && (await maintenance.GetStatusAsync())!.LastCompletedUtc is null, "explicit reconstruction immediately invalidates completed coverage");
            await maintenance.RunBatchAsync(); var partial = (await maintenance.GetStatusAsync())!; allCollections.Add(partial.Collection!);
            Check(partial.Collection != first.Collection && partial.LastCompletedUtc is null, "partial rebuild has isolated generation and incomplete state");
            await maintenance.DisposeAsync(); maintenance = New(); await Sweep(maintenance);
            var restarted = (await maintenance.GetStatusAsync())!;
            Check(restarted.Collection == partial.Collection && restarted.IndexedMaterials == 8, "clean partial rebuild checkpoint safely resumes across service restarts");
            await store.DeleteCollectionAsync(restarted.Collection!, default);
            await maintenance.RunBatchAsync(); var loss = (await maintenance.GetStatusAsync())!;
            Check(loss.Collection != restarted.Collection && loss.LastCompletedUtc is null, "collection loss triggers isolated complete reconstruction");
            await Sweep(maintenance);

            // Stop the authoritative lock session while a controlled embed is pending. A replacement owns
            // a different collection before the old continuation returns; it cannot publish into that generation.
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await Sql(sql, "UPDATE Topics SET Source='blocked stale writer' WHERE Id=@id", ("id", ids[5].ToString()));
            embedding.Before = async text => { if (text.Contains("blocked stale writer")) { entered.TrySetResult(); await resume.Task; } };
            async Task AdvanceUntilBlocked()
            { for (var i = 0; i < 20 && !entered.Task.IsCompleted; i++) await maintenance.RunBatchAsync(); }
            var stale = AdvanceUntilBlocked(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using (var concurrent = New()) Check(!await concurrent.RunBatchAsync(), "concurrent writer cannot acquire in-flight session");
            var lockName = "rm-vector-" + Hash(database + ":" + options.IndexName)[..40];
            var session = Convert.ToInt64(await Scalar(sql, "SELECT IS_USED_LOCK(@name)", ("name", lockName)));
            await Sql(sql, "KILL CONNECTION " + session.ToString(System.Globalization.CultureInfo.InvariantCulture));
            embedding.Before = null;
            await using (var replacement = New())
            {
                await Sweep(replacement); var replacementState = (await replacement.GetStatusAsync())!;
                resume.TrySetResult();
                try { await stale; throw new InvalidOperationException("Stale session unexpectedly succeeded."); } catch (Exception ex) when (ex is MySqlException or System.Net.Sockets.SocketException or InvalidOperationException && ex.Message != "Stale session unexpectedly succeeded.") { }
                Check((await replacement.GetStatusAsync())!.Collection == replacementState.Collection && (await replacement.GetStatusAsync())!.LastCompletedUtc is not null, "lost-session stale continuation cannot claim or mutate replacement generation");
            }
            await maintenance.DisposeAsync(); maintenance = New(); await Sweep(maintenance);

            // Cancellation after the first chunk is written makes partial material visibly incomplete.
            using (var cancel = new CancellationTokenSource())
            {
                var n = 0;
                await Sql(sql, "UPDATE Topics SET OriginalContent=@text,Source='interrupt-chunks' WHERE Id=@id", ("text", longMaterial), ("id", longTopic.Id.ToString()));
                embedding.Before = text => { if (text.Contains("Library source paragraph") && ++n == 2) cancel.Cancel(); return Task.CompletedTask; };
                try { for (var i = 0; i < 20; i++) await maintenance.RunBatchAsync(cancel.Token); }
                catch (OperationCanceledException) { }
                embedding.Before = null;
                Check(cancel.IsCancellationRequested && (await maintenance.GetStatusAsync())!.LastCompletedUtc is null, "interrupted chunk writes never claim complete coverage");
            }
            await maintenance.DisposeAsync(); maintenance = New(); await Sweep(maintenance);
            Check((await maintenance.GetStatusAsync())!.IncompleteMaterials == 0, "restart repairs interrupted chunk writes");

            var oldIdentity = (await maintenance.GetStatusAsync())!.Representation;
            await maintenance.DisposeAsync(); maintenance = null;
            var changed = options with { ModelDigest = new string('b', 64), Dimensions = 4, ChunkCharacters = 800 };
            var changedEmbed = new Controlled { Dimensions = 4 };
            var changedStore = new QdrantVectorStore(http, endpoint, changed);
            maintenance = New(changed, changedEmbed, changedStore); await Sweep(maintenance);
            Check((await maintenance.GetStatusAsync())!.Representation == VectorMaterial.GenerationRepresentation(changed)
                && (await maintenance.GetStatusAsync())!.Representation != oldIdentity && await changedStore.ExistsAsync((await maintenance.GetStatusAsync())!.Collection!, 4, default), "model/dimension/chunk changes isolate incompatible representations");
            await maintenance.DisposeAsync(); maintenance = null;

            using (var brokenHttp = new HttpClient(new FailureHandler()))
            {
                await using var broken = New(q: new QdrantVectorStore(brokenHttp, endpoint, options));
                try { await broken.RunBatchAsync(); throw new InvalidOperationException("Unexpected endpoint success"); }
                catch (HttpRequestException) { }
                var edited = await topics.GetAsync(ids[4]);
                await topics.SaveAsync(ids[4], new(edited!.Revision, "text during outage", "outage headline", "outage prepared"));
                Check((await new TextSearchService(cs).SearchAsync("outage")).Hits.Count != 0 && !(await new TextSearchService(cs).SearchAsync("outage")).SemanticCoverageComplete, "Qdrant outage leaves editing and text fallback available/incomplete");
            }
            maintenance = New(); await Sweep(maintenance);
            Check((await maintenance.GetStatusAsync())!.LastCompletedUtc is not null, "endpoint outage recovery reconstructs index");

            var oversized = (await topics.CreateAsync(new("bounded before over-limit", "Oversize fixture", "", "synthetic"))).Topic;
            await Sweep(maintenance);
            oversized = await topics.SaveAsync(oversized.Id, new(oversized.Revision, new string('x', options.MaximumMaterialCharacters + 1), oversized.Title, ""));
            for (var i = 0; i < 18; i++) await maintenance.RunBatchAsync();
            Check((await maintenance.GetStatusAsync())!.LastCompletedUtc is null &&
                await Scalar(sql, "SELECT Failure FROM VectorMaterials WHERE IndexName=@index AND MaterialKey=@key", ("index", options.IndexName), ("key", "t:" + oversized.Id)) as string == "MaterialTooLarge", "persisted over-limit material has explicit incomplete diagnostic");
            Check(!(await Points((await maintenance.GetStatusAsync())!.Collection!)).Any(p => p.GetProperty("payload").GetProperty("material").GetString() == "t:" + oversized.Id), "obsolete vectors removed when changed material exceeds indexing bound");
            await topics.SaveAsync(oversized.Id, new(oversized.Revision, "corrected bounded input", oversized.Title, ""));
            await Sweep(maintenance);
            Check((await maintenance.GetStatusAsync())!.IncompleteMaterials == 0, "oversized record recovery retains fair progress");

            var queryHandler = new OllamaHandler(options, "{\"embeddings\":[[1,0,0]]}");
            using (var queryHttp = new HttpClient(queryHandler))
            {
                var queryEmbedding = new OllamaVectorEmbedding(queryHttp, endpoint, options);
                await queryEmbedding.EmbedQueryAsync("bounded query", default);
                Check(queryHandler.LastInput == options.QueryPrefix + "bounded query", "production query embedding uses configured query prefix");
                try { await queryEmbedding.EmbedQueryAsync(new string('x', 901), default); throw new Exception("Unexpected long query acceptance"); }
                catch (ArgumentOutOfRangeException) { }
                Check(true, "production query adapter refuses long input without silent truncation");
            }
            // Pure adapter boundaries, including non-finite/zero/dimension vectors and response limits.
            foreach (var json in new[] { "{\"embeddings\":[[0,0,0]]}", "{\"embeddings\":[[1,2]]}", "{\"embeddings\":[[1e39,0,0]]}" })
            {
                using var fake = new HttpClient(new OllamaHandler(options, json));
                try { await new OllamaVectorEmbedding(fake, endpoint, options).EmbedDocumentAsync("valid text", default); throw new InvalidOperationException("Unexpected vector acceptance"); }
                catch (Exception ex) when (ex is InvalidDataException or FormatException) { }
            }
            Check(true, "production embedding adapter rejects zero/nonfinite/wrong dimensions");
            using (var fake = new HttpClient(new OllamaHandler(options, "{}", mismatch: true)))
            {
                try { await new OllamaVectorEmbedding(fake, endpoint, options).ValidateIdentityAsync(default); throw new Exception("Unexpected digest acceptance"); }
                catch (InvalidOperationException) { }
            }
            Check(true, "mutable model tag cannot substitute for configured immutable digest");
            using (var fake = new HttpClient(new OllamaHandler(options, new string('x', 2097153))))
            {
                try { await new OllamaVectorEmbedding(fake, endpoint, options).EmbedDocumentAsync("valid text", default); throw new Exception("Unexpected response acceptance"); }
                catch (InvalidDataException) { }
            }
            Check(true, "production HTTP response allocation is bounded");
            var blocking = new BlockingHandler();
            using (var fake = new HttpClient(blocking))
            using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(20)))
            {
                try { await new OllamaVectorEmbedding(fake, endpoint, options).ValidateIdentityAsync(cancel.Token); throw new Exception("Unexpected stalled completion"); }
                catch (OperationCanceledException) { }
            }
            Check(blocking.Calls == 1, "adapter cancellation propagates without hidden retry");
            var unicode = string.Concat(Enumerable.Repeat("🛰", 1200));
            var chunks = options.Chunks(unicode).ToArray();
            Check(chunks.All(c => !char.IsLowSurrogate(c[0]) && !char.IsHighSurrogate(c[^1])) && chunks[^1].EndsWith("🛰", StringComparison.Ordinal), "deterministic chunks preserve Unicode scalar boundaries");
            try { options.Chunks(new string('x', options.MaximumMaterialCharacters + 1)).ToArray(); throw new Exception("Unexpected input acceptance"); }
            catch (InvalidOperationException) { }
            Check(true, "oversized material explicitly fails instead of claiming truncated coverage");
            try { await store.DeleteCollectionAsync("foreign_collection", default); throw new Exception("Unexpected namespace acceptance"); }
            catch (ArgumentException) { }
            Check(true, "collection operations confined to configured application namespace");

            if (Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_OLLAMA") is { Length: > 0 } ollamaUrl)
            {
                using var tags = JsonDocument.Parse(await http.GetStringAsync(ollamaUrl.TrimEnd('/') + "/api/tags"));
                var model = tags.RootElement.GetProperty("models").EnumerateArray().Single(m => m.GetProperty("name").GetString() == "nomic-embed-text:latest");
                var actual = options with { IndexName = "rmv_actual_" + Guid.NewGuid().ToString("N")[..10], Model = model.GetProperty("name").GetString()!, ModelDigest = model.GetProperty("digest").GetString()!, Dimensions = 768, BatchSize = 1 };
                // Separate tiny database excludes any real or bulk fixture material from actual model inference.
                var tinyDb = database + "a"; await Sql(admin, $"CREATE DATABASE `{tinyDb}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin");
                var tinyCs = new MySqlConnectionStringBuilder(adminString) { Database = tinyDb }.ConnectionString;
                try
                {
                    await SchemaMigrator.ApplyAsync(tinyCs);
                    await new TopicService(tinyCs, new ManagedAttachmentStore(root)).CreateAsync(new("The synthetic city library opens on Monday.", "Synthetic library", "The library opens on Monday.", "Synthetic test"));
                    await using var actualMaintenance = new VectorIndexMaintenance(tinyCs, actual, new OllamaVectorEmbedding(http, new Uri(ollamaUrl), actual), new QdrantVectorStore(http, endpoint, actual));
                    for (var i = 0; i < 4 && (await actualMaintenance.GetStatusAsync())?.LastCompletedUtc is null; i++) await actualMaintenance.RunBatchAsync();
                    var actualStatus = (await actualMaintenance.GetStatusAsync())!;
                    Check(actualStatus.LastCompletedUtc is not null && actualStatus.IndexedMaterials == 1 && (await Points(actualStatus.Collection!)).Count == 1, "bounded synthetic production Ollama 768D/MySQL/Qdrant lifecycle");
                    var actualRetrieval = await new HybridSearchService(tinyCs, actual, new OllamaVectorEmbedding(http, new Uri(ollamaUrl), actual), new QdrantVectorStore(http, endpoint, actual)).SearchAsync("A public reading facility starts welcoming visitors at the beginning of the week.");
                    Check(actualRetrieval.Hits.Count == 1 && actualRetrieval.Hits[0].SemanticScore is not null && !actualRetrieval.Diagnostics.SemanticCoverageComplete, "bounded actual existing Ollama query embedding and production hybrid retrieval");
                    // Run the actual isolated Quartz entry point; no chat/attachment/Telegram settings.
                    var start = new ProcessStartInfo(Path.Combine(Path.GetDirectoryName(typeof(RadioManager.Worker.DurableVectorRunner).Assembly.Location)!, "RadioManager.Worker"))
                    { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                    foreach (var setting in start.Environment.Keys.Where(k => k.StartsWith("RADIOMANAGER_", StringComparison.OrdinalIgnoreCase)).ToArray()) start.Environment.Remove(setting);
                    start.Environment["RADIOMANAGER_MYSQL"] = tinyCs;
                    start.Environment["RADIOMANAGER_VECTOR_INDEX"] = actual.IndexName;
                    start.Environment["RADIOMANAGER_VECTOR_QDRANT"] = endpoint.ToString();
                    start.Environment["RADIOMANAGER_VECTOR_OLLAMA"] = ollamaUrl;
                    start.Environment["RADIOMANAGER_VECTOR_MODEL"] = actual.Model;
                    start.Environment["RADIOMANAGER_VECTOR_DIGEST"] = actual.ModelDigest;
                    start.Environment["RADIOMANAGER_VECTOR_DIMENSIONS"] = "768";
                    start.ArgumentList.Add("--vector-maintain");
                    using (var host = Process.Start(start)!)
                    {
                        try
                        {
                            var line = await host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
                            if (line != "Private vector maintenance started; textual search still reports incomplete semantic coverage.") throw new InvalidOperationException("Vector entry point startup failed.");
                            for (var i = 0; i < 150 && (await actualMaintenance.GetStatusAsync())!.LastBatchUtc == actualStatus.LastBatchUtc; i++) await Task.Delay(100);
                            Check((await actualMaintenance.GetStatusAsync())!.LastBatchUtc != actualStatus.LastBatchUtc, "private production vector Quartz host runs without preparation credentials");
                            var signal = new ProcessStartInfo("/bin/kill") { UseShellExecute = false };
                            signal.ArgumentList.Add("-TERM"); signal.ArgumentList.Add(host.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                            using var sender = Process.Start(signal)!; await sender.WaitForExitAsync();
                            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                            Check(host.ExitCode == 0, "production vector host shuts down gracefully via SIGTERM");
                        }
                        finally { if (!host.HasExited) { host.Kill(entireProcessTree: true); await host.WaitForExitAsync(); } }
                    }
                    start.ArgumentList.Clear(); start.ArgumentList.Add("--vector-status");
                    using (var host = Process.Start(start)!)
                    {
                        var output = await host.StandardOutput.ReadToEndAsync(); await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                        using var statusJson = JsonDocument.Parse(output);
                        Check(host.ExitCode == 0 && statusJson.RootElement.GetProperty("Collection").GetString() == actualStatus.Collection, "production private status command reports technical generation");
                    }
                    start.ArgumentList.Clear(); start.ArgumentList.Add("--vector-rebuild");
                    using (var host = Process.Start(start)!)
                    {
                        _ = await host.StandardOutput.ReadToEndAsync(); await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                        Check(host.ExitCode == 0 && (await actualMaintenance.GetStatusAsync())!.RebuildRequested, "production private rebuild command durably requests reconstruction");
                    }
                    await new QdrantVectorStore(http, endpoint, actual).DeleteCollectionAsync(actualStatus.Collection!, default);
                }
                finally { await Sql(admin, $"DROP DATABASE `{tinyDb}`"); }
            }
            else Console.WriteLine("SKIP actual Ollama integration: RADIOMANAGER_TEST_OLLAMA absent (controlled lifecycle evidence only).");
            await PictureComparison(cs, sql, topics, maintenance!, options, store, embedding, Check, Sweep);
            Console.WriteLine($"PASS {passed} vector lifecycle groups against real MySQL/Qdrant");
        }
        finally
        {
            if (maintenance is not null) await maintenance.DisposeAsync();
            await using var sql = new MySqlConnection(cs); await sql.OpenAsync();
            await using (var cmd = new MySqlCommand("SELECT CollectionName FROM VectorCollections WHERE IndexName=@index", sql))
            {
                cmd.Parameters.AddWithValue("index", options.IndexName);
                await using var reader = await cmd.ExecuteReaderAsync(); while (await reader.ReadAsync()) allCollections.Add(reader.GetString(0));
            }
            foreach (var name in allCollections) await store.DeleteCollectionAsync(name, default);
            MySqlConnection.ClearAllPools(); await Sql(admin, $"DROP DATABASE `{database}`"); Directory.Delete(root, true);
        }
    }
    private static async Task PictureComparison(string cs, MySqlConnection sql, TopicService topics, VectorIndexMaintenance maintenance,
        VectorOptions options, QdrantVectorStore store, Controlled embedding, Action<bool, string> check,
        Func<VectorIndexMaintenance, int, Task> sweep)
    {
        const string filename = "Lithium.png", query = "Lithium", museum = "Museum exhibit opens", caption = "Battery mineral supply expands";
        var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGMwqTgAAAJQAW1tNdA6AAAAAElFTkSuQmCC");
        async Task<Topic> WithPicture(string text, string title, string boundName = filename)
        {
            using var picture = new MemoryStream(bytes);
            return (await topics.CreateAsync(new(text, title, "", "Field desk", Attachments: [new(boundName, "image/png", AttachmentKind.OriginalImage, picture)]))).Topic;
        }
        var subject = (await topics.CreateAsync(new(query, query, "", "Control"))).Topic;
        var unrelated = await WithPicture(museum + "\r\n Attachment： lithium.png  ", "Museum");
        var written = await WithPicture(query + " is in the written caption.\nAttachment: " + filename, "Field report");
        var semantic = await WithPicture(caption + "\nAttachment: " + filename, "Supply report");
        var otherField = await WithPicture(museum + "\nAttachment: " + filename, query + " bulletin");
        var text = new TextSearchService(cs);
        var hybrid = new HybridSearchService(cs, options, embedding, store);
        var lexical = await text.SimilarityCandidatesAsync(subject.Id, 100);
        check(lexical.Hits.All(h => h.TopicId != unrelated.Id && h.TopicId != semantic.Id)
            && lexical.Hits.Single(h => h.TopicId == written.Id).MatchedFields.SequenceEqual(["original"])
            && lexical.Hits.Single(h => h.TopicId == otherField.Id).MatchedFields.SequenceEqual(["title"]),
            "picture filename is not MySQL comparison evidence; captions and other fields are");
        check((await text.SearchAsync(query, 100)).Hits.Any(h => h.TopicId == unrelated.Id && h.MatchedFields.Contains("original")),
            "manual MySQL lexical search still sees the retained filename");
        embedding.Shape = chunk => chunk.Contains("lithium.png", StringComparison.OrdinalIgnoreCase) || chunk.Contains(caption, StringComparison.Ordinal)
            || chunk == query ? [1f, 0f, 0f] : [0f, 1f, 0f];
        var legacy = await WithPicture(museum + "\nAttachment: " + filename, "Legacy museum", "archive.png");
        await sweep(maintenance, 100);
        var compared = await hybrid.SimilarityCandidatesAsync(subject.Id, query, 25);
        check(compared.Hits.All(h => h.Material.TopicId != unrelated.Id)
            && compared.Hits.Any(h => h.Material.TopicId == semantic.Id && h.SemanticScore > 0 && h.Material.MatchedFields.Count == 0)
            && compared.Hits.Any(h => h.Material.TopicId == written.Id && h.Material.MatchedFields.Contains("original")),
            "Qdrant compares written captions without filename evidence, including a real semantic-only hit");
        check(compared.Hits.Any(h => h.Material.TopicId == legacy.Id && h.SemanticScore > 0 && h.Material.MatchedFields.Contains("original")),
            "unbound filename-shaped writing remains indexed and searchable");

        var predecessor = (await maintenance.GetStatusAsync())!;
        // The raw-text point above has the predecessor's exact material. Bind its original file
        // and mark the real collection as predecessor-shaped without replacing those vectors.
        await Sql(sql, "UPDATE TopicAttachments SET FileName=@name WHERE Id=@id; UPDATE VectorIndexes SET Representation=@legacy WHERE IndexName=@index",
            ("name", filename), ("id", legacy.Attachments.Single().Id.ToString()), ("legacy", options.Identity), ("index", options.IndexName));
        var calls = embedding.Calls;
        var fenced = await hybrid.SimilarityCandidatesAsync(subject.Id, query, 25);
        check(embedding.Calls == calls && fenced.Diagnostics.SemanticAvailability == "IndexNotReady" && fenced.Hits.All(h => h.SemanticScore is null && h.Material.TopicId != legacy.Id)
            && fenced.Hits.Any(h => h.Material.TopicId == written.Id),
            "predecessor Qdrant generation cannot compete for nearest slots; corrected lexical evidence stays available");
        await sweep(maintenance, 100);
        var repopulated = await hybrid.SimilarityCandidatesAsync(subject.Id, query, 25);
        check((await maintenance.GetStatusAsync())!.Collection != predecessor.Collection && repopulated.Hits.All(h => h.Material.TopicId != legacy.Id)
            && repopulated.Hits.Any(h => h.Material.TopicId == semantic.Id && h.SemanticScore > 0 && h.Material.MatchedFields.Count == 0),
            "bounded Qdrant rebuild restores clean caption semantic matches without retaining legacy filename hits");

        for (var n = 0; n < 101; n++) await WithPicture(museum + "\nAttachment: " + filename, "Museum archive");
        var beyondRawPage = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        await Sql(sql, "INSERT INTO Topics (Id,OriginalContent,FinalContent,Source) VALUES (@id,'Lithium reserves expand','','Field desk'); INSERT INTO TopicLocations (TopicId,Folder) VALUES (@id,'Inbox')",
            ("id", beyondRawPage.ToString()));
        embedding.FailText = query;
        var fallback = await hybrid.SimilarityCandidatesAsync(subject.Id, query, 25);
        embedding.FailText = null;
        var manualCap = await text.SearchAsync(query, 100);
        check(fallback.Diagnostics.SemanticAvailability == "UnavailableOrIncompatible" && !fallback.Diagnostics.CandidatesBounded
            && fallback.Hits.Select(h => h.Material.TopicId).Order().SequenceEqual(new Guid?[] { written.Id, otherField.Id, beyondRawPage }.Order())
            && manualCap.Hits.Count == 100 && manualCap.Hits.All(h => h.TopicId != beyondRawPage),
            "MySQL excludes more than 100 filename-only matches before capping independent lexical fallback");
        var reopened = (await topics.GetAsync(unrelated.Id))!;
        await using var saved = await topics.OpenAttachmentAsync(unrelated.Id, reopened.Attachments.Single().Id);
        using var copy = new MemoryStream(); await saved.CopyToAsync(copy);
        check(reopened.OriginalContent == unrelated.OriginalContent && reopened.Attachments.SequenceEqual(unrelated.Attachments) && copy.ToArray().SequenceEqual(bytes),
            "MySQL comparison and reindexing retain authoritative text, metadata and picture bytes");
    }
    private static async Task HybridChecks(string cs, MySqlConnection sql, VectorOptions options, Controlled embedding,
        QdrantVectorStore store, VectorIndexMaintenance maintenance, TopicService topics, List<Guid> ids, Guid historical, Guid current,
        Action<bool, string> check, Func<VectorIndexMaintenance, int, Task> sweep, HttpClient http, Uri endpoint)
    {
        var hybrid = new HybridSearchService(cs, options, embedding, store);
        async Task<string> Editorial()
        {
            await using var command = new MySqlCommand("SELECT CONCAT(t.Id,t.Revision,t.OriginalContent,t.Title,t.FinalContent,COALESCE(l.Folder,''),COALESCE(l.EpisodeId,'')) FROM Topics t JOIN TopicLocations l ON l.TopicId=t.Id ORDER BY t.Id", sql);
            await using var r = await command.ExecuteReaderAsync(); var values = new List<string>();
            while (await r.ReadAsync()) values.Add(r.GetString(0)); return string.Join('|', values);
        }
        var original = await Editorial();
        var result = await hybrid.SearchAsync("paraphrase with no lexical overlap", 100);
        check(result.Hits.Count == 9 && result.Hits.All(h => h.SemanticScore is not null) && result.Hits.Select(h => h.Material.TopicId is {} t ? "t:" + t : "e:" + h.Material.EpisodeId).Distinct().Count() == 9,
            "hybrid controlled semantic-only retrieval collapses chunks across all material");
        check(!result.Diagnostics.SemanticCoverageComplete && result.Diagnostics.SemanticAvailability == "AvailableCoverageUnproven", "hybrid successful sweep never proves current complete coverage");
        check(result.Hits.Any(h => h.Material.EpisodeId == historical && h.Material.EpisodeIsCurrent == false) && result.Hits.Any(h => h.Material.EpisodeId == current && h.Material.EpisodeIsCurrent == true), "hybrid authoritative current and historical episode context");
        check((await hybrid.SearchAsync("source", 100)).Hits.Any(h => h.Material.MatchedFields.Contains("source")), "hybrid source textual evidence retained");
        check((await hybrid.SearchAsync("harbour", 100)).Hits.Any(h => h.Material.TopicId is null && h.Material.MatchedFields.Contains("episode theme")), "hybrid episode textual match retains theme evidence");
        foreach (var folder in TopicService.FolderNames)
        {
            await Sql(sql, "UPDATE TopicLocations SET Folder=@folder,EpisodeId=NULL,EpisodeOrder=NULL WHERE TopicId=@id", ("folder", folder), ("id", ids[1].ToString()));
            check((await hybrid.SearchAsync("paraphrase with no lexical overlap", 100)).Hits.Single(h => h.Material.TopicId == ids[1]).Material.Location!.Folder == (SystemFolder)Array.IndexOf(TopicService.FolderNames, folder), "hybrid authoritative system folder " + folder);
        }
        await Sql(sql, "UPDATE TopicLocations SET Folder='AI Processing' WHERE TopicId=@id", ("id", ids[1].ToString()));
        var bounded = await hybrid.SearchAsync("paraphrase with no lexical overlap", 3);
        var repeated = await hybrid.SearchAsync("paraphrase with no lexical overlap", 3);
        check(bounded.Hits.Select(h => h.Material.TopicId).SequenceEqual(repeated.Hits.Select(h => h.Material.TopicId)) && bounded.Diagnostics.CandidatesBounded, "hybrid deterministic bounded merge");
        var candidates = await hybrid.SimilarityCandidatesAsync(ids[1], 100);
        check(candidates.Hits.All(h => h.Material.TopicId != ids[1] && h.Material.TopicId is not null), "hybrid similarity excludes subject and episodes");
        check((await hybrid.SearchAsync(new string('x', 901))).Diagnostics.SemanticAvailability == "QueryTooLong", "hybrid long query explicitly skips semantics");
        check((await new HybridSearchService(cs).SearchAsync("Title")).Hits.Count != 0, "hybrid missing configuration preserves text");
        check(await Editorial() == original, "hybrid retrieval does not mutate editorial material");
        var target = ids[1];
        await Sql(sql, "UPDATE Topics SET Source='freshly-edited-only' WHERE Id=@id", ("id", target.ToString()));
        result = await hybrid.SearchAsync("freshly", 100);
        check(result.Hits.Single(h => h.Material.TopicId == target).SemanticScore is null && result.Diagnostics.RejectedPoints > 0, "hybrid content edit rejects stale vector but preserves text before maintenance");
        await sweep(maintenance, 100);
        await Sql(sql, "UPDATE VectorMaterials SET NextChunk=0 WHERE IndexName=@index AND MaterialKey=@key", ("index", options.IndexName), ("key", "t:" + target));
        check(!(await hybrid.SearchAsync("paraphrase with no lexical overlap", 100)).Hits.Any(h => h.Material.TopicId == target), "hybrid incomplete manifest rejected");
        await Sql(sql, "UPDATE VectorMaterials SET NextChunk=ChunkCount WHERE IndexName=@index AND MaterialKey=@key", ("index", options.IndexName), ("key", "t:" + target));
        await Sql(sql, "UPDATE TopicLocations SET Folder=NULL,EpisodeId=@episode,EpisodeOrder=1 WHERE TopicId=@id", ("episode", current.ToString()), ("id", target.ToString()));
        result = await hybrid.SearchAsync("paraphrase with no lexical overlap", 100);
        check(result.Hits.Single(h => h.Material.TopicId == target).Material.EpisodeId == current, "hybrid current location after move without reindex");
        await Sql(sql, "UPDATE TopicLocations SET Folder='Inbox',EpisodeId=NULL,EpisodeOrder=NULL WHERE TopicId=@id", ("id", target.ToString()));
        await Sql(sql, "UPDATE CurrentEpisode SET EpisodeId=@id WHERE Singleton=1", ("id", historical.ToString()));
        result = await hybrid.SearchAsync("paraphrase with no lexical overlap", 100);
        check(result.Hits.Where(h => h.Material.EpisodeId == historical).All(h => h.Material.EpisodeIsCurrent == true) && result.Diagnostics.RejectedPoints >= 2,
            "hybrid rollover uses authoritative identity and rejects stale episode material");
        await Sql(sql, "UPDATE CurrentEpisode SET EpisodeId=@id WHERE Singleton=1", ("id", current.ToString()));
        var collection = (await maintenance.GetStatusAsync())!.Collection!;
        var malformed = Guid.NewGuid();
        using (var response = await http.PutAsJsonAsync(new Uri(endpoint, "collections/" + collection + "/points?wait=true"),
            new { points = new[] { new { id = malformed, vector = new[] { 1f, 0f, 0f }, payload = new { material = "foreign-malformed", chunk = -1 } } } })) response.EnsureSuccessStatusCode();
        result = await hybrid.SearchAsync("paraphrase with no lexical overlap", 100);
        check(result.Diagnostics.RejectedPoints > 0 && result.Hits.Count == 9, "hybrid malformed remote metadata cannot supply a material result");
        using (var response = await http.PostAsJsonAsync(new Uri(endpoint, "collections/" + collection + "/points/delete?wait=true"), new { points = new[] { malformed } })) response.EnsureSuccessStatusCode();
        // Delete a previously indexed topic, then restore exact fixture state after checking derived evidence.
        await Sql(sql, "DELETE FROM ReportHeadlines WHERE TopicId=@id; DELETE FROM TopicLocations WHERE TopicId=@id", ("id", target.ToString()));
        await Sql(sql, "DELETE FROM Topics WHERE Id=@id", ("id", target.ToString()));
        result = await hybrid.SearchAsync("paraphrase with no lexical overlap", 100);
        check(result.Hits.All(h => h.Material.TopicId != target) && result.Diagnostics.RejectedPoints > 0, "hybrid deleted material rejected before maintenance");
        await Sql(sql, "INSERT INTO Topics (Id,OriginalContent,Title,FinalContent,Source) VALUES (@id,'original 1','Title 1','prepared 1','freshly-edited-only')", ("id", target.ToString()));
        await Sql(sql, "INSERT INTO ReportHeadlines (TopicId,TitleHash,IncludeTitle) VALUES (@id,UPPER(SHA2('Title 1',256)),TRUE)", ("id", target.ToString()));
        await Sql(sql, "INSERT INTO TopicLocations (TopicId,Folder) VALUES (@id,'Inbox')", ("id", target.ToString()));
        embedding.Before = _ => throw new OperationCanceledException();
        result = await hybrid.SearchAsync("Title", 100); embedding.Before = null;
        check(result.Diagnostics.SemanticAvailability == "TimedOut" && result.Hits.Count != 0, "hybrid semantic timeout retains text independently");
        embedding.Before = async _ => await Sql(sql, "UPDATE VectorIndexes SET CollectionName=@collection WHERE IndexName=@index", ("collection", options.IndexName + "_" + new string('f', 32)), ("index", options.IndexName));
        result = await hybrid.SearchAsync("Title", 100); embedding.Before = null;
        check(result.Diagnostics.SemanticAvailability == "GenerationChanged" && result.Hits.All(h => h.SemanticScore is null), "hybrid generation replacement across inference rejected");
        await Sql(sql, "UPDATE VectorIndexes SET CollectionName=@collection WHERE IndexName=@index", ("collection", collection), ("index", options.IndexName));
        var changed = false;
        embedding.Before = async _ => { if (!changed) { changed = true; await VectorIndexMaintenance.RequestRebuildAsync(cs, options.IndexName); } };
        result = await hybrid.SearchAsync("Title", 100); embedding.Before = null;
        check(result.Hits.Count != 0 && result.Hits.All(h => h.SemanticScore is null) && result.Diagnostics.SemanticAvailability == "GenerationChanged", "hybrid rebuild requested across remote work discards semantics");
        await sweep(maintenance, 100);
        using (var fake = new HttpClient(new FailureHandler()))
        {
            var unavailable = new HybridSearchService(cs, options, embedding, new QdrantVectorStore(fake, new Uri("http://127.0.0.1/"), options));
            result = await unavailable.SearchAsync("Title", 100);
            check(result.Hits.Count != 0 && result.Diagnostics.SemanticAvailability == "UnavailableOrIncompatible", "hybrid Qdrant outage preserves textual results");
        }
        using (var cancel = new CancellationTokenSource())
        {
            embedding.Before = _ => { cancel.Cancel(); return Task.CompletedTask; };
            try { await hybrid.SearchAsync("Title", 100, cancel.Token); throw new Exception("Cancellation lost"); }
            catch (OperationCanceledException) { check(true, "hybrid caller cancellation propagates separately"); }
            finally { embedding.Before = null; }
        }
        await Sql(sql, "UPDATE Topics SET Source='source 1' WHERE Id=@id", ("id", target.ToString()));
        await Sql(sql, "UPDATE TopicLocations SET Folder='AI Processing' WHERE TopicId=@id", ("id", target.ToString()));
        await sweep(maintenance, 100);
        embedding.FailText = "Title";
        result = await hybrid.SearchAsync("Title", 100); embedding.FailText = null;
        check(result.Hits.Count != 0 && result.Hits.All(h => h.SemanticScore is null) && result.Diagnostics.SemanticAvailability == "UnavailableOrIncompatible", "hybrid embedding outage preserves text");
        await store.DeleteCollectionAsync((await maintenance.GetStatusAsync())!.Collection!, default);
        result = await hybrid.SearchAsync("Title", 100);
        check(result.Hits.Count != 0 && result.Hits.All(h => h.SemanticScore is null), "hybrid disappeared collection preserves text");
        await sweep(maintenance, 100);
        var incompatible = new HybridSearchService(cs, options with { ModelDigest = new string('b', 64) }, embedding, store);
        result = await incompatible.SearchAsync("Title", 100);
        check(result.Diagnostics.SemanticAvailability == "IndexNotReady" && result.Hits.Count != 0, "hybrid representation mismatch preserves text");
    }
    private static string Hash(string value) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static async Task Sql(MySqlConnection sql, string text, params (string, object)[] parameters)
    { await using var cmd = new MySqlCommand(text, sql); foreach (var (k, v) in parameters) cmd.Parameters.AddWithValue(k, v); await cmd.ExecuteNonQueryAsync(); }
    private static async Task<object?> Scalar(MySqlConnection sql, string text, params (string, object)[] parameters)
    { await using var cmd = new MySqlCommand(text, sql); foreach (var (k, v) in parameters) cmd.Parameters.AddWithValue(k, v); return await cmd.ExecuteScalarAsync(); }
    private sealed class Controlled : IVectorEmbedding
    {
        public int Dimensions = 3; public int Calls; public List<string> Inputs = []; public string? FailText; public Func<string, Task>? Before;
        public Func<string, float[]>? Shape;
        public Task ValidateIdentityAsync(CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }
        public Task<float[]> EmbedQueryAsync(string query, CancellationToken ct) => EmbedDocumentAsync(query, ct);
        public async Task<float[]> EmbedDocumentAsync(string chunk, CancellationToken ct)
        {
            Calls++; Inputs.Add(chunk); if (Before is not null) await Before(chunk); ct.ThrowIfCancellationRequested();
            if (FailText is not null && chunk.Contains(FailText)) throw new HttpRequestException("controlled unavailable");
            return Shape?.Invoke(chunk) ?? Enumerable.Range(0, Dimensions).Select(i => i == 0 ? 1f : 0f).ToArray();
        }
    }
    private sealed class BlockingHandler : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Calls++; await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); }
    }
    private sealed class FailureHandler : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)); }
    private sealed class OllamaHandler(VectorOptions options, string embed, bool mismatch = false) : HttpMessageHandler
    {
        public string? LastInput;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null) { using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)); LastInput = body.RootElement.GetProperty("input").GetString(); }
            var json = request.RequestUri!.AbsolutePath == "/api/tags" ? JsonSerializer.Serialize(new { models = new[] { new { name = options.Model, digest = mismatch ? new string('b', 64) : options.ModelDigest } } }) : embed;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
}
