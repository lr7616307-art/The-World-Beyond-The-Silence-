using Libation.Mobile.Core;
using MonoTorrent;
using MonoTorrent.Client;
using MtTorrent = MonoTorrent.Torrent;
using TorrentException = Libation.Mobile.Core.TorrentException;

namespace Libation.Mobile.Torrent;

/// <summary>
/// MonoTorrent-backed engine. One short-lived client per download: metadata (magnets), selected files only,
/// fast-resume data kept in <paramref name="cacheDirectory"/> so a killed app continues, and everything stopped
/// the moment the chosen files are complete (no seeding).
/// </summary>
public sealed class MonoTorrentEngine(string cacheDirectory, TimeSpan? metadataTimeout = null) : ITorrentEngine
{
    private readonly TimeSpan _metadataTimeout = metadataTimeout ?? TimeSpan.FromMinutes(3);

    public async Task<TorrentMetadata> ReadTorrentFileAsync(string torrentFilePath, CancellationToken cancellationToken = default)
    {
        var torrent = await MtTorrent.LoadAsync(torrentFilePath);
        return new TorrentMetadata(
            torrent.InfoHashes.V1OrV2.ToHex().ToLowerInvariant(),
            torrent.Name,
            torrent.Files.Select(f => new TorrentFileInfo(f.Path, f.Length)).ToList());
    }

    public async Task<TorrentDownloadResult> DownloadAsync(
        TorrentEntry entry,
        string saveDirectory,
        Func<IReadOnlyList<TorrentFileInfo>, IReadOnlyList<int>> select,
        IProgress<TorrentProgress> progress,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(cacheDirectory);
        Directory.CreateDirectory(saveDirectory);
        var settings = new EngineSettingsBuilder { CacheDirectory = cacheDirectory }.ToSettings();
        using var engine = new ClientEngine(settings);

        TorrentManager manager;
        if (entry.TorrentFilePath is { } file && File.Exists(file))
            manager = await engine.AddAsync(await MtTorrent.LoadAsync(file), saveDirectory);
        else if (entry.Magnet is { } magnet && MagnetLink.TryParse(magnet, out var link) && link is not null)
            manager = await engine.AddAsync(link, saveDirectory);
        else
            throw new TorrentException("This torrent has no usable link. Remove it and add it again.");

        try
        {
            progress.Report(new TorrentProgress(0, 0, GettingMetadata: !manager.HasMetadata));
            await manager.StartAsync();
            if (!manager.HasMetadata)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_metadataTimeout);
                try { await manager.WaitForMetadataAsync(timeout.Token); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TorrentException("Could not get the torrent details. It may have no active peers; try again later.");
                }
            }

            var files = manager.Files;
            var infos = files.Select(f => new TorrentFileInfo(f.Path, f.Length)).ToList();
            var chosen = select(infos).ToHashSet();
            for (var i = 0; i < files.Count; i++)
                if (!chosen.Contains(i)) await manager.SetFilePriorityAsync(files[i], Priority.DoNotDownload);
            var chosenBytes = chosen.Sum(i => files[i].Length);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (manager.State == TorrentState.Error)
                    throw new TorrentException(manager.Error?.Exception?.Message ?? "The torrent failed.");
                var percent = manager.PartialProgress;
                progress.Report(new TorrentProgress((long)(chosenBytes * Math.Min(100.0, percent) / 100.0), chosenBytes, false));
                if (percent >= 100.0) break;
                await Task.Delay(1000, cancellationToken);
            }

            var paths = chosen.OrderBy(i => i).Select(i => Path.GetRelativePath(saveDirectory, files[i].FullPath)).ToList();
            var metadata = new TorrentMetadata(manager.InfoHashes.V1OrV2.ToHex().ToLowerInvariant(), manager.Name, infos);
            return new TorrentDownloadResult(metadata, paths);
        }
        finally
        {
            // Stop (saves fast-resume data) and never keep seeding. Must run even when cancelled.
            try { await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
            try { await engine.RemoveAsync(manager).WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
        }
    }
}
