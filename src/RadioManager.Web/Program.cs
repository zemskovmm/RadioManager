using RadioManager.Web;

try
{
    var app = WebHostSetup.Build(args);
    await app.RunAsync();
}
catch (Exception)
{
    // Provider and database exception messages may contain private configuration.
    Console.Error.WriteLine("Web host failed. Check private authentication, hosting mode/origin, durable storage readiness and key-ring access. Details suppressed.");
    Environment.ExitCode = 1;
}
public partial class Program;
