using System.Security.Cryptography;
using System.Text.Json;

namespace RadioManager.Backend;

// Shared bounded decoder/provider boundary for private pre-Topic material. No editorial mutation.
public sealed record SubmissionOriginal(AttachmentInfo Info, byte[] Bytes);
public sealed class SubmissionMedia : IDisposable
{
    private readonly ImagePreparationAgent? image;
    private readonly VoicePreparation? voice;
    public string Identity { get; }
    public SubmissionMedia(ImagePreparationOptions? images = null, VoicePreparationOptions? speech = null, HttpClient? imageTransport = null, HttpClient? speechTransport = null)
    {
        image = images is null ? null : new(images, imageTransport);
        voice = speech is null ? null : new(speech, speechTransport);
        Identity = TextPreparationService.Hash("telegram-media-v1|" + image?.Identity + "|" + voice?.Identity + "|" + images?.Model.Key + "|" + speech?.Key);
    }
    public async Task<string> Interpret(SubmissionOriginal original, CancellationToken ct)
    {
        var info = original.Info;
        if (info.ByteLength != original.Bytes.Length || original.Bytes.Length > VoicePreparation.MaximumBytes ||
            !Convert.ToHexString(SHA256.HashData(original.Bytes)).Equals(info.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidPreparationException();
        Task<Stream> Open(Guid id, CancellationToken token) { token.ThrowIfCancellationRequested(); if (id != info.Id) throw new InvalidPreparationException(); return Task.FromResult<Stream>(new MemoryStream(original.Bytes, false)); }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(45));
        if (info.Kind == AttachmentKind.OriginalImage && image is not null)
        {
            var opened = await OriginalImages.Open([info], Open, deadline.Token);
            var raw = await image.Run("Private independent Telegram submission. Interpret only the supplied original pixels.", opened, deadline.Token).WaitAsync(deadline.Token);
            var result = PreparationAgents.Parse<ImageInterpretation>(raw); ImagePreparationAgent.Validate(result, opened);
            return JsonSerializer.Serialize(new RetainedImageInterpretation(image.Identity, ImagePreparationAgent.Contract,
                opened.Select(i => new ImageProvenance(i.AttachmentId.ToString(), i.Sha256, i.MediaType, i.Width, i.Height)).ToArray(), result));
        }
        if (info.Kind == AttachmentKind.OriginalVoice && voice is not null)
        {
            var opened = await voice.Open([info], Open, deadline.Token);
            var result = await voice.Transcribe(opened.Single(), deadline.Token).WaitAsync(deadline.Token);
            VoicePreparation.Validate(result, opened.Single().Original);
            return JsonSerializer.Serialize(new RetainedTranscription(voice.Identity, VoicePreparation.Contract, Guid.NewGuid().ToString(), [result]));
        }
        throw new InvalidPreparationException();
    }
    public void ValidateRetained(SubmissionOriginal[] originals, string retained)
    {
        var values = JsonSerializer.Deserialize<string[]>(retained) ?? throw new InvalidPreparationException();
        if (values.Length != originals.Length) throw new InvalidPreparationException();
        for (var i = 0; i < originals.Length; i++)
        {
            var original = originals[i];
            if (original.Info.Kind == AttachmentKind.OriginalImage && image is not null)
            {
                var value = PreparationAgents.Parse<RetainedImageInterpretation>(values[i]);
                if (value.ProviderModelIdentity != image.Identity || value.Contract != ImagePreparationAgent.Contract || value.Originals.Length != 1 ||
                    value.Originals[0].AttachmentId != original.Info.Id.ToString() || value.Originals[0].Sha256 != original.Info.Sha256) throw new InvalidPreparationException();
                var p = value.Originals[0];
                ImagePreparationAgent.Validate(value.Interpretation, [new(original.Info.Id, p.Sha256, p.MediaType, p.Width, p.Height, original.Bytes)]);
            }
            else if (original.Info.Kind == AttachmentKind.OriginalVoice && voice is not null)
            {
                var value = PreparationAgents.Parse<RetainedTranscription>(values[i]);
                if (value.ProviderModelIdentity != voice.Identity || value.Contract != VoicePreparation.Contract || value.Transcripts.Length != 1 || !Guid.TryParse(value.Generation, out _)) throw new InvalidPreparationException();
                var p = value.Transcripts[0].Original;
                if (p.AttachmentId != original.Info.Id || p.Sha256 != original.Info.Sha256 || p.Samples is < 1 or > VoicePreparation.MaximumSamples || p.PcmSha256.Length != 64) throw new InvalidPreparationException();
                VoicePreparation.Validate(value.Transcripts[0], p);
            }
            else throw new InvalidPreparationException();
        }
    }
    public static HttpClient CreateBoundedModelTransport() => new(new BoundedImageTransport()) { Timeout = Timeout.InfiniteTimeSpan };
    public void Dispose() { image?.Dispose(); voice?.Dispose(); }
}
