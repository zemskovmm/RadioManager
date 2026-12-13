using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using RadioManager.Backend;
using RadioManager.Cloud;
using RadioManager.Storage;

public static class CloudSearchTests
{
    // Only HTTP inference is controlled. All material, index and query operations use real Storage.
    public static async Task RunAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        var options = new VectorOptions { IndexName = "rmv_cloudsearch_tests", Model = "embedding-test", ModelDigest = new string('a', 64),
            Dimensions = 3, ChunkCharacters = 900, OverlapCharacters = 0, BatchSize = 8, DocumentPrefix = "", QueryPrefix = "" };
        var handler = new EmbeddingHttp();
        using var http = new HttpClient(handler);
        var embedding = new CloudEmbedding(http, new("https://embedding.example.test/v1/embeddings"), "not-a-real-key", options, "embedding-test-v1");
        var index = new CloudVectorIndex(workspace, embedding, options);
        var search = new CloudSearchService(workspace, embedding, options);
        var historical = Guid.NewGuid(); var current = Guid.NewGuid(); var target = Guid.NewGuid(); var subject = Guid.NewGuid();
        await workspace.MutateAsync(async (tx, ct) =>
        {
            tx.Set(CloudRecords.EpisodeKey(historical), new CloudEpisodeRecord(historical, new(2024, 2, 29), "Tidal observatory", false, 1));
            tx.Set(CloudRecords.EpisodeKey(current), new CloudEpisodeRecord(current, new(2027, 1, 3), "Future ledger", false, 1));
            var previous = await CloudRecords.CurrentAsync(tx, ct);
            tx.Set("current", new CloudCurrentRecord(previous.Generation + 1, current));
            Put(tx, target, "Copper meadow", "Quiet harvesting", "WireZebra", new(null, historical, 0));
            Put(tx, subject, "Orbital lantern", "Orbital lantern", "Other provider", new(SystemFolder.RawInput, null, null));
            return true;
        });
        var textOnly = new CloudSearchService(workspace);
        var lexical = await textOnly.SearchAsync("WireZebra");
        check(lexical.Hits.Any(h => h.Material.TopicId == target && h.Material.MatchedFields.Contains("source")), "cloud search: actual persisted source text is searchable without inference");
        var date = await textOnly.SearchAsync("2024-02-29");
        check(date.Hits.Any(h => h.Material.TopicId == target && h.Material.EpisodeId == historical && h.Material.EpisodeIsCurrent == false)
            && date.Hits.Any(h => h.Material.TopicId is null && h.Material.EpisodeId == historical), "cloud search: episode dates return topic and historical episode from the same committed snapshot");
        var emptyEpisodeFilter = await textOnly.FilterAsync("Future ledger");
        check(emptyEpisodeFilter.EpisodeIds.Contains(current)
            && emptyEpisodeFilter.EpisodeCounts.GetValueOrDefault(current) == new SearchLocationCount(0, 0),
            "workspace filter: standalone matching empty episode remains identifiable");
        var sourceFilter = await textOnly.FilterAsync("WireZebra");
        check(sourceFilter.TopicIds.Contains(target)
            && sourceFilter.EpisodeCounts[historical].Matched == 1
            && sourceFilter.EpisodeCounts[historical].Total >= 1
            && !sourceFilter.Diagnostics.SemanticCoverageComplete,
            "workspace filter: matching IDs and location totals share the same snapshot with textual fallback");
        var theme = await textOnly.SearchAsync("Tidal observatory");
        check(theme.Hits.Any(h => h.Material.TopicId == target && h.Material.MatchedFields.Contains("episode theme")), "cloud search: episode theme participates in topic text retrieval");
        var before = (await (await workspace.ReadAsync()).GetAsync<CloudTopicRecord>(CloudRecords.TopicKey(target)))!;
        await Drain(index);
        var semantic = await search.SearchAsync("Orbital lantern");
        var semanticOnly = semantic.Hits.SingleOrDefault(h => h.Material.TopicId == target);
        check(semanticOnly is { SemanticScore: > 0 } && semanticOnly.Material.MatchedFields.Count == 0 && semanticOnly.Material.Score == 0,
            "cloud search: genuine semantic-only hit with no lexical overlap");
        check(semantic.Diagnostics.SemanticAvailability.StartsWith("Available", StringComparison.Ordinal) && !semantic.Diagnostics.SemanticCoverageComplete
            && semantic.Diagnostics.Coverage.Contains(CloudVectorIndex.MaximumArchiveVectors.ToString(), StringComparison.Ordinal), "cloud search: bounded archive and incomplete semantic coverage are disclosed");
        var semanticFilter = await search.FilterAsync("Orbital lantern");
        check(semanticFilter.TopicIds.Contains(target) && semanticFilter.EpisodeCounts[historical].Matched >= 1,
            "workspace filter: semantic-only topic is included in its actual episode");
        var cold = await new CloudSearchService(workspace, embedding, options).SearchAsync("Orbital lantern");
        check(cold.Hits.Any(h => h.Material.TopicId == target && h.SemanticScore > 0), "cloud search: cold service retrieves durable vectors without a resident vector server");
        var semanticEpisode = await search.SearchAsync("Ocean horizon");
        check(semanticEpisode.Hits.Any(h => h.Material.TopicId is null && h.Material.EpisodeId == historical && h.Material.EpisodeIsCurrent == false
            && h.SemanticScore > 0 && h.Material.MatchedFields.Count == 0), "cloud search: episode-only semantic evidence preserves historical identity without lexical overlap");
        var similar = await search.SimilarityCandidatesAsync(subject);
        check(similar.Hits.Any(h => h.Material.TopicId == target && h.SemanticScore > 0) && similar.Hits.All(h => h.Material.TopicId is not null && h.Material.TopicId != subject),
            "cloud search: similarity excludes the subject and episode-only candidates");
        var after = (await (await workspace.ReadAsync()).GetAsync<CloudTopicRecord>(CloudRecords.TopicKey(target)))!;
        check(JsonSerializer.Serialize(before) == JsonSerializer.Serialize(after), "cloud index: rebuild does not mutate editorial topic content or revision");
        await workspace.MutateAsync(async (tx, ct) =>
        {
            var topic = (await tx.GetAsync<CloudTopicRecord>(CloudRecords.TopicKey(target), ct))!;
            tx.Set(CloudRecords.TopicKey(target), topic with { Title = "Glass orchard", OriginalContent = "Neutral replacement", Revision = topic.Revision + 1 });
            return true;
        });
        check(!(await textOnly.FilterAsync("Copper meadow")).TopicIds.Contains(target)
            && (await textOnly.FilterAsync("Glass orchard")).TopicIds.Contains(target),
            "workspace filter: committed title changes update textual membership on the next search");
        var stale = await search.SearchAsync("Orbital lantern");
        check(stale.Hits.All(h => h.Material.TopicId != target), "cloud search: edited material immediately rejects stale semantic evidence before reindexing");
        await Drain(index);
        var reindexed = await search.SearchAsync("Submarine beacon");
        check(reindexed.Hits.Any(h => h.Material.TopicId == target && h.SemanticScore > 0 && h.Material.MatchedFields.Count == 0), "cloud index: edited durable material becomes semantically searchable after bounded maintenance");
        handler.Outage = true;
        var fallback = await search.SearchAsync("Glass orchard");
        check(fallback.Hits.Any(h => h.Material.TopicId == target) && !fallback.Diagnostics.SemanticAvailability.StartsWith("Available", StringComparison.Ordinal),
            "cloud search: embedding outage preserves independently computed text hits");
        handler.Outage = false;
        check((await search.SearchAsync("Submarine beacon")).Hits.Any(h => h.Material.TopicId == target && h.SemanticScore > 0), "cloud search: semantic recovery needs no editorial rerouting");
        var options2 = options with { ModelDigest = new string('b', 64) };
        var embedding2 = new CloudEmbedding(http, new("https://embedding.example.test/v1/embeddings"), "not-a-real-key", options2, "embedding-test-v1");
        var changedModel = new CloudSearchService(workspace, embedding2, options2);
        check((await changedModel.SearchAsync("Submarine beacon")).Hits.All(h => h.Material.TopicId != target), "cloud search: changed model identity cannot trust an old representation");
        await Drain(new CloudVectorIndex(workspace, embedding2, options2));
        check((await changedModel.SearchAsync("Submarine beacon")).Hits.Any(h => h.Material.TopicId == target && h.SemanticScore > 0), "cloud index: model replacement rebuilds from current durable material");
        var movedEndpoint = new CloudEmbedding(http, new("https://different.example.test/v1/embeddings"), "not-a-real-key", options2, "embedding-test-v1");
        check((await new CloudSearchService(workspace, movedEndpoint, options2).SearchAsync("Submarine beacon")).Hits.All(h => h.Material.TopicId != target),
            "cloud search: endpoint source identity also fences incompatible vectors");
        var rebuilt = new CloudVectorIndex(workspace, embedding2, options2);
        await rebuilt.RequestRebuildAsync();
        check((await changedModel.SearchAsync("Submarine beacon")).Hits.All(h => h.Material.TopicId != target), "cloud index: explicit rebuild fences previous generation immediately");
        await Drain(rebuilt);
        var radio = new CloudRadioQueryService(workspace, changedModel);
        var located = await radio.AnswerAsync(new("locate", target.ToString()));
        check(located.Contains("Historical episode " + historical, StringComparison.Ordinal) && !located.Contains("Current episode " + historical, StringComparison.Ordinal),
            "cloud radio query: an unaired historical episode never becomes current");
        var counts = await radio.AnswerAsync(new("current_episode_count", null));
        check(counts.Contains("Current-episode topics: 0.", StringComparison.Ordinal) && counts.Contains(current.ToString(), StringComparison.Ordinal), "cloud radio query: counts use the logical current slot");
        var answer = await radio.AnswerAsync(new("search", "Submarine beacon"));
        check(answer.Contains(target.ToString(), StringComparison.Ordinal) && answer.Contains("semantic coverage is incomplete", StringComparison.Ordinal), "cloud radio query: semantic-only evidence and limitations reach the response");
        check(await radio.AnswerAsync(new("unsupported", null)) == RadioQuery.Guidance, "cloud radio query: unsupported operations retain the closed guidance contract");
        foreach (var (folder, label) in new[] { (SystemFolder.RawInput, "Raw Input"), (SystemFolder.AiProcessing, "Processing"),
            (SystemFolder.Inbox, "Inbox"), (SystemFolder.Review, "Review"), (SystemFolder.Duplicates, "Duplicates"), (SystemFolder.ParsingErrors, "Parsing Errors"),
            (SystemFolder.Rejected, "Rejected") })
        {
            await workspace.MutateAsync((tx, _) => { tx.Set(CloudRecords.LocationKey(target), new CloudLocationRecord(target, folder, null, null)); return Task.FromResult(true); });
            check((await radio.AnswerAsync(new("locate", target.ToString()))).EndsWith(" — " + label, StringComparison.Ordinal), "locate reports the current presenter folder: " + label);
            var movedFilter = await textOnly.FilterAsync("Glass orchard");
            check(movedFilter.TopicIds.Contains(target) && movedFilter.FolderCounts[folder].Matched >= 1
                && movedFilter.EpisodeCounts.GetValueOrDefault(historical).Matched == 0,
                "workspace filter: a moved topic is counted in its current folder, not its former episode");
        }
        await workspace.MutateAsync((tx, ct) => { tx.Delete(CloudRecords.TopicKey(target)); tx.Delete(CloudRecords.LocationKey(target)); return Task.FromResult(true); });
        check((await changedModel.SearchAsync("Submarine beacon")).Hits.All(h => h.Material.TopicId != target), "cloud search: deleted material immediately rejects orphan vectors");
        check(!(await textOnly.FilterAsync("Glass orchard")).TopicIds.Contains(target),
            "workspace filter: deleted material disappears from filtered membership");
        await Drain(rebuilt);
        check(handler.ValidRequests > 0 && !handler.ContractViolation, "cloud embedding: production HTTP JSON, explicit model, credentials and single-vector contract exercised");
        foreach (var kind in new[] { "wrong-model", "dimensions", "zero", "count", "non-finite" })
        {
            handler.Invalid = kind;
            bool rejected = false;
            try { await embedding.EmbedQueryAsync("test", CancellationToken.None); }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException) { rejected = true; }
            check(rejected, "cloud embedding: reject " + kind);
        }
        handler.Invalid = null;
        handler.Invalid = "wrong-model";
        var incompatible = await changedModel.SearchAsync("Orbital lantern");
        check(incompatible.Hits.Any(h => h.Material.TopicId == subject) && incompatible.Diagnostics.SemanticAvailability == "UnavailableOrIncompatible",
            "cloud search: incompatible provider output also falls back to actual text");
        handler.Invalid = null;
        handler.Delay = true;
        var timed = await changedModel.SearchAsync("Orbital lantern");
        check(timed.Diagnostics.SemanticAvailability == "TimedOut" && timed.Hits.Any(h => h.Material.TopicId == subject), "cloud search: three-second embedding deadline leaves text candidates intact");
        handler.Delay = false;

        // Query evidence and projected context must stay in the same snapshot, even across an external inference await.
        handler.BeforeReply = async input =>
        {
            if (input != "Orbital lantern") return;
            handler.BeforeReply = null;
            await workspace.MutateAsync((tx, ct) =>
            {
                tx.Set(CloudRecords.LocationKey(subject), new CloudLocationRecord(subject, null, historical, 7));
                return Task.FromResult(true);
            });
        };
        var coherent = await changedModel.SearchAsync("Orbital lantern");
        check(coherent.Hits.Single(h => h.Material.TopicId == subject).Material.Location?.Folder == SystemFolder.RawInput,
            "cloud search: an edit during inference cannot mix new locations into old evidence");
        check((await textOnly.SearchAsync("Orbital lantern")).Hits.Single(h => h.Material.TopicId == subject).Material.EpisodeId == historical,
            "cloud search: the next snapshot observes the newly committed location");

        var racing = Guid.NewGuid();
        await workspace.MutateAsync((tx, ct) => { Put(tx, racing, "Copper meadow race-fixture", "Quiet harvesting", "Race source", new(SystemFolder.Inbox, null, null)); return Task.FromResult(true); });
        handler.BeforeReply = async input =>
        {
            if (!input.Contains("race-fixture", StringComparison.Ordinal)) return;
            handler.BeforeReply = null;
            await workspace.MutateAsync(async (tx, ct) =>
            {
                var t = (await tx.GetAsync<CloudTopicRecord>(CloudRecords.TopicKey(racing), ct))!;
                tx.Set(CloudRecords.TopicKey(racing), t with { Title = "Glass orchard race-new", Revision = t.Revision + 1 });
                return true;
            });
        };
        await rebuilt.RunBatchAsync();
        check(handler.BeforeReply is null && (await changedModel.SearchAsync("Orbital lantern")).Hits.All(h => h.Material.TopicId != racing),
            "cloud index: authoritative source is revalidated at commit after inference, without holding the editorial lease");
        await Drain(rebuilt);
        check((await changedModel.SearchAsync("Submarine beacon")).Hits.Any(h => h.Material.TopicId == racing && h.SemanticScore > 0),
            "cloud index: concurrent source edit converges on a later bounded sweep");

        var snapshot = await workspace.ReadAsync();
        var storedKey = (await Task.WhenAll(snapshot.Keys("vector:" + options2.IndexName + ":").Select(async key =>
            (Key: key, Record: await snapshot.GetAsync<CloudVectorRecord>(key))))).First(pair => pair.Record?.MaterialKey == "t:" + racing);
        await workspace.MutateAsync((tx, ct) => { tx.Set(storedKey.Key, storedKey.Record! with { ChunkHash = new string('0', 64) }); return Task.FromResult(true); });
        var corrupt = await changedModel.SearchAsync("Submarine beacon");
        check(corrupt.Hits.All(h => h.Material.TopicId != racing) && corrupt.Diagnostics.RejectedPoints > 0,
            "cloud search: persisted chunk identity is independently validated before cosine scoring");
        await Drain(rebuilt);
        check((await changedModel.SearchAsync("Submarine beacon")).Hits.Any(h => h.Material.TopicId == racing && h.SemanticScore > 0),
            "cloud index: malformed derived evidence is replaced from current text");

        var poison = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var fairTarget = Guid.Parse("00000000-0000-0000-0000-000000000002");
        await workspace.MutateAsync((tx, ct) =>
        {
            tx.Set(CloudRecords.EpisodeKey(poison), new CloudEpisodeRecord(poison, null, "Poison marker", false, 1));
            Put(tx, fairTarget, "Copper meadow fairness", "Quiet harvesting", "Fair source", new(SystemFolder.Inbox, null, null));
            return Task.FromResult(true);
        });
        var fairOptions = options2 with { IndexName = "rmv_cloudsearch_fair", BatchSize = 1 };
        handler.Poison = true;
        bool sawFailure = false; bool batchesBounded = true;
        for (var i = 0; i < 12; i++)
        {
            var batch = await new CloudVectorIndex(workspace, embedding2, fairOptions).RunBatchAsync();
            sawFailure |= batch.Failure == "EmbeddingUnavailableOrIncompatible";
            batchesBounded &= batch.Attempted <= 1;
        }
        var fair = await new CloudSearchService(workspace, embedding2, fairOptions).SearchAsync("Orbital lantern");
        check(sawFailure && batchesBounded && fair.Hits.Any(h => h.Material.TopicId == fairTarget && h.SemanticScore > 0),
            "cloud index: durable cursor is fair across cold workers and a permanently failing first material");
        handler.Poison = false;

        bool insecureRejected = false;
        try { _ = new CloudEmbedding(http, new("http://embedding.example.test/v1/embeddings"), "not-a-real-key", options, "embedding-test-v1"); }
        catch (ArgumentException) { insecureRejected = true; }
        check(insecureRejected, "cloud embedding: insecure cloud endpoint is rejected before sending credentials");
        bool credentialQueryRejected = false;
        try { _ = new CloudEmbedding(http, new("https://embedding.example.test/v1/embeddings?api-key=not-a-real-key"), "not-a-real-key", options, "embedding-test-v1"); }
        catch (ArgumentException) { credentialQueryRejected = true; }
        check(credentialQueryRejected, "cloud embedding: credentials in endpoint query strings are forbidden");
        handler.ExpectAzure = true;
        var azure = new CloudEmbedding(http, new("https://embedding.example.test/openai/deployments/embedding-test/embeddings?api-version=2024-02-01"),
            "not-a-real-key", options, "embedding-test-v1", CloudEmbeddingAuthentication.AzureApiKey);
        var azureVector = await azure.EmbedQueryAsync("Orbital lantern", CancellationToken.None);
        check(azureVector.Length == options.Dimensions && !handler.ContractViolation, "cloud embedding: Azure deployment URL and api-key authentication use the same validated embedding contract");
        handler.ExpectAzure = false;

        const string filename = "Lithium.png", query = "Lithium", museum = "Museum exhibit opens", caption = "Battery mineral supply expands";
        var imageBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGMwqTgAAAJQAW1tNdA6AAAAAElFTkSuQmCC");
        var topics = new CloudTopicService(workspace);
        async Task<Topic> WithPicture(string text, string title, string boundName = filename)
        {
            using var picture = new MemoryStream(imageBytes);
            return (await topics.CreateAsync(new(text, title, "", "Field desk", Attachments: [new(boundName, "image/png", AttachmentKind.OriginalImage, picture)]))).Topic;
        }
        var lithium = (await topics.CreateAsync(new(query, query, "", "Control"))).Topic;
        var unrelated = await WithPicture(museum + "\r\n Attachment： lithium.png  ", "Museum");
        var written = await WithPicture(query + " is in the written caption.\nAttachment: " + filename, "Field report");
        var captionOnly = await WithPicture(caption + "\nAttachment: " + filename, "Supply report");
        var otherField = await WithPicture(museum + "\nAttachment: " + filename, query + " bulletin");
        var comparison = await textOnly.SimilarityCandidatesAsync(lithium.Id, 100);
        check(comparison.Hits.All(h => h.Material.TopicId != unrelated.Id && h.Material.TopicId != captionOnly.Id)
            && comparison.Hits.Single(h => h.Material.TopicId == written.Id).Material.MatchedFields.SequenceEqual(["original"])
            && comparison.Hits.Single(h => h.Material.TopicId == otherField.Id).Material.MatchedFields.SequenceEqual(["title"]),
            "cloud comparison: prior filename is not evidence; written captions and other fields are");
        check((await textOnly.SearchAsync(query, 100)).Hits.Any(h => h.Material.TopicId == unrelated.Id && h.Material.MatchedFields.Contains("original")),
            "cloud search: ordinary lexical search still sees the retained filename");
        var legacy = await WithPicture(museum + "\nAttachment: " + filename, "Legacy museum", "archive.png");
        await Drain(rebuilt);
        comparison = await changedModel.SimilarityCandidatesAsync(lithium.Id, query, 25);
        check(comparison.Hits.All(h => h.Material.TopicId != unrelated.Id)
            && comparison.Hits.Any(h => h.Material.TopicId == captionOnly.Id && h.SemanticScore > 0 && h.Material.MatchedFields.Count == 0)
            && comparison.Hits.Any(h => h.Material.TopicId == written.Id && h.SemanticScore > 0 && h.Material.MatchedFields.Contains("original")),
            "cloud comparison: cleaned durable vectors preserve caption-based semantic-only and combined evidence");
        check(comparison.Hits.Any(h => h.Material.TopicId == legacy.Id && h.SemanticScore > 0 && h.Material.MatchedFields.Contains("original")),
            "cloud comparison: unbound filename-shaped writing stays indexed and searchable");
        // Seed the same legacy raw-text vector with an actual index run, then bind its actual
        // picture name without changing the prior vector, original text, or Topic revision.
        await workspace.MutateAsync((tx, _) =>
        {
            CloudRecords.SetTopic(tx, legacy with { Attachments = [legacy.Attachments.Single() with { FileName = filename }] });
            return Task.FromResult(true);
        });
        var fenced = await changedModel.SimilarityCandidatesAsync(lithium.Id, query, 25);
        check(fenced.Diagnostics.RejectedPoints > 0 && fenced.Hits.All(h => h.Material.TopicId != legacy.Id)
            && fenced.Hits.Any(h => h.Material.TopicId == captionOnly.Id && h.SemanticScore > 0),
            "cloud comparison: prior filename-derived chunk is rejected before ranking without hiding unaffected semantic matches");
        // Equivalent predecessor checkpoint: unchanged authoritative material was marked fully indexed and has no wake.
        var oldSnapshot = await workspace.ReadAsync();
        var indexStateKey = "vectorstate:" + options2.IndexName;
        var generation = (await oldSnapshot.GetAsync<CloudVectorState>(indexStateKey))!.Generation;
        var oldIdentity = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Topics = await oldSnapshot.ListAsync<CloudTopicRecord>("topic:"), Episodes = await oldSnapshot.ListAsync<CloudEpisodeRecord>("episode:"),
            Locations = await oldSnapshot.ListAsync<CloudLocationRecord>("location:"), Current = await CloudRecords.CurrentAsync(oldSnapshot)
        })));
        await workspace.MutateAsync((tx, _) =>
        {
            tx.Set(CloudReconciler.VectorProgressKey, new CloudVectorProgress(oldIdentity, oldIdentity, true, options2.Identity + ":" + embedding2.SourceIdentity));
            tx.Delete(CloudReconciler.VectorSignalKey);
            return Task.FromResult(true);
        });
        await new CloudReconciler(workspace).RepairVectorIntentAsync();
        var woken = await workspace.ReadAsync();
        var progress = await woken.GetAsync<CloudVectorProgress>(CloudReconciler.VectorProgressKey);
        check(progress is { Enabled: true } && progress.CompletedContentIdentity != progress.ObservedContentIdentity
            && await woken.GetAsync<CloudWorkSignal>(CloudReconciler.VectorSignalKey) is { Kind: "vector" },
            "cloud reconcile: previously completed unchanged workspace receives a bounded vector refresh wake");
        await Drain(rebuilt);
        var repopulated = await changedModel.SimilarityCandidatesAsync(lithium.Id, query, 25);
        check(repopulated.Diagnostics.RejectedPoints == 0 && repopulated.Hits.All(h => h.Material.TopicId != legacy.Id)
            && (await (await workspace.ReadAsync()).GetAsync<CloudVectorState>(indexStateKey))!.Generation == generation,
            "cloud index: bounded maintenance replaces the legacy vector without replacing the generation");

        for (var n = 0; n < 101; n++) await WithPicture(museum + "\nAttachment: " + filename, "Museum archive");
        var beyondRawPage = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        await workspace.MutateAsync((tx, _) => { Put(tx, beyondRawPage, "Supply report", "Lithium reserves expand", "Field desk", new(SystemFolder.Inbox, null, null)); return Task.FromResult(true); });
        handler.Outage = true;
        comparison = await changedModel.SimilarityCandidatesAsync(lithium.Id, query, 25);
        handler.Outage = false;
        var manualCap = await textOnly.SearchAsync(query, 100);
        check(comparison.Diagnostics.SemanticAvailability == "UnavailableOrIncompatible" && !comparison.Diagnostics.CandidatesBounded
            && comparison.Hits.Select(h => h.Material.TopicId).Order().SequenceEqual(new Guid?[] { written.Id, otherField.Id, beyondRawPage }.Order())
            && manualCap.Hits.Count == 100 && manualCap.Hits.All(h => h.Material.TopicId != beyondRawPage),
            "cloud comparison: over 100 filename-only matches do not crowd out independent lexical fallback");
        var completeFilter = await textOnly.FilterAsync(query);
        check(completeFilter.TopicIds.Count > 100 && completeFilter.TopicIds.Contains(beyondRawPage)
            && completeFilter.FolderCounts[SystemFolder.Inbox].Matched >= 1
            && !completeFilter.Diagnostics.CandidatesBounded,
            "workspace filter: all lexical matches survive the ranked search limit, including another folder");
        var retained = (await topics.GetAsync(unrelated.Id))!;
        await using var saved = await topics.OpenAttachmentAsync(unrelated.Id, retained.Attachments.Single().Id);
        using var copy = new MemoryStream(); await saved.CopyToAsync(copy);
        check(retained.OriginalContent == unrelated.OriginalContent && retained.Attachments.SequenceEqual(unrelated.Attachments) && copy.ToArray().SequenceEqual(imageBytes),
            "cloud comparison and reindexing retain authoritative text, metadata and picture bytes");

        static void Put(WorkspaceTransaction tx, Guid id, string title, string original, string source, TopicLocation location)
        {
            tx.Set(CloudRecords.TopicKey(id), new CloudTopicRecord(id, original, title, "", source, null, 1, []));
            tx.Set(CloudRecords.LocationKey(id), new CloudLocationRecord(id, location.Folder, location.EpisodeId, location.EpisodeOrder));
        }
        static async Task Drain(CloudVectorIndex index)
        {
            for (var i = 0; i < 512; i++)
            {
                var batch = await index.RunBatchAsync();
                if (batch.Attempted > 8) throw new InvalidOperationException("Unbounded index batch.");
                if (!batch.HasMore) return;
            }
            throw new InvalidOperationException("Cloud vector maintenance did not converge.");
        }
    }

    private sealed class EmbeddingHttp : HttpMessageHandler
    {
        public bool Outage, ContractViolation, Delay, Poison, ExpectAzure;
        public Func<string, Task>? BeforeReply;
        public string? Invalid;
        public int ValidRequests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Delay) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (Outage) return new(HttpStatusCode.ServiceUnavailable);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var root = json.RootElement;
            var credentialValid = ExpectAzure ? request.Headers.TryGetValues("api-key", out var keys) && keys.Single() == "not-a-real-key" && request.Headers.Authorization is null
                : request.Headers.Authorization?.Parameter == "not-a-real-key";
            if (request.Method != HttpMethod.Post || !credentialValid
                || root.GetProperty("model").GetString() != "embedding-test" || root.GetProperty("input").ValueKind != JsonValueKind.String
                || root.TryGetProperty("max_tokens", out _)) ContractViolation = true;
            ValidRequests++;
            var input = root.GetProperty("input").GetString()!;
            if (BeforeReply is { } before) await before(input);
            if (Poison && input.Contains("Poison marker", StringComparison.Ordinal)) return new(HttpStatusCode.ServiceUnavailable);
            var vector = input.Contains("lithium", StringComparison.OrdinalIgnoreCase) || input.Contains("Battery mineral supply expands", StringComparison.Ordinal) ? new[] { -1f, 0f, 0f }
                : input.Contains("Glass orchard", StringComparison.OrdinalIgnoreCase) || input.Contains("Submarine beacon", StringComparison.OrdinalIgnoreCase) ? new[] { 0f, 1f, 0f }
                : input.Contains("Copper meadow", StringComparison.OrdinalIgnoreCase) || input.Contains("Orbital lantern", StringComparison.OrdinalIgnoreCase) ? new[] { 1f, 0f, 0f } : new[] { 0f, 0f, 1f };
            if (Invalid == "dimensions") vector = [1f];
            if (Invalid == "zero") vector = [0f, 0f, 0f];
            if (Invalid == "non-finite") return new(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent("{\"model\":\"embedding-test-v1\",\"data\":[{\"index\":0,\"embedding\":[1e100,0,0]}]}") };
            return new(HttpStatusCode.OK) { RequestMessage = request, Content = JsonContent.Create(new { model = Invalid == "wrong-model" ? "chat-model" : "embedding-test-v1",
                data = Invalid == "count" ? Array.Empty<object>() : new object[] { new { index = 0, embedding = vector } } }) };
        }
    }
}
