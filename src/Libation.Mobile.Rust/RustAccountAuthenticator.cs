using System.Globalization;
using System.Text.Json.Nodes;
using Libation.Mobile.Core;

namespace Libation.Mobile.Rust;

/// <summary>
/// Audible sign-in through LibriSync's Rust core: it builds the Amazon authorization URL
/// (PKCE), parses the callback, and registers this app as a device. The password is only
/// ever typed on the Amazon page; this class sees the final callback URL and nothing else.
/// </summary>
public sealed class RustAccountAuthenticator(
    IRustNativeBridge bridge,
    RustAccountStore accounts,
    TimeProvider clock,
    string databasePath,
    Func<CancellationToken, Task>? clearLegacyIdentity = null) : IAccountAuthenticator
{
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(10);
    private readonly object _gate = new();
    private readonly Dictionary<string, PendingLogin> _pending = new(StringComparer.Ordinal);

    public async Task<ExternalSignInChallenge> BeginSignInAsync(
        AccountSignInRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        var localeCode = request.Marketplace.Trim().ToLowerInvariant();
        var locale = await FindLocaleAsync(bridge, localeCode, cancellationToken).ConfigureAwait(false)
            ?? throw new ArgumentException("The selected Audible marketplace is not supported.", nameof(request));

        // An empty serial makes Rust generate one in the format Audible currently accepts.
        var data = await bridge.CallAsync("GenerateOAuthUrl", new JsonObject
        {
            ["locale_code"] = localeCode,
            ["device_serial"] = string.Empty
        }, cancellationToken).ConfigureAwait(false);

        if (!Uri.TryCreate(data.GetProperty("authorization_url").GetString(), UriKind.Absolute, out var authorizationUri)
            || authorizationUri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Audible returned an invalid sign-in URL.");

        var id = Guid.NewGuid().ToString("N");
        var expires = clock.GetUtcNow().Add(ChallengeLifetime);
        var pending = new PendingLogin(
            locale,
            localeCode,
            data.GetProperty("pkce_verifier").GetString() ?? throw new InvalidOperationException("Missing PKCE verifier."),
            data.GetProperty("device_serial").GetString() ?? throw new InvalidOperationException("Missing device serial."),
            expires,
            authorizationUri.Host);
        lock (_gate)
        {
            _pending.Clear();
            _pending.Add(id, pending);
        }

        return new ExternalSignInChallenge(id, authorizationUri, expires);
    }

    public async Task<AccountSession> CompleteSignInAsync(
        string challengeId, string responseUrl, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(challengeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(responseUrl);

        PendingLogin state;
        lock (_gate)
        {
            if (!_pending.Remove(challengeId, out state!))
                throw new InvalidOperationException("The Audible sign-in attempt is missing, expired, or already used.");
        }

        if (state.ExpiresAtUtc <= clock.GetUtcNow())
            throw new InvalidOperationException("The Audible sign-in attempt expired. Start again.");
        if (!Uri.TryCreate(responseUrl, UriKind.Absolute, out var responseUri)
            || !string.Equals(responseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(responseUri.Host)
            || !string.IsNullOrEmpty(responseUri.UserInfo)
            || !responseUri.IsDefaultPort)
            throw new InvalidOperationException("The Audible sign-in response must be an absolute HTTPS URL without embedded credentials.");
        if (!string.Equals(responseUri.Host, state.ExpectedHost, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The Audible sign-in response must come from the selected marketplace's Amazon sign-in host.");

        var parsed = await bridge.CallAsync("ParseOAuthCallback", new JsonObject
        {
            ["callback_url"] = responseUrl
        }, cancellationToken).ConfigureAwait(false);
        var authorizationCode = parsed.GetProperty("authorization_code").GetString()
            ?? throw new InvalidOperationException("Audible did not return an authorization code.");

        var registration = await bridge.CallAsync("ExchangeAuthCode", new JsonObject
        {
            ["locale_code"] = state.LocaleCode,
            ["authorization_code"] = authorizationCode,
            ["device_serial"] = state.DeviceSerial,
            ["pkce_verifier"] = state.PkceVerifier
        }, cancellationToken).ConfigureAwait(false);

        var account = RustAccountFactory.Build(
            JsonNode.Parse(registration.GetRawText())!,
            state.Locale,
            clock.GetUtcNow());
        await accounts.SaveAsync(account, cancellationToken).ConfigureAwait(false);

        // The previous Libation-registered identity cannot download any more; drop it.
        if (clearLegacyIdentity is not null)
        {
            try { await clearLegacyIdentity(cancellationToken).ConfigureAwait(false); }
            catch (Exception) { /* Best effort: a stale legacy record is harmless. */ }
        }

        return ToSession(account);
    }

    public async Task<AccountSession> RefreshAsync(
        AccountSession currentSession, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(currentSession);
        var account = await accounts.LoadAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("No saved Audible identity is available. Sign in again.");
        account = await RustTokenRefresher.RefreshAsync(bridge, accounts, account, clock, cancellationToken)
            .ConfigureAwait(false);
        return ToSession(account);
    }

    public Task<bool> HasRestorableIdentityAsync(CancellationToken cancellationToken = default)
        => accounts.HasAccountAsync(cancellationToken);

    public Task CancelSignInAsync(string challengeId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(challengeId);
        lock (_gate) _pending.Remove(challengeId);
        return Task.CompletedTask;
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await accounts.ClearAsync(cancellationToken).ConfigureAwait(false);
        if (clearLegacyIdentity is not null)
            await clearLegacyIdentity(cancellationToken).ConfigureAwait(false);

        // The synced catalogue copy belongs to the account that was just removed.
        foreach (var path in new[] { databasePath, databasePath + "-wal", databasePath + "-shm", databasePath + "-journal" })
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { /* Rust recreates it on the next sync. */ }
        }
    }

    internal static AccountSession ToSession(JsonObject account)
    {
        var identity = account["identity"] as JsonObject
            ?? throw new InvalidOperationException("The saved Audible account has no identity.");
        var accessToken = identity["access_token"] as JsonObject
            ?? throw new InvalidOperationException("The saved Audible account has no access token.");
        var expires = DateTimeOffset.Parse(
            accessToken["expires_at"]!.GetValue<string>(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        return new AccountSession(
            account["account_id"]!.GetValue<string>(),
            accessToken["token"]!.GetValue<string>(),
            identity["refresh_token"]!.GetValue<string>(),
            expires);
    }

    private static async Task<JsonNode?> FindLocaleAsync(
        IRustNativeBridge bridge, string localeCode, CancellationToken cancellationToken)
    {
        var data = await bridge.CallAsync("GetSupportedLocales", null, cancellationToken).ConfigureAwait(false);
        foreach (var locale in data.GetProperty("locales").EnumerateArray())
        {
            if (string.Equals(locale.GetProperty("country_code").GetString(), localeCode, StringComparison.OrdinalIgnoreCase))
                return JsonNode.Parse(locale.GetRawText());
        }
        return null;
    }

    private sealed record PendingLogin(
        JsonNode Locale,
        string LocaleCode,
        string PkceVerifier,
        string DeviceSerial,
        DateTimeOffset ExpiresAtUtc,
        string ExpectedHost);
}

/// <summary>Refreshes the access token ourselves so Rust never has to write it to its database.</summary>
internal static class RustTokenRefresher
{
    /// <summary>
    /// Rust refreshes (and saves the account into its SQLite file) when fewer than 30 minutes
    /// remain. Refreshing here below this larger margin keeps tokens in the encrypted store only.
    /// </summary>
    public static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(40);

    public static async Task<JsonObject> RefreshAsync(
        IRustNativeBridge bridge,
        RustAccountStore accounts,
        JsonObject account,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var identity = account["identity"] as JsonObject
            ?? throw new InvalidOperationException("The saved Audible account has no identity.");
        var localeCode = (identity["locale"] ?? account["locale"])?["country_code"]?.GetValue<string>()
            ?? throw new InvalidOperationException("The saved Audible account has no marketplace.");

        var data = await bridge.CallAsync("RefreshAccessToken", new JsonObject
        {
            ["locale_code"] = localeCode,
            ["refresh_token"] = identity["refresh_token"]!.GetValue<string>(),
            ["device_serial"] = identity["device_serial_number"]!.GetValue<string>()
        }, cancellationToken).ConfigureAwait(false);

        var seconds = data.TryGetProperty("expires_in", out var expiresIn) && expiresIn.TryGetInt64(out var value) && value > 0
            ? value : 3600;
        identity["access_token"] = new JsonObject
        {
            ["token"] = data.GetProperty("access_token").GetString(),
            ["expires_at"] = RustAccountFactory.FormatTimestamp(clock.GetUtcNow().AddSeconds(seconds))
        };
        if (data.TryGetProperty("refresh_token", out var newRefresh) && newRefresh.ValueKind == System.Text.Json.JsonValueKind.String
            && !string.IsNullOrWhiteSpace(newRefresh.GetString()))
            identity["refresh_token"] = newRefresh.GetString();

        await accounts.SaveAsync(account, cancellationToken).ConfigureAwait(false);
        return account;
    }

    public static bool NeedsRefresh(JsonObject account, TimeProvider clock)
    {
        var text = account["identity"]?["access_token"]?["expires_at"]?.GetValue<string>();
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var expires))
            return true;
        return expires - clock.GetUtcNow() < RefreshMargin;
    }
}
