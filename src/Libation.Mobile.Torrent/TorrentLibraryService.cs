using Libation.Mobile.Archives;
using Libation.Mobile.Core;

namespace Libation.Mobile.Torrent;

/// <summary>Adds magnet links / .torrent files to the list and the library, and forgets them again.</summary>
public sealed class TorrentLibraryService(
    ITorrentStore store,
    ILibraryRepository library,
    ITorrentEngine engine,
    string torrentFilesDirectory,
    string stagingRoot) : ITorrentLibrary
{
    public const string Status = "Torrent";
    private const string PlaceholderPrefix = "Torrent ";

    public async Task<TorrentAddResult> AddMagnetAsync(string magnetLink, CancellationToken cancellationToken = default)
    {
        if (!TorrentMagnet.TryParse(magnetLink, out var link) || link is null)
            return new TorrentAddResult(false, "That doesn't look like a magnet link. It should start with magnet:?xt=urn:btih:");
        var id = AudiobookIds.ForTorrent(link.InfoHash);
        var data = await store.LoadAsync(cancellationToken);
        if (data.Entries.Any(e => e.InfoHash == link.InfoHash))
            return new TorrentAddResult(true, "This torrent is already in your list.", id);

        data.Entries.Add(new TorrentEntry { InfoHash = link.InfoHash, Name = link.Name ?? string.Empty, Magnet = magnetLink.Trim() });
        await store.SaveAsync(data, cancellationToken);
        await library.UpsertAsync(new Audiobook(id, link.Name ?? PlaceholderPrefix + link.InfoHash[..8], string.Empty, string.Empty, string.Empty, Status)
        {
            FileSizeBytes = link.ExactLength ?? 0,
            Description = "Added from a magnet link. The files are fetched when you tap download."
        }, cancellationToken);
        return new TorrentAddResult(true, "Added. Tap the download button on the card to fetch it.", id);
    }

    public async Task<TorrentAddResult> AddTorrentFileAsync(string localTorrentFilePath, CancellationToken cancellationToken = default)
    {
        TorrentMetadata metadata;
        try { metadata = await engine.ReadTorrentFileAsync(localTorrentFilePath, cancellationToken); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new TorrentAddResult(false, "That file isn't a valid .torrent file.");
        }
        var id = AudiobookIds.ForTorrent(metadata.InfoHash);
        var data = await store.LoadAsync(cancellationToken);
        if (data.Entries.Any(e => e.InfoHash == metadata.InfoHash))
            return new TorrentAddResult(true, "This torrent is already in your list.", id);

        Directory.CreateDirectory(torrentFilesDirectory);
        var kept = Path.Combine(torrentFilesDirectory, metadata.InfoHash + ".torrent");
        File.Copy(localTorrentFilePath, kept, overwrite: true);
        data.Entries.Add(new TorrentEntry
        {
            InfoHash = metadata.InfoHash, Name = metadata.Name, TorrentFilePath = kept, Files = metadata.Files.ToList()
        });
        await store.SaveAsync(data, cancellationToken);
        var total = metadata.Files.Sum(f => f.Size);
        await library.UpsertAsync(new Audiobook(id, string.IsNullOrWhiteSpace(metadata.Name) ? PlaceholderPrefix + metadata.InfoHash[..8] : metadata.Name,
            string.Empty, string.Empty, string.Empty, Status)
        {
            FileSizeBytes = total,
            Description = $"{metadata.Files.Count} files, {total / (1024 * 1024)} MB. Added from a .torrent file."
        }, cancellationToken);
        return new TorrentAddResult(true, "Added. Tap the download button on the card to fetch it.", id);
    }

    public async Task ForgetAsync(string audiobookId, CancellationToken cancellationToken = default)
    {
        if (!AudiobookIds.IsTorrent(audiobookId)) return;
        var hash = audiobookId[AudiobookIds.TorrentPrefix.Length..].ToLowerInvariant();
        var data = await store.LoadAsync(cancellationToken);
        var entry = data.Entries.FirstOrDefault(e => e.InfoHash == hash);
        if (entry is not null)
        {
            data.Entries.Remove(entry);
            await store.SaveAsync(data, cancellationToken);
            try { if (entry.TorrentFilePath is not null) File.Delete(entry.TorrentFilePath); } catch (IOException) { }
        }
        if (hash.Length == 40 && hash.All(Uri.IsHexDigit))
            try { var dir = Path.Combine(stagingRoot, hash); if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { }
    }

    public async Task<IReadOnlyList<TorrentFileInfo>> GetFilesAsync(string audiobookId, CancellationToken cancellationToken = default)
    {
        var entry = (await store.LoadAsync(cancellationToken)).Entries
            .FirstOrDefault(e => AudiobookIds.ForTorrent(e.InfoHash) == audiobookId);
        return entry?.Files.ToList() ?? [];
    }

    public async Task<TorrentDownloadReadiness?> GetDownloadReadinessAsync(
        string audiobookId, CancellationToken cancellationToken = default)
    {
        var entry = (await store.LoadAsync(cancellationToken)).Entries
            .FirstOrDefault(e => AudiobookIds.ForTorrent(e.InfoHash) == audiobookId);
        if (entry is null || entry.Files.Count == 0) return null;

        try
        {
            var indexes = TorrentFileSelection.Select(entry.Files);
            var selected = indexes.Select(index => entry.Files[index]).ToArray();
            return new TorrentDownloadReadiness(
                entry.Files.Count,
                selected.Select(file => file.Path).ToArray(),
                selected.Sum(file => file.Size));
        }
        catch (TorrentException exception)
        {
            return new TorrentDownloadReadiness(entry.Files.Count, [], 0, exception.Message);
        }
    }

    public async Task<IReadOnlyDictionary<string, SourceFileSet>> GetFileSetsAsync(CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, SourceFileSet>();
        foreach (var entry in (await store.LoadAsync(cancellationToken)).Entries)
        {
            if (entry.Files.Count == 0) continue;
            try
            {
                await SizeResolvedAsync(AudiobookIds.ForTorrent(entry.InfoHash), entry.Files.Sum(f => f.Size));
                var chosen = TorrentFileSelection.Select(entry.Files);
                if (chosen.Any(i => ArchiveRules.IsArchive(entry.Files[i].Path))) continue;
                result[AudiobookIds.ForTorrent(entry.InfoHash)] = new SourceFileSet(chosen.Sum(i => entry.Files[i].Size), chosen.Count);
            }
            catch (TorrentException) { }
        }
        return result;
    }

    /// <summary>Shows the torrent's size on a card that does not have one yet.</summary>
    public async Task SizeResolvedAsync(string audiobookId, long bytes)
    {
        if (bytes <= 0) return;
        try
        {
            var book = (await library.GetBooksAsync()).FirstOrDefault(b => b.Id == audiobookId);
            if (book is not null && book.FileSizeBytes <= 0 && string.IsNullOrWhiteSpace(book.AudioFilePath) && book.Tracks.Count == 0)
                await library.UpsertAsync(book with { FileSizeBytes = bytes });
        }
        catch (Exception) { }
    }

    /// <summary>Gives a card that still has the placeholder title the torrent's real name.</summary>
    public async Task NameResolvedAsync(string audiobookId, string name)
    {
        var book = (await library.GetBooksAsync()).FirstOrDefault(b => b.Id == audiobookId);
        if (book is not null && book.Title.StartsWith(PlaceholderPrefix, StringComparison.Ordinal))
            await library.UpsertAsync(book with { Title = name });
    }
}
