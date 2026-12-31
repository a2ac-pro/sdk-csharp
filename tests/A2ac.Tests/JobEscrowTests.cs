using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace A2ac.Tests;

public class JobEscrowTests
{
    private const string Address = "0x000000000000000000000000000000000000E5c0";

    private readonly List<ContractCall> _reads = [];
    private readonly List<ContractCall> _writes = [];

    private JobEscrowClient Escrow(object? readResult = null) => new(
        Address,
        (call, _) =>
        {
            _reads.Add(call);
            return Task.FromResult(readResult);
        },
        (call, _) =>
        {
            _writes.Add(call);
            return Task.FromResult("0xTx");
        });

    [Fact]
    public async Task GetJob_decodes_a_json_object()
    {
        var job = await Escrow(JsonNode.Parse($$"""
            {"client":"0xC","provider":"0xP","evaluator":"0xE","budget":"1000000","expiredAt":99,"createdAt":"0x1","status":2,
             "deliverableHash":"0x{{new string('0', 64)}}","deliverableURI":"","description":"audit"}
            """)).GetJobAsync(42);

        Assert.Equal(JobStatus.Funded, job.Status);
        Assert.Equal((new BigInteger(1_000_000), BigInteger.One), (job.Budget, job.CreatedAt));
        var call = _reads[0];
        Assert.Equal((Address, "getJob"), (call.Address, call.FunctionName));
        Assert.Equal(new BigInteger(42), call.Args[0]);
        Assert.Contains(JsonDocument.Parse(call.Abi).RootElement.EnumerateArray(), entry => entry.GetProperty("name").GetString() == "getJob");
    }

    /// <summary>The shape a Nethereum FunctionOutputDTO has.</summary>
    private sealed class OfferDto
    {
        public BigInteger JobId { get; set; }
        public BigInteger ProviderAgentId { get; set; }
        public string Provider { get; set; } = "";
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public BigInteger ProposedBudget { get; set; }
        public byte Status { get; set; }
        public BigInteger CreatedAt { get; set; }
    }

    [Fact]
    public async Task GetOffer_decodes_a_dto()
    {
        var offer = await Escrow(new OfferDto { JobId = 5, Provider = "0xP", Title = "Offer", ProposedBudget = 500, Status = 1, CreatedAt = 10 }).GetOfferAsync(3);

        Assert.Equal((new BigInteger(5), "Offer", OfferStatus.Accepted), (offer.JobId, offer.Title, offer.Status));
    }

    [Fact]
    public async Task GetOffer_decodes_a_positional_list_in_an_outputs_list()
    {
        var offer = await Escrow(new List<object> { new List<object> { 5, 0, "0xP", "Offer", "d", 500, 1, 10 } }).GetOfferAsync(3);

        Assert.Equal((new BigInteger(500), OfferStatus.Accepted), (offer.ProposedBudget, offer.Status));
    }

    [Fact]
    public async Task CreateOpenJob_defaults_the_knobs_to_zero()
    {
        await Escrow().CreateOpenJobAsync("0xEval", 1_000_000, 9_999_999_999, "audit");

        Assert.Equal("createOpenJob", _writes[0].FunctionName);
        Assert.Equal([BigInteger.Zero, BigInteger.Zero, BigInteger.Zero], _writes[0].Args.Skip(4));
    }

    [Fact]
    public async Task SubmitDeliverable_pins_and_submits()
    {
        var pinner = new InMemoryPinner();

        var result = await Escrow().SubmitDeliverableAsync(5, 421614, "0x00", "result"u8.ToArray(), "text/plain", "0xProvider", pinner,
            acceptance: new Acceptance { CriteriaUri = "ipfs://QmCriteria" });

        Assert.Equal(("0xTx", "5"), (result.TxHash, result.Manifest.JobId));
        Assert.Equal(2, pinner.Pinned.Count);
        var pinned = pinner.Pinned[result.ManifestUri["mem://".Length..]];
        Deliverable.ValidateManifest(Encoding.UTF8.GetString(pinned));
        Assert.StartsWith("""{"protocolVersion":"a2ac-deliverable/1","jobId":"5","chainId":421614,""", Encoding.UTF8.GetString(pinned));
        var call = _writes[0];
        Assert.Equal("submit", call.FunctionName);
        Assert.Equal(Deliverable.Sha256Hex(pinned), "0x" + Convert.ToHexString((byte[])call.Args[1]).ToLowerInvariant());
        Assert.Equal(result.ManifestUri, call.Args[2]);
    }

    [Fact]
    public async Task SubmitDeliverable_encrypts()
    {
        var pinner = new InMemoryPinner();
        byte[]? wrapped = null;

        var result = await Escrow().SubmitDeliverableAsync(1, 1, "0x00", "secret result"u8.ToArray(), "text/plain", "0xProvider", pinner,
            encrypt: true,
            wrapKey: (key, _) =>
            {
                wrapped = key;
                return Task.FromResult(new EncryptedKey("ecies-secp256k1", "0xClient", "0xw"));
            });

        Assert.Equal("aes-256-gcm", result.Manifest.Artifact.Encoding);
        Assert.Equal("ecies-secp256k1", result.Manifest.EncryptedKey!.Scheme);
        var plaintext = Deliverable.DecryptAesGcm(pinner.Pinned["mem-1"], Convert.FromBase64String(result.Manifest.Artifact.Iv!), wrapped!);
        Assert.Equal("secret result", Encoding.UTF8.GetString(plaintext));
    }

    [Fact]
    public async Task SubmitDeliverable_encrypt_needs_wrapKey()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Escrow().SubmitDeliverableAsync(1, 1, "0x00", [1], "text/plain", "0xP", new InMemoryPinner(), encrypt: true));
    }

    [Fact]
    public async Task PinataPinner_posts_multipart()
    {
        var fake = new FakeHandler(200, """{"IpfsHash":"QmHash"}""");

        var result = await new PinataPinner("jwt-token", new HttpClient(fake)).PinAsync("bytes"u8.ToArray(), "a.txt", "text/plain");

        Assert.Equal(new PinResult("QmHash", "ipfs://QmHash"), result);
        Assert.Equal("Bearer jwt-token", fake.Header("Authorization"));
        Assert.Contains("multipart/form-data", fake.Requests[^1].Request.Content!.Headers.ContentType!.ToString());
        Assert.Contains("a.txt", fake.Requests[^1].Body);
    }

    [Fact]
    public async Task PinataPinner_failure()
    {
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            new PinataPinner("bad", new HttpClient(new FakeHandler(401, "{}"))).PinAsync([1]));

        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
    }

    // issue #120: coordinator agents.

    [Fact]
    public async Task CreateSubJob_and_lock_send_the_right_calls()
    {
        var client = Escrow();

        await client.LockSubJobEscrowAsync(1, 60_000_000);
        await client.CreateSubJobAsync(1, "0xSub", "0xMe", 25_000_000, 9, "research");

        Assert.Equal(["lockSubJobEscrow", "createSubJob"], _writes.Select(c => c.FunctionName));
        Assert.Equal("0xSub", _writes[1].Args[1]);
    }

    [Fact]
    public async Task GetJobTree_walks_sub_jobs()
    {
        var job = JsonNode.Parse("""{"client":"0xC","provider":"0xP","evaluator":"0xE","budget":1,"expiredAt":9,"createdAt":1,"status":2,"deliverableHash":"0x00","deliverableURI":"","description":""}""");
        var client = new JobEscrowClient(Address, (call, _) =>
        {
            var id = (BigInteger)call.Args[0];
            object? result = call.FunctionName switch
            {
                "getSubJobs" => id == 1 ? new List<BigInteger> { 2, 3 } : new List<BigInteger>(),
                "isolatedSubJobEscrow" => id == 1 ? new BigInteger(7) : BigInteger.Zero,
                _ => job,
            };
            return Task.FromResult(result);
        }, (_, _) => Task.FromResult("0xTx"));

        var tree = await client.GetJobTreeAsync(1);

        Assert.Equal(new BigInteger(7), tree.IsolatedSubJobEscrow);
        Assert.Equal([new BigInteger(2), new BigInteger(3)], tree.Children.Select(c => c.JobId));
    }

    [Fact]
    public async Task ApprovePaymentToken_targets_the_token()
    {
        await Escrow("0xUsdc").ApprovePaymentTokenAsync(60);

        Assert.Equal(("0xUsdc", "approve"), (_writes[0].Address, _writes[0].FunctionName));
        Assert.Equal(Address, _writes[0].Args[0]);
    }
}

public class DeliverableTests
{
    [Fact]
    public void Sha256_matches_a_known_digest() =>
        Assert.Equal("0xb94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9", Deliverable.Sha256Hex("hello world"u8));

    [Fact]
    public void Aes_gcm_round_trip()
    {
        var key = Deliverable.GenerateAesKey();
        var (ciphertext, iv) = Deliverable.EncryptAesGcm("deliverable contents"u8, key);

        Assert.Equal(("deliverable contents".Length + 16, 12), (ciphertext.Length, iv.Length));
        Assert.Equal("deliverable contents", Encoding.UTF8.GetString(Deliverable.DecryptAesGcm(ciphertext, iv, key)));
    }

    [Fact]
    public void BuildManifest_inline_and_timestamp()
    {
        var manifest = Deliverable.BuildManifest("7", 1, "0x00", """{"signal":"buy"}"""u8.ToArray(), "application/json", "0xP", inline: true);

        Assert.Null(manifest.Artifact.Cid);
        Assert.Equal(Convert.ToBase64String("""{"signal":"buy"}"""u8.ToArray()), manifest.Artifact.Inline);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$", manifest.SubmittedAt);
        Assert.DoesNotContain("\"cid\"", Encoding.UTF8.GetString(manifest.ToBytes()));
    }

    [Fact]
    public void BuildManifest_needs_a_cid_or_inline() =>
        Assert.Throws<InvalidManifestException>(() => Deliverable.BuildManifest("1", 1, "0x00", [1], "text/plain", "0xP"));

    [Theory]
    [InlineData("protocolVersion", """{"protocolVersion":"wrong"}""")]
    [InlineData("jobId", """{"protocolVersion":"a2ac-deliverable/1"}""")]
    [InlineData("chainId", """{"protocolVersion":"a2ac-deliverable/1","jobId":"1"}""")]
    [InlineData("artifact is", """{"protocolVersion":"a2ac-deliverable/1","jobId":"1","chainId":1}""")]
    [InlineData("artifact.sha256 must", """{"protocolVersion":"a2ac-deliverable/1","jobId":"1","chainId":1,"artifact":{"encoding":"none","cid":"ipfs://Qm","sha256":"0xshort"},"submittedBy":"0xP"}""")]
    [InlineData("mutually exclusive", """{"protocolVersion":"a2ac-deliverable/1","jobId":"1","chainId":1,"artifact":{"encoding":"none","cid":"ipfs://Qm","inline":"aGk=","sha256":"0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},"submittedBy":"0xP"}""")]
    [InlineData("artifact.iv", """{"protocolVersion":"a2ac-deliverable/1","jobId":"1","chainId":1,"artifact":{"encoding":"aes-256-gcm","cid":"ipfs://Qm","sha256":"0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},"submittedBy":"0xP"}""")]
    public void ValidateManifest_rejections(string expected, string json)
    {
        var error = Assert.Throws<InvalidManifestException>(() => Deliverable.ValidateManifest(json));

        Assert.Contains(expected, error.Message);
    }
}
