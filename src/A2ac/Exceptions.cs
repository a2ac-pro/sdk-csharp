using System.Text.Json;

namespace A2ac;

/// <summary>Thrown for any non-2xx response from the A2AC API.</summary>
public sealed class A2acApiException(string message, int status, JsonElement? body) : Exception(message)
{
    public int Status { get; } = status;

    /// <summary>The decoded JSON body, or null when it wasn't JSON.</summary>
    public JsonElement? Body { get; } = body;
}

/// <summary>
/// Thrown by a method that needs a wallet signature (PurchaseAsync always, InvokeAsync without
/// an API key) when no signer was configured. Thrown before any request is sent.
/// </summary>
public sealed class MissingSignerException(string method) : InvalidOperationException(
    $"{method}() requires wallet-signature auth but no SignTypedData was provided to the client. " +
    "Either pass an ApiKey (for flows that support it) or SignTypedData together with Domain.")
{
    public string Method { get; } = method;
}

/// <summary>Thrown by Deliverable.ValidateManifest/BuildManifest. The message names the field at fault.</summary>
public sealed class InvalidManifestException(string reason) : ArgumentException($"Invalid deliverable manifest: {reason}");
