using Libation.Mobile.Core;
using Libation.Mobile.Torrent;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class TorrentTests : IDisposable
{
    private const string Hash = "0123456789abcdef0123456789abcdef01234567";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TorrentTests", Guid.NewGuid().ToString("N"));
    public TorrentTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (Exception) { } }

    // ---- magnet parsing ----
    [Fact]
    public void Magnet_Hex_Name_Trackers()
    {
        Assert.True(TorrentMagnet.TryParse($"  magnet:?xt=urn:btih:{Hash.ToUpperInvariant()}&dn=Moby+Dick%20Audio&tr=udp%3A%2F%2Ft.example%3A80 ", out var link));
        Assert.Equal(Hash, link!.InfoHash);
        Assert.Equal("Moby Dick Audio", link.Name);
        Assert.Equal(["udp://t.example:80"], link.Trackers);
    }

    [Fact]
    public void Magnet_Base32_IsConvertedToHex()
    {
        // 20 zero bytes -> 32 'A's in base32 -> 40 zeros.
        Assert.True(TorrentMagnet.TryParse("magnet:?xt=urn:btih:" + new string('A', 32), out var link));
        Assert.Equal(new string('0', 40), link!.InfoHash);
    }

    [Fact]
    public void Magnet_ExactLength_IsRead()
    {
        Assert.True(TorrentMagnet.TryParse($"magnet:?xt=urn:btih:{Hash}&xl=123456789", out var link));
        Assert.Equal(123456789L, link!.ExactLength);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://example.com/a.torrent")]
    [InlineData("magnet:?dn=NoHash")]
    [InlineData("magnet:?xt=urn:btih:zzzz")]
    [InlineData("magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef0123456")]
    public void Magnet_Invalid_IsRejected(string? text) => Assert.False(TorrentMagnet.TryParse(text, out _));

    // ---- file selection ----
    [Fact]
    public void Selection_PrefersAudio_SkipsSamplesAndJunk()
    {
        var files = new List<TorrentFileInfo>
        {
            new("Book/01.mp3", 10), new("Book/sample.mp3", 10), new("Book/cover.jpg", 5),
            new("Book/info.nfo", 1), new("Book/02.mp3", 10), new("Book/all.zip", 20)
        };
        // Audio plus the cover and info file that come with it; the sample is skipped.
        Assert.Equal([0, 2, 3, 4], TorrentFileSelection.Select(files));
    }

    [Fact]
    public void Selection_FallsBackToArchives_AndFailsWhenNothing()
    {
        Assert.Equal([0, 1], TorrentFileSelection.Select([new("a.nfo", 1), new("book.zip", 9)]));
        Assert.Throws<TorrentException>(() => TorrentFileSelection.Select([new("movie.mkv", 99)]));
    }

    // ---- transport ----
    private sealed class MemStore : ITorrentStore
    {
        public TorrentData Data = new();
        public Task<TorrentData> LoadAsync(CancellationToken c = default) => Task.FromResult(Data);
        public Task SaveAsync(TorrentData d, CancellationToken c = default) { Data = d; return Task.CompletedTask; }
    }

    private sealed class FakeEngine(IReadOnlyList<TorrentFileInfo> files, bool waitForPeers = false, int availablePeers = 0, bool failAfterMetadata = false) : ITorrentEngine
    {
        public int Calls;
        public IReadOnlyList<int> Chosen = [];
        public Task<TorrentMetadata> ReadTorrentFileAsync(string path, CancellationToken c = default)
            => Task.FromResult(new TorrentMetadata(Hash, "Moby Dick", files));
        public async Task<TorrentDownloadResult> DownloadAsync(TorrentEntry entry, string saveDirectory,
            Func<IReadOnlyList<TorrentFileInfo>, IReadOnlyList<int>> select, IProgress<TorrentProgress> progress,
            CancellationToken c = default, Func<TorrentMetadata, IReadOnlyList<int>, CancellationToken, Task>? onMetadataReady = null)
        {
            Calls++;
            progress.Report(new TorrentProgress(0, 0, true));
            Chosen = select(files);
            var selectedBytes = Chosen.Sum(i => files[i].Size);
            var metadata = new TorrentMetadata(Hash, "Moby Dick", files);
            if (onMetadataReady is not null) await onMetadataReady(metadata, Chosen, c);
            if (waitForPeers)
                progress.Report(new TorrentProgress(0, selectedBytes, false, Peers: 0,
                    WaitingForPeers: true, AvailablePeers: availablePeers));
            if (failAfterMetadata) throw new TorrentException("simulated no-peer timeout after metadata");
            var paths = new List<string>();
            foreach (var i in Chosen)
            {
                var full = Path.Combine(saveDirectory, files[i].Path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllBytesAsync(full, new byte[files[i].Size], c);
                paths.Add(files[i].Path);
            }
            progress.Report(new TorrentProgress(100, 100, false));
            return new TorrentDownloadResult(metadata, paths);
        }
    }

    private sealed class Capture : IProgress<DownloadQueueProgress>
    {
        public List<DownloadQueueProgress> Items = [];
        public void Report(DownloadQueueProgress v) => Items.Add(v);
    }

    private static DownloadQueueItem QueueItem()
        => new($"torrent:{Hash}", DownloadStatus.Queued, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static MemStore StoreWithEntry() => new() { Data = new TorrentData { Entries = [new TorrentEntry { InfoHash = Hash, Magnet = "magnet:?xt=urn:btih:" + Hash }] } };

    private TorrentDownloadTransport Transport(MemStore store, FakeEngine engine, long? free = null, Func<string, string, Task>? named = null)
        => new(store, engine, Path.Combine(_root, "staging"), () => true, freeSpace: _ => free, onNameResolved: named);

    [Fact]
    public async Task Transport_MultiFile_ReturnsOrderedDirectory_AndSavesMetadata()
    {
        var files = new List<TorrentFileInfo> { new("Moby/02.mp3", 600), new("Moby/01.mp3", 600), new("Moby/sample.mp3", 600), new("Moby/x.nfo", 3) };
        var store = StoreWithEntry();
        var engine = new FakeEngine(files);
        string? named = null;
        var progress = new Capture();
        var path = await Transport(store, engine, named: (id, n) => { named = n; return Task.CompletedTask; }).FetchAsync(QueueItem(), progress);

        Assert.True(Directory.Exists(path));
        Assert.Equal(["001 - 01.mp3", "002 - 02.mp3"], Directory.GetFiles(path).Select(Path.GetFileName).OrderBy(x => x));
        // The torrent selector also fetches small companion info files such as .nfo.
        Assert.Equal([0, 1, 3], engine.Chosen);
        Assert.Equal("Moby Dick", store.Data.Entries[0].Name);
        Assert.Equal(4, store.Data.Entries[0].Files.Count);
        Assert.Equal("Moby Dick", named);
        Assert.Contains(progress.Items, p => p.Stage == DownloadStages.Resolving);
        Assert.Contains(progress.Items, p => p.Stage == DownloadStages.Downloading && p.Percentage == 100);
    }

    [Fact]
    public async Task Transport_ReportsWaitingForPeersAfterMetadataIsLoaded()
    {
        var files = new List<TorrentFileInfo>
        {
            new("Moby/01.mp3", 1000), new("Moby/sample.mp3", 500), new("Moby/cover.jpg", 20)
        };
        var progress = new Capture();
        var engine = new FakeEngine(files, waitForPeers: true);

        await Transport(StoreWithEntry(), engine).FetchAsync(QueueItem(), progress);

        Assert.Contains(progress.Items, item => item.Stage == DownloadStages.WaitingForPeers && item.Percentage is null);
        Assert.DoesNotContain(progress.Items, item => item.Stage == DownloadStages.Downloading && item.Percentage == 0);
    }

    [Fact]
    public async Task Transport_ReportsConnectingWhenPeerCandidatesExistButNoneAreConnected()
    {
        var files = new List<TorrentFileInfo> { new("Moby/01.mp3", 1000) };
        var progress = new Capture();
        var engine = new FakeEngine(files, waitForPeers: true, availablePeers: 4);

        await Transport(StoreWithEntry(), engine).FetchAsync(QueueItem(), progress);

        Assert.Contains(progress.Items, item => item.Stage == $"{DownloadStages.ConnectingToPeers} (4 found)" && item.Percentage is null);
    }

    [Fact]
    public async Task Library_ReportsWhichMetadataFilesAreActuallySelectedForDownload()
    {
        var files = new List<TorrentFileInfo>
        {
            new("Moby/01.mp3", 1000), new("Moby/sample.mp3", 500),
            new("Moby/cover.jpg", 20), new("Moby/book.zip", 4000)
        };
        var store = StoreWithEntry();
        store.Data.Entries[0].Files = files;
        var library = new Library();
        var service = new TorrentLibraryService(store, library, new FakeEngine(files),
            Path.Combine(_root, "torrent-files"), Path.Combine(_root, "staging"));

        var readiness = await service.GetDownloadReadinessAsync($"torrent:{Hash}");

        Assert.NotNull(readiness);
        Assert.Equal(4, readiness.TotalFiles);
        Assert.True(readiness.IsReady);
        Assert.Contains("Moby/01.mp3", readiness.SelectedPaths);
        Assert.Contains("Moby/cover.jpg", readiness.SelectedPaths);
        Assert.DoesNotContain("Moby/sample.mp3", readiness.SelectedPaths);
        Assert.DoesNotContain("Moby/book.zip", readiness.SelectedPaths);
        Assert.Equal(1020, readiness.SelectedBytes);
    }

    [Fact]
    public async Task Transport_PersistsMagnetMetadataAndSelectionBeforePeerTransferCompletes()
    {
        var files = new List<TorrentFileInfo>
        {
            new("Moby/01.mp3", 1000), new("Moby/sample.mp3", 500), new("Moby/cover.jpg", 20)
        };
        var store = StoreWithEntry();
        var engine = new FakeEngine(files, waitForPeers: true, failAfterMetadata: true);
        var transport = Transport(store, engine);

        var exception = await Assert.ThrowsAsync<TorrentException>(
            () => transport.FetchAsync(QueueItem(), new Capture()));

        Assert.Contains("no-peer timeout", exception.Message);
        Assert.Equal(files, store.Data.Entries[0].Files);
        Assert.Equal("Moby Dick", store.Data.Entries[0].Name);

        var service = new TorrentLibraryService(store, new Library(), engine,
            Path.Combine(_root, "torrent-files"), Path.Combine(_root, "staging"));
        var readiness = await service.GetDownloadReadinessAsync($"torrent:{Hash}");
        Assert.NotNull(readiness);
        Assert.True(readiness.IsReady);
        Assert.Equal(3, readiness.TotalFiles);
        Assert.Equal(2, readiness.SelectedPaths.Count);
        Assert.Equal(1020, readiness.SelectedBytes);
    }

    [Fact]
    public async Task Transport_AlreadyPrepared_DoesNotUseTheEngineAgain()
    {
        var engine = new FakeEngine([new("only.mp3", 500)]);
        var transport = Transport(StoreWithEntry(), engine);
        var first = await transport.FetchAsync(QueueItem(), new Capture());
        var second = await transport.FetchAsync(QueueItem(), new Capture());
        Assert.Equal(first, second);
        Assert.Equal(1, engine.Calls);
        Assert.EndsWith("only.mp3", first);
    }

    [Fact]
    public async Task Transport_NotEnoughSpace_Fails()
    {
        var engine = new FakeEngine([new("big.mp3", 50_000_000)]);
        await Assert.ThrowsAsync<TorrentException>(() => Transport(StoreWithEntry(), engine, free: 1000).FetchAsync(QueueItem(), new Capture()));
    }

    [Fact]
    public async Task Transport_UnknownTorrent_ExplainsToAddAgain()
    {
        var ex = await Assert.ThrowsAsync<TorrentException>(() => Transport(new MemStore(), new FakeEngine([])).FetchAsync(QueueItem(), new Capture()));
        Assert.Contains("Add it again", ex.Message);
    }

    // ---- library service ----
    private sealed class Library : ILibraryRepository
    {
        public Dictionary<string, Audiobook> Books = [];
        public Task<IReadOnlyList<Audiobook>> GetBooksAsync(CancellationToken c = default) => Task.FromResult<IReadOnlyList<Audiobook>>(Books.Values.ToList());
        public Task EnsureInitializedAsync(IEnumerable<Audiobook> b, CancellationToken c = default) => Task.CompletedTask;
        public Task ReplaceAllAsync(IEnumerable<Audiobook> b, CancellationToken c = default) { Books = b.ToDictionary(x => x.Id); return Task.CompletedTask; }
        public Task UpsertAsync(Audiobook b, CancellationToken c = default) { Books[b.Id] = b; return Task.CompletedTask; }
        public Task<bool> RemoveAsync(string id, CancellationToken c = default) => Task.FromResult(Books.Remove(id));
    }

    [Fact]
    public async Task Library_AddMagnet_CreatesTorrentCard_Once_AndRejectsGarbage()
    {
        var store = new MemStore(); var lib = new Library();
        var service = new TorrentLibraryService(store, lib, new FakeEngine([]), Path.Combine(_root, "files"), Path.Combine(_root, "staging"));

        var bad = await service.AddMagnetAsync("hello");
        Assert.False(bad.Success);

        var ok = await service.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash}&dn=Moby%20Dick");
        Assert.True(ok.Success);
        Assert.Equal($"torrent:{Hash}", ok.AudiobookId);
        var card = lib.Books[$"torrent:{Hash}"];
        Assert.Equal("Moby Dick", card.Title);
        Assert.Equal(AudiobookSource.Torrent, card.Source);

        await service.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash}");
        Assert.Single(store.Data.Entries);
        Assert.Single(lib.Books);
    }

    [Fact]
    public async Task Library_PlaceholderTitle_IsReplacedByRealName_ButEditsAreKept()
    {
        var lib = new Library();
        var service = new TorrentLibraryService(new MemStore(), lib, new FakeEngine([]), Path.Combine(_root, "f"), Path.Combine(_root, "s"));
        await service.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash}");
        var id = $"torrent:{Hash}";
        Assert.StartsWith("Torrent ", lib.Books[id].Title);
        await service.NameResolvedAsync(id, "Real Name");
        Assert.Equal("Real Name", lib.Books[id].Title);
        await service.NameResolvedAsync(id, "Other");
        Assert.Equal("Real Name", lib.Books[id].Title);
    }

    [Fact]
    public async Task Library_AddTorrentFile_UsesEngineMetadata_AndForgetCleansUp()
    {
        var store = new MemStore(); var lib = new Library();
        var engine = new FakeEngine([new("a.mp3", 1_048_576), new("b.mp3", 1_048_576)]);
        var service = new TorrentLibraryService(store, lib, engine, Path.Combine(_root, "files"), Path.Combine(_root, "staging"));
        var source = Path.Combine(_root, "x.torrent");
        await File.WriteAllBytesAsync(source, [1, 2, 3]);

        var result = await service.AddTorrentFileAsync(source);
        Assert.True(result.Success);
        var kept = Path.Combine(_root, "files", Hash + ".torrent");
        Assert.True(File.Exists(kept));
        Assert.Equal("Moby Dick", lib.Books[$"torrent:{Hash}"].Title);
        Assert.Equal(2, store.Data.Entries[0].Files.Count);

        Directory.CreateDirectory(Path.Combine(_root, "staging", Hash));
        await service.ForgetAsync($"torrent:{Hash}");
        Assert.Empty(store.Data.Entries);
        Assert.False(File.Exists(kept));
        Assert.False(Directory.Exists(Path.Combine(_root, "staging", Hash)));
    }
}
