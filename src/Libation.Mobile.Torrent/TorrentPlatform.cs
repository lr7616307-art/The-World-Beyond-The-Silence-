using Libation.Mobile.Core;

namespace Libation.Mobile.Torrent;

public static class TorrentPlatform
{
    /// <summary>Builds the library service and download transport on top of the MonoTorrent engine.</summary>
    public static TorrentServices Create(
        ILibraryRepository library,
        string dataDirectory,
        Func<bool> deleteArchivesAfterImport,
        string? persistentDownloadDirectory = null)
    {
        var downloadRoot = string.IsNullOrWhiteSpace(persistentDownloadDirectory)
            ? dataDirectory
            : Path.GetFullPath(persistentDownloadDirectory);
        var store = new JsonTorrentStore(Path.Combine(dataDirectory, "torrents.json"));
        var staging = Path.Combine(downloadRoot, "torrent-staging");
        var engine = new MonoTorrentEngine(Path.Combine(downloadRoot, "torrent-cache"));
        var service = new TorrentLibraryService(store, library, engine, Path.Combine(dataDirectory, "torrent-files"), staging);
        var transport = new TorrentDownloadTransport(store, engine, staging, deleteArchivesAfterImport, onNameResolved: service.NameResolvedAsync, onSizeResolved: service.SizeResolvedAsync);
        return new TorrentServices(service, transport);
    }
}
