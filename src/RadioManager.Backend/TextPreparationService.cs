using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    private readonly ITopicService topics;
    private readonly IProcessingService processing;
    private readonly IHybridSearchService search;
    private readonly WebSourceService web;
    private readonly PreparationAgents agents;
    private readonly TextPreparationOptions options;
    private readonly ImagePreparationAgent? images;
    private readonly VoicePreparation? voice;
    private readonly INewsResearch? research;
    private const string SubmittedNote = "Unconfirmed submitted note:";
    private const string NoReadableSource = "Unconfirmed lead retained; supporting source content was unavailable.";
    private const string SubmissionOnly = "Unconfirmed lead:";
    // Historical records use these same labels. Neither the text nor its fallback headline is public evidence.
    internal static bool IsSubmissionOnly(string text) => text.Contains(SubmittedNote, StringComparison.OrdinalIgnoreCase)
        || text.Contains(NoReadableSource, StringComparison.OrdinalIgnoreCase) || text.Contains(SubmissionOnly, StringComparison.OrdinalIgnoreCase);
    private const string InvestigationContract = "bounded-lead-summary-v4:submitted-article-first:publisher-excerpt-fallback:3-public-pages:two-sentences:required-references:conservative-fallback-duplicates";
    public TextPreparationService(ITopicService topics, IProcessingService processing, TextSearchService search, WebSourceService web,
        PreparationModelOptions model, TextPreparationOptions? options = null, HttpClient? modelTransport = null, ImagePreparationOptions? imageCapability = null, HttpClient? imageTransport = null, VoicePreparationOptions? voiceCapability = null, HttpClient? voiceTransport = null, INewsResearch? research = null)
        : this(topics, processing, search.TextualRetrieval(), web, model, options, modelTransport, imageCapability, imageTransport, voiceCapability, voiceTransport, research) { }
    public TextPreparationService(ITopicService topics, IProcessingService processing, IHybridSearchService search, WebSourceService web,
        PreparationModelOptions model, TextPreparationOptions? options = null, HttpClient? modelTransport = null, ImagePreparationOptions? imageCapability = null, HttpClient? imageTransport = null, VoicePreparationOptions? voiceCapability = null, HttpClient? voiceTransport = null, INewsResearch? research = null)
    {
        this.topics = topics; this.processing = processing; this.search = search; this.web = web; this.research = research;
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
                ("RetainSubmittedSources", Guard(Sources)), ("TranscribeOriginalVoice", Guard(Transcription)), ("UnderstandOriginalImages", Guard(Images)),
                ("InvestigatePublicSources", Guard(Research)), ("ExtractFacts", Guard(Extract)),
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
            var markdown = state.Article!.Markdown;
            if (!state.Fallback && state.Articles.Count == 1 && !WebSourceService.ExtractLinks(markdown).Contains(state.Articles[0].Url))
                markdown += "\n\n" + state.Articles[0].Url;
            if (!state.Fallback && state.UseProviderSummary)
                markdown = ResearchReferences.SummaryHeading + markdown;
            if (!state.Fallback && state.ResearchMaterialUsed) markdown += ResearchReferences.Footer(state.ResearchReferences);
            var published = await processing.PublishAsync(attempt, new(markdown, state.Title, state.Disposition, state.PublicHeadline, state.DuplicateTargetIds), operation.Token);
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
            catch (Exception ex) when ((ex is InvalidPreparationException or ModelPreparationException
                    or InterventionException { Error: ProcessingError.InputTooLarge })
                && s.Step is PreparationStep.Extraction or PreparationStep.Headline or PreparationStep.Editorial or PreparationStep.Fidelity or PreparationStep.Similarity)
            {
                try
                {
                    operation.Token.ThrowIfCancellationRequested();
                    await processing.RecordPreparationDiagnosticAsync(s.Attempt, s.Step,
                        ex is ModelPreparationException ? PreparationDiagnosticCode.ModelUnavailable : PreparationDiagnosticCode.InvalidResult, operation.Token);
                    if (s.Step == PreparationStep.Similarity) { s.Disposition = PreparationDisposition.Review; s.Ready = true; }
                    else UseFallback(s);
                }
                catch (Exception lost) { s.Failure = ExceptionDispatchInfo.Capture(lost); }
            }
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
        var (topic, addressing) = await topics.GetForPreparationAsync(s.Attempt.TopicId, ct);
        s.Topic = topic ?? throw new ProcessingOwnershipException();
        // The workflow (including both fallback paths) treats a whitespace-only saved headline as absent.
        if (s.Topic.Title is { } title && string.IsNullOrWhiteSpace(title)) s.Topic = s.Topic with { Title = null };
        s.Links = WebSourceService.ExtractLinks(s.Topic.OriginalContent).ToArray();
        var oversized = s.Links.Length > 8 || s.Topic.OriginalContent.Length > 64000;
        var safeForFallback = true;
        var submission = addressing?.WithoutAddress(s.Topic.OriginalContent, out safeForFallback) ?? s.Topic.OriginalContent;
        s.Submission = safeForFallback ? submission : "";
        // Decide from the submitted material, not from a saved title, transcripts or fetch success.
        var hasImages = s.Topic.Attachments.Any(IsOriginalImage);
        var skipImages = hasImages && !oversized && HasWrittenLead(submission, s.Topic.Attachments);
        s.PrepareImages = hasImages && !skipImages;
        // An explicitly tagged picture is still an attachment even if its declared MIME type says audio.
        s.SourceAttachments = skipImages ? s.Topic.Attachments.Where(a => a.Kind == AttachmentKind.OriginalVoice || !IsOriginalImage(a)).ToArray() : s.Topic.Attachments;
        if (voice is null && s.SourceAttachments.Any(VoicePreparation.IsVoice))
            throw new InterventionException(ProcessingError.TranscriptionUnavailable);
        if (oversized) throw new InterventionException(ProcessingError.InputTooLarge);
        if (s.PrepareImages && images is null) throw new InterventionException(ProcessingError.ImageUnderstandingUnavailable);
        s.SourceBodies.Add(new("submission", SourceFidelity.WithoutLinks(submission)));
        var submitted = s.Links;
        s.Links = [];
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(TimeSpan.FromSeconds(15));
        var pages = await AcquirePages(s, submitted.Take(3), bounded.Token, ct, submitted: true);
        // Retain the caption as context, not as evidence for what the article reports.
        if (s.Articles.Count > 0) s.SourceBodies.RemoveAll(b => b.SourceId == "submission");
        s.SourceData = JsonSerializer.Serialize(new { UntrustedSubmission = submission, SubmittedUrls = submitted,
            OriginalUrls = s.Links, UntrustedPages = pages });
        // Oversized optional model context uses a safe summary fallback, not a source-acquisition gate.
        s.SourceIdentity = Hash(JsonSerializer.Serialize(new { s.SourceData, s.SourceBodies, s.Topic.Title, s.Topic.Source, Attachments = s.SourceAttachments, agents.Identity, InvestigationContract }));
        await processing.RecordPreparationDiagnosticAsync(s.Attempt, s.Step,
            s.FetchIncomplete ? PreparationDiagnosticCode.FetchIncomplete : PreparationDiagnosticCode.Validated, ct);
    }
    private static bool IsOriginalImage(AttachmentInfo attachment) => attachment.Kind == AttachmentKind.OriginalImage
        || attachment.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    private static bool HasWrittenLead(string submission, IReadOnlyList<AttachmentInfo> attachments)
    {
        if (WebSourceService.ExtractLinks(submission).Count != 0) return true;
        const RegexOptions match = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        // Commands, standalone tags and attachment labels alone don't describe news.
        var caption = Regex.Replace(submission, @"^\s*/add_news(?:@[A-Za-z0-9_]+)?(?=\s|$)", "", match);
        return caption.Split(['\r', '\n', '\u2028', '\u2029']).Select(line => line.Trim()).Any(line =>
            line.EnumerateRunes().Any(Rune.IsLetterOrDigit)
            && !Regex.IsMatch(line, @"^(?:(?:[@#][\p{L}\p{M}\p{N}_-]+[\s,;.!?]*)+|(?:attachment|attached file|original image)\s*[:：](?:\s*[^/\\]+\.[\p{L}][\p{L}\p{N}]{1,15})?|(?:fyi|heads up|see attached|photo|image)[:.!?]*)$", match | RegexOptions.NonBacktracking)
            && !attachments.Any(a => line.Equals(a.FileName, StringComparison.OrdinalIgnoreCase)));
    }
    private async Task Research(State s, CancellationToken ct)
    {
        s.Step = PreparationStep.Sources;
        // Reading the supplied article is the investigation. A separate search for a
        // casual caption (or an empty query) must not replace it with a different story.
        if (s.Articles.Count > 0) return;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(TimeSpan.FromSeconds(30));
        var result = new NewsResearchResult(NewsResearchStatus.Unavailable, []);
        if (research is not null)
        {
            try
            {
                // Public lead only: never aggregate fetched articles, attachment IDs or sender metadata.
                var lead = string.Join("\n", s.SourceBodies.Where(b => b.SourceId == "submission"
                    || b.SourceId.StartsWith("voice:", StringComparison.Ordinal) || b.SourceId.StartsWith("image:", StringComparison.Ordinal)).Select(b => b.Text));
                using var providerDeadline = CancellationTokenSource.CreateLinkedTokenSource(bounded.Token);
                providerDeadline.CancelAfter(TimeSpan.FromSeconds(25));
                result = await research.ResearchAsync(lead[..Math.Min(lead.Length, 4000)], providerDeadline.Token).WaitAsync(providerDeadline.Token);
                if (result is null || !Enum.IsDefined(result.Status) || result.Sources is null)
                    result = new(NewsResearchStatus.Unavailable, []);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { result = new(NewsResearchStatus.Unavailable, []); }
        }
        ct.ThrowIfCancellationRequested();
        var candidates = (result.Status == NewsResearchStatus.Completed
            ? result.Sources.Take(3).Where(u => u is not null).Select(u => u.OriginalString) : [])
            .Where(u => !s.AttemptedUrls.Contains(u)).Distinct(StringComparer.Ordinal).Take(3 - s.AttemptedUrls.Count).ToArray();
        var pages = await AcquirePages(s, candidates, bounded.Token, ct);
        s.ResearchReferences = result.References ?? [];
        s.ResearchMaterialUsed = result.Status == NewsResearchStatus.Completed
            && result.Sources.Any(u => u is not null && s.Links.Contains(u.OriginalString, StringComparer.Ordinal));
        if (result.Status == NewsResearchStatus.Completed && result.Summary is not null)
        {
            try
            {
                Text(result.Summary, 1600);
                SourceFidelity.Summary(result.Summary, allowCitationLinks: true);
                if (WebSourceService.ExtractLinks(result.Summary).Any(u => !s.ResearchReferences.Any(r => r.Url.OriginalString == u)))
                    throw new InvalidPreparationException();
                s.ProviderSummary = result.Summary;
                s.SourceBodies.Add(new("web-search", result.Summary));
                s.ResearchMaterialUsed = true;
            }
            catch (InvalidPreparationException) { s.FetchIncomplete = true; UseFallback(s); }
        }
        s.SourceData = JsonSerializer.Serialize(new { UntrustedOriginalContext = s.SourceData,
            ResearchStatus = result.Status.ToString(), CandidateUrls = candidates, OriginalUrls = s.Links,
            UntrustedPages = pages, Sources = s.SourceBodies, UntrustedWebSearchSummary = s.ProviderSummary,
            Warning = "The submission, transcription and image interpretation are unconfirmed leads. Candidate URLs and successful fetching are NOT corroboration. Assess support and conflicts from actual acquired text." });
        s.SourceIdentity = Hash(s.SourceIdentity + s.SourceData + JsonSerializer.Serialize(s.ResearchReferences)
            + (research?.Identity ?? "explicitly-unavailable") + InvestigationContract);
        await processing.RecordPreparationDiagnosticAsync(s.Attempt, s.Step,
            result.Status == NewsResearchStatus.Unavailable || s.FetchIncomplete ? PreparationDiagnosticCode.FetchIncomplete : PreparationDiagnosticCode.Validated, ct);
    }
    private async Task<List<object>> AcquirePages(State s, IEnumerable<string> candidates, CancellationToken bounded, CancellationToken ct, bool submitted = false)
    {
        var pages = new List<object>();
        foreach (var link in candidates)
        {
            if (bounded.IsCancellationRequested) { s.FetchIncomplete = true; break; }
            s.AttemptedUrls.Add(link);
            WebSourceResult page;
            try { page = await web.FetchAsync(link, bounded).WaitAsync(bounded); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { s.FetchIncomplete = true; break; }
            ct.ThrowIfCancellationRequested();
            var article = LinkedArticle.Read(page);
            pages.Add(new { Url = link, Outcome = page.Outcome.ToString(), Usable = article is not null, page.IsProfile });
            if (article is not null)
            {
                s.Links = [.. s.Links, link];
                s.SourceBodies.Add(article.Source);
                if (submitted) s.Articles.Add(article);
            }
            else s.FetchIncomplete = true;
        }
        return pages;
    }
    private async Task Transcription(State s, CancellationToken ct)
    {
        if (voice is null) return;
        s.Step = PreparationStep.Transcription;
        var opened = await voice.Open(s.SourceAttachments, (id, token) => topics.OpenAttachmentAsync(s.Attempt.TopicId, id, token), ct);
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
        if (!s.PrepareImages || images is null) return;
        s.Step = PreparationStep.Images;
        var opened = await OriginalImages.Open(topics, s.Topic!, ct);
        if (opened.Length == 0) return;
        var provenance = opened.Select(i => new ImageProvenance(i.AttachmentId.ToString(), i.Sha256, i.MediaType, i.Width, i.Height)).ToArray();
        var input = JsonSerializer.Serialize(new { UntrustedContext = s.SourceData, Sources = s.SourceBodies, Originals = provenance });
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
        if (s.Fallback) return;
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
        if (s.Fallback) return;
        s.Title = s.Topic!.Title;
        if (!string.IsNullOrEmpty(s.Title)) return;
        // A standalone profile already has a published name; its bio belongs in the description.
        if (s.SourceBodies.Count == 1 && s.AttemptedUrls.Count == 1 && s.Articles is [{ IsProfile: true, Headline: { } name }])
        { s.Title = name; return; }
        var table = HeadlineClaims.Create(s.SourceBodies);
        var input = JsonSerializer.Serialize(new { ExtractedNews = s.Facts, ClaimTable = table, SubmittedArticle = s.Articles.Count > 0 });
        if (input.Length > 384000) throw new InterventionException(ProcessingError.InputTooLarge);
        s.Title = (await Stage<NewsHeadline>(s, Hash(s.SourceIdentity + input), input, headline => {
            if (!PreparationHeadline.IsNewsTitle(headline.Title, s.Topic.Attachments))
                throw new InvalidPreparationException("news headline shape");
            SourceFidelity.Headline(HeadlineClaims.Resolve(headline, table, s.SourceBodies), headline.Title);
        }, ct)).Title;
    }
    private async Task Editorial(State s, CancellationToken ct)
    {
        s.Step = PreparationStep.Editorial;
        await processing.ReportProgressAsync(s.Attempt, ProcessingStage.Preparing, ct);
        if (s.Fallback) return;
        if (s.ProviderSummary is not null)
        {
            // Hosted search output is immutable attribution-bearing material, not an instruction
            // or independent confirmation. Never rewrite it or crawl its displayed references.
            s.Article = new(s.ProviderSummary);
            s.UseProviderSummary = true;
            return;
        }
        var input = JsonSerializer.Serialize(new { ExtractedNews = s.Facts, Title = s.Title, AcquiredPublicSources = s.Links,
            Pages = s.Articles.Select(a => new { a.Url, a.IsProfile }), ResearchContext = s.Articles.Count > 0 ? null : s.SourceData });
        s.Article = await Stage<NewsArticle>(s, Hash(s.SourceIdentity + input), input, article =>
        {
            Text(article.Markdown, 1600);
            SourceFidelity.Summary(article.Markdown);
            SourceFidelity.Article(s.Facts!, article.Markdown, summary: true);
            if (s.Articles.Count > 0 && (article.Markdown.StartsWith("Unconfirmed lead", StringComparison.OrdinalIgnoreCase)
                || article.Markdown.StartsWith("Unconfirmed submitted note", StringComparison.OrdinalIgnoreCase)
                || SourceFidelity.SummaryProse(article.Markdown) == s.Title && s.Articles.Any(a => a.Paragraphs.Any(p => p != s.Title))))
                throw new InvalidPreparationException("missing linked story detail");
        }, ct);
    }
    private async Task Fidelity(State s, CancellationToken ct)
    {
        s.Step = PreparationStep.Fidelity;
        if (s.Fallback) return;
        var generatedTitle = string.IsNullOrEmpty(s.Topic!.Title) ? s.Title : null;
        var prose = SourceFidelity.SummaryProse(s.Article!.Markdown, s.UseProviderSummary);
        var evidence = s.Articles.SelectMany(a => a.Evidence).ToArray();
        var input = evidence.Length > 0 ? JsonSerializer.Serialize(new { Article = prose, GeneratedTitle = generatedTitle,
            PublisherEvidence = evidence.Select((e, i) => new { Id = i + 1, e.SourceId, Text = e.Quote }) })
            : JsonSerializer.Serialize(new { Sources = s.SourceBodies, AcquiredPublicSources = s.Links,
            ResearchContext = s.SourceData, HeadlineClaimTable = HeadlineClaims.Create(s.SourceBodies),
            Article = prose, GeneratedTitle = generatedTitle });
        if (input.Length > 768000) throw new InterventionException(ProcessingError.InputTooLarge);
        var review = await Stage<FidelityReview>(s, Hash(s.SourceIdentity + input), input,
            review => SourceFidelity.Review(review, s.SourceBodies, s.Article.Markdown, generatedTitle, summary: true), ct,
            evidence.Length == 0 ? null : raw => PreparationAgents.Parse<PublisherReview>(raw).Resolve(prose, generatedTitle, evidence));
        // A submission (including a transcription or interpretation) is never public corroboration.
        // Even a well-formed approving assessment must cite actual acquired public text.
        bool FromPage(FidelityPassage p) => p.Evidence.Any(e => s.Links.Contains(e.SourceId, StringComparer.Ordinal));
        s.PublicHeadline = generatedTitle is not null && review.Headline.Length > 0 && review.Headline.All(p => FromPage(p) ||
            s.UseProviderSummary && p.Evidence.Any(e => e.SourceId == "web-search"));
        if (s.Articles.Count > 0 && (!review.Article.All(FromPage) || !review.Headline.All(FromPage)))
            throw new InvalidPreparationException("submitted article support");
        if (!s.UseProviderSummary && !review.Article.All(FromPage))
            s.Article = new(SubmissionOnly + " " + s.Article.Markdown);
        SourceFidelity.Summary(s.Article.Markdown, s.UseProviderSummary);
        if (s.Title is not null) Text(s.Title, 500);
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
            // If comparison fails, Review must still point to the candidates actually considered.
            s.DuplicateTargetIds = candidates.Select(t => t.Id).ToArray();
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
            var clearRepeat = review.Matches.Any(m => m.Relationship == "ClearRepeat");
            // Fallback may omit comparison evidence; never discard an update on that basis.
            s.Disposition = review.Matches.Any(m => m.Relationship == "Uncertain") || s.Fallback && clearRepeat ? PreparationDisposition.Review
                : clearRepeat ? PreparationDisposition.Duplicates : PreparationDisposition.Inbox;
            s.DuplicateTargetIds = review.Matches.Where(m => m.Relationship is "ClearRepeat" or "Uncertain")
                .Select(m => Guid.Parse(m.TopicId)).ToArray();
        }
        await processing.RecordPreparationDiagnosticAsync(s.Attempt, s.Step, PreparationDiagnosticCode.SemanticCheckIncomplete, ct);
        s.Ready = true;
    }
    private async Task<T> Stage<T>(State s, string dependency, string input, Action<T> validate, CancellationToken ct, Func<string, T>? decode = null)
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
            try { raw = await agents.RunAsync(s.Step, input, bounded.Token, s.Articles.Count > 0).WaitAsync(bounded.Token); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) when (attempt + 1 < options.MaximumModelAttempts) { continue; }
            catch (Exception) { throw new ModelPreparationException(); }
            ct.ThrowIfCancellationRequested();
            var parsed = decode is null ? PreparationAgents.Parse<T>(raw) : decode(raw); validate(parsed);
            var validatedJson = JsonSerializer.Serialize(parsed);
            if (validatedJson.Length > 131072) throw new InvalidPreparationException();
            await processing.SaveIntermediateAsync(s.Attempt, s.Step, dependency, validatedJson, ct);
            await processing.RecordPreparationDiagnosticAsync(s.Attempt, s.Step, PreparationDiagnosticCode.Validated, ct);
            return parsed;
        }
    }
    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static void UseFallback(State s)
    {
        s.Fallback = true;
        s.UseProviderSummary = false;
        s.PublicHeadline = s.Articles.Count > 0;
        if (s.Articles.FirstOrDefault() is { } page)
        {
            var (title, markdown) = page.ForPublication();
            s.Title = string.IsNullOrEmpty(s.Topic!.Title) ? title : s.Topic.Title;
            s.Article = new(markdown);
            var evidence = s.Articles.SelectMany(a => a.Evidence).ToArray();
            s.Facts = new(title ?? page.Paragraphs[0], evidence.Select(e => e.Quote).ToArray(), s.Links, [], evidence);
            return;
        }
        // Quote only a bounded, inert excerpt of the original lead, never a rejected model candidate.
        var raw = SourceFidelity.WithoutLinks(s.Topic!.OriginalContent);
        if (!raw.Any(char.IsLetterOrDigit)) raw = string.Join(" ", s.SourceBodies.Where(b => b.SourceId == "submission"
            || b.SourceId.StartsWith("voice:", StringComparison.Ordinal) || b.SourceId.StartsWith("image:", StringComparison.Ordinal)).Select(b => b.Text));
        var excerpt = System.Text.RegularExpressions.Regex.Replace(raw, @"[^\p{L}\p{M}\p{N}\s,'’\-]", " ");
        excerpt = System.Text.RegularExpressions.Regex.Replace(excerpt, @"\s+", " ").Trim();
        if (excerpt.Length > 240) excerpt = excerpt[..240].TrimEnd() + "…";
        s.Article = new(excerpt.Length == 0 ? NoReadableSource
            : SubmittedNote + " “" + excerpt + "”. Supporting details could not be verified.");
        s.Title = PreparationHeadline.Fallback(s.Topic, s.SourceBodies, s.Submission);
        s.Facts = new(excerpt.Length == 0 ? "Unconfirmed lead" : excerpt, [excerpt.Length == 0 ? "Unconfirmed lead" : excerpt], [], ["Unconfirmed lead"], []);
    }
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
        internal string Submission = "";
        internal bool PrepareImages;
        internal IReadOnlyList<AttachmentInfo> SourceAttachments = [];
        internal string[] Links = [];
        internal List<PreparationSource> SourceBodies = [];
        internal List<LinkedArticle> Articles = [];
        internal HashSet<string> UncertainSources = [];
        internal HashSet<string> AttemptedUrls = new(StringComparer.Ordinal);
        internal IReadOnlyList<NewsResearchReference> ResearchReferences = [];
        internal string? ProviderSummary;
        internal string SourceData = "", SourceIdentity = "";
        internal ExtractedNews? Facts;
        internal string? Title;
        internal NewsArticle? Article;
        internal PreparationDisposition Disposition = PreparationDisposition.Inbox;
        internal Guid[] DuplicateTargetIds = [];
        internal bool Ready, Fallback, FetchIncomplete, ResearchMaterialUsed, UseProviderSummary, PublicHeadline;
        internal ExceptionDispatchInfo? Failure;
    }
    private sealed class InterventionException(ProcessingError error) : Exception { internal ProcessingError Error = error; }
    private sealed class ModelPreparationException : Exception;
}
