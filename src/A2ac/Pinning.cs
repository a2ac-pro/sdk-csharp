using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;

namespace A2ac;

/// <summary>Where pinned bytes ended up.</summary>
/// <param name="Cid">The content identifier.</param>
/// <param name="Uri">Ready to pass as the on-chain deliverableURI / acceptanceCriteriaURI.</param>
public sealed record PinResult(string Cid, string Uri);

/// <summary>
/// Stores bytes somewhere addressable. deliverableURI is an opaque string on-chain, so any
/// backend works: implement this for S3 or Arweave the way PinataPinner wraps Pinata.
/// </summary>
public interface IPinner
{
    Task<PinResult> PinAsync(byte[] data, string? filename = null, string? mimeType = null, CancellationToken cancellationToken = default);
}

/// <summary>Pins to IPFS through Pinata's REST API. The JWT is a Pinata API key, never a wallet key.</summary>
public sealed class PinataPinner(string jwt, HttpClient? httpClient = null, string endpoint = PinataPinner.DefaultEndpoint) : IPinner
{
    public const string DefaultEndpoint = "https://api.pinata.cloud/pinning/pinFileToIPFS";

    private readonly HttpClient _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(120) };

    public async Task<PinResult> PinAsync(byte[] data, string? filename = null, string? mimeType = null, CancellationToken cancellationToken = default)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(data);
        file.Headers.ContentType = new MediaTypeHeaderValue(mimeType ?? "application/octet-stream");
        form.Add(file, "file", (filename ?? "artifact").Replace("\"", ""));

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Pinata pin failed with status {(int)response.StatusCode}: {raw}", null, response.StatusCode);
        }

        string? cid = null;
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.TryGetProperty("IpfsHash", out var hash)) cid = hash.GetString();
        }
        catch (JsonException)
        {
        }
        if (string.IsNullOrEmpty(cid)) throw new InvalidOperationException($"Pinata returned no IpfsHash: {raw}");
        return new PinResult(cid, "ipfs://" + cid);
    }
}

/// <summary>Keeps pinned bytes in memory, for tests and local dev. Nothing else can resolve its mem:// URIs.</summary>
public sealed class InMemoryPinner : IPinner
{
    private int _count;

    public ConcurrentDictionary<string, byte[]> Pinned { get; } = new();

    public Task<PinResult> PinAsync(byte[] data, string? filename = null, string? mimeType = null, CancellationToken cancellationToken = default)
    {
        var cid = $"mem-{Interlocked.Increment(ref _count)}";
        Pinned[cid] = data.ToArray();
        return Task.FromResult(new PinResult(cid, "mem://" + cid));
    }
}
