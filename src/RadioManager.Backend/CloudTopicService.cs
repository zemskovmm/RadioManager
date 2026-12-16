using System.Security.Cryptography;
using System.Text;
using RadioManager.Storage;

namespace RadioManager.Backend;

public sealed class CloudTopicService(AzureWorkspace workspace) : ITopicService
{
    public Task<IntakeResult> CreateAsync(CreateTopic request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request.OriginalContent);
        ArgumentNullException.ThrowIfNull(request.FinalContent);
        ArgumentNullException.ThrowIfNull(request.Source);
        var sourceId = string.IsNullOrEmpty(request.SourceUniqueId) ? null : request.SourceUniqueId;
        if (sourceId?.Length > 512) throw new ArgumentException("Delivery identifier exceeds 512 characters.");
        var inputs = request.Attachments?.ToArray() ?? [];
        foreach (var input in inputs)
        {
            ArgumentNullException.ThrowIfNull(input.FileName); ArgumentNullException.ThrowIfNull(input.MediaType);
            if (input.MediaType.Length > 255 || !Enum.IsDefined(input.Kind) || !input.Content.CanRead)
                throw new ArgumentException("Invalid attachment metadata or unreadable stream.");
        }
        return workspace.MutateAsync(async (tx, ct) =>
        {
            // Deduplication runs under the same cross-process commit gate as publication,
            // before any caller-owned stream is read. The callback is never replayed.
            var sourceKey = sourceId is null ? null : "source:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId)));
            if (sourceKey is not null && await tx.GetAsync<CloudSourceRecord>(sourceKey, ct) is { } delivery)
            {
                if (!string.Equals(delivery.SourceUniqueId, sourceId, StringComparison.Ordinal)) throw new InvalidDataException("Delivery identifier hash collision.");
                return new IntakeResult(await CloudRecords.TopicAsync(tx, delivery.TopicId, ct) ?? throw new InvalidDataException("Duplicate Topic disappeared."), false);
            }
            var id = Guid.NewGuid();
            var files = new List<AttachmentInfo>(inputs.Length);
            foreach (var input in inputs)
            {
                var attachmentId = Guid.NewGuid();
                var stored = await workspace.UploadAttachmentAsync(attachmentId, input.Content, ct);
                files.Add(new(attachmentId, input.FileName, input.MediaType, input.Kind, stored.ByteLength, stored.Sha256));
            }
            var topic = new Topic(id, request.OriginalContent, request.Title, request.FinalContent, request.Source, sourceId, 1,
                new(SystemFolder.RawInput, null, null), files.OrderBy(x => x.Id.ToString("D"), StringComparer.Ordinal).ToArray()) { NewsDateUtc = tx.UtcNow };
            CloudRecords.SetTopic(tx, topic);

            if (sourceKey is not null) tx.Set(sourceKey, new CloudSourceRecord(sourceId!, id));
            if (topic.FinalContent.Length == 0) CloudRecords.Signal(tx, "prepare", id.ToString("D"));
            // Never remove uploaded immutable bytes after a failed/uncertain commit.
            return new IntakeResult(topic, true);
        }, cancellationToken);
    }

    public Task<Topic> CreateInboxStoryAsync(Guid id, string title, string body, string? presenter, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty) throw new ArgumentException("A story identity is required.", nameof(id));
        EditorialTitle.Validate(title, SystemFolder.Inbox, isCurrentEpisode: false);
        ArgumentNullException.ThrowIfNull(body);
        var source = string.IsNullOrWhiteSpace(presenter) || presenter.Contains('@') ? "Web console" : $"{presenter} · Web console";
        return workspace.MutateAsync(async (tx, ct) =>
        {
            // The editor keeps this identity across retries. Never replace a committed story.
            if (await CloudRecords.TopicAsync(tx, id, ct) is not null) throw new EditorialConflictException();
            var topic = new Topic(id, body, title, body, source, null, 1, new(SystemFolder.Inbox, null, null), [])
                { NewsDateUtc = tx.UtcNow };
            CloudRecords.SetTopic(tx, topic);
            return topic;
        }, cancellationToken);
    }

    public async Task<Topic?> GetAsync(Guid id, CancellationToken cancellationToken = default)
        => await CloudRecords.TopicAsync(await workspace.ReadAsync(cancellationToken), id, cancellationToken);

    public async Task<(Topic? Topic, SubmissionAddressing? Addressing)> GetForPreparationAsync(Guid topicId, CancellationToken ct = default)
    {
        var snapshot = await workspace.ReadAsync(ct);
        var topic = await CloudRecords.TopicAsync(snapshot, topicId, ct);
        if (topic is null) return (null, null);
        return await PreparationSourceAsync(snapshot, topic, ct);
    }

    internal static async Task<(Topic Topic, SubmissionAddressing? Addressing)> PreparationSourceAsync(WorkspaceSnapshot snapshot, Topic topic, CancellationToken ct)
    {
        if (await snapshot.GetAsync<CloudPictureInput>(CloudPictureInput.Key(topic.Id), ct) is { } input)
        {
            if (input.TopicId != topic.Id || !input.IsValid || !topic.Attachments.Any(PreparationInput.IsPicture))
                throw new InvalidDataException("Invalid committed picture input.");
            // Presenter text has neither Telegram addressing nor an app-added picture filename trailer.
            return (topic with { OriginalContent = input.Text, Attachments = topic.Attachments.Where(a => !PreparationInput.IsPicture(a)).ToArray() }, null);
        }
        var addressing = topic.SourceUniqueId?.StartsWith("telegram:", StringComparison.Ordinal) == true
            ? await snapshot.GetAsync<SubmissionAddressing>(SubmissionAddressing.Key(topic.Id), ct) : null;
        return (topic, addressing);
    }

    public Task<Topic> SaveAsync(Guid id, EditTopic edit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edit.OriginalContent); ArgumentNullException.ThrowIfNull(edit.FinalContent);
        return workspace.MutateAsync(async (tx, ct) =>
        {
            var topic = await CloudRecords.TopicAsync(tx, id, ct) ?? throw new KeyNotFoundException("Topic not found.");
            if (topic.Location.Folder == SystemFolder.AiProcessing) throw new EditingProhibitedException();
            if (topic.Revision != edit.ExpectedRevision) throw new EditorialConflictException();
            var isCurrent = topic.Location.EpisodeId is Guid episodeId && (await CloudRecords.CurrentAsync(tx, ct)).EpisodeId == episodeId;
            EditorialTitle.Validate(edit.Title, topic.Location.Folder, isCurrent);
            var saved = topic with { OriginalContent = edit.OriginalContent, Title = edit.Title, FinalContent = edit.FinalContent, Revision = checked(topic.Revision + 1) };
            CloudRecords.SetTopic(tx, saved);

            // Saving is editorial only: no work signal, location change or duplicate reassessment.
            return saved;
        }, cancellationToken);
    }

    public Task<Topic> SetMarkerAsync(Guid id, long expectedRevision, TopicMarker? marker, CancellationToken ct = default)
    {
        if (marker.HasValue && !Enum.IsDefined(marker.Value)) throw new ArgumentOutOfRangeException(nameof(marker));
        return workspace.MutateAsync(async (tx, token) =>
        {
            var topic = await CloudRecords.TopicAsync(tx, id, token) ?? throw new KeyNotFoundException("Topic not found.");
            if (topic.Revision != expectedRevision) throw new EditorialConflictException();
            if (topic.Marker == marker) return topic;
            // A tint must not invalidate an active title hold, duplicate decision or Telegram action.
            var key = CloudTopicMarker.Key(id);
            if (marker is TopicMarker color) tx.Set(key, new CloudTopicMarker(id, color));
            else tx.Delete(key);
            return topic with { Marker = marker };
        }, ct);
    }

    public Task<Topic> SetNeedsDemoAsync(Guid id, long expectedRevision, bool value, CancellationToken ct = default)
        => workspace.MutateAsync(async (tx, token) =>
        {
            var topic = await CloudRecords.TopicAsync(tx, id, token) ?? throw new KeyNotFoundException("Topic not found.");
            if (topic.Revision != expectedRevision) throw new EditorialConflictException();
            if (value == topic.NeedsDemo) return topic;
            var key = CloudDemoFlag.Key(id);
            if (value) tx.Set(key, new CloudDemoFlag(id)); else tx.Delete(key);
            return topic with { NeedsDemo = value };
        }, ct);

    public async Task<Stream> OpenAttachmentAsync(Guid topicId, Guid attachmentId, CancellationToken cancellationToken = default)
    {
        var topic = await GetAsync(topicId, cancellationToken);
        if (topic is null || !topic.Attachments.Any(x => x.Id == attachmentId)) throw new KeyNotFoundException("Attachment not found for Topic.");
        return await workspace.OpenAttachmentAsync(attachmentId, cancellationToken);
    }
}
