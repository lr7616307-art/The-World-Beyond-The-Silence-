using Libation.Mobile.Core;
using MonoTorrent;
using MonoTorrent.Client;
using MtTorrent = MonoTorrent.Torrent;
using TorrentException = Libation.Mobile.Core.TorrentException;

namespace Libation.Mobile.Torrent;

/// <summary>
/// MonoTorrent-backed engine. One client per download: metadata (magnets), selected files only,
/// fast-resume data kept in <paramref name="cacheDirectory"/> so a killed app continues, and everything stopped
/// the moment the chosen files are complete (no seeding).
/// Torrents can be slow, so waiting is open-ended while anyone is sharing. It only gives up when the swarm looks
/// dead: no peers found for <paramref name="deadAfter"/> while looking for details, or no progress and no peers
/// for <paramref name="stalledAfter"/> while downloading.
/// </summary>
public sealed class MonoTorrentEngine(string cacheDirectory, TimeSpan? deadAfter = null, TimeSpan? stalledAfter = null) : ITorrentEngine
{
    private readonly TimeSpan _deadAfter = deadAfter ?? TimeSpan.FromMinutes(15);
    private readonly TimeSpan _stalledAfter = stalledAfter ?? TimeSpan.FromMinutes(30);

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
        var tag = entry.InfoHash.Length >= 8 ? entry.InfoHash[..8] : entry.InfoHash;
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
            DiagnosticLog.Write($"torrent {tag} start");
            progress.Report(new TorrentProgress(0, 0, GettingMetadata: !manager.HasMetadata));
            await manager.StartAsync();

            // ---- details (magnet links need peers to send them) ----
            var lastAlive = DateTime.UtcNow;
            var lastLog = DateTime.MinValue;
            while (!manager.HasMetadata)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfFailed(manager);
                var peers = manager.OpenConnections;
                var known = manager.Peers.Available;
                var now = DateTime.UtcNow;
                if (peers > 0 || known > 0) lastAlive = now;
                progress.Report(new TorrentProgress(0, 0, true, peers,
                    WaitingForPeers: peers == 0, AvailablePeers: known));
                if (now - lastLog > TimeSpan.FromSeconds(30))
                {
                    lastLog = now;
                    DiagnosticLog.Write($"torrent {tag} details: connected={peers} known={known} state={manager.State}");
                }
                if (now - lastAlive > _deadAfter)
                    throw new TorrentException($"No one is sharing this torrent right now (no peers found for {(int)_deadAfter.TotalMinutes} minutes). It looks dead. Try another link, or try again later.");
                await Task.Delay(2000, cancellationToken);
            }

            var files = manager.Files;
            var infos = files.Select(f => new TorrentFileInfo(f.Path, f.Length)).ToList();
            var selectedIndexes = select(infos)?.ToArray()
                ?? throw new TorrentException("No torrent files were selected for download.");
            if (selectedIndexes.Length == 0)
                throw new TorrentException("Torrent metadata was loaded, but no audio file or supported archive was selected.");
            if (selectedIndexes.Distinct().Count() != selectedIndexes.Length
                || selectedIndexes.Any(index => index < 0 || index >= files.Count))
                throw new TorrentException("The torrent file selection returned an invalid file index. Remove this torrent and add it again.");
            var chosen = selectedIndexes.ToHashSet();
            var chosenBytes = chosen.Sum(i => files[i].Length);
            if (chosenBytes <= 0)
                throw new TorrentException("The selected torrent files are empty; there is no audio data to download.");
            DiagnosticLog.Write($"torrent {tag} details ok: metadata_files={files.Count} selected_files={chosen.Count} selected_bytes={chosenBytes}");
            for (var i = 0; i < files.Count; i++)
                if (!chosen.Contains(i)) await manager.SetFilePriorityAsync(files[i], Priority.DoNotDownload);
            // ---- download (may take hours; only a dead swarm ends it) ----
            long lastBytes = -1;
            var lastMoved = DateTime.UtcNow;
            lastLog = DateTime.MinValue;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfFailed(manager);
                var percent = Math.Min(100.0, manager.PartialProgress);
                var bytes = (long)(chosenBytes * percent / 100.0);
                var peers = manager.OpenConnections;
                var availablePeers = manager.Peers.Available;
                var now = DateTime.UtcNow;
                if (bytes > lastBytes) { lastBytes = bytes; lastMoved = now; }
                progress.Report(new TorrentProgress(bytes, chosenBytes, false, peers,
                    WaitingForPeers: peers == 0 && percent < 100.0, AvailablePeers: availablePeers));
                if (percent >= 100.0) break;
                if (now - lastLog > TimeSpan.FromSeconds(60))
                {
                    lastLog = now;
                    DiagnosticLog.Write($"torrent {tag} downloading: selected_progress={percent:0.0}% connected={peers} available={availablePeers} state={manager.State}");
                }
                if (peers == 0 && now - lastMoved > _stalledAfter)
                    throw new TorrentException($"Torrent metadata is loaded, but the file transfer stalled: no progress and no connected peers for {(int)_stalledAfter.TotalMinutes} minutes. The selected files are still in the torrent, but no peer supplied their data. Retry later; what is already downloaded is kept.");
                await Task.Delay(1000, cancellationToken);
            }

            DiagnosticLog.Write($"torrent {tag} finished");
            var paths = chosen.OrderBy(i => i).Select(i => Path.GetRelativePath(saveDirectory, files[i].FullPath)).ToList();
            var metadata = new TorrentMetadata(manager.InfoHashes.V1OrV2.ToHex().ToLowerInvariant(), manager.Name, infos);
            return new TorrentDownloadResult(metadata, paths);
        }
        finally
        {
            // Stop (saves fast-resume data) and never keep seeding. Must run even when cancelled.
            try { await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(4)); } catch (Exception) { }
            try { await engine.RemoveAsync(manager).WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        }
    }

    private static void ThrowIfFailed(TorrentManager manager)
    {
        if (manager.State != TorrentState.Error) return;
        var reason = manager.Error?.Exception?.Message ?? manager.Error?.Reason.ToString() ?? "unknown error";
        throw new TorrentException("The torrent engine reported an error: " + reason);
    }
}
