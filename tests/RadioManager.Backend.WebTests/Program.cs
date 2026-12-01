using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using RadioManager.Backend;

var passed = 0;
var publicIp = IPAddress.Parse("93.184.215.14");
Task<IPAddress[]> Resolve(string _, CancellationToken ct) => Task.FromResult(new[] { publicIp });
WebSourceService Service(Func<int, Stream> response, Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null, TimeSpan? timeout = null)
{
    var calls = 0;
    return new(resolver ?? Resolve, (ip, port, ct) =>
    {
        Check(ip.Equals(publicIp) && port == 80, "connect uses validated numeric endpoint");
        return ValueTask.FromResult(response(calls++));
    }, timeout ?? WebSourceService.OperationTimeout);
}
async Task Expect(WebSourceService service, WebFetchOutcome expected, string url = "http://news.public-site.net/story", CancellationToken ct = default)
{
    var result = await service.FetchAsync(url, ct);
    Check(result.Outcome == expected, $"expected {expected}, got {result.Outcome}");
    Check(result.OriginalUrl == url && result.IsUntrustedSource, "original URL retained and marked untrusted");
    Check(!result.ToString().Contains(url) && !result.ToString().Contains("secret"), "routine result diagnostics safe");
    if (expected != WebFetchOutcome.Success) Check(result.ArticleText is null, "failures expose no partial source");
    passed++;
}
var links = WebSourceService.ExtractLinks("Read [story](https://news.site/a) and http://other.site/b. https://news.site/a ftp://ignored.site/a");
Check(links.SequenceEqual(new[] { "https://news.site/a", "http://other.site/b" }), "link extraction exact distinct source URLs");
var article = await Service(_ => Reply("<html><nav>junk</nav><article><h1>News &amp; facts</h1><p>Hello <b>world</b>.</p><script>steal()</script><p>Uncertain report.</article></html>")).FetchAsync("http://news.public-site.net/story");
Check(article.Outcome == WebFetchOutcome.Success && article.ArticleText == "News & facts\nHello world.\nUncertain report." && article.SourceUrl!.AbsolutePath == "/story", "readable article extraction"); passed++;
var preview = await Service(_ => Reply("<html><head><meta property='og:type' content='article'><meta property='og:title' content='A new estuary crossing'><meta property='og:description' content='The ferry will carry bicycles across the estuary.'></head><body><script>startApp()</script></body></html>"))
    .FetchAsync("http://news.public-site.net/ferry");
Check(preview.Outcome == WebFetchOutcome.Success && preview.ArticleText!.Contains("The ferry will carry bicycles"), "publisher metadata supplies story text when the body needs JavaScript"); passed++;
var masthead = await Service(_ => Reply("<head><meta property='og:title' content='Ferry route opens'></head><body><header><h1>Daily Ledger</h1></header><p>The ferry now serves six islands.</p></body>"))
    .FetchAsync("http://news.public-site.net/ferry");
Check(masthead.PageTitle == "Ferry route opens", "a site masthead is not the article headline"); passed++;
var outsideHeading = await Service(_ => Reply("<title>Ferry route opens | Daily Ledger</title><h1>Ferry route opens</h1><article><p>The ferry now serves six islands.</p></article>"))
    .FetchAsync("http://news.public-site.net/ferry");
Check(outsideHeading.PageTitle == "Ferry route opens", "use the matching visible news headline rather than a branded tab title"); passed++;
var withTools = await Service(_ => Reply("<head><meta property='og:description' content='The ferry will return in Decemb…'></head><article><h1>Ferry operator announces winter route</h1><div>Archive content</div><div>Views</div><button>Copy URL</button><p>The ferry will return in December if the pier passes inspection.</p><p>Tickets will cost five euros.</p></article>"))
    .FetchAsync("http://news.public-site.net/winter");
Check(withTools.ArticleText == "Ferry operator announces winter route\nThe ferry will return in December if the pier passes inspection.\nTickets will cost five euros.", "complete article paragraphs take precedence over a clipped preview and toolbar text"); passed++;
const string conditional = "The estuary ferry will reopen. Only if the pier passes inspection.";
const string timetable = "The harbour office will publish the timetable in December.";
var noHeading = await Service(_ => Reply($"<meta name='description' content='The Daily Harbour has all the latest news from the coast.'><article><p>{conditional}</p><p>{timetable}</p></article>"))
    .FetchAsync("http://news.public-site.net/winter");
var excerpt = LinkedArticle.Read(noHeading)!.ForPublication();
Check(excerpt.Title == conditional && excerpt.Markdown.Contains(timetable) && !excerpt.Markdown.Contains("The Daily Harbour"), "without inference or a headline, keep the full qualification and add a real detail rather than site promotion"); passed++;
var profile = await Service(_ => Reply("<title>Visual Harbour - Videos</title><body><meta property='og:type' content='profile'><meta property='og:title' content='Visual Harbour'><meta property='og:description' content='I make films about estuaries.&#10;&#10;Contact: hello@example.org'><div>InformationPressCopyrightAdvertisingTermsPrivacy</div></body>"))
    .FetchAsync("http://news.public-site.net/channel");
Check(profile.PageTitle == "Visual Harbour" && profile.ArticleText == "Visual Harbour\nI make films about estuaries.", "profile link uses its published description, not contact details, footer or an invented event"); passed++;
static Stream Range(string html, int start = 0)
{
    var bytes = Encoding.UTF8.GetBytes(html);
    return Raw($"HTTP/1.1 206 Partial Content\r\nContent-Type: text/html\r\nContent-Range: bytes {start}-{start + bytes.Length - 1}/9000000\r\nContent-Length: {bytes.Length}\r\n\r\n", bytes);
}
var partial = await Service(_ => Range("<title>News</title><article><h1>Ferry enters service</h1><p>The first boat sails on Tuesday.</p></article><script>window.more = '"))
    .FetchAsync("http://news.public-site.net/large");
Check(partial.PageTitle == "Ferry enters service" && partial.ArticleText!.Contains("first boat sails"), "an intact article within a bounded initial range is usable"); passed++;
// Some sites ignore Range. The reader can keep an already closed story but must not depend on the missing tail.
var firstStory = "<article><h1>Ferry enters service</h1><p>The first boat sails on Tuesday.</p></article><script>";
var padding = new string(' ', WebSourceService.MaximumResponseBytes);
foreach (var chunked in new[] { false, true })
{
    var ignoredRange = await Service(_ => Reply(firstStory + padding, chunked: chunked)).FetchAsync("http://news.public-site.net/large");
    Check(ignoredRange.ArticleText == "Ferry enters service\nThe first boat sails on Tuesday.", "complete story when a publisher ignores the bounded range"); passed++;
}
await Expect(Service(_ => Reply("<article><p>Service will resume unless" + padding + " the pier closes.</p></article>")), WebFetchOutcome.TooLarge);
await Expect(Service(_ => Range("<article><p>Service will resume unless")), WebFetchOutcome.TooLarge);
await Expect(Service(_ => Range("<article><p>Service will resume.</p><script>var example='</article>';")), WebFetchOutcome.TooLarge);
await Expect(Service(_ => Range("<article>unrelated later bytes</article>", 900)), WebFetchOutcome.InvalidContent);
await Expect(Service(_ => Reply("<title>Just a moment...</title><main>Enable JavaScript and cookies to continue</main>")), WebFetchOutcome.InvalidContent);
// The public constructor offers no transport/resolver/proxy/certificate bypass.
Check(typeof(WebSourceService).GetConstructors().Single().GetParameters().Length == 0, "no public safety bypass");
foreach (var host in new[] { "localhost", "metadata.google.internal", "thing.local", "one", "127.0.0.1", "127.1", "2130706433", "0x7f000001", "0177.0.0.1", "10.0.0.1", "172.16.0.1", "192.168.0.1", "0.0.0.0", "100.100.100.200", "169.254.169.254", "168.63.129.16", "192.0.0.8", "192.0.2.1", "198.18.0.1", "198.51.100.1", "203.0.113.1", "224.0.0.1", "255.255.255.255", "[::1]", "[::]", "[fc00::1]", "[fe80::1]", "[ff02::1]", "[::ffff:127.0.0.1]", "[64:ff9b::a00:1]", "[2002:0808:0808::1]", "[2001:db8::1]" })
    await Expect(Service(_ => throw new Exception("must not connect")), WebFetchOutcome.UnsafeDestination, $"http://{host}/");
foreach (var url in new[] { "file:///etc/passwd", "ftp://public-site.net/a", "http://user:secret@public-site.net/a", "http://public-site.net:8080/a", "https://public-site.net:80/a" })
    await Expect(Service(_ => throw new Exception("must not connect")), WebFetchOutcome.UnsafeDestination, url);
await Expect(Service(_ => throw new Exception("must not connect")), WebFetchOutcome.InvalidUrl, "not a url");
await Expect(Service(_ => throw new Exception("must not connect"), (_, _) => Task.FromResult(new[] { publicIp, IPAddress.Loopback })), WebFetchOutcome.UnsafeDestination);
await Expect(Service(_ => throw new Exception("must not connect"), (_, _) => Task.FromResult(Array.Empty<IPAddress>())), WebFetchOutcome.UnsafeDestination);
var resolutions = 0;
await Expect(Service(_ => Reply("pinned", "text/plain"), (_, _) => Task.FromResult(++resolutions == 1 ? new[] { publicIp } : new[] { IPAddress.Loopback })), WebFetchOutcome.Success);
Check(resolutions == 1, "no second DNS lookup between validation and connection");
foreach (var location in new[] { "http://127.0.0.1/secret", "http://169.254.169.254/", "file:///etc/passwd", "http://public-site.net:3306/", "http://user:secret@news.public-site.net/" })
    await Expect(Service(_ => Redirect(location)), WebFetchOutcome.UnsafeDestination);
await Expect(Service(i => i < 5 ? Redirect("/hop" + i) : Reply("five redirects allowed", "text/plain")), WebFetchOutcome.Success);
await Expect(Service(_ => Redirect("/loop")), WebFetchOutcome.RedirectLimit);
var redirectDns = 0;
await Expect(Service(_ => Redirect("http://another.public-site.net/a"), (_, _) => Task.FromResult(++redirectDns == 1 ? new[] { publicIp } : new[] { IPAddress.Parse("10.0.0.1") })), WebFetchOutcome.UnsafeDestination);
var moved = await Service(i => i == 0 ? Redirect("/final") : Reply("text", "text/plain")).FetchAsync("http://news.public-site.net/start");
Check(moved.SourceUrl!.AbsolutePath == "/final" && moved.OriginalUrl.EndsWith("/start"), "original and effective source identities"); passed++;
await Expect(Service(_ => Raw("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 5242881\r\n\r\n")), WebFetchOutcome.TooLarge);
await Expect(Service(_ => Reply(new string('a', WebSourceService.MaximumResponseBytes + 1), "text/plain", chunked: true)), WebFetchOutcome.TooLarge);
await Expect(Service(_ => Reply(new string('a', WebSourceService.MaximumResponseBytes), "text/plain")), WebFetchOutcome.Success);
foreach (var coding in new[] { "gzip", "br", "deflate" })
{
    await Expect(Service(_ => Compressed(new string('a', WebSourceService.MaximumResponseBytes + 1), coding)), WebFetchOutcome.TooLarge);
    await Expect(Service(_ => Compressed("readable compressed text", coding)), WebFetchOutcome.Success);
}
await Expect(Service(_ => Raw("HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Encoding: gzip\r\nContent-Length: 4\r\n\r\nbork")), WebFetchOutcome.InvalidContent);
await Expect(Service(_ => Reply("x", "application/octet-stream")), WebFetchOutcome.UnsupportedContent);
await Expect(Service(_ => Reply("x", "text/html; charset=madeup")), WebFetchOutcome.InvalidContent);
await Expect(Service(_ => Reply("x", "text/html; charset=utf-7")), WebFetchOutcome.InvalidContent);
await Expect(Service(_ => Reply("<script>secret</script>", "text/html")), WebFetchOutcome.InvalidContent);
await Expect(Service(_ => Raw("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 1\r\n\r\n", [255])), WebFetchOutcome.InvalidContent);
await Expect(Service(_ => Raw("HTTP/1.1 500 Oops\r\nContent-Length: 0\r\n\r\n")), WebFetchOutcome.HttpFailure);
await Expect(Service(_ => Raw("not http")), WebFetchOutcome.NetworkFailure);
await Expect(Service(_ => new HangingStream(), timeout: TimeSpan.FromMilliseconds(60)), WebFetchOutcome.Timeout);
await Expect(Service(_ => Reply("never"), async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return []; }, TimeSpan.FromMilliseconds(60)), WebFetchOutcome.Timeout);
using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(60)))
    await Expect(Service(_ => new HangingStream()), WebFetchOutcome.Cancelled, ct: cancel.Token);
// One deadline spans repeated DNS resolutions/redirects rather than restarting per hop.
await Expect(Service(_ => Redirect("/next"), async (_, ct) => { await Task.Delay(35, ct); return [publicIp]; }, TimeSpan.FromMilliseconds(80)), WebFetchOutcome.Timeout);
await Expect(Service(_ => new BodyHangingStream(), timeout: TimeSpan.FromMilliseconds(60)), WebFetchOutcome.Timeout);
using (var bodyCancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(60)))
    await Expect(Service(_ => new BodyHangingStream()), WebFetchOutcome.Cancelled, ct: bodyCancel.Token);
using (var cancel = new CancellationTokenSource())
{
    cancel.Cancel();
    await Expect(Service(_ => throw new Exception("must not connect")), WebFetchOutcome.Cancelled, ct: cancel.Token);
}
// Real TLS handshake using an untrusted self-signed cert: the production handler must reject it.
using (var rsa = RSA.Create(2048))
using (var cert = new CertificateRequest("CN=wrong.public-site.net", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)))
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var server = Task.Run(async () =>
    {
        using var peer = await listener.AcceptTcpClientAsync(cancellation.Token);
        using var tls = new SslStream(peer.GetStream());
        try { await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, cancellation.Token); }
        catch (Exception ex) when (ex is AuthenticationException or IOException) { }
    });
    var tlsService = new WebSourceService(Resolve, async (_, _, ct) =>
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        return new NetworkStream(socket, true);
    }, TimeSpan.FromSeconds(4));
    await Expect(tlsService, WebFetchOutcome.NetworkFailure, "https://news.public-site.net/");
    await server;
}
Console.WriteLine($"PASS: {passed} webpage acquisition cases, production destination/redirect/HTTP/TLS handler exercised; no public internet requests.");

static void Check(bool value, string description) { if (!value) throw new InvalidOperationException(description); }
static Stream Raw(string headers, byte[]? bytes = null) => new ResponseStream(Encoding.ASCII.GetBytes(headers).Concat(bytes ?? []).ToArray());
static Stream Redirect(string destination) => Raw($"HTTP/1.1 302 Found\r\nLocation: {destination}\r\nContent-Length: 0\r\n\r\n");
static Stream Reply(string text, string media = "text/html", bool chunked = false)
{
    var bytes = Encoding.UTF8.GetBytes(text);
    return chunked ? Raw($"HTTP/1.1 200 OK\r\nContent-Type: {media}\r\nTransfer-Encoding: chunked\r\n\r\n{bytes.Length:x}\r\n", bytes.Concat("\r\n0\r\n\r\n"u8.ToArray()).ToArray())
        : Raw($"HTTP/1.1 200 OK\r\nContent-Type: {media}\r\nContent-Length: {bytes.Length}\r\n\r\n", bytes);
}
static Stream Compressed(string text, string coding)
{
    using var target = new MemoryStream();
    using (Stream compressor = coding switch { "gzip" => new GZipStream(target, CompressionLevel.Fastest, true), "br" => new BrotliStream(target, CompressionLevel.Fastest, true), _ => new ZLibStream(target, CompressionLevel.Fastest, true) })
        compressor.Write(Encoding.UTF8.GetBytes(text));
    return Raw($"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Encoding: {coding}\r\nContent-Length: {target.Length}\r\n\r\n", target.ToArray());
}
class ResponseStream(byte[] response) : Stream
{
    private readonly MemoryStream input = new(response);
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => input.ReadAsync(buffer, cancellationToken);
    public override void Write(byte[] buffer, int offset, int count) { }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
sealed class HangingStream() : ResponseStream([])
{
    private readonly CancellationTokenSource disposed = new();
    protected override void Dispose(bool disposing) { disposed.Cancel(); base.Dispose(disposing); }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    { using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposed.Token); await Task.Delay(Timeout.Infinite, linked.Token); return 0; }
}

sealed class BodyHangingStream() : ResponseStream("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 20\r\n\r\n"u8.ToArray())
{
    private readonly CancellationTokenSource disposed = new();
    protected override void Dispose(bool disposing) { disposed.Cancel(); base.Dispose(disposing); }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var count = await base.ReadAsync(buffer, cancellationToken);
        if (count > 0) return count;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposed.Token);
        await Task.Delay(Timeout.Infinite, linked.Token); return 0;
    }
}
