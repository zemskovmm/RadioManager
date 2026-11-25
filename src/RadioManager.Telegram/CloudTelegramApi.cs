using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RadioManager.Telegram;

// No ILogger/HttpClientFactory: credential-bearing request URLs must never reach HTTP request logging.
internal sealed class CloudTelegramApi : IDisposable
{
    internal const int FileLimit = 20 * 1024 * 1024;
    internal const int JsonLimit = 2 * 1024 * 1024;
    // sendMessage accepts absent optional markup, not a JSON-null reply_markup.
    private static readonly JsonSerializerOptions SendJsonOptions = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly HttpClient client;
    private readonly string token;
    private readonly Uri origin;
    private readonly bool ownsTransport;
    internal CloudTelegramApi(string token, HttpClient? transport = null)
    {
        this.token = token; origin = new Uri("https://api.telegram.org/");
        ownsTransport = transport is null;
        client = transport ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10), AutomaticDecompression = DecompressionMethods.None }) { Timeout = Timeout.InfiniteTimeSpan };
    }
    public async Task<JsonElement> Call(string method, object body, CancellationToken stop)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop); deadline.CancelAfter(TimeSpan.FromSeconds(40));
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "./bot" + token + "/" + method)) { Content = JsonContent.Create(body) };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var bytes = await Read(response, JsonLimit, deadline.Token);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if ((int)response.StatusCode == 429 || (root.TryGetProperty("error_code", out var code) && code.TryGetInt32(out var value) && value == 429))
            {
                var delay = root.TryGetProperty("parameters", out var p) && p.TryGetProperty("retry_after", out var r) && r.TryGetInt32(out var seconds) ? Math.Clamp(seconds, 1, 3600) : 5;
                throw new TelegramFailure("telegram-throttled", delay);
            }
            if (!response.IsSuccessStatusCode || !root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) throw new TelegramFailure("telegram-api-unavailable");
            return root.GetProperty("result").Clone();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (TelegramFailure) { throw; }
        catch { throw new TelegramFailure("telegram-transport-unavailable"); }
    }
    // A send cannot use the retryable read-call contract: transport loss may follow remote acceptance.
    internal async Task<CloudTelegramSendResult> Send(long chat, string text, CancellationToken stop, string? reviewToken = null, bool clarification = false, TimeSpan? timeout = null, long? replyTo = null)
    {
        stop.ThrowIfCancellationRequested();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop); deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(40));
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "./bot" + token + "/sendMessage"))
            { Content = JsonContent.Create(new { chat_id = chat, text, link_preview_options = new { is_disabled = true },
                reply_parameters = replyTo is long idToReplyTo ? new { message_id = idToReplyTo, allow_sending_without_reply = false } : null,
                reply_markup = reviewToken is null ? null : new { inline_keyboard = new[] { new[] {
                    new { text = clarification ? "Yes, save news" : "Accept news", callback_data = (clarification ? "cl:" : "rv:") + reviewToken + ":a" },
                    new { text = clarification ? "No, discard" : "Reject as duplicate", callback_data = (clarification ? "cl:" : "rv:") + reviewToken + ":r" } } } } }, options: SendJsonOptions) };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            using var doc = JsonDocument.Parse(await Read(response, JsonLimit, deadline.Token));
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False && root.TryGetProperty("error_code", out var error) && error.TryGetInt32(out var code))
            {
                if (code == 429)
                {
                    var delay = root.TryGetProperty("parameters", out var p) && p.TryGetProperty("retry_after", out var r) && r.TryGetInt32(out var seconds) ? Math.Clamp(seconds, 1, 3600) : 5;
                    return new("Pending", "telegram-throttled", DelaySeconds: delay);
                }
                if (code is >= 500 and <= 599 or 408) return new("Pending", "telegram-rejected-retry", DelaySeconds: 5);
                return new("Rejected", "telegram-rejected");
            }
            if (response.IsSuccessStatusCode && ok.ValueKind == JsonValueKind.True && root.TryGetProperty("result", out var result) &&
                result.TryGetProperty("message_id", out var id) && id.TryGetInt64(out var message) && message > 0 &&
                result.TryGetProperty("chat", out var target) && target.TryGetProperty("id", out var targetId) && targetId.TryGetInt64(out var responseChat) && responseChat == chat)
                return new("Sent", null, message, responseChat);
        }
        catch { /* Even cancellation after dispatch has an uncertain remote result. No raw error escapes. */ }
        return new("Uncertain", "remote-outcome-unknown");
    }
    public async Task<byte[]> Download(string fileId, CancellationToken stop)
    {
        var file = await Call("getFile", new { file_id = fileId }, stop);
        if (file.TryGetProperty("file_size", out var size) && (!size.TryGetInt64(out var count) || count > FileLimit || count < 0)) throw new TelegramFailure("attachment-size-rejected", permanent: true);
        if (!file.TryGetProperty("file_path", out var pathElement) || pathElement.GetString() is not { } path || path.Length > 512 ||
            !Regex.IsMatch(path, @"^[A-Za-z0-9_-]+(?:/[A-Za-z0-9_.-]+)+$") || path.Split('/').Any(s => s is "." or "..")) throw new TelegramFailure("attachment-path-rejected", permanent: true);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop); deadline.CancelAfter(TimeSpan.FromSeconds(30));
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "file/bot" + token + "/" + path));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if ((int)response.StatusCode == 429)
            {
                var delay = response.Headers.RetryAfter?.Delta?.TotalSeconds ?? 5;
                throw new TelegramFailure("telegram-throttled", (int)Math.Clamp(delay, 1, 3600));
            }
            if (!response.IsSuccessStatusCode) throw new TelegramFailure("attachment-download-unavailable");
            return await Read(response, FileLimit, deadline.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (TelegramFailure) { throw; }
        catch { throw new TelegramFailure("attachment-download-unavailable"); }
    }
    private static async Task<byte[]> Read(HttpResponseMessage response, int limit, CancellationToken stop)
    {
        if (response.Content.Headers.ContentLength > limit) throw new TelegramFailure("response-size-rejected", permanent: true);
        await using var stream = await response.Content.ReadAsStreamAsync(stop);
        using var output = new MemoryStream(); var buffer = new byte[65536];
        int read;
        while ((read = await stream.ReadAsync(buffer, stop)) > 0)
        {
            if (output.Length + read > limit) throw new TelegramFailure("response-size-rejected", permanent: true);
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
    public void Dispose() { if (ownsTransport) client.Dispose(); }
}

internal sealed record CloudTelegramSendResult(string State, string? Diagnostic, long? MessageId = null, long? ChatId = null, int DelaySeconds = 0);