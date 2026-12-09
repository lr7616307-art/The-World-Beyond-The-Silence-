using System.Globalization;
using System.Text.Json.Nodes;

namespace Libation.Mobile.Rust;

/// <summary>Builds the Account JSON the Rust core expects from a device-registration response.</summary>
public static class RustAccountFactory
{
    /// <summary>JavaScript-style UTC timestamp, which chrono parses without fuss.</summary>
    public static string FormatTimestamp(DateTimeOffset value)
        => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static JsonObject Build(JsonNode registration, JsonNode locale, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(locale);

        var bearer = Require(registration, "bearer");
        var macDms = Require(registration, "mac_dms");
        var device = Require(registration, "device_info");
        var customer = Require(registration, "customer_info");
        var storeCookie = Require(registration, "store_authentication_cookie");

        var accessToken = Text(bearer, "access_token");
        var refreshToken = Text(bearer, "refresh_token");
        var expiresInSeconds = int.TryParse(Text(bearer, "expires_in"), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var seconds) && seconds > 0 ? seconds : 3600;

        var cookies = new JsonObject();
        if (registration["website_cookies"] is JsonArray websiteCookies)
        {
            foreach (var cookie in websiteCookies)
            {
                var name = cookie?["Name"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(name))
                    cookies[name] = cookie?["Value"]?.GetValue<string>() ?? string.Empty;
            }
        }

        var userId = Text(customer, "user_id");
        var countryCode = Text(locale, "country_code");
        var customerName = FirstNonBlank(Text(customer, "name"), Text(customer, "given_name")) ?? "Audible Account";

        var identity = new JsonObject
        {
            ["access_token"] = new JsonObject
            {
                ["token"] = accessToken,
                ["expires_at"] = FormatTimestamp(now.AddSeconds(expiresInSeconds))
            },
            ["refresh_token"] = refreshToken,
            ["device_private_key"] = Text(macDms, "device_private_key"),
            ["adp_token"] = Text(macDms, "adp_token"),
            ["cookies"] = cookies,
            ["device_serial_number"] = Text(device, "device_serial_number"),
            ["device_type"] = Text(device, "device_type"),
            ["device_name"] = Text(device, "device_name"),
            ["amazon_account_id"] = userId,
            ["store_authentication_cookie"] = Text(storeCookie, "cookie"),
            ["locale"] = locale.DeepClone(),
            ["customer_info"] = customer.DeepClone()
        };

        return new JsonObject
        {
            ["account_id"] = $"{userId}:{countryCode}",
            ["account_name"] = $"{customerName} ({countryCode.ToUpperInvariant()})",
            ["library_scan"] = true,
            ["decrypt_key"] = string.Empty,
            ["locale"] = locale.DeepClone(),
            ["identity"] = identity
        };
    }

    private static JsonNode Require(JsonNode parent, string name)
        => parent[name] ?? throw new InvalidOperationException(
            $"The Audible registration response is missing '{name}'.");

    private static string Text(JsonNode parent, string name)
    {
        var node = parent[name];
        return node is null ? string.Empty : node.ToString();
    }

    private static string? FirstNonBlank(params string[] values)
        => values.Select(v => v.Trim()).FirstOrDefault(v => v.Length > 0);
}
