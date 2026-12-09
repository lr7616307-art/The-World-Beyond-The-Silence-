using System.Text.Json;

namespace Libation.Mobile.Core;

public sealed record TorrentFileInfo(string Path, long Size);

/// <summary>A torrent the user added (magnet link or .torrent file). Files are known once metadata was fetched.</summary>
public sealed class TorrentEntry
{
    public string InfoHash { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    /// <summary>The magnet link as pasted; null for entries added from a .torrent file.</summary>
    public string? Magnet { get; set; }
    /// <summary>Private copy of the .torrent file, if the user added one.</summary>
    public string? TorrentFilePath { get; set; }
    public List<TorrentFileInfo> Files { get; set; } = [];
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class TorrentData
{
    public List<TorrentEntry> Entries { get; set; } = [];
}

public interface ITorrentStore
{
    Task<TorrentData> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(TorrentData data, CancellationToken cancellationToken = default);
}

public sealed class JsonTorrentStore(string filePath) : ITorrentStore
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<TorrentData> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(filePath)) return new TorrentData();
            await using var stream = File.OpenRead(filePath);
            return await JsonSerializer.DeserializeAsync<TorrentData>(stream, Options, cancellationToken) ?? new TorrentData();
        }
        catch (JsonException) { return new TorrentData(); }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(TorrentData data, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
            var temp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await using (var stream = File.Create(temp))
                await JsonSerializer.SerializeAsync(stream, data, Options, cancellationToken);
            File.Move(temp, filePath, overwrite: true);
        }
        finally { _gate.Release(); }
    }
}

/// <summary>Name, hash and file list of a torrent once its metadata is known.</summary>
public sealed record TorrentMetadata(string InfoHash, string Name, IReadOnlyList<TorrentFileInfo> Files);

/// <summary>Metadata may be present even when there are no peers to transfer the selected audio.</summary>
public sealed record TorrentDownloadReadiness(
    int TotalFiles,
    IReadOnlyList<string> SelectedPaths,
    long SelectedBytes,
    string? Error = null)
{
    public bool IsReady => SelectedPaths.Count > 0 && SelectedBytes > 0 && string.IsNullOrWhiteSpace(Error);
}

/// <summary>Live swarm state. Metadata, connected peers and file-transfer progress are separate facts.</summary>
public sealed record TorrentProgress(
    long BytesDownloaded,
    long TotalBytes,
    bool GettingMetadata,
    int Peers = 0,
    bool WaitingForPeers = false,
    int AvailablePeers = 0);

/// <summary>The BitTorrent client. The real one (MonoTorrent) is in Libation.Mobile.Torrent.</summary>
public interface ITorrentEngine
{
    /// <summary>Reads hash, name and files from a .torrent file on disk.</summary>
    Task<TorrentMetadata> ReadTorrentFileAsync(string torrentFilePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads the files chosen by <paramref name="select"/> (called once metadata is known; it receives
    /// all files and returns the indexes to fetch, and may throw to stop). Files land in
    /// <paramref name="saveDirectory"/>. Progress is persisted by the engine so a killed app resumes.
    /// Stops seeding as soon as the chosen files are complete. Returns the metadata and the chosen file paths
    /// relative to <paramref name="saveDirectory"/>.
    /// </summary>
    Task<TorrentDownloadResult> DownloadAsync(
        TorrentEntry entry,
        string saveDirectory,
        Func<IReadOnlyList<TorrentFileInfo>, IReadOnlyList<int>> select,
        IProgress<TorrentProgress> progress,
        CancellationToken cancellationToken = default,
        Func<TorrentMetadata, IReadOnlyList<int>, CancellationToken, Task>? onMetadataReady = null);
}

public sealed record TorrentDownloadResult(TorrentMetadata Metadata, IReadOnlyList<string> RelativePaths);

public sealed class TorrentException(string message, Exception? inner = null) : IOException(message, inner);

public sealed record TorrentAddResult(bool Success, string Message, string? AudiobookId = null);

/// <summary>What the Torrent tab needs: add a magnet link or .torrent file, or forget an entry.</summary>
public interface ITorrentLibrary
{
    Task<TorrentAddResult> AddMagnetAsync(string magnetLink, CancellationToken cancellationToken = default);
    Task<TorrentAddResult> AddTorrentFileAsync(string localTorrentFilePath, CancellationToken cancellationToken = default);
    /// <summary>Forgets the entry and its staging data. The library card is removed by the caller.</summary>
    Task ForgetAsync(string audiobookId, CancellationToken cancellationToken = default);
    /// <summary>Known audio size and file count per book id, for matching against files already on the device.</summary>
    Task<IReadOnlyDictionary<string, SourceFileSet>> GetFileSetsAsync(CancellationToken cancellationToken = default);
    /// <summary>The files inside the torrent (names and sizes) once known; empty while a magnet has not fetched its metadata.</summary>
    Task<IReadOnlyList<TorrentFileInfo>> GetFilesAsync(string audiobookId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<TorrentFileInfo>>([]);
    /// <summary>Returns the actual files this app will request, separately from the complete metadata file list.</summary>
    Task<TorrentDownloadReadiness?> GetDownloadReadinessAsync(string audiobookId, CancellationToken cancellationToken = default)
        => Task.FromResult<TorrentDownloadReadiness?>(null);
}

/// <summary>Everything a platform supplies for torrents.</summary>
public sealed record TorrentServices(ITorrentLibrary Library, IDownloadTransport Transport);
