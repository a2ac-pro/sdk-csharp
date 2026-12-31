using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace A2ac;

public sealed record ManifestArtifact
{
    /// <summary>"aes-256-gcm" or "none".</summary>
    public string Encoding { get; init; } = "none";
    /// <summary>ipfs://&lt;cid&gt;, https://..., ar://...: set when pinned externally.</summary>
    public string? Cid { get; init; }
    /// <summary>Base64, for small results that skip pinning. Exactly one of Cid/Inline is set.</summary>
    public string? Inline { get; init; }
    /// <summary>sha256 of the bytes exactly as stored (the ciphertext when encrypted), 0x-prefixed.</summary>
    public string Sha256 { get; init; } = "";
    public string MimeType { get; init; } = "";
    public long SizeBytes { get; init; }
    /// <summary>Base64 IV, only for aes-256-gcm.</summary>
    public string? Iv { get; init; }
}

/// <summary>The artifact's AES key, wrapped for the job's client (for example ECIES).</summary>
public sealed record EncryptedKey(string Scheme, string Recipient, string Ciphertext);

public sealed record Acceptance
{
    public string? CriteriaUri { get; init; }
    public string? ValidatorScript { get; init; }
    public string? ExpectedFormat { get; init; }
}

/// <summary>A2AC Deliverable Manifest v1: the manifest.json a JobEscrow job's deliverableURI points at.</summary>
public sealed record Manifest
{
    public string ProtocolVersion { get; init; } = Deliverable.ProtocolVersion;
    public string JobId { get; init; } = "";
    public long ChainId { get; init; }
    public string TaskDescriptionHash { get; init; } = "";
    public ManifestArtifact Artifact { get; init; } = new();
    public EncryptedKey? EncryptedKey { get; init; }
    public Acceptance? Acceptance { get; init; }
    public string SubmittedBy { get; init; } = "";
    public string SubmittedAt { get; init; } = "";

    /// <summary>Compact JSON in field order: the bytes to pin and hash.</summary>
    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, Deliverable.ManifestJson);
}

/// <summary>Manifest helpers plus the sha256 and AES-256-GCM primitives the scheme needs.</summary>
public static class Deliverable
{
    public const string ProtocolVersion = "a2ac-deliverable/1";

    internal static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Regex Sha256Pattern = new("^0x[0-9a-f]{64}$", RegexOptions.Compiled);

    /// <summary>sha256 of data as a 0x-prefixed hex string: what JobEscrow's deliverableHash expects.</summary>
    public static string Sha256Hex(ReadOnlySpan<byte> data) => "0x" + Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>A fresh random 256-bit AES key.</summary>
    public static byte[] GenerateAesKey() => RandomNumberGenerator.GetBytes(32);

    /// <summary>Encrypts with a fresh random 96-bit IV. The ciphertext ends with the 16-byte tag, the same layout as Web Crypto.</summary>
    public static (byte[] Ciphertext, byte[] Iv) EncryptAesGcm(ReadOnlySpan<byte> plaintext, byte[] key)
    {
        var iv = RandomNumberGenerator.GetBytes(12);
        var output = new byte[plaintext.Length + 16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(iv, plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length));
        return (output, iv);
    }

    public static byte[] DecryptAesGcm(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> iv, byte[] key)
    {
        if (ciphertext.Length < 16) throw new CryptographicException("The ciphertext is shorter than the GCM tag.");
        var plaintext = new byte[ciphertext.Length - 16];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(iv, ciphertext[..^16], ciphertext[^16..], plaintext);
        return plaintext;
    }

    /// <summary>
    /// Builds a manifest ready to serialize, pin and submit. Pass <paramref name="cid"/> when the
    /// (encrypted) bytes are already pinned, or <paramref name="inline"/> to embed small results.
    /// Pins nothing itself; see JobEscrowClient.SubmitDeliverableAsync for the orchestrated path.
    /// </summary>
    public static Manifest BuildManifest(
        string jobId,
        long chainId,
        string taskDescriptionHash,
        byte[] artifactBytes,
        string mimeType,
        string submittedBy,
        string? cid = null,
        bool inline = false,
        byte[]? iv = null,
        bool encrypted = false,
        EncryptedKey? encryptedKey = null,
        Acceptance? acceptance = null)
    {
        if (cid is null && !inline) throw new InvalidManifestException("either artifact.cid or inline must be set");

        return new Manifest
        {
            JobId = jobId,
            ChainId = chainId,
            TaskDescriptionHash = taskDescriptionHash,
            Artifact = new ManifestArtifact
            {
                Encoding = encrypted ? "aes-256-gcm" : "none",
                Cid = cid,
                Inline = cid is null ? Convert.ToBase64String(artifactBytes) : null,
                Sha256 = Sha256Hex(artifactBytes),
                MimeType = mimeType,
                SizeBytes = artifactBytes.LongLength,
                Iv = iv is null ? null : Convert.ToBase64String(iv),
            },
            EncryptedKey = encryptedKey,
            Acceptance = acceptance,
            SubmittedBy = submittedBy,
            // Same shape as JavaScript's Date.toISOString().
            SubmittedAt = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    /// <summary>Structural validation (would an evaluator have enough to go on?) of a manifest fetched from anywhere.</summary>
    public static Manifest ValidateManifest(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            throw new InvalidManifestException("must be an object");
        }
        if (root is not JsonObject manifest) throw new InvalidManifestException("must be an object");

        static string Text(JsonObject source, string key) =>
            source[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

        if (Text(manifest, "protocolVersion") != ProtocolVersion)
            throw new InvalidManifestException($"protocolVersion must be \"{ProtocolVersion}\"");
        if (Text(manifest, "jobId") == "") throw new InvalidManifestException("jobId is required");
        if (manifest["chainId"] is not JsonValue chain || !chain.TryGetValue<long>(out _))
            throw new InvalidManifestException("chainId is required");
        if (manifest["artifact"] is not JsonObject artifact) throw new InvalidManifestException("artifact is required");

        var encoding = Text(artifact, "encoding");
        if (encoding is not ("aes-256-gcm" or "none"))
            throw new InvalidManifestException("artifact.encoding must be \"aes-256-gcm\" or \"none\"");
        var (cid, inline) = (Text(artifact, "cid"), Text(artifact, "inline"));
        if (cid == "" && inline == "") throw new InvalidManifestException("artifact.cid or artifact.inline is required");
        if (cid != "" && inline != "")
            throw new InvalidManifestException("artifact.cid and artifact.inline are mutually exclusive — set exactly one");
        var sha256 = Text(artifact, "sha256");
        if (sha256 == "") throw new InvalidManifestException("artifact.sha256 is required");
        if (!Sha256Pattern.IsMatch(sha256))
            throw new InvalidManifestException("artifact.sha256 must be a 0x-prefixed 32-byte hex string");
        if (encoding == "aes-256-gcm" && Text(artifact, "iv") == "")
            throw new InvalidManifestException("artifact.iv is required when artifact.encoding is \"aes-256-gcm\"");
        if (Text(manifest, "submittedBy") == "") throw new InvalidManifestException("submittedBy is required");

        return manifest.Deserialize<Manifest>(ManifestJson) ?? throw new InvalidManifestException("must be an object");
    }
}
