using Avalonia.Platform.Storage;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.Services;

/// <summary>
/// Publishes a fully downloaded, user-authorized audio file into the Android
/// Storage Access Framework folder selected in Settings and attaches a private
/// playable copy to the local catalogue.
/// </summary>
public sealed class StorageFolderAudioDownloadPublisher : IAudioDownloadCompletionHandler, IProtectedAudioDownloadCompletionHandler, IMultiFileDownloadCompletionHandler
{
    private readonly Func<IStorageProvider?> _storageProviderFactory;
    private readonly IDownloadSettingsStore _settingsStore;
    private readonly ILibraryRepository _repository;
    private readonly LocalAudioImportService _audioImportService;
    private readonly AudiobookFileImportService? _fileImportService;
    private readonly CoverArtImportService? _coverImportService;

    public StorageFolderAudioDownloadPublisher(
        Func<IStorageProvider?> storageProviderFactory,
        IDownloadSettingsStore settingsStore,
        ILibraryRepository repository,
        LocalAudioImportService audioImportService,
        AudiobookFileImportService? fileImportService = null,
        CoverArtImportService? coverImportService = null)
    {
        _fileImportService = fileImportService;
        _coverImportService = coverImportService;
        _storageProviderFactory = storageProviderFactory ?? throw new ArgumentNullException(nameof(storageProviderFactory));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _audioImportService = audioImportService ?? throw new ArgumentNullException(nameof(audioImportService));
    }

    public async Task PublishAsync(
        DownloadQueueItem item,
        string stagingFilePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingFilePath);

        var book = (await _repository.GetBooksAsync(cancellationToken))
            .FirstOrDefault(entry => string.Equals(entry.Id, item.AudiobookId, StringComparison.Ordinal));
        if (book is null)
            throw new InvalidOperationException("The audiobook is no longer in the local catalogue.");

        var staging = new FileInfo(stagingFilePath);
        if (!staging.Exists || staging.Length == 0)
            throw new InvalidDataException("The downloaded audio file is missing or empty.");

        var extrasDirectory = ExtrasDirectoryOf(stagingFilePath);
        var extrasCover = string.IsNullOrWhiteSpace(book.CoverImagePath) ? await ImportExtrasCoverAsync(book.Id, extrasDirectory, cancellationToken) : null;
        if (extrasCover is not null) book = book with { CoverImagePath = extrasCover };
        var extension = staging.Extension.ToLowerInvariant();
        if (!LocalAudioImportService.IsSupportedFileName("audio" + extension))
            throw new InvalidDataException("The downloaded file format is not supported by the VØRATH player.");

        // Register the book first. The private copy is what the player uses, and it is quick and
        // local. Once this is done the book is in Downloaded and the Library no matter what
        // happens to the copy into the user's folder afterwards.
        DiagnosticLog.Phase = "register";
        DiagnosticLog.Write($"register private copy start size={staging.Length}B {DiagnosticLog.Memory()}");
        var localFileName = $"{SafeSegment(book.Title)}{extension}";
        var localPath = await _audioImportService.ImportByMoveAsync(
            book.Id, localFileName, stagingFilePath, cancellationToken);
        // Telegram and torrent files carry no catalogue data, so scan the saved file and take what it holds
        // (narrator, length, description, cover, chapters). The card's own title and author are kept when set.
        if (!AudiobookIds.IsAudible(book.Id) && _fileImportService is not null)
        {
            try
            {
                var scanned = await _fileImportService.ReadExistingAsync(book.Id, localPath, book.Title, cancellationToken);
                book = book with
                {
                    Author = string.IsNullOrWhiteSpace(book.Author) || book.Author is "Unknown author" ? scanned.Author : book.Author,
                    Narrator = string.IsNullOrWhiteSpace(book.Narrator) ? scanned.Narrator : book.Narrator,
                    Length = string.IsNullOrWhiteSpace(book.Length) ? scanned.Length : book.Length,
                    Description = string.IsNullOrWhiteSpace(book.Description) ? scanned.Description : book.Description,
                    CoverImagePath = string.IsNullOrWhiteSpace(book.CoverImagePath) ? scanned.CoverImagePath : book.CoverImagePath,
                    Chapters = scanned.Chapters.Count > 0 ? scanned.Chapters : book.Chapters
                };
                DiagnosticLog.Write("scan after download done");
            }
            catch (Exception scanException) when (scanException is not OperationCanceledException)
            {
                DiagnosticLog.Write("scan after download failed: " + scanException.GetType().Name);
            }
        }
        await _repository.UpsertAsync(book with
        {
            AudioFilePath = localPath,
            FileSizeBytes = staging.Length,
            Status = "Downloaded",
            DownloadedUtcTicks = DateTime.UtcNow.Ticks
        }, cancellationToken);

        DiagnosticLog.Write("register private copy done");
        DiagnosticLog.Phase = "export";
        try
        {
            var reference = await ExportToSelectedFolderAsync(book, staging, extension, localPath, cancellationToken, extrasDirectory);
            DiagnosticLog.Write("export to folder done");
            if (AudioPath.IsReference(reference))
            {
                // One file only: play the copy in the user's folder and drop the private one.
                await _repository.UpsertAsync(book with
                {
                    AudioFilePath = reference,
                    FileSizeBytes = staging.Length,
                    Status = "Downloaded",
            DownloadedUtcTicks = DateTime.UtcNow.Ticks
                }, cancellationToken);
                try { File.Delete(localPath); } catch (Exception) { /* leftover is harmless */ }
                DiagnosticLog.Write("book now plays from the folder; private copy removed");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            DiagnosticLog.Write($"export failed: {exception.GetType().Name}: {exception.Message}");
            throw new DownloadFailureException(
                "Saved in the app, but copying to your folder failed: " +
                DownloadDiagnostics.Describe("Copying to your folder", exception),
                exception);
        }
    }

    /// <summary>
    /// Publishes a book made of several files: private copies first (so the book is playable at once),
    /// then a copy of every file into the user's folder, after which the book plays from there.
    /// </summary>
    public async Task PublishTracksAsync(
        DownloadQueueItem item,
        IReadOnlyList<string> stagingFilePaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(stagingFilePaths);
        if (stagingFilePaths.Count == 0) throw new InvalidDataException("The download contained no audio files.");
        if (_fileImportService is null)
            throw new InvalidOperationException("This build cannot read the details of multi-file audiobooks.");

        var book = (await _repository.GetBooksAsync(cancellationToken))
            .FirstOrDefault(entry => string.Equals(entry.Id, item.AudiobookId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("The audiobook is no longer in the local catalogue.");

        var extrasDirectory = ExtrasDirectoryOf(stagingFilePaths[0]);
        var extrasCover = string.IsNullOrWhiteSpace(book.CoverImagePath) ? await ImportExtrasCoverAsync(book.Id, extrasDirectory, cancellationToken) : null;
        if (extrasCover is not null) book = book with { CoverImagePath = extrasCover };

        // 1. Private copies, then read durations and chapters from them.
        DiagnosticLog.Phase = "register";
        var names = stagingFilePaths.Select(Path.GetFileName).ToList();
        var privatePaths = new List<string>();
        for (var i = 0; i < stagingFilePaths.Count; i++)
            privatePaths.Add(await _audioImportService.ImportTrackByMoveAsync(book.Id, i, names[i]!, stagingFilePaths[i], cancellationToken));

        var streams = new List<FileStream>();
        AudiobookImportResult imported;
        try
        {
            var sources = privatePaths.Select((path, i) =>
            {
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
                streams.Add(stream);
                return new AudioTrackSource(names[i]!, path, stream);
            }).ToList();
            imported = await _fileImportService.ImportTracksReferenceAsync(book.Id, sources, cancellationToken);
        }
        finally { foreach (var stream in streams) stream.Dispose(); }

        // Keep the user's title/author; fill in only what the files add.
        var registered = book with
        {
            AudioFilePath = imported.AudioFilePath,
            Tracks = imported.Tracks,
            Chapters = imported.Chapters.Count > 0 ? imported.Chapters : book.Chapters,
            FileSizeBytes = imported.FileSizeBytes,
            Length = string.IsNullOrWhiteSpace(book.Length) ? imported.Length : book.Length,
            Narrator = string.IsNullOrWhiteSpace(book.Narrator) ? imported.Narrator : book.Narrator,
            CoverImagePath = string.IsNullOrWhiteSpace(book.CoverImagePath) ? imported.CoverImagePath : book.CoverImagePath,
            Status = "Downloaded",
            DownloadedUtcTicks = DateTime.UtcNow.Ticks
        };
        await _repository.UpsertAsync(registered, cancellationToken);

        // 2. Copy every track into the user's folder; on success play from there.
        DiagnosticLog.Phase = "export";
        try
        {
            var references = await ExportTracksToSelectedFolderAsync(registered, privatePaths, names!, cancellationToken, extrasDirectory);
            var moved = registered.Tracks
                .Select((track, i) => track with { Path = references[i] }).ToList();
            await _repository.UpsertAsync(registered with { AudioFilePath = references[0], Tracks = moved }, cancellationToken);
            foreach (var path in privatePaths) { try { File.Delete(path); } catch (Exception) { } }
            try
            {
                var directory = Path.GetDirectoryName(stagingFilePaths[0]);
                if (directory is not null && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }
            catch (Exception) { /* empty staging folder is harmless */ }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            DiagnosticLog.Write($"export failed: {exception.GetType().Name}: {exception.Message}");
            throw new DownloadFailureException(
                "Saved in the app, but copying to your folder failed: " +
                DownloadDiagnostics.Describe("Copying to your folder", exception),
                exception);
        }
    }

    private static string? ExtrasDirectoryOf(string stagingFilePath)
    {
        try
        {
            var directory = Path.GetDirectoryName(stagingFilePath);
            var extras = directory is null ? null : Path.Combine(directory, "extras");
            return extras is not null && Directory.Exists(extras) && Directory.EnumerateFiles(extras, "*", SearchOption.AllDirectories).Any() ? extras : null;
        }
        catch (IOException) { return null; }
    }

    /// <summary>The picture that came with the book (cover, folder, front…), or the biggest image, saved as the card's cover.</summary>
    private async Task<string?> ImportExtrasCoverAsync(string bookId, string? extrasDirectory, CancellationToken cancellationToken)
    {
        if (extrasDirectory is null || _coverImportService is null) return null;
        try
        {
            var images = Directory.EnumerateFiles(extrasDirectory, "*", SearchOption.AllDirectories)
                .Where(f => new[] { ".jpg", ".jpeg", ".png", ".webp" }.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                .Select(f => new FileInfo(f)).Where(f => f.Length > 0).ToList();
            if (images.Count == 0) return null;
            string[] hints = ["cover", "folder", "front", "poster", "album", "art"];
            var best = images.OrderByDescending(f => hints.Any(h => f.Name.Contains(h, StringComparison.OrdinalIgnoreCase)) ? 1 : 0)
                .ThenByDescending(f => f.Length).First();
            await using var stream = best.OpenRead();
            return await _coverImportService.ImportAsync(bookId, best.Name, stream, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write("cover from extras failed: " + ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Copies the covers, info files and everything else that came with the book next to it, then clears them from staging.</summary>
    private static async Task CopyExtrasAsync(IStorageFolder destination, string extrasDirectory, string? subfolder, CancellationToken cancellationToken)
    {
        IStorageFolder? created = null;
        try
        {
            var target = destination;
            if (subfolder is not null)
            {
                created = await destination.GetFolderAsync(subfolder) ?? await destination.CreateFolderAsync(subfolder);
                if (created is not null) target = created;
            }
            foreach (var path in Directory.EnumerateFiles(extrasDirectory, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var name = Path.GetFileName(path);
                    var file = await target.CreateFileAsync($"{SafeSegment(Path.GetFileNameWithoutExtension(name))}{Path.GetExtension(name)}");
                    if (file is null) continue;
                    using (file)
                    {
                        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
                        await using var output = await file.OpenWriteAsync();
                        await input.CopyToAsync(output, 64 * 1024, cancellationToken);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    DiagnosticLog.Write("extra file copy failed: " + ex.GetType().Name);
                }
            }
            try { Directory.Delete(extrasDirectory, true); } catch (IOException) { }
        }
        finally { created?.Dispose(); }
    }

    private async Task<IReadOnlyList<string>> ExportTracksToSelectedFolderAsync(
        Audiobook book, IReadOnlyList<string> privatePaths, IReadOnlyList<string> fileNames,
        CancellationToken cancellationToken, string? extrasDirectory = null)
    {
        var settings = (await _settingsStore.GetAsync(cancellationToken)).Normalize();
        if (!settings.HasSelectedDirectory)
            throw new InvalidOperationException("Choose a download folder in Settings before starting downloads.");
        var storageProvider = _storageProviderFactory()
            ?? throw new InvalidOperationException("Android storage access is unavailable. Reopen the app and retry.");
        var root = await storageProvider.OpenFolderBookmarkAsync(settings.DirectoryBookmark!)
            ?? throw new UnauthorizedAccessException("The saved download folder permission expired. Choose the folder again in Settings.");

        var opened = new List<IStorageFolder> { root };
        var created = new List<IStorageFile>();
        var references = new List<string>();
        var ok = false;
        try
        {
            IStorageFolder destination = root;
            var segments = GetOrganizationSegments(book, settings.FolderOrganization).ToList();
            // A multi-file book always gets its own folder, even with "flat" organisation.
            if (settings.FolderOrganization == DownloadFolderOrganization.Flat) segments.Add(SafeSegment(book.Title));
            foreach (var segment in segments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var next = await destination.GetFolderAsync(segment) ?? await destination.CreateFolderAsync(segment)
                    ?? throw new IOException("Could not create a folder in the selected download location.");
                opened.Add(next);
                destination = next;
            }

            for (var i = 0; i < privatePaths.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var extension = Path.GetExtension(fileNames[i]);
                var stem = SafeSegment(Path.GetFileNameWithoutExtension(fileNames[i]));
                var file = await destination.CreateFileAsync($"{stem}{extension}")
                    ?? throw new IOException("Could not create an audiobook file in the selected folder.");
                created.Add(file);
                await using var input = new FileStream(privatePaths[i], FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
                await using var output = await file.OpenWriteAsync();
                await input.CopyToAsync(output, 64 * 1024, cancellationToken);
                await output.FlushAsync(cancellationToken);
                references.Add(file.Path.AbsoluteUri);
            }
            if (extrasDirectory is not null)
                await CopyExtrasAsync(destination, extrasDirectory, null, cancellationToken);
            ok = true;
            return references;
        }
        finally
        {
            if (!ok)
                foreach (var file in created) { try { await file.DeleteAsync(); } catch (Exception) { } }
            foreach (var file in created) file.Dispose();
            for (var index = opened.Count - 1; index >= 0; index--) opened[index].Dispose();
        }
    }

    private async Task<string?> ExportToSelectedFolderAsync(
        Audiobook book, FileInfo staging, string extension, string stagingFilePath,
        CancellationToken cancellationToken, string? extrasDirectory = null)
    {
        var settings = (await _settingsStore.GetAsync(cancellationToken)).Normalize();
        if (!settings.HasSelectedDirectory)
            throw new InvalidOperationException("Choose a download folder in Settings before starting downloads.");

        var storageProvider = _storageProviderFactory();
        if (storageProvider is null)
            throw new InvalidOperationException("Android storage access is unavailable. Reopen the app and retry.");

        var root = await storageProvider.OpenFolderBookmarkAsync(settings.DirectoryBookmark!);
        if (root is null)
            throw new UnauthorizedAccessException("The saved download folder permission expired. Choose the folder again in Settings.");

        var openedFolders = new List<IStorageFolder> { root };
        IStorageFile? outputFile = null;
        string? exportedReference = null;
        var published = false;
        try
        {
            IStorageFolder destination = root;
            foreach (var segment in GetOrganizationSegments(book, settings.FolderOrganization))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var next = await destination.GetFolderAsync(segment);
                next ??= await destination.CreateFolderAsync(segment);
                if (next is null)
                    throw new IOException("Could not create a folder in the selected download location.");
                openedFolders.Add(next);
                destination = next;
            }

            var idSuffix = SafeSegment(book.Id);
            if (idSuffix.Length > 10) idSuffix = idSuffix[..10];
            var fileName = $"{SafeSegment(book.Title)} [{idSuffix}]{extension}";
            outputFile = await destination.CreateFileAsync(fileName);
            if (outputFile is null)
                throw new IOException("Could not create the audiobook file in the selected folder.");

            try
            {
                await using var input = new FileStream(
                    stagingFilePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    64 * 1024, useAsync: true);
                await using var output = await outputFile.OpenWriteAsync();
                await input.CopyToAsync(output, 64 * 1024, cancellationToken);
                await output.FlushAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch
            {
                try { await outputFile.DeleteAsync(); }
                catch (Exception) { /* Preserve the original copy failure. */ }
                throw;
            }

            if (extrasDirectory is not null)
                await CopyExtrasAsync(destination, extrasDirectory, SafeSegment(book.Title), cancellationToken);
            else if (settings.SaveCoverImage)
                await TryWriteCoverFileAsync(destination, book, fileName, settings.FolderOrganization, cancellationToken);

            published = true;
            exportedReference = outputFile.Path.AbsoluteUri;
        }
        finally
        {
            outputFile?.Dispose();
            for (var index = openedFolders.Count - 1; index >= 0; index--)
                openedFolders[index].Dispose();
        }

        if (!published)
            throw new IOException("The audiobook could not be published to the selected folder.");
        return exportedReference;
    }

    public async Task PublishProtectedAsync(
        DownloadQueueItem item,
        string stagingFilePath,
        AudioProtectionDescriptor protection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingFilePath);
        ArgumentNullException.ThrowIfNull(protection);
        if (!protection.RequiresProtectedMediaPipeline)
            throw new ArgumentException("The protected publisher requires a protected media licence.", nameof(protection));

        var book = (await _repository.GetBooksAsync(cancellationToken))
            .FirstOrDefault(entry => string.Equals(entry.Id, item.AudiobookId, StringComparison.Ordinal));
        if (book is null || !book.IsProviderCatalogueEntry)
            throw new InvalidOperationException("Protected Audible files can only be attached to Audible catalogue entries.");

        var staging = new FileInfo(stagingFilePath);
        if (!staging.Exists || staging.Length == 0)
            throw new InvalidDataException("The protected Audible file is missing or empty.");

        var extension = staging.Extension.ToLowerInvariant();
        if (extension is not (".aax" or ".aaxc" or ".protected"))
            throw new InvalidDataException("Audible returned an unexpected protected media container.");

        var settings = (await _settingsStore.GetAsync(cancellationToken)).Normalize();
        if (!settings.HasSelectedDirectory)
            throw new InvalidOperationException("Choose a download folder in Settings before starting downloads.");

        var storageProvider = _storageProviderFactory();
        if (storageProvider is null)
            throw new InvalidOperationException("Android storage access is unavailable. Reopen the app and retry.");

        var root = await storageProvider.OpenFolderBookmarkAsync(settings.DirectoryBookmark!);
        if (root is null)
            throw new UnauthorizedAccessException("The saved download folder permission expired. Choose the folder again in Settings.");

        var openedFolders = new List<IStorageFolder> { root };
        IStorageFile? outputFile = null;
        var published = false;
        try
        {
            IStorageFolder destination = root;
            foreach (var segment in GetOrganizationSegments(book, settings.FolderOrganization))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var next = await destination.GetFolderAsync(segment);
                next ??= await destination.CreateFolderAsync(segment);
                if (next is null)
                    throw new IOException("Could not create a folder in the selected download location.");
                openedFolders.Add(next);
                destination = next;
            }

            var idSuffix = SafeSegment(book.Id);
            if (idSuffix.Length > 10) idSuffix = idSuffix[..10];
            var fileName = $"{SafeSegment(book.Title)} [{idSuffix}]{extension}";
            outputFile = await destination.CreateFileAsync(fileName);
            if (outputFile is null)
                throw new IOException("Could not create the protected audiobook file in the selected folder.");

            try
            {
                await using var input = new FileStream(
                    stagingFilePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    64 * 1024, useAsync: true);
                await using var output = await outputFile.OpenWriteAsync();
                await input.CopyToAsync(output, 64 * 1024, cancellationToken);
                await output.FlushAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch
            {
                try { await outputFile.DeleteAsync(); }
                catch (Exception) { /* Preserve the original copy failure. */ }
                throw;
            }

            // Do not attach protected bytes to AudioFilePath or the normal player.
            // Only the selected-folder backup name and non-secret format metadata
            // are kept in the catalogue.
            await _repository.UpsertAsync(book with
            {
                ProtectedAudioFileName = fileName,
                ProtectedAudioFolderName = settings.DirectoryName ?? "Selected folder",
                ProtectedAudioProtection = protection.Kind.ToString(),
                FileSizeBytes = staging.Length
            }, cancellationToken);
            published = true;
        }
        finally
        {
            outputFile?.Dispose();
            for (var index = openedFolders.Count - 1; index >= 0; index--)
                openedFolders[index].Dispose();
        }

        if (!published)
            throw new IOException("The protected Audible audiobook could not be published to the selected folder.");
    }

    private static readonly HttpClient CoverClient = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>
    /// File managers and music apps show a folder picture (cover.jpg) beside the audio.
    /// Failing to fetch it never fails the download.
    /// </summary>
    private static async Task TryWriteCoverFileAsync(
        IStorageFolder destination,
        Audiobook book,
        string audioFileName,
        DownloadFolderOrganization organization,
        CancellationToken cancellationToken)
    {
        try
        {
            byte[]? bytes = null;
            var url = CoverUrls.Upgrade(book.CoverImageUrl);
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            {
                var data = await CoverClient.GetByteArrayAsync(uri, cancellationToken);
                if (data.Length is > 0 and < 8 * 1024 * 1024) bytes = data;
            }
            if (bytes is null && !string.IsNullOrWhiteSpace(book.CoverImagePath) && File.Exists(book.CoverImagePath))
                bytes = await File.ReadAllBytesAsync(book.CoverImagePath, cancellationToken);
            if (bytes is null) return;

            var name = organization == DownloadFolderOrganization.Flat
                ? Path.GetFileNameWithoutExtension(audioFileName) + ".jpg"
                : "cover.jpg";
            var file = await destination.CreateFileAsync(name);
            if (file is null) return;
            try
            {
                await using var output = await file.OpenWriteAsync();
                await output.WriteAsync(bytes, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }
            finally { file.Dispose(); }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { /* Optional extra. */ }
    }

    private static IEnumerable<string> GetOrganizationSegments(
        Audiobook book,
        DownloadFolderOrganization organization)
    {
        // Telegram and torrent downloads live in their own folder; Audible keeps its existing layout.
        var sourceFolder = DownloadFolders.SourceFolderName(book.Source);
        IEnumerable<string> prefix = sourceFolder is null ? [] : [sourceFolder];
        return prefix.Concat(GetBookSegments(book, organization));
    }

    private static IEnumerable<string> GetBookSegments(Audiobook book, DownloadFolderOrganization organization)
    {
        if (organization == DownloadFolderOrganization.Flat)
            return [];

        var author = SafeSegment(book.Author);
        var title = SafeSegment(book.Title);
        if (organization == DownloadFolderOrganization.AuthorSeriesBook)
            return [author, SafeSegment(string.IsNullOrWhiteSpace(book.Series) ? "Other" : book.Series), title];

        return [author, title];
    }

    private static string SafeSegment(string value)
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
