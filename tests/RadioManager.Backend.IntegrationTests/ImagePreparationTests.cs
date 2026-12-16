using RadioManager.Backend;
using SkiaSharp;

static class ImagePreparationTests
{
    internal static byte[] Image(int width = 20, int height = 20, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
    {
        using var bitmap = new SKBitmap(width, height); bitmap.Erase(SKColors.White);
        using var image = SKImage.FromBitmap(bitmap); using var data = image.Encode(format, 90); return data.ToArray();
    }
}

sealed class PreparationAttachmentReads(ITopicService inner, Guid? allowedAttachment = null) : ITopicService
{
    internal int AllowedReads, UnexpectedReads;
    public Task<IntakeResult> CreateAsync(CreateTopic request, CancellationToken ct) => inner.CreateAsync(request, ct);
    public Task<Topic> CreateInboxStoryAsync(Guid id, string title, string body, string? presenter, CancellationToken ct) => inner.CreateInboxStoryAsync(id, title, body, presenter, ct);
    public Task<Topic?> GetAsync(Guid id, CancellationToken ct) => inner.GetAsync(id, ct);
    public Task<(Topic? Topic, SubmissionAddressing? Addressing)> GetForPreparationAsync(Guid id, CancellationToken ct) => inner.GetForPreparationAsync(id, ct);
    public Task<Topic> SaveAsync(Guid id, EditTopic edit, CancellationToken ct) => inner.SaveAsync(id, edit, ct);
    public Task<Topic> SetMarkerAsync(Guid id, long expectedRevision, TopicMarker? marker, CancellationToken ct) => inner.SetMarkerAsync(id, expectedRevision, marker, ct);
    public Task<Topic> SetNeedsDemoAsync(Guid id, long expectedRevision, bool value, CancellationToken ct) => inner.SetNeedsDemoAsync(id, expectedRevision, value, ct);
    public Task<Stream> OpenAttachmentAsync(Guid topicId, Guid attachmentId, CancellationToken ct)
    {
        if (attachmentId == allowedAttachment)
        {
            AllowedReads++;
            return inner.OpenAttachmentAsync(topicId, attachmentId, ct);
        }
        UnexpectedReads++;
        throw new InvalidOperationException("A display-only attachment must not be opened during preparation.");
    }
}
sealed class ImageModel : HttpMessageHandler
{
    internal int Calls;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        throw new InvalidOperationException("Pictures must not be sent to a model for preparation.");
    }
}
