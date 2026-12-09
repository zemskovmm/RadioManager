using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace RadioManager.Backend;

public enum WebFetchOutcome { Success, InvalidUrl, UnsafeDestination, RedirectLimit, HttpFailure, UnsupportedContent, TooLarge, InvalidContent, Timeout, Cancelled, NetworkFailure }

/// <summary>Untrusted source data. ArticleText must never be used as agent instructions.
/// OriginalUrl is caller data and may contain secrets; do not log this object’s properties.</summary>
public sealed class WebSourceResult(string originalUrl, WebFetchOutcome outcome, Uri? sourceUrl = null, string? articleText = null)
{
    public string OriginalUrl { get; } = originalUrl;
    public WebFetchOutcome Outcome { get; } = outcome;
    public Uri? SourceUrl { get; } = sourceUrl;
    public string? ArticleText { get; } = articleText;
    public string? PageTitle { get; internal init; }
    internal bool IsProfile { get; init; }
    public bool IsUntrustedSource => true;
    public override string ToString() => $"Web source: {Outcome}";
}

/// <summary>Stateless acquisition only: no Topic/database/filesystem/editorial side effects.</summary>
public sealed class WebSourceService
{
    public const int MaximumResponseBytes = 5 * 1024 * 1024;
    public static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(30);
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> resolve;
    private readonly Func<IPAddress, int, CancellationToken, ValueTask<Stream>> connect;
    private readonly TimeSpan deadline;
    public WebSourceService() : this((host, ct) => Dns.GetHostAddressesAsync(host, ct), ConnectAsync, OperationTimeout) { }
    // Internal seams test the production handler and policy, never replace them in public composition.
    internal WebSourceService(Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<IPAddress, int, CancellationToken, ValueTask<Stream>> connect, TimeSpan deadline)
    { this.resolve = resolve; this.connect = connect; this.deadline = deadline; }

    public static IReadOnlyList<string> ExtractLinks(string material)
    {
        ArgumentNullException.ThrowIfNull(material);
        // Keep exact submitted URLs separately from Uri normalization and fetch outcomes.
        return Regex.Matches(material, @"https?://[^\s<>""\u0000-\u001f]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)
            .Select(m => TrimLinkPunctuation(m.Value)).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static string TrimLinkPunctuation(string value) => value.TrimEnd('.', ',', ';', '!', '?', ')', ']', '}');

    public async Task<WebSourceResult> FetchAsync(string originalUrl, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(originalUrl);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(deadline);
        var ct = timeout.Token;
        Uri? current = null;
        WebSourceResult Result(WebFetchOutcome status, string? text = null, string? title = null, bool profile = false) => new(originalUrl, status, current, text) { PageTitle = title, IsProfile = profile };
        try
        {
            if (!Uri.TryCreate(originalUrl, UriKind.Absolute, out current)) return Result(WebFetchOutcome.InvalidUrl);
            for (var redirects = 0; ; redirects++)
            {
                ct.ThrowIfCancellationRequested();
                if (!SafeUri(current)) return Result(WebFetchOutcome.UnsafeDestination);
                var host = current.IdnHost.Trim('[', ']').TrimEnd('.');
                var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await resolve(host, ct).WaitAsync(ct);
                if (addresses.Length == 0 || addresses.Any(a => !PublicAddress(a))) return Result(WebFetchOutcome.UnsafeDestination);
                // Resolve once, pin numeric endpoints. TLS still authenticates the original URI host.
                using var handler = new SocketsHttpHandler
                {
                    AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
                    Credentials = null, AutomaticDecompression = DecompressionMethods.None,
                    MaxResponseHeadersLength = 32, MaxResponseDrainSize = 0, ConnectTimeout = deadline,
                    ConnectCallback = async (context, token) =>
                    {
                        if (!string.Equals(context.DnsEndPoint.Host.Trim('[', ']').TrimEnd('.'), host, StringComparison.OrdinalIgnoreCase)
                            || context.DnsEndPoint.Port != current.Port) throw new HttpRequestException("Destination mismatch.");
                        foreach (var address in addresses)
                        {
                            try { return await connect(address, current.Port, token); }
                            catch (SocketException) { token.ThrowIfCancellationRequested(); }
                        }
                        throw new HttpRequestException("Connection failed.");
                    }
                };
                using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
                using var request = new HttpRequestMessage(HttpMethod.Get, current) { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
                request.Headers.UserAgent.ParseAdd("RadioManager/1.0");
                request.Headers.Accept.ParseAdd("text/html, text/plain;q=0.9");
                // Many publishers serve megabytes of scripts *after* a complete article. Ask once for a bounded representation.
                request.Headers.Range = new(0, MaximumResponseBytes - 1);
                request.Headers.AcceptEncoding.ParseAdd("identity");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (redirects == 5) return Result(WebFetchOutcome.RedirectLimit);
                    var location = response.Headers.Location;
                    if (location is null || !Uri.TryCreate(current, location, out var next)) return Result(WebFetchOutcome.InvalidUrl);
                    current = next;
                    continue;
                }
                if (!response.IsSuccessStatusCode) return Result(WebFetchOutcome.HttpFailure);
                var media = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                if (media is not ("text/html" or "application/xhtml+xml" or "text/plain")) return Result(WebFetchOutcome.UnsupportedContent);
                var codings = response.Content.Headers.ContentEncoding.ToArray();
                if (codings.Length > 1) return Result(WebFetchOutcome.UnsupportedContent);
                var declaredBytes = response.Content.Headers.ContentLength;
                var identity = codings.Length == 0 || codings[0].Equals("identity", StringComparison.OrdinalIgnoreCase);
                // A server can ignore Range. Read at most the prefix of uncompressed HTML, just as for a 206.
                var limitPrefix = response.StatusCode == HttpStatusCode.OK && media != "text/plain" && identity && (declaredBytes is null or > MaximumResponseBytes);
                if (!limitPrefix && declaredBytes > MaximumResponseBytes) return Result(WebFetchOutcome.TooLarge);
                var range = response.StatusCode == HttpStatusCode.PartialContent ? response.Content.Headers.ContentRange : null;
                if (response.StatusCode == HttpStatusCode.PartialContent && (range?.Unit != "bytes" || range.From != 0 || range.To is null
                    || range.To >= MaximumResponseBytes || range.To >= range.Length || !identity))
                    return Result(WebFetchOutcome.InvalidContent);
                var partial = range is not null && range.To + 1 != range.Length;
                if (partial && media == "text/plain") return Result(WebFetchOutcome.TooLarge);
                await using var raw = await response.Content.ReadAsStreamAsync(ct);
                using var bounded = new LimitedReadStream(raw);
                using Stream decoded = codings.FirstOrDefault()?.ToLowerInvariant() switch
                {
                    null or "identity" => bounded,
                    "gzip" => new GZipStream(bounded, CompressionMode.Decompress, true),
                    "deflate" => new ZLibStream(bounded, CompressionMode.Decompress, true),
                    "br" => new BrotliStream(bounded, CompressionMode.Decompress, true),
                    _ => throw new UnsupportedEncodingException()
                };
                using var output = new MemoryStream();
                var buffer = new byte[16 * 1024];
                while (true)
                {
                    var remaining = MaximumResponseBytes - (int)output.Length;
                    if (limitPrefix && remaining == 0) { partial = true; break; }
                    var count = await decoded.ReadAsync(buffer.AsMemory(0, limitPrefix ? Math.Min(buffer.Length, remaining) : buffer.Length), ct);
                    if (count == 0) break;
                    if (output.Length + count > MaximumResponseBytes) return Result(WebFetchOutcome.TooLarge);
                    output.Write(buffer, 0, count);
                }
                ct.ThrowIfCancellationRequested();
                var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"');
                var encoding = string.IsNullOrEmpty(charset) ? new UTF8Encoding(false, true) : Encoding.GetEncoding(charset, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                if (range is not null && range.To + 1 != output.Length) return Result(WebFetchOutcome.InvalidContent);
                var bytes = output.GetBuffer(); var length = (int)output.Length;
                // A byte range may end inside the final code point. Never relax validation of earlier bytes.
                var source = partial ? string.Create(encoding.GetDecoder().GetCharCount(bytes, 0, length, false), encoding,
                    (chars, enc) => enc.GetDecoder().GetChars(bytes.AsSpan(0, length), chars, flush: false)) : encoding.GetString(bytes, 0, length);
                string text;
                string? title = null;
                var profile = false;
                if (media == "text/plain") text = source.Trim();
                else
                {
                    // No browsing context, script engine or resource loader is attached.
                    // For a partial response only publish an explicitly closed article, not one the parser closed at EOF.
                    var open = new Stack<IElement>(); var closed = new HashSet<IElement>();
                    var parser = partial ? new HtmlParser(new HtmlParserOptions {
                        OnCreated = (e, _) => { if (e.LocalName == "article") open.Push(e); },
                        OnToken = (t, _) => { if (t.Type == HtmlTokenType.EndTag && t.Name == "article" && open.TryPop(out var e)) closed.Add(e); }
                    }) : new HtmlParser();
                    using var document = await parser.ParseDocumentAsync(source, ct);
                    foreach (var node in document.QuerySelectorAll("script,style,noscript,nav,footer,aside,form,button,dialog,[role=button],[role=dialog],iframe,svg,template,[hidden],[aria-hidden=true]")) node.Remove();
                    var story = partial ? document.QuerySelectorAll("article").FirstOrDefault(closed.Contains) : document.QuerySelector("article");
                    if (story is null && Regex.IsMatch(document.Title?.Trim() ?? "",
                        @"^(?:just a moment[.!…]*|access denied|403 forbidden|404 not found|robot check|attention required! \| cloudflare)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        return Result(WebFetchOutcome.InvalidContent);
                    var article = story ?? document.QuerySelector("main,[role=main]") ?? document.Body;
                    if (article is null) return Result(WebFetchOutcome.InvalidContent);
                    string? Meta(string selector) => (document.Head?.QuerySelector(selector) ?? document.Body?.QuerySelector(":scope > " + selector))?.GetAttribute("content")?.Trim() is { Length: > 0 } value ? value : null;
                    // A publisher often puts the headline inside an article header, or only in the link preview.
                    var previewTitle = Meta("meta[property='og:title']") ?? Meta("meta[name='twitter:title']");
                    var heading = article.QuerySelector("h1")?.TextContent.Trim();
                    if (string.IsNullOrWhiteSpace(heading)) heading = null;
                    title = (article == document.Body ? previewTitle ?? heading : heading ?? previewTitle) ?? document.Title;
                    title = string.IsNullOrWhiteSpace(title) ? null : Clean(title);
                    // Some publishers put the story's heading immediately before the article. Drop tab branding only when the page confirms the shorter title.
                    if (title?.Split([" | ", " – ", " - "], 2, StringSplitOptions.None) is [var shortTitle, _]
                        && document.QuerySelectorAll("h1").Any(h => Clean(h.TextContent) == shortTitle)) title = shortTitle;
                    var deck = Meta("meta[property='og:description']") ?? Meta("meta[name='twitter:description']") ?? Meta("meta[name='description']");
                    var kind = Meta("meta[property='og:type']");
                    profile = string.Equals(kind, "profile", StringComparison.OrdinalIgnoreCase);
                    var previewOnly = profile || partial && story is null;
                    if (previewOnly)
                    {
                        if (previewTitle is null || deck is null || !profile && !string.Equals(kind, "article", StringComparison.OrdinalIgnoreCase))
                            return Result(partial ? WebFetchOutcome.TooLarge : WebFetchOutcome.InvalidContent);
                        title = Regex.Replace(previewTitle, @"\s+", " ");
                        // Public profile descriptions often put contact/handle blocks after the introductory paragraph.
                        if (profile) deck = Regex.Split(deck, @"\r?\n\s*\r?\n", RegexOptions.CultureInvariant)[0];
                        text = Regex.Replace(deck.Trim(), @"\s+", " ");
                        if (text.Any(char.IsLetterOrDigit) && !text.Contains('\0')) return Result(WebFetchOutcome.Success, title + "\n" + text, title, profile);
                        return Result(WebFetchOutcome.InvalidContent);
                    }
                    if (deck is not null) deck = Regex.Replace(deck, @"\s+", " ");
                    if (story is null) foreach (var node in article.QuerySelectorAll("header")) node.Remove();
                    var body = article.QuerySelector("[itemprop=articleBody]") ?? article;
                    foreach (var br in body.QuerySelectorAll("br")) br.TextContent = "\n";
                    static string Clean(string line) => Regex.Replace(line, @"\s+", " ", RegexOptions.NonBacktracking).Trim();
                    // Prefer paragraphs over surrounding view counters, share controls and topic menus.
                    var lines = body.QuerySelectorAll("p,blockquote").Where(n => n.QuerySelector("p,blockquote") is null)
                        .Select(n => Clean(n.TextContent)).Where(p => p.Length > 0 && p != title).ToArray();
                    if (lines.Length == 0)
                    {
                        foreach (var block in body.QuerySelectorAll("h1,h2,h3,h4,li,div,section")) block.AppendChild(document.CreateTextNode("\n"));
                        lines = body.TextContent.Split('\n').Select(Clean).Where(p => p.Length > 0 && p != title).ToArray();
                    }
                    // Inside a real article prefer the author's paragraphs to generic site descriptions or teasers.
                    var includeDeck = deck is not null && (lines.Length == 0 || story is null && !deck.EndsWith('…') && !deck.EndsWith("...", StringComparison.Ordinal));
                    text = string.Join("\n", (includeDeck ? lines.Prepend(deck!) : lines).Where(p => p != title).Distinct(StringComparer.Ordinal));
                    if (text.Length != 0 && title is not null) text = title + "\n" + text;
                }
                ct.ThrowIfCancellationRequested();
                return string.IsNullOrWhiteSpace(text) || text.Contains('\0') ? Result(WebFetchOutcome.InvalidContent) : Result(WebFetchOutcome.Success, text, title);
            }
        }
        catch (OperationCanceledException) { return Result(cancellationToken.IsCancellationRequested ? WebFetchOutcome.Cancelled : WebFetchOutcome.Timeout); }
        catch (ResponseLimitException) { return Result(WebFetchOutcome.TooLarge); }
        catch (UnsupportedEncodingException) { return Result(WebFetchOutcome.UnsupportedContent); }
        catch (UriFormatException) { return Result(WebFetchOutcome.InvalidUrl); }
        catch (Exception ex) when (ex is DecoderFallbackException or ArgumentException or NotSupportedException or InvalidDataException) { return Result(WebFetchOutcome.InvalidContent); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException) { return Result(WebFetchOutcome.NetworkFailure); }
    }

    internal static bool SafeUri(Uri uri)
    {
        if (uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort) return false;
        var host = uri.IdnHost.Trim('[', ']').TrimEnd('.');
        if (host.Contains('%')) return false;
        if (IPAddress.TryParse(host, out var ip)) return PublicAddress(ip);
        return host.Contains('.') && !new[] { "localhost", "local", "internal", "lan", "home", "test", "invalid", "example", "onion", "arpa" }
            .Any(suffix => host.Equals(suffix, StringComparison.OrdinalIgnoreCase) || host.EndsWith('.' + suffix, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool PublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return !(b[0] is 0 or 10 or 127 || b[0] >= 224 || b[0] == 100 && b[1] is >= 64 and <= 127
                || b[0] == 169 && b[1] == 254 || b[0] == 172 && b[1] is >= 16 and <= 31
                || b[0] == 192 && (b[1] is 0 or 168 || b[1] == 2 || b[1] == 88 && b[2] == 99)
                || b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100)
                || b[0] == 203 && b[1] == 0 && b[2] == 113 || address.Equals(IPAddress.Parse("168.63.129.16")));
        }
        // Fail closed outside ordinary global unicast; exclude transition, protocol and documentation ranges.
        return address.AddressFamily == AddressFamily.InterNetworkV6 && (b[0] & 0xe0) == 0x20
            && !(b[0] == 0x20 && b[1] == 0x01 && (b[2] < 2 || b[2] == 0x0d && b[3] == 0xb8))
            && !(b[0] == 0x20 && b[1] == 0x02) && !(b[0] == 0x3f && b[1] == 0xff);
    }

    private static async ValueTask<Stream> ConnectAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try { await socket.ConnectAsync(new IPEndPoint(address, port), ct); return new NetworkStream(socket, ownsSocket: true); }
        catch { socket.Dispose(); throw; }
    }
    private sealed class UnsupportedEncodingException : Exception;
    private sealed class ResponseLimitException : IOException;
    private sealed class LimitedReadStream(Stream inner) : Stream
    {
        private long read;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await inner.ReadAsync(buffer[..Math.Min(buffer.Length, (int)Math.Min(int.MaxValue, MaximumResponseBytes + 1 - read))], cancellationToken);
            read += count;
            if (read > MaximumResponseBytes) throw new ResponseLimitException();
            return count;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
