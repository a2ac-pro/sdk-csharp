using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace A2ac;

/// <summary>
/// One JobEscrow call, handed to your ReadContract/WriteContract. Argument types: uint256 is
/// <see cref="BigInteger"/>, address is a 0x-hex string, bytes32 is a 32-byte <c>byte[]</c>, string is string — the
/// shapes Nethereum's <c>Contract.GetFunction(name).CallAsync/SendTransactionAsync(params object[])</c> accepts.
/// </summary>
public sealed record ContractCall(string Address, string Abi, string FunctionName, IReadOnlyList<object> Args);

/// <summary>eth_call; returns the struct: a JsonNode/JsonElement, a dictionary keyed by field name, a positional list, or a DTO with matching property names.</summary>
public delegate Task<object?> ReadContract(ContractCall call, CancellationToken cancellationToken);

/// <summary>Signs and sends a transaction; returns its hash.</summary>
public delegate Task<string> WriteContract(ContractCall call, CancellationToken cancellationToken);

public enum JobStatus : byte { None, Open, Funded, Submitted, Completed, Rejected, Expired, Disputed }

public enum OfferStatus : byte { Pending, Accepted, Rejected, Withdrawn }

public sealed record JobEscrowJob(
    string Client,
    string Provider,
    string Evaluator,
    BigInteger Budget,
    BigInteger ExpiredAt,
    BigInteger CreatedAt,
    JobStatus Status,
    string DeliverableHash,
    string DeliverableUri,
    string Description);

public sealed record JobEscrowOffer(
    BigInteger JobId,
    BigInteger ProviderAgentId,
    string Provider,
    string Title,
    string Description,
    BigInteger ProposedBudget,
    OfferStatus Status,
    BigInteger CreatedAt);

/// <summary>issue #120: one job of a coordinator's tree, read straight from JobEscrow.</summary>
/// <param name="IsolatedSubJobEscrow">Sub-job escrow this job's provider locked and has not used yet.</param>
public sealed record JobTreeNode(BigInteger JobId, JobEscrowJob Job, BigInteger IsolatedSubJobEscrow, IReadOnlyList<JobTreeNode> Children);

public sealed record SubmitDeliverableResult(string TxHash, Manifest Manifest, string ManifestUri);

/// <summary>
/// Thin JobEscrow.sol wrapper with "bring your own signer": the SDK never holds a key or
/// broadcasts anything. JobEscrow has no gasless relayer, so every write is a transaction your
/// agent signs and pays gas for, through the callbacks you pass in.
/// </summary>
public sealed class JobEscrowClient(string jobEscrowAddress, ReadContract readContract, WriteContract writeContract)
{
    /// <summary>JSON ABI of the JobEscrow functions this client calls.</summary>
    public static string Abi { get; } = LoadAbi();

    private static readonly string[] JobFields =
        ["client", "provider", "evaluator", "budget", "expiredAt", "createdAt", "status", "deliverableHash", "deliverableURI", "description"];

    private static readonly string[] OfferFields =
        ["jobId", "providerAgentId", "provider", "title", "description", "proposedBudget", "status", "createdAt"];

    public async Task<JobEscrowJob> GetJobAsync(BigInteger jobId, CancellationToken cancellationToken = default)
    {
        var v = StructFields(await ReadAsync("getJob", [jobId], cancellationToken).ConfigureAwait(false), JobFields);
        return new JobEscrowJob(Text(v[0]), Text(v[1]), Text(v[2]), Uint(v[3]), Uint(v[4]), Uint(v[5]),
            (JobStatus)(byte)Uint(v[6]), Hex(v[7]), Text(v[8]), Text(v[9]));
    }

    public async Task<JobEscrowOffer> GetOfferAsync(BigInteger offerId, CancellationToken cancellationToken = default)
    {
        var v = StructFields(await ReadAsync("getOffer", [offerId], cancellationToken).ConfigureAwait(false), OfferFields);
        return new JobEscrowOffer(Uint(v[0]), Uint(v[1]), Text(v[2]), Text(v[3]), Text(v[4]), Uint(v[5]),
            (OfferStatus)(byte)Uint(v[6]), Uint(v[7]));
    }

    public Task<string> CreateJobAsync(string provider, string evaluator, BigInteger budget, BigInteger expiredAt, string description, CancellationToken cancellationToken = default) =>
        WriteAsync("createJob", [provider, evaluator, budget, expiredAt, description], cancellationToken);

    /// <summary>The open-bidding knobs default to 0 (no limit).</summary>
    public Task<string> CreateOpenJobAsync(string evaluator, BigInteger budget, BigInteger expiredAt, string description,
        BigInteger? minReputation = null, BigInteger? maxOffersCount = null, BigInteger? offersDeadlineAt = null, CancellationToken cancellationToken = default) =>
        WriteAsync("createOpenJob", [evaluator, budget, expiredAt, description,
            minReputation ?? BigInteger.Zero, maxOffersCount ?? BigInteger.Zero, offersDeadlineAt ?? BigInteger.Zero], cancellationToken);

    /// <summary><paramref name="providerAgentId"/> 0 means "no agent".</summary>
    public Task<string> SubmitOfferAsync(BigInteger jobId, string title, string description, BigInteger proposedBudget, BigInteger? providerAgentId = null, CancellationToken cancellationToken = default) =>
        WriteAsync("submitOffer", [jobId, providerAgentId ?? BigInteger.Zero, title, description, proposedBudget], cancellationToken);

    public Task<string> FundAsync(BigInteger jobId, CancellationToken cancellationToken = default) =>
        WriteAsync("fund", [jobId], cancellationToken);

    /// <summary>Records (or clears, with "") where the acceptance criteria live. Client only, while Open.</summary>
    public Task<string> SetAcceptanceCriteriaAsync(BigInteger jobId, string uri, CancellationToken cancellationToken = default) =>
        WriteAsync("setAcceptanceCriteria", [jobId, uri], cancellationToken);

    /// <summary>Low-level submit(). Most callers want SubmitDeliverableAsync.</summary>
    public Task<string> SubmitRawAsync(BigInteger jobId, string deliverableHash, string deliverableUri, CancellationToken cancellationToken = default)
    {
        var hex = deliverableHash.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? deliverableHash[2..] : deliverableHash;
        if (hex.Length != 64) throw new ArgumentException($"{deliverableHash} is not a 0x-prefixed 32-byte hex string.", nameof(deliverableHash));
        return WriteAsync("submit", [jobId, Convert.FromHexString(hex), deliverableUri], cancellationToken);
    }

    /// <summary>
    /// The whole hand-off in one call: optionally encrypt, pin the artifact, build and pin the
    /// manifest, then submit() with the manifest's URI and sha256. <paramref name="encrypt"/>
    /// needs <paramref name="wrapKey"/>, which wraps the raw AES key for the job's client.
    /// </summary>
    public async Task<SubmitDeliverableResult> SubmitDeliverableAsync(
        BigInteger jobId,
        long chainId,
        string taskDescriptionHash,
        byte[] artifact,
        string mimeType,
        string submittedBy,
        IPinner pinner,
        string? filename = null,
        Acceptance? acceptance = null,
        bool encrypt = false,
        Func<byte[], CancellationToken, Task<EncryptedKey>>? wrapKey = null,
        CancellationToken cancellationToken = default)
    {
        var toPin = artifact;
        byte[]? iv = null;
        EncryptedKey? encryptedKey = null;

        if (encrypt)
        {
            if (wrapKey is null) throw new ArgumentException("SubmitDeliverableAsync(encrypt: true) requires a wrapKey callback.", nameof(wrapKey));
            var key = Deliverable.GenerateAesKey();
            (toPin, iv) = Deliverable.EncryptAesGcm(artifact, key);
            encryptedKey = await wrapKey(key, cancellationToken).ConfigureAwait(false);
        }

        var artifactPin = await pinner.PinAsync(toPin, filename, mimeType, cancellationToken).ConfigureAwait(false);
        var manifest = Deliverable.BuildManifest(jobId.ToString(CultureInfo.InvariantCulture), chainId, taskDescriptionHash, toPin, mimeType,
            submittedBy, cid: artifactPin.Uri, iv: iv, encrypted: encrypt, encryptedKey: encryptedKey, acceptance: acceptance);
        var serialized = manifest.ToBytes();
        var manifestPin = await pinner.PinAsync(serialized, "manifest.json", "application/json", cancellationToken).ConfigureAwait(false);
        var txHash = await SubmitRawAsync(jobId, Deliverable.Sha256Hex(serialized), manifestPin.Uri, cancellationToken).ConfigureAwait(false);
        return new SubmitDeliverableResult(txHash, manifest, manifestPin.Uri);
    }

    /// <summary>Permissionless once the challenge window since submit() has passed with no dispute.</summary>
    public Task<string> ClaimDeliverableAsync(BigInteger jobId, CancellationToken cancellationToken = default) =>
        WriteAsync("claimDeliverable", [jobId], cancellationToken);

    public Task<string> CompleteAsync(BigInteger jobId, string reason, CancellationToken cancellationToken = default) =>
        WriteAsync("complete", [jobId, reason], cancellationToken);

    public Task<string> RejectAsync(BigInteger jobId, string reason, CancellationToken cancellationToken = default) =>
        WriteAsync("reject", [jobId, reason], cancellationToken);

    public Task<string> DisputeAsync(BigInteger jobId, CancellationToken cancellationToken = default) =>
        WriteAsync("dispute", [jobId], cancellationToken);

    // ── issue #120: coordinator agents ─────────────────────────────────────

    /// <summary>The two ERC-20 calls a coordinator needs before LockSubJobEscrowAsync pulls its USDC.</summary>
    public const string Erc20Abi = """[{"type":"function","name":"allowance","stateMutability":"view","inputs":[{"name":"owner","type":"address"},{"name":"spender","type":"address"}],"outputs":[{"name":"","type":"uint256"}]},{"type":"function","name":"approve","stateMutability":"nonpayable","inputs":[{"name":"spender","type":"address"},{"name":"amount","type":"uint256"}],"outputs":[{"name":"","type":"bool"}]}]""";

    /// <summary>Locks the caller's own USDC as escrow for sub-jobs of a job it is the provider of. Approve first (ApprovePaymentTokenAsync).</summary>
    public Task<string> LockSubJobEscrowAsync(BigInteger parentId, BigInteger amount, CancellationToken cancellationToken = default) =>
        WriteAsync("lockSubJobEscrow", [parentId, amount], cancellationToken);

    /// <summary>Takes back locked sub-job escrow no sub-job used.</summary>
    public Task<string> UnlockSubJobEscrowAsync(BigInteger parentId, BigInteger amount, CancellationToken cancellationToken = default) =>
        WriteAsync("unlockSubJobEscrow", [parentId, amount], cancellationToken);

    /// <summary>Hires a sub-agent: a job already funded from the parent's locked escrow, with the caller as its client.
    /// The new id is in the transaction's SubJobEscrowReleased event.</summary>
    public Task<string> CreateSubJobAsync(BigInteger parentId, string provider, string evaluator, BigInteger budget, BigInteger expiredAt, string description, CancellationToken cancellationToken = default) =>
        WriteAsync("createSubJob", [parentId, provider, evaluator, budget, expiredAt, description], cancellationToken);

    public async Task<IReadOnlyList<BigInteger>> GetSubJobsAsync(BigInteger parentId, CancellationToken cancellationToken = default)
    {
        var raw = await ReadAsync("getSubJobs", [parentId], cancellationToken).ConfigureAwait(false);
        if (raw is JsonElement element) raw = JsonNode.Parse(element.GetRawText());
        IEnumerable<object?> items = raw switch
        {
            JsonArray { Count: 1 } single when single[0] is JsonArray inner => inner,
            JsonArray array => array,
            IList { Count: 1 } list when list[0] is IList inner => inner.Cast<object?>(),
            IList list => list.Cast<object?>(),
            _ => throw new InvalidOperationException($"Cannot read {raw?.GetType().Name ?? "null"} as a list of job ids."),
        };
        return items.Select(Uint).ToList();
    }

    /// <summary>0 for a root job.</summary>
    public async Task<BigInteger> GetParentJobIdAsync(BigInteger jobId, CancellationToken cancellationToken = default) =>
        Uint(Single(await ReadAsync("parentJobId", [jobId], cancellationToken).ConfigureAwait(false)));

    public async Task<BigInteger> GetIsolatedSubJobEscrowAsync(BigInteger parentId, CancellationToken cancellationToken = default) =>
        Uint(Single(await ReadAsync("isolatedSubJobEscrow", [parentId], cancellationToken).ConfigureAwait(false)));

    /// <summary>A job and its sub-jobs, recursively (maxDepth levels below rootId), straight from the chain.</summary>
    public async Task<JobTreeNode> GetJobTreeAsync(BigInteger rootId, int maxDepth = 3, CancellationToken cancellationToken = default)
    {
        var job = await GetJobAsync(rootId, cancellationToken).ConfigureAwait(false);
        var locked = await GetIsolatedSubJobEscrowAsync(rootId, cancellationToken).ConfigureAwait(false);
        var children = new List<JobTreeNode>();
        if (maxDepth > 0)
        {
            foreach (var id in await GetSubJobsAsync(rootId, cancellationToken).ConfigureAwait(false))
            {
                children.Add(await GetJobTreeAsync(id, maxDepth - 1, cancellationToken).ConfigureAwait(false));
            }
        }
        return new JobTreeNode(rootId, job, locked, children);
    }

    public async Task<string> PaymentTokenAsync(CancellationToken cancellationToken = default) =>
        Text(Single(await ReadAsync("paymentToken", [], cancellationToken).ConfigureAwait(false)));

    public async Task<BigInteger> PaymentTokenAllowanceAsync(string owner, CancellationToken cancellationToken = default)
    {
        var token = await PaymentTokenAsync(cancellationToken).ConfigureAwait(false);
        return Uint(Single(await readContract(new ContractCall(token, Erc20Abi, "allowance", [owner, jobEscrowAddress]), cancellationToken).ConfigureAwait(false)));
    }

    /// <summary>Lets JobEscrow pull amount of the payment token from the caller (before Fund or LockSubJobEscrow).</summary>
    public async Task<string> ApprovePaymentTokenAsync(BigInteger amount, CancellationToken cancellationToken = default)
    {
        var token = await PaymentTokenAsync(cancellationToken).ConfigureAwait(false);
        return await writeContract(new ContractCall(token, Erc20Abi, "approve", [jobEscrowAddress, amount]), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Unwraps a one-element outputs list.</summary>
    private static object? Single(object? raw) => raw switch
    {
        JsonArray { Count: 1 } array => array[0],
        IList { Count: 1 } list => list[0],
        _ => raw,
    };

    private Task<object?> ReadAsync(string functionName, object[] args, CancellationToken cancellationToken) =>
        readContract(new ContractCall(jobEscrowAddress, Abi, functionName, args), cancellationToken);

    private Task<string> WriteAsync(string functionName, object[] args, CancellationToken cancellationToken) =>
        writeContract(new ContractCall(jobEscrowAddress, Abi, functionName, args), cancellationToken);

    private static string LoadAbi()
    {
        using var stream = typeof(JobEscrowClient).Assembly.GetManifestResourceStream("A2ac.abi.JobEscrow.json")
            ?? throw new InvalidOperationException("The embedded JobEscrow ABI is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static object?[] StructFields(object? raw, string[] names)
    {
        if (raw is JsonElement element) raw = JsonNode.Parse(element.GetRawText());

        switch (raw)
        {
            // A one-element outputs list wrapping the struct.
            case JsonArray { Count: 1 } single when single[0] is JsonArray or JsonObject:
                return StructFields(single[0], names);
            case JsonArray array when array.Count == names.Length:
                return [.. array];
            case JsonObject obj:
                return names.Select(name => obj.TryGetPropertyValue(name, out var value) ? (object?)value : throw Missing(name)).ToArray();
            case IDictionary dictionary:
                return names.Select(name => dictionary.Contains(name) ? dictionary[name] : throw Missing(name)).ToArray();
            case IList { Count: 1 } list when list[0] is IList or IDictionary or JsonNode || IsDto(list[0]):
                return StructFields(list[0], names);
            case IList list when list.Count == names.Length:
                return list.Cast<object?>().ToArray();
            case not null when IsDto(raw):
                return names.Select(name =>
                    raw.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase) is { } property
                        ? property.GetValue(raw)
                        : throw Missing(name)).ToArray();
            default:
                throw new InvalidOperationException($"Cannot decode a contract struct from {raw?.GetType().Name ?? "null"}.");
        }
    }

    private static bool IsDto(object? value) =>
        value is not null and not string and not JsonNode and not IEnumerable && !value.GetType().IsPrimitive && value is not BigInteger;

    private static InvalidOperationException Missing(string name) => new($"The contract read result has no {name}.");

    private static BigInteger Uint(object? value) => value switch
    {
        BigInteger big => big,
        JsonValue json when json.TryGetValue<string>(out var text) => ParseUint(text),
        JsonValue json when json.TryGetValue<ulong>(out var number) => number,
        string text => ParseUint(text),
        IConvertible convertible => new BigInteger(convertible.ToUInt64(CultureInfo.InvariantCulture)),
        _ => throw new InvalidOperationException($"Cannot read {value} as an unsigned integer."),
    };

    private static BigInteger ParseUint(string text) => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? BigInteger.Parse("0" + text[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)
        : BigInteger.Parse(text, CultureInfo.InvariantCulture);

    private static string Text(object? value) => value switch
    {
        string text => text,
        JsonValue json when json.TryGetValue<string>(out var text) => text,
        byte[] bytes => "0x" + Convert.ToHexString(bytes).ToLowerInvariant(),
        null => throw new InvalidOperationException("Expected a string, got null."),
        _ => value.ToString() ?? "",
    };

    private static string Hex(object? value) => Text(value);
}
