using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Libation.Mobile.Core;

namespace Libation.Mobile.Rust;

/// <summary>
/// Syncs the Audible library through the Rust core into its SQLite file, then reads it back
/// as the catalogue entries the rest of the app already understands.
/// </summary>
public sealed class RustLibraryCatalogProvider(
    IRustNativeBridge bridge,
    RustAccountStore accounts,
    string databasePath,
    TimeProvider clock) : ILibraryCatalogProvider
{
    private const int PageSizeForReading = 200;
    private const int MaximumSyncPages = 500;

    public async Task<IReadOnlyList<RemoteAudiobook>> GetLibraryAsync(CancellationToken cancellationToken = default)
    {
        var account = await accounts.LoadAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "No saved Audible identity was found. Sign in to Audible before syncing your library.");

        if (RustTokenRefresher.NeedsRefresh(account, clock))
            account = await RustTokenRefresher.RefreshAsync(bridge, accounts, account, clock, cancellationToken)
                .ConfigureAwait(false);

        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        await bridge.CallAsync("InitDatabase", new JsonObject { ["db_path"] = databasePath }, cancellationToken)
            .ConfigureAwait(false);

        var accountJson = account.ToJsonString();
        for (var page = 1; page <= MaximumSyncPages; page++)
        {
            var stats = await bridge.CallAsync("SyncLibraryPage", new JsonObject
            {
                ["db_path"] = databasePath,
                ["account_json"] = accountJson,
                ["page"] = page
            }, cancellationToken).ConfigureAwait(false);

            if (!stats.TryGetProperty("has_more", out var hasMore) || hasMore.ValueKind != JsonValueKind.True)
                break;
        }

        var books = new List<RemoteAudiobook>();
        var offset = 0;
        while (true)
        {
            var data = await bridge.CallAsync("GetBooks", new JsonObject
            {
                ["db_path"] = databasePath,
                ["offset"] = offset,
                ["limit"] = PageSizeForReading
            }, cancellationToken).ConfigureAwait(false);

            var batch = data.GetProperty("books");
            var count = 0;
            foreach (var book in batch.EnumerateArray())
            {
                count++;
                if (Map(book) is { } mapped) books.Add(mapped);
            }

            offset += count;
            var total = data.TryGetProperty("total_count", out var totalElement) && totalElement.TryGetInt64(out var t) ? t : 0;
            if (count == 0 || offset >= total) break;
        }

        return books;
    }

    internal static RemoteAudiobook? Map(JsonElement book)
    {
        var productId = Text(book, "audible_product_id").Trim();
        if (productId.Length == 0) return null;

        var title = Text(book, "title").Trim();
        var subtitle = Text(book, "subtitle").Trim();
        if (subtitle.Length > 0) title = title.Length > 0 ? $"{title}: {subtitle}" : subtitle;

        var author = Join(book, "authors");
        var coverUrl = Text(book, "cover_url").Trim();
        if (!Uri.TryCreate(coverUrl, UriKind.Absolute, out var cover) || cover.Scheme != Uri.UriSchemeHttps)
            coverUrl = string.Empty;

        return new RemoteAudiobook(
            productId,
            title,
            string.IsNullOrWhiteSpace(author) ? "Unknown author" : author,
            Join(book, "narrators"),
            FormatRuntime(book))
        {
            Series = Text(book, "series_name").Trim(),
            Description = Text(book, "description").Trim(),
            CoverImageUrl = coverUrl
        };
    }

    internal static string FormatRuntime(JsonElement book)
    {
        if (!book.TryGetProperty("duration_seconds", out var seconds) || !seconds.TryGetDouble(out var value)
            || !double.IsFinite(value) || value <= 0)
            return string.Empty;

        var totalMinutes = (long)Math.Round(value / 60d, MidpointRounding.AwayFromZero);
        if (totalMinutes <= 0) return string.Empty;
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;
        if (hours == 0) return string.Create(CultureInfo.InvariantCulture, $"{minutes}m");
        return minutes == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}h")
            : string.Create(CultureInfo.InvariantCulture, $"{hours}h {minutes}m");
    }

    private static string Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string Join(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
            return string.Empty;
        return string.Join(", ", array.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()?.Trim())
            .Where(entry => !string.IsNullOrWhiteSpace(entry)));
    }
}
