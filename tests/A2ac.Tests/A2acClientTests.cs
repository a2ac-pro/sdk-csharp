using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace A2ac.Tests;

/// <summary>Records every request and answers with a canned response.</summary>
internal sealed class FakeHandler(int status, string payload) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = [];

    public HttpRequestMessage Last => Requests[^1].Request;

    public JsonElement LastJson => JsonDocument.Parse(Requests[^1].Body!).RootElement;

    public string? Header(string name) =>
        Last.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request, body));
        return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
    }
}

public class A2acClientTests
{
    private static (A2acClient Client, FakeHandler Fake) Make(string payload = """{"data":{},"status":true}""", int status = 200, A2acClientOptions? options = null)
    {
        var fake = new FakeHandler(status, payload);
        var client = new A2acClient((options ?? new A2acClientOptions()) with { BaseUrl = "https://api.example/v1/", HttpClient = new HttpClient(fake) });
        return (client, fake);
    }

    [Fact]
    public async Task SearchSkills_builds_the_query_and_returns_the_cursor()
    {
        var (client, fake) = Make("""{"data":[{"skill_id":"1","name":"Parser","tags":["json"]}],"status":true,"meta":{"next_cursor":"abc"}}""");

        var page = await client.SearchSkillsAsync(new SkillSearchParams { Q = "solana", Tags = ["json"], Limit = 5, Verified = true, MaxPrice = 2.5m });

        var url = fake.Last.RequestUri!.ToString();
        Assert.StartsWith("https://api.example/v1/skills?", url);
        foreach (var part in new[] { "q=solana", "tags%5B%5D=json", "limit=5", "verified=true", "maxPrice=2.5" }) Assert.Contains(part, url);
        Assert.Equal("1", page.Skills[0].SkillId);
        Assert.Equal(["json"], page.Skills[0].Tags);
        Assert.Equal("abc", page.NextCursor);
    }

    [Fact]
    public async Task SearchSkills_without_meta_has_no_cursor()
    {
        var (client, _) = Make("""{"data":[],"status":true}""");

        Assert.Null((await client.SearchSkillsAsync()).NextCursor);
    }

    [Fact]
    public async Task GetSkill_and_price_quote_paths()
    {
        var (client, fake) = Make("""{"data":{"skill_id":"42","total_payable_usdc":"2.00"},"status":true}""");

        Assert.Equal("42", (await client.GetSkillAsync("42")).SkillId);
        Assert.Equal("https://api.example/v1/skills/42", fake.Last.RequestUri!.ToString());
        Assert.Equal("2.00", (await client.GetPriceQuoteAsync("42", 2)).TotalPayableUsdc);
        Assert.Equal("https://api.example/v1/skills/42/price-quote?quantity=2", fake.Last.RequestUri!.ToString());
    }

    [Fact]
    public async Task Invoke_with_an_api_key_never_signs()
    {
        var (client, fake) = Make("""{"data":{"execution_id":"e1","output":{"ok":true}},"status":true}""", options: new A2acClientOptions { ApiKey = "sk_test_123" });

        var result = await client.InvokeAsync("42", "0xabc", new { x = 1 }, "once");

        Assert.Equal("e1", result.ExecutionId);
        Assert.Equal("https://api.example/v1/skills/42/invoke", fake.Last.RequestUri!.ToString());
        Assert.Equal("Bearer sk_test_123", fake.Header("Authorization"));
        Assert.Equal("once", fake.Header("Idempotency-Key"));
        Assert.Null(fake.Header("X-Signature"));
        var body = fake.LastJson;
        Assert.Equal("0xabc", body.GetProperty("user").GetString());
        Assert.Equal(1, body.GetProperty("input").GetProperty("x").GetInt32());
        Assert.True(body.GetProperty("nonce").GetInt64() < (1L << 53));
    }

    [Fact]
    public async Task Invoke_without_key_or_signer_throws_before_any_request()
    {
        var (client, fake) = Make();

        var error = await Assert.ThrowsAsync<MissingSignerException>(() => client.InvokeAsync("42", "0xabc", new { }));

        Assert.Equal("invoke", error.Method);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task Invoke_signs_the_authorization_struct()
    {
        var domain = new Eip712Domain("A2AC SkillsRegistry", "1", 42161, "0xRegistry");
        (Eip712Domain Domain, string Type, ApiRequestAuthorization Message)? seen = null;
        var (client, fake) = Make(options: new A2acClientOptions
        {
            Domain = domain,
            SignTypedData = (d, type, message, _) =>
            {
                seen = (d, type, message);
                return Task.FromResult("0xsignature");
            },
        });

        await client.InvokeAsync("42", "0xabc", new { });

        var (signedDomain, primaryType, message) = seen!.Value;
        Assert.Equal(domain, signedDomain);
        Assert.Equal("ApiRequestAuthorization", primaryType);
        Assert.Equal(("0xabc", "invoke", "42"), (message.Wallet, message.Action, message.SkillId));
        Assert.Equal("0xsignature", fake.Header("X-Signature"));
        Assert.Equal(message.Nonce, fake.Header("X-Nonce"));
        Assert.Equal(message.Deadline, fake.Header("X-Deadline"));
        Assert.Equal("""{"name":"A2AC SkillsRegistry","version":"1","chainId":42161,"verifyingContract":"0xRegistry"}""", JsonSerializer.Serialize(domain));
    }

    [Fact]
    public async Task Purchase_always_needs_a_signer()
    {
        var (client, _) = Make(options: new A2acClientOptions { ApiKey = "sk" });

        await Assert.ThrowsAsync<MissingSignerException>(() => client.PurchaseAsync("42", "0xabc", 1));
    }

    [Fact]
    public async Task Agent_reads_and_import()
    {
        var (client, fake) = Make("""{"data":{"recommendation":"trusted","agent":{"agent_id":"7"},"jobs_as_provider":{"total":3}},"status":true}""");

        Assert.Equal("7", (await client.GetAgentCardAsync("7")).Agent!.AgentId);
        var check = await client.CheckReputationAsync("7");
        Assert.Equal(("trusted", 3), (check.Recommendation, check.JobsAsProvider!.Total));
        await client.ImportAgentAsync(42161, 555);
        Assert.Equal("https://api.example/v1/agents/import", fake.Last.RequestUri!.ToString());
        Assert.Equal("""{"chain_id":42161,"agent_id":555}""", fake.Requests[^1].Body);
    }

    [Fact]
    public async Task Register_returns_the_token()
    {
        var (client, fake) = Make("""{"data":{"id":1,"email":"ada@example.com"},"token":"sanctum-token","status":true}""");

        var result = await client.RegisterAsync("Ada", "ada@example.com", "secret123", "secret123");

        Assert.Equal(("sanctum-token", "ada@example.com"), (result.Token, result.Data.Email));
        Assert.Equal("secret123", fake.LastJson.GetProperty("password_confirmation").GetString());
    }

    [Fact]
    public async Task Bearer_token_is_sent()
    {
        var (client, fake) = Make("""{"data":{"id":1},"status":true}""", options: new A2acClientOptions { BearerToken = "sanctum-token" });

        await client.MeAsync();

        Assert.Equal("Bearer sanctum-token", fake.Header("Authorization"));
    }

    [Fact]
    public async Task Non_2xx_throws_an_api_exception()
    {
        var (client, _) = Make("""{"message":"Skill not found."}""", 404);

        var error = await Assert.ThrowsAsync<A2acApiException>(() => client.GetSkillAsync("1"));

        Assert.Equal(("Skill not found.", 404), (error.Message, error.Status));
        Assert.Equal("Skill not found.", error.Body!.Value.GetProperty("message").GetString());
    }

    [Fact]
    public void Default_base_url_is_the_public_api()
    {
        Assert.Equal("https://api.a2ac.pro/api/v1", new A2acClient().BaseUrl);
    }

    [Fact]
    public async Task DelegateTask_sends_the_idempotency_key_and_the_body()
    {
        var (client, fake) = Make("""{"data":{"task_id":"01JTASK","status":"awaiting_funding","match":{"found":true,"candidates":1},"next_steps":[{"action":"funding_required","description":"x","url":"https://a2ac.example/job?delegated=01JTASK"}]},"status":true}""", 202, new A2acClientOptions { ApiKey = "ak_test" });

        var task = await client.DelegateTaskAsync(new System.Text.Json.Nodes.JsonObject
        {
            ["mode"] = "auto",
            ["task"] = new System.Text.Json.Nodes.JsonObject { ["title"] = "Translate", ["description"] = "EN to DE" },
            ["budget"] = new System.Text.Json.Nodes.JsonObject { ["max_amount"] = "20", ["chain"] = "arbitrum" },
            ["deadline"] = "2026-12-20T12:00:00Z",
        }, "wf-42-run-7");

        Assert.Equal(HttpMethod.Post, fake.Last.Method);
        Assert.Equal("https://api.example/v1/tasks/delegate", fake.Last.RequestUri!.ToString());
        Assert.Equal("wf-42-run-7", fake.Header("Idempotency-Key"));
        Assert.Equal("20", fake.LastJson.GetProperty("budget").GetProperty("max_amount").GetString());
        Assert.Equal("01JTASK", task.TaskId);
        Assert.True(task.Match!.Found);
        Assert.Equal("funding_required", task.NextSteps[0].Action);
    }

    [Fact]
    public async Task DelegateTask_needs_an_idempotency_key()
    {
        var (client, _) = Make();

        await Assert.ThrowsAsync<ArgumentException>(() => client.DelegateTaskAsync(new System.Text.Json.Nodes.JsonObject(), ""));
    }

    [Fact]
    public async Task ListTasks_filters_by_source_and_GetTask_CancelTask_hit_the_task()
    {
        var (client, fake) = Make("""{"data":[{"task_id":"01JTASK"}],"status":true}""");
        var tasks = await client.ListTasksAsync(new DelegatedTaskListParams { Source = "n8n", Status = ["funded", "submitted"] });
        Assert.Single(tasks);
        Assert.Contains("metadata.source=n8n", fake.Last.RequestUri!.ToString());
        Assert.Contains("status=funded%2Csubmitted", fake.Last.RequestUri!.ToString());

        var (single, singleFake) = Make("""{"data":{"task_id":"01JTASK","status":"cancelled"},"status":true}""");
        await single.GetTaskAsync("01JTASK");
        Assert.Equal("https://api.example/v1/tasks/01JTASK", singleFake.Last.RequestUri!.ToString());
        Assert.Equal("cancelled", (await single.CancelTaskAsync("01JTASK")).Status);
        Assert.Equal(HttpMethod.Post, singleFake.Last.Method);
        Assert.Equal("https://api.example/v1/tasks/01JTASK/cancel", singleFake.Last.RequestUri!.ToString());
    }
}
