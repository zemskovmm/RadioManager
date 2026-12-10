using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using RadioManager.Storage;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using RadioManager.Backend;
using RadioManager.Web;

if (args is ["--card-source"] or ["--cloud-console"]) await CardSourceTests.RunAsync();
if (args is ["--card-source"]) return;
if (args is ["--cloud-console"]) { await CloudConsoleTests.RunAsync(); return; }
if (args is ["--cloud"]) { await CloudHostTests.RunAsync(); }
else if (args is not ([] or ["--secured-host"])) throw new ArgumentException("Use --secured-host, --cloud, --cloud-console or --card-source.");

// This suite starts its own direct-TLS host independently of the ingress and browser fixtures.
var connection = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_STORAGE")
    ?? throw new InvalidOperationException("Run secured-host checks through the isolated Storage fixture.");
var name = "auth-" + Guid.NewGuid().ToString("N")[..20];
var workspace = AzureWorkspace.FromConnectionString(connection, name, "radiomanagertests");
await workspace.InitializeAsync();
var keys = new BlobContainerClient(connection, "keys");
await keys.CreateIfNotExistsAsync();
var keyBlob = keys.GetBlobClient(name + ".xml");
var config = new Dictionary<string, string?>
{
    ["Google__ClientId"] = "simulated-client", ["Google__ClientSecret"] = "simulated-secret",
    ["Google__ApprovedEmails__0"] = "team@example.test", ["RadioManager__StorageMode"] = "Azure",
    ["RadioManager__HostingMode"] = "DirectTls", ["RadioManager__PublicOrigin"] = "https://localhost",
    ["RADIOMANAGER_TELEGRAM_BOT_ID"] = "12345", ["RADIOMANAGER_TELEGRAM_USERNAME"] = "radio_test_bot",
    ["RADIOMANAGER_TELEGRAM_USERS"] = "{\"42\":\"presenter\"}", ["RADIOMANAGER_TELEGRAM_WEBHOOK_SECRET"] = "controlled_webhook_secret",
    ["RADIOMANAGER_EMBEDDING_ENABLED"] = "false"
};
var saved = config.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
foreach (var pair in config) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
var assertions = 0;
void Check(bool condition, string label) { if (!condition) throw new Exception(label); assertions++; }
try
{
    // Missing/invalid required config fails before a listener or authentication is available.
    var valid = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(config.ToDictionary(p => p.Key.Replace("__", ":"), p => p.Value)).Build();
    foreach (var key in new[] { "Google:ClientId", "Google:ClientSecret", "Google:ApprovedEmails:0", "RadioManager:PublicOrigin" })
    {
        var old = valid[key]; valid[key] = "";
        try { PrivateSettings.Read(valid); throw new Exception("missing config accepted: " + key); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { assertions++; }
        valid[key] = old;
    }
    foreach (var origin in new[] { "http://localhost", "https://localhost/path", "https://user@localhost", "https://localhost/?x=1" })
    {
        valid["RadioManager:PublicOrigin"] = origin;
        try { PrivateSettings.Read(valid); throw new Exception("unsafe origin accepted"); } catch (InvalidOperationException) { assertions++; }
    }
    valid["RadioManager:PublicOrigin"] = "https://localhost";
    foreach (var malformed in new[] { null, "{}", "[]", "{\"42\":\"bad name\"}", "{\"42\":\"one\",\"42\":\"two\"}" })
    {
        try { PrivateSettings.ReadTelegramSeed(malformed, optional: false); throw new Exception("invalid cloud Telegram seed accepted"); }
        catch (InvalidOperationException) { assertions++; }
    }
    var teamAccess = new ControlledTeamAccess();
    await using var factory = new HostFactory(workspace, keyBlob, teamAccess);
    var transport = factory.Transport;
    var cookies = new CookieContainer();
    using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
    async Task<HttpResponseMessage> Send(string path, HttpMethod? method = null, HttpContent? content = null, string? encoding = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path) { Content = content };
        request.Headers.TryAddWithoutValidation("Cookie", cookies.GetCookieHeader(new Uri(client.BaseAddress!, path)));
        if (encoding is not null) request.Headers.AcceptEncoding.ParseAdd(encoding);
        var response = await client.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var values)) foreach (var cookie in values) cookies.SetCookies(new Uri("https://localhost"), cookie);
        return response;
    }
    async Task<HttpResponseMessage> Login(string json, string destination = "/")
    {
        transport.Identity = json;
        var challenge = await Send("/auth/sign-in?email=team@example.test&returnUrl=" + Uri.EscapeDataString(destination));
        Check(challenge.StatusCode == HttpStatusCode.Redirect && challenge.Headers.Location!.Host == "accounts.google.com", "actual Google challenge");
        var state = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query)["state"].ToString();
        return await Send("/signin-google?code=controlled-code&state=" + Uri.EscapeDataString(state));
    }
    const string approved = "{\"sub\":\"google-123\",\"email\":\"team@example.test\",\"email_verified\":true,\"name\":\"Team Presenter\"}";
    Check((await Send("/")).Headers.Location?.OriginalString == "/episodes", "a plain signed-out direct-TLS request lands on the public reader");
    var deepLink = $"/?topic={Guid.NewGuid():D}";
    foreach (var path in new[] { deepLink, "/settings/team-access", "/_blazor/negotiate?negotiateVersion=1", "/_blazor", "/console.css", "/_framework/blazor.web.js" })
    {
        var response = await Send(path, path.Contains("negotiate") ? HttpMethod.Post : null);
        Check(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized && response.Headers.Location?.OriginalString != "/episodes", "anonymous application/circuit blocked: " + path);
        if (path == deepLink) Check(QueryHelpers.ParseQuery(response.Headers.Location!.Query)["ReturnUrl"].ToString() == deepLink, "sign-in preserves the original topic deep link");
    }
    Check((await Send("/auth/denied")).StatusCode == HttpStatusCode.Forbidden, "anonymous denied page");
    Check((await Send("/auth/sign-out")).StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.Redirect, "no GET signout");
    Check((await Send("http://localhost/")).StatusCode == HttpStatusCode.BadRequest, "HTTP rejected");
    Check((await Send("http://localhost/episodes")).StatusCode == HttpStatusCode.BadRequest && (await Send("https://evil.test/episodes")).StatusCode == HttpStatusCode.BadRequest, "origin and TLS checks also protect visitor reads");
    Check((await Send("/", HttpMethod.Post)).Headers.Location?.OriginalString != "/episodes", "non-GET root never redirects to the reader");
    Check((await Send("https://evil.test/")).StatusCode == HttpStatusCode.BadRequest, "unconfigured host rejected");
    foreach (var identity in new[] {
        approved.Replace("team@example.test", "outsider@example.test"), "{}",
        approved.Replace("true", "false"), approved.Replace("true", "\"true\""), approved.Replace("google-123", ""),
        "{\"sub\":\"google-123\",\"email_verified\":true}", "{\"sub\":\"google-123\",\"email\":\"team@example.test\"}",
        approved.Replace("team@example.test", "Team <team@example.test>") })
    {
        var response = await Login(identity);
        Check(response.Headers.Location?.OriginalString == "/auth/denied", "rejected identity denied");
        Check((await Send("/")).StatusCode == HttpStatusCode.Redirect, "rejected identity no app cookie");
    }
    var broken = await Send("/signin-google?code=controlled-code&state=invalid");
    Check(broken.Headers.Location?.OriginalString == "/auth/denied", "invalid OAuth state denied");
    var uncorrelatedChallenge = await Send("/auth/sign-in");
    var uncorrelatedState = QueryHelpers.ParseQuery(uncorrelatedChallenge.Headers.Location!.Query)["state"].ToString();
    var uncorrelated = await client.GetAsync("/signin-google?code=controlled-code&state=" + Uri.EscapeDataString(uncorrelatedState));
    Check(uncorrelated.Headers.Location?.OriginalString == "/auth/denied", "state without correlation cookie denied");
    var callback = await Login(approved, "https://evil.test/steal");
    var appCookie = callback.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("__Host-RadioManager="));
    Check(appCookie.Contains("secure", StringComparison.OrdinalIgnoreCase) && appCookie.Contains("httponly", StringComparison.OrdinalIgnoreCase)
        && appCookie.Contains("samesite=lax", StringComparison.OrdinalIgnoreCase) && appCookie.Contains("path=/", StringComparison.OrdinalIgnoreCase)
        && !appCookie.Contains("domain=", StringComparison.OrdinalIgnoreCase), "secure host-only session cookie");
    Check(callback.Headers.Location?.OriginalString == "/", "external return rejected");
    var page = await Send("/");
    var html = await page.Content.ReadAsStringAsync();
    Check(page.StatusCode == HttpStatusCode.OK && html.Contains("team@example.test") && html.Contains("Team Presenter") && html.Contains("blazor.web.js"), "approved actual cookie renders server profile and Blazor");
    Check(!html.Contains("simulated-secret") && !html.Contains("access_token"), "no client credentials/tokens");
    Check(html.Contains("href=\"/settings/team-access\""), "Team access is linked from the signed-in console");
    Check((await Send("/_framework/blazor.web.js")).StatusCode == HttpStatusCode.OK, "Blazor browser script is served");
    foreach (var (path, mediaType) in new[] { ("/console.css", "text/css"), ("/_framework/blazor.web.js", "text/javascript") })
    {
        using var asset = await Send(path);
        Check(asset.StatusCode == HttpStatusCode.OK && asset.Content.Headers.ContentType?.MediaType == mediaType, "production asset and MIME type: " + path);
        var bytes = await asset.Content.ReadAsByteArrayAsync();
        Check(bytes.Length > 0, "production asset is not empty: " + path);
        if (path == "/console.css")
        {
            var source = await File.ReadAllBytesAsync("src/RadioManager.Web/wwwroot/console.css");
            Check(bytes.SequenceEqual(source), "production CSS matches source");
        }
        using var compressed = await Send(path, encoding: "gzip");
        Check(compressed.StatusCode == HttpStatusCode.OK && compressed.Content.Headers.ContentEncoding.Contains("gzip"), "production compressed asset: " + path);
        using var gzip = new System.IO.Compression.GZipStream(await compressed.Content.ReadAsStreamAsync(), System.IO.Compression.CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        await gzip.CopyToAsync(decoded);
        Check(bytes.SequenceEqual(decoded.ToArray()), "production compressed asset matches identity: " + path);
    }
    var negotiate = await Send("/_blazor/negotiate?negotiateVersion=1", HttpMethod.Post);
    Check(negotiate.StatusCode == HttpStatusCode.OK && (await negotiate.Content.ReadAsStringAsync()).Contains("connectionToken"), "approved interactive negotiation");
    teamAccess.Revoked = true;
    Check((await Send("/")).Headers.Location?.OriginalString == "/episodes" && (await Send("/episodes")).StatusCode == HttpStatusCode.OK, "a revoked cookie can still read the public edition but not the console");
    using (var revoked = await Send(deepLink))
        Check(revoked.StatusCode == HttpStatusCode.Redirect && revoked.Headers.Location?.AbsolutePath == "/auth/sign-in", "a revoked cookie does not grant private story access");
    Check((await Send("/_blazor/negotiate?negotiateVersion=1", HttpMethod.Post)).StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Redirect, "revoked interactive negotiation remains protected");
    teamAccess.Revoked = false;
    teamAccess.Unavailable = true;
    Check((await Send("/settings/team-access")).StatusCode == HttpStatusCode.Redirect, "a valid cookie cannot list members during a store outage");
    Check((await Send("/settings/team-access", HttpMethod.Post, new FormUrlEncodedContent([]))).StatusCode == HttpStatusCode.Redirect,
        "a valid cookie cannot reach a write during a store outage");
    Check((await Login(approved)).Headers.Location?.OriginalString == "/auth/denied", "verified seed member cannot sign in during a store outage");
    teamAccess.Unavailable = false;
    await using (var restartedHost = new HostFactory(workspace, keyBlob, teamAccess))
    using (var restartedClient = restartedHost.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false }))
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.TryAddWithoutValidation("Cookie", cookies.GetCookieHeader(new Uri("https://localhost")));
        var reopened = await restartedClient.SendAsync(request);
        Check(reopened.StatusCode == HttpStatusCode.OK, "persistent keys reopen cookie in a fresh host");
    }
    using (var forged = new HttpRequestMessage(HttpMethod.Get, "/"))
    {
        forged.Headers.TryAddWithoutValidation("Cookie", "__Host-RadioManager=forged");
        Check((await client.SendAsync(forged)).StatusCode == HttpStatusCode.Redirect, "tampered session cookie rejected");
    }
    var noToken = await Send("/auth/sign-out", HttpMethod.Post, new FormUrlEncodedContent([]));
    Check(noToken.StatusCode == HttpStatusCode.BadRequest, "signout requires antiforgery");
    Check((await Send("/")).StatusCode == HttpStatusCode.OK, "failed signout retains session");
    var token = System.Net.WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value);
    Check(token.Length > 0, "real rendered antiforgery token");
    var signedOut = await Send("/auth/sign-out", HttpMethod.Post, new FormUrlEncodedContent(new Dictionary<string,string> { ["__RequestVerificationToken"] = token }));
    Check(signedOut.StatusCode == HttpStatusCode.Redirect, "valid signout");
    Check((await Send("/")).StatusCode == HttpStatusCode.Redirect, "signed out app blocked");
    Check((await Send("/_blazor/negotiate?negotiateVersion=1", HttpMethod.Post)).StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized, "signed out circuit blocked");
    foreach (var destination in new[] { "//evil.test/", "/\\evil.test/", "/auth/sign-out", "/signin-google", "/\r\nLocation: evil", "https://evil.test", "javascript:alert(1)" })
    {
        var result = await Login(approved, destination);
        Check(result.Headers.Location?.OriginalString == "/", "safe callback destination: " + destination);
    }
    Check((await Login(approved, "/?tab=profile")).Headers.Location?.OriginalString == "/?tab=profile", "local callback destination retained");
    Check(transport.Calls > 0, "controlled backchannel exercised");
    Check(!typeof(WebHostSetup).Assembly.GetTypes().Any(t => t.Name.Contains("TestAuth")), "production assembly contains no test authentication");
    Console.WriteLine($"PASS: {assertions} secured-host checks; real Google handler and cookies with controlled token/user-info HTTP transport. Real isolated Storage readiness and Blob keys; controlled access-store outage and no live identity calls.");
}
finally
{
    foreach (var pair in saved) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
}
sealed class HostFactory(AzureWorkspace workspace, BlobClient keys, ITeamAccessStore teamAccess) : WebApplicationFactory<WebHostMarker>
{
    public GoogleTransport Transport { get; } = new();
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environments.Production);
        builder.UseContentRoot(Path.GetFullPath("src/RadioManager.Web"));
        builder.ConfigureServices(services =>
        {
            // Test binary only. Production never consults an environment flag or exposes a bypass.
            services.Replace(ServiceDescriptor.Singleton(workspace));
            services.Replace(ServiceDescriptor.Singleton(keys));
            services.Replace(ServiceDescriptor.Singleton(teamAccess));
            services.PostConfigure<GoogleOptions>(GoogleDefaults.AuthenticationScheme, o => o.Backchannel = new HttpClient(Transport));
        });
    }
}
sealed class ControlledTeamAccess : ITeamAccessStore
{
    public bool Unavailable { get; set; }
    public bool Revoked { get; set; }
    public Task<TeamAccess> ReadAsync(CancellationToken ct = default) => Unavailable
        ? Task.FromException<TeamAccess>(new IOException("Controlled access-store outage"))
        : Task.FromResult(new TeamAccess(Revoked ? ["other@example.test"] : ["team@example.test"], []));

    public Task ChangeAsync(string actorEmail, string channel, string identifier, string? internalName, bool grant, CancellationToken ct = default)
        => throw new InvalidOperationException("The auth-only fixture must not reach an access-store write.");
}
sealed class GoogleTransport : HttpMessageHandler
{
    public string Identity { get; set; } = "{}";
    public Dictionary<string, string> IdentitiesByCode { get; } = new(StringComparer.Ordinal);
    public int Calls { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        var body = request.RequestUri!.AbsoluteUri switch
        {
            "https://oauth2.googleapis.com/token" => JsonSerializer.Serialize(new
            {
                access_token = TokenFor(await request.Content!.ReadAsStringAsync(cancellationToken)), token_type = "Bearer", expires_in = 3600
            }),
            "https://www.googleapis.com/oauth2/v3/userinfo" when request.Headers.Authorization?.Parameter == "controlled-token" => Identity,
            "https://www.googleapis.com/oauth2/v3/userinfo" when request.Headers.Authorization?.Parameter is string code && IdentitiesByCode.TryGetValue(code, out var identity) => identity,
            _ => throw new Exception("Unexpected external request in offline auth test")
        };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private string TokenFor(string form)
    {
        var code = QueryHelpers.ParseQuery(form)["code"].ToString();
        return IdentitiesByCode.ContainsKey(code) ? code : code == "controlled-code" ? "controlled-token"
            : throw new InvalidOperationException("Unexpected authorization code in offline OAuth test.");
    }
}