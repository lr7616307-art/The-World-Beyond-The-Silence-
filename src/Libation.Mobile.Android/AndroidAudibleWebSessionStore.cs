using System.Text;
using System.Text.RegularExpressions;
using Android.Webkit;
using Libation.Mobile.Core;

namespace Libation.Mobile.Android;

/// <summary>Stores website cookies only through the Android Keystore-backed secret store.</summary>
internal sealed class AndroidAudibleWebSessionStore(ISecretStore secrets)
{
    private const string KeyPrefix = "audible.web.cookies.v1.";
    private static readonly Regex CookieName = new(@"^[A-Za-z0-9!#$%&'*+.^_|~-]+$", RegexOptions.Compiled);
    private readonly ISecretStore _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));

    public async Task RestoreAsync(string marketplace, CookieManager manager, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manager);
        foreach (var domain in AudibleMarketplacePageAddress.GetCookieDomains(marketplace))
        {
            var saved = await _secrets.GetAsync(KeyFor(marketplace, domain), cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(saved)) continue;
            var origin = $"https://www.{domain}/";
            foreach (var (name, value) in ParseCookieHeader(saved))
                manager.SetCookie(origin, $"{name}={value}; Domain=.{domain}; Path=/; Secure; HttpOnly; SameSite=Lax");
        }
        manager.Flush();
    }

    public void Save(string marketplace, CookieManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        foreach (var domain in AudibleMarketplacePageAddress.GetCookieDomains(marketplace))
        {
            var cookieHeader = manager.GetCookie($"https://www.{domain}/");
            if (string.IsNullOrWhiteSpace(cookieHeader)) continue;
            if (Encoding.UTF8.GetByteCount(cookieHeader) > 15 * 1024)
            {
                DiagnosticLog.Write("audible web cookie snapshot exceeded secure-store limit; existing saved cookies retained");
                continue;
            }
            try { _secrets.SetAsync(KeyFor(marketplace, domain), cookieHeader).GetAwaiter().GetResult(); }
            catch (Exception exception) { DiagnosticLog.Write("audible web session save failed: " + exception.GetType().Name); }
        }
        manager.Flush();
    }

    private static string KeyFor(string marketplace, string domain)
        => KeyPrefix + marketplace.Trim().ToLowerInvariant() + "." + domain.ToLowerInvariant();

    private static IReadOnlyList<(string Name, string Value)> ParseCookieHeader(string header)
    {
        var result = new List<(string Name, string Value)>();
        foreach (var segment in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = segment.IndexOf('=');
            if (equals <= 0) continue;
            var name = segment[..equals].Trim();
            var value = segment[(equals + 1)..].Trim();
            if (!CookieName.IsMatch(name) || value.Contains(';') || value.Contains('\r') || value.Contains('\n'))
                continue;
            result.Add((name, value));
        }
        return result;
    }
}
