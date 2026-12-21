using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Libation.Mobile.Core.ArchiveOrg;

/// <summary>
/// Native Internet Archive catalogue client. Uses the official Advanced Search and Metadata APIs.
/// Register with an injected, long-lived HttpClient; this type never creates its own client.
/// </summary>
public sealed class ArchiveOrgCatalogueService : IArchiveOrgCatalogueService
{
    private static readonly Uri AdvancedSearchUri = new("https://archive.org/advancedsearch.php");
    private static readonly TimeSpan SearchCacheLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MetadataCacheLifetime = TimeSpan.FromMinutes(10);
    private const int MaximumPageSize = 100;
    private const int MaximumCacheEntries = 128;
    private const int MaximumRateLimitRetries = 2;

    private static readonly string[] DefaultFields =
    [
        "identifier", "title", "creator", "description", "language", "narrator", "format", "year", "date",
        "subject", "collection", "mediatype", "licenseurl", "rights"
    ];

    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, CacheEntry<ArchiveOrgSearchPage>> _searchCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CacheEntry<ArchiveOrgItemMetadata>> _metadataCache = new(StringComparer.Ordinal);

    public ArchiveOrgCatalogueService(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        if (_httpClient.Timeout == Timeout.InfiniteTimeSpan)
            throw new ArgumentException("The injected HttpClient must have a finite timeout.", nameof(httpClient));
    }

    public async Task<ArchiveOrgSearchPage> SearchAsync(ArchiveOrgSearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        var page = Math.Max(1, query.Page);
        // The shared query record currently defaults Rows to 50; treat that contract default as this service's required 30-row default.
        var rows = Math.Clamp(query.Rows <= 0 || query.Rows == 50 ? 30 : query.Rows, 1, MaximumPageSize);
        var fields = NormalizeFields(query.Fields);
        var searchExpression = BuildSearchExpression(query.Query);
        var sort = string.IsNullOrWhiteSpace(query.Sort) ? null : query.Sort.Trim();
        var cacheKey = $"{searchExpression}|{page}|{rows}|{sort}|{string.Join(',', fields)}";
        if (TryGetCache(_searchCache, cacheKey, out var cached))
            return cached;

        using var response = await SendWithRateLimitRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Get, BuildSearchUri(searchExpression, page, rows, sort, fields)),
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        if (!TryGetProperty(root, "response", out var responseElement) || responseElement.ValueKind != JsonValueKind.Object)
        {
            var apiError = GetString(root, "error") ?? GetString(root, "message");
            var detail = string.IsNullOrWhiteSpace(apiError)
                ? "The response did not contain the expected response object."
                : apiError;
            throw new JsonException("Archive.org rejected the search request: " + detail);
        }

        var total = TryGetInt64(responseElement, "numFound") ?? 0;
        var docs = TryGetProperty(responseElement, "docs", out var docsElement) && docsElement.ValueKind == JsonValueKind.Array
            ? docsElement.EnumerateArray().ToArray() : [];
        var items = new List<ArchiveOrgSearchItem>(docs.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var doc in docs)
        {
            var identifier = GetString(doc, "identifier");
            if (string.IsNullOrWhiteSpace(identifier) || !IsValidIdentifier(identifier) || !seen.Add(identifier))
                continue;
            items.Add(new ArchiveOrgSearchItem(
                identifier, GetString(doc, "title"), GetString(doc, "description"),
                GetStringList(doc, "creator"), GetStringList(doc, "subject"),
                GetString(doc, "mediatype"), GetString(doc, "date") ?? GetString(doc, "year"),
                GetString(doc, "collection") ?? GetString(doc, "collectiontitle"))
            {
                Narrator = GetString(doc, "narrator"),
                Language = string.Join(", ", GetStringList(doc, "language")),
                Format = string.Join(", ", GetStringList(doc, "format"))
            });
        }

        var result = new ArchiveOrgSearchPage(items, page, rows, total);
        AddCache(_searchCache, cacheKey, result, SearchCacheLifetime);
        return result;
    }

    public async Task<ArchiveOrgItemMetadata> GetMetadataAsync(string identifier, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        var normalizedIdentifier = NormalizeIdentifier(identifier);
        cancellationToken.ThrowIfCancellationRequested();
        if (TryGetCache(_metadataCache, normalizedIdentifier, out var cached))
            return cached;

        var uri = new Uri($"https://archive.org/metadata/{Uri.EscapeDataString(normalizedIdentifier)}");
        using var response = await SendWithRateLimitRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Get, uri), cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        if (!TryGetProperty(root, "metadata", out var metadataElement) || metadataElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("Archive.org metadata response did not contain a metadata object.");

        var rights = GetStringList(metadataElement, "rights")
            .Concat(GetStringList(metadataElement, "licenseurl"))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var metadata = new ArchiveOrgItemMetadata(
            normalizedIdentifier,
            GetString(metadataElement, "title"),
            GetString(metadataElement, "description"),
            FirstNonEmpty(GetStringList(metadataElement, "creator"), GetStringList(metadataElement, "creator_sort")),
            GetStringList(metadataElement, "subject"),
            GetStringList(metadataElement, "language"),
            GetStringList(metadataElement, "publisher"),
            FirstNonEmpty(GetStringList(metadataElement, "date"), GetStringList(metadataElement, "year")),
            GetStringList(metadataElement, "collection"),
            GetStringList(metadataElement, "mediatype"),
            rights,
            BuildAdditionalMetadata(metadataElement),
            ParseFiles(root),
            GetAccessStatus(root, metadataElement));
        AddCache(_metadataCache, normalizedIdentifier, metadata, MetadataCacheLifetime);
        return metadata;
    }

    private async Task<HttpResponseMessage> SendWithRateLimitRetryAsync(
        Func<HttpRequestMessage> requestFactory, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = requestFactory();
            var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if ((response.StatusCode != (HttpStatusCode)429 && response.StatusCode != HttpStatusCode.ServiceUnavailable)
                || attempt >= MaximumRateLimitRetries)
                return response;
            var delay = response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } date
                    ? date - DateTimeOffset.UtcNow
                    : TimeSpan.FromMilliseconds(300 * (attempt + 1)));
            response.Dispose();
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(delay.TotalMilliseconds, 100, 3000)), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static string BuildSearchExpression(string? query)
    {
        var trimmed = query?.Trim() ?? string.Empty;
        // Do not narrow to title:audiobook: many genuine books have incomplete catalogue classification.
        return string.IsNullOrWhiteSpace(trimmed) ? "mediatype:audio"
            : trimmed.Contains("mediatype:", StringComparison.OrdinalIgnoreCase) ? trimmed
            : $"mediatype:audio AND ({trimmed})";
    }

    private static Uri BuildSearchUri(string query, int page, int rows, string? sort, IReadOnlyList<string> fields)
    {
        var parameters = new List<string>
        {
            "q=" + Uri.EscapeDataString(query),
            "fl%5B%5D=identifier",
            "page=" + page.ToString(CultureInfo.InvariantCulture),
            "rows=" + rows.ToString(CultureInfo.InvariantCulture),
            "output=json"
        };
        // Relevance is Archive.org default ordering; score is not a stable indexed sort field.
        if (!string.IsNullOrWhiteSpace(sort))
            parameters.Add("sort%5B%5D=" + Uri.EscapeDataString(sort));
        foreach (var field in fields.Where(f => !string.Equals(f, "identifier", StringComparison.OrdinalIgnoreCase)))
            parameters.Add("fl%5B%5D=" + Uri.EscapeDataString(field));
        return new Uri(AdvancedSearchUri + "?" + string.Join("&", parameters));
    }

    private static IReadOnlyList<string> NormalizeFields(IReadOnlyList<string>? fields)
    {
        var source = fields is { Count: > 0 } ? fields : DefaultFields;
        var result = source.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(40).ToList();
        if (!result.Contains("identifier", StringComparer.OrdinalIgnoreCase))
            result.Insert(0, "identifier");
        return result;
    }

    private static IReadOnlyList<ArchiveOrgFile> ParseFiles(JsonElement root)
    {
        if (!TryGetProperty(root, "files", out var files) || files.ValueKind != JsonValueKind.Array)
            return [];
        var result = new List<ArchiveOrgFile>();
        foreach (var file in files.EnumerateArray())
        {
            if (file.ValueKind != JsonValueKind.Object) continue;
            var name = GetString(file, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            result.Add(new ArchiveOrgFile(name, GetString(file, "source"), GetString(file, "format"),
                TryGetInt64(file, "size"), GetString(file, "md5"), GetString(file, "sha1"),
                TryGetInt64(file, "mtime"), GetString(file, "version"), GetString(file, "original"),
                GetBoolean(file, "private"), GetBoolean(file, "encrypted"), BuildAdditionalMetadata(file)));
        }
        return result;
    }

    private static IReadOnlyDictionary<string, string> BuildAdditionalMetadata(JsonElement element)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "identifier", "title", "description", "creator", "creator_sort", "subject", "language", "narrator", "format",
            "publisher", "date", "year", "collection", "mediatype", "rights", "licenseurl"
        };
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            if (known.Contains(property.Name)) continue;
            var value = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Array => string.Join("; ", property.Value.EnumerateArray().Select(ValueAsString).Where(v => v is not null)),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => property.Value.ToString(),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(value)) values[property.Name] = value!;
        }
        return values;
    }

    private static ArchiveOrgAccessStatus GetAccessStatus(JsonElement root, JsonElement metadata)
    {
        if (GetBoolean(root, "is_private") == true || GetBoolean(metadata, "private") == true)
            return ArchiveOrgAccessStatus.Restricted;
        if (GetBoolean(root, "is_dark") == true || GetBoolean(metadata, "is_dark") == true)
            return ArchiveOrgAccessStatus.Unavailable;
        return ArchiveOrgAccessStatus.Unknown;
    }

    private static string NormalizeIdentifier(string identifier)
    {
        var value = identifier.Trim();
        if (value.StartsWith(ArchiveOrgIds.Prefix, StringComparison.Ordinal))
            value = value[ArchiveOrgIds.Prefix.Length..];
        if (!IsValidIdentifier(value))
            throw new ArgumentException("A valid Archive.org item identifier is required.", nameof(identifier));
        return value;
    }

    private static bool IsValidIdentifier(string value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= 255 && value is not "." and not ".."
           && value.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '~');

    private static IReadOnlyList<string> GetStringList(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value)) return [];
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Select(ValueAsString).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).ToArray();
        var scalar = ValueAsString(value);
        return string.IsNullOrWhiteSpace(scalar) ? [] : [scalar];
    }

    private static IReadOnlyList<string> FirstNonEmpty(IReadOnlyList<string> first, IReadOnlyList<string> second)
        => first.Count > 0 ? first : second;

    private static string? GetString(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Array)
            return string.Join("; ", value.EnumerateArray().Select(ValueAsString).Where(v => !string.IsNullOrWhiteSpace(v)));
        return ValueAsString(value);
    }

    private static string? ValueAsString(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.ToString(),
            _ => null
        };

    private static long? TryGetInt64(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        return value.ValueKind == JsonValueKind.String
            && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number) ? number : null;
    }

    private static bool? GetBoolean(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value)) return null;
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) return value.GetBoolean();
        if (value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var parsed)) return parsed;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number != 0;
        return null;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
        value = default;
        return false;
    }

    private static bool TryGetCache<T>(ConcurrentDictionary<string, CacheEntry<T>> cache, string key, out T value)
    {
        if (cache.TryGetValue(key, out var entry) && entry.ExpiresAt > DateTimeOffset.UtcNow)
        {
            value = entry.Value;
            return true;
        }
        cache.TryRemove(key, out _);
        value = default!;
        return false;
    }

    private static void AddCache<T>(ConcurrentDictionary<string, CacheEntry<T>> cache, string key, T value, TimeSpan lifetime)
    {
        if (cache.Count >= MaximumCacheEntries)
        {
            foreach (var expired in cache.Where(pair => pair.Value.ExpiresAt <= DateTimeOffset.UtcNow)
                         .Select(pair => pair.Key).ToArray())
                cache.TryRemove(expired, out _);
            if (cache.Count >= MaximumCacheEntries && cache.Keys.FirstOrDefault() is { } oldest)
                cache.TryRemove(oldest, out _);
        }
        cache[key] = new CacheEntry<T>(value, DateTimeOffset.UtcNow.Add(lifetime));
    }

    private sealed record CacheEntry<T>(T Value, DateTimeOffset ExpiresAt);
}
