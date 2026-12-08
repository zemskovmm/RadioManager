using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySqlConnector;
using RadioManager.Backend;

static class VoicePreparationTests
{
    internal static async Task Run(string cs, string root, Action<string> pass)
    {
        var ffmpeg = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_FFMPEG") ?? "/opt/homebrew/bin/ffmpeg";
        var topics = new TopicService(cs, new ManagedAttachmentStore(root)); var processing = new ProcessingService(cs);
        await using var sql = new MySqlConnection(cs); await sql.OpenAsync();
        var wav = Wav(16000); var ogg = await Encode("ogg", "libopus"); var mp3 = await Encode("mp3", "libmp3lame"); var mp4 = await Encode("mp4", "aac", ["-movflags", "frag_keyframe+empty_moov"]);
        var regularMp4 = await RegularMp4();
        foreach (var bytes in new[] { wav, ogg, mp3, mp4, regularMp4 })
        foreach (var caption in new[] { "", "The mayor said the bridge may open Tuesday." })
        {
            var topic = await New(caption, bytes);
            using var vh = new VoiceModel(); using var voiceHttp = new HttpClient(vh); using var th = new ControlledModel(); using var text = new HttpClient(th); using var service = Service(text, voiceHttp);
            var result = await service.PrepareAsync(await Claim(topic));
            Check(result.PublishedTopic is { Title: "Human title", Location.Folder: SystemFolder.Inbox }, "publication " + result.Error);
            Check(result.PublishedTopic!.OriginalContent == caption && result.PublishedTopic.Attachments.SequenceEqual(topic.Attachments), "original metadata");
            await using var original = await topics.OpenAttachmentAsync(topic.Id, topic.Attachments[0].Id); using var copy = new MemoryStream(); await original.CopyToAsync(copy);
            Check(copy.ToArray().SequenceEqual(bytes) && vh.Calls == 1 && vh.ValidRequest && result.PublishedTopic.FinalContent.Contains("may open Tuesday"), "original bytes/uncertainty/request");
            Check(th.ExtractionInput.Contains("FallibleTranscriptionEvidence") && th.ExtractionInput.Contains("voice:") && th.ExtractionInput.Contains("logprobs") && th.Calls["Fidelity"] == 1, "provenance and fidelity");
            var retained = await Scalar("SELECT ResultJson FROM PreparationStages WHERE TopicId=@id AND Stage='Transcription'", topic.Id);
            Check(retained!.Contains(topic.Attachments[0].Sha256) && retained.Contains("Samples") && retained.Contains("fallible-transcription-v1"), "retained provenance");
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
        const string transcript = "The mayor said the bridge may open Tuesday.";
        var mixedPicture = ImagePreparationTests.Image();
        foreach (var caption in new[] { "", transcript })
        {
            // Even a declared audio MIME type on an explicitly tagged picture is not a second voice recording.
            var mixed = await New(caption, wav, mixedPicture, caption.Length == 0 ? "image/png" : "audio/ogg");
            var voice = mixed.Attachments.Single(a => a.Kind == AttachmentKind.OriginalVoice);
            var picture = mixed.Attachments.Single(a => a.Kind == AttachmentKind.OriginalImage);
            var reads = new PreparationAttachmentReads(topics, voice.Id);
            using var vh = new VoiceModel(); using var v = new HttpClient(vh);
            using var ih = new ImageModel(); using var image = new HttpClient(ih);
            using var th = new ControlledModel(); using var text = new HttpClient(th);
            using var service = new TextPreparationService(reads, processing, new TextSearchService(cs), new WebSourceService(), PreparationTests.Model, modelTransport: text,
                imageCapability: new(PreparationTests.Model), imageTransport: image, voiceCapability: Options(), voiceTransport: v);
            var attempt = await Claim(mixed);
            var result = await service.PrepareAsync(attempt);
            var saved = (await topics.GetAsync(mixed.Id))!;
            Check(result.Error is null && result.PublishedTopic?.Id == mixed.Id && saved.Location.Folder == SystemFolder.Inbox
                && saved.Title == "Human title" && saved.OriginalContent == caption && saved.FinalContent.Contains(transcript)
                && saved.Attachments.SequenceEqual(mixed.Attachments), "mixed voice and picture prepares the transcript and preserves originals: " + result.Error);
            Check(vh.Calls == 1 && vh.ValidRequest && reads.AllowedReads == 1 && reads.UnexpectedReads == 0 && ih.Calls == 0,
                "the voice original alone is opened and transcribed; the image provider is unused");
            Check(th.ExtractionInput.Contains(transcript) && th.ExtractionInput.Contains("voice:" + voice.Id)
                && th.ExtractionInput.Contains("FallibleTranscriptionEvidence") && !th.ExtractionInput.Contains("image:")
                && !th.ExtractionInput.Contains("FallibleImageEvidence") && th.Calls["Fidelity"] == 1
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
            using var service = new TextPreparationService(topics, processing, new TextSearchService(cs), new WebSourceService(), PreparationTests.Model, modelTransport: text);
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
        var corrupt = await New(); await System.IO.File.WriteAllBytesAsync(Path.Combine(root, corrupt.Attachments[0].Id.ToString("N") + ".blob"), Wav(16001)); await Invalid(corrupt, ProcessingError.VoiceInvalid);
        var missing = await New(); System.IO.File.Delete(Path.Combine(root, missing.Attachments[0].Id.ToString("N") + ".blob")); await Invalid(missing, ProcessingError.VoiceMissing);
        var owner = await New(); await Throws<KeyNotFoundException>(() => topics.OpenAttachmentAsync(missing.Id, owner.Attachments[0].Id));
        var tooMany = (await topics.CreateAsync(new("", "Human title", "", "sender", Attachments: Enumerable.Range(0, 3).Select(_ => new IncomingAttachment("x", "x", AttachmentKind.OriginalVoice, new MemoryStream(wav))).ToArray()))).Topic; await Invalid(tooMany, ProcessingError.InputTooLarge);
        pass("ownership/hash/byte-count/missing/unsupported/corrupt/count/encoded-byte/decoded-duration limits prevent provider submission");
        foreach (var output in new[] { "{}", "{\"text\":\"\"}", "{\"text\":\"hi\",\"text\":\"bye\"}", "{\"text\":42}", "broken", JsonSerializer.Serialize(new { text = new string('x', 16001) }), new string('x', 65537) })
        {
            var topic = await New(); using var vh = new VoiceModel { Output = output }; using var v = new HttpClient(vh); using var th = new ControlledModel(); using var text = new HttpClient(th); using var service = Service(text, v);
            Check((await service.PrepareAsync(await Claim(topic))).Error == ProcessingError.InvalidResult && th.Calls.Count == 0, "invalid transcription");
        }
        foreach (var status in new[] { HttpStatusCode.Redirect, HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized })
        { var topic = await New(); using var vh = new VoiceModel { Status = status }; using var v = new HttpClient(vh); using var th = new ControlledModel(); using var text = new HttpClient(th); using var service = Service(text, v); Check((await service.PrepareAsync(await Claim(topic))).Error == ProcessingError.TranscriptionRejected && vh.Calls == 1, "closed provider rejection"); }
        var retry = await New();
        using (var vh = new VoiceModel { Failures = 1 }) using (var v = new HttpClient(vh)) using (var th = new ControlledModel()) using (var text = new HttpClient(th)) using (var service = Service(text, v))
        { Check((await service.PrepareAsync(await Claim(retry))).Error == ProcessingError.ModelUnavailable, "transient"); Check((await service.PrepareAsync(await Claim(retry))).PublishedTopic is not null && vh.Calls == 2, "retry recovery"); }
        var timeout = await New(); using (var vh = new VoiceModel { Before = ct => Task.Delay(Timeout.Infinite, ct) }) using (var v = new HttpClient(vh)) using (var th = new ControlledModel()) using (var text = new HttpClient(th)) using (var service = Service(text, v, new() { ModelTimeout = TimeSpan.FromMilliseconds(30), MaximumModelAttempts = 2 }))
            Check((await service.PrepareAsync(await Claim(timeout))).Error == ProcessingError.ModelUnavailable && vh.Calls == 2, "deadline");
        pass("malformed/empty/excessive transcripts and redirect/permanent rejection fail closed; transient retries and provider deadlines bounded");
        foreach (var change in new[] { "reuse", "model", "contract", "derived", "media", "rerun", "poison" })
        {
            var topic = await New(); using var vh = new VoiceModel(); using var v = new HttpClient(vh);
            var retainedAttempt = await Claim(topic);
            using (var cancel = new CancellationTokenSource())
            using (var th = new ControlledModel { BeforeResponse = (step, _, ct) => {
                if (step != "Editorial") return Task.CompletedTask;
                cancel.Cancel(); return Task.Delay(Timeout.Infinite, ct);
            } }) using (var text = new HttpClient(th)) using (var service = Service(text, v))
            {
                await Throws<OperationCanceledException>(() => service.PrepareAsync(retainedAttempt, cancel.Token));
            }
            if (change == "contract") await Exec("UPDATE PreparationStages SET DependencyHash=REPEAT('0',64) WHERE TopicId=@id AND Stage='Transcription'", topic.Id);
            if (change == "derived" || change == "poison")
            {
                var saved = await Scalar("SELECT ResultJson FROM PreparationStages WHERE TopicId=@id AND Stage='Transcription'", topic.Id);
                await Exec("UPDATE PreparationStages SET ResultJson=@json WHERE TopicId=@id AND Stage='Transcription'", topic.Id,
                    change == "derived" ? saved!.Replace("Tuesday", "Wednesday") : saved!.Replace("fallible-transcription-v1", "unknown"));
            }
            if (change == "media")
            { var bytes = Wav(8000); await System.IO.File.WriteAllBytesAsync(Path.Combine(root, topic.Attachments[0].Id.ToString("N") + ".blob"), bytes); await using var cmd = new MySqlCommand("UPDATE TopicAttachments SET ByteLength=@length,Sha256=@hash WHERE Id=@id", sql); cmd.Parameters.AddWithValue("length", bytes.Length); cmd.Parameters.AddWithValue("hash", Convert.ToHexString(SHA256.HashData(bytes))); cmd.Parameters.AddWithValue("id", topic.Attachments[0].Id.ToString()); await cmd.ExecuteNonQueryAsync(); }
            using var fresh = new ControlledModel(); using var http = new HttpClient(fresh); using var recovered = Service(http, v, model: change == "model" ? "different-model" : "synthetic-model");
            var result = await recovered.PrepareAsync(retainedAttempt, new PreparationRunOptions { RerunSteps = change == "rerun" ? [PreparationStep.Transcription] : [] });
            if (change == "poison") Check(result.Error == ProcessingError.InvalidResult && fresh.Calls.Count == 0, "poisoned provenance");
            else Check(result.PublishedTopic is not null && fresh.Calls.ContainsKey("Extraction") == (change != "reuse") && vh.Calls == (change is "reuse" or "derived" ? 1 : 2), "reuse/invalidation " + change);
        }
        pass("fresh-service retained transcript reuse, provider/model/contract/media/material changes and explicit transcription rerun invalidate dependent extraction; cached provenance revalidated");
        foreach (var mode in new[] { "cancel", "stop", "move", "reenter" })
        {
            var topic = await New(); var attempt = await Claim(topic); var entered = new TaskCompletionSource(); var release = new TaskCompletionSource(); using var cancel = new CancellationTokenSource();
            using var vh = new VoiceModel { Before = async _ => { entered.SetResult(); await release.Task; } }; using var v = new HttpClient(vh); using var th = new ControlledModel(); using var text = new HttpClient(th); using var service = Service(text, v);
            var run = service.PrepareAsync(attempt, cancel.Token); await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); ProcessingAttempt? replacement = null;
            if (mode == "cancel") cancel.Cancel(); else if (mode == "move") await new CompositionService(cs).MoveToFolderAsync(topic.Id, (await topics.GetAsync(topic.Id))!.Revision, SystemFolder.Inbox);
            else { await processing.StopAsync(topic.Id, (await topics.GetAsync(topic.Id))!.Revision); if (mode == "reenter") replacement = await Claim(topic); }
            release.SetResult(); if (mode == "cancel") await Throws<OperationCanceledException>(() => run); else await Throws<ProcessingOwnershipException>(() => run);
            Check(await Scalar("SELECT COUNT(*) FROM PreparationStages WHERE TopicId=@id", topic.Id) == "0" && (await topics.GetAsync(topic.Id))!.FinalContent == "", "stale result " + mode);
            if (replacement is not null) { vh.Before = null; Check((await service.PrepareAsync(replacement)).PublishedTopic is not null, "replacement isolated"); }
        }
        pass("cancellation/stop/move/re-entry noncooperative transcription responses cannot persist stages or publish stale output");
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
        // A controlled executable stalls with a child process while actual retained audio is on stdin.
        // This exercises decoding ownership cancellation and tree cleanup without live recognition.
        foreach (var mode in new[] { "cancel", "stop", "move", "reenter", "deadline" })
        {
            var marker = Path.Combine(root, Guid.NewGuid().ToString("N") + ".pid"); var script = marker + ".sh";
            await System.IO.File.WriteAllTextAsync(script, "#!/bin/sh\nfor arg in \"$@\"; do echo \"$arg\"; done > '" + marker + ".args'\n/bin/sleep 60 &\necho $! > '" + marker + "'\nwait\n");
            if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Controlled decoder fixture requires Unix.");
            System.IO.File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var topic = await New(bytes: regularMp4); using var cancel = new CancellationTokenSource(); using var vh = new VoiceModel(); using var v = new HttpClient(vh); using var th = new ControlledModel(); using var text = new HttpClient(th);
            using var service = new TextPreparationService(topics, processing, new TextSearchService(cs), new WebSourceService(), PreparationTests.Model,
                new() { Lease = TimeSpan.FromSeconds(1) }, text, voiceCapability: new(new("https://controlled.invalid/v1/audio/transcriptions"), "key", "model", script), voiceTransport: v);
            var run = service.PrepareAsync(await Claim(topic), cancel.Token);
            for (var n = 0; !System.IO.File.Exists(marker) && n < 100; n++) await Task.Delay(20);
            Check(System.IO.File.Exists(marker), "decoder entered"); var pid = int.Parse(await System.IO.File.ReadAllTextAsync(marker));
            ProcessingAttempt? replacement = null;
            if (mode == "cancel") cancel.Cancel();
            else if (mode == "move") await new CompositionService(cs).MoveToFolderAsync(topic.Id, (await topics.GetAsync(topic.Id))!.Revision, SystemFolder.Inbox);
            else if (mode != "deadline") { await processing.StopAsync(topic.Id, (await topics.GetAsync(topic.Id))!.Revision); if (mode == "reenter") replacement = await Claim(topic); }
            if (mode == "deadline") Check((await run.WaitAsync(TimeSpan.FromSeconds(20))).Error == ProcessingError.VoiceDecodeLimit, "decoder deadline intervention");
            else if (mode == "cancel") await Throws<OperationCanceledException>(() => run); else await Throws<ProcessingOwnershipException>(() => run);
            Check(vh.Calls == 0 && await Scalar("SELECT COUNT(*) FROM PreparationStages WHERE TopicId=@id", topic.Id) == "0", "decode cannot persist stale output");
            for (var n = 0; n < 100; n++)
            {
                try { using var child = Process.GetProcessById(pid); if (child.HasExited) break; if (n == 99) Check(false, "decoder child terminated"); }
                catch (ArgumentException) { break; }
                await Task.Delay(20);
            }
            if (replacement is not null) { using var real = Service(text, v); Check((await real.PrepareAsync(replacement)).PublishedTopic is not null, "decode replacement isolated"); }
            var arguments = await System.IO.File.ReadAllLinesAsync(marker + ".args");
            var privateInput = arguments.Single(a => a.EndsWith("/original.bin", StringComparison.Ordinal));
            Check(!Directory.Exists(Path.GetDirectoryName(privateInput)), "private MOV temporary material removed");
            System.IO.File.Delete(script); System.IO.File.Delete(marker); System.IO.File.Delete(marker + ".args");
        }
        pass("decoder deadline/cancellation/stop/move/re-entry kills subprocess tree before provider/persistence and preserves replacement attempt");
        VoicePreparationOptions Options(string model = "synthetic-model") => new(new("https://controlled.invalid/v1/audio/transcriptions"), "synthetic-private-key", model, ffmpeg);
        TextPreparationService Service(HttpClient text, HttpClient voice, TextPreparationOptions? policy = null, string model = "synthetic-model") => new(topics, processing, new TextSearchService(cs), new WebSourceService(), PreparationTests.Model,
            policy ?? new() { MaximumModelAttempts = 1, RetryDelay = TimeSpan.Zero }, text, voiceCapability: Options(model), voiceTransport: voice);
        async Task<Topic> New(string caption = "", byte[]? bytes = null, byte[]? image = null, string imageMediaType = "image/png")
        { var attachments = new List<IncomingAttachment> { new("untrusted.exe", "application/octet-stream", AttachmentKind.OriginalVoice, new MemoryStream(bytes ?? wav)) }; if (image is not null) attachments.Add(new("bridge.png", imageMediaType, AttachmentKind.OriginalImage, new MemoryStream(image))); return (await topics.CreateAsync(new(caption, "Human title", "", "sender", Attachments: attachments))).Topic; }
        async Task<ProcessingAttempt> Claim(Topic t) => await processing.TryClaimAsync(t.Id, TimeSpan.FromSeconds(30)) ?? throw new InvalidOperationException("claim");
        async Task Invalid(Topic t, ProcessingError expected) { using var vh = new VoiceModel(); using var v = new HttpClient(vh); using var th = new ControlledModel(); using var text = new HttpClient(th); using var service = Service(text, v); var result = await service.PrepareAsync(await Claim(t)); Check(result.Error == expected && result.InterventionRequired && vh.Calls == 0, "input " + expected + " actual " + result.Error); }
        async Task<string?> Scalar(string query, Guid id) { await using var cmd = new MySqlCommand(query, sql); cmd.Parameters.AddWithValue("id", id.ToString()); return (await cmd.ExecuteScalarAsync())?.ToString(); }
        async Task Exec(string query, Guid id, string? json = null) { await using var cmd = new MySqlCommand(query, sql); cmd.Parameters.AddWithValue("id", id.ToString()); cmd.Parameters.AddWithValue("json", json); await cmd.ExecuteNonQueryAsync(); }
        async Task<byte[]> RegularMp4()
        {
            var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".m4a");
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
