using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Libation.Mobile.Core;

public sealed record LibriVoxBook(string Id, string Title, IReadOnlyList<string> Authors,
    string Description, string Language, int DurationMinutes, string CoverImageUrl,
    string ZipDownloadUrl, string CatalogueUrl)
{
    public string AuthorsLabel => Authors.Count == 0 ? "Unknown author" : string.Join(", ", Authors);
    public string LengthLabel => DurationMinutes <= 0 ? "Duration unavailable"
        : DurationMinutes >= 60 ? $"{DurationMinutes / 60} hr {DurationMinutes % 60} min"
        : $"{DurationMinutes} min";
}

/// <summary>Read-only access to the public LibriVox JSON catalogue.</summary>
public sealed class LibriVoxCatalogueService
{
    private const string ApiRoot = "https://librivox.org/api/feed/audiobooks/";
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VORATH", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    public async Task<IReadOnlyList<LibriVoxBook>> SearchAsync(string query, int offset = 0, int limit = 30,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var byTitle = await GetBooksAsync("title", "^" + query.Trim(), offset, limit, cancellationToken);
        return byTitle.Count > 0
            ? byTitle
            : await GetBooksAsync("author", query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? query.Trim(), offset, limit, cancellationToken);
    }

    public async Task<IReadOnlyList<LibriVoxBook>> GetLatestAsync(int offset = 0, int limit = 30,
        CancellationToken cancellationToken = default)
    {
        // This is the catalogue's dedicated latest-releases route, not an ID-sorted catalogue page.
        var uri = new Uri(ApiRoot + "latest_releases?format=json&extended=1&coverart=1");
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return ReadBooks(document.RootElement).Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 100)).ToArray();
    }

    public async Task<LibriVoxBook> GetBookAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        using var response = await Http.GetAsync(BuildUri(null, null, 0, 1, id),
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return ReadBooks(document.RootElement).FirstOrDefault()
            ?? throw new InvalidDataException("LibriVox did not return that audiobook.");
    }

    private static async Task<IReadOnlyList<LibriVoxBook>> GetBooksAsync(string? searchField, string? query,
        int offset, int limit, CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, 100);
        offset = Math.Max(0, offset);
        using var response = await Http.GetAsync(BuildUri(searchField, query, offset, limit, null),
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return ReadBooks(document.RootElement);
    }

    private static Uri BuildUri(string? searchField, string? query, int offset, int limit, string? id)
    {
        var fields = new List<string> { "format=json", "extended=1", "coverart=1",
            "limit=" + limit.ToString(CultureInfo.InvariantCulture),
            "offset=" + offset.ToString(CultureInfo.InvariantCulture), "sort_order=desc" };
        if (!string.IsNullOrWhiteSpace(searchField) && !string.IsNullOrWhiteSpace(query))
            fields.Add(searchField + "=" + Uri.EscapeDataString(query.Trim()));
        if (!string.IsNullOrWhiteSpace(id)) fields.Add("id=" + Uri.EscapeDataString(id.Trim()));
        return new Uri(ApiRoot + "?" + string.Join("&", fields));
    }

    private static IReadOnlyList<LibriVoxBook> ReadBooks(JsonElement root)
    {
        JsonElement books;
        if (root.ValueKind == JsonValueKind.Array) books = root;
        else if (root.TryGetProperty("books", out var found) && found.ValueKind == JsonValueKind.Array) books = found;
        else return [];

        var results = new List<LibriVoxBook>();
        foreach (var item in books.EnumerateArray())
        {
            var id = ReadString(item, "id");
            var title = ReadString(item, "title");
            if (id.Length == 0 || title.Length == 0) continue;
            var authors = new List<string>();
            if (item.TryGetProperty("authors", out var authorArray) && authorArray.ValueKind == JsonValueKind.Array)
                foreach (var author in authorArray.EnumerateArray())
                {
                    var name = author.ValueKind == JsonValueKind.String ? author.GetString()
                        : (ReadString(author, "first_name") + " " + ReadString(author, "last_name")).Trim();
                    if (!string.IsNullOrWhiteSpace(name)) authors.Add(name);
                }

            var duration = ReadInt(item, "totaltime");
            if (duration <= 0) duration = ReadInt(item, "totaltimesecs") / 60;
            if (duration <= 0) duration = ReadInt(item, "length_in_minutes");
            results.Add(new LibriVoxBook(id, title, authors.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                ReadString(item, "description"), ReadString(item, "language"), Math.Max(0, duration),
                ReadString(item, "coverart_jpg"), ReadString(item, "url_zip_file"), ReadString(item, "url_librivox")));
        }
        return results;
    }

    private static string ReadString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.ToString(),
            _ => string.Empty
        };
    }

    private static int ReadInt(JsonElement element, string name)
        => int.TryParse(ReadString(element, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value : 0;
}

/// <summary>Fetches and safely extracts LibriVox's ZIP into separate chapter tracks.</summary>
public sealed class LibriVoxDownloadTransport : IDownloadTransport, IDownloadCacheCleaner
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly LibriVoxCatalogueService _catalogue;
    private readonly AudioFileDownloader _downloader;
    private readonly string _stagingDirectory;

    public LibriVoxDownloadTransport(
        LibriVoxCatalogueService catalogue,
        string stagingDirectory,
        AudioFileDownloader? downloader = null)
    {
        _catalogue = catalogue ?? throw new ArgumentNullException(nameof(catalogue));
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingDirectory);
        _stagingDirectory = Path.GetFullPath(stagingDirectory);
        _downloader = downloader ?? new AudioFileDownloader(Http);
    }

    public bool CanHandle(DownloadQueueItem item)
        => item is not null && AudiobookIds.IsLibriVox(item.AudiobookId);

    public Task RemovePartialCacheAsync(DownloadQueueItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanHandle(item)) return Task.CompletedTask;

        var safeId = SafeName(item.AudiobookId);
        var outputDirectory = Path.Combine(_stagingDirectory, safeId);
        if (Directory.Exists(outputDirectory)) Directory.Delete(outputDirectory, recursive: true);
        var zipPath = Path.Combine(_stagingDirectory, safeId + ".zip");
        if (!AudioFileDownloader.DeleteCachedFiles(zipPath))
            throw new IOException("Some LibriVox cache files could not be removed.");
        return Task.CompletedTask;
    }

    public async Task<string> FetchAsync(DownloadQueueItem item, IProgress<DownloadQueueProgress> progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!CanHandle(item)) throw new InvalidOperationException("This transport only handles LibriVox titles.");
        var id = item.AudiobookId[AudiobookIds.LibriVoxPrefix.Length..];
        var book = await _catalogue.GetBookAsync(id, cancellationToken);
        if (!Uri.TryCreate(book.ZipDownloadUrl, UriKind.Absolute, out var zipUri)
            || zipUri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("LibriVox did not provide a valid HTTPS chapter archive.");

        Directory.CreateDirectory(_stagingDirectory);
        var safeId = SafeName(item.AudiobookId);
        var outputDirectory = Path.Combine(_stagingDirectory, safeId);
        if (Directory.Exists(outputDirectory)) Directory.Delete(outputDirectory, true);
        Directory.CreateDirectory(outputDirectory);
        var zipPath = Path.Combine(_stagingDirectory, safeId + ".zip");
        var extracted = false;
        try
        {
            // AudioFileDownloader keeps <zip>.part across pause, connection loss and process death.
            // A completed ZIP is also retained if extraction is interrupted, so retry can extract
            // locally instead of downloading the archive again.
            if (!File.Exists(zipPath))
            {
                var result = await _downloader.DownloadAsync(
                    zipUri,
                    zipPath,
                    new InlineProgress(value => progress.Report(new DownloadQueueProgress(
                        item.AudiobookId,
                        value.BytesReceived,
                        value.TotalBytes,
                        value.Percentage,
                        "Downloading chapters"))),
                    cancellationToken).ConfigureAwait(false);
                progress.Report(new DownloadQueueProgress(
                    item.AudiobookId, result.BytesReceived, result.BytesReceived, 100, "Downloading chapters"));
            }

            await ExtractAudioAsync(zipPath, outputDirectory, item.AudiobookId, progress, cancellationToken);
            extracted = true;
            return outputDirectory;
        }
        catch (InvalidDataException)
        {
            // A corrupt or unsupported completed archive must not be retried forever.
            TryDelete(zipPath);
            try { if (Directory.Exists(outputDirectory)) Directory.Delete(outputDirectory, true); } catch (IOException) { }
            throw;
        }
        catch
        {
            // Keep the ZIP and .part cache on interruption or transient extraction/storage errors.
            try { if (Directory.Exists(outputDirectory)) Directory.Delete(outputDirectory, true); } catch (IOException) { }
            throw;
        }
        finally
        {
            if (extracted) TryDelete(zipPath);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class InlineProgress(Action<AudioDownloadProgress> report) : IProgress<AudioDownloadProgress>
    {
        public void Report(AudioDownloadProgress value) => report(value);
    }

    private static async Task ExtractAudioAsync(string zipPath, string outputDirectory, string id,
        IProgress<DownloadQueueProgress> progress, CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > 2000) throw new InvalidDataException("The LibriVox archive contains too many entries.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var extracted = 0;
        long expandedBytes = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var normalized = entry.FullName.Replace('\\', '/');
            if (normalized.StartsWith("/", StringComparison.Ordinal)
                || normalized.Split('/').Any(part => part == "..") || string.IsNullOrWhiteSpace(entry.Name))
                continue;
            var fileName = Path.GetFileName(entry.Name);
            if (!LocalAudioImportService.IsSupportedFileName(fileName)) continue;
            expandedBytes = checked(expandedBytes + entry.Length);
            if (expandedBytes > 2L * 1024 * 1024 * 1024)
                throw new InvalidDataException("The LibriVox archive exceeds the 2 GB extraction safety limit.");
            fileName = UniqueName(SafeName(fileName), names);
            var destination = Path.Combine(outputDirectory, fileName);
            await using var input = entry.Open();
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            await input.CopyToAsync(output, 81920, cancellationToken);
            extracted++;
            progress.Report(new DownloadQueueProgress(id, extracted, archive.Entries.Count,
                archive.Entries.Count == 0 ? null : extracted * 100d / archive.Entries.Count, "Extracting chapters"));
        }
        if (extracted == 0) throw new InvalidDataException("The LibriVox archive contains no supported audio tracks.");
    }

    private static string SafeName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(value.Where(c => !invalid.Contains(c) && !char.IsControl(c)).ToArray()).Trim().Trim('.');
        return string.IsNullOrWhiteSpace(clean) ? "librivox-book" : clean.Length > 100 ? clean[..100] : clean;
    }

    private static string UniqueName(string value, HashSet<string> names)
    {
        if (names.Add(value)) return value;
        var extension = Path.GetExtension(value);
        var stem = Path.GetFileNameWithoutExtension(value);
        for (var index = 2; ; index++)
        {
            var candidate = $"{stem} ({index}){extension}";
            if (names.Add(candidate)) return candidate;
        }
    }
}
