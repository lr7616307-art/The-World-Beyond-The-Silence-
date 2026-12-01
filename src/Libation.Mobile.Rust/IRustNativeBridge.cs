using System.Text.Json;
using System.Text.Json.Nodes;

namespace Libation.Mobile.Rust;

/// <summary>
/// Boundary to LibriSync's Rust core. Every Rust function takes one JSON string and returns
/// {"success":true,"data":{...}} or {"success":false,"error":"..."}.
/// </summary>
public interface IRustNativeBridge
{
    /// <summary>
    /// Calls the Rust function named <c>native{function}</c> (for example "GetBooks").
    /// Blocks until Rust finishes, so callers run it off the UI thread.
    /// </summary>
    string Invoke(string function, string parametersJson);
}

public sealed class RustBridgeException(string message, string? errorCode = null) : Exception(message)
{
    /// <summary>Stable machine-readable code from the Rust core, for example "license_throttled".</summary>
    public string? ErrorCode { get; } = errorCode;
}

public static class RustBridgeExtensions
{
    /// <summary>Runs a Rust call on a pool thread and returns its unwrapped "data" element.</summary>
    public static Task<JsonElement> CallAsync(
        this IRustNativeBridge bridge,
        string function,
        JsonNode? parameters = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentException.ThrowIfNullOrWhiteSpace(function);
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = bridge.Invoke(function, parameters?.ToJsonString() ?? "{}");
            return RustResponse.Unwrap(response);
        }, cancellationToken);
    }
}

public static class RustResponse
{
    /// <summary>Returns the "data" element of a successful response, or throws the Rust error.</summary>
    public static JsonElement Unwrap(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("success", out var success)
            && success.ValueKind == JsonValueKind.True)
        {
            return root.TryGetProperty("data", out var data) ? data.Clone() : default;
        }

        var message = root.ValueKind == JsonValueKind.Object
                      && root.TryGetProperty("error", out var error)
                      && error.ValueKind == JsonValueKind.String
            ? error.GetString()
            : null;
        var code = root.ValueKind == JsonValueKind.Object
                   && root.TryGetProperty("error_code", out var errorCode)
                   && errorCode.ValueKind == JsonValueKind.String
            ? errorCode.GetString()
            : null;
        throw new RustBridgeException(string.IsNullOrWhiteSpace(message)
            ? "The Rust core returned an error without a message."
            : message, code);
    }
}
