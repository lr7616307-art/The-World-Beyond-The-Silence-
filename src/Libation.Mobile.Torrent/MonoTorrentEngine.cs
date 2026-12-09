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
        CancellationToken cancellationToken = default,
        Func<TorrentMetadata, IReadOnlyList<int>, CancellationToken, Task>? onMetadataReady = null)
    {
        var tag = entry.InfoHash.Length >= 8 ? entry.InfoHash[..8] : entry.InfoHash;
        Directory.CreateDirectory(cacheDirectory);
        Directory.CreateDirectory(saveDirectory);
        // Keep DHT state and magnet metadata in the same persistent cache directory so
        // a restart can bootstrap more quickly. DHT and PEX are enabled for public torrents;
        // MonoTorrent automatically disables them for private torrents.
        var settings = new EngineSettingsBuilder
        {
            CacheDirectory = cacheDirectory,
            AllowLocalPeerDiscovery = true,
            AutoSaveLoadDhtCache = true,
            AutoSaveLoadMagnetLinkMetadata = true
        }.ToSettings();
        using var engine = new ClientEngine(settings);
        var torrentSettings = new TorrentSettingsBuilder
        {
            AllowDht = true,
            AllowPeerExchange = true
        }.ToSettings();

        TorrentManager manager;
        if (entry.TorrentFilePath is { } file && File.Exists(file))
            manager = await engine.AddAsync(await MtTorrent.LoadAsync(file), saveDirectory, torrentSettings);
        else if (entry.Magnet is { } magnet && MagnetLink.TryParse(magnet, out var link) && link is not null)
            manager = await engine.AddAsync(link, saveDirectory, torrentSettings);
        else
            throw new TorrentException("This torrent has no usable link. Remove it and add it again.");

        var discoveredPeerCount = 0;
        var failedConnectionCount = 0;
        string? lastConnectionFailure = null;
        long lastPeerActivityUtcTicks = DateTime.UtcNow.Ticks;
        manager.PeersFound += (_, args) =>
        {
            if (args.NewPeers <= 0) return;
            Interlocked.Add(ref discoveredPeerCount, args.NewPeers);
            Interlocked.Exchange(ref lastPeerActivityUtcTicks, DateTime.UtcNow.Ticks);
            DiagnosticLog.Write($"torrent {tag} peers found: source={args.GetType().Name} new={args.NewPeers} total={args.NewPeers + args.ExistingPeers}");
        };
        manager.ConnectionAttemptFailed += (_, args) =>
        {
            Interlocked.Increment(ref failedConnectionCount);
            Volatile.Write(ref lastConnectionFailure, args.Reason.ToString());
            DiagnosticLog.Write($"torrent {tag} peer connection failed: reason={args.Reason}");
        };
        manager.PeerConnected += (_, _) =>
            DiagnosticLog.Write($"torrent {tag} peer connected: connected={manager.OpenConnections}");
        manager.PeerDisconnected += (_, _) =>
            DiagnosticLog.Write($"torrent {tag} peer disconnected: connected={manager.OpenConnections}");

        try
        {
            DiagnosticLog.Write($"torrent {tag} start dht_supported={ClientEngine.SupportsDht} dht_allowed={manager.CanUseDht} lpd_allowed={manager.CanUseLocalPeerDiscovery} private={manager.HasMetadata && manager.Torrent!.IsPrivate}");
            progress.Report(new TorrentProgress(0, 0, GettingMetadata: !manager.HasMetadata));
            await manager.StartAsync();

            // ---- details (magnet links need peers to send them) ----
            var lastLog = DateTime.MinValue;
            while (!manager.HasMetadata)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfFailed(manager);
                var peers = manager.OpenConnections;
                var known = manager.Peers.Available;
                var now = DateTime.UtcNow;
                if (peers > 0)
                    Interlocked.Exchange(ref lastPeerActivityUtcTicks, now.Ticks);
                var lastPeerActivity = new DateTime(Interlocked.Read(ref lastPeerActivityUtcTicks), DateTimeKind.Utc);
                progress.Report(new TorrentProgress(0, 0, true, peers,
                    WaitingForPeers: peers == 0, AvailablePeers: known));
                if (now - lastLog > TimeSpan.FromSeconds(30))
                {
                    lastLog = now;
                    DiagnosticLog.Write($"torrent {tag} details: connected={peers} available={known} discovered_total={Volatile.Read(ref discoveredPeerCount)} failed_connections={Volatile.Read(ref failedConnectionCount)} last_failure={Volatile.Read(ref lastConnectionFailure) ?? "none"} state={manager.State}");
                }
                if (now - lastPeerActivity > _deadAfter)
                {
                    var discovered = Volatile.Read(ref discoveredPeerCount);
                    var failures = Volatile.Read(ref failedConnectionCount);
                    var lastFailure = Volatile.Read(ref lastConnectionFailure) ?? "none";
                    var detail = known > 0 || discovered > 0
                        ? $"MonoTorrent discovered {Math.Max(known, discovered)} peer candidate(s), but no connection delivered metadata. Failed connection attempts: {failures}; last failure: {lastFailure}."
                        : "No peers have been discovered through the available trackers/DHT.";
                    throw new TorrentException($"Torrent metadata is still unavailable after {(int)_deadAfter.TotalMinutes} minutes. {detail} Check the magnet's trackers and your network, or try another link.");
                }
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

            // Publish metadata and the selected-file set before attempting the actual transfer.
            // A magnet can load cached/remote metadata while the swarm has no connected peers.
            var metadata = new TorrentMetadata(manager.InfoHashes.V1OrV2.ToHex().ToLowerInvariant(), manager.Name, infos);
            if (onMetadataReady is not null)
                await onMetadataReady(metadata, selectedIndexes, cancellationToken);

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
                    DiagnosticLog.Write($"torrent {tag} downloading: selected_progress={percent:0.0}% connected={peers} available={availablePeers} discovered_total={Volatile.Read(ref discoveredPeerCount)} failed_connections={Volatile.Read(ref failedConnectionCount)} last_failure={Volatile.Read(ref lastConnectionFailure) ?? "none"} state={manager.State}");
                }
                if (now - lastMoved > _stalledAfter)
                {
                    var cause = peers > 0
                        ? $"The {peers} connected peer(s) supplied no selected-file data."
                        : availablePeers > 0
                            ? $"{availablePeers} peer candidate(s) were discovered, but none could be connected. Failed attempts: {Volatile.Read(ref failedConnectionCount)}; last failure: {Volatile.Read(ref lastConnectionFailure) ?? "none"}."
                            : "No peers are connected or currently available from trackers/DHT.";
                    throw new TorrentException($"Torrent metadata and file selection are valid, but transfer progress has stalled for {(int)_stalledAfter.TotalMinutes} minutes. {cause} The selected files remain listed; the actual audio bytes were not transferred. Retry later. What is already downloaded is kept.");
                }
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
