using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI.Workflows;

namespace RadioManager.Backend;

public sealed record TextPreparationOptions
{
    public TimeSpan Lease { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan ModelTimeout { get; init; } = TimeSpan.FromSeconds(45);
    public int MaximumModelAttempts { get; init; } = 2;
    public int MaximumProcessingFailures { get; init; } = 3;
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(30);
}
public sealed record PreparationRunOptions
{
    public IReadOnlyCollection<PreparationStep> RerunSteps { get; init; } = [];
}
public sealed record TextPreparationOutcome(Topic? PublishedTopic, ProcessingError? Error, bool InterventionRequired);

// Owns one explicitly supplied attempt. The private Quartz worker discovers and claims work.
public sealed class TextPreparationService : IDisposable
{
    private readonly TopicService topics;
    private readonly ProcessingService processing;
    private readonly HybridSearchService search;
    private readonly WebSourceService web;
    private readonly PreparationAgents agents;
    private readonly TextPreparationOptions options;
    private readonly ImagePreparationAgent? images;
    private readonly VoicePreparation? voice;
    public TextPreparationService(TopicService topics, ProcessingService processing, TextSearchService search, WebSourceService web,
        PreparationModelOptions model, TextPreparationOptions? options = null, HttpClient? modelTransport = null, ImagePreparationOptions? imageCapability = null, HttpClient? imageTransport = null, VoicePreparationOptions? voiceCapability = null, HttpClient? voiceTransport = null)
        : this(topics, processing, search.TextualRetrieval(), web, model, options, modelTransport, imageCapability, imageTransport, voiceCapability, voiceTransport) { }
    public TextPreparationService(TopicService topics, ProcessingService processing, HybridSearchService search, WebSourceService web,
        PreparationModelOptions model, TextPreparationOptions? options = null, HttpClient? modelTransport = null, ImagePreparationOptions? imageCapability = null, HttpClient? imageTransport = null, VoicePreparationOptions? voiceCapability = null, HttpClient? voiceTransport = null)
    {
        this.topics = topics; this.processing = processing; this.search = search; this.web = web;
        this.options = options ?? new();
        if (this.options.Lease < TimeSpan.FromSeconds(1) || this.options.Lease > TimeSpan.FromHours(1)
            || this.options.ModelTimeout <= TimeSpan.Zero || this.options.ModelTimeout > TimeSpan.FromMinutes(2)
            || this.options.MaximumModelAttempts is < 1 or > 3 || this.options.MaximumProcessingFailures is < 1 or > 10
            || this.options.RetryDelay < TimeSpan.Zero || this.options.RetryDelay > TimeSpan.FromDays(7)) throw new ArgumentException("Invalid bounded preparation policy.");
        agents = new(model, modelTransport);
        voice = voiceCapability is null ? null : new(voiceCapability, voiceTransport);
        try { images = imageCapability is null ? null : new(imageCapability, imageTransport); } catch { voice?.Dispose(); throw; }
    }
    public Task<TextPreparationOutcome> PrepareAsync(ProcessingAttempt attempt, CancellationToken ct = default)
        => PrepareAsync(attempt, new PreparationRunOptions(), ct);

    public async Task<TextPreparationOutcome> PrepareAsync(ProcessingAttempt attempt, PreparationRunOptions runOptions, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runOptions);
        if (runOptions.RerunSteps is null || runOptions.RerunSteps.Any(step => !Enum.IsDefined(step))) throw new ArgumentException("Invalid preparation step.");
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var heartbeatStop = new CancellationTokenSource();
        Exception? ownershipFailure = null;
        await processing.RenewAsync(attempt, options.Lease, ct);
        var heartbeat = Heartbeat();
        var state = new State(attempt) { RerunSteps = runOptions.RerunSteps.ToHashSet() };
        try
        {
            var steps = new (string Name, Func<State, CancellationToken, ValueTask<State>> Run)[]
            {
                ("AcquireUntrustedSources", Guard(Sources)), ("TranscribeOriginalVoice", Guard(Transcription)), ("UnderstandOriginalImages", Guard(Images)), ("ExtractFacts", Guard(Extract)),
                ("GenerateMissingHeadline", Guard(Headline)), ("WriteEditorialArticle", Guard(Editorial)), ("VerifySourceFidelity", Guard(Fidelity)), ("ReviewSimilarityEvidence", Guard(Similarity))
            };
            var executors = steps.Select(s => s.Run.BindAsExecutor(s.Name)).ToArray();
            var builder = new WorkflowBuilder(executors[0]);
            for (var i = 1; i < executors.Length; i++) builder.AddEdge(executors[i - 1], executors[i]);
            var workflow = builder.WithOutputFrom(executors[^1]).Build();
            await using var run = await InProcessExecution.RunAsync(workflow, state, cancellationToken: operation.Token);
            if (ownershipFailure is not null) ExceptionDispatchInfo.Capture(ownershipFailure).Throw();
            state.Failure?.Throw();
            operation.Token.ThrowIfCancellationRequested();
            if (!state.Ready) throw new InvalidPreparationException();
            var published = await processing.PublishAsync(attempt, new(state.Article!.Markdown, state.Title, state.Disposition), operation.Token);
            return new(published, null, false);
        }
        catch (OperationCanceledException) when (ownershipFailure is not null) { ExceptionDispatchInfo.Capture(ownershipFailure).Throw(); throw; }
        catch (OperationCanceledException) { throw; }
        catch (ProcessingOwnershipException) { throw; }
        catch (Exception ex) when (ex is InvalidPreparationException or ModelPreparationException or InterventionException or ImageInputException or VoiceInputException)
        {
            operation.Token.ThrowIfCancellationRequested();
            var error = ex switch { InvalidPreparationException => ProcessingError.InvalidResult, InterventionException intervention => intervention.Error, ImageInputException image => image.Error, VoiceInputException audio => audio.Error, _ => ProcessingError.ModelUnavailable };
            var interventionRequired = ex is InterventionException or ImageInputException or VoiceInputException;
            await processing.RecordPreparationDiagnosticAsync(attempt, state.Step, interventionRequired ? PreparationDiagnosticCode.InterventionRequired
                : error == ProcessingError.InvalidResult ? PreparationDiagnosticCode.InvalidResult : PreparationDiagnosticCode.ModelUnavailable, operation.Token);
            var diagnostics = await processing.GetDiagnosticsAsync(attempt.TopicId, operation.Token);
            await processing.RecordFailureAsync(attempt, error, interventionRequired || error == ProcessingError.InvalidResult || diagnostics!.FailureCount + 1 >= options.MaximumProcessingFailures,
                options.RetryDelay, operation.Token);
            return new(null, error, interventionRequired);
        }
        finally
        {
            heartbeatStop.Cancel();
            await heartbeat;
        }
        Func<State, CancellationToken, ValueTask<State>> Guard(Func<State, CancellationToken, Task> action) => async (s, _) =>
        {
            if (s.Failure is not null) return s;
            try { operation.Token.ThrowIfCancellationRequested(); await action(s, operation.Token); }
            catch (Exception ex) { s.Failure = ExceptionDispatchInfo.Capture(ex); }
            return s;
        };
        async Task Heartbeat()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(options.Lease / 3, heartbeatStop.Token);
                    await processing.RenewAsync(attempt, options.Lease, operation.Token);
                }
            }
            catch (OperationCanceledException) when (heartbeatStop.IsCancellationRequested || ct.IsCancellationRequested) { }
            catch (Exception ex) { ownershipFailure = ex; operation.Cancel(); }
        }
    }
    private async Task Sources(State s, CancellationToken ct)
    {
        s.Step = PreparationStep.Sources;
        await processing.ReportProgressAsync(s.Attempt, ProcessingStage.Extracting, ct);
        s.Topic = await topics.GetAsync(s.Attempt.TopicId, ct) ?? throw new ProcessingOwnershipException();
        if (voice is null && s.Topic.Attachments.Any(VoicePreparation.IsVoice))
            throw new InterventionException(ProcessingError.TranscriptionUnavailable);
        if (images is null && s.Topic.Attachments.Any(a => a.Kind == AttachmentKind.OriginalImage || a.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)))
            throw new InterventionException(ProcessingError.ImageUnderstandingUnavailable);
        s.Links = WebSourceService.ExtractLinks(s.Topic.OriginalContent).ToArray();
        if (s.Links.Length > 8 || s.Topic.OriginalContent.Length > 64000) throw new InterventionException(ProcessingError.InputTooLarge);
        var pages = new List<object>();
        s.SourceBodies.Add(new("submission", SourceFidelity.WithoutLinks(s.Topic.OriginalContent)));
        var fetchIncomplete = false;
        var fetchedAny = false;
        foreach (var link in s.Links)
        {
            var page = await web.FetchAsync(link, ct);
            ct.ThrowIfCancellationRequested();
            if (page.ArticleText?.Length > 64000) throw new InterventionException(ProcessingError.InputTooLarge);
            pages.Add(new { Url = link, Outcome = page.Outcome.ToString(), UntrustedText = page.ArticleText });
            if (page.Outcome == WebFetchOutcome.Success && page.ArticleText is not null)
                s.SourceBodies.Add(new(link, SourceFidelity.WithoutLinks(page.ArticleText)));
            fetchIncomplete |= page.Outcome != WebFetchOutcome.Success;
            fetchedAny |= page.Outcome == WebFetchOutcome.Success;
        }
        var remainingSubmission = s.Topic.OriginalContent;
        foreach (var link in s.Links) remainingSubmission = remainingSubmission.Replace(link, "", StringComparison.Ordinal);
        if (s.Links.Length > 0 && !fetchedAny && !remainingSubmission.Any(char.IsLetterOrDigit) && !s.Topic.Attachments.Any(VoicePreparation.IsVoice) && !s.Topic.Attachments.Any(a => a.Kind == AttachmentKind.OriginalImage || a.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))) throw new InterventionException(ProcessingError.SourceUnavailable);
        s.SourceData = JsonSerializer.Serialize(new { UntrustedSubmission = s.Topic.OriginalContent, OriginalUrls = s.Links, UntrustedPages = pages, Sources = s.SourceBodies });
        if (s.SourceData.Length > 192000) throw new InterventionException(ProcessingError.InputTooLarge);
        s.SourceIdentity = Hash(JsonSerializer.Serialize(new { s.SourceData, s.Topic.Title, s.Topic.Source, Attachments = s.Topic.Attachments, agents.Identity }));
        await processing.RecordPreparationDiagnosticAsync(s.Attempt, s.Step, fetchIncomplete ? PreparationDiagnosticCode.FetchIncomplete : PreparationDiagnosticCode.Validated, ct);
    }
    private async Task Transcription(State s, CancellationToken ct)
    {
        if (voice is null) return;
        s.Step = PreparationStep.Transcription;
        var opened = await voice.Open(topics, s.Topic!, ct);
        if (opened.Length == 0) return;
        var originals = opened.Select(v => v.Original).ToArray();
        var dependency = Hash(JsonSerializer.Serialize(new { originals, voice.Identity, VoicePreparation.Contract }));
        var saved = s.RerunSteps.Contains(s.Step) ? null : await processing.ReadIntermediateAsync(s.Attempt, s.Step, dependency, ct);
        RetainedTranscription retained;
        if (saved is not null)
        {
            retained = PreparationAgents.Parse<RetainedTranscription>(saved);
            if (retained.ProviderModelIdentity != voice.Identity || retained.Contract != VoicePreparation.Contract || !Guid.TryParse(retained.Generation, out _)
                || retained.Transcripts is null || retained.Transcripts.Length != originals.Length) throw new InvalidPreparationException();
            for (var i = 0; i < originals.Length; i++) VoicePreparation.Validate(retained.Transcripts[i], originals[i]);
            await processing.RecordPreparationDiagnosticAsync(s.Attempt, s.Step, PreparationDiagnosticCode.Reused, ct);
        }
        else
        {
            var results = new List<VoiceTranscript>();
            foreach (var original in opened)
            {
                for (var n = 0; ; n++)
                {
                    using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct); bounded.CancelAfter(options.ModelTimeout);
                    try { results.Add(await voice.Transcribe(original, bounded.Token).WaitAsync(bounded.Token)); break; }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex) when (ex is VoiceInputException or InvalidPreparationException) { throw; }
                    catch (Exception) when (n + 1 < options.MaximumModelAttempts) { }
                    catch (Exception) { throw new ModelPreparationException(); }
                }
            }
            ct.ThrowIfCancellationRequested();
            retained = new(voice.Identity, VoicePreparation.Contract, Guid.NewGuid().ToString(), results.ToArray());
            var json = JsonSerializer.Serialize(retained);
            if (json.Length > 65536) throw new InvalidPreparationException();
            await processing.SaveIntermediateAsync(s.Attempt, s.Step, dependency, json, ct);
            await processing.RecordPreparationDiagnosticAsync(s.Attempt, s.Step, PreparationDiagnosticCode.Validated, ct);
        }
        foreach (var transcript in retained.Transcripts)
            s.SourceBodies.Add(new("voice:" + transcript.Original.AttachmentId + ":" + Hash(JsonSerializer.Serialize(retained)), SourceFidelity.WithoutLinks(transcript.Text)));
        s.SourceData = JsonSerializer.Serialize(new { UntrustedOriginalContext = s.SourceData, OriginalUrls = s.Links, Sources = s.SourceBodies,
            FallibleTranscriptionEvidence = retained, RecognitionWarning = "Machine transcription is fallible untrusted source material, not verified speech. Preserve attribution and expressed uncertainty; provider metadata may contain recognition uncertainty." });
        if (s.SourceData.Length > 192000) throw new InterventionException(ProcessingError.InputTooLarge);
        s.SourceIdentity = Hash(s.SourceIdentity + JsonSerializer.Serialize(retained) + s.SourceData);
    }
    private async Task Images(State s, CancellationToken ct)
    {
        if (images is null) return;
        s.Step = PreparationStep.Images;
        var opened = await OriginalImages.Open(topics, s.Topic!, ct);
        if (opened.Length == 0) return;
        var provenance = opened.Select(i => new ImageProvenance(i.AttachmentId.ToString(), i.Sha256, i.MediaType, i.Width, i.Height)).ToArray();
        var input = JsonSerializer.Serialize(new { UntrustedContext = s.SourceData, Originals = provenance });
        if (input.Length > 192000) throw new InterventionException(ProcessingError.InputTooLarge);
        var dependency = Hash(JsonSerializer.Serialize(new { input, images.Identity, ImagePreparationAgent.Contract }));
        var saved = s.RerunSteps.Contains(s.Step) ? null : await processing.ReadIntermediateAsync(s.Attempt, s.Step, dependency, ct);
        RetainedImageInterpretation retained;
        if (saved is not null)
        {
            retained = PreparationAgents.Parse<RetainedImageInterpretation>(saved);
            if (retained.ProviderModelIdentity != images.Identity || retained.Contract != ImagePreparationAgent.Contract
                || retained.Originals is null || !retained.Originals.SequenceEqual(provenance)) throw new InvalidPreparationException();
            ImagePreparationAgent.Validate(retained.Interpretation, opened);
            await processing.RecordPreparationDiagnosticAsync(s.Attempt, s.Step, PreparationDiagnosticCode.Reused, ct);
        }
        else
        {
            string raw;
            for (var n = 0; ; n++)
            {
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bounded.CancelAfter(options.ModelTimeout);
                try { raw = await images.Run(input, opened, bounded.Token).WaitAsync(bounded.Token); break; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) when (n + 1 < options.MaximumModelAttempts) { }
                catch (Exception) { throw new ModelPreparationException(); }
            }
            ct.ThrowIfCancellationRequested();
            var result = PreparationAgents.Parse<ImageInterpretation>(raw);
            ImagePreparationAgent.Validate(result, opened);
            retained = new(images.Identity, ImagePreparationAgent.Contract, provenance, result);
            var json = JsonSerializer.Serialize(retained);
            if (json.Length > 65536) throw new InvalidPreparationException();
            await processing.SaveIntermediateAsync(s.Attempt, s.Step, dependency, json, ct);
            await processing.RecordPreparationDiagnosticAsync(s.Attempt, s.Step, PreparationDiagnosticCode.Validated, ct);
        }
        var derived = retained.Interpretation.Images.Select(i => new PreparationSource("image:" + i.AttachmentId + ":" + Hash(JsonSerializer.Serialize(retained)), SourceFidelity.WithoutLinks(i.SupportedText()))).ToArray();
        s.SourceBodies.AddRange(derived);
        for (var i = 0; i < derived.Length; i++)
            if (retained.Interpretation.Images[i].Uncertainties().Length != 0) s.UncertainSources.Add(derived[i].SourceId);
        s.SourceData = JsonSerializer.Serialize(new { UntrustedOriginalContext = s.SourceData, OriginalUrls = s.Links, Sources = s.SourceBodies, FallibleImageEvidence = retained, DerivedImageMaterial = retained.Interpretation.Images.Select(i => new { i.AttachmentId, SupportedText = i.SupportedText(), Uncertainties = i.Uncertainties() }) });
        if (s.SourceData.Length > 192000) throw new InterventionException(ProcessingError.InputTooLarge);
        s.SourceIdentity = Hash(s.SourceIdentity + JsonSerializer.Serialize(retained) + s.SourceData);
    }
    public void Dispose() { images?.Dispose(); voice?.Dispose(); }
    private async Task Extract(State s, CancellationToken ct)
    {
        s.Step = PreparationStep.Extraction;
        var table = SourcePassages.Create(s.SourceBodies);
        var input = JsonSerializer.Serialize(new { UntrustedContext = s.SourceData, OriginalUrls = s.Links, PassageTable = table });
        if (input.Length > 384000) throw new InterventionException(ProcessingError.InputTooLarge);
        var wire = await Stage<ExtractionWire>(s, s.SourceIdentity, input,
            value => ValidateExtraction(ResolveExtraction(value, table, s.UncertainSources), s.Links, s.SourceBodies), ct);
        s.Facts = ResolveExtraction(wire, table, s.UncertainSources);
    }
    internal static ExtractedNews ResolveExtraction(ExtractionWire wire, IReadOnlyList<SourcePassage> table, ISet<string>? uncertainSources = null)
    {
        if (wire.Passages is null || table.Count == 0 || wire.Passages.Length != table.Count
            || wire.Passages.Where((p, i) => p is null || p.PassageId != table[i].PassageId).Any())
            throw new InvalidPreparationException("ordered passage coverage");
        var central = table.SingleOrDefault(p => p.PassageId == wire.MeaningPassageId)
            ?? throw new InvalidPreparationException("central passage identity");
        return new(central.Text, table.Select(p => p.Text).ToArray(), wire.References,
            table.Where((p, i) => ExpressedUncertainty.IsUncertain(p.Text, wire.Passages[i].ExpressedUncertainty || (uncertainSources?.Contains(p.SourceId) ?? false))).Select(p => p.Text).ToArray(),
            table.Select(p => new SourceEvidence(p.SourceId, p.Text)).ToArray());
    }
    internal static void ValidateExtraction(ExtractedNews facts, string[] links, IReadOnlyList<PreparationSource> sources)
    {
        Text(facts.Meaning, 8000); Strings(facts.Facts, true); Strings(facts.Uncertainties, false); Strings(facts.References, false);
        if (!facts.References.SequenceEqual(links)) throw new InvalidPreparationException("references");
        SourceFidelity.Extraction(facts, sources);
    }
    private async Task Headline(State s, CancellationToken ct)
    {
        s.Step = PreparationStep.Headline;
        s.Title = s.Topic!.Title;
        if (!string.IsNullOrEmpty(s.Title)) return;
        var table = HeadlineClaims.Create(s.SourceBodies);
        var input = JsonSerializer.Serialize(new { ExtractedNews = s.Facts, ClaimTable = table });
        if (input.Length > 384000) throw new InterventionException(ProcessingError.InputTooLarge);
        s.Title = (await Stage<NewsHeadline>(s, Hash(s.SourceIdentity + input), input, headline => {
            Text(headline.Title, 500);
            SourceFidelity.Headline(HeadlineClaims.Resolve(headline, table, s.SourceBodies), headline.Title);
        }, ct)).Title;
    }
    private async Task Editorial(State s, CancellationToken ct)
    {
        s.Step = PreparationStep.Editorial;
        await processing.ReportProgressAsync(s.Attempt, ProcessingStage.Preparing, ct);
        var input = JsonSerializer.Serialize(new { ExtractedNews = s.Facts, Title = s.Title });
        s.Article = await Stage<NewsArticle>(s, Hash(s.SourceIdentity + input), input, article =>
        {
            Text(article.Markdown, 32000);
            SourceFidelity.Article(s.Facts!, article.Markdown);
            if (s.Facts!.References.Any(link => !article.Markdown.Contains(link, StringComparison.Ordinal))) throw new InvalidPreparationException();
        }, ct);
    }
    private async Task Fidelity(State s, CancellationToken ct)
    {
        s.Step = PreparationStep.Fidelity;
        var generatedTitle = string.IsNullOrEmpty(s.Topic!.Title) ? s.Title : null;
        var input = JsonSerializer.Serialize(new { Sources = s.SourceBodies, HeadlineClaimTable = HeadlineClaims.Create(s.SourceBodies), Article = SourceFidelity.WithoutLinks(s.Article!.Markdown), GeneratedTitle = generatedTitle });
        if (input.Length > 768000) throw new InterventionException(ProcessingError.InputTooLarge);
        await Stage<FidelityReview>(s, Hash(s.SourceIdentity + input), input,
            review => SourceFidelity.Review(review, s.SourceBodies, s.Article.Markdown, generatedTitle), ct);
    }
    private async Task Similarity(State s, CancellationToken ct)
    {
        s.Step = PreparationStep.Similarity;
        var results = await search.SimilarityCandidatesAsync(s.Attempt.TopicId, 25, ct);
        await processing.RecordRetrievalDiagnosticAsync(s.Attempt, results.Diagnostics, ct);
        var candidates = new List<Topic>();
        foreach (var hit in results.Hits)
            if (hit.Material.TopicId is Guid id && id != s.Attempt.TopicId && await topics.GetAsync(id, ct) is Topic candidate) candidates.Add(candidate);
        if (candidates.Count != 0)
        {
            await processing.ReportProgressAsync(s.Attempt, ProcessingStage.SimilarityReview, ct);
            var data = JsonSerializer.Serialize(new { ExtractedNews = s.Facts, CurrentPersistedCandidates = candidates.Select(t => new { t.Id, t.Revision, t.Title, t.OriginalContent, t.FinalContent, t.Location }) });
            if (data.Length > 192000) throw new InterventionException(ProcessingError.InputTooLarge);
            var review = await Stage<SimilarityReview>(s, Hash(s.SourceIdentity + data), data, result =>
            {
                if (result.Matches is null || result.Matches.Length != candidates.Count || result.Matches.Any(m => m is null)) throw new InvalidPreparationException();
                var ids = new HashSet<Guid>();
                foreach (var match in result.Matches)
                {
                    Text(match.Reason, 2000);
                    if (!Guid.TryParse(match.TopicId, out var id) || !candidates.Any(c => c.Id == id) || !ids.Add(id)
                        || match.Relationship is not ("ClearRepeat" or "SubstantiveUpdate" or "Unrelated" or "Uncertain")
                        || match.Relationship == "ClearRepeat" && match.MeaningfulNewFacts
                        || match.Relationship == "SubstantiveUpdate" && !match.MeaningfulNewFacts) throw new InvalidPreparationException();
                }
            }, ct);
            s.Disposition = review.Matches.Any(m => m.Relationship == "Uncertain") ? PreparationDisposition.Review
                : review.Matches.Any(m => m.Relationship == "ClearRepeat") ? PreparationDisposition.Duplicates : PreparationDisposition.Inbox;
        }
        await processing.RecordPreparationDiagnosticAsync(s.Attempt, s.Step, PreparationDiagnosticCode.SemanticCheckIncomplete, ct);
        s.Ready = true;
    }
    private async Task<T> Stage<T>(State s, string dependency, string input, Action<T> validate, CancellationToken ct)
    {
        var saved = s.RerunSteps.Contains(s.Step) ? null : await processing.ReadIntermediateAsync(s.Attempt, s.Step, dependency, ct);
        if (saved is not null)
        {
            var reused = PreparationAgents.Parse<T>(saved); validate(reused);
            await processing.RecordPreparationDiagnosticAsync(s.Attempt, s.Step, PreparationDiagnosticCode.Reused, ct);
            return reused;
        }
        for (var attempt = 0; ; attempt++)
        {
            string raw;
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(options.ModelTimeout);
            try { raw = await agents.RunAsync(s.Step, input, bounded.Token).WaitAsync(bounded.Token); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) when (attempt + 1 < options.MaximumModelAttempts) { continue; }
            catch (Exception) { throw new ModelPreparationException(); }
            ct.ThrowIfCancellationRequested();
            var parsed = PreparationAgents.Parse<T>(raw); validate(parsed);
            var validatedJson = JsonSerializer.Serialize(parsed);
            if (validatedJson.Length > 131072) throw new InvalidPreparationException();
            await processing.SaveIntermediateAsync(s.Attempt, s.Step, dependency, validatedJson, ct);
            await processing.RecordPreparationDiagnosticAsync(s.Attempt, s.Step, PreparationDiagnosticCode.Validated, ct);
            return parsed;
        }
    }
    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static void Text(string? value, int limit) { if (string.IsNullOrWhiteSpace(value) || value.Length > limit || value.Contains('\0')) throw new InvalidPreparationException(); }
    private static void Strings(string[]? values, bool nonempty)
    {
        if (values is null || values.Length > 100 || nonempty && values.Length == 0) throw new InvalidPreparationException();
        foreach (var value in values) Text(value, 4000);
    }
    private sealed class State(ProcessingAttempt attempt)
    {
        internal HashSet<PreparationStep> RerunSteps = [];
        internal ProcessingAttempt Attempt = attempt;
        internal PreparationStep Step;
        internal Topic? Topic;
        internal string[] Links = [];
        internal List<PreparationSource> SourceBodies = [];
        internal HashSet<string> UncertainSources = [];
        internal string SourceData = "", SourceIdentity = "";
        internal ExtractedNews? Facts;
        internal string? Title;
        internal NewsArticle? Article;
        internal PreparationDisposition Disposition = PreparationDisposition.Inbox;
        internal bool Ready;
        internal ExceptionDispatchInfo? Failure;
    }
    private sealed class InterventionException(ProcessingError error) : Exception { internal ProcessingError Error = error; }
    private sealed class ModelPreparationException : Exception;
}
