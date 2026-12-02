using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class QueueRuleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 8, 0, 0, TimeSpan.Zero);

    private static DownloadQueueItem Item(string id, DownloadStatus status, int minute)
        => new(id, status, T0.AddMinutes(minute), T0.AddMinutes(minute));

    [Fact]
    public void PickNext_NeverChoosesAPausedBook()
    {
        var items = new[] { Item("paused-old", DownloadStatus.Paused, 0), Item("queued-new", DownloadStatus.Queued, 5) };
        Assert.Equal("queued-new", DownloadQueueWorker.PickNext(items)!.AudiobookId);
    }

    [Fact]
    public void PickNext_ReturnsNothingWhenOnlyPausedFailedOrFinishedBooksRemain()
    {
        var items = new[]
        {
            Item("a", DownloadStatus.Paused, 0), Item("b", DownloadStatus.Failed, 1),
            Item("c", DownloadStatus.Completed, 2), Item("d", DownloadStatus.Downloading, 3)
        };
        Assert.Null(DownloadQueueWorker.PickNext(items));
    }

    [Fact]
    public void PickNext_StartsTheBookTheUserChose()
    {
        var items = new[]
        {
            Item("paused", DownloadStatus.Paused, 0), Item("first", DownloadStatus.Queued, 1), Item("chosen", DownloadStatus.Queued, 2)
        };
        Assert.Equal("chosen", DownloadQueueWorker.PickNext(items, "chosen")!.AudiobookId);
        Assert.Equal("first", DownloadQueueWorker.PickNext(items)!.AudiobookId);
    }

    [Fact]
    public void PickNext_IgnoresAChosenBookThatIsPaused()
    {
        var items = new[] { Item("paused", DownloadStatus.Paused, 0), Item("queued", DownloadStatus.Queued, 1) };
        Assert.Equal("queued", DownloadQueueWorker.PickNext(items, "paused")!.AudiobookId);
    }

    [Fact]
    public async Task Worker_LeavesPausedBooksPausedAndDoesNothing()
    {
        using var directory = new TemporaryDirectory();
        var queue = new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json"));
        await queue.EnqueueAsync("paused-book");
        await queue.UpdateStatusAsync("paused-book", DownloadStatus.Downloading);
        await queue.UpdateStatusAsync("paused-book", DownloadStatus.Paused);
        var worker = new DownloadQueueWorker(queue, new AudioFileDownloader(new HttpClient()), new NoSource());

        Assert.False(await worker.ProcessNextAsync());

        Assert.Equal(DownloadStatus.Paused, Assert.Single(await queue.GetItemsAsync()).Status);
    }

    [Fact]
    public void PausedBookWaitsInTheQueueListAndRunningBookDoesNot()
    {
        Assert.True(Item("p", DownloadStatus.Paused, 0).ShowInQueueList);
        Assert.True(Item("q", DownloadStatus.Queued, 0).ShowInQueueList);
        Assert.False(Item("d", DownloadStatus.Downloading, 0).ShowInQueueList);
    }

    [Fact]
    public async Task ImportedCopyCanBeFoundAgainAfterAnInterruptedFinish()
    {
        using var directory = new TemporaryDirectory();
        var service = new LocalAudioImportService(Path.Combine(directory.Path, "audio"));
        Assert.Null(service.FindExistingImport("provider:B01"));

        await using var source = new MemoryStream(new byte[] { 1, 2, 3, 4 });
        var path = await service.ImportAsync("provider:B01", "Book.m4b", source);

        Assert.Equal(path, service.FindExistingImport("provider:B01"));
        Assert.Null(service.FindExistingImport("provider:B02"));
    }

    private sealed class NoSource : IAuthorizedAudioDownloadSource
    {
        public Task<AuthorizedAudioDownload> ResolveAsync(string audiobookId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Must not be called.");
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vorath-queue-" + Guid.NewGuid().ToString("N"));
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }
}
