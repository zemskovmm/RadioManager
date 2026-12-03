using MySqlConnector;
using RadioManager.Backend;

internal static class HybridQueryTests
{
    private sealed class Embedding : IVectorEmbedding
    {
        internal Func<CancellationToken, Task>? Before;
        public Task ValidateIdentityAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<float[]> EmbedDocumentAsync(string text, CancellationToken ct) => Task.FromResult(new[] { 1f, 0f, 0f });
        public async Task<float[]> EmbedQueryAsync(string text, CancellationToken ct)
        { if (Before is not null) await Before(ct); return [1f, 0f, 0f]; }
    }
    private sealed class StalledQdrant : HttpMessageHandler
    {
        internal TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); }
    }
    internal static async Task<int> Run(string parent, string root, Uri endpoint)
    {
        var database = "rmhybridquery_" + Guid.NewGuid().ToString("N");
        await using var admin = new MySqlConnection(parent); await admin.OpenAsync();
        await new MySqlCommand($"CREATE DATABASE `{database}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin", admin).ExecuteNonQueryAsync();
        var cs = new MySqlConnectionStringBuilder(parent) { Database = database }.ConnectionString;
        var options = new VectorOptions { IndexName = "rmv_" + Guid.NewGuid().ToString("N"), Model = "controlled", ModelDigest = new string('a', 64), Dimensions = 3 };
        using var http = new HttpClient(); var store = new QdrantVectorStore(http, endpoint, options); var embedding = new Embedding();
        await using var maintenance = new VectorIndexMaintenance(cs, options, embedding, store);
        var checks = 0;
        void Check(bool ok, string label) { if (!ok) throw new Exception(label); checks++; Console.WriteLine("PASS hybrid query: " + label); }
        async Task Sql(string text) { await using var c = new MySqlConnection(cs); await c.OpenAsync(); await new MySqlCommand(text,c).ExecuteNonQueryAsync(); }
        async Task<object?> Value(string text) { await using var c = new MySqlConnection(cs); await c.OpenAsync(); return await new MySqlCommand(text,c).ExecuteScalarAsync(); }
        async Task<long> Number(string text) => Convert.ToInt64(await Value(text));
        async Task Sweep()
        {
            var start = (await maintenance.GetStatusAsync())?.LastCompletedUtc; var remaining = start is null ? 1 : 2;
            for (var i=0;i<100;i++)
            {
                await maintenance.RunBatchAsync(); var status=(await maintenance.GetStatusAsync())!;
                if(status.LastCompletedUtc is not null && status.LastCompletedUtc != start && status.IncompleteMaterials==0)
                { if(--remaining==0)return; start=status.LastCompletedUtc; }
            }
            throw new Exception("Sweep deadline");
        }
        try
        {
            await SchemaMigrator.ApplyAsync(cs);
            var topics=new TopicService(cs,new ManagedAttachmentStore(root));var compose=new CompositionService(cs);var episodes=new EpisodeService(cs);
            var retrieval=new HybridSearchService(cs,options,embedding,store);var backend=new RadioQueryService(cs,retrieval);
            Task<string> Semantic() => backend.AnswerAsync(new("search","synonymquery"));
            var item=(await topics.CreateAsync(new("Library opens its doors", "Library opening", "", "Agency"))).Topic;
            item=await compose.MoveToFolderAsync(item.Id,item.Revision,SystemFolder.Inbox);
            var history=await episodes.CreateCurrentAsync((await episodes.GetCurrentAsync()).Generation);
            var historical=history.Episode!;
            historical=await episodes.SaveAsync(historical.Id,new(historical.Revision,new DateOnly(2026,11,7),"Earlier programme",false));
            await episodes.AirCurrentAsync(await episodes.GetCurrentAsync());
            await Sweep();var revision=item.Revision;
            var answer=await Semantic();
            Check(answer.Contains(item.Id.ToString())&&answer.Contains("Inbox")&&answer.Contains("Text and semantic retrieval")&&answer.Contains("semantic coverage is incomplete")&&answer.Contains("Similarity does not establish duplication"),"semantic-only backend search has authoritative facts and truthful coverage");
            Check(answer.Contains("Historical episode "+historical.Id)&&answer.Contains("2026-11-07"),"semantic-only episode retrieval includes historical date and identity");
            Check((await topics.GetAsync(item.Id))!.Revision==revision&&await Number("SELECT COUNT(*) FROM Topics")==1,"search does not edit or create material");
            // Both streams are reconciled after the external wait, including changed currentness.
            embedding.Before=async _=>{var state=await episodes.GetCurrentAsync();await compose.AppendToCurrentAsync(item.Id,(await topics.GetAsync(item.Id))!.Revision,state);};
            answer=await Semantic();embedding.Before=null;
            var episode=(await episodes.GetCurrentAsync()).Episode!;
            Check(answer.Contains("Current episode "+episode.Id),"movement during embedding uses current MySQL location");
            await Sweep();embedding.Before=async _=>await episodes.AirCurrentAsync(await episodes.GetCurrentAsync());
            answer=await Semantic();embedding.Before=null;
            Check(answer.Contains("Historical episode "+episode.Id),"rollover during embedding uses one authoritative current-slot snapshot");
            await Sweep();embedding.Before=async _=>{item=(await topics.GetAsync(item.Id))!;item=await topics.SaveAsync(item.Id,new(item.Revision,item.OriginalContent,"Updated account","new facts"));};
            answer=await Semantic();embedding.Before=null;
            Check(!answer.Contains(item.Id.ToString()),"content edited during retrieval rejects stale semantic identity");
            await Sweep();embedding.Before=async _=>await Sql($"DELETE FROM ReportHeadlines WHERE TopicId='{item.Id}'; DELETE FROM TopicLocations WHERE TopicId='{item.Id}'; DELETE FROM Topics WHERE Id='{item.Id}'");
            answer=await Semantic();embedding.Before=null;
            Check(!answer.Contains(item.Id.ToString()),"deletion during retrieval cannot supply a stale answer");
            item=(await topics.CreateAsync(new("Library retained original","Library restored","","Agency"))).Topic;await Sweep();
            var dead=new HybridSearchService(cs,options,embedding,new QdrantVectorStore(http,new Uri("http://127.0.0.1:1"),options));
            var deadBackend=new RadioQueryService(cs,dead);
            answer=await deadBackend.AnswerAsync(new("search","Library"));
            Check(answer.Contains(item.Id.ToString())&&answer.Contains("Textual fallback only"),"Qdrant outage independently preserves textual search");
            embedding.Before=_=>throw new HttpRequestException("controlled");
            answer=await backend.AnswerAsync(new("search","Library"));embedding.Before=null;
            Check(answer.Contains(item.Id.ToString())&&answer.Contains("Textual fallback only"),"embedding outage independently preserves textual search");

            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            embedding.Before=async ct=>{entered.TrySetResult();await Task.Delay(Timeout.Infinite,ct);};
            using(var stop=new CancellationTokenSource())
            {
                var running=backend.AnswerAsync(new("search","Library"),stop.Token);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                try
                {
                    await using var inspect=new MySqlConnection(parent);
                    await inspect.OpenAsync();await using var cmd=new MySqlCommand("SELECT COUNT(*) FROM information_schema.innodb_trx x JOIN information_schema.processlist p ON p.ID=x.trx_mysql_thread_id WHERE p.DB=@db",inspect);cmd.Parameters.AddWithValue("db",database);
                    Check(Convert.ToInt64(await cmd.ExecuteScalarAsync())==0,"no database transaction remains open during stalled embedding");
                    Check((await backend.AnswerAsync(new("locate",item.Id.ToString()))).Contains(item.Id.ToString())&&(await backend.AnswerAsync(new("processing_counts",null))).Contains("Raw Input topics:"),"exact location and counts bypass embedding during stall");
                }
                finally { stop.Cancel(); }
                try { await running; throw new Exception("Cancellation ignored"); } catch(OperationCanceledException) { }
            }
            embedding.Before=null;
            using(var handler=new StalledQdrant())
            using(var stalledHttp=new HttpClient(handler){Timeout=Timeout.InfiniteTimeSpan})
            using(var cancel=new CancellationTokenSource())
            {
                var stalled=new RadioQueryService(cs,new HybridSearchService(cs,options,embedding,new QdrantVectorStore(stalledHttp,endpoint,options)));
                var running=stalled.AnswerAsync(new("search","Library"),cancel.Token);
                await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await using var inspect=new MySqlConnection(parent);await inspect.OpenAsync();
                await using var command=new MySqlCommand("SELECT COUNT(*) FROM information_schema.innodb_trx x JOIN information_schema.processlist p ON p.ID=x.trx_mysql_thread_id WHERE p.DB=@db",inspect);command.Parameters.AddWithValue("db",database);
                Check(Convert.ToInt64(await command.ExecuteScalarAsync())==0,"no database transaction remains open during stalled Qdrant request");
                cancel.Cancel();try{await running;throw new Exception("Cancellation ignored");}catch(OperationCanceledException){}
                Check((await backend.AnswerAsync(new("inbox_count",null))).Contains("Inbox topics:"),"Qdrant cancellation leaves deterministic counts usable");
            }
            // Service deadline produces fallback rather than waiting forever.
            embedding.Before=async ct=>await Task.Delay(Timeout.Infinite,ct);
            var timed=await backend.AnswerAsync(new("search","Library"));embedding.Before=null;
            Check(timed.Contains("Textual fallback only")&&timed.Contains(item.Id.ToString()),"bounded stalled embedding returns textual answer at deadline");
            return checks;
        }
        finally
        {
            embedding.Before=null;await maintenance.DisposeAsync();
            await using var c=new MySqlConnection(cs);await c.OpenAsync();var collections=new List<string>();
            await using(var cmd=new MySqlCommand("SELECT CollectionName FROM VectorCollections",c))
            await using(var r=await cmd.ExecuteReaderAsync())while(await r.ReadAsync())collections.Add(r.GetString(0));
            foreach(var collection in collections)await store.DeleteCollectionAsync(collection,default);
            MySqlConnection.ClearAllPools();await new MySqlCommand($"DROP DATABASE `{database}`",admin).ExecuteNonQueryAsync();
        }
    }
}
