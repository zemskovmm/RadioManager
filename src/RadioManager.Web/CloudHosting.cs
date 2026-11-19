using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Identity;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using RadioManager.Backend;
using RadioManager.Storage;
using RadioManager.Telegram;

namespace RadioManager.Web;

internal static class CloudHosting
{
    // ACA mode is ingress-only: expose the HTTP 8080 listener ONLY through ACA's managed HTTPS
    // ingress (allowInsecure=false), which establishes X-Forwarded-Proto. Other environment peers
    // with private/loopback addresses are inside this trust boundary; do not publish a bypass port.
    // No X-Forwarded-Host or X-Forwarded-For participates in application authentication.
    private static readonly System.Net.IPNetwork[] ProxyNetworks =
    [
        System.Net.IPNetwork.Parse("10.0.0.0/8"), System.Net.IPNetwork.Parse("172.16.0.0/12"),
        System.Net.IPNetwork.Parse("192.168.0.0/16"), System.Net.IPNetwork.Parse("127.0.0.0/8"),
        System.Net.IPNetwork.Parse("::1/128"),
        // The ingress peers on the pilot's managed ACA overlay are in this subnet.
        // Do not trust the whole shared-address (100.64.0.0/10) range.
        System.Net.IPNetwork.Parse("100.100.0.0/24")
    ];

    internal static void AddServices(WebApplicationBuilder builder, IDataProtectionBuilder protection)
    {
        var services = builder.Services;
        // Factories are deliberately lazy: tests replace SDK clients through DI, not a production
        // emulator connection-string setting or an authentication/readiness bypass.
        services.AddSingleton(_ => AzureWorkspace.FromEnvironment());
        services.AddSingleton<BlobClient>(_ => KeyBlobFromEnvironment());
        protection.PersistKeysToAzureBlobStorage(sp => sp.GetRequiredService<BlobClient>());
        // Azure Storage encryption-at-rest and private container RBAC protect the ring, as with the
        // local private key files. The keys container is preprovisioned, never created by the runtime.
        services.AddScoped<ITopicService>(sp => new CloudTopicService(sp.GetRequiredService<AzureWorkspace>()));
        services.AddScoped<IEpisodeService>(sp => new CloudEpisodeService(sp.GetRequiredService<AzureWorkspace>()));
        services.AddScoped<ICompositionService>(sp => new CloudCompositionService(sp.GetRequiredService<AzureWorkspace>()));
        services.AddScoped<IProcessingService>(sp => new CloudProcessingService(sp.GetRequiredService<AzureWorkspace>()));
        if (CloudVectorServices.ReadConfiguration(name => builder.Configuration[name]) is { } embeddingSettings)
        {
            services.AddSingleton(_ => CloudVectorServices.Create(embeddingSettings));
            services.AddSingleton(sp => sp.GetRequiredService<CloudVectorServices>().Options);
            services.AddSingleton<IVectorEmbedding>(sp => sp.GetRequiredService<CloudVectorServices>().Embedding);
        }
        services.AddScoped<IHybridSearchService>(sp => new CloudSearchService(sp.GetRequiredService<AzureWorkspace>(),
            sp.GetService<IVectorEmbedding>(), sp.GetService<VectorOptions>()));
        var telegram = TelegramAdmissionSettings.Read(builder.Configuration);
        services.AddSingleton(telegram);
        services.AddSingleton<ITelegramUpdateAcceptor>(sp => new CloudTelegramUpdateStore(sp.GetRequiredService<AzureWorkspace>(),
            telegram.BotId, telegram.Username, () => TelegramAdmissionSettings.ReadUsers(builder.Configuration["RADIOMANAGER_TELEGRAM_USERS"])));
        services.AddSingleton(sp => new TelegramWebhookAcceptance(telegram.BotId, telegram.Secret, sp.GetRequiredService<ITelegramUpdateAcceptor>()));
    }

    internal static void ConfigureForwarding(ForwardedHeadersOptions options, bool enabled)
    {
        options.ForwardedHeaders = enabled ? ForwardedHeaders.XForwardedProto : ForwardedHeaders.None;
        options.ForwardLimit = 1;
        options.KnownProxies.Clear(); options.KnownIPNetworks.Clear();
        foreach (var network in ProxyNetworks) options.KnownIPNetworks.Add(network);
    }

    internal static void UseIngress(WebApplication app)
    {
        // Validate the unconsumed raw header AND the actual transport peer. ForwardLimit alone
        // would silently accept the final value of a supplied multi-hop scheme chain.
        app.Use(async (context, next) =>
        {
            var peer = context.Connection.RemoteIpAddress;
            if (peer?.IsIPv4MappedToIPv6 == true) peer = peer.MapToIPv4();
            var proto = context.Request.Headers["X-Forwarded-Proto"];
            if (peer is null || !ProxyNetworks.Any(n => n.Contains(peer)) || proto.Count != 1
                || !string.Equals(proto[0], "https", StringComparison.Ordinal))
            { context.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
            await next();
        });
        app.UseForwardedHeaders();
    }

    internal static void MapWebhook(WebApplication app)
    {
        app.MapPost("/telegram/webhook",
            async (HttpContext context, TelegramWebhookAcceptance admission) =>
            {
                var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = TelegramWebhookAcceptance.MaxBodyBytes;
                var secret = context.Request.Headers["X-Telegram-Bot-Api-Secret-Token"];
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                    deadline.CancelAfter(TimeSpan.FromSeconds(30));
                    var status = await admission.AcceptAsync(secret.Count == 1 ? secret[0] : null, context.Request.Body, deadline.Token);
                    return Results.StatusCode(status);
                }
                catch (BadHttpRequestException error) when (error.StatusCode == StatusCodes.Status413PayloadTooLarge)
                { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
                catch (Exception)
                {
                    // Admission failure/uncertain commit must prompt Telegram retry. No provider exception,
                    // payload, credentials, getMe, inference or outbound Telegram send belongs in this request.
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                }
            }).AllowAnonymous().DisableAntiforgery().WithMetadata(new RequestSizeLimitAttribute(TelegramWebhookAcceptance.MaxBodyBytes));
    }

    private static BlobClient KeyBlobFromEnvironment()
    {
        var account = Environment.GetEnvironmentVariable("RADIOMANAGER_STORAGE_ACCOUNT") ?? "";
        var workspace = Environment.GetEnvironmentVariable("RADIOMANAGER_WORKSPACE") ?? "main";
        if (!Regex.IsMatch(account, @"\A[a-z0-9]{3,24}\z", RegexOptions.CultureInvariant)
            || !Regex.IsMatch(workspace, @"\A[a-z0-9][a-z0-9-]{0,31}\z", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Configure the Azure Storage account and workspace for the private key ring.");
        var options = new BlobClientOptions(); options.Retry.MaxRetries = 2;
        options.Retry.NetworkTimeout = TimeSpan.FromSeconds(10);
        return new BlobClient(new Uri($"https://{account}.blob.core.windows.net/keys/{workspace}.xml"),
            new DefaultAzureCredential(new DefaultAzureCredentialOptions { ExcludeInteractiveBrowserCredential = true }), options);
    }
}

internal sealed record TelegramAdmissionSettings(long BotId, string Username, string Secret)
{
    internal static TelegramAdmissionSettings Read(IConfiguration configuration)
    {
        var identity = configuration["RADIOMANAGER_TELEGRAM_BOT_ID"];
        var username = configuration["RADIOMANAGER_TELEGRAM_USERNAME"] ?? "";
        var secret = configuration["RADIOMANAGER_TELEGRAM_WEBHOOK_SECRET"] ?? "";
        if (identity is null || !Regex.IsMatch(identity, @"\A[1-9][0-9]{0,18}\z", RegexOptions.CultureInvariant)
            || !long.TryParse(identity, NumberStyles.None, CultureInfo.InvariantCulture, out var botId)
            || !Regex.IsMatch(username, @"\A[A-Za-z0-9_]{5,32}\z", RegexOptions.CultureInvariant)
            || !Regex.IsMatch(secret, @"\A[A-Za-z0-9_-]{1,256}\z", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Configure Telegram bot identity, username and webhook secret; details suppressed.");
        _ = ReadUsers(configuration["RADIOMANAGER_TELEGRAM_USERS"]);
        return new(botId, username, secret);
    }

    internal static IReadOnlyDictionary<long, string> ReadUsers(string? json)
    {
        try
        {
            if (json is null || json.Length > 32 * 1024) throw new ArgumentException();
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            var users = new Dictionary<long, string>();
            foreach (var item in document.RootElement.EnumerateObject())
            {
                if (!long.TryParse(item.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0
                    || item.Value.ValueKind != JsonValueKind.String || item.Value.GetString() is not { } name
                    || !Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9._@-]{0,127}\z", RegexOptions.CultureInvariant)
                    || !users.TryAdd(id, name)) throw new ArgumentException();
            }
            if (users.Count is < 1 or > 100) throw new ArgumentException();
            return users;
        }
        catch (Exception)
        { throw new InvalidOperationException("Configure explicit approved Telegram participants; details suppressed."); }
    }
}
