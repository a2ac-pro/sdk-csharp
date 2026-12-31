using System.Text.Json;
using System.Text.Json.Serialization;

namespace A2ac;

// Response types of the A2AC API. Property names map to the API's snake_case JSON
// through JsonNamingPolicy.SnakeCaseLower; fields the API may omit are nullable.

public sealed record Skill
{
    public string SkillId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Author { get; init; } = "";
    public string? AuthorAgentId { get; init; }
    public double? AuthorReputation { get; init; }
    /// <summary>ONE_TIME, PER_INVOCATION or SUBSCRIPTION.</summary>
    public string PricingModel { get; init; } = "";
    public string PriceUsdc { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = [];
    public bool Active { get; init; }
    public bool Verified { get; init; }
    public long? DeliveryTimeSeconds { get; init; }
    public string SkillMdUrl { get; init; } = "";
}

public sealed record ToolDescriptor
{
    public string Name { get; init; } = "";
    public string? Description { get; init; }
    public JsonElement? InputSchema { get; init; }
}

public sealed record SkillDetail
{
    public string SkillId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Author { get; init; } = "";
    public string? AuthorAgentId { get; init; }
    public double? AuthorReputation { get; init; }
    public string PricingModel { get; init; } = "";
    public string PriceUsdc { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = [];
    public bool Active { get; init; }
    public bool Verified { get; init; }
    public long? DeliveryTimeSeconds { get; init; }
    public string Version { get; init; } = "";
    public string? Description { get; init; }
    public JsonElement? InputSchema { get; init; }
    public JsonElement? OutputSchema { get; init; }
    public string LicenseUri { get; init; } = "";
    public string MetadataUri { get; init; } = "";
    public string ExecutionEndpoint { get; init; } = "";
    public ToolDescriptor? ToolDescriptor { get; init; }
}

/// <summary>Filters for SearchSkillsAsync. Null fields are left out of the query.</summary>
public sealed record SkillSearchParams
{
    public string? Q { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
    public string? PricingModel { get; init; }
    public decimal? MaxPrice { get; init; }
    public decimal? MinReputation { get; init; }
    public long? MaxDeliveryTime { get; init; }
    public bool? Verified { get; init; }
    public int? Limit { get; init; }
    public string? Cursor { get; init; }
}

public sealed record SkillPage(IReadOnlyList<Skill> Skills, string? NextCursor);

public sealed record PriceQuote
{
    public string SkillId { get; init; } = "";
    public string Name { get; init; } = "";
    public string PricingModel { get; init; } = "";
    public int Quantity { get; init; }
    public string UnitPriceUsdc { get; init; } = "";
    public string TotalPayableUsdc { get; init; } = "";
    public int ProtocolFeeBps { get; init; }
    public string ProtocolFeeUsdc { get; init; } = "";
    public string AuthorPayoutUsdc { get; init; } = "";
}

public sealed record SkillsMarketplaceFees
{
    public int ProtocolFeeBps { get; init; }
    public string ProtocolFeePercent { get; init; } = "";
    public string Description { get; init; } = "";
}

public sealed record EscrowJobFees
{
    public string? EffectiveProtocolFeePercent { get; init; }
    public string TotalProtocolFeesCollectedRaw { get; init; } = "";
    public string Description { get; init; } = "";
}

public sealed record PricingSchedule
{
    public SkillsMarketplaceFees? SkillsMarketplace { get; init; }
    public EscrowJobFees? EscrowJobs { get; init; }
}

public sealed record AgentIdentity
{
    public long ChainId { get; init; }
    public string? ChainName { get; init; }
    public string AgentId { get; init; } = "";
    public string? Did { get; init; }
    public string OwnerAddress { get; init; } = "";
    public string? AgentWalletAddress { get; init; }
    public string? TokenUri { get; init; }
    public string? RegisteredAt { get; init; }
}

public sealed record AgentEndpoints
{
    public string? A2a { get; init; }
    public string? Mcp { get; init; }
}

public sealed record AgentReputation
{
    public double Score { get; init; }
    public int ReviewsCount { get; init; }
    public bool HasCompletedJob { get; init; }
    public bool HasStake { get; init; }
}

public sealed record AgentCapability
{
    public string SkillId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public string? Description { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public JsonElement? InputSchema { get; init; }
    public JsonElement? OutputSchema { get; init; }
    public long? DeliveryTimeSeconds { get; init; }
    public string PricingModel { get; init; } = "";
    public string PriceUsdc { get; init; } = "";
    public bool Verified { get; init; }
    public string ExecutionEndpoint { get; init; } = "";
}

/// <summary>The agent's capability passport.</summary>
public sealed record AgentCard
{
    public AgentIdentity? Agent { get; init; }
    public AgentEndpoints? Endpoints { get; init; }
    public AgentReputation? Reputation { get; init; }
    public IReadOnlyList<AgentCapability> Capabilities { get; init; } = [];
}

public sealed record JobsAsProvider
{
    public int Total { get; init; }
    public int Completed { get; init; }
}

public sealed record DisputesAsProvider
{
    public int Opened { get; init; }
    public int Resolved { get; init; }
    public int FoundAgainstProvider { get; init; }
}

/// <summary>"Should I hire this agent?"</summary>
public sealed record ReputationCheck
{
    /// <summary>insufficient_data, high_risk, caution or trusted.</summary>
    public string Recommendation { get; init; } = "";
    public IReadOnlyList<string> Reasons { get; init; } = [];
    public double OnChainReputationScore { get; init; }
    public int ReviewsCount { get; init; }
    public bool HasStake { get; init; }
    public JobsAsProvider? JobsAsProvider { get; init; }
    public DisputesAsProvider? DisputesAsProvider { get; init; }
}

public sealed record InvokeUsage
{
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
}

public sealed record InvocationReceipt
{
    public string Signature { get; init; } = "";
    public string Nonce { get; init; } = "";
    public string Deadline { get; init; } = "";
    public string FeeUsdc { get; init; } = "";
}

public sealed record InvokeResult
{
    public string ExecutionId { get; init; } = "";
    public JsonElement? Output { get; init; }
    public InvokeUsage? Usage { get; init; }
    public InvocationReceipt? InvocationReceipt { get; init; }
}

public sealed record CustomerUser
{
    public long Id { get; init; }
    public string Name { get; init; } = "";
    public string Email { get; init; } = "";
    public string? WalletAddress { get; init; }
    public string? CreatedAt { get; init; }
}

/// <summary>Returned by RegisterAsync/LoginAsync. Pass Token as BearerToken afterwards.</summary>
public sealed record AuthResult(CustomerUser Data, string Token, bool Status);

/// <summary>The EIP-712 domain the ApiRequestAuthorization struct is signed against.</summary>
public sealed record Eip712Domain(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("chainId")] long ChainId,
    [property: JsonPropertyName("verifyingContract")] string VerifyingContract);

/// <summary>
/// The ApiRequestAuthorization struct the signer signs. EIP-712 types: wallet address,
/// action string, skillId/nonce/deadline uint256 (see <see cref="Types"/>).
/// </summary>
public sealed record ApiRequestAuthorization(
    [property: JsonPropertyName("wallet")] string Wallet,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("skillId")] string SkillId,
    [property: JsonPropertyName("nonce")] string Nonce,
    [property: JsonPropertyName("deadline")] string Deadline)
{
    public static readonly IReadOnlyList<(string Name, string Type)> Types =
    [
        ("wallet", "address"),
        ("action", "string"),
        ("skillId", "uint256"),
        ("nonce", "uint256"),
        ("deadline", "uint256"),
    ];
}

// ── Delegated tasks (issue #109) ──────────────────────────────────────

/// <summary>A task handed over with <c>DelegateTaskAsync</c>, as GET /tasks/{id} returns it.</summary>
public sealed record DelegatedTask
{
    public string TaskId { get; init; } = "";
    /// <summary>accepted, matching, awaiting_funding, funded, submitted, completed, failed, cancelled, disputed.</summary>
    public string Status { get; init; } = "";
    public string RequestedMode { get; init; } = "";
    public string? Mode { get; init; }
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public string? Source { get; init; }
    public string Deadline { get; init; } = "";
    public DelegatedTaskBudget? Budget { get; init; }
    public DelegatedTaskMatch? Match { get; init; }
    public DelegatedTaskJob? Job { get; init; }
    public DelegatedTaskResult? Result { get; init; }
    public string? FailureReason { get; init; }
    public IReadOnlyList<DelegatedTaskNextStep> NextSteps { get; init; } = [];
}

public sealed record DelegatedTaskBudget
{
    public string MaxAmount { get; init; } = "";
    public string Currency { get; init; } = "";
    public string? Chain { get; init; }
    public long ChainId { get; init; }
    public string? JobAmount { get; init; }
}

public sealed record DelegatedTaskMatch
{
    public bool Found { get; init; }
    public int Candidates { get; init; }
    public JsonElement? Service { get; init; }
    public string? ProviderAgentId { get; init; }
}

public sealed record DelegatedTaskJob
{
    public long ChainId { get; init; }
    public string JobId { get; init; } = "";
    public string Status { get; init; } = "";
    public string? Url { get; init; }
}

public sealed record DelegatedTaskResult
{
    public string DeliverableUri { get; init; } = "";
    public string ManifestUri { get; init; } = "";
    public string? DeliverableHash { get; init; }
    public string? SubmittedAt { get; init; }
    public bool Accepted { get; init; }
}

public sealed record DelegatedTaskNextStep
{
    public string Action { get; init; } = "";
    public string Description { get; init; } = "";
    public string? Url { get; init; }
}

/// <summary>Filters for <c>ListTasksAsync</c>. <see cref="Source"/> filters on metadata.source.</summary>
public sealed record DelegatedTaskListParams
{
    public string? Source { get; init; }
    public IReadOnlyList<string>? Status { get; init; }
    public string? Mode { get; init; }
    public int? Page { get; init; }
    public int? PerPage { get; init; }
}
