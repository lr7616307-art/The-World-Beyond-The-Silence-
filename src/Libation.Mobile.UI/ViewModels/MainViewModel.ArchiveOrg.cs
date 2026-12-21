using System.Globalization;
using Libation.Mobile.Core;
using Libation.Mobile.Core.ArchiveOrg;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    public async Task<Audiobook> AddArchiveOrgItemAsync(
        ArchiveOrgItemMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrWhiteSpace(metadata.Identifier);

        var id = AudiobookIds.ForArchiveOrg(metadata.Identifier);
        var stored = await _repository.GetBooksAsync(cancellationToken);
        var existing = stored.FirstOrDefault(book => string.Equals(book.Id, id, StringComparison.Ordinal));
        var firstCreator = metadata.Creators?.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        var narrator = metadata.AdditionalMetadata?.FirstOrDefault(pair =>
            pair.Key.Equals("narrator", StringComparison.OrdinalIgnoreCase)).Value ?? string.Empty;
        var coverUrl = "https://archive.org/services/img/" + Uri.EscapeDataString(metadata.Identifier);
        var itemUrl = "https://archive.org/details/" + Uri.EscapeDataString(metadata.Identifier);

        var book = existing is null
            ? new Audiobook(id, metadata.Title ?? metadata.Identifier, firstCreator ?? "Unknown creator",
                narrator, string.Empty, "Archive.org")
            : existing with
            {
                Title = string.IsNullOrWhiteSpace(metadata.Title) ? existing.Title : metadata.Title,
                Author = string.IsNullOrWhiteSpace(firstCreator) ? existing.Author : firstCreator,
                Narrator = string.IsNullOrWhiteSpace(narrator) ? existing.Narrator : narrator
            };

        book = book with
        {
            Description = metadata.Description ?? book.Description,
            Language = metadata.Languages?.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? book.Language,
            CoverImageUrl = coverUrl,
            SourceReferenceId = itemUrl
        };

        await _repository.UpsertAsync(book, cancellationToken);
        _allBooks = await _repository.GetBooksAsync(cancellationToken);
        ApplyFilter(_allBooks);
        RefreshFreeLibraryBooks(_allBooks);
        return _allBooks.First(entry => string.Equals(entry.Id, id, StringComparison.Ordinal));
    }

    public async Task<Audiobook> SetArchiveOrgStreamingUriAsync(
        ArchiveOrgItemMetadata metadata,
        ArchiveOrgAudioTrack track,
        Uri streamUri,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(streamUri);
        if (!streamUri.IsAbsoluteUri || streamUri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("Archive.org playback requires an absolute HTTPS stream URI.");

        var book = await AddArchiveOrgItemAsync(metadata, cancellationToken);
        var updated = book with
        {
            StreamingAudioUri = streamUri.AbsoluteUri,
            StreamingTrackTitle = track.Title ?? track.FileName
        };
        await _repository.UpsertAsync(updated, cancellationToken);
        _allBooks = await _repository.GetBooksAsync(cancellationToken);
        ApplyFilter(_allBooks);
        RefreshFreeLibraryBooks(_allBooks);
        return _allBooks.First(entry => entry.Id == book.Id);
    }

    public async Task<Audiobook> SetArchiveOrgCoverImagePathAsync(
        string audiobookId,
        string coverImagePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(audiobookId);
        ArgumentException.ThrowIfNullOrWhiteSpace(coverImagePath);
        var book = _allBooks.FirstOrDefault(entry => entry.Id == audiobookId)
            ?? throw new InvalidOperationException("The Archive.org audiobook is no longer in the library.");
        var updated = book with { CoverImagePath = coverImagePath };
        await _repository.UpsertAsync(updated, cancellationToken);
        _allBooks = await _repository.GetBooksAsync(cancellationToken);
        ApplyFilter(_allBooks);
        RefreshFreeLibraryBooks(_allBooks);
        return _allBooks.First(entry => entry.Id == audiobookId);
    }

    public Audiobook? FindArchiveOrgBookForPlayback(string? playbackReference)
    {
        if (string.IsNullOrWhiteSpace(playbackReference)) return null;
        return _allBooks.FirstOrDefault(book =>
            book.Source == AudiobookSource.ArchiveOrg &&
            (string.Equals(book.StreamingAudioUri, playbackReference, StringComparison.Ordinal) ||
             string.Equals(book.AudioFilePath, playbackReference, StringComparison.Ordinal)));
    }

    public async Task SavePlaybackPositionForBookAsync(
        string audiobookId, long positionMilliseconds, CancellationToken cancellationToken = default)
    {
        var book = _allBooks.FirstOrDefault(entry => entry.Id == audiobookId);
        if (book is null) return;
        if (book.Source != AudiobookSource.ArchiveOrg || string.IsNullOrWhiteSpace(book.StreamingAudioUri))
        {
            await SavePlaybackPositionAsync(audiobookId, positionMilliseconds, cancellationToken);
            return;
        }

        var position = Math.Max(0, positionMilliseconds);
        var updated = book with
        {
            PlaybackPositionMilliseconds = position,
            LastPlayedUtcTicks = position > 0 ? DateTime.UtcNow.Ticks : book.LastPlayedUtcTicks,
            ListeningStatus = position > 0 && book.ListeningStatus == "Not started" ? "In progress" : book.ListeningStatus
        };
        await _repository.UpsertAsync(updated, cancellationToken);
        _allBooks = await _repository.GetBooksAsync(cancellationToken);
        ApplyFilter(_allBooks);
        RefreshFreeLibraryBooks(_allBooks);
    }

    public async Task MarkArchiveOrgPlaybackStartedAsync(string audiobookId, CancellationToken cancellationToken = default)
    {
        var book = _allBooks.FirstOrDefault(entry => entry.Id == audiobookId);
        if (book is null || book.Source != AudiobookSource.ArchiveOrg ||
            string.IsNullOrWhiteSpace(book.StreamingAudioUri) || book.ListeningStatus == "In progress")
            return;
        var updated = book with { ListeningStatus = "In progress", LastPlayedUtcTicks = DateTime.UtcNow.Ticks };
        await _repository.UpsertAsync(updated, cancellationToken);
        _allBooks = await _repository.GetBooksAsync(cancellationToken);
        ApplyFilter(_allBooks);
        RefreshFreeLibraryBooks(_allBooks);
    }

    public async Task<Audiobook> SaveArchiveOrgDownloadedTrackAsync(
        ArchiveOrgItemMetadata metadata,
        ArchiveOrgAudioTrack track,
        string stagingFilePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingFilePath);
        if (_audioImportService is null)
            throw new InvalidOperationException("The local audio importer is unavailable.");

        var book = await AddArchiveOrgItemAsync(metadata, cancellationToken);
        var trackIndex = Math.Max(0, track.Order - 1);
        var localPath = await _audioImportService.ImportTrackByMoveAsync(
            book.Id, trackIndex, Path.GetFileName(track.FileName), stagingFilePath, cancellationToken);

        var available = book.Tracks.ToList();
        if (available.Count == 0 && !string.IsNullOrWhiteSpace(book.AudioFilePath) && File.Exists(book.AudioFilePath))
        {
            available.Add(new AudioTrack(
                book.AudioFilePath,
                book.DurationMilliseconds,
                book.StreamingTrackTitle ?? book.Title));
        }

        var imported = new AudioTrack(
            localPath,
            Math.Max(0, track.DurationMilliseconds ?? 0),
            string.IsNullOrWhiteSpace(track.Title) ? Path.GetFileNameWithoutExtension(track.FileName) : track.Title);

        available.RemoveAll(existingTrack =>
            ArchiveOrgTrackOrder(existingTrack.Path) == trackIndex);
        available.Add(imported);
        var ordered = available
            .OrderBy(existingTrack => ArchiveOrgTrackOrder(existingTrack.Path))
            .ThenBy(existingTrack => existingTrack.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var duration = AudioTrackTimeline.TotalDuration(ordered);
        var fileSize = ordered.Sum(existingTrack =>
        {
            try { return File.Exists(existingTrack.Path) ? new FileInfo(existingTrack.Path).Length : 0L; }
            catch (IOException) { return 0L; }
        });

        var updated = book with
        {
            AudioFilePath = ordered[0].Path,
            Tracks = ordered,
            Chapters = AudioTrackTimeline.ChaptersFromTracks(ordered),
            DurationMilliseconds = duration,
            Length = FormatArchiveOrgDuration(duration),
            FileSizeBytes = fileSize,
            Status = "Downloaded",
            DownloadedUtcTicks = DateTime.UtcNow.Ticks,
            StreamingAudioUri = null,
            StreamingTrackTitle = null
        };

        await _repository.UpsertAsync(updated, cancellationToken);
        _allBooks = await _repository.GetBooksAsync(cancellationToken);
        ApplyFilter(_allBooks);
        RefreshFreeLibraryBooks(_allBooks);
        return _allBooks.First(entry => entry.Id == book.Id);
    }

    private static int ArchiveOrgTrackOrder(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var separator = stem.LastIndexOf('-');
        return separator >= 0 && int.TryParse(
            stem.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var order)
            ? order : int.MaxValue;
    }

    private static string FormatArchiveOrgDuration(long milliseconds)
    {
        if (milliseconds <= 0) return string.Empty;
        var duration = TimeSpan.FromMilliseconds(milliseconds);
        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}h {duration.Minutes:D2}m"
            : $"{duration.Minutes}m {duration.Seconds:D2}s";
    }
}
