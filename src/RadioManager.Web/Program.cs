using RadioManager.Web;

try
{
    var app = WebHostSetup.Build(args);
    await app.RunAsync();
}
catch (Exception)
{
    // Provider and database exception messages may contain private configuration.
    Console.Error.WriteLine("Web host failed. Check private Google client ID/secret, approved emails, MySQL/schema, attachment directory, HTTPS origin and persistent key directory. Details suppressed.");
    Environment.ExitCode = 1;
}
public partial class Program;
