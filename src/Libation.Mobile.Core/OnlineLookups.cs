using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Libation.Mobile.Core;

public sealed record GoogleBookResult(string Title, string Author, string Publisher, string Date, string Description, string CoverUrl);

/// <summary>Google Play Books catalogue (public Books API): cover, title, author, publisher, date, description.</summary>
public sealed class GoogleBooksLookup(HttpClient http)
{
    public async Task<IReadOnlyList<GoogleBookResult>> SearchAsync(string title, string? author, CancellationToken ct = default)
    {
        var plain = string.IsNullOrWhiteSpace(author) ? title.Trim() : title.Trim() + " " + author.Trim();
        var results = await QueryAsync(plain, ct);
        if (results.Count == 0 && !string.IsNullOrWhiteSpace(author)) results = await QueryAsync(title.Trim(), ct);
        if (results.Count == 0)
        {
            // Last resort: shorter text (first words) in case the full text is too specific.
            var words = title.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 3) results = await QueryAsync(string.Join(' ', words.Take(3)), ct);
        }
        return results;
    }

    private async Task<List<GoogleBookResult>> QueryAsync(string q, CancellationToken ct)
    {
        var list = new List<GoogleBookResult>();
        var url = "https://www.googleapis.com/books/v1/volumes?maxResults=20&q=" + Uri.EscapeDataString(q);
        HttpResponseMessage? response = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Linux; Android 10) AppleWebKit/537.36 Chrome/120 Mobile Safari/537.36");
            response = await http.SendAsync(req, ct);
            if (response.IsSuccessStatusCode) break;
            response.Dispose(); response = null;
            await Task.Delay(700, ct);
        }
        if (response is null) throw new HttpRequestException("Google Books did not answer.");
        using var _r = response;
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("volumeInfo", out var v)) continue;
            string S(string name) => v.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? string.Empty : string.Empty;
            var title = S("title");
            if (string.IsNullOrWhiteSpace(title)) continue;
            var sub = S("subtitle");
            var authors = v.TryGetProperty("authors", out var a) && a.ValueKind == JsonValueKind.Array
                ? string.Join(", ", a.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x))) : string.Empty;
            var cover = string.Empty;
            if (v.TryGetProperty("imageLinks", out var il))
            {
                foreach (var key in new[] { "extraLarge", "large", "medium", "thumbnail", "smallThumbnail" })
                    if (il.TryGetProperty(key, out var link) && link.ValueKind == JsonValueKind.String) { cover = link.GetString() ?? string.Empty; break; }
            }
            if (cover.Length > 0)
            {
                cover = cover.Replace("http://", "https://").Replace("&edge=curl", string.Empty);
                cover = Regex.Replace(cover, @"zoom=\d", "zoom=0");
            }
            list.Add(new GoogleBookResult(string.IsNullOrWhiteSpace(sub) ? title : title + ": " + sub, authors, S("publisher"),
                FormatDate(S("publishedDate")), WebUtility.HtmlDecode(Regex.Replace(S("description"), "<[^>]*>", " ")).Trim(), cover));
        }
        return list;
    }

    internal static string FormatDate(string raw)
    {
        if (DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) && d.Year > 1000)
            return raw.Length <= 4 ? d.Year.ToString() : d.ToString("dd MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        return raw;
    }
}

public sealed record ImageHit(string ThumbUrl, string FullUrl, string SizeLabel);

/// <summary>
/// Web image search for covers. Reads the plain HTML results page (no JavaScript, no in-app browser) and
/// returns thumbnail and full-size addresses. Best-effort: the page layout can change.
/// </summary>
public sealed class CoverImageSearch(HttpClient http)
{
    private static readonly Regex Anchor = new("<a[^>]+class=\"iusc\"[^>]+m=\"([^\"]+)\"", RegexOptions.Compiled);

    public async Task<IReadOnlyList<ImageHit>> SearchAsync(string query, CancellationToken ct = default)
    {
        var hits = new List<ImageHit>();
        if (string.IsNullOrWhiteSpace(query)) return hits;
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://www.bing.com/images/search?form=HDRSC3&first=1&count=36&q=" + Uri.EscapeDataString(query.Trim() + " book cover"));
        request.Headers.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Linux; Android 10; Mobile) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Mobile Safari/537.36");
        request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return hits;
        var html = await response.Content.ReadAsStringAsync(ct);
        foreach (Match m in Anchor.Matches(html))
        {
            try
            {
                using var doc = JsonDocument.Parse(WebUtility.HtmlDecode(m.Groups[1].Value));
                var root = doc.RootElement;
                var full = root.TryGetProperty("murl", out var mu) ? mu.GetString() : null;
                var thumb = root.TryGetProperty("turl", out var tu) ? tu.GetString() : null;
                if (string.IsNullOrWhiteSpace(full) || !full.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
                hits.Add(new ImageHit(string.IsNullOrWhiteSpace(thumb) ? full : thumb, full, string.Empty));
            }
            catch (JsonException) { }
            if (hits.Count >= 40) break;
        }
        return hits;
    }
}

/// <summary>Public Audible chapter data (Audnex). Used when the signed-in account cannot supply chapters for a title.</summary>
public sealed class AudnexChapters(HttpClient http)
{
    private static readonly string[] Regions = ["in", "us", "uk", "ca", "au", "de", "fr", "it", "es", "jp"];

    public async Task<(IReadOnlyList<AudiobookChapter> Chapters, long RuntimeMs, string Region)> GetAsync(string asin, CancellationToken ct = default)
    {
        foreach (var region in Regions)
        {
            try
            {
                using var response = await http.GetAsync($"https://api.audnex.us/books/{Uri.EscapeDataString(asin)}/chapters?region={region}", ct);
                if (!response.IsSuccessStatusCode) continue;
                using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                var root = doc.RootElement;
                if (!root.TryGetProperty("chapters", out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
                var list = new List<AudiobookChapter>();
                foreach (var c in arr.EnumerateArray())
                {
                    var title = c.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? (t.GetString() ?? string.Empty).Trim() : string.Empty;
                    long start = c.TryGetProperty("startOffsetMs", out var ms) && ms.ValueKind == JsonValueKind.Number ? ms.GetInt64() : -1;
                    if (start < 0 && c.TryGetProperty("startOffsetSec", out var sec) && sec.ValueKind == JsonValueKind.Number) start = sec.GetInt64() * 1000;
                    if (title.Length == 0 || start < 0) continue;
                    list.Add(new AudiobookChapter(title, start));
                }
                if (list.Count == 0) continue;
                long runtime = root.TryGetProperty("runtimeLengthMs", out var rl) && rl.ValueKind == JsonValueKind.Number ? rl.GetInt64() : 0;
                return (list, runtime, region);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { /* next region */ }
        }
        return (Array.Empty<AudiobookChapter>(), 0, string.Empty);
    }
}
