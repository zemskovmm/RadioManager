using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using RadioManager.Backend;
using RadioManager.Storage;
using RadioManager.Telegram;
using RadioManager.Web;

internal static class CloudHostTests
{
    // Entry point for the isolated Azurite fixture, not a production configuration switch.
    public static async Task RunAsync()
    {
        var connection = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_STORAGE")
            ?? throw new InvalidOperationException("Run cloud-host tests through the isolated Azure Storage fixture.");
        var name = "web-" + Guid.NewGuid().ToString("N")[..20];
        var records = new BlobContainerClient(connection, "records");
        var workspace = AzureWorkspace.FromConnectionString(connection, name, "radiomanagertests");
        await workspace.InitializeAsync();
        var keys = new BlobContainerClient(connection, "keys");
        await keys.CreateIfNotExistsAsync(PublicAccessType.None);
        var keyBlob = keys.GetBlobClient(name + ".xml");
        const string origin = "https://radio.example.test";
        const string webhookSecret = "controlled_webhook_secret";
        const string approved = "{\"sub\":\"cloud-user\",\"email\":\"team@example.test\",\"email_verified\":true,\"name\":\"Cloud Presenter\"}";
        var config = new Dictionary<string, string?>
        {
            ["RadioManager__StorageMode"] = "Azure", ["RadioManager__HostingMode"] = "AzureContainerApps",
            ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true", // An external default cannot bypass explicit ingress policy.
            ["RadioManager__PublicOrigin"] = origin,
            ["Google__ClientId"] = "controlled-cloud-client", ["Google__ClientSecret"] = "controlled-cloud-secret",
            ["Google__ApprovedEmails__0"] = "team@example.test",
            ["RADIOMANAGER_TELEGRAM_BOT_ID"] = "12345", ["RADIOMANAGER_TELEGRAM_USERNAME"] = "radio_test_bot",
            ["RADIOMANAGER_TELEGRAM_USERS"] = "{\"42\":\"presenter\"}",
            ["RADIOMANAGER_TELEGRAM_WEBHOOK_SECRET"] = webhookSecret,
            // Production Azure clients must remain lazy and be replaced in test DI, never by a runtime emulator flag.
            ["RADIOMANAGER_STORAGE_ACCOUNT"] = "", ["RADIOMANAGER_WORKSPACE"] = name,
            ["RADIOMANAGER_TELEGRAM_TOKEN"] = ""
        };
        var saved = config.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        var checks = 0;
        void Check(bool condition, string label) { if (!condition) throw new Exception("FAILED cloud host: " + label); checks++; }
        var cookies = new CookieContainer();
        try
        {
            foreach (var pair in config) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            var settings = new ConfigurationBuilder().AddInMemoryCollection(config.ToDictionary(p => p.Key.Replace("__", ":"), p => p.Value)).Build();
            Check(PrivateSettings.Read(settings).AzureContainerApps, "explicit managed ingress selected");
            foreach (var key in new[] { "RadioManager:StorageMode", "RadioManager:HostingMode" })
            {
                var previous = settings[key]; settings[key] = "unknown";
                try { PrivateSettings.Read(settings); throw new Exception("FAILED invalid mode accepted"); }
                catch (InvalidOperationException) { checks++; }
                settings[key] = previous;
            }
            var imageBytes = Encoding.UTF8.GetBytes("retained private fixture");
            var topic = (await new CloudTopicService(workspace).CreateAsync(new("Cloud original", "Cloud topic", "", "Fixture",
                Attachments: [new("private.txt", "text/plain", AttachmentKind.Attachment, new MemoryStream(imageBytes))]))).Topic;
            var attachmentPath = $"/topics/{topic.Id}/attachments/{topic.Attachments.Single().Id}";
            await using (var factory = new CloudFactory(workspace, keyBlob))
            using (var client = factory.CreateClient(new() { BaseAddress = new Uri(origin), AllowAutoRedirect = false, HandleCookies = false }))
            {
                async Task<HttpResponseMessage> Send(string path, HttpMethod? method = null, HttpContent? content = null,
                    string? proto = "https", string peer = "100.100.1.23", bool authenticated = true, string? secret = null)
                {
                    using var request = Request(path, method, content, proto, peer);
                    if (authenticated) request.Headers.TryAddWithoutValidation("Cookie", cookies.GetCookieHeader(new Uri(new Uri(origin), path.StartsWith('/') ? path : new Uri(path).PathAndQuery)));
                    if (secret is not null) request.Headers.TryAddWithoutValidation("X-Telegram-Bot-Api-Secret-Token", secret);
                    var response = await client.SendAsync(request);
                    if (response.Headers.TryGetValues("Set-Cookie", out var values))
                        foreach (var cookie in values) cookies.SetCookies(new Uri(origin), cookie);
                    return response;
                }
                async Task<HttpResponseMessage> Login(string identity)
                {
                    factory.Transport.Identity = identity;
                    using var challenge = await Send("/auth/sign-in");
                    Check(challenge.StatusCode == HttpStatusCode.Redirect && challenge.Headers.Location?.Host == "accounts.google.com", "real Google challenge behind HTTP ingress");
                    var query = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query);
                    Check(query["redirect_uri"].ToString() == origin + "/signin-google", "OAuth callback retains exact public HTTPS origin");
                    return await Send("/signin-google?code=controlled-code&state=" + Uri.EscapeDataString(query["state"].ToString()));
                }
                foreach (var peer in new[] { "100.100.1.23", "::ffff:100.100.1.23", "10.1.2.3", "203.0.113.1", "2001:db8::1" })
                {
                    using var landing = await Send("/auth/signed-out", peer: peer, authenticated: false);
                    Check(landing.StatusCode == HttpStatusCode.OK && (await landing.Content.ReadAsStringAsync()).Contains("Sign in with Google"),
                        $"signed-out landing through managed ingress from {peer}: {(int)landing.StatusCode}");
                }
                using (var landing = await Send("/", authenticated: false))
                    Check(landing.StatusCode == HttpStatusCode.Redirect && landing.Headers.Location?.OriginalString == "/episodes"
                        && landing.Headers.CacheControl?.NoStore == true, "plain anonymous GET redirects locally to the episode reader without OAuth");
                foreach (var path in new[] { $"/?topic={topic.Id:D}", "/settings/team-access", "/console.css", "/_framework/blazor.web.js", attachmentPath, "/_blazor/negotiate?negotiateVersion=1" })
                {
                    using var denied = await Send(path, path.Contains("negotiate") ? HttpMethod.Post : null, authenticated: false);
                    Check(denied.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized && denied.Headers.Location?.OriginalString != "/episodes", "anonymous private boundary " + path);
                }
                var publicEdition = await PublicEpisodeHostTests.RunAsync(workspace, topic, (path, method) => Send(path, method, authenticated: false), Check);
                await PublicBodyTests.RunAsync(workspace);
                foreach (var proto in new string?[] { null, "", "http", "https,http", "https,https", "HTTPS", " https" })
                    Check((await Send("/auth/sign-in", proto: proto)).StatusCode == HttpStatusCode.BadRequest, "invalid/missing forwarded protocol rejected");
                Check((await Send("https://evil.example.test/auth/sign-in")).StatusCode == HttpStatusCode.BadRequest, "untrusted Host rejected");
                Check((await Send(origin + ":8443/auth/sign-in")).StatusCode == HttpStatusCode.BadRequest, "unconfigured authority port rejected");
                using (var request = Request("/auth/sign-in"))
                {
                    request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
                    Check((await client.SendAsync(request)).StatusCode == HttpStatusCode.BadRequest, "multiple forwarded protocol fields rejected");
                }
                var forwarded = await factory.Server.SendAsync(context =>
                {
                    context.Request.Path = "/auth/sign-in";
                    context.Request.Host = new("radio.example.test");
                    context.Request.Headers["X-Test-Proxy-Peer"] = "100.100.1.23";
                    context.Request.Headers["X-Forwarded-Proto"] = "https";
                    context.Request.Headers["X-Forwarded-Host"] = "other.example.test";
                    context.Request.Headers["X-Forwarded-For"] = "203.0.113.1";
                });
                Check(forwarded.Connection.RemoteIpAddress?.ToString() == "100.100.1.23"
                    && QueryHelpers.ParseQuery(new Uri(forwarded.Response.Headers.Location.ToString()).Query)["redirect_uri"].ToString() == origin + "/signin-google",
                    "forwarded host and client IP do not replace the authority or connection peer");
                foreach (var identity in new[] { approved.Replace("team@example.test", "outsider@example.test"), approved.Replace("true", "false") })
                {
                    using var denied = await Login(identity);
                    Check(denied.Headers.Location?.OriginalString == "/auth/denied" && (await Send("/")).StatusCode == HttpStatusCode.Redirect, "Google verified allowlist preserved in cloud mode");
                }
                using var callback = await Login(approved);
                var cookie = callback.Headers.GetValues("Set-Cookie").Single(x => x.StartsWith("__Host-RadioManager="));
                Check(cookie.Contains("secure", StringComparison.OrdinalIgnoreCase) && cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase)
                    && cookie.Contains("samesite=lax", StringComparison.OrdinalIgnoreCase), "secure real authentication cookie on forwarded HTTPS");
                var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme);
                Check(options.ExpireTimeSpan == TimeSpan.FromHours(8) && !options.SlidingExpiration, "bounded eight-hour session preserved");
                using var page = await Send("/"); var html = await page.Content.ReadAsStringAsync();
                Check(page.StatusCode == HttpStatusCode.OK && html.Contains("team@example.test") && html.Contains("Cloud Presenter"), "approved cookie renders the Azure-backed console");
                var editionPath = $"/episodes/{publicEdition:D}";
                using (var memberRead = await Send(editionPath))
                using (var visitorRead = await Send(editionPath, authenticated: false))
                    Check(memberRead.StatusCode == HttpStatusCode.OK && await memberRead.Content.ReadAsStringAsync() == await visitorRead.Content.ReadAsStringAsync(), "the public representation is identical with or without a presenter cookie");
                await PublicEpisodeHostTests.CheckReadOnly((path, method) => Send(path, method), editionPath, Check);
                Check(!html.Contains("controlled-cloud-secret") && !html.Contains("access_token"), "no provider credentials in presenter page");
                foreach (var path in new[] { "/console.css", "/_framework/blazor.web.js" })
                    Check((await Send(path)).StatusCode == HttpStatusCode.OK, "private Production asset served after login");
                using var attachment = await Send(attachmentPath);
                Check(attachment.StatusCode == HttpStatusCode.OK && (await attachment.Content.ReadAsByteArrayAsync()).SequenceEqual(imageBytes), "private attachment endpoint reads real Blob bytes");
                Check((await Send("/_blazor/negotiate?negotiateVersion=1", HttpMethod.Post)).StatusCode == HttpStatusCode.OK, "authenticated interactive negotiation behind ingress");
                Check((await Send("/auth/sign-out", HttpMethod.Post, new FormUrlEncodedContent([]))).StatusCode == HttpStatusCode.BadRequest, "antiforgery remains mandatory");
                var csrf = WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value);
                Check(csrf.Length > 0, "secure antiforgery token generated over trusted ingress");
                // Keep the session for a fresh-host read, then exercise real antiforgery signout there.
                var webhook = "/telegram/webhook";
                const string payload = "{\"update_id\":17,\"message\":{\"message_id\":1,\"chat\":{\"id\":42,\"type\":\"private\"},\"from\":{\"id\":42,\"is_bot\":false},\"text\":\"A durable lead\"}}";
                foreach (var secret in new string?[] { null, "wrong" })
                    Check((await Send(webhook, HttpMethod.Post, new StringContent(payload), authenticated: false, secret: secret)).StatusCode == HttpStatusCode.Unauthorized, "webhook independently requires its secret");
                Check(!(await workspace.ReadAsync()).Keys("telegram-update:").Any(), "invalid secret commits nothing");
                Check((await Send(webhook, HttpMethod.Post, new StringContent(payload), authenticated: false, secret: webhookSecret)).StatusCode == HttpStatusCode.OK, "anonymous-to-Google webhook durably accepts authorized Telegram update");
                var accepted = (await (await workspace.ReadAsync()).ListAsync<CloudTelegramUpdate>("telegram-update:")).Single();
                Check(accepted.BotId == 12345 && accepted.UpdateId == 17 && accepted.Payload == payload, "200 follows exact payload readback from real Table/Blob storage");
                Check((await Send(webhook, HttpMethod.Post, new StringContent(payload), authenticated: false, secret: webhookSecret)).StatusCode == HttpStatusCode.OK
                    && (await (await workspace.ReadAsync()).ListAsync<CloudTelegramUpdate>("telegram-update:")).Count == 1, "duplicate webhook identity retains one durable update");
                Check((await Send(webhook, HttpMethod.Post, new StringContent("{}"), authenticated: false, secret: webhookSecret)).StatusCode == HttpStatusCode.BadRequest, "malformed webhook is not accepted");
                Check((await Send(webhook, HttpMethod.Post, new ByteArrayContent(new byte[TelegramWebhookAcceptance.MaxBodyBytes + 1]), authenticated: false, secret: webhookSecret)).StatusCode == HttpStatusCode.RequestEntityTooLarge, "webhook body is capped");
                const string teamPath = "/settings/team-access";
                var teamPage = await Send(teamPath);
                var teamMarkup = await teamPage.Content.ReadAsStringAsync();
                var teamToken = WebUtility.HtmlDecode(Regex.Match(teamMarkup, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value);
                Check(teamPage.StatusCode == HttpStatusCode.OK && teamToken.Length > 0 && teamMarkup.Contains("User ID 42"), "cloud settings list seeded Telegram access and supply antiforgery");
                async Task EditTelegram(string operation, string id, string? name = null)
                {
                    var form = new Dictionary<string, string>
                    {
                        ["__RequestVerificationToken"] = teamToken, ["channel"] = "telegram", ["operation"] = operation, ["identifier"] = id
                    };
                    if (name is not null) form["internalName"] = name;
                    using var result = await Send(teamPath, HttpMethod.Post, new FormUrlEncodedContent(form));
                    Check(result.StatusCode == HttpStatusCode.Redirect && result.Headers.Location?.OriginalString == teamPath + "?updated=1",
                        "approved web member can " + operation + " Telegram access through real cloud settings POST");
                }
                var newSender = payload.Replace("\"update_id\":17", "\"update_id\":18").Replace(":42", ":43");
                var removedSender = payload.Replace("\"update_id\":17", "\"update_id\":19");
                async Task Deliver(string json) => Check((await Send(webhook, HttpMethod.Post, new StringContent(json), authenticated: false, secret: webhookSecret)).StatusCode == HttpStatusCode.OK, "configured webhook safely acknowledges delivery");
                await Deliver(newSender);
                Check((await (await workspace.ReadAsync()).ListAsync<CloudTelegramUpdate>("telegram-update:")).Count == 1, "unknown Telegram sender commits nothing");
                await EditTelegram("grant", "43", "new-presenter");
                await Deliver(newSender);
                Check((await (await workspace.ReadAsync()).ListAsync<CloudTelegramUpdate>("telegram-update:")).Any(u => u.UpdateId == 18), "settings grant allows the next delivery without restart");
                await EditTelegram("revoke", "42");
                await Deliver(removedSender);
                Check(!(await (await workspace.ReadAsync()).ListAsync<CloudTelegramUpdate>("telegram-update:")).Any(u => u.UpdateId == 19), "settings revocation blocks the next delivery without restart");
                Check((await keyBlob.ExistsAsync()).Value && (await keyBlob.DownloadContentAsync()).Value.Content.ToString().Contains("<key"), "official DataProtection extension persisted real Blob key ring");
            }
            // First host is disposed; no shared in-memory DataProtection provider can reopen this cookie.
            await using (var restarted = new CloudFactory(workspace, keyBlob))
            using (var client = restarted.CreateClient(new() { BaseAddress = new Uri(origin), AllowAutoRedirect = false, HandleCookies = false }))
            {
                using var request = Request("/"); request.Headers.TryAddWithoutValidation("Cookie", cookies.GetCookieHeader(new Uri(origin)));
                using var response = await client.SendAsync(request); var html = await response.Content.ReadAsStringAsync();
                Check(response.StatusCode == HttpStatusCode.OK && html.Contains("Cloud Presenter"), "fresh host reopens real Google cookie using durable Blob key ring");
                if (response.Headers.TryGetValues("Set-Cookie", out var values)) foreach (var cookie in values) cookies.SetCookies(new Uri(origin), cookie);
                using (var teamRequest = Request("/settings/team-access"))
                {
                    teamRequest.Headers.TryAddWithoutValidation("Cookie", cookies.GetCookieHeader(new Uri(origin)));
                    using var team = await client.SendAsync(teamRequest);
                    var markup = await team.Content.ReadAsStringAsync();
                    Check(team.StatusCode == HttpStatusCode.OK && markup.Contains("new-presenter") && !markup.Contains("User ID 42"),
                        "fresh host lists persisted grants and revocations, not just bootstrap configuration");
                }
                var csrf = WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value);
                using var signout = Request("/auth/sign-out", HttpMethod.Post, new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = csrf }));
                signout.Headers.TryAddWithoutValidation("Cookie", cookies.GetCookieHeader(new Uri(origin)));
                Check((await client.SendAsync(signout)).StatusCode == HttpStatusCode.Redirect, "real antiforgery signout succeeds behind ingress after restart");
            }
            await using (var unavailable = new CloudFactory(workspace, keyBlob, failAcceptance: true))
            using (var client = unavailable.CreateClient(new() { BaseAddress = new Uri(origin), AllowAutoRedirect = false }))
            {
                using var request = Request("/telegram/webhook", HttpMethod.Post, new StringContent("{\"update_id\":18}"));
                request.Headers.TryAddWithoutValidation("X-Telegram-Bot-Api-Secret-Token", webhookSecret);
                using var response = await client.SendAsync(request);
                Check(response.StatusCode == HttpStatusCode.ServiceUnavailable && !(await response.Content.ReadAsStringAsync()).Contains("private-storage-detail"), "unavailable acceptance returns safe retryable 503, never 200");
            }
            var missingName = "web-" + Guid.NewGuid().ToString("N")[..20];
            var missingWorkspace = AzureWorkspace.FromConnectionString(connection, missingName, "radiomanagertests");
            await using (var missing = new CloudFactory(missingWorkspace, keyBlob))
            {
                var rejected = false;
                var previousExitCode = Environment.ExitCode;
                try { using var client = missing.CreateClient(new() { BaseAddress = new Uri(origin), AllowAutoRedirect = false }); }
                catch (InvalidOperationException) { rejected = true; }
                finally { Environment.ExitCode = previousExitCode; } // Entry point marks an expected startup rejection as failure.
                Check(rejected && !(await records.GetBlobClient(missingName + "/head.json").ExistsAsync()).Value,
                    "readiness rejects missing workspace without initializing or repairing it");
            }

            Environment.SetEnvironmentVariable("RadioManager__HostingMode", "DirectTls");
            await using (var direct = new CloudFactory(workspace, keyBlob))
            using (var client = direct.CreateClient(new() { BaseAddress = new Uri(origin), AllowAutoRedirect = false }))
            {
                using var spoofed = Request("/auth/sign-in");
                Check((await client.SendAsync(spoofed)).StatusCode == HttpStatusCode.BadRequest,
                    "outside explicit ACA mode a forwarded HTTPS header cannot upgrade HTTP");

                using var tls = Request(origin + "/auth/sign-in", proto: "http", peer: "203.0.113.1");
                using var response = await client.SendAsync(tls);
                Check(response.StatusCode == HttpStatusCode.Redirect && QueryHelpers.ParseQuery(response.Headers.Location!.Query)["redirect_uri"].ToString() == origin + "/signin-google",
                    "direct TLS ignores all forwarded scheme and peer claims");
            }
            Console.WriteLine($"PASS: {checks} cloud-host checks; real Azure Storage SDK against isolated storage, real Google handler/cookies and Blob key-ring restart. No live identity/provider calls or production authentication bypass.");
        }
        finally { foreach (var pair in saved) Environment.SetEnvironmentVariable(pair.Key, pair.Value); }
    }

    private static HttpRequestMessage Request(string path, HttpMethod? method = null, HttpContent? content = null, string? proto = "https", string peer = "10.1.2.3")
    {
        if (path.StartsWith('/')) path = "http://radio.example.test" + path;
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, path) { Content = content };
        request.Headers.TryAddWithoutValidation("X-Test-Proxy-Peer", peer);
        if (proto is not null) request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", proto);
        return request;
    }

    private sealed class CloudFactory(AzureWorkspace workspace, BlobClient keys, bool failAcceptance = false) : WebApplicationFactory<WebHostMarker>
    {
        public GoogleTransport Transport { get; } = new();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Production);
            builder.UseContentRoot(Path.GetFullPath("src/RadioManager.Web"));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<AzureWorkspace>(); services.AddSingleton(workspace);
                services.RemoveAll<BlobClient>(); services.AddSingleton(keys);
                if (failAcceptance) { services.RemoveAll<ITelegramUpdateAcceptor>(); services.AddSingleton<ITelegramUpdateAcceptor, UnavailableAcceptor>(); }
                services.AddSingleton<IStartupFilter, ProxyPeerFilter>();
                services.PostConfigure<GoogleOptions>(GoogleDefaults.AuthenticationScheme, o => o.Backchannel = new HttpClient(Transport));
            });
        }
    }
    // The test host supplies the actual connection peer before production middleware. This filter is never shipped.
    private sealed class ProxyPeerFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, continuation) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers["X-Test-Proxy-Peer"].ToString());
                await continuation();
            });
            next(app);
        };
    }
    private sealed class UnavailableAcceptor : ITelegramUpdateAcceptor
    {
        public Task AcceptAsync(long botId, long updateId, string payload, CancellationToken ct) => throw new IOException("private-storage-detail");
    }
}