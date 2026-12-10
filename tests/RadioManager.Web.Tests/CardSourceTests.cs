
using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RadioManager.Backend;
using RadioManager.Web.Components;

internal static class CardSourceTests
{
    public static async Task RunAsync()
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        const string attribution = "Telegram sender Fixture Presenter (id 123; internal user team@example.test); private chat (id 456); message 789";
        var date = new DateTime(2026, 11, 11, 0, 0, 0, DateTimeKind.Utc);
        foreach (var folder in Enum.GetValues<SystemFolder>().Cast<SystemFolder?>().Append(null))
        {
            await Check(folder, attribution, "nightdesk", date, "en-GB", "11 November · @nightdesk");
            await Check(folder, "@nightdesk", null, date, "en-GB", "11 November");
            await Check(folder, attribution, null, date, "en-GB", "11 November");
        }
        await Check(null, attribution, "nightdesk", null, "ru-RU", "Дата неизвестна · @nightdesk");
        await Check(SystemFolder.Inbox, attribution, null, date, "ru-RU", "11 ноября");
        foreach (var invalid in new[] { "@handle", "team@example.test", "12345", "First Last", "A\n", new string('a', 33) })
            await Check(null, attribution, invalid, date, "en-GB", "11 November");
        Console.WriteLine("Card bylines passed: localized date and verified username only, in folders and episodes; no attribution tooltip.");

        Task Check(SystemFolder? folder, string source, string? username, DateTime? newsDate, string culture, string expected) => renderer.Dispatcher.InvokeAsync(async () =>
        {
            var topic = new Topic(Guid.Empty, "", null, "", source, null, 1, new(folder, folder is null ? Guid.NewGuid() : null, null), [])
                { NewsDateUtc = newsDate, SenderUsername = username };
            RenderFragment card = builder =>
            {
                builder.OpenComponent<CardSource>(0);
                builder.AddComponentParameter(1, nameof(CardSource.NewsDateUtc), topic.NewsDateUtc);
                builder.AddComponentParameter(2, nameof(CardSource.Sender), topic.SenderLabel);
                builder.CloseComponent();
            };
            var root = await renderer.RenderComponentAsync<CascadingValue<string>>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Name"] = "InboxLanguage", ["Value"] = culture, ["ChildContent"] = card
            }));
            var html = WebUtility.HtmlDecode(root.ToHtmlString());
            var wanted = $"<small class=\"card-source\">{expected}</small>";
            if (html != wanted) throw new InvalidOperationException($"Expected {wanted}; rendered {html}");
        });
    }
}