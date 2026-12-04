using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Libation.Mobile.Core;

public sealed record AudibleCatalogMatch(
    string Title,
    string Author,
    string Narrator,
    string Description,
    string Series,
    string CoverUrl);

/// <summary>
/// Looks a book up in Audible's public catalogue by title (and author when known).
/// Returns a match only when it is clearly the same book; otherwise null and nothing changes.
/// </summary>
public sealed class AudibleCatalogLookup(HttpClient http)
{
    private static readonly string[] Marketplaces = ["com", "co.uk", "in"];

    public static string Normalize(string? value)
        => new((value ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    public async Task<AudibleCatalogMatch?> FindAsync(string title, string? author, CancellationToken ct = default)
    {
        var key = Normalize(title);
        if (key.Length < 3) return null;
        foreach (var market in Marketplaces)
        {
            try
            {
                var url = $"https://api.audible.{market}/1.0/catalog/products?num_results=10" +
                    $"&products_sort_by=Relevance&title={Uri.EscapeDataString(title)}" +
                    "&response_groups=contributors,media,product_desc,series";
                using var response = await http.GetAsync(url, ct);
                if (!response.IsSuccessStatusCode) continue;
                using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                if (!doc.RootElement.TryGetProperty("products", out var products)) continue;
                var match = Pick(products, key, author);
                if (match is not null) return match;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { /* try the next marketplace */ }
        }
        return null;
    }

    private static AudibleCatalogMatch? Pick(JsonElement products, string key, string? author)
    {
        var candidates = new List<AudibleCatalogMatch>();
        foreach (var p in products.EnumerateArray())
        {
            var title = Str(p, "title");
            if (Normalize(title) != key) continue;
            var authors = Names(p, "authors");
            if (!string.IsNullOrWhiteSpace(author))
            {
                var wanted = Normalize(author);
                if (!authors.Split(',').Any(a => Normalize(a) is { Length: > 0 } n && (wanted.Contains(n) || n.Contains(wanted))))
                    continue;
            }
            var series = p.TryGetProperty("series", out var s) && s.ValueKind == JsonValueKind.Array && s.GetArrayLength() > 0
                ? Str(s[0], "title") : string.Empty;
            string cover = string.Empty;
            if (p.TryGetProperty("product_images", out var images) && images.ValueKind == JsonValueKind.Object)
            {
                foreach (var size in new[] { "1024", "500", "252" })
                    if (images.TryGetProperty(size, out var img) && img.ValueKind == JsonValueKind.String)
                    { cover = img.GetString() ?? string.Empty; break; }
            }
            candidates.Add(new AudibleCatalogMatch(
                title, authors, Names(p, "narrators"), CleanHtml(Str(p, "publisher_summary")), series, cover));
        }
        // Conclusive only when exactly one book fits.
        return candidates.Count == 1 ? candidates[0] : null;
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static string Names(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return string.Empty;
        return string.Join(", ", arr.EnumerateArray().Select(x => Str(x, "name")).Where(x => x.Length > 0));
    }

    private static string CleanHtml(string html)
    {
        var text = Regex.Replace(html, "<br\\s*/?>|</p>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "<[^>]+>", string.Empty);
        return System.Net.WebUtility.HtmlDecode(text).Trim();
    }
}
