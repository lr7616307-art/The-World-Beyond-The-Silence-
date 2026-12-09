namespace Libation.Mobile.Core;

/// <summary>Validated marketplace URL and navigation policy for the embedded Audible title page.</summary>
public static class AudibleMarketplacePageAddress
{
    private sealed record Marketplace(string AudibleDomain, string AmazonDomain);
    private const string SourceCode = "ASSORAP0511160007";

    private static readonly IReadOnlyDictionary<string, Marketplace> Marketplaces =
        new Dictionary<string, Marketplace>(StringComparer.OrdinalIgnoreCase)
        {
            ["us"] = new("audible.com", "amazon.com"),
            ["uk"] = new("audible.co.uk", "amazon.co.uk"),
            ["de"] = new("audible.de", "amazon.de"),
            ["fr"] = new("audible.fr", "amazon.fr"),
            ["ca"] = new("audible.ca", "amazon.ca"),
            ["au"] = new("audible.com.au", "amazon.com.au"),
            ["it"] = new("audible.it", "amazon.it"),
            ["es"] = new("audible.es", "amazon.es"),
            ["in"] = new("audible.in", "amazon.in"),
            ["jp"] = new("audible.co.jp", "amazon.co.jp"),
            ["br"] = new("audible.com.br", "amazon.com.br")
        };

    public static Uri CreateTitlePageUri(string asin, string marketplace)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asin);
        if (!Marketplaces.TryGetValue((marketplace ?? string.Empty).Trim(), out var selected))
            throw new ArgumentException("The selected Audible marketplace is not supported.", nameof(marketplace));
        var normalizedAsin = asin.Trim().ToUpperInvariant();
        if (normalizedAsin.Length != 10 || normalizedAsin.Any(character => !char.IsAsciiLetterOrDigit(character)))
            throw new ArgumentException("The Audible product identifier is invalid.", nameof(asin));
        return new Uri($"https://www.{selected.AudibleDomain}/pd/{normalizedAsin}?source_code={SourceCode}", UriKind.Absolute);
    }

    /// <summary>The marketplace's own search page, used when a title's direct page is not available in that store.</summary>
    public static Uri CreateSearchPageUri(string title, string marketplace)
    {
        if (!Marketplaces.TryGetValue((marketplace ?? string.Empty).Trim(), out var selected))
            throw new ArgumentException("The selected Audible marketplace is not supported.", nameof(marketplace));
        return new Uri($"https://www.{selected.AudibleDomain}/search?keywords={Uri.EscapeDataString((title ?? string.Empty).Trim())}", UriKind.Absolute);
    }

    public static IReadOnlyList<string> GetCookieDomains(string marketplace)
    {
        if (!Marketplaces.TryGetValue((marketplace ?? string.Empty).Trim(), out var selected))
            throw new ArgumentException("The selected Audible marketplace is not supported.", nameof(marketplace));
        return new[] { selected.AudibleDomain, selected.AmazonDomain, "amazon.com" }
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static bool IsAllowedNavigation(Uri uri, string marketplace)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)
            || !Marketplaces.TryGetValue((marketplace ?? string.Empty).Trim(), out var selected))
            return false;
        return HostMatches(uri.Host, selected.AudibleDomain)
            || HostMatches(uri.Host, selected.AmazonDomain)
            || HostMatches(uri.Host, "amazon.com");
    }

    private static bool HostMatches(string actualHost, string allowedDomain)
    {
        var host = actualHost.TrimEnd('.');
        return string.Equals(host, allowedDomain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + allowedDomain, StringComparison.OrdinalIgnoreCase);
    }
}
