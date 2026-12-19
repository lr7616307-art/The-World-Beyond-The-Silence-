using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Libation.Mobile.Core;

public sealed record AudibleSearchResult(
    string Asin,
    string Title,
    string Author,
    string Narrator,
    string Description,
    string Series,
    string CoverUrl,
    string Length,
    bool? InMembership = null,
    string Language = "",
    bool IsPodcast = false);

public sealed record AudibleSearchPage(IReadOnlyList<AudibleSearchResult> Results, int Market, bool HasMore);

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
    // Keep the India/US/UK indices stable; the selected account marketplace determines
    // which Audible catalogue supplies the ASINs that will later be opened in that store.
    private static readonly string[] Marketplaces = ["com", "co.uk", "in", "de", "fr", "ca", "com.au", "it", "es", "co.jp", "com.br"];

    public static int GetMarketIndex(string? marketplace)
        => (marketplace ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "us" or "com" => 0,
            "uk" or "co.uk" => 1,
            "in" => 2,
            "de" => 3,
            "fr" => 4,
            "ca" => 5,
            "au" or "com.au" => 6,
            "it" => 7,
            "es" => 8,
            "jp" or "co.jp" => 9,
            "br" or "com.br" => 10,
            _ => throw new ArgumentException("The selected Audible marketplace is not supported.", nameof(marketplace))
        };

    public static string Normalize(string? value)
        => new((value ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static readonly Regex NoiseRegex = new(
        @"\(.*?\)|\[.*?\]|\b(unabridged|abridged|audiobook|audio book|full|complete|book|part|vol(ume)?|disc|cd|mp3|m4b|aax|aaxc|hq|\d+\s*kbps)\b|[_\.]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Lower-case words of a title with file/format noise removed.</summary>
    public static string[] Words(string? value)
    {
        var text = NoiseRegex.Replace((value ?? string.Empty).Replace('_', ' '), " ");
        return Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{Nd}]+")
            .Where(w => w.Length > 0 && w is not ("the" or "a" or "an" or "of" or "and"))
            .ToArray();
    }

    /// <summary>0..1 similarity of two titles; subtitles after ':' or ' - ' are ignored on the longer side.</summary>
    public static double TitleScore(string? wanted, string? candidate)
    {
        var a = Words(wanted); var b = Words(candidate);
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a.SequenceEqual(b)) return 1;
        var sa = new HashSet<string>(a); var sb = new HashSet<string>(b);
        var common = sa.Intersect(sb).Count();
        var jaccard = common / (double)sa.Union(sb).Count();
        // Candidate with subtitle: all of the shorter title's words are present.
        var contained = common / (double)Math.Min(sa.Count, sb.Count);
        return Math.Max(jaccard, contained >= 1 ? 0.85 : contained * 0.7);
    }

    public static bool AuthorMatches(string? wanted, string? candidates)
    {
        var w = Normalize(wanted);
        if (w.Length == 0 || string.IsNullOrWhiteSpace(candidates)) return true;
        return candidates.Split(',').Any(x => Normalize(x) is { Length: > 0 } n && (w.Contains(n) || n.Contains(w)));
    }

    public async Task<AudibleCatalogMatch?> FindAsync(string title, string? author, CancellationToken ct = default)
    {
        var key = title ?? string.Empty;
        if (Normalize(key).Length < 3) return null;
        foreach (var market in Marketplaces)
        {
            try
            {
                var url = $"https://api.audible.{market}/1.0/catalog/products?num_results=10" +
                    $"&products_sort_by=Relevance&title={Uri.EscapeDataString(string.Join(' ', Words(title)))}" +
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

    public const int SearchPageSize = 30;
    private const string SearchGroups = "contributors,media,product_desc,series,product_attrs,price";

    /// <summary>One page from the selected Audible catalogue. Reuse the returned market index for later pages; -1 is reserved for legacy cross-market searches.</summary>
    public async Task<AudibleSearchPage> SearchPageAsync(string query, int page, int marketIndex = -1, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return new AudibleSearchPage([], marketIndex, false);
        if (marketIndex < -1 || marketIndex >= Marketplaces.Length)
            throw new ArgumentOutOfRangeException(nameof(marketIndex));
        var markets = marketIndex >= 0 ? new[] { marketIndex } : Enumerable.Range(0, Marketplaces.Length).ToArray();
        foreach (var index in markets)
        {
            try
            {
                var baseUrl = $"https://api.audible.{Marketplaces[index]}/1.0/catalog/products?num_results={SearchPageSize}&page={page}&products_sort_by=Relevance" +
                    $"&keywords={Uri.EscapeDataString(query.Trim())}&response_groups={SearchGroups}";
                // "product_plans" says whether a title is included with membership; if Audible refuses it, search without.
                var response = await http.GetAsync(baseUrl + ",product_plans", ct);
                if (!response.IsSuccessStatusCode) { response.Dispose(); response = await http.GetAsync(baseUrl, ct); }
                using var _ = response;
                if (!response.IsSuccessStatusCode) continue;
                using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                if (!doc.RootElement.TryGetProperty("products", out var products) || products.ValueKind != JsonValueKind.Array) continue;
                var results = ParseProducts(products);
                if (results.Count > 0 || page > 0) return new AudibleSearchPage(results, index, products.GetArrayLength() > 0); // Audible may return fewer than asked per page; keep going until a page is empty
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { /* try the next marketplace */ }
        }
        return new AudibleSearchPage([], marketIndex, false);
    }

    /// <summary>First page only (kept for callers that do not page).</summary>
    public async Task<IReadOnlyList<AudibleSearchResult>> SearchAsync(string query, CancellationToken ct = default)
        => (await SearchPageAsync(query, 0, -1, ct)).Results;

    /// <summary>
    /// Everything Audible's public catalogue says about one title, straight from Audible (not from any library).
    /// This is the fallback used whenever a title is not in the account's own library.
    /// </summary>
    public async Task<AudibleSearchResult?> GetByAsinAsync(string asin, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(asin)) return null;
        foreach (var market in Marketplaces)
        {
            try
            {
                var url = $"https://api.audible.{market}/1.0/catalog/products?asins={Uri.EscapeDataString(asin)}&response_groups={SearchGroups},product_plans";
                var response = await http.GetAsync(url, ct);
                if (!response.IsSuccessStatusCode) { response.Dispose(); response = await http.GetAsync(url.Replace(",product_plans", string.Empty), ct); }
                using var _ = response;
                if (!response.IsSuccessStatusCode) continue;
                using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                if (!doc.RootElement.TryGetProperty("products", out var products) || products.ValueKind != JsonValueKind.Array) continue;
                var found = ParseProducts(products).FirstOrDefault(r => string.Equals(r.Asin, asin, StringComparison.OrdinalIgnoreCase));
                // A marketplace that merely knows the ASIN returns it with no description; keep looking for a richer answer.
                if (found is not null && found.Description.Length > 0) return found;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { }
        }
        return null;
    }

    private static List<AudibleSearchResult> ParseProducts(JsonElement products)
    {
        var results = new List<AudibleSearchResult>();
        foreach (var p in products.EnumerateArray())
        {
            var asin = Str(p, "asin");
            var title = Str(p, "title");
            if (asin.Length == 0 || title.Length == 0) continue;
            var series = p.TryGetProperty("series", out var s) && s.ValueKind == JsonValueKind.Array && s.GetArrayLength() > 0
                ? Str(s[0], "title") : string.Empty;
            var cover = string.Empty;
            if (p.TryGetProperty("product_images", out var images) && images.ValueKind == JsonValueKind.Object)
                foreach (var size in new[] { "500", "252", "1024" })
                    if (images.TryGetProperty(size, out var img) && img.ValueKind == JsonValueKind.String)
                    { cover = img.GetString() ?? string.Empty; break; }
            var length = string.Empty;
            if (p.TryGetProperty("runtime_length_min", out var rt) && rt.ValueKind == JsonValueKind.Number && rt.TryGetInt32(out var minutes) && minutes > 0)
                length = minutes >= 60 ? $"{minutes / 60}h {minutes % 60}m" : $"{minutes}m";
            results.Add(new AudibleSearchResult(asin, title, Names(p, "authors"), Names(p, "narrators"),
                CleanHtml(Summary(p)), series, cover, length, InMembership(p), Language(p), IsPodcast(p)));
        }
        return results;
    }

    private static AudibleCatalogMatch? Pick(JsonElement products, string key, string? author)
    {
        var candidates = new List<(double Score, AudibleCatalogMatch Match)>();
        foreach (var p in products.EnumerateArray())
        {
            var title = Str(p, "title");
            var score = TitleScore(key, title);
            if (score < 0.6) continue;
            var authors = Names(p, "authors");
            var hasAuthor = !string.IsNullOrWhiteSpace(author);
            if (hasAuthor && !AuthorMatches(author, authors)) continue;
            if (hasAuthor) score += 0.1;
            var series = p.TryGetProperty("series", out var s) && s.ValueKind == JsonValueKind.Array && s.GetArrayLength() > 0
                ? Str(s[0], "title") : string.Empty;
            string cover = string.Empty;
            if (p.TryGetProperty("product_images", out var images) && images.ValueKind == JsonValueKind.Object)
            {
                foreach (var size in new[] { "1024", "500", "252" })
                    if (images.TryGetProperty(size, out var img) && img.ValueKind == JsonValueKind.String)
                    { cover = img.GetString() ?? string.Empty; break; }
            }
            candidates.Add((score, new AudibleCatalogMatch(
                title, authors, Names(p, "narrators"), CleanHtml(Summary(p)), series, cover)));
        }
        if (candidates.Count == 0) return null;
        var ordered = candidates.OrderByDescending(c => c.Score).ToArray();
        // Take the best when it is clearly ahead of the runner-up, or when it is an exact title match.
        if (ordered.Length == 1 || ordered[0].Score - ordered[1].Score >= 0.1 || ordered[0].Score >= 1.0)
            return ordered[0].Match;
        return null;
    }

    /// <summary>Plan names seen on the latest search (for Diagnostics); never contains personal data.</summary>
    public static string LastPlanSample { get; private set; } = string.Empty;

    /// <summary>
    /// True when the title can be had without a credit or payment (Audible Plus catalogue or free);
    /// false when it needs a credit or a purchase; null when Audible gave no usable information.
    /// </summary>
    public static bool? InMembership(JsonElement p)
    {
        if (p.TryGetProperty("is_ayce", out var ayce) && ayce.ValueKind == JsonValueKind.True) return true;
        var sawInfo = false;
        if (p.TryGetProperty("plans", out var plans) && plans.ValueKind == JsonValueKind.Array)
        {
            sawInfo = true;
            var names = new List<string>();
            foreach (var plan in plans.EnumerateArray())
            {
                var name = Str(plan, "plan_name");
                names.Add(name);
                if (plan.TryGetProperty("is_ayce", out var planAyce) && planAyce.ValueKind == JsonValueKind.True) return true;
                if (IncludedPlan(name)) return true;
            }
            if (names.Count > 0) LastPlanSample = string.Join("|", names);
        }
        if (IsFree(p)) return true;
        if (HasPrice(p)) return false;
        // Plans were listed but none grants access: it has to be bought. No plans and no price: unknown.
        return sawInfo ? false : null;
    }

    private static bool IncludedPlan(string name)
        => name.Length > 0 && (name.Contains("Minerva", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Rodizio", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Free", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AYCE", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AllYouCanEat", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Plus", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Complimentary", StringComparison.OrdinalIgnoreCase));

    private static bool HasPrice(JsonElement p)
        => p.TryGetProperty("price", out var price) && price.ValueKind == JsonValueKind.Object
           && (price.TryGetProperty("list_price", out _) || price.TryGetProperty("lowest_price", out _));

    private static bool IsFree(JsonElement p)
    {
        if (!p.TryGetProperty("price", out var price) || price.ValueKind != JsonValueKind.Object) return false;
        foreach (var key in new[] { "lowest_price", "list_price" })
            if (price.TryGetProperty(key, out var entry) && entry.ValueKind == JsonValueKind.Object
                && entry.TryGetProperty("base", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetDecimal(out var v) && v == 0m)
                return true;
        return false;
    }

    /// <summary>Test seam: the label decision for one raw catalogue product.</summary>
    public static bool? InMembershipFromJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return InMembership(doc.RootElement);
    }

    private static string Language(JsonElement p)
    {
        var raw = Str(p, "language");
        return raw.Length == 0 ? string.Empty : char.ToUpperInvariant(raw[0]) + raw[1..];
    }

    private static bool IsPodcast(JsonElement p)
    {
        var type = Str(p, "content_type");
        var delivery = Str(p, "content_delivery_type");
        return type.Contains("Podcast", StringComparison.OrdinalIgnoreCase) || delivery.Contains("Podcast", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The long summary when Audible has one, else the short marketing blurb.</summary>
    private static string Summary(JsonElement p)
    {
        // Take the fullest text Audible gave: the publisher summary is usually longest, the merchandising blurb shortest.
        var publisher = Str(p, "publisher_summary");
        var merchandising = Str(p, "merchandising_summary");
        return merchandising.Length > publisher.Length ? merchandising : publisher;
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
