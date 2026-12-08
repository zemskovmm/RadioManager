using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// The AppHost consumes private environment settings and never prints their values.
try
{
    string Need(string name) => Environment.GetEnvironmentVariable("RM_HOST_" + name) is { } value && !string.IsNullOrWhiteSpace(value)
        ? value : throw new InvalidOperationException("Missing required AppHost setting: RM_HOST_" + name);
    var account = Need("STORAGE_ACCOUNT");
    var workspace = Need("WORKSPACE");
    var botId = Need("TELEGRAM_BOT_ID");
    var username = Need("TELEGRAM_USERNAME");
    var webhookSecret = Need("TELEGRAM_WEBHOOK_SECRET");
    var users = Need("TELEGRAM_USERS");
    // These are retrieval settings only; AppHost never starts queue consumers or inference jobs.
    var embeddingSettings = new[] { "ENABLED", "ENDPOINT", "KEY", "MODEL", "VERSION", "REVISION", "AUTH", "DIMENSIONS", "DOCUMENT_PREFIX", "QUERY_PREFIX" }
        .ToDictionary(key => key, key => Environment.GetEnvironmentVariable("RM_HOST_EMBEDDING_" + key));
    var clientId = Need("GOOGLE_CLIENT_ID");
    var clientSecret = Need("GOOGLE_CLIENT_SECRET");
    var emails = Need("GOOGLE_APPROVED_EMAILS").Split(',', StringSplitOptions.TrimEntries);
    if (emails.Any(string.IsNullOrWhiteSpace)) throw new InvalidOperationException("RM_HOST_GOOGLE_APPROVED_EMAILS must be a comma-separated list.");
    var origin = Need("PUBLIC_ORIGIN");
    var webUrl = Need("WEB_URL");
    var certificate = Need("TLS_CERTIFICATE_PATH");
    var certificatePassword = Environment.GetEnvironmentVariable("RM_HOST_TLS_CERTIFICATE_PASSWORD");
    // Project processes inherit the AppHost environment. Remove private input and
    // direct component settings before Aspire starts, then map only what each needs.
    foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
    {
        var name = (string)entry.Key;
        if (name.StartsWith("RM_HOST_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("RADIOMANAGER_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("RadioManager__", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Google__", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("ASPNETCORE_", StringComparison.OrdinalIgnoreCase))
            Environment.SetEnvironmentVariable(name, null);
    }
    var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = args, DisableDashboard = true });
    var web = builder.AddProject<Projects.RadioManager_Web>("web", launchProfileName: null)
        .WithEnvironment("Google__ClientId", clientId).WithEnvironment("Google__ClientSecret", clientSecret)
        .WithEnvironment("RadioManager__StorageMode", "Azure").WithEnvironment("RadioManager__HostingMode", "DirectTls")
        .WithEnvironment("RADIOMANAGER_STORAGE_ACCOUNT", account).WithEnvironment("RADIOMANAGER_WORKSPACE", workspace)
        .WithEnvironment("RADIOMANAGER_TELEGRAM_BOT_ID", botId).WithEnvironment("RADIOMANAGER_TELEGRAM_USERNAME", username)
        .WithEnvironment("RADIOMANAGER_TELEGRAM_WEBHOOK_SECRET", webhookSecret)
        .WithEnvironment("RadioManager__PublicOrigin", origin)
        .WithEnvironment("ASPNETCORE_URLS", webUrl).WithEnvironment("ASPNETCORE_Kestrel__Certificates__Default__Path", certificate);
    foreach (var setting in embeddingSettings.Where(pair => !string.IsNullOrEmpty(pair.Value)))
        web.WithEnvironment("RADIOMANAGER_EMBEDDING_" + setting.Key, setting.Value!);
    if (!string.IsNullOrEmpty(certificatePassword)) web.WithEnvironment("ASPNETCORE_Kestrel__Certificates__Default__Password", certificatePassword);
    if (!string.IsNullOrWhiteSpace(users)) web.WithEnvironment("RADIOMANAGER_TELEGRAM_USERS", users);
    for (var i = 0; i < emails.Length; i++) web.WithEnvironment("Google__ApprovedEmails__" + i, emails[i]);
    // Cloud work/reconciliation require managed identity and explicit operator execution.
    // Local Aspire launches only the Azure-backed presenter/webhook host; no provisioning,
    // scheduler, poller, queue consumption or webhook registration occurs here.
    Console.WriteLine("AppHost: Azure-backed web enabled; direct TLS; no background jobs; dashboard disabled.");
    var app = builder.Build();
    var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
    var notifications = app.Services.GetRequiredService<ResourceNotificationService>();
    _ = Task.Run(async () =>
    {
        var previous = new Dictionary<string, string>();
        try
        {
            await foreach (var change in notifications.WatchAsync(lifetime.ApplicationStopping))
            {
                var name = change.Resource.Name;
                if (name != "web") continue;
                var state = change.Snapshot.State?.Text;
                if (string.IsNullOrEmpty(state) || previous.GetValueOrDefault(change.ResourceId) == state) continue;
                previous[change.ResourceId] = state;
                Console.WriteLine($"Resource {name}: {state}");
            }
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested) { }
    });
    await app.RunAsync();
}
catch (InvalidOperationException error) when (error.Message.StartsWith("Missing required AppHost setting:", StringComparison.Ordinal) || error.Message.StartsWith("RM_HOST_", StringComparison.Ordinal))
{
    Console.Error.WriteLine(error.Message);
    Environment.ExitCode = 1;
}
catch (Exception)
{
    Console.Error.WriteLine("AppHost failed. Check private configuration and application logs; details suppressed.");
    Environment.ExitCode = 1;
}
