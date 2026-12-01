using Libation.Mobile.Core;
using Libation.Mobile.Rust;
using Libation.Mobile.UI.ViewModels;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class ProviderDownloadRunnerTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "provider-dl-" + Guid.NewGuid().ToString("N"));
    private readonly JsonDownloadQueue _queue;
    private readonly JsonLibraryRepository _repository;
    private readonly AudiobookFileImportService _importer;

    public ProviderDownloadRunnerTests()
    {
        Directory.CreateDirectory(_folder);
        _queue = new JsonDownloadQueue(Path.Combine(_folder, "queue.json"));
        _repository = new JsonLibraryRepository(Path.Combine(_folder, "library.json"));
        _importer = new AudiobookFileImportService(
            new LocalAudioImportService(Path.Combine(_folder, "audiobooks")), Path.Combine(_folder, "covers"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    private static Audiobook ProviderBook(string asin = "B0ABCDEF12") =>
        new("provider:" + asin, "A Title", "An Author", "A Narrator", "1h", "Library");

    private string MakeWav(string name)
    {
        // One second of silence: 8 kHz, 8-bit, mono.
        var path = Path.Combine(_folder, name);
        using var writer = new BinaryWriter(File.Create(path));
        const int samples = 8000;
        writer.Write("RIFF"u8.ToArray()); writer.Write(36 + samples); writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray()); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
        writer.Write(8000); writer.Write(8000); writer.Write((short)1); writer.Write((short)8);
        writer.Write("data"u8.ToArray()); writer.Write(samples);
        writer.Write(Enumerable.Repeat((byte)128, samples).ToArray());
        return path;
    }

    private async Task<ProviderDownloadRunner> Seed(FakeDownloader downloader, params Audiobook[] books)
    {
        await _repository.ReplaceAllAsync(books);
        foreach (var book in books) await _queue.EnqueueAsync(book.Id);
        return new ProviderDownloadRunner(_queue, _repository, downloader, _importer);
    }

    [Fact]
    public async Task ProcessNext_ImportsFileIntoLibraryAndMarksCompleted()
    {
        var downloader = new FakeDownloader(MakeWav("work.wav"));
        var runner = await Seed(downloader, ProviderBook());
        var reports = new List<ProviderDownloadReport>();

        Assert.True(await runner.ProcessNextAsync(new Collect(reports)));

        var book = Assert.Single(await _repository.GetBooksAsync());
        Assert.Equal("provider:B0ABCDEF12", book.Id);
        Assert.True(book.HasLocalAudio);
        Assert.True(File.Exists(book.AudioFilePath));
        Assert.True(book.FileSizeBytes > 0);
        Assert.Equal("A Title", book.Title);
        Assert.False(File.Exists(Path.Combine(_folder, "work.wav")));
        Assert.Equal(DownloadStatus.Completed, Assert.Single(await _queue.GetItemsAsync()).Status);
        Assert.Equal("Downloaded", book.DownloadActionLabel);
        Assert.False(book.CanQueueDownload);
        Assert.Contains(reports, r => r.AudiobookId == book.Id && r.Title == "A Title");
    }

    [Fact]
    public async Task ProcessNext_NothingQueuedReturnsFalse()
    {
        var runner = new ProviderDownloadRunner(_queue, _repository, new FakeDownloader(""), _importer);
        Assert.False(await runner.ProcessNextAsync());
    }

    [Fact]
    public async Task ProcessNext_IgnoresNonProviderItems()
    {
        await _queue.EnqueueAsync("local-book");
        var runner = new ProviderDownloadRunner(_queue, _repository, new FakeDownloader(""), _importer);
        Assert.False(await runner.ProcessNextAsync());
        Assert.Equal(DownloadStatus.Queued, Assert.Single(await _queue.GetItemsAsync()).Status);
    }

    [Fact]
    public async Task ProcessNext_ProviderMessageIsStoredButRawExceptionTextIsNot()
    {
        var runner = await Seed(new FakeDownloader("") { Error = new ProviderDownloadException("Audible is limiting requests.") }, ProviderBook());
        Assert.True(await runner.ProcessNextAsync());
        var item = Assert.Single(await _queue.GetItemsAsync());
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal("Audible is limiting requests.", item.ErrorMessage);

        await _queue.EnqueueAsync(item.AudiobookId); // retry
        var leaky = new ProviderDownloadRunner(_queue, _repository,
            new FakeDownloader("") { Error = new HttpRequestException("https://x/?token=SECRET") }, _importer);
        Assert.True(await leaky.ProcessNextAsync());
        var failed = Assert.Single(await _queue.GetItemsAsync());
        Assert.DoesNotContain("SECRET", failed.ErrorMessage);
        Assert.False((await _repository.GetBooksAsync()).Single().HasLocalAudio);
    }

    [Fact]
    public async Task ProcessNext_CancellationReturnsItemToQueued()
    {
        var runner = await Seed(new FakeDownloader("") { Error = new OperationCanceledException() }, ProviderBook());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.ProcessNextAsync(cancellationToken: cts.Token));
        Assert.Equal(DownloadStatus.Queued, Assert.Single(await _queue.GetItemsAsync()).Status);
    }

    [Fact]
    public async Task ProcessNext_TitleMissingFromLibraryFails()
    {
        await _repository.ReplaceAllAsync([]);
        await _queue.EnqueueAsync("provider:GONE12345");
        var runner = new ProviderDownloadRunner(_queue, _repository, new FakeDownloader(""), _importer);
        Assert.True(await runner.ProcessNextAsync());
        Assert.Equal(DownloadStatus.Failed, Assert.Single(await _queue.GetItemsAsync()).Status);
    }

    [Fact]
    public async Task Recover_RequeuesInterruptedProviderItems()
    {
        await _queue.EnqueueAsync("provider:ABC12345");
        await _queue.UpdateStatusAsync("provider:ABC12345", DownloadStatus.Downloading);
        var runner = new ProviderDownloadRunner(_queue, _repository, new FakeDownloader(""), _importer);
        Assert.Equal(1, await runner.RecoverInterruptedAsync());
        Assert.Equal(DownloadStatus.Queued, Assert.Single(await _queue.GetItemsAsync()).Status);
    }

    // ---- view model ----

    [Fact]
    public async Task ViewModel_DownloadRunsQueueAndShowsBookAsDownloaded()
    {
        var downloader = new FakeDownloader(MakeWav("vm.wav"));
        await _repository.ReplaceAllAsync([ProviderBook()]);
        var runner = new ProviderDownloadRunner(_queue, _repository, downloader, _importer);
        var vm = new MainViewModel(_repository, _queue, null, null, null, null, null, _importer, runner);
        await vm.InitializeAsync();

        await vm.EnqueueAsync("provider:B0ABCDEF12");
        await WaitFor(async () => (await _queue.GetItemsAsync()).Any(i => i.Status == DownloadStatus.Completed));
        await WaitFor(() => Task.FromResult(!vm.IsDownloadingFromAudible && vm.AudibleBooks.Any(b => b.HasLocalAudio)));

        Assert.Contains("Downloaded", vm.DownloadStatusMessage);
        Assert.Single(vm.AudibleBooks, b => b.HasLocalAudio);
    }

    [Fact]
    public async Task ViewModel_RefusesBookThatIsAlreadyDownloaded()
    {
        var downloader = new FakeDownloader(MakeWav("vm2.wav"));
        await _repository.ReplaceAllAsync([ProviderBook() with { AudioFilePath = "/x/y.m4b" }]);
        var runner = new ProviderDownloadRunner(_queue, _repository, downloader, _importer);
        var vm = new MainViewModel(_repository, _queue, null, null, null, null, null, _importer, runner);
        await vm.InitializeAsync();

        await vm.EnqueueAsync("provider:B0ABCDEF12");

        Assert.Empty(await _queue.GetItemsAsync());
        Assert.Contains("already downloaded", vm.DownloadStatusMessage);
    }

    private static async Task WaitFor(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await condition()) return;
            await Task.Delay(25);
        }
        Assert.Fail("Condition was not met in time.");
    }

    // ---- adapter ----

    [Theory]
    [InlineData("12h 30m", 45000d)]
    [InlineData("45m", 2700d)]
    [InlineData("3h", 10800d)]
    [InlineData("", null)]
    [InlineData("soon", null)]
    public void ParseRuntimeSeconds_ReadsLibraryRuntime(string text, double? expected)
    {
        Assert.Equal(expected, ProviderAudiobookDownloader.ParseRuntimeSeconds(text));
    }

    [Fact]
    public void Describe_WeightsStagesIntoOnePercentage()
    {
        var start = ProviderAudiobookDownloader.Describe(new AudiobookDownloadProgress(DownloadStage.Downloading, 0));
        var end = ProviderAudiobookDownloader.Describe(new AudiobookDownloadProgress(DownloadStage.Downloading, 100));
        var unlock = ProviderAudiobookDownloader.Describe(new AudiobookDownloadProgress(DownloadStage.Decrypting, 50));
        Assert.Equal(2, start.Percentage);
        Assert.Equal(80, end.Percentage);
        Assert.Equal(88, unlock.Percentage);
    }

    [Fact]
    public void ToMetadata_StripsProviderPrefix()
    {
        var metadata = ProviderAudiobookDownloader.ToMetadata(ProviderBook());
        Assert.Equal("B0ABCDEF12", metadata.Asin);
        Assert.Equal(3600d, metadata.DurationSeconds);
    }

    private sealed class Collect(List<ProviderDownloadReport> list) : IProgress<ProviderDownloadReport>
    {
        public void Report(ProviderDownloadReport value) { lock (list) list.Add(value); }
    }

    private sealed class FakeDownloader(string sourcePath) : IProviderAudiobookDownloader
    {
        public Exception? Error { get; init; }

        public Task<ProviderDownloadResult> DownloadAsync(
            Audiobook book, IProgress<ProviderDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            if (Error is not null) throw Error;
            progress?.Report(new ProviderDownloadProgress("Downloading", 50));
            return Task.FromResult(new ProviderDownloadResult(sourcePath, new FileInfo(sourcePath).Length));
        }
    }
}
