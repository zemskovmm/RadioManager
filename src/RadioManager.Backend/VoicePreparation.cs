using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RadioManager.Backend;

public sealed class VoicePreparationOptions(Uri endpoint, string key, string model, string ffmpegPath)
{
    public Uri Endpoint { get; } = endpoint;
    public string Key { get; } = key;
    public string Model { get; } = model;
    public string FfmpegPath { get; } = ffmpegPath;
    public override string ToString() => "Private optional transcription capability";
}
internal sealed class VoiceInputException(ProcessingError error) : Exception { internal ProcessingError Error { get; } = error; }
internal sealed record VoiceProvenance(Guid AttachmentId, string Sha256, string MediaType, int Samples, string PcmSha256);
internal sealed record OpenedVoice(VoiceProvenance Original, byte[] Wav);
internal sealed record VoiceTranscript(VoiceProvenance Original, string Text, string ProviderMetadata);
internal sealed record RetainedTranscription(string ProviderModelIdentity, string Contract, string Generation, VoiceTranscript[] Transcripts);

internal sealed class VoicePreparation : IDisposable
{
    internal const string Contract = "fallible-transcription-v1";
    internal const int MaximumBytes = 8 * 1024 * 1024, MaximumSamples = 16000 * 120;
    internal string Identity { get; }
    private readonly VoicePreparationOptions settings;
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    internal VoicePreparation(VoicePreparationOptions settings, HttpClient? transport)
    {
        if (settings.Endpoint.AbsoluteUri.Length > 2048 || settings.Endpoint.Scheme != "https" || settings.Endpoint.UserInfo.Length != 0 || settings.Endpoint.Query.Length != 0 || settings.Endpoint.Fragment.Length != 0
            || string.IsNullOrWhiteSpace(settings.Key) || settings.Key.Length > 4096 || settings.Key.Contains('\r') || settings.Key.Contains('\n') || string.IsNullOrWhiteSpace(settings.Model) || settings.Model.Length > 256
            || !Path.IsPathFullyQualified(settings.FfmpegPath) || !File.Exists(settings.FfmpegPath)) throw new ArgumentException("Incomplete private transcription configuration.");
        this.settings = settings;
        Identity = TextPreparationService.Hash(settings.Endpoint.AbsoluteUri + "|" + settings.Model + "|" + settings.FfmpegPath + "|" + Contract);
        http = transport ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
        ownsHttp = transport is null;
    }
    internal static bool IsVoice(AttachmentInfo a) => a.Kind == AttachmentKind.OriginalVoice || a.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
    internal async Task<OpenedVoice[]> Open(ITopicService topics, Topic topic, CancellationToken ct)
    {
        return await Open(topic.Attachments, (id, token) => topics.OpenAttachmentAsync(topic.Id, id, token), ct);
    }
    internal async Task<OpenedVoice[]> Open(IReadOnlyList<AttachmentInfo> attachments, Func<Guid, CancellationToken, Task<Stream>> open, CancellationToken ct)
    {
        var selected = attachments.Where(IsVoice).OrderBy(a => a.Id).ToArray();
        if (selected.Length > 2 || selected.Sum(a => a.ByteLength) > MaximumBytes) throw new VoiceInputException(ProcessingError.InputTooLarge);
        var result = new List<OpenedVoice>();
        foreach (var item in selected)
        {
            if (item.ByteLength is <= 0 or > MaximumBytes) throw new VoiceInputException(ProcessingError.InputTooLarge);
            byte[] bytes;
            try
            {
                await using var file = await open(item.Id, ct);
                bytes = await ReadBounded(file, MaximumBytes, ct);
            }
            catch (Exception ex) when (ex is IOException or KeyNotFoundException or UnauthorizedAccessException) { throw new VoiceInputException(ProcessingError.VoiceMissing); }
            if (bytes.Length != item.ByteLength || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase)) throw new VoiceInputException(ProcessingError.VoiceInvalid);
            var (format, media) = Detect(bytes);
            var pcm = await Decode(bytes, format, ct);
            if (pcm.Length == 0 || pcm.Length % 2 != 0) throw new VoiceInputException(ProcessingError.VoiceInvalid);
            var samples = pcm.Length / 2;
            using var wav = new MemoryStream(); using var writer = new BinaryWriter(wav, Encoding.ASCII, true);
            writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(pcm.Length + 36); writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(pcm.Length); writer.Write(pcm);
            result.Add(new(new(item.Id, item.Sha256, media, samples, Convert.ToHexString(SHA256.HashData(pcm))), wav.ToArray()));
        }
        return result.ToArray();
    }
    private static (string, string) Detect(byte[] bytes)
    {
        var b = bytes.AsSpan();
        if (b.Length >= 12 && b[..4].SequenceEqual("RIFF"u8) && b.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            if ((long)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(4, 4)) + 8 != bytes.Length) throw new VoiceInputException(ProcessingError.VoiceInvalid);
            return ("wav", "audio/wav");
        }
        if (b.Length >= 36 && b[..4].SequenceEqual("OggS"u8) && b.IndexOf("OpusHead"u8) is >= 0 and < 512)
        {
            var offset = 0; var eos = false;
            var serial = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(14, 4));
            while (offset < b.Length)
            {
                if (b.Length - offset < 27 || !b.Slice(offset, 4).SequenceEqual("OggS"u8) || b[offset + 4] != 0) throw new VoiceInputException(ProcessingError.VoiceInvalid);
                if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(offset + 14, 4)) != serial) throw new VoiceInputException(ProcessingError.VoiceUnsupported);
                var count = b[offset + 26]; var size = 27 + count;
                if (b.Length - offset < size) throw new VoiceInputException(ProcessingError.VoiceInvalid);
                for (var i = 0; i < count; i++) size += b[offset + 27 + i];
                if (b.Length - offset < size) throw new VoiceInputException(ProcessingError.VoiceInvalid);
                eos = (b[offset + 5] & 4) != 0; offset += size;
                if (eos && offset != b.Length) throw new VoiceInputException(ProcessingError.VoiceInvalid);
            }
            if (!eos) throw new VoiceInputException(ProcessingError.VoiceInvalid);
            return ("ogg", "audio/ogg; codecs=opus");
        }
        if (b.Length >= 12 && b.Slice(4, 4).SequenceEqual("ftyp"u8)) return ("mov", "audio/mp4");
        if (b.Length >= 4 && (b[..3].SequenceEqual("ID3"u8) || b[0] == 255 && (b[1] & 0xe0) == 0xe0)) return ("mp3", "audio/mpeg");
        throw new VoiceInputException(ProcessingError.VoiceUnsupported);
    }
    private async Task<byte[]> Decode(byte[] bytes, string format, CancellationToken ct)
    {
        // MOV indexes can require backward seeks; use a private generated file only for this container.
        string? directory = null;
        try
        {
            string? input = null;
            if (format == "mov")
            {
                directory = Path.Combine(Path.GetTempPath(), "rm-voice-" + Guid.NewGuid().ToString("N"));
                if (!OperatingSystem.IsWindows()) Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                else Directory.CreateDirectory(directory);
                input = Path.Combine(directory, "original.bin");
                var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous };
                if (!OperatingSystem.IsWindows()) fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                await using (var file = new FileStream(input, fileOptions)) await file.WriteAsync(bytes, ct);
            }
            return await DecodeCore(bytes, format, input, ct);
        }
        finally { if (directory is not null) Directory.Delete(directory, true); }
    }
    private async Task<byte[]> DecodeCore(byte[] bytes, string format, string? input, CancellationToken ct)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct); bounded.CancelAfter(TimeSpan.FromSeconds(15));
        var start = new ProcessStartInfo(settings.FfmpegPath) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.Environment.Clear();
        // No source content or credentials enter arguments. MOV external tracks/absolute aliases are disabled.
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-xerror", "-err_detect", "explode", "-max_alloc", "16777216", "-threads", "1", "-protocol_whitelist", input is null ? "pipe" : "file,pipe", "-f", format }) start.ArgumentList.Add(arg);
        if (format == "mov") foreach (var arg in new[] { "-enable_drefs", "0", "-use_absolute_path", "0" }) start.ArgumentList.Add(arg);
        foreach (var arg in new[] { "-i", input ?? "pipe:0", "-map", "0:a", "-vn", "-sn", "-dn", "-ac", "1", "-ar", "16000", "-threads", "1", "-f", "s16le", "pipe:1" }) start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new VoiceInputException(ProcessingError.VoiceInvalid);
            using var kill = bounded.Token.Register(() => { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
            async Task Write() { try { if (input is null) await process.StandardInput.BaseStream.WriteAsync(bytes, bounded.Token); } finally { process.StandardInput.Close(); } }
            var write = Write();
            var stderr = ReadBounded(process.StandardError.BaseStream, 16384, bounded.Token);
            var output = ReadBounded(process.StandardOutput.BaseStream, MaximumSamples * 2, bounded.Token);
            _ = output.ContinueWith(_ => { try { process.Kill(true); } catch (InvalidOperationException) { } }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            _ = stderr.ContinueWith(_ => { try { process.Kill(true); } catch (InvalidOperationException) { } }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            try { await Task.WhenAll(write, stderr, output, process.WaitForExitAsync(bounded.Token)); }
            catch
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                try { await process.WaitForExitAsync(CancellationToken.None); } catch (InvalidOperationException) { }
                bounded.Token.ThrowIfCancellationRequested();
                if (output.Exception?.GetBaseException() is VoiceInputException || stderr.Exception?.GetBaseException() is VoiceInputException) throw new VoiceInputException(ProcessingError.VoiceDecodeLimit);
                throw;
            }
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || stderr.Result.Length != 0) throw new VoiceInputException(ProcessingError.VoiceInvalid);
            return output.Result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new VoiceInputException(ProcessingError.VoiceDecodeLimit); }
        catch (System.ComponentModel.Win32Exception) { throw new VoiceInputException(ProcessingError.TranscriptionUnavailable); }
        catch (IOException) { throw new VoiceInputException(ProcessingError.VoiceInvalid); }
    }
    internal async Task<VoiceTranscript> Transcribe(OpenedVoice voice, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Key);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(voice.Wav); file.Headers.ContentType = new("audio/wav");
        form.Add(file, "file", "original.wav"); form.Add(new StringContent(settings.Model), "model"); form.Add(new StringContent("json"), "response_format"); request.Content = form;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) throw new HttpRequestException("Transcription temporarily unavailable.");
        if (!response.IsSuccessStatusCode) throw new VoiceInputException(ProcessingError.TranscriptionRejected);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        byte[] body;
        try { body = await ReadBounded(stream, 65536, ct); } catch (VoiceInputException) { throw new InvalidPreparationException(); }
        try
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            ValidateJson(doc.RootElement);
            var text = doc.RootElement.GetProperty("text").GetString();
            // Keep bounded provider fields (including returned logprobs/uncertainty) as untrusted provenance, never diagnostic output.
            var result = new VoiceTranscript(voice.Original, text!, Encoding.UTF8.GetString(body)); Validate(result, voice.Original); return result;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { throw new InvalidPreparationException(); }
    }
    internal static void Validate(VoiceTranscript value, VoiceProvenance original)
    {
        if (value is null || value.Original != original || string.IsNullOrWhiteSpace(value.Text) || value.Text.Length > 16000 || value.Text.Contains('\0') || !value.Text.Any(char.IsLetterOrDigit)
            || value.ProviderMetadata is null || value.ProviderMetadata.Length > 65536) throw new InvalidPreparationException();
        try { using var json = JsonDocument.Parse(value.ProviderMetadata, new JsonDocumentOptions { MaxDepth = 16 }); ValidateJson(json.RootElement); if (json.RootElement.GetProperty("text").GetString() != value.Text) throw new InvalidPreparationException(); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { throw new InvalidPreparationException(); }
    }
    private static void ValidateJson(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject()) { if (!names.Add(property.Name)) throw new InvalidPreparationException(); ValidateJson(property.Value); }
        }
        else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) ValidateJson(item);
    }
    internal static async Task<byte[]> ReadBounded(Stream stream, int limit, CancellationToken ct)
    {
        using var result = new MemoryStream(); var buffer = new byte[8192]; int read;
        while ((read = await stream.ReadAsync(buffer, ct)) != 0) { if (result.Length + read > limit) throw new VoiceInputException(ProcessingError.VoiceDecodeLimit); result.Write(buffer, 0, read); }
        return result.ToArray();
    }
    public void Dispose() { if (ownsHttp) http.Dispose(); }
}
