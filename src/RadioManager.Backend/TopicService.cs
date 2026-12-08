using System.Data;
using System.Text.Json;
using MySqlConnector;

namespace RadioManager.Backend;

public sealed class TopicService(string connectionString, ManagedAttachmentStore attachments) : ITopicService
{
    internal static readonly string[] FolderNames = ["Raw Input", "AI Processing", "Inbox", "Review", "Duplicates", "Parsing Errors"];

    public sealed record TelegramOrigin(long BotId, long ChatId, long MessageId, long SenderId, string InternalUser)
    {
        public string SourceUniqueId => FormattableString.Invariant($"telegram:{ChatId}:{MessageId}");
        public SubmissionAddressing? Addressing { get; init; }
    }
    public sealed class TelegramOriginConflictException() : UnauthorizedAccessException("Conflicting or unbound Telegram source.");

    public Task<IntakeResult> CreateAsync(CreateTopic request, CancellationToken cancellationToken = default)
        => Create(request, null, false, cancellationToken);

    public Task<IntakeResult> CreateAsync(CreateTopic request, TelegramOrigin origin, bool recordAcceptance, CancellationToken cancellationToken = default)
    {
        if (origin.BotId <= 0 || origin.ChatId == 0 || origin.MessageId <= 0 || origin.SenderId <= 0 ||
            string.IsNullOrWhiteSpace(origin.InternalUser) || origin.InternalUser.Length > 128 || request.SourceUniqueId != origin.SourceUniqueId)
            throw new ArgumentException("Invalid Telegram origin.");
        return Create(request, origin, recordAcceptance, cancellationToken);
    }

    // An authenticated replay can recover an already committed Topic before fetching its media again.
    public async Task<Guid?> FindTelegramSubmissionAsync(TelegramOrigin origin, CancellationToken ct = default)
    {
        await using var connection = await Connect(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await using var lookup = Command(connection, tx, "SELECT Id FROM Topics WHERE SourceUniqueId=@sourceId", ("sourceId", origin.SourceUniqueId));
        var value = await lookup.ExecuteScalarAsync(ct);
        var hasOrigin = await CheckTelegramOrigin(connection, tx, origin, ct);
        if (value is not null && !hasOrigin) throw new TelegramOriginConflictException();
        return value switch { null => null, Guid id => id, _ => Guid.Parse((string)value) };
    }

    private async Task<IntakeResult> Create(CreateTopic request, TelegramOrigin? origin, bool recordAcceptance, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request.OriginalContent);
        ArgumentNullException.ThrowIfNull(request.FinalContent);
        ArgumentNullException.ThrowIfNull(request.Source);
        var sourceId = string.IsNullOrEmpty(request.SourceUniqueId) ? null : request.SourceUniqueId;
        if (sourceId?.Length > 512) throw new ArgumentException("Delivery identifier exceeds 512 characters.");
        foreach (var input in request.Attachments ?? [])
        {
            ArgumentNullException.ThrowIfNull(input.FileName); ArgumentNullException.ThrowIfNull(input.MediaType);
            if (input.MediaType.Length > 255 || !Enum.IsDefined(input.Kind) || !input.Content.CanRead)
                throw new ArgumentException("Invalid attachment metadata or unreadable stream.");
        }
        await using var connection = await Connect(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var id = Guid.NewGuid();
        try
        {
            await using var insert = Command(connection, transaction,
                "INSERT INTO Topics (Id,OriginalContent,Title,FinalContent,Source,SourceUniqueId) VALUES (@id,@original,@title,@final,@source,@sourceId)",
                ("id", id.ToString()), ("original", request.OriginalContent), ("title", request.Title), ("final", request.FinalContent), ("source", request.Source), ("sourceId", sourceId));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (MySqlException ex) when (ex.Number == 1062 && sourceId is not null)
        {
            await transaction.RollbackAsync(cancellationToken);
            await using var lookup = Command(connection, null, "SELECT Id FROM Topics WHERE SourceUniqueId=@sourceId", ("sourceId", sourceId));
            var value = await lookup.ExecuteScalarAsync(cancellationToken) ?? throw new InvalidOperationException("Duplicate Topic disappeared.");
            var existing = value is Guid guid ? guid : Guid.Parse((string)value);
            if (origin is not null && !await CheckTelegramOrigin(connection, null, origin, cancellationToken))
                throw new TelegramOriginConflictException();
            return new(await ReadTopic(connection, existing, cancellationToken) ?? throw new InvalidOperationException("Duplicate Topic disappeared."), false);
        }
        var knownOrigin = origin is not null && await CheckTelegramOrigin(connection, transaction, origin, cancellationToken);
        if (ReportHeadline.For(id, request.Title, !TextPreparationService.IsSubmissionOnly(request.FinalContent)) is { } headline)
            await headline.SaveAsync(connection, transaction, cancellationToken);
        await using (var location = Command(connection, transaction, "INSERT INTO TopicLocations (TopicId,Folder) VALUES (@id,'Raw Input')", ("id", id.ToString())))
            await location.ExecuteNonQueryAsync(cancellationToken);
        foreach (var input in request.Attachments ?? [])
        {
            // Immutable, durably flushed bytes precede metadata commit. Failure leaves only unreferenced files.
            var info = await attachments.WriteAsync(Guid.NewGuid(), input, cancellationToken);
            await using var insert = Command(connection, transaction,
                "INSERT INTO TopicAttachments (Id,TopicId,FileName,MediaType,Kind,ByteLength,Sha256) VALUES (@id,@topic,@name,@media,@kind,@length,@hash)",
                ("id", info.Id.ToString()), ("topic", id.ToString()), ("name", info.FileName), ("media", info.MediaType),
                ("kind", info.Kind.ToString()), ("length", info.ByteLength), ("hash", info.Sha256));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        if (origin is not null && !knownOrigin)
        {
            await using (var bind = Command(connection, transaction,
                "INSERT INTO TelegramOrigins (SourceUniqueId,BotId,ChatId,MessageId,SenderId,InternalUser) VALUES (@source,@bot,@chat,@message,@sender,@user)",
                ("source", sourceId), ("bot", origin.BotId), ("chat", origin.ChatId), ("message", origin.MessageId), ("sender", origin.SenderId), ("user", origin.InternalUser)))
                await bind.ExecuteNonQueryAsync(cancellationToken);
            // A legacy origin predates this atomic path; completing one must not invent an acceptance send.
            if (recordAcceptance)
            {
                await using var receipt = Command(connection, transaction,
                    "INSERT INTO TelegramSubmissionReceipts (BotId,ChatId,MessageId,TopicId,SubmissionAddressing) VALUES (@bot,@chat,@message,@topic,@addressing)",
                    ("bot", origin.BotId), ("chat", origin.ChatId), ("message", origin.MessageId), ("topic", id.ToString()),
                    ("addressing", origin.Addressing is null ? null : JsonSerializer.Serialize(origin.Addressing)));
                await receipt.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        // Never delete files after a commit exception: the server may already have committed.
        await transaction.CommitAsync(cancellationToken);
        return new(await ReadTopic(connection, id, cancellationToken) ?? throw new InvalidOperationException("Created Topic unavailable."), true);
    }

    private static async Task<bool> CheckTelegramOrigin(MySqlConnection connection, MySqlTransaction? transaction, TelegramOrigin origin, CancellationToken ct)
    {
        await using var lookup = Command(connection, transaction,
            "SELECT BotId,ChatId,MessageId,SenderId,InternalUser FROM TelegramOrigins WHERE SourceUniqueId=@source", ("source", origin.SourceUniqueId));
        await using var row = await lookup.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return false;
        if (row.GetInt64(0) != origin.BotId || row.GetInt64(1) != origin.ChatId || row.GetInt64(2) != origin.MessageId ||
            row.GetInt64(3) != origin.SenderId || !string.Equals(row.GetString(4), origin.InternalUser, StringComparison.Ordinal))
            throw new TelegramOriginConflictException();
        return true;
    }

    public async Task<Topic?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await Connect(cancellationToken);
        return await ReadTopic(connection, id, cancellationToken);
    }

    public async Task<(Topic? Topic, SubmissionAddressing? Addressing)> GetForPreparationAsync(Guid topicId, CancellationToken ct = default)
    {
        await using var connection = await Connect(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var topic = await ReadTopic(connection, tx, topicId, ct);
        SubmissionAddressing? addressing = null;
        if (topic?.SourceUniqueId?.StartsWith("telegram:", StringComparison.Ordinal) == true)
        {
            await using var command = Command(connection, tx, "SELECT SubmissionAddressing FROM TelegramSubmissionReceipts WHERE TopicId=@id", ("id", topicId.ToString()));
            if (await command.ExecuteScalarAsync(ct) is string json) addressing = JsonSerializer.Deserialize<SubmissionAddressing>(json);
        }
        await tx.CommitAsync(ct);
        return (topic, addressing);
    }

    private static async Task<Topic?> ReadTopic(MySqlConnection connection, Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var result = await ReadTopic(connection, transaction, id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    internal static async Task<Topic?> ReadTopic(MySqlConnection connection, MySqlTransaction transaction, Guid id, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction,
            "SELECT t.OriginalContent,t.Title,t.FinalContent,t.Source,t.SourceUniqueId,t.Revision,l.Folder,l.EpisodeId,l.EpisodeOrder FROM Topics t JOIN TopicLocations l ON l.TopicId=t.Id WHERE t.Id=@id", ("id", id.ToString()));
        string original, final, source; string? title, sourceId; long revision; TopicLocation location;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return null;
            original = reader.GetString(0); title = reader.IsDBNull(1) ? null : reader.GetString(1);
            final = reader.GetString(2); source = reader.GetString(3); sourceId = reader.IsDBNull(4) ? null : reader.GetString(4); revision = reader.GetInt64(5);
            location = new(reader.IsDBNull(6) ? null : (SystemFolder)Array.IndexOf(FolderNames, reader.GetString(6)),
                reader.IsDBNull(7) ? null : reader.GetGuid(7), reader.IsDBNull(8) ? null : reader.GetInt64(8));
        }
        var files = new List<AttachmentInfo>();
        var noPhotoFilenameAppended = false;
        await using var metadata = Command(connection, transaction,
            $"SELECT Id,FileName,MediaType,Kind,ByteLength,Sha256,{NoPhotoFilenameAppendedSql} FROM TopicAttachments WHERE TopicId=@id ORDER BY Id", ("id", id.ToString()));
        await using (var reader = await metadata.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                files.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), Enum.Parse<AttachmentKind>(reader.GetString(3)), reader.GetInt64(4), reader.GetString(5)));
                noPhotoFilenameAppended = reader.GetBoolean(6);
            }
        return new(id, original, title, final, source, sourceId, revision, location, files.AsReadOnly()) { NoPhotoFilenameAppended = noPhotoFilenameAppended };
    }

    internal const string NoPhotoFilenameAppendedSql = "EXISTS (SELECT 1 FROM TelegramSubmissionReceipts r WHERE r.TopicId=@id AND JSON_EXTRACT(r.SubmissionAddressing,'$.NoPhotoFilenameAppended')=TRUE)";

    public async Task<Topic> SaveAsync(Guid id, EditTopic edit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edit.OriginalContent); ArgumentNullException.ThrowIfNull(edit.FinalContent);
        await using var connection = await Connect(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // Shared writer order: current-slot gate, location, then Topic row.
        var slot = await EpisodeService.LockCurrent(connection, transaction, cancellationToken);
        await CompositionService.LockLocation(connection, transaction, id, cancellationToken);
        var before = await ReadTopic(connection, transaction, id, cancellationToken) ?? throw new KeyNotFoundException("Topic not found.");
        if (before.Location.Folder == SystemFolder.AiProcessing) throw new EditingProhibitedException();
        if (before.Revision != edit.ExpectedRevision) throw new EditorialConflictException();
        EditorialTitle.Validate(edit.Title, before.Location.Folder, slot.Id is not null && before.Location.EpisodeId == slot.Id);
        await using var update = Command(connection, transaction,
            "UPDATE Topics SET OriginalContent=@original,Title=@title,FinalContent=@final,Revision=Revision+1 WHERE Id=@id AND Revision=@revision",
            ("original", edit.OriginalContent), ("title", edit.Title), ("final", edit.FinalContent), ("id", id.ToString()), ("revision", edit.ExpectedRevision));
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1) throw new EditorialConflictException();
        var previous = await ReportHeadline.ReadAsync(connection, transaction, id, cancellationToken);
        if (ReportHeadline.FromEdit(before, edit, previous) is { } headline)
            await headline.SaveAsync(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await ReadTopic(connection, id, cancellationToken) ?? throw new KeyNotFoundException("Topic not found.");
    }

    public async Task<Stream> OpenAttachmentAsync(Guid topicId, Guid attachmentId, CancellationToken cancellationToken = default)
    {
        await using var connection = await Connect(cancellationToken);
        await using var command = Command(connection, null, "SELECT COUNT(*) FROM TopicAttachments WHERE Id=@id AND TopicId=@topic", ("id", attachmentId.ToString()), ("topic", topicId.ToString()));
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) != 1) throw new KeyNotFoundException("Attachment not found for Topic.");
        return attachments.Open(attachmentId);
    }
    private async Task<MySqlConnection> Connect(CancellationToken cancellationToken)
    {
        var connection = new MySqlConnection(connectionString);
        try { await connection.OpenAsync(cancellationToken); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }
    private static MySqlCommand Command(MySqlConnection connection, MySqlTransaction? transaction, string sql, params (string Name, object? Value)[] values)
    {
        var command = new MySqlCommand(sql, connection, transaction);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
}
