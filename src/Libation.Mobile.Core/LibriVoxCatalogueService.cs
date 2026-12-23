using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Libation.Mobile.Core;

public sealed record LibriVoxSection(
    string Id,
    int SectionNumber,
    string Title,
    string ListenUrl,
    string Language,
    int DurationSeconds,
    string FileName,
    IReadOnlyList<string> Readers)
{
    public string NumberLabel => SectionNumber > 0
        ? SectionNumber.ToString("00", CultureInfo.InvariantCulture)
        : "—";
    public string ReaderLabel => Readers.Count == 0 ? "Reader unavailable" : string.Join(", ", Readers);
    public string DurationLabel => DurationSeconds <= 0
        ? "Duration unavailable"
        : TimeSpan.FromSeconds(DurationSeconds).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
}

public sealed record LibriVoxBook(
    string Id,
    string Title,
    IReadOnlyList<string> Authors,
    string Description,
    string Language,
    int DurationMinutes,
    string CoverImageUrl,
    string ZipDownloadUrl,
    string CatalogueUrl)
{
    public string AuthorsLabel => Authors.Count == 0 ? "Unknown author" : string.Join(", ", Authors);
    public string LengthLabel => DurationMinutes <= 0 ? "Duration unavailable"
        : DurationMinutes >= 60 ? $"{DurationMinutes / 60} hr {DurationMinutes % 60} min"
        : $"{DurationMinutes} min";

    public int DurationSeconds { get; init; }
    public int SectionCount { get; init; }
    public string TotalTime { get; init; } = string.Empty;
    public string CopyrightYear { get; init; } = string.Empty;
    public string ArchiveUrl { get; init; } = string.Empty;
    public string TextSourceUrl { get; init; } = string.Empty;
    public string ArchiveIdentifier { get; init; } = string.Empty;
    public IReadOnlyList<string> Genres { get; init; } = [];
    public IReadOnlyList<string> Translators { get; init; } = [];
    public IReadOnlyList<LibriVoxSection> Sections { get; init; } = [];
    public bool IsAdded { get; init; }

    public bool CanAddToLibrary => !IsAdded;
    public string AddActionLabel => IsAdded ? "Added" : "Add";
    public string AddToLibraryLabel => IsAdded ? "Added to Library" : "Add to Library";
    public bool HasCover => !string.IsNullOrWhiteSpace(CoverImageUrl);
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public bool HasNoDescription => !HasDescription;
    public bool HasGenres => Genres.Count > 0;
    public bool HasArchiveUrl => !string.IsNullOrWhiteSpace(ArchiveUrl);
    public bool HasCopyrightYear => !string.IsNullOrWhiteSpace(CopyrightYear);
    public bool HasSections => Sections.Count > 0;
    public bool HasReaders => Sections.Any(section => section.Readers.Count > 0);
    public string ReadersLabel => string.Join(", ", Sections.SelectMany(section => section.Readers)
        .Where(reader => !string.IsNullOrWhiteSpace(reader))
        .Distinct(StringComparer.OrdinalIgnoreCase));
    public string GenreLabel => Genres.Count == 0 ? "Genre unavailable" : string.Join(", ", Genres);
    public string ChapterCountLabel => SectionCount > 0
        ? $"{SectionCount} chapters"
        : Sections.Count > 0 ? $"{Sections.Count} chapters" : "Chapter count unavailable";
    public string ChaptersHeading => $"Chapters ({(SectionCount > 0 ? SectionCount : Sections.Count)})";
    public string RuntimeLabel => DurationSeconds > 0
        ? TimeSpan.FromSeconds(DurationSeconds).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)
        : !string.IsNullOrWhiteSpace(TotalTime) ? TotalTime : LengthLabel;
    public string PublicationYearLabel => string.IsNullOrWhiteSpace(CopyrightYear)
        ? "Not listed" : CopyrightYear;
}

/// <summary>Read-only access to the public LibriVox JSON catalogue and chapter metadata.</summary>
public sealed class LibriVoxCatalogueService
{
    private const string ApiRoot = "https://librivox.org/api/feed/audiobooks/";
    private static readonly HttpClient SharedHttp = CreateClient();
    private readonly HttpClient _http;

    public LibriVoxCatalogueService(HttpClient? httpClient = null)
        => _http = httpClient ?? SharedHttp;

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VORATH", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    public async Task<IReadOnlyList<LibriVoxBook>> SearchAsync(
        string query,
        int offset = 0,
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        query = query.Trim();
        limit = Math.Clamp(limit, 1, 100);
        offset = Math.Max(0, offset);

        var byTitle = await GetBooksAsync("title", "^" + query, offset, limit,
            extended: false, coverArt: true, cancellationToken);
        if (byTitle.Count > 0) return byTitle;

        var authorName = query.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? query;
        return await GetBooksAsync("author", "^" + authorName, offset, limit,
            extended: false, coverArt: true, cancellationToken);
    }

    public async Task<IReadOnlyList<LibriVoxBook>> GetLatestAsync(
        int offset = 0,
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        offset = Math.Max(0, offset);
        var query = $"format=json&extended=0&coverart=1&limit={limit.ToString(CultureInfo.InvariantCulture)}&offset={offset.ToString(CultureInfo.InvariantCulture)}";
        var uri = new Uri(ApiRoot + "latest_releases?" + query);
        using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return ReadBooks(document.RootElement);
    }

    /// <summary>Gets the complete catalogue record, including its sections and assigned readers.</summary>
    public async Task<LibriVoxBook> GetBookAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        using var response = await _http.GetAsync(
            BuildUri(null, null, 0, 1, id, extended: true, coverArt: true),
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return ReadBooks(document.RootElement).FirstOrDefault()
            ?? throw new InvalidDataException("LibriVox did not return that audiobook.");
    }

    private async Task<IReadOnlyList<LibriVoxBook>> GetBooksAsync(
        string? searchField,
        string? query,
        int offset,
        int limit,
        bool extended,
        bool coverArt,
        CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, 100);
        offset = Math.Max(0, offset);
        using var response = await _http.GetAsync(
            BuildUri(searchField, query, offset, limit, null, extended, coverArt),
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return ReadBooks(document.RootElement);
    }

    private static Uri BuildUri(
        string? searchField,
        string? query,
        int offset,
        int limit,
        string? id,
        bool extended,
        bool coverArt)
    {
        var fields = new List<string>
        {
            "format=json",
            "extended=" + (extended ? "1" : "0"),
            "coverart=" + (coverArt ? "1" : "0"),
            "limit=" + limit.ToString(CultureInfo.InvariantCulture),
            "offset=" + offset.ToString(CultureInfo.InvariantCulture),
            "sort_order=desc"
        };
        if (!string.IsNullOrWhiteSpace(searchField) && !string.IsNullOrWhiteSpace(query))
            fields.Add(searchField + "=" + Uri.EscapeDataString(query.Trim()));
        if (!string.IsNullOrWhiteSpace(id))
            fields.Add("id=" + Uri.EscapeDataString(id.Trim()));
        return new Uri(ApiRoot + "?" + string.Join("&", fields));
    }

    private static IReadOnlyList<LibriVoxBook> ReadBooks(JsonElement root)
    {
        JsonElement books;
        if (root.ValueKind == JsonValueKind.Array) books = root;
        else if (root.TryGetProperty("books", out var found)) books = found;
        else return [];

        var results = new List<LibriVoxBook>();
        foreach (var item in EnumerateCollection(books))
        {
            var id = ReadString(item, "id");
            var title = ReadString(item, "title");
            if (id.Length == 0 || title.Length == 0) continue;

            var authors = ReadNames(item, "authors", "first_name", "last_name");
            var durationSeconds = ReadInt(item, "totaltimesecs");
            if (durationSeconds <= 0 && TimeSpan.TryParse(ReadString(item, "totaltime"), CultureInfo.InvariantCulture, out var parsedTime))
                durationSeconds = Math.Max(0, (int)parsedTime.TotalSeconds);
            if (durationSeconds <= 0)
                durationSeconds = Math.Max(0, ReadInt(item, "length_in_minutes") * 60);

            var durationMinutes = durationSeconds > 0
                ? (int)Math.Round(durationSeconds / 60d, MidpointRounding.AwayFromZero)
                : ReadInt(item, "length_in_minutes");

            var genres = ReadNames(item, "genres", null, "name");
            var translators = ReadNames(item, "translators", "first_name", "last_name");
            var sections = ReadSections(item);
            var archiveUrl = ReadString(item, "url_iarchive");

            results.Add(new LibriVoxBook(
                id,
                title,
                authors,
                ReadString(item, "description"),
                ReadString(item, "language"),
                Math.Max(0, durationMinutes),
                ReadString(item, "coverart_jpg").Length > 0
                    ? ReadString(item, "coverart_jpg")
                    : ReadString(item, "coverart_thumbnail"),
                ReadString(item, "url_zip_file"),
                ReadString(item, "url_librivox"))
            {
                DurationSeconds = durationSeconds,
                SectionCount = Math.Max(ReadInt(item, "num_sections"), sections.Count),
                TotalTime = ReadString(item, "totaltime"),
                CopyrightYear = ReadString(item, "copyright_year"),
                ArchiveUrl = archiveUrl,
                TextSourceUrl = ReadString(item, "url_text_source"),
                ArchiveIdentifier = ExtractArchiveIdentifier(archiveUrl),
                Genres = genres,
                Translators = translators,
                Sections = sections
            });
        }
        return results;
    }

    private static IReadOnlyList<LibriVoxSection> ReadSections(JsonElement item)
    {
        if (!item.TryGetProperty("sections", out var sectionsElement))
            return [];

        var results = new List<LibriVoxSection>();
        foreach (var section in EnumerateCollection(sectionsElement))
        {
            var readers = ReadNames(section, "readers", null, "display_name");
            var playTime = ReadInt(section, "playtime");
            results.Add(new LibriVoxSection(
                ReadString(section, "id"),
                ReadInt(section, "section_number"),
                ReadString(section, "title"),
                ReadString(section, "listen_url"),
                ReadString(section, "language"),
                Math.Max(0, playTime),
                ReadString(section, "file_name"),
                readers));
        }
        return results.OrderBy(section => section.SectionNumber).ToArray();
    }

    private static IReadOnlyList<string> ReadNames(
        JsonElement parent,
        string propertyName,
        string? firstField,
        string? lastField)
    {
        if (!parent.TryGetProperty(propertyName, out var array))
            return [];

        var names = new List<string>();
        foreach (var entry in EnumerateCollection(array))
        {
            var name = entry.ValueKind == JsonValueKind.String
                ? entry.GetString()
                : firstField is null
                    ? ReadString(entry, lastField ?? "name")
                    : (ReadString(entry, firstField) + " " + ReadString(entry, lastField ?? string.Empty)).Trim();
            if (!string.IsNullOrWhiteSpace(name)) names.Add(name.Trim());
        }
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IReadOnlyList<JsonElement> EnumerateCollection(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.Array => value.EnumerateArray().ToArray(),
            JsonValueKind.Object => value.EnumerateObject().Select(property => property.Value).ToArray(),
            _ => []
        };
    }

    private static string ExtractArchiveIdentifier(string archiveUrl)
    {
        if (!Uri.TryCreate(archiveUrl, UriKind.Absolute, out var uri)) return string.Empty;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var marker = Array.FindIndex(segments, segment => segment.Equals("details", StringComparison.OrdinalIgnoreCase));
        return marker >= 0 && marker + 1 < segments.Length
            ? Uri.UnescapeDataString(segments[marker + 1])
            : string.Empty;
    }

    private static string ReadString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.ToString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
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
            if (!File.Exists(zipPath))
            {
                var result = await _downloader.DownloadAsync(
                    zipUri,
                    zipPath,
                    new InlineProgress(value => progress.Report(new DownloadQueueProgress(
                        item.AudiobookId, value.BytesReceived, value.TotalBytes, value.Percentage, "Downloading chapters"))),
                    cancellationToken).ConfigureAwait(false);
                progress.Report(new DownloadQueueProgress(item.AudiobookId, result.BytesReceived, result.BytesReceived, 100, "Downloading chapters"));
            }

            await ExtractAudioAsync(zipPath, outputDirectory, item.AudiobookId, progress, cancellationToken);
            extracted = true;
            return outputDirectory;
        }
        catch (InvalidDataException)
        {
            TryDelete(zipPath);
            try { if (Directory.Exists(outputDirectory)) Directory.Delete(outputDirectory, true); } catch (IOException) { }
            throw;
        }
        catch
        {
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
        var index = 2;
        string candidate;
        do { candidate = $"{stem}-{index++}{extension}"; }
        while (!names.Add(candidate));
        return candidate;
    }
}
