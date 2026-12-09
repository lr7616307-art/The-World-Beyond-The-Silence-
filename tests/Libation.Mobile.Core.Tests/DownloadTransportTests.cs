using System.Text.Json;
using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class DownloadTransportTests
{
    [Fact]
    public async Task Worker_RoutesTelegramItem_ToItsTransport_AndPublishes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "TransportTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var queue = new JsonDownloadQueue(Path.Combine(dir, "queue.json"));
            await queue.EnqueueAsync("telegram:1:2");
            await queue.EnqueueAsync("provider:B000000009");
            var file = Path.Combine(dir, "book.mp3");
            await File.WriteAllBytesAsync(file, [9, 9]);
            var transport = new FakeTransport(file);
            var handler = new RecordingHandler();
            var worker = new DownloadQueueWorker(
                queue, new AudioFileDownloader(new HttpClient()), new NoSource(), handler,
                directFetcher: null, quality: null, transports: [transport]);

            Assert.True(await worker.ProcessNextAsync(preferredAudiobookId: "telegram:1:2"));

            var items = await queue.GetItemsAsync();
            Assert.Equal(DownloadStatus.Completed, items.Single(i => i.AudiobookId == "telegram:1:2").Status);
            Assert.Equal(DownloadStatus.Queued, items.Single(i => i.AudiobookId == "provider:B000000009").Status);
            Assert.Equal("telegram:1:2", handler.PublishedId);
            Assert.Equal("telegram:1:2", transport.Fetched);
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }

    [Fact]
    public void QueueItem_Source_FollowsId()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(AudiobookSource.Telegram, new DownloadQueueItem("telegram:1:2", DownloadStatus.Queued, now, now).Source);
        Assert.Equal(AudiobookSource.Audible, new DownloadQueueItem("provider:X", DownloadStatus.Queued, now, now).Source);
        Assert.Equal(AudiobookSource.Torrent, new DownloadQueueItem("torrent:abc", DownloadStatus.Queued, now, now).Source);
    }

    [Fact]
    public void SourcePrefixes_AreAppliedToBookFoldersInsteadOfParentFolders()
    {
        Assert.Equal(string.Empty, DownloadFolders.SourcePrefix(AudiobookSource.Audible));
        Assert.Equal(string.Empty, DownloadFolders.SourcePrefix(AudiobookSource.Local));
        Assert.Equal("tg_", DownloadFolders.SourcePrefix(AudiobookSource.Telegram));
        Assert.Equal("tr_", DownloadFolders.SourcePrefix(AudiobookSource.Torrent));
    }

    [Fact]
    public void Settings_LegacyJson_GetsDefaults()
    {
        var legacy = JsonSerializer.Deserialize<DownloadSettings>(
            """{"MaxParallelDownloads":3,"SaveCoverImage":false}""")!.Normalize();
        Assert.True(legacy.DeleteArchivesAfterImport);
        Assert.Equal(3, legacy.MaxParallelDownloads);
        Assert.Equal(5, (legacy with { MaxParallelDownloads = 9 }).Normalize().MaxParallelDownloads);
    }

    private sealed class FakeTransport(string file) : IDownloadTransport
    {
        public string? Fetched;
        public bool CanHandle(DownloadQueueItem item) => item.Source == AudiobookSource.Telegram;
        public Task<string> FetchAsync(DownloadQueueItem item, IProgress<DownloadQueueProgress> progress, CancellationToken cancellationToken = default)
        {
            Fetched = item.AudiobookId;
            progress.Report(new DownloadQueueProgress(item.AudiobookId, 0, null, 50, DownloadStages.Extracting));
            return Task.FromResult(file);
        }
    }

    private sealed class RecordingHandler : IAudioDownloadCompletionHandler
    {
        public string? PublishedId;
        public Task PublishAsync(DownloadQueueItem item, string stagingFilePath, CancellationToken cancellationToken = default)
        {
            PublishedId = item.AudiobookId;
            return Task.CompletedTask;
        }
    }

    private sealed class NoSource : IAuthorizedAudioDownloadSource
    {
        public Task<AuthorizedAudioDownload> ResolveAsync(string audiobookId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("not used");
    }
}
