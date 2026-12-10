using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RadioManager.Storage;
using RadioManager.Backend;

static class VoicePreparationTests
{
    internal static VoicePreparationOptions Options(string model = "synthetic-model")
    {
        var ffmpeg = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_FFMPEG")
            ?? (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(dir => Path.Combine(dir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"))
                .FirstOrDefault(File.Exists) ?? throw new InvalidOperationException("Set RADIOMANAGER_TEST_FFMPEG to the ffmpeg executable.");
        return new(new("https://controlled.invalid/v1/audio/transcriptions"), "synthetic-private-key", model, ffmpeg);
    }
    internal static async Task Run(AzureWorkspace workspace, Action<string> pass)
    {
        const string transcript = "The mayor said the bridge may open Tuesday.";
        const string writtenCaption = "The bridge is still closed.\r\n\r\n**Última hora:** aún no hay fecha.";
        var ffmpeg = Options().FfmpegPath;
        var topics = new CloudTopicService(workspace); var processing = new CloudProcessingService(workspace);
        var wav = Wav(16000); var ogg = await Encode("ogg", "libopus"); var mp3 = await Encode("mp3", "libmp3lame"); var mp4 = await Encode("mp4", "aac", ["-movflags", "frag_keyframe+empty_moov"]);
        var regularMp4 = await RegularMp4();
        var recorded = await New(bytes: wav);
        // Keep the retained metadata but point it at a blob that never existed in this fixture.
        var missing = recorded with { Attachments = [recorded.Attachments.Single() with { Id = Guid.NewGuid() }] };
        await workspace.MutateAsync((tx, _) => { CloudRecords.SetTopic(tx, missing); return Task.FromResult(true); });
        await Invalid(missing, ProcessingError.VoiceMissing);
        pass("missing original voice is reported as missing without calling the speech provider");
        foreach (var bytes in new[] { wav, ogg, mp3, mp4, regularMp4 })
        foreach (var caption in new[] { "", writtenCaption })
        {
            var topic = await New(caption, bytes);
            using var vh = new VoiceModel(); using var voiceHttp = new HttpClient(vh); using var th = new ControlledModel(); using var text = new HttpClient(th); using var service = Service(text, voiceHttp);
            var result = await service.PrepareAsync(await Claim(topic));
            var saved = (await topics.GetAsync(topic.Id))!;
            Check(result.PublishedTopic?.Id == topic.Id && saved is { Title: "Human title", Location.Folder: SystemFolder.Inbox }, "publication " + result.Error);
            Check(saved.OriginalContent == caption && saved.Attachments.SequenceEqual(topic.Attachments), "original metadata");
            await using var original = await topics.OpenAttachmentAsync(topic.Id, topic.Attachments[0].Id); using var copy = new MemoryStream(); await original.CopyToAsync(copy);
            Check(copy.ToArray().SequenceEqual(bytes) && vh.Calls == 1 && vh.ValidRequest, "original bytes and normalized transcription request");
            Check(th.ExtractionInput.Contains(transcript) && th.ExtractionInput.Contains("FallibleTranscriptionEvidence") && th.ExtractionInput.Contains("voice:") && th.ExtractionInput.Contains("logprobs"), "fallible transcript provenance");
            CheckBody(saved, caption, th);
            var retained = await (await workspace.ReadAsync()).GetAsync<TranscriptionStage>($"preparation-stage:{topic.Id:D}:Transcription");
            Check(retained!.ResultJson.Contains(topic.Attachments[0].Sha256) && retained.ResultJson.Contains("Samples") && retained.ResultJson.Contains("fallible-transcription-v1"), "retained provenance");
        }
        pass("voice-only/captioned actual WAV/Ogg Opus/MP3/MP4 retained media, multipart PCM WAV submission, attribution/uncertainty/fidelity and original/human-title preservation");
        var voiceLead = await New();
        voiceLead = await topics.SaveAsync(voiceLead.Id, new(voiceLead.Revision, "", null, ""));
        using (var vh = new VoiceModel()) using (var voiceHttp = new HttpClient(vh))
        using (var th = new ControlledModel { Override = (step, _) => step == "Extraction" ? "{}" : null })
        using (var text = new HttpClient(th)) using (var service = Service(text, voiceHttp))
        {
            var outcome = await service.PrepareAsync(await Claim(voiceLead));
            var saved = (await topics.GetAsync(voiceLead.Id))!;
            Check(outcome.Error is null && saved.Location.Folder == SystemFolder.Inbox
                && saved.Title == "The mayor said the bridge may open Tuesday." && saved.OriginalContent == voiceLead.OriginalContent
                && saved.Attachments.SequenceEqual(voiceLead.Attachments) && saved.FinalContent.StartsWith("Unconfirmed submitted note:"), "voice fallback names the transcribed subject with attribution and uncertainty");
            Check(vh.Calls == 1 && th.Calls["Extraction"] == 1 && !th.Calls.ContainsKey("Headline") && !th.Calls.ContainsKey("Fidelity"), "voice fallback adds no model work");
        }
        pass("ready lead: voice-derived fallback title keeps attribution and uncertainty without another model call");
        const string privateCue = "Ring the studio bell before the interview.";
        using (var marked = await VoiceStoryFixture.CreateAsync(workspace, transcript + "\n\nOff-air: " + privateCue, "Bridge hearing", "voice desk"))
        using (var model = new ControlledModel { Override = (step, _) => step == "Extraction" ? "{}" : null })
        {
            var research = new ControlledResearch("marked-transcript", NewsResearchStatus.Unavailable, []);
            var (outcome, saved) = await marked.PrepareAsync(model, research: research);
            Check(outcome.Error is null && saved.Title == "Bridge hearing" && saved.Location.Folder == SystemFolder.Inbox, "a marked recording does not replace a human headline");
            // Look for the words, not the label/period that the old voice fallback stripped.
            const string privateWords = "Ring the studio bell";
            Check(!saved.FinalContent.Contains(privateWords) && saved.FinalContent.Contains("Unconfirmed"), "the voice fallback must not quote the flattened producer instruction");
            Check(!research.Lead.Contains(privateWords) && !model.ExtractionInput.Contains(privateWords) && !model.SimilarityInput.Contains(privateWords),
                "neither the working transcript nor its provider metadata supplies off-air evidence");
            var retained = await (await workspace.ReadAsync()).GetAsync<TranscriptionStage>($"preparation-stage:{saved.Id:D}:Transcription");
            Check(retained!.ResultJson.Contains(privateWords), "the desk still has the complete original transcript");
            var episodes = new CloudEpisodeService(workspace);
            await new CloudCompositionService(workspace).AppendToCurrentAsync(saved.Id, saved.Revision, await episodes.GetCurrentAsync());
            var aired = await episodes.AirCurrentAsync(await episodes.GetCurrentAsync());
            var edition = await (await new PublicEpisodeReader(workspace).OpenAsync()).EpisodeAsync(aired.HistoricalEpisode.Id);
            Check(edition!.Stories.Single().Body?.Contains(privateWords) != true && await new CloudNewsReportService(workspace).GenerateAsync(aired.HistoricalEpisode.Id) == "• Bridge hearing",
                "the voice fallback and its saved headline cannot carry private words into the edition or report");
        }
        pass("a marked transcript stays in the private transcription, never in the fallback summary, public edition, listener report or research query");
        var mixedPicture = ImagePreparationTests.Image();
        foreach (var caption in new[] { "", writtenCaption })
        {
            // Even a declared audio MIME type on an explicitly tagged picture is not a second voice recording.
            var mixed = await New(caption, wav, mixedPicture, caption.Length == 0 ? "image/png" : "audio/ogg");
            var voice = mixed.Attachments.Single(a => a.Kind == AttachmentKind.OriginalVoice);
            var picture = mixed.Attachments.Single(a => a.Kind == AttachmentKind.OriginalImage);
            var reads = new PreparationAttachmentReads(topics, voice.Id);
            using var vh = new VoiceModel(); using var v = new HttpClient(vh);
            using var ih = new ImageModel(); using var image = new HttpClient(ih);
            using var th = new ControlledModel(); using var text = new HttpClient(th);
            using var service = new TextPreparationService(reads, processing, new CloudSearchService(workspace), new WebSourceService(), PreparationTests.Model, modelTransport: text,
                imageCapability: new(PreparationTests.Model), imageTransport: image, voiceCapability: Options(), voiceTransport: v);
            var attempt = await Claim(mixed);
            var result = await service.PrepareAsync(attempt);
            var saved = (await topics.GetAsync(mixed.Id))!;
            Check(result.Error is null && result.PublishedTopic?.Id == mixed.Id && saved.Location.Folder == SystemFolder.Inbox
                && saved.Title == "Human title" && saved.OriginalContent == caption
                && saved.Attachments.SequenceEqual(mixed.Attachments), "mixed voice and picture prepares the transcript and preserves originals: " + result.Error);
            CheckBody(saved, caption, th);
            Check(vh.Calls == 1 && vh.ValidRequest && reads.AllowedReads == 1 && reads.UnexpectedReads == 0 && ih.Calls == 0,
                "the voice original alone is opened and transcribed; the image provider is unused");
            Check(th.ExtractionInput.Contains(transcript) && th.ExtractionInput.Contains("voice:" + voice.Id)
                && th.ExtractionInput.Contains("FallibleTranscriptionEvidence") && !th.ExtractionInput.Contains("image:")
                && !th.ExtractionInput.Contains("FallibleImageEvidence")
                && (await processing.GetPreparationDiagnosticsAsync(attempt)).All(d => d.Step != PreparationStep.Images),
                "text preparation uses real transcript provenance, never picture evidence");
            foreach (var (attachment, expected) in new[] { (voice, wav), (picture, mixedPicture) })
            {
                await using var original = await topics.OpenAttachmentAsync(saved.Id, attachment.Id);
                using var copy = new MemoryStream(); await original.CopyToAsync(copy);
                Check(copy.ToArray().SequenceEqual(expected), "mixed original bytes unchanged: " + attachment.Kind);
            }
        }
        pass("mixed voice and picture transcribes only the real voice, with or without a written caption; both originals remain intact");
        foreach (var disabled in new[] { await New(), await New(transcript, wav, mixedPicture) })
        {
            using var th = new ControlledModel(); using var text = new HttpClient(th);
            using var service = new TextPreparationService(topics, processing, new CloudSearchService(workspace), new WebSourceService(), PreparationTests.Model, modelTransport: text);
            var result = await service.PrepareAsync(await Claim(disabled));
            Check(result.Error == ProcessingError.TranscriptionUnavailable && result.InterventionRequired && th.Calls.Count == 0,
                "missing speech capability cannot be bypassed by the caption or picture");
        }
        foreach (var options in new[] { new VoicePreparationOptions(new("http://controlled.invalid"), "key", "model", ffmpeg), new(new("https://controlled.invalid"), "", "model", ffmpeg), new(new("https://controlled.invalid"), "key", "", ffmpeg), new(new("https://controlled.invalid"), "key", "model", "/missing/ffmpeg") })
            await Throws<ArgumentException>(() => { using var x = new VoicePreparation(options, null); return Task.CompletedTask; });
        pass("disabled/incomplete private speech configuration fails closed, including voice with a picture and caption");
        foreach (var (bytes, error) in new[] { (Encoding.UTF8.GetBytes("not audio"), ProcessingError.VoiceUnsupported), (wav[..^1], ProcessingError.VoiceInvalid), (ogg[..^1], ProcessingError.VoiceInvalid), (Wav(16000 * 121), ProcessingError.VoiceDecodeLimit), (new byte[VoicePreparation.MaximumBytes + 1], ProcessingError.InputTooLarge) })
            await Invalid(await New(bytes: bytes), error);
        var multitrack = await Encode("mp4", "aac", ["-map", "0:a", "-map", "0:a", "-movflags", "frag_keyframe+empty_moov"]);
        await Invalid(await New(bytes: multitrack), ProcessingError.VoiceInvalid);
        await Invalid(await New(bytes: ogg.Concat(ogg).ToArray()), ProcessingError.VoiceInvalid);
        var tooMany = (await topics.CreateAsync(new("", "Human title", "", "sender", Attachments: Enumerable.Range(0, 3).Select(_ => new IncomingAttachment("x", "x", AttachmentKind.OriginalVoice, new MemoryStream(wav))).ToArray()))).Topic; await Invalid(tooMany, ProcessingError.InputTooLarge);
        pass("unsupported/corrupt/count/encoded-byte/decoded-duration limits prevent provider submission");
        foreach (var output in new[] { "{}", "{\"text\":\"\"}", "{\"text\":\"hi\",\"text\":\"bye\"}", "{\"text\":42}", "broken", JsonSerializer.Serialize(new { text = new string('x', 16001) }), new string('x', 65537) })
        {
            var topic = await New(); using var vh = new VoiceModel { Output = output }; using var v = new HttpClient(vh); using var th = new ControlledModel(); using var text = new HttpClient(th); using var service = Service(text, v);
            Check((await service.PrepareAsync(await Claim(topic))).Error == ProcessingError.InvalidResult && th.Calls.Count == 0, "invalid transcription");
        }
        foreach (var status in new[] { HttpStatusCode.Redirect, HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized })
        { var topic = await New(); using var vh = new VoiceModel { Status = status }; using var v = new HttpClient(vh); using var th = new ControlledModel(); using var text = new HttpClient(th); using var service = Service(text, v); Check((await service.PrepareAsync(await Claim(topic))).Error == ProcessingError.TranscriptionRejected && vh.Calls == 1, "closed provider rejection"); }
        var retry = await New();
        using (var vh = new VoiceModel { Failures = 1 }) using (var v = new HttpClient(vh)) using (var th = new ControlledModel()) using (var text = new HttpClient(th)) using (var service = Service(text, v))
        {
            Check((await service.PrepareAsync(await Claim(retry))).Error == ProcessingError.ModelUnavailable, "transient");
            // Eligibility uses Storage server time bounds; zero delay does not mean the next request can claim immediately.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            ProcessingAttempt? next;
            while ((next = await processing.TryClaimAsync(retry.Id, TimeSpan.FromSeconds(30), deadline.Token)) is null)
                await Task.Delay(100, deadline.Token);
            Check((await service.PrepareAsync(next)).PublishedTopic is not null && vh.Calls == 2, "retry recovery");
        }
        var timeout = await New(); using (var vh = new VoiceModel { Before = ct => Task.Delay(Timeout.Infinite, ct) }) using (var v = new HttpClient(vh)) using (var th = new ControlledModel()) using (var text = new HttpClient(th)) using (var service = Service(text, v, new() { ModelTimeout = TimeSpan.FromMilliseconds(30), MaximumModelAttempts = 2 }))
            Check((await service.PrepareAsync(await Claim(timeout))).Error == ProcessingError.ModelUnavailable && vh.Calls == 2, "deadline");
        pass("malformed/empty/excessive transcripts and redirect/permanent rejection fail closed; transient retries and provider deadlines bounded");
        foreach (var stage in new[] { "Editorial", "Fidelity" })
        {
            var topic = await New(); using var vh = new VoiceModel(); using var v = new HttpClient(vh);
            using var th = new ControlledModel { Override = (step, input) =>
            {
                if (step != stage && !(stage == "Editorial" && step == "Fidelity")) return null;
                if (step == "Editorial") return JsonSerializer.Serialize(new NewsArticle("The mayor said the bridge may open Tuesday to provide benefits."));
                using var json = JsonDocument.Parse(input); var review = ControlledModel.Verification(json.RootElement);
                return JsonSerializer.Serialize(review with { Article = review.Article.Select(p => p with { Relation = "Unsupported" }).ToArray() });
            } };
            using var text = new HttpClient(th); using var service = Service(text, v);
            Check((await service.PrepareAsync(await Claim(topic))).PublishedTopic is { Location.Folder: SystemFolder.Inbox } saved
                && saved.FinalContent.Contains("Unconfirmed") && !saved.FinalContent.Contains("benefits")
                && th.Calls.GetValueOrDefault("Fidelity") == 1, "voice invention/fidelity rejection replaces candidate while retaining lead " + stage);
        }
        pass("voice-derived invented benefit reaches independent review and cannot bypass mandatory fidelity rejection");
        static void CheckBody(Topic saved, string caption, ControlledModel model)
        {
            var derived = caption.Length == 0;
            Check(saved.FinalContent == (derived ? "Unconfirmed lead: " + transcript : caption),
                "voice alone yields the qualified summary; a distinct written caption is saved verbatim");
            Check(!model.Calls.ContainsKey("Headline") && model.Calls.GetValueOrDefault("Editorial") == (derived ? 1 : 0)
                && model.Calls.GetValueOrDefault("Fidelity") == (derived ? 1 : 0), "only the derived body needs editorial and fidelity for a human title");
        }
        TextPreparationService Service(HttpClient text, HttpClient voice, TextPreparationOptions? policy = null, string model = "synthetic-model") => new(topics, processing, new CloudSearchService(workspace), new WebSourceService(), PreparationTests.Model,
            policy ?? new() { MaximumModelAttempts = 1, RetryDelay = TimeSpan.Zero }, text, voiceCapability: Options(model), voiceTransport: voice);
        async Task<Topic> New(string caption = "", byte[]? bytes = null, byte[]? image = null, string imageMediaType = "image/png")
        { var attachments = new List<IncomingAttachment> { new("untrusted.exe", "application/octet-stream", AttachmentKind.OriginalVoice, new MemoryStream(bytes ?? wav)) }; if (image is not null) attachments.Add(new("bridge.png", imageMediaType, AttachmentKind.OriginalImage, new MemoryStream(image))); return (await topics.CreateAsync(new(caption, "Human title", "", "sender", Attachments: attachments))).Topic; }
        async Task<ProcessingAttempt> Claim(Topic t) => await processing.TryClaimAsync(t.Id, TimeSpan.FromSeconds(30)) ?? throw new InvalidOperationException("claim");
        async Task Invalid(Topic t, ProcessingError expected) { using var vh = new VoiceModel(); using var v = new HttpClient(vh); using var th = new ControlledModel(); using var text = new HttpClient(th); using var service = Service(text, v); var result = await service.PrepareAsync(await Claim(t)); Check(result.Error == expected && result.InterventionRequired && vh.Calls == 0, "input " + expected + " actual " + result.Error); }
        async Task<byte[]> RegularMp4()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".m4a");
            try
            {
                var start = new ProcessStartInfo(ffmpeg) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-f", "wav", "-i", "pipe:0", "-c:a", "aac", "-f", "mp4", path }) start.ArgumentList.Add(arg);
                using var p = Process.Start(start)!; var errors = p.StandardError.ReadToEndAsync(); await p.StandardInput.BaseStream.WriteAsync(Wav(16000 * 10)); p.StandardInput.Close(); await p.WaitForExitAsync(); Check(p.ExitCode == 0 && (await errors).Length == 0, "regular indexed MP4 fixture"); return await System.IO.File.ReadAllBytesAsync(path);
            }
            finally { System.IO.File.Delete(path); }
        }
        async Task<byte[]> Encode(string format, string codec, string[]? extra = null)
        {
            var start = new ProcessStartInfo(ffmpeg) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-f", "wav", "-i", "pipe:0", "-c:a", codec }.Concat(extra ?? []).Concat(["-f", format, "pipe:1"])) start.ArgumentList.Add(arg);
            using var p = Process.Start(start)!; var output = new MemoryStream(); var copy = p.StandardOutput.BaseStream.CopyToAsync(output); var errors = p.StandardError.ReadToEndAsync(); await p.StandardInput.BaseStream.WriteAsync(wav); p.StandardInput.Close(); await Task.WhenAll(copy, p.WaitForExitAsync()); Check(p.ExitCode == 0 && (await errors).Length == 0, "fixture encoding"); return output.ToArray();
        }
    }
    internal static byte[] Wav(int samples)
    { using var s = new MemoryStream(); using var w = new BinaryWriter(s); w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(samples * 2 + 36); w.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(16000); w.Write(32000); w.Write((short)2); w.Write((short)16); w.Write(Encoding.ASCII.GetBytes("data")); w.Write(samples * 2); for (var i = 0; i < samples; i++) w.Write((short)(1000 * Math.Sin(i * 0.1))); return s.ToArray(); }
    static async Task Throws<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    static void Check(bool value, string message) { if (!value) throw new InvalidOperationException("Voice assertion: " + message); }
}
sealed class VoiceModel : HttpMessageHandler
{
    internal int Calls, Failures; internal bool ValidRequest; internal string? Output; internal HttpStatusCode Status = HttpStatusCode.OK; internal Func<CancellationToken, Task>? Before;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls++; var form = (MultipartFormDataContent)request.Content!; var file = form.First(p => p.Headers.ContentDisposition!.Name!.Trim('"') == "file"); var bytes = await file.ReadAsByteArrayAsync(ct);
        ValidRequest = request.RequestUri!.AbsolutePath == "/v1/audio/transcriptions" && request.Headers.Authorization?.Parameter == "synthetic-private-key" && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) && file.Headers.ContentType!.MediaType == "audio/wav" && bytes.Length <= VoicePreparation.MaximumSamples * 2 + 44;
        if (Before is not null) await Before(ct);
        return new(Calls <= Failures ? HttpStatusCode.ServiceUnavailable : Status) { Content = new StringContent(Output ?? "{\"text\":\"The mayor said the bridge may open Tuesday.\",\"logprobs\":[{\"token\":\"may\",\"logprob\":-0.5}]}", Encoding.UTF8, "application/json") };
    }
}

sealed record TranscriptionStage(string ResultJson);
