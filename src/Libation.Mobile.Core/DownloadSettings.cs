using System.Text.Json;

namespace Libation.Mobile.Core;

public enum AudibleDownloadQuality
{
    Normal,
    High
}

public enum DownloadFolderOrganization
{
    Flat,
    AuthorBook,
    AuthorSeriesBook,
    BookOnly
}

public sealed record DownloadSettings(
    string? DirectoryBookmark = null,
    string? DirectoryName = null,
    DownloadFolderOrganization FolderOrganization = DownloadFolderOrganization.AuthorBook,
    AudibleDownloadQuality AudibleQuality = AudibleDownloadQuality.Normal,
    bool SaveCoverImage = true,
    int MaxParallelDownloads = 1,
    bool DeleteArchivesAfterImport = true)
{
    public bool HasSelectedDirectory => !string.IsNullOrWhiteSpace(DirectoryBookmark);

    public string DirectoryLabel => HasSelectedDirectory
        ? (string.IsNullOrWhiteSpace(DirectoryName) ? "Selected folder" : DirectoryName)
        : "Not selected — choose a folder";

    public string FolderOrganizationLabel => FolderOrganization switch
    {
        DownloadFolderOrganization.Flat => "All books in one folder",
        DownloadFolderOrganization.AuthorBook => "Author / Book",
        DownloadFolderOrganization.AuthorSeriesBook => "Author / Series / Book",
        DownloadFolderOrganization.BookOnly => "Book Title",
        _ => "Author / Book"
    };

    public string FolderOrganizationExample => FolderOrganization switch
    {
        DownloadFolderOrganization.Flat => "Downloads/Book Title.m4b",
        DownloadFolderOrganization.AuthorBook => "Downloads/Author/Book Title/Book Title.m4b",
        DownloadFolderOrganization.AuthorSeriesBook => "Downloads/Author/Series/Book Title/Book Title.m4b",
        DownloadFolderOrganization.BookOnly => "Downloads/Book Title/Book Title.m4b",
        _ => "Downloads/Author/Book Title/Book Title.m4b"
    };

    public DownloadSettings Normalize()
    {
        var organization = Enum.IsDefined(FolderOrganization)
            ? FolderOrganization
            : DownloadFolderOrganization.AuthorBook;
        var audibleQuality = Enum.IsDefined(AudibleQuality)
            ? AudibleQuality
            : AudibleDownloadQuality.Normal;
        var name = string.IsNullOrWhiteSpace(DirectoryName)
            ? null
            : DirectoryName.Trim();
        var bookmark = string.IsNullOrWhiteSpace(DirectoryBookmark)
            ? null
            : DirectoryBookmark.Trim();
        return this with
        {
            DirectoryBookmark = bookmark,
            DirectoryName = name,
            FolderOrganization = organization,
            AudibleQuality = audibleQuality,
            MaxParallelDownloads = Math.Clamp(MaxParallelDownloads, 1, 5)
        };
    }
}

/// <summary>Shared output-folder and file naming rules for every download source.</summary>
public static class DownloadFolders
{
    /// <summary>Source prefix applied to the audiobook folder name, never as a parent directory.</summary>
    public static string SourcePrefix(AudiobookSource source) => source switch
    {
        AudiobookSource.Telegram => "tg_",
        AudiobookSource.Torrent => "tr_",
        _ => string.Empty
    };

    /// <summary>The source-qualified name of the audiobook's own folder.</summary>
    public static string BookFolderName(Audiobook book)
    {
        ArgumentNullException.ThrowIfNull(book);
        return SafeSegment(SourcePrefix(book.Source) + book.Title);
    }

    /// <summary>
    /// The chosen author/book or author/series/book hierarchy. Flat stays flat for single-file
    /// downloads; Audible's segments are unchanged, while non-Audible book segments receive a prefix.
    /// </summary>
    public static IReadOnlyList<string> GetOrganizationSegments(
        Audiobook book,
        DownloadFolderOrganization organization)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (organization == DownloadFolderOrganization.Flat)
            return [];

        var author = SafeSegment(book.Author);
        var title = BookFolderName(book);
        if (organization == DownloadFolderOrganization.BookOnly)
            return [title];
        if (organization == DownloadFolderOrganization.AuthorSeriesBook)
            return [author, SafeSegment(string.IsNullOrWhiteSpace(book.Series) ? "Other" : book.Series), title];

        return [author, title];
    }

    /// <summary>
    /// A multi-file audiobook requires its own directory even when the user selected Flat.
    /// That directory gets the same source prefix as the normal book-folder segment.
    /// </summary>
    public static IReadOnlyList<string> GetPublicationSegments(
        Audiobook book,
        DownloadFolderOrganization organization,
        bool isMultiFile)
    {
        var segments = GetOrganizationSegments(book, organization).ToList();
        if (isMultiFile && organization == DownloadFolderOrganization.Flat)
            segments.Add(BookFolderName(book));
        return segments;
    }

    /// <summary>
    /// Flat single-file mode has no audiobook folder, so put the source prefix on the published
    /// file stem instead. Other organizations keep the Audible-compatible file name unchanged.
    /// </summary>
    public static string GetSingleFileName(
        Audiobook book,
        string extension,
        DownloadFolderOrganization organization)
    {
        ArgumentNullException.ThrowIfNull(book);
        var prefix = organization == DownloadFolderOrganization.Flat ? SourcePrefix(book.Source) : string.Empty;
        var stem = SafeSegment(prefix + book.Title);
        var idSuffix = SafeSegment(book.Id);
        if (idSuffix.Length > 10) idSuffix = idSuffix[..10];
        return $"{stem} [{idSuffix}]{extension}";
    }

    public static string SafeSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var cleaned = new string((value ?? string.Empty)
            .Select(character => char.IsControl(character) || invalid.Contains(character) ||
                                 character is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|'
                ? '_'
                : character)
            .ToArray())
            .Trim()
            .TrimEnd('.');

        if (string.IsNullOrWhiteSpace(cleaned))
            cleaned = "Unknown";
        return cleaned.Length > 80 ? cleaned[..80].TrimEnd() : cleaned;
    }
}

public interface IDownloadSettingsStore
{
    Task<DownloadSettings> GetAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(DownloadSettings settings, CancellationToken cancellationToken = default);
}

/// <summary>
/// Stores only the Android Storage Access Framework bookmark and output organization.
/// The bookmark preserves the user's granted folder access across app launches.
/// </summary>
public sealed class JsonDownloadSettingsStore : IDownloadSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonDownloadSettingsStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);
    }

    public async Task<DownloadSettings> GetAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(_filePath))
                return new DownloadSettings();

            await using var stream = new FileStream(
                _filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            var settings = await JsonSerializer.DeserializeAsync<DownloadSettings>(
                stream, JsonOptions, cancellationToken);
            return (settings ?? new DownloadSettings()).Normalize();
        }
        catch (JsonException)
        {
            // A damaged preferences file must not make the library unavailable.
            return new DownloadSettings();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(DownloadSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var normalized = settings.Normalize();

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.GetDirectoryName(_filePath)
                ?? throw new InvalidOperationException("Download settings path has no parent directory.");
            Directory.CreateDirectory(directory);
            var temporaryPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                await using (var stream = new FileStream(
                    temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                {
                    await JsonSerializer.SerializeAsync(stream, normalized, JsonOptions, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                }

                File.Move(temporaryPath, _filePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
