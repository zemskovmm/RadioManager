using System.Net;
using System.Text;
using System.Text.Json;
using RadioManager.Backend;

internal static class AzureNewsResearchTests
{
    private const string Lead = "Fictional Rowan leaves Northstar";
    private const string Summary = "The submitted departure claim could not be confirmed. The leadership page still lists Rowan as chief executive. [Northstar](https://news.example.net/lead?q=Alpha%2fbeta)";
    private static readonly PreparationModelOptions Model = new(new("https://model.example.net/openai/v1/"), "synthetic-test-key", "controlled-deployment");

    public static async Task Run(Action<string> pass)
    {
        using var success = new Handler(_ => Task.FromResult(Reply()));
        using var http = new HttpClient(success);
        var research = new AzureNewsResearch(Model, http);
        var result = await research.ResearchAsync(Lead, default);
        Check(result.Status == NewsResearchStatus.Completed && result.Sources.Count == 0 && result.Summary == Summary,
            "verbatim grounded summary, never crawl Bing-discovered links");
        Check(result.References is { Count: 2 } && result.References[0].Title == "Northstar [leadership]"
            && result.References[0].Url.OriginalString == "https://news.example.net/lead?q=Alpha%2fbeta"
            && result.References[1].Url.OriginalString == "https://www.bing.com/search?q=Fictional+Rowan",
            "retain actual source and Bing reference titles/URL bytes");
        Check(success.Calls == 1, "one controlled research request");
        Check(research.Identity == new AzureNewsResearch(new(Model.Endpoint, "another-synthetic-key", Model.Deployment), http).Identity
            && research.Identity != new AzureNewsResearch(new(Model.Endpoint, Model.Key, "other-deployment"), http).Identity,
            "research cache identity binds model but never credentials");
        pass("Azure research real SDK wire bounds, completed search evidence, verbatim summary and all attributions");

        foreach (var response in new[] { Reply(searched: false), Reply(cited: false), Reply(status: "incomplete"),
            new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":{\"message\":\"controlled unsupported tool\",\"type\":\"invalid_request_error\",\"code\":\"unsupported\"}}") },
            new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"error\":{\"message\":\"controlled throttle\",\"type\":\"rate_limit_error\",\"code\":\"rate_limit\"}}") } })
        {
            using var handler = new Handler(_ => Task.FromResult(response));
            using var client = new HttpClient(handler);
            var unavailable = await new AzureNewsResearch(Model, client).ResearchAsync(Lead, default);
            Check(unavailable.Status == NewsResearchStatus.Unavailable && unavailable.Sources.Count == 0
                && unavailable.Summary is null && handler.Calls == 1, "unusable/unsupported research falls back without retries or invented material");
        }
        pass("Azure research unsupported, throttled, incomplete and ungrounded responses are nonblocking and never retried");

        using var waiting = new Handler(async ct => { await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); });
        using var waitingHttp = new HttpClient(waiting);
        using var cancel = new CancellationTokenSource();
        var pending = new AzureNewsResearch(Model, waitingHttp).ResearchAsync(Lead, cancel.Token);
        await waiting.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        try { await pending; throw new InvalidOperationException("caller cancellation was swallowed"); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        var calls = waiting.Calls;
        try { await new AzureNewsResearch(Model, waitingHttp).ResearchAsync(Lead, cancel.Token); throw new InvalidOperationException("pre-cancelled research started"); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check(waiting.Calls == calls, "pre-cancelled request makes no HTTP call");
        pass("Azure research caller cancellation propagates and prevents new requests");

        using var deadline = new Handler(async ct => { await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); });
        using var deadlineHttp = new HttpClient(deadline);
        var timedOut = await new AzureNewsResearch(Model, deadlineHttp).ResearchAsync(Lead, default).WaitAsync(TimeSpan.FromSeconds(25));
        Check(timedOut.Status == NewsResearchStatus.Unavailable && deadline.Calls == 1, "20-second optional research deadline is bounded and nonblocking");
        pass("Azure research enforced deadline without retry");
    }

    private static HttpResponseMessage Reply(bool searched = true, bool cited = true, string status = "completed")
    {
        var output = new List<object>();
        if (searched) output.Add(new { id = "ws_controlled", type = "web_search_call", status = "completed", action = new { type = "search", query = Lead } });
        object[] citations = cited ? [
            new { type = "url_citation", url = "https://news.example.net/lead?q=Alpha%2fbeta", title = "Northstar [leadership]", start_index = 59, end_index = 132 },
            new { type = "url_citation", url = "https://www.bing.com/search?q=Fictional+Rowan", title = "Bing search", start_index = 0, end_index = 58 }
        ] : [];
        output.Add(new { id = "msg_controlled", type = "message", status = "completed", role = "assistant", content = new[] { new { type = "output_text", text = Summary, annotations = citations } } });
        var body = JsonSerializer.Serialize(new { id = "resp_controlled", @object = "response", created_at = 1700000000, status,
            model = Model.Deployment, output, parallel_tool_calls = false, usage = new { input_tokens = 10, output_tokens = 20, total_tokens = 30 } });
        return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("Azure research: " + description); }

    private sealed class Handler(Func<CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Check(request.RequestUri!.AbsoluteUri == "https://model.example.net/openai/v1/responses" && request.Method == HttpMethod.Post, "existing endpoint Responses route");
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = document.RootElement;
            Check(body.GetProperty("model").GetString() == Model.Deployment && !body.GetProperty("store").GetBoolean()
                && body.GetProperty("max_tool_calls").GetInt32() == 1 && body.GetProperty("max_output_tokens").GetInt32() == 2048
                && !body.GetProperty("parallel_tool_calls").GetBoolean() && body.GetProperty("tool_choice").GetString() == "required"
                && body.GetProperty("reasoning").GetProperty("effort").GetString() == "low", "explicit request limits and no stored Responses state");
            var tools = body.GetProperty("tools");
            Check(tools.GetArrayLength() == 1 && tools[0].GetProperty("type").GetString() == "web_search"
                && tools[0].GetProperty("search_context_size").GetString() == "low", "non-preview bounded hosted search");
            Check(body.GetProperty("input").GetArrayLength() == 1
                && body.GetProperty("input")[0].GetProperty("content")[0].GetProperty("text").GetString() == Lead,
                "only public lead text supplied, no identity metadata");
            Started.TrySetResult();
            return await reply(ct);
        }
    }
}
