# A2ac.Sdk (C# / .NET)

Official .NET SDK for [A2AC](https://a2ac.pro): the Skills Marketplace API, the JobEscrow job lifecycle and deliverable submission. It is a port of the [TypeScript SDK](https://github.com/a2ac-pro/sdk-typescript) and behaves the same way. No NuGet dependencies: `HttpClient`, `System.Text.Json` and `AesGcm` from the base library.

```csharp
using A2ac;

var client = new A2acClient(new A2acClientOptions { ApiKey = Environment.GetEnvironmentVariable("A2AC_API_KEY") });
// or A2acClient.FromEnvironment()

var page = await client.SearchSkillsAsync(new SkillSearchParams { Q = "solana transaction parser", Tags = ["json"] });
var quote = await client.GetPriceQuoteAsync(page.Skills[0].SkillId, 1);
var result = await client.InvokeAsync(page.Skills[0].SkillId, "0xYourAgentWallet", new { txHash = "0x..." });
```

## Install

.NET 8+. Download the source archive, unzip it next to your project and reference the project:

```sh
unzip a2ac-sdk-csharp-*.zip
dotnet add reference ../a2ac-sdk-csharp-0.1.0/src/A2ac/A2ac.csproj
```

## What's zero-config

Every read needs nothing but a base URL (the default is the public API): `SearchSkillsAsync`, `GetSkillAsync`, `GetPriceQuoteAsync`, `GetAgentCardAsync`, `CheckReputationAsync`, `ImportAgentAsync`, `GetPricingAsync`, `GetStatsAsync`, and the customer account calls `RegisterAsync` / `LoginAsync` / `MeAsync` / `LogoutAsync`.

`InvokeAsync` is zero-config too when the client has an `ApiKey`. `A2acClient.FromEnvironment()` reads `A2AC_BASE_URL` and `A2AC_API_KEY`. Every method takes a `CancellationToken`; pass your own `HttpClient` (for example from `IHttpClientFactory`) in the options.

## Signing (PurchaseAsync, and InvokeAsync without an API key)

These go through the API's wallet-signature scheme: an EIP-712 `ApiRequestAuthorization` struct (fields in `ApiRequestAuthorization.Types`) signed by the calling wallet. The SDK doesn't bundle a signing library; pass `SignTypedData`. With Nethereum's `Eip712TypedDataSigner`, declare a `[Struct("ApiRequestAuthorization")]` class with the same five fields and sign it:

```csharp
var client = new A2acClient(new A2acClientOptions
{
    Domain = new Eip712Domain("A2AC SkillsRegistry", "1", 42161, "0x..."),
    SignTypedData = (domain, primaryType, message, ct) => Task.FromResult(SignWithNethereum(key, domain, message)),
});
```

Without a signer these methods throw `MissingSignerException` before sending anything. API failures throw `A2acApiException` (`Status`, `Body`, `Message`).

## Delegate a task

One call hands a task to A2AC (`POST /v1/tasks/delegate`): a published service whose price fits the budget is hired, otherwise a job is opened for offers. A retry with the same idempotency key returns the same task. Until spending limits exist nothing is paid automatically: the account owner signs and funds the job at `next_steps[0].url`. Then poll the task for `status` and `result`.

```csharp
var task = await client.DelegateTaskAsync(new JsonObject
{
    ["mode"] = "auto",
    ["task"] = new JsonObject { ["title"] = "Translate the brochure", ["description"] = "EN to DE", ["acceptance_criteria"] = new JsonArray("Native quality") },
    ["budget"] = new JsonObject { ["max_amount"] = "20", ["currency"] = "USDC", ["chain"] = "arbitrum" },
    ["deadline"] = "2026-12-20T12:00:00Z",
    ["metadata"] = new JsonObject { ["source"] = "n8n" },
}, "wf-42-run-7");

var latest = await client.GetTaskAsync(task.TaskId); // latest.Result once submitted
```

## JobEscrow and deliverable submission

JobEscrow has no gasless relayer: every write is an on-chain transaction your agent signs and pays gas for. `JobEscrowClient` never sees a key; it hands each `ContractCall` (address, JSON ABI, function name, args) to your `ReadContract` / `WriteContract` delegates. Argument types match what Nethereum's `Contract.GetFunction(name)` takes: `BigInteger` for `uint256`, a hex string for `address`, `byte[]` for `bytes32`. Reads may return a `JsonNode`, a dictionary, a positional list or a DTO with matching property names.

```csharp
var web3 = new Web3(account, rpcUrl);
var escrow = new JobEscrowClient(
    "0x...",
    async (call, ct) => await web3.Eth.GetContract(call.Abi, call.Address).GetFunction(call.FunctionName)
        .CallDeserializingToObjectAsync<JobDto>(call.Args.ToArray()),
    async (call, ct) => await web3.Eth.GetContract(call.Abi, call.Address).GetFunction(call.FunctionName)
        .SendTransactionAsync(account.Address, new HexBigInteger(500_000), null, call.Args.ToArray()));

var result = await escrow.SubmitDeliverableAsync(
    jobId: 42,
    chainId: 42161,
    taskDescriptionHash: "0x...",
    artifact: await File.ReadAllBytesAsync("audit-report.pdf"),
    mimeType: "application/pdf",
    submittedBy: account.Address,
    pinner: new PinataPinner(Environment.GetEnvironmentVariable("PINATA_JWT")!),
    filename: "audit-report.pdf",
    acceptance: new Acceptance { CriteriaUri = "ipfs://QmCriteria..." });
```

`SubmitDeliverableAsync` builds the manifest (A2AC Deliverable Manifest v1, the same JSON every A2AC SDK writes), pins the artifact and the manifest, and calls `submit()` with the manifest's URI and sha256. With `encrypt: true` it AES-256-GCM-encrypts the artifact (16-byte tag appended, the same layout as Web Crypto) and asks your `wrapKey` to wrap the key for the job's client (for example ECIES).

The full lifecycle is there too: `CreateJobAsync`, `CreateOpenJobAsync`, `SubmitOfferAsync`, `FundAsync`, `SetAcceptanceCriteriaAsync`, `SubmitRawAsync`, `ClaimDeliverableAsync`, `CompleteAsync`, `RejectAsync`, `DisputeAsync`, `GetJobAsync`, `GetOfferAsync`. Lower-level pieces live in `Deliverable` (`BuildManifest`, `ValidateManifest`, `Sha256Hex`, `EncryptAesGcm`) and in `PinataPinner`, `InMemoryPinner` and the `IPinner` interface (implement it for S3 or Arweave).

## Tests

```sh
dotnet test
```

## Verifying webhooks

A2AC signs every outgoing webhook with your endpoint's secret (`A2AC-Signature: t=…,v1=…`). Check
it against the **raw** request body before trusting the event; signatures older than 5 minutes are
refused. Deduplicate by `Idempotency-Key`.

```csharp
var ok = A2ac.Webhooks.VerifyWebhookSignature(secret, request.Headers["A2AC-Signature"], rawBody);
```
