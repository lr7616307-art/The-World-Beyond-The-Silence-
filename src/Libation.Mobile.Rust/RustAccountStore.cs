using System.Text;
using System.Text.Json.Nodes;
using Libation.Mobile.Core;

namespace Libation.Mobile.Rust;

/// <summary>
/// Keeps the Audible account (tokens, device key, cookies) in the encrypted secret store.
/// The secret store caps one value at 16 KiB and an account can exceed that, so the JSON is
/// split across numbered chunks. Rust's own SQLite database never receives this account.
/// </summary>
public sealed class RustAccountStore(ISecretStore secrets)
{
    private const string CountKey = "rust.audible.account.v1.count";
    private const string ChunkKeyPrefix = "rust.audible.account.v1.part.";
    private const int ChunkCharacters = 6 * 1024; // well under 16 KiB even at 2 bytes per char
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<JsonObject?> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var countText = await secrets.GetAsync(CountKey, cancellationToken).ConfigureAwait(false);
            if (!int.TryParse(countText, out var count) || count <= 0 || count > 64)
                return null;

            var builder = new StringBuilder();
            for (var i = 0; i < count; i++)
            {
                var part = await secrets.GetAsync(ChunkKeyPrefix + i, cancellationToken).ConfigureAwait(false);
                if (part is null) return null; // partial write: treat as not signed in
                builder.Append(part);
            }

            return JsonNode.Parse(builder.ToString()) as JsonObject;
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> HasAccountAsync(CancellationToken cancellationToken = default)
        => await LoadAsync(cancellationToken).ConfigureAwait(false) is not null;

    public async Task SaveAsync(JsonObject account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        var json = account.ToJsonString();
        var chunks = new List<string>();
        for (var offset = 0; offset < json.Length; offset += ChunkCharacters)
            chunks.Add(json.Substring(offset, Math.Min(ChunkCharacters, json.Length - offset)));
        if (chunks.Count > 64)
            throw new InvalidOperationException("The Audible account data is too large to store securely.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previousCount = int.TryParse(
                await secrets.GetAsync(CountKey, cancellationToken).ConfigureAwait(false), out var p) ? p : 0;

            // Write the parts first and the count last, so a crash leaves the old account intact.
            for (var i = 0; i < chunks.Count; i++)
                await secrets.SetAsync(ChunkKeyPrefix + i, chunks[i], cancellationToken).ConfigureAwait(false);
            await secrets.SetAsync(CountKey, chunks.Count.ToString(), cancellationToken).ConfigureAwait(false);

            for (var i = chunks.Count; i < previousCount; i++)
                await secrets.RemoveAsync(ChunkKeyPrefix + i, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var countText = await secrets.GetAsync(CountKey, cancellationToken).ConfigureAwait(false);
            var count = int.TryParse(countText, out var parsed) ? Math.Clamp(parsed, 0, 64) : 0;
            await secrets.RemoveAsync(CountKey, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < count; i++)
                await secrets.RemoveAsync(ChunkKeyPrefix + i, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
