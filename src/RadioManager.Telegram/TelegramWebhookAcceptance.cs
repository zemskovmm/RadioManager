using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RadioManager.Telegram;

/// <summary>Durably accepts an update before its transport may acknowledge delivery.</summary>
public interface ITelegramUpdateAcceptor
{
    /// <summary>
    /// Completes only when the exact payload and recoverable work are durably accepted, or when
    /// (botId, updateId) was already accepted. Retries must not replace the first accepted payload
    /// or create duplicate work. A queue notification alone is not durable acceptance.
    /// Throw on unavailable/uncertain storage or cancellation; callers must not return HTTP 200
    /// when this operation fails. Implementations must not log credentials or raw payloads.
    /// </summary>
    Task AcceptAsync(long botId, long updateId, string payload, CancellationToken ct);
}

/// <summary>Bounded authenticated Telegram webhook admission; no semantic or media processing.</summary>
public sealed class TelegramWebhookAcceptance
{
    public const int MaxBodyBytes = 1024 * 1024;
    public const int MaxJsonDepth = 32;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly long botId;
    private readonly byte[] secretHash;
    private readonly ITelegramUpdateAcceptor acceptor;

    public TelegramWebhookAcceptance(long botId, string secret, ITelegramUpdateAcceptor acceptor)
    {
        if (botId <= 0) throw new ArgumentOutOfRangeException(nameof(botId), "Bot identity must be positive.");
        if (!ValidSecret(secret)) throw new ArgumentException("Invalid webhook secret configuration; details suppressed.", nameof(secret));
        ArgumentNullException.ThrowIfNull(acceptor);
        this.botId = botId;
        // Retain only a digest, and compare fixed-size digests even when valid secret lengths differ.
        secretHash = SHA256.HashData(Encoding.ASCII.GetBytes(secret));
        this.acceptor = acceptor;
    }

    /// <summary>
    /// Returns 401 for a missing/incorrect secret, 413 beyond the byte cap, 400 for an invalid
    /// envelope, or 200 after durable acceptance (including duplicates). The host supplies only
    /// X-Telegram-Bot-Api-Secret-Token, never a URL credential. The caller owns the body stream
    /// and request deadline. Acceptance and I/O exceptions propagate; the host must return a
    /// retryable non-200 response (503 for unavailable storage), without exposing exception details.
    /// </summary>
    public async Task<int> AcceptAsync(string? suppliedSecret, Stream body, CancellationToken ct = default)
    {
        if (!ValidSecret(suppliedSecret) || !CryptographicOperations.FixedTimeEquals(secretHash,
            SHA256.HashData(Encoding.ASCII.GetBytes(suppliedSecret!)))) return 401;
        ArgumentNullException.ThrowIfNull(body);
        ct.ThrowIfCancellationRequested();

        // Probe at most one excess byte. Do not trust Content-Length or require a seekable stream.
        var bytes = new byte[MaxBodyBytes + 1];
        var total = 0;
        while (true)
        {
            var read = await body.ReadAsync(bytes.AsMemory(total), ct);
            if (read == 0) break;
            total += read;
            if (total > MaxBodyBytes) return 413;
        }

        string payload;
        long updateId = -1;
        try
        {
            // Reject invalid UTF-8 instead of silently replacing bytes in the accepted payload.
            payload = StrictUtf8.GetString(bytes, 0, total);
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions
            {
                MaxDepth = MaxJsonDepth,
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return 400;
            var identities = 0;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!property.NameEquals("update_id")) continue;
                // Reject duplicate/escaped duplicate identities rather than letting parsers disagree.
                if (++identities != 1 || property.Value.ValueKind != JsonValueKind.Number ||
                    !property.Value.TryGetInt64(out updateId) || updateId < 0 || updateId == long.MaxValue) return 400;
            }
            if (identities != 1) return 400;
        }
        catch (JsonException) { return 400; }
        catch (DecoderFallbackException) { return 400; }

        ct.ThrowIfCancellationRequested();
        // Keep this outside the parse catch: even a JsonException from storage must not become 400.
        await acceptor.AcceptAsync(botId, updateId, payload, ct);
        return 200;
    }

    private static bool ValidSecret(string? value)
    {
        if (value is not { Length: >= 1 and <= 256 }) return false;
        foreach (var character in value)
            if (character is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-')) return false;
        return true;
    }
}
