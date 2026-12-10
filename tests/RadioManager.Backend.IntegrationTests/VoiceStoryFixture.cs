using System.Text.Json;
using RadioManager.Backend;
using RadioManager.Storage;

// A real retained recording, not transcript text passed off as a written submission.
// Only the speech and text provider responses are controlled.
sealed class VoiceStoryFixture(AzureWorkspace workspace, Topic original, ProcessingAttempt attempt, string transcript) : IDisposable
{
    private readonly VoiceModel speech = new() { Output = JsonSerializer.Serialize(new { text = transcript }) };
    internal Guid Id => original.Id;
    internal ProcessingAttempt Attempt => attempt;

    internal static async Task<VoiceStoryFixture> CreateAsync(AzureWorkspace workspace, string transcript, string? title, string source,
        string submittedUrl = "")
    {
        using var recording = new MemoryStream(VoicePreparationTests.Wav(1600));
        var topic = (await new CloudTopicService(workspace).CreateAsync(new(submittedUrl, title, "", source,
            Attachments: [new("interview.wav", "audio/wav", AttachmentKind.OriginalVoice, recording)]))).Topic;
        var attempt = await new CloudProcessingService(workspace).TryClaimAsync(topic.Id, TimeSpan.FromMinutes(1))
            ?? throw new InvalidOperationException("Could not claim the voice fixture.");
        return new(workspace, topic, attempt, transcript);
    }

    internal async Task<(TextPreparationOutcome Outcome, Topic Saved)> PrepareAsync(ControlledModel model, WebSourceService? web = null,
        INewsResearch? research = null, CancellationToken ct = default)
    {
        var topics = new CloudTopicService(workspace);
        using var text = new HttpClient(model, disposeHandler: false);
        using var voice = new HttpClient(speech, disposeHandler: false);
        using var service = new TextPreparationService(topics, new CloudProcessingService(workspace), new CloudSearchService(workspace),
            web ?? new WebSourceService(), PreparationTests.Model, modelTransport: text, voiceCapability: VoicePreparationTests.Options(),
            voiceTransport: voice, research: research);
        var outcome = await service.PrepareAsync(attempt, ct);
        var saved = await topics.GetAsync(original.Id) ?? throw new InvalidOperationException("The voice story disappeared.");
        if (speech.Calls != 1 || !speech.ValidRequest || saved.Id != original.Id || saved.OriginalContent != original.OriginalContent
            || !saved.Attachments.SequenceEqual(original.Attachments))
            throw new InvalidOperationException("Expected one normalized voice request and the unchanged original recording and submission.");
        return (outcome, saved);
    }

    public void Dispose() => speech.Dispose();
}
