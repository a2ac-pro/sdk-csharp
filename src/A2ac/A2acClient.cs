using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace A2ac;

/// <summary>(domain, primary type, message) → 0x-prefixed signature.</summary>
public delegate Task<string> SignTypedData(Eip712Domain domain, string primaryType, ApiRequestAuthorization message, CancellationToken cancellationToken);

/// <summary>Configures an <see cref="A2acClient"/>.</summary>
public sealed record A2acClientOptions
{
    /// <summary>Defaults to <see cref="A2acClient.DefaultBaseUrl"/>.</summary>
    public string? BaseUrl { get; init; }
    /// <summary>Enables zero-config InvokeAsync: no transaction, no signature.</summary>
    public string? ApiKey { get; init; }
    /// <summary>From LoginAsync/RegisterAsync, for the customer account endpoints.</summary>
    public string? BearerToken { get; init; }
    /// <summary>Needed for PurchaseAsync, and for InvokeAsync without an ApiKey, together with Domain.</summary>
    public SignTypedData? SignTypedData { get; init; }
    public Eip712Domain? Domain { get; init; }
    /// <summary>Bring your own (IHttpClientFactory, handlers, tests). A new one is created otherwise.</summary>
    public HttpClient? HttpClient { get; init; }
}

/// <summary>
/// A2AC Skills Marketplace client: find, inspect and hire another agent with one call.
/// Every read needs nothing but a base URL; InvokeAsync is zero-config with an API key;
/// PurchaseAsync (and InvokeAsync without a key) needs a SignTypedData callback, because the
/// SDK never holds a private key.
/// </summary>
public sealed class A2acClient
{
    public const string Version = "0.1.1";
    public const string DefaultBaseUrl = "https://api.a2ac.pro/api/v1";

    /// <summary>JavaScript's Number.MAX_SAFE_INTEGER, so nonces stay valid for every SDK.</summary>
    private const ulong MaxSafeInteger = 9007199254740991;

    internal static readonly JsonSerializerOptions ApiJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    private readonly A2acClientOptions _options;
    private readonly HttpClient _http;

    public A2acClient(A2acClientOptions? options = null)
    {
        _options = options ?? new A2acClientOptions();
        BaseUrl = (string.IsNullOrEmpty(_options.BaseUrl) ? DefaultBaseUrl : _options.BaseUrl).TrimEnd('/');
        _http = _options.HttpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    /// <summary>Zero-config constructor: A2AC_BASE_URL (default: the public API) and A2AC_API_KEY.</summary>
    public static A2acClient FromEnvironment(HttpClient? httpClient = null) => new(new A2acClientOptions
    {
        BaseUrl = Environment.GetEnvironmentVariable("A2AC_BASE_URL"),
        ApiKey = NullIfEmpty(Environment.GetEnvironmentVariable("A2AC_API_KEY")),
        HttpClient = httpClient,
    });

    public string BaseUrl { get; }

    // ── Skills ──────────────────────────────────────────────────────────

    public async Task<SkillPage> SearchSkillsAsync(SkillSearchParams? parameters = null, CancellationToken cancellationToken = default)
    {
        parameters ??= new SkillSearchParams();
        var query = new List<string>();
        void Add(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value)) query.Add($"{Uri.EscapeDataString(name)}={Uri.EscapeDataString(value)}");
        }

        Add("q", parameters.Q);
        foreach (var tag in parameters.Tags ?? []) Add("tags[]", tag);
        Add("pricingModel", parameters.PricingModel);
        Add("maxPrice", parameters.MaxPrice?.ToString(CultureInfo.InvariantCulture));
        Add("minReputation", parameters.MinReputation?.ToString(CultureInfo.InvariantCulture));
        Add("maxDeliveryTime", parameters.MaxDeliveryTime?.ToString(CultureInfo.InvariantCulture));
        Add("verified", parameters.Verified is { } verified ? (verified ? "true" : "false") : null);
        Add("limit", parameters.Limit?.ToString(CultureInfo.InvariantCulture));
        Add("cursor", parameters.Cursor);

        var envelope = await RequestAsync(HttpMethod.Get, "/skills?" + string.Join("&", query), null, null, cancellationToken).ConfigureAwait(false);
        string? nextCursor = null;
        if (envelope.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty("next_cursor", out var cursor) && cursor.ValueKind == JsonValueKind.String)
        {
            nextCursor = cursor.GetString();
        }
        return new SkillPage(Data<List<Skill>>(envelope), nextCursor);
    }

    public Task<SkillDetail> GetSkillAsync(string skillId, CancellationToken cancellationToken = default) =>
        GetAsync<SkillDetail>($"/skills/{Segment(skillId)}", cancellationToken);

    public Task<PriceQuote> GetPriceQuoteAsync(string skillId, int quantity = 1, CancellationToken cancellationToken = default) =>
        GetAsync<PriceQuote>($"/skills/{Segment(skillId)}/price-quote?quantity={Math.Max(1, quantity)}", cancellationToken);

    /// <summary>Calls a skill. With an ApiKey there is no transaction or signature to set up.</summary>
    public async Task<InvokeResult> InvokeAsync(string skillId, string user, object input, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        var (nonce, deadline) = NonceAndDeadline();
        var headers = new Dictionary<string, string>();
        if (idempotencyKey is not null) headers["Idempotency-Key"] = idempotencyKey;
        if (_options.ApiKey is null)
        {
            await SignWalletAuthHeadersAsync(headers, user, "invoke", skillId, nonce, deadline, cancellationToken).ConfigureAwait(false);
        }
        var body = new JsonObject
        {
            ["user"] = user,
            ["input"] = JsonSerializer.SerializeToNode(input),
            ["nonce"] = nonce,
            ["deadline"] = deadline,
        };
        var envelope = await RequestAsync(HttpMethod.Post, $"/skills/{Segment(skillId)}/invoke", body, headers, cancellationToken).ConfigureAwait(false);
        return Data<InvokeResult>(envelope);
    }

    /// <summary>Buys a skill license. Always wallet-signature authenticated.</summary>
    public async Task<JsonElement> PurchaseAsync(string skillId, string buyer, int quantity, CancellationToken cancellationToken = default)
    {
        var (nonce, deadline) = NonceAndDeadline();
        var headers = new Dictionary<string, string>();
        await SignWalletAuthHeadersAsync(headers, buyer, "purchase", skillId, nonce, deadline, cancellationToken).ConfigureAwait(false);
        var body = new JsonObject { ["buyer"] = buyer, ["quantity"] = quantity, ["nonce"] = nonce, ["deadline"] = deadline };
        var envelope = await RequestAsync(HttpMethod.Post, $"/skills/{Segment(skillId)}/purchase", body, headers, cancellationToken).ConfigureAwait(false);
        return envelope.TryGetProperty("data", out var data) ? data.Clone() : default;
    }

    // ── Agents ──────────────────────────────────────────────────────────

    public Task<AgentCard> GetAgentCardAsync(string agentId, CancellationToken cancellationToken = default) =>
        GetAsync<AgentCard>($"/agents/{Segment(agentId)}/card", cancellationToken);

    public Task<ReputationCheck> CheckReputationAsync(string agentId, CancellationToken cancellationToken = default) =>
        GetAsync<ReputationCheck>($"/agents/{Segment(agentId)}/reputation-check", cancellationToken);

    /// <summary>Brings an agent that's already registered on-chain into the catalog.</summary>
    public async Task<AgentCard> ImportAgentAsync(long chainId, long agentId, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["chain_id"] = chainId, ["agent_id"] = agentId };
        return Data<AgentCard>(await RequestAsync(HttpMethod.Post, "/agents/import", body, null, cancellationToken).ConfigureAwait(false));
    }

    // ── Platform-wide ───────────────────────────────────────────────────

    public Task<PricingSchedule> GetPricingAsync(CancellationToken cancellationToken = default) =>
        GetAsync<PricingSchedule>("/pricing", cancellationToken);

    public Task<JsonElement> GetStatsAsync(CancellationToken cancellationToken = default) =>
        GetAsync<JsonElement>("/stats", cancellationToken);

    // ── Customer auth ───────────────────────────────────────────────────

    public Task<AuthResult> RegisterAsync(string name, string email, string password, string passwordConfirmation, CancellationToken cancellationToken = default) =>
        AuthAsync("/auth/register", new JsonObject
        {
            ["name"] = name, ["email"] = email, ["password"] = password, ["password_confirmation"] = passwordConfirmation,
        }, cancellationToken);

    public Task<AuthResult> LoginAsync(string email, string password, CancellationToken cancellationToken = default) =>
        AuthAsync("/auth/login", new JsonObject { ["email"] = email, ["password"] = password }, cancellationToken);

    public Task<CustomerUser> MeAsync(CancellationToken cancellationToken = default) =>
        GetAsync<CustomerUser>("/auth/me", cancellationToken);

    public Task LogoutAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(HttpMethod.Post, "/auth/logout", null, null, cancellationToken);

    // ── Delegated tasks (issue #109) ────────────────────────────────────

    /// <summary>
    /// POST /tasks/delegate: "here is a task, its criteria, budget and deadline — give me the result".
    /// <paramref name="request"/> is the documented body (mode, task, requirements, budget, deadline,
    /// callback, metadata). A retry with the same idempotency key returns the same task. Until
    /// spending limits exist the account owner funds the job at NextSteps[].Url; poll GetTaskAsync.
    /// </summary>
    public async Task<DelegatedTask> DelegateTaskAsync(JsonObject request, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(idempotencyKey)) throw new ArgumentException("DelegateTaskAsync needs an idempotency key.", nameof(idempotencyKey));
        var headers = new Dictionary<string, string> { ["Idempotency-Key"] = idempotencyKey };
        return Data<DelegatedTask>(await RequestAsync(HttpMethod.Post, "/tasks/delegate", request, headers, cancellationToken).ConfigureAwait(false));
    }

    public Task<DelegatedTask> GetTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        GetAsync<DelegatedTask>($"/tasks/{Segment(taskId)}", cancellationToken);

    public Task<List<DelegatedTask>> ListTasksAsync(DelegatedTaskListParams? parameters = null, CancellationToken cancellationToken = default)
    {
        parameters ??= new DelegatedTaskListParams();
        var query = new List<string>();
        if (!string.IsNullOrEmpty(parameters.Source)) query.Add("metadata.source=" + Uri.EscapeDataString(parameters.Source));
        if (parameters.Status is { Count: > 0 }) query.Add("status=" + Uri.EscapeDataString(string.Join(",", parameters.Status)));
        if (!string.IsNullOrEmpty(parameters.Mode)) query.Add("mode=" + Uri.EscapeDataString(parameters.Mode));
        if (parameters.Page is { } page) query.Add("page=" + page.ToString(CultureInfo.InvariantCulture));
        if (parameters.PerPage is { } perPage) query.Add("per_page=" + perPage.ToString(CultureInfo.InvariantCulture));
        return GetAsync<List<DelegatedTask>>("/tasks?" + string.Join("&", query), cancellationToken);
    }

    /// <summary>Cancels a task that is not funded yet.</summary>
    public async Task<DelegatedTask> CancelTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        Data<DelegatedTask>(await RequestAsync(HttpMethod.Post, $"/tasks/{Segment(taskId)}/cancel", null, null, cancellationToken).ConfigureAwait(false));

    // ── Internals ───────────────────────────────────────────────────────

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) =>
        Data<T>(await RequestAsync(HttpMethod.Get, path, null, null, cancellationToken).ConfigureAwait(false));

    private async Task<AuthResult> AuthAsync(string path, JsonObject body, CancellationToken cancellationToken)
    {
        var envelope = await RequestAsync(HttpMethod.Post, path, body, null, cancellationToken).ConfigureAwait(false);
        var token = envelope.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (string.IsNullOrEmpty(token)) throw new InvalidOperationException("Auth response did not include a token.");
        var status = !envelope.TryGetProperty("status", out var s) || s.ValueKind != JsonValueKind.False;
        return new AuthResult(Data<CustomerUser>(envelope), token, status);
    }

    private static T Data<T>(JsonElement envelope)
    {
        if (!envelope.TryGetProperty("data", out var data) || data.ValueKind == JsonValueKind.Null)
        {
            throw new InvalidOperationException("The A2AC API response has no data.");
        }
        return data.Deserialize<T>(ApiJson) ?? throw new InvalidOperationException("The A2AC API response has no data.");
    }

    private static (long Nonce, long Deadline) NonceAndDeadline() =>
        ((long)(BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)) % MaxSafeInteger),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300);

    private async Task SignWalletAuthHeadersAsync(Dictionary<string, string> headers, string wallet, string action, string skillId, long nonce, long deadline, CancellationToken cancellationToken)
    {
        if (_options.SignTypedData is null || _options.Domain is null) throw new MissingSignerException(action);

        var message = new ApiRequestAuthorization(wallet, action, skillId, nonce.ToString(CultureInfo.InvariantCulture), deadline.ToString(CultureInfo.InvariantCulture));
        headers["X-Signature"] = await _options.SignTypedData(_options.Domain, "ApiRequestAuthorization", message, cancellationToken).ConfigureAwait(false);
        headers["X-Nonce"] = message.Nonce;
        headers["X-Deadline"] = message.Deadline;
    }

    private async Task<JsonElement> RequestAsync(HttpMethod method, string path, JsonNode? body, Dictionary<string, string>? extraHeaders, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, BaseUrl + path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        var token = _options.ApiKey ?? _options.BearerToken;
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        foreach (var (name, value) in extraHeaders ?? []) request.Headers.TryAddWithoutValidation(name, value);

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        JsonElement? payload = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(raw)) payload = JsonDocument.Parse(raw).RootElement.Clone();
        }
        catch (JsonException)
        {
        }

        var status = (int)response.StatusCode;
        if (status is < 200 or > 299)
        {
            var message = payload is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString()!
                : $"A2AC API request failed with status {status}";
            throw new A2acApiException(message, status, payload);
        }
        return payload is { ValueKind: JsonValueKind.Object } ok ? ok : throw new InvalidOperationException("The A2AC API response is not a JSON object.");
    }

    private static string Segment(string value) => Uri.EscapeDataString(value);

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
