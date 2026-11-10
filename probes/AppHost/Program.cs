var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = args, DisableDashboard = true });
builder.AddProject<Projects.Compatibility>("compatibility", launchProfileName: null)
    .WithArgs("--serve")
    .WithHttpEndpoint(port: 5119, targetPort: 5119, isProxied: false);
builder.Build().Run();
