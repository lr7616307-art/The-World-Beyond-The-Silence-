using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Libation.Mobile.Core;

/// <summary>One episode of an Audible podcast.</summary>
public sealed record PodcastEpisode(string Asin, string Title, string Length, string Released, int Number, string CoverUrl = "");

/// <summary>
/// Reads Audible's public catalogue to tell podcasts from audiobooks and to list a podcast's episodes.
/// A podcast is one library entry with hundreds of child episodes, each with its own ASIN and file.
/// </summary>
public sealed class AudiblePodcastCatalog(HttpClient http)
{
    private static readonly string[] Marketplaces = ["com", "co.uk", "in"];
    private const int BatchSize = 40;

    /// <summary>For each ASIN: true = podcast (or periodical) parent, false = ordinary title. Unknown ASINs are left out.</summary>
    public async Task<IReadOnlyDictionary<string, bool>> ClassifyAsync(IReadOnlyCollection<string> asins, CancellationToken ct = default)
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var pending = asins.Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var market in Marketplaces)
        {
            if (pending.Count == 0) break;
            foreach (var batch in pending.Chunk(BatchSize))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var url = $"https://api.audible.{market}/1.0/catalog/products?num_results={BatchSize}" +
                        $"&asins={string.Join(',', batch)}&response_groups=product_attrs";
                    using var response = await http.GetAsync(url, ct);
                    if (!response.IsSuccessStatusCode) continue;
                    using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                    if (!doc.RootElement.TryGetProperty("products", out var products) || products.ValueKind != JsonValueKind.Array) continue;
                    foreach (var p in products.EnumerateArray())
                    {
                        var asin = Str(p, "asin");
                        if (asin.Length == 0) continue;
                        var type = Str(p, "content_delivery_type");
                        // Some marketplaces know the ASIN but return no attributes; ask the next one instead of guessing "book".
                        if (type.Length == 0) continue;
                        result[asin] = type.Contains("PodcastParent", StringComparison.OrdinalIgnoreCase)
                            || type.Contains("Periodical", StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { /* try the next batch or marketplace */ }
            }
            pending = pending.Where(a => !result.ContainsKey(a)).ToList();
        }
        return result;
    }

    /// <summary>All episodes of a podcast, newest first.</summary>
    public async Task<IReadOnlyList<PodcastEpisode>> GetEpisodesAsync(string parentAsin, CancellationToken ct = default)
    {
        foreach (var market in Marketplaces)
        {
            try
            {
                var childAsins = await ChildAsinsAsync(market, parentAsin, ct);
                if (childAsins.Count == 0) continue;
                var episodes = new List<PodcastEpisode>();
                var number = 0;
                var order = childAsins.Select(a => (Asin: a, Index: number++)).ToDictionary(x => x.Asin, x => x.Index, StringComparer.OrdinalIgnoreCase);
                foreach (var batch in childAsins.Chunk(BatchSize))
                {
                    ct.ThrowIfCancellationRequested();
                    var url = $"https://api.audible.{market}/1.0/catalog/products?num_results={BatchSize}" +
                        $"&asins={string.Join(',', batch)}&response_groups=product_attrs,media";
                    using var response = await http.GetAsync(url, ct);
                    if (!response.IsSuccessStatusCode) continue;
                    using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                    if (!doc.RootElement.TryGetProperty("products", out var products) || products.ValueKind != JsonValueKind.Array) continue;
                    foreach (var p in products.EnumerateArray())
                    {
                        var asin = Str(p, "asin");
                        var title = Str(p, "title");
                        if (asin.Length == 0 || title.Length == 0) continue;
                        var length = string.Empty;
                        if (p.TryGetProperty("runtime_length_min", out var rt) && rt.ValueKind == JsonValueKind.Number && rt.TryGetInt32(out var min) && min > 0)
                            length = min >= 60 ? $"{min / 60}h {min % 60}m" : $"{min}m";
                        var released = Str(p, "release_date");
                        if (released.Length == 0) released = Str(p, "issue_date");
                        var cover = string.Empty;
                        if (p.TryGetProperty("product_images", out var images) && images.ValueKind == JsonValueKind.Object)
                            foreach (var size in new[] { "252", "500", "1024" })
                                if (images.TryGetProperty(size, out var img) && img.ValueKind == JsonValueKind.String)
                                { cover = img.GetString() ?? string.Empty; break; }
                        episodes.Add(new PodcastEpisode(asin, title, length, released, order.GetValueOrDefault(asin, int.MaxValue), cover));
                    }
                }
                if (episodes.Count > 0)
                    return episodes.OrderByDescending(e => e.Released, StringComparer.Ordinal).ThenBy(e => e.Number).ToList();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { /* try the next marketplace */ }
        }
        return [];
    }

    private async Task<List<string>> ChildAsinsAsync(string market, string parentAsin, CancellationToken ct)
    {
        var url = $"https://api.audible.{market}/1.0/catalog/products/{Uri.EscapeDataString(parentAsin)}?response_groups=relationships,product_attrs";
        using var response = await http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode) return [];
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (!doc.RootElement.TryGetProperty("product", out var product)
            || !product.TryGetProperty("relationships", out var rels) || rels.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<(string Asin, double Sort)>();
        foreach (var r in rels.EnumerateArray())
        {
            if (!Str(r, "relationship_type").Equals("episode", StringComparison.OrdinalIgnoreCase)) continue;
            var asin = Str(r, "asin");
            if (asin.Length == 0) continue;
            var sort = 0d;
            if (r.TryGetProperty("sort", out var s))
                _ = s.ValueKind == JsonValueKind.Number ? s.TryGetDouble(out sort)
                    : double.TryParse(s.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out sort);
            list.Add((asin, sort));
        }
        return list.OrderBy(x => x.Sort).Select(x => x.Asin).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
}
