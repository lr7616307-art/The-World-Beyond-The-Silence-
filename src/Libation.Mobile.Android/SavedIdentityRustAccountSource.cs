using System.Text.Json.Nodes;
using Dinah.Core;
using Libation.Mobile.Audible;
using Libation.Mobile.Rust;

namespace Libation.Mobile.Android;

/// <summary>
/// Gives the download engine the Audible identity the app already saved at sign-in, so no
/// second login is needed. Token refresh stays with the app's own identity maintainer, which
/// keeps the saved identity as the single source of truth for rotating tokens.
/// </summary>
internal sealed class SavedIdentityRustAccountSource(
    AudibleIdentitySnapshotStore snapshots,
    IAudibleTokenRefresher tokenRefresher,
    IRustNativeBridge bridge) : IRustAccountSource
{
    public async Task<JsonObject> LoadFreshAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await snapshots.LoadAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new DownloadAccountMissingException();

        var identity = AudibleIdentitySnapshotMapper.Restore(snapshot);
        var maintainer = new AudibleIdentityMaintainer(identity, tokenRefresher, new SystemDateTime(), snapshots);
        await maintainer.GetAccessTokenAsync().ConfigureAwait(false);

        // The maintainer may have rotated the tokens and saved them; read the result back.
        snapshot = await snapshots.LoadAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new DownloadAccountMissingException();

        var countryCode = SavedIdentityRustAccount.ToCountryCode(snapshot.LocaleName);
        var locales = await bridge.CallAsync("GetSupportedLocales", null, cancellationToken).ConfigureAwait(false);
        JsonNode? locale = null;
        foreach (var candidate in locales.GetProperty("locales").EnumerateArray())
        {
            if (string.Equals(candidate.GetProperty("country_code").GetString(), countryCode,
                    StringComparison.OrdinalIgnoreCase))
            {
                locale = JsonNode.Parse(candidate.GetRawText());
                break;
            }
        }
        if (locale is null)
            throw new InvalidOperationException("The Audible marketplace is not known to the download engine.");

        return SavedIdentityRustAccount.Build(new SavedIdentityFields(
            snapshot.LocaleName,
            snapshot.AccessToken,
            snapshot.AccessTokenExpiresAtUtc,
            snapshot.RefreshToken,
            snapshot.PrivateKey,
            snapshot.AdpToken,
            snapshot.Cookies.Select(c => new KeyValuePair<string, string>(c.Name, c.Value)).ToArray(),
            snapshot.DeviceSerialNumber ?? string.Empty,
            snapshot.DeviceType ?? string.Empty,
            snapshot.DeviceName ?? string.Empty,
            snapshot.AmazonAccountId ?? string.Empty,
            snapshot.StoreAuthenticationCookie), locale);
    }
}

internal sealed class DownloadAccountMissingException()
    : global::Libation.Mobile.Core.DownloadFailureException("No saved Audible account is available. Sign in to Audible, sync your library, and retry.");
