using System.Text.Json.Nodes;

namespace Libation.Mobile.Rust;

/// <summary>The parts of the app's saved Audible identity the Rust core needs.</summary>
public sealed record SavedIdentityFields(
    string LocaleName,
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAtUtc,
    string RefreshToken,
    string PrivateKey,
    string AdpToken,
    IReadOnlyList<KeyValuePair<string, string>> Cookies,
    string DeviceSerialNumber,
    string DeviceType,
    string DeviceName,
    string AmazonAccountId,
    string StoreAuthenticationCookie);

/// <summary>Turns the app's saved identity into the Account JSON the Rust core expects.</summary>
public static class SavedIdentityRustAccount
{
    /// <summary>Maps AudibleApi locale names (and plain country codes) to Rust country codes.</summary>
    public static string ToCountryCode(string localeName)
    {
        var name = (localeName ?? string.Empty).Trim().ToLowerInvariant();
        return name switch
        {
            "us" or "united states" => "us",
            "uk" or "united kingdom" => "uk",
            "germany" or "de" => "de",
            "canada" or "ca" => "ca",
            "australia" or "au" => "au",
            "france" or "fr" => "fr",
            "japan" or "jp" => "jp",
            "italy" or "it" => "it",
            "india" or "in" => "in",
            "spain" or "es" => "es",
            "brazil" or "br" => "br",
            _ => throw new InvalidOperationException(
                "This Audible marketplace is not supported by the download engine.")
        };
    }

    public static string HomeRegion(string countryCode) => countryCode switch
    {
        "jp" or "au" or "in" => "FE",
        "uk" or "de" or "fr" or "it" or "es" => "EU",
        _ => "NA"
    };

    public static JsonObject Build(SavedIdentityFields saved, JsonNode locale)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(locale);
        var countryCode = ToCountryCode(saved.LocaleName);

        var cookies = new JsonObject();
        foreach (var cookie in saved.Cookies)
            cookies[cookie.Key] = cookie.Value;

        var customer = new JsonObject
        {
            ["account_pool"] = "Amazon",
            ["user_id"] = saved.AmazonAccountId,
            ["home_region"] = HomeRegion(countryCode),
            ["name"] = "Audible Account",
            ["given_name"] = string.Empty
        };

        var identity = new JsonObject
        {
            ["access_token"] = new JsonObject
            {
                ["token"] = saved.AccessToken,
                ["expires_at"] = RustAccountFactory.FormatTimestamp(saved.AccessTokenExpiresAtUtc)
            },
            ["refresh_token"] = saved.RefreshToken,
            ["device_private_key"] = saved.PrivateKey,
            ["adp_token"] = saved.AdpToken,
            ["cookies"] = cookies,
            ["device_serial_number"] = saved.DeviceSerialNumber,
            ["device_type"] = saved.DeviceType,
            ["device_name"] = saved.DeviceName,
            ["amazon_account_id"] = saved.AmazonAccountId,
            ["store_authentication_cookie"] = saved.StoreAuthenticationCookie,
            ["locale"] = locale.DeepClone(),
            ["customer_info"] = customer.DeepClone()
        };

        return new JsonObject
        {
            ["account_id"] = $"{saved.AmazonAccountId}:{countryCode}",
            ["account_name"] = $"Audible ({countryCode.ToUpperInvariant()})",
            ["library_scan"] = true,
            ["decrypt_key"] = string.Empty,
            ["locale"] = locale.DeepClone(),
            ["identity"] = identity
        };
    }
}
