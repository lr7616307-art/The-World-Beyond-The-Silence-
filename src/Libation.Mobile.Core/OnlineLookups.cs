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
        var words = title.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var attempts = new List<string> { plain };
        if (!string.IsNullOrWhiteSpace(author)) attempts.Add(title.Trim());
        if (words.Length > 3) attempts.Add(string.Join(' ', words.Take(3)));

        Exception? last = null;
        var anyAnswered = false;
        // Google Play Books first, then Apple Books and Open Library when Google refuses the request.
        foreach (var source in new Func<string, CancellationToken, Task<List<GoogleBookResult>>>[] { QueryAsync, ItunesAsync, OpenLibraryAsync })
        {
            foreach (var q in attempts)
            {
                try
                {
                    var found = await source(q, ct);
                    anyAnswered = true;
                    if (found.Count > 0) return found;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { last = ex; break; /* this source is down; try the next one */ }
            }
        }
        if (!anyAnswered && last is not null) throw last;
        return Array.Empty<GoogleBookResult>();
    }

    public Task<List<GoogleBookResult>> SearchAppleAsync(string q, CancellationToken ct) => ItunesAsync(q, ct);
    public Task<List<GoogleBookResult>> SearchOpenLibraryAsync(string q, CancellationToken ct) => OpenLibraryAsync(q, ct);

    private async Task<List<GoogleBookResult>> ItunesAsync(string q, CancellationToken ct)
    {
        var list = new List<GoogleBookResult>();
        using var response = await http.GetAsync("https://itunes.apple.com/search?media=ebook&limit=20&country=in&term=" + Uri.EscapeDataString(q), ct);
        response.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (!doc.RootElement.TryGetProperty("results", out var items) || items.ValueKind != JsonValueKind.Array) return list;
        foreach (var v in items.EnumerateArray())
        {
            string S(string name) => v.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? string.Empty : string.Empty;
            var title = S("trackName");
            if (title.Length == 0) continue;
            var cover = S("artworkUrl100");
            if (cover.Length == 0) cover = S("artworkUrl60");
            cover = Regex.Replace(cover, @"/\d+x\d+(bb)?\.", "/800x800bb.");
            list.Add(new GoogleBookResult(title, S("artistName"), string.Empty, FormatDate(S("releaseDate")),
                WebUtility.HtmlDecode(Regex.Replace(S("description"), "<[^>]*>", " ")).Trim(), cover));
        }
        return list;
    }

    private async Task<List<GoogleBookResult>> OpenLibraryAsync(string q, CancellationToken ct)
    {
        var list = new List<GoogleBookResult>();
        using var response = await http.GetAsync("https://openlibrary.org/search.json?limit=20&fields=title,author_name,first_publish_year,cover_i&q=" + Uri.EscapeDataString(q), ct);
        response.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (!doc.RootElement.TryGetProperty("docs", out var items) || items.ValueKind != JsonValueKind.Array) return list;
        foreach (var v in items.EnumerateArray())
        {
            var title = v.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? string.Empty : string.Empty;
            if (title.Length == 0) continue;
            var authors = v.TryGetProperty("author_name", out var a) && a.ValueKind == JsonValueKind.Array
                ? string.Join(", ", a.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x))) : string.Empty;
            var year = v.TryGetProperty("first_publish_year", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetInt32().ToString() : string.Empty;
            var cover = v.TryGetProperty("cover_i", out var c) && c.ValueKind == JsonValueKind.Number ? $"https://covers.openlibrary.org/b/id/{c.GetInt64()}-L.jpg" : string.Empty;
            list.Add(new GoogleBookResult(title, authors, string.Empty, year, string.Empty, cover));
        }
        return list;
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

/// <summary>Reads the Google Play Store web pages (play.google.com) for books and audiobooks.</summary>
public sealed class PlayStoreLookup(HttpClient http)
{
    private const string Agent = "Mozilla/5.0 (Linux; Android 10; Redmi 9i) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Mobile Safari/537.36";

    private async Task<string> GetAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", Agent);
        request.Headers.TryAddWithoutValidation("Accept-Language", "en-IN,en;q=0.9");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        using var response = await http.SendAsync(request, timeout.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    /// <param name="kind">"books" or "audiobooks"</param>
    public async Task<List<GoogleBookResult>> SearchAsync(string query, string kind, CancellationToken ct)
    {
        var html = await GetAsync($"https://play.google.com/store/search?q={Uri.EscapeDataString(query)}&c={kind}&hl=en&gl=IN", ct);
        html = html.Replace("\\/", "/").Replace("\\u003d", "=").Replace("\\u0026", "&").Replace("&amp;", "&");
        var ids = Regex.Matches(html, @"/store/" + kind + @"/details(?:/[^""'?\s\\]*)?\?id=([A-Za-z0-9_\-]{6,})")
            .Select(m => m.Groups[1].Value).Distinct().Take(8).ToList();
        var tasks = ids.Select(id => DetailsAsync(id, kind, ct)).ToList();
        var all = await Task.WhenAll(tasks);
        return all.Where(r => r is not null).Select(r => r!).ToList();
    }

    private async Task<GoogleBookResult?> DetailsAsync(string id, string kind, CancellationToken ct)
    {
        try
        {
            var html = await GetAsync($"https://play.google.com/store/{kind}/details?id={Uri.EscapeDataString(id)}&hl=en&gl=IN", ct);
            string title = string.Empty, author = string.Empty, description = string.Empty, date = string.Empty, cover = string.Empty;
            foreach (Match m in Regex.Matches(html, @"<script[^>]*application/ld\+json[^>]*>(.*?)</script>", RegexOptions.Singleline))
            {
                try
                {
                    using var doc = JsonDocument.Parse(m.Groups[1].Value);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0) root = root[0];
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    string Str(string n) => root.TryGetProperty(n, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? string.Empty : string.Empty;
                    if (title.Length == 0) title = Str("name");
                    if (description.Length == 0) description = Str("description");
                    if (date.Length == 0) date = Str("datePublished");
                    if (cover.Length == 0) cover = Str("image");
                    if (author.Length == 0 && root.TryGetProperty("author", out var a))
                    {
                        if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty("name", out var n1)) author = n1.GetString() ?? string.Empty;
                        else if (a.ValueKind == JsonValueKind.Array)
                            author = string.Join(", ", a.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Object && x.TryGetProperty("name", out var n2) ? n2.GetString() : x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)));
                        else if (a.ValueKind == JsonValueKind.String) author = a.GetString() ?? string.Empty;
                    }
                }
                catch (JsonException) { }
            }
            string Meta(string property)
            {
                var m = Regex.Match(html, @"<meta[^>]+(?:property|name)=""" + Regex.Escape(property) + @"""[^>]+content=""([^""]*)""", RegexOptions.IgnoreCase);
                if (!m.Success) m = Regex.Match(html, @"<meta[^>]+content=""([^""]*)""[^>]+(?:property|name)=""" + Regex.Escape(property) + @"""", RegexOptions.IgnoreCase);
                return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value) : string.Empty;
            }
            if (title.Length == 0) title = Regex.Replace(Meta("og:title"), @"\s+-\s+(Books|Audiobooks)\s+on\s+Google\s+Play.*$", string.Empty, RegexOptions.IgnoreCase);
            if (description.Length == 0) description = Meta("og:description");
            if (cover.Length == 0) cover = Meta("og:image");
            if (title.Length == 0) return null;
            if (cover.Contains("googleusercontent.com", StringComparison.OrdinalIgnoreCase) || cover.Contains("books.google", StringComparison.OrdinalIgnoreCase))
                cover = Regex.Replace(cover, @"=[swh]\d+(-[a-z0-9-]+)?$", "=w800");
            return new GoogleBookResult(WebUtility.HtmlDecode(title), WebUtility.HtmlDecode(author), string.Empty, date.Length >= 4 ? date : string.Empty,
                WebUtility.HtmlDecode(Regex.Replace(description, "<[^>]*>", " ")).Trim(), cover);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }
}
