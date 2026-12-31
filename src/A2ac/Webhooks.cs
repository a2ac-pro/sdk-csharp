using System.Security.Cryptography;
using System.Text;

namespace A2ac;

/// <summary>
/// issue #110: verify an A2AC outgoing webhook. <c>A2AC-Signature</c> is
/// <c>t=&lt;unix seconds&gt;,v1=&lt;hex HMAC-SHA256(secret, "&lt;t&gt;.&lt;raw body&gt;")&gt;</c>; a <c>t</c>
/// further than <paramref name="toleranceSeconds"/> from now is refused (replay). Pass the raw body as received.
/// </summary>
public static class Webhooks
{
    public static bool VerifyWebhookSignature(string secret, string header, byte[] rawBody, long toleranceSeconds = 300, long? nowSeconds = null)
    {
        long? timestamp = null;
        var signatures = new List<string>();
        foreach (var part in header.Split(','))
        {
            var pair = part.Trim().Split('=', 2);
            if (pair.Length != 2) continue;
            if (pair[0] == "t" && pair[1].Length > 0 && pair[1].All(char.IsAsciiDigit) && long.TryParse(pair[1], out var parsed)) timestamp = parsed;
            else if (pair[0] == "v1") signatures.Add(pair[1]);
        }
        var now = nowSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (timestamp is null || Math.Abs(now - timestamp.Value) > toleranceSeconds) return false;

        var prefix = Encoding.ASCII.GetBytes($"{timestamp.Value}.");
        var message = new byte[prefix.Length + rawBody.Length];
        prefix.CopyTo(message, 0);
        rawBody.CopyTo(message, prefix.Length);
        var expected = Encoding.ASCII.GetBytes(Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), message)).ToLowerInvariant());

        return signatures.Any(signature => CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(signature)));
    }

    public static bool VerifyWebhookSignature(string secret, string header, string rawBody, long toleranceSeconds = 300, long? nowSeconds = null) =>
        VerifyWebhookSignature(secret, header, Encoding.UTF8.GetBytes(rawBody), toleranceSeconds, nowSeconds);
}
