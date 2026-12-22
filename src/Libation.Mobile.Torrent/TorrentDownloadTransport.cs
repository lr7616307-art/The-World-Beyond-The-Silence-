using System.Text.RegularExpressions;
using Libation.Mobile.Archives;
using Libation.Mobile.Core;

namespace Libation.Mobile.Torrent;

/// <summary>
/// Downloads the audio of one torrent into app-private staging (no seeding afterwards) and returns a single
/// audio file or a directory of ordered tracks, exactly like the Telegram transport.
/// </summary>
public sealed class TorrentDownloadTransport(
    ITorrentStore store,
    ITorrentEngine engine,
    string stagingRoot,
    Func<bool> deleteArchivesAfterImport,
    ArchiveExtractionOptions? extraction = null,
    Func<string, long?>? freeSpace = null,
    Func<string, string, Task>? onNameResolved = null,
    Func<string, long, Task>? onSizeResolved = null) : IDownloadTransport, IDownloadCacheCleaner
{
    private const long ReserveBytes = 100L * 1024 * 1024;
    private static readonly Regex HashPattern = new("^[0-9a-f]{40}$", RegexOptions.Compiled);
    private readonly Func<string, long?> _freeSpace = freeSpace ?? extraction?.FreeSpace ?? new ArchiveExtractionOptions().FreeSpace;

    public bool CanHandle(DownloadQueueItem item) => item.Source == AudiobookSource.Torrent;

    public Task RemovePartialCacheAsync(DownloadQueueItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanHandle(item) || !AudiobookIds.IsTorrent(item.AudiobookId)) return Task.CompletedTask;
        var hash = item.AudiobookId[AudiobookIds.TorrentPrefix.Length..].ToLowerInvariant();
        if (hash.Length != 40 || !hash.All(Uri.IsHexDigit)) return Task.CompletedTask;
        var directory = Path.Combine(stagingRoot, hash);
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        return Task.CompletedTask;
    }

    public async Task<string> FetchAsync(DownloadQueueItem item, IProgress<DownloadQueueProgress> progress, CancellationToken cancellationToken = default)
    {
        void Report(long bytes, long? total, string stage, double? percent = null)
            => progress.Report(new DownloadQueueProgress(item.AudiobookId, bytes, total, percent, stage));

        Report(0, null, DownloadStages.Resolving);
        var hash = item.AudiobookId[AudiobookIds.TorrentPrefix.Length..].ToLowerInvariant();
        var data = await store.LoadAsync(cancellationToken);
        var entry = HashPattern.IsMatch(hash) ? data.Entries.FirstOrDefault(e => e.InfoHash == hash) : null;
        if (entry is null) throw new TorrentException("This torrent is no longer in your list. Add it again.");

        var directory = Path.Combine(stagingRoot, hash);
        if (StagedBook.TryReadReady(directory) is { } ready) return ready;
        var downloadDirectory = Path.Combine(directory, "dl");
        Directory.CreateDirectory(downloadDirectory);

        long chosenBytes = 0;
        var sizeReported = 0;
        var result = await engine.DownloadAsync(entry, downloadDirectory, files =>
        {
            var indexes = TorrentFileSelection.Select(files);
            chosenBytes = indexes.Sum(i => files[i].Size);
            var isArchive = indexes.Any(i => ArchiveRules.IsArchive(files[i].Path));
            var needed = (long)(chosenBytes * (isArchive ? 2.6 : 1.1)) + ReserveBytes;
            if (_freeSpace(stagingRoot) is { } free && needed > free + AlreadyDownloaded(downloadDirectory))
                throw new TorrentException("There is not enough free storage to download this torrent. Free up space and retry.");
            return indexes;
        }, new InlineProgress(p =>
        {
            if (p.GettingMetadata)
                Report(0, null, p.Peers > 0
                    ? $"Getting torrent details ({p.Peers} connected)"
                    : p.AvailablePeers > 0
                        ? $"Waiting for metadata peers ({p.AvailablePeers} found)"
                        : "Looking for metadata peers");
            else
            {
                if (Interlocked.Exchange(ref sizeReported, 1) == 0 && onSizeResolved is not null && chosenBytes > 0)
                    _ = onSizeResolved(item.AudiobookId, chosenBytes);

                if (p.WaitingForPeers)
                    Report(p.BytesDownloaded, p.TotalBytes,
                        p.AvailablePeers > 0
                            ? $"{DownloadStages.ConnectingToPeers} ({p.AvailablePeers} found)"
                            : DownloadStages.WaitingForPeers);
                else
                    Report(p.BytesDownloaded, p.TotalBytes, DownloadStages.Downloading,
                        p.TotalBytes > 0 ? Math.Min(100, p.BytesDownloaded * 100.0 / p.TotalBytes) : null);
            }
        }), cancellationToken, async (metadata, selectedIndexes, token) =>
        {
            // This must complete before MonoTorrent enters its peer-transfer loop. For a magnet,
            // the metadata itself can be cached/available while no peer can yet send the audio.
            entry.Files = metadata.Files.ToList();
            entry.Name = metadata.Name;
            await store.SaveAsync(data, token);
            if (onNameResolved is not null && !string.IsNullOrWhiteSpace(metadata.Name))
                await onNameResolved(item.AudiobookId, metadata.Name);
            if (onSizeResolved is not null)
            {
                var selectedBytes = selectedIndexes.Sum(index => metadata.Files[index].Size);
                if (selectedBytes > 0)
                {
                    Interlocked.Exchange(ref sizeReported, 1);
                    await onSizeResolved(item.AudiobookId, selectedBytes);
                }
            }
        });

        // Metadata is already durably stored by onMetadataReady, so even a no-peer timeout
        // leaves the detail page able to explain the selected files and download readiness.

        var downloaded = result.RelativePaths.Select(p => Path.Combine(downloadDirectory, p)).ToList();
        if (downloaded.Count == 0 || downloaded.Any(p => !File.Exists(p)))
            throw new TorrentException("The torrent finished but some files are missing. Please retry.");

        try
        {
            return await StagedBook.FinalizeAsync(directory, downloaded, extraction, deleteArchivesAfterImport(),
                Path.Combine(stagingRoot, "kept-archives"),
                stage => Report(chosenBytes, chosenBytes, stage, stage == DownloadStages.Extracting ? 0 : null), cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException && ex is not TorrentException)
        {
            throw new TorrentException(ex.Message, ex);
        }
    }

    private static long AlreadyDownloaded(string directory)
    {
        try { return Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0; }
        catch (IOException) { return 0; }
    }

    private sealed class InlineProgress(Action<TorrentProgress> action) : IProgress<TorrentProgress>
    {
        public void Report(TorrentProgress value) => action(value);
    }
}
