using System.Text.Json.Nodes;

namespace Libation.Mobile.Rust;

/// <summary>Supplies an Account JSON for the Rust core whose access token is still valid.</summary>
public interface IRustAccountSource
{
    Task<JsonObject> LoadFreshAsync(CancellationToken cancellationToken = default);
}
