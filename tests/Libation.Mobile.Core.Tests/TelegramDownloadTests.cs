using System.IO.Compression;
using Libation.Mobile.Core;
using Libation.Mobile.Telegram;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class TelegramDownloadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TgDl", Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    public TelegramDownloadTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (Exception) { } }

    private static TelegramMediaItem File_(long id, string name, long size = 600, long group = 0, string mime = "audio/mpeg")
        => new(7, id, group, T0.AddMinutes(id), name, mime, size, 60, "", "", "", false);

    private sealed class Store(params TelegramMediaItem[] items) : ITelegramCatalogueStore
    {
        public TelegramCatalogueData Data = Make(items);
        private static TelegramCatalogueData Make(TelegramMediaItem[] items)
        {
            var d = new TelegramCatalogueData();
            d.Chats[7] = new TelegramChatState { Title = "Books", Selected = true, Items = [.. items] };
            return d;
        }
        public Task<TelegramCatalogueData> LoadAsync(CancellationToken c = default) => Task.FromResult(Data);
        public Task SaveAsync(TelegramCatalogueData d, CancellationToken c = default) { Data = d; return Task.CompletedTask; }
    }

    private sealed class FakeFiles(Func<TelegramMediaItem, byte[]>? content = null) : ITelegramFileSource
    {
        public List<long> Downloaded = [];
        public long? FailOn;
        public bool CrashMidway;
        public bool PauseMidway;
        public string? CachePath;
        public bool CacheReleased;
        public long LastResumeFrom = -1;
        public async Task<string?> DownloadToCacheAsync(TelegramMediaItem item, IProgress<long> bytes, CancellationToken c = default)
        {
            if (CachePath is null) return null;
            var data = content?.Invoke(item) ?? new byte[item.SizeBytes];
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            await File.WriteAllBytesAsync(CachePath, data, c);
            bytes.Report(data.Length);
            return CachePath;
        }
        public Task<long> GetCachedBytesAsync(TelegramMediaItem item, CancellationToken c = default)
            => Task.FromResult(0L);
        public Task ReleaseCachedFileAsync(TelegramMediaItem item, CancellationToken c = default)
        {
            CacheReleased = true;
            return Task.CompletedTask;
        }
        public async Task DownloadAsync(TelegramMediaItem item, Stream destination, long resumeFrom, IProgress<long> bytes, CancellationToken c = default)
        {
            LastResumeFrom = resumeFrom;
            if (PauseMidway) { PauseMidway = false; await destination.WriteAsync(new byte[700_000], c); throw new OperationCanceledException("paused"); }
            if (CrashMidway) { CrashMidway = false; await destination.WriteAsync(new byte[700_000], c); throw new InvalidOperationException("connection lost"); }
            if (FailOn == item.MessageId) { FailOn = null; await destination.WriteAsync(new byte[10], c); throw new TelegramDownloadException("boom"); }
            Downloaded.Add(item.MessageId);
            var data = content?.Invoke(item) ?? new byte[item.SizeBytes];
            await destination.WriteAsync(data.AsMemory((int)resumeFrom), c);
            bytes.Report(data.Length);
        }
    }

    private sealed class Capture : IProgress<DownloadQueueProgress>
    {
        public List<DownloadQueueProgress> Items = [];
        public void Report(DownloadQueueProgress v) => Items.Add(v);
    }

    private static DownloadQueueItem Item(long firstMessage)
        => new($"telegram:7:{firstMessage}", DownloadStatus.Queued, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private TelegramDownloadTransport Transport(Store store, FakeFiles files, bool deleteArchives = true, long? free = null)
        => new(store, files, Path.Combine(_root, "staging"), () => deleteArchives, freeSpace: _ => free);

    [Fact]
    public async Task SingleAudio_ReturnsOneFile_AndReportsStages()
    {
        var files = new FakeFiles();
        var progress = new Capture();
        var path = await Transport(new Store(File_(5, "Ikigai.mp3")), files).FetchAsync(Item(5), progress);
        Assert.True(File.Exists(path));
        Assert.EndsWith("Ikigai.mp3", path);
        Assert.Equal(600, new FileInfo(path).Length);
        Assert.Contains(progress.Items, p => p.Stage == DownloadStages.Resolving);
        Assert.Contains(progress.Items, p => p.Stage == DownloadStages.Downloading && p.Percentage == 100);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "staging"), "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task HandMadeBook_DownloadsEverySelectedFile_InSelectionOrder_WithCombinedProgress()
    {
        var store = new Store(File_(20, "Part A.mp3", size: 600), File_(21, "Part B.mp3", size: 400), File_(22, "Part C.mp3", size: 200));
        store.Data.Chats[7].ManualGroups.Add([21, 20]); // picked B first, then A
        var files = new FakeFiles();
        var progress = new Capture();
        var path = await Transport(store, files).FetchAsync(Item(20), progress);
        Assert.Equal([21L, 20L], files.Downloaded);
        var names = (Directory.Exists(path) ? Directory.GetFiles(path, "*", SearchOption.AllDirectories) : [path]).Select(Path.GetFileName).OrderBy(x => x).ToArray();
        Assert.Equal(["001 - Part B.mp3", "002 - Part A.mp3"], names);
        var last = progress.Items.Last(p => p.Stage == DownloadStages.Downloading);
        Assert.Equal(1000, last.BytesReceived);
        Assert.Equal(1000, last.TotalBytes);
        // Progress carries on from the first part's bytes instead of restarting.
        Assert.Contains(progress.Items, p => p.Stage == DownloadStages.Downloading && p.BytesReceived == 400);
    }

    [Fact]
    public async Task PersistentSourceCache_IsMovedToStagingAndReleasedAfterCompletion()
    {
        var cachePath = Path.Combine(_root, "tdlib-files", "opaque-cache-file");
        var files = new FakeFiles { CachePath = cachePath };
        var path = await Transport(new Store(File_(32, "Cached.mp3", size: 600)), files)
            .FetchAsync(Item(32), new Capture());

        Assert.True(File.Exists(path));
        Assert.Equal(600, new FileInfo(path).Length);
        Assert.False(File.Exists(cachePath));
        Assert.True(files.CacheReleased);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "staging"), "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task PausedDownload_RetainsPartialFile_AndResumesAtLastWholeChunk()
    {
        var files = new FakeFiles { PauseMidway = true };
        var store = new Store(File_(31, "Paused.mp3", size: 1_500_000));
        var transport = Transport(store, files);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            transport.FetchAsync(Item(31), new Capture()));

        var partial = Assert.Single(Directory.GetFiles(Path.Combine(_root, "staging"), "*.part", SearchOption.AllDirectories));
        Assert.Equal(700_000, new FileInfo(partial).Length);

        var path = await transport.FetchAsync(Item(31), new Capture());
        Assert.Equal(ITelegramFileSource.ChunkSize, files.LastResumeFrom);
        Assert.Equal(1_500_000, new FileInfo(path).Length);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "staging"), "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task InterruptedDownload_ResumesAtLastWholeChunk()
    {
        var files = new FakeFiles { CrashMidway = true };
        var store = new Store(File_(30, "Long.mp3", size: 1_500_000));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Transport(store, files).FetchAsync(Item(30), new Capture()));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "staging"), "*.part", SearchOption.AllDirectories));

        var path = await Transport(store, files).FetchAsync(Item(30), new Capture());
        Assert.Equal(ITelegramFileSource.ChunkSize, files.LastResumeFrom); // 700,000 bytes kept -> one whole 512 KB chunk
        Assert.Equal(1_500_000, new FileInfo(path).Length);
    }

    [Fact]
    public async Task MediaGroup_ReturnsDirectoryOfOrderedTracks()
    {
        var store = new Store(File_(11, "Dune 01.mp3", group: 9), File_(12, "Dune 02.mp3", group: 9), File_(13, "Dune 03.mp3", group: 9));
        var path = await Transport(store, new FakeFiles()).FetchAsync(Item(11), new Capture());
        Assert.True(Directory.Exists(path));
        var names = (Directory.Exists(path) ? Directory.GetFiles(path, "*", SearchOption.AllDirectories) : [path]).Select(Path.GetFileName).OrderBy(x => x).ToArray();
        Assert.Equal(["001 - Dune 01.mp3", "002 - Dune 02.mp3", "003 - Dune 03.mp3"], names);
    }

    [Fact]
    public async Task Archive_IsExtracted_JunkDropped_AndArchiveDeletedOrKept()
    {
        static byte[] Zip(TelegramMediaItem _)
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            {
                foreach (var name in new[] { "Book/01 Intro.mp3", "Book/02 Main.mp3", "Book/info.nfo", "Book/Sample/sample.mp3" })
                {
                    using var s = zip.CreateEntry(name).Open();
                    s.Write(new byte[500]);
                }
            }
            return ms.ToArray();
        }
        foreach (var deleteArchives in new[] { true, false })
        {
            var sub = Path.Combine(_root, deleteArchives ? "a" : "b");
            Directory.CreateDirectory(sub);
            var transport = new TelegramDownloadTransport(
                new Store(File_(20, "Book.zip", size: Zip(null!).Length, mime: "application/zip")), new FakeFiles(Zip),
                Path.Combine(sub, "staging"), () => deleteArchives, freeSpace: _ => null);
            var path = await transport.FetchAsync(Item(20), new Capture());
            Assert.True(Directory.Exists(path));
            Assert.Equal(2, Directory.GetFiles(path).Length);
            var kept = Path.Combine(sub, "staging", "kept-archives");
            Assert.Equal(deleteArchives ? 0 : 1, Directory.Exists(kept) ? Directory.GetFiles(kept).Length : 0);
        }
    }

    [Fact]
    public async Task ArchiveWithoutAudio_FailsClearly()
    {
        static byte[] Zip(TelegramMediaItem _)
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true)) { using var s = zip.CreateEntry("readme.nfo").Open(); s.Write(new byte[5]); }
            return ms.ToArray();
        }
        var t = new TelegramDownloadTransport(new Store(File_(30, "Empty.zip", size: Zip(null!).Length, mime: "application/zip")), new FakeFiles(Zip),
            Path.Combine(_root, "s2"), () => true, freeSpace: _ => null);
        await Assert.ThrowsAsync<TelegramDownloadException>(() => t.FetchAsync(Item(30), new Capture()));
    }

    [Fact]
    public async Task Retry_KeepsFinishedFiles_AndOnlyFetchesWhatIsMissing()
    {
        var store = new Store(File_(11, "Dune 01.mp3", group: 9), File_(12, "Dune 02.mp3", group: 9), File_(13, "Dune 03.mp3", group: 9));
        var files = new FakeFiles { FailOn = 12 };
        var transport = Transport(store, files);
        await Assert.ThrowsAsync<TelegramDownloadException>(() => transport.FetchAsync(Item(11), new Capture()));
        Assert.Equal([11L], files.Downloaded);

        var path = await transport.FetchAsync(Item(11), new Capture());
        Assert.Equal([11L, 12, 13], files.Downloaded);           // 11 was not fetched again
        Assert.Equal(3, Directory.GetFiles(path).Length);
    }

    [Fact]
    public async Task AlreadyPrepared_IsReturnedWithoutDownloading()
    {
        var store = new Store(File_(5, "A.mp3"));
        var files = new FakeFiles();
        var transport = Transport(store, files);
        var first = await transport.FetchAsync(Item(5), new Capture());
        files.Downloaded.Clear();
        var second = await transport.FetchAsync(Item(5), new Capture());
        Assert.Equal(first, second);
        Assert.Empty(files.Downloaded);
    }

    [Fact]
    public async Task NotEnoughSpace_FailsBeforeDownloading()
    {
        var files = new FakeFiles();
        await Assert.ThrowsAsync<TelegramDownloadException>(() =>
            Transport(new Store(File_(5, "A.mp3", size: 50_000_000)), files, free: 1_000).FetchAsync(Item(5), new Capture()));
        Assert.Empty(files.Downloaded);
    }

    [Fact]
    public async Task UnknownBook_ExplainsToScanAgain()
    {
        var ex = await Assert.ThrowsAsync<TelegramDownloadException>(() =>
            Transport(new Store(File_(5, "A.mp3")), new FakeFiles()).FetchAsync(Item(99), new Capture()));
        Assert.Contains("Scan", ex.Message);
    }

    [Fact]
    public async Task TruncatedDownload_IsRejected()
    {
        var files = new FakeFiles(_ => new byte[100]);
        await Assert.ThrowsAsync<TelegramDownloadException>(() =>
            Transport(new Store(File_(5, "A.mp3", size: 600)), files).FetchAsync(Item(5), new Capture()));
    }

    [Fact]
    public async Task ImportTrackByMove_GivesEachTrackItsOwnPrivateFile()
    {
        var service = new LocalAudioImportService(Path.Combine(_root, "audio"));
        var a = Path.Combine(_root, "a.mp3"); var b = Path.Combine(_root, "b.mp3");
        await File.WriteAllBytesAsync(a, [1]); await File.WriteAllBytesAsync(b, [2]);
        var p0 = await service.ImportTrackByMoveAsync("telegram:7:1", 0, "a.mp3", a);
        var p1 = await service.ImportTrackByMoveAsync("telegram:7:1", 1, "b.mp3", b);
        Assert.NotEqual(p0, p1);
        Assert.Equal([1], await File.ReadAllBytesAsync(p0));
        Assert.False(File.Exists(a));
    }

    [Fact]
    public async Task Worker_DirectoryResult_GoesToMultiFileHandler_InNaturalOrder()
    {
        var dir = Path.Combine(_root, "multi"); Directory.CreateDirectory(dir);
        foreach (var n in new[] { "010 - c.mp3", "002 - b.mp3", "001 - a.mp3", "cover.jpg" }) await File.WriteAllBytesAsync(Path.Combine(dir, n), [1]);
        var queue = new JsonDownloadQueue(Path.Combine(_root, "q.json"));
        await queue.EnqueueAsync("telegram:7:1");
        var handler = new MultiHandler();
        var worker = new DownloadQueueWorker(queue, new AudioFileDownloader(new HttpClient()), new NoSource(), handler,
            directFetcher: null, quality: null, transports: [new DirTransport(dir)]);
        Assert.True(await worker.ProcessNextAsync(preferredAudiobookId: "telegram:7:1"));
        Assert.Equal(["001 - a.mp3", "002 - b.mp3", "010 - c.mp3"], handler.Files.Select(Path.GetFileName));
        Assert.Equal(DownloadStatus.Completed, (await queue.GetItemsAsync()).Single().Status);
    }

    [Fact]
    public async Task Worker_ShowsTheTransportsOwnFailureMessage()
    {
        var queue = new JsonDownloadQueue(Path.Combine(_root, "q2.json"));
        await queue.EnqueueAsync("telegram:7:1");
        var worker = new DownloadQueueWorker(queue, new AudioFileDownloader(new HttpClient()), new NoSource(), new MultiHandler(),
            directFetcher: null, quality: null, transports: [new FailingTransport()]);
        await worker.ProcessNextAsync(preferredAudiobookId: "telegram:7:1");
        var item = (await queue.GetItemsAsync()).Single();
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal("Nobody is sharing this.", item.ErrorMessage);
    }

    [Fact]
    public void TelegramErrors_UnknownFailureNamesItsType_KnownOnesStayFriendly()
    {
        var unknown = TelegramErrorMessages.Describe(new InvalidOperationException("weird thing"));
        Assert.Contains("InvalidOperationException", unknown);
        Assert.Contains("weird thing", unknown);
        Assert.Equal(TelegramErrorMessages.Describe("PHONE_NUMBER_INVALID"),
            TelegramErrorMessages.Describe(new IOException("PHONE_NUMBER_INVALID")));
    }

    [Fact]
    public void StorageSpace_NeverReportsZero_ForAFolderThatDoesNotExistYet()
    {
        // A platform that cannot tell reports "unknown" (null), never 0, which would block every download.
        var free = StorageSpace.GetFreeBytes(Path.Combine(_root, "not", "created", "yet"));
        Assert.True(free is null || free > 0);
    }

    [Theory]
    [InlineData("App", "Telegram app")]
    [InlineData("Sms", "by SMS")]
    [InlineData("Call", "call you")]
    [InlineData(null, "Check your Telegram app")]
    public void TelegramCodeDelivery_IsExplained(string? via, string expected)
        => Assert.Contains(expected, TelegramAccountService.DescribeDelivery(via));

    private sealed class FailingTransport : IDownloadTransport
    {
        public bool CanHandle(DownloadQueueItem item) => true;
        public Task<string> FetchAsync(DownloadQueueItem item, IProgress<DownloadQueueProgress> p, CancellationToken c = default)
            => throw new TorrentException("Nobody is sharing this.");
    }

    private sealed class MultiHandler : IAudioDownloadCompletionHandler, IMultiFileDownloadCompletionHandler
    {
        public IReadOnlyList<string> Files = [];
        public Task PublishAsync(DownloadQueueItem item, string stagingFilePath, CancellationToken c = default) => throw new InvalidOperationException();
        public Task PublishTracksAsync(DownloadQueueItem item, IReadOnlyList<string> files, CancellationToken c = default) { Files = files; return Task.CompletedTask; }
    }

    private sealed class DirTransport(string dir) : IDownloadTransport
    {
        public bool CanHandle(DownloadQueueItem item) => true;
        public Task<string> FetchAsync(DownloadQueueItem item, IProgress<DownloadQueueProgress> p, CancellationToken c = default) => Task.FromResult(dir);
    }

    private sealed class NoSource : IAuthorizedAudioDownloadSource
    {
        public Task<AuthorizedAudioDownload> ResolveAsync(string audiobookId, CancellationToken c = default) => throw new InvalidOperationException();
    }
}
