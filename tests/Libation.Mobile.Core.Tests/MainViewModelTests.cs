using Libation.Mobile.Core;
using Libation.Mobile.UI.ViewModels;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class MainViewModelTests
{
    [Fact]
    public void ProbeWidevine_UsesPlatformDiagnosticAndRaisesNotification()
    {
        using var directory = new TemporaryDirectory();
        var vm = new MainViewModel(
            new JsonLibraryRepository(Path.Combine(directory.Path, "library.json")),
            new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json")),
            widevineDiagnosticFactory: () => "Widevine supported. Security level: L3.");

        var notifications = 0;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.WidevineDiagnostic)) notifications++;
        };

        Assert.True(vm.CanProbeWidevine);
        Assert.Equal("Widevine check is available only in the Android app.", vm.WidevineDiagnostic);

        vm.ProbeWidevine();

        Assert.Equal("Widevine supported. Security level: L3.", vm.WidevineDiagnostic);
        Assert.Equal(1, notifications);
    }

    [Fact]
    public void ProbeWidevine_WhenPlatformProbeThrows_ShowsSafeDiagnostic()
    {
        using var directory = new TemporaryDirectory();
        var vm = new MainViewModel(
            new JsonLibraryRepository(Path.Combine(directory.Path, "library.json")),
            new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json")),
            widevineDiagnosticFactory: () => throw new InvalidOperationException("private device detail"));

        vm.ProbeWidevine();

        Assert.Equal("Widevine check failed (InvalidOperationException).", vm.WidevineDiagnostic);
        Assert.DoesNotContain("private device detail", vm.WidevineDiagnostic);
    }

    [Fact]
    public void ProbeWidevine_WithoutAndroidFactory_RemainsUnavailable()
    {
        using var directory = new TemporaryDirectory();
        var vm = CreateViewModel(directory.Path);

        Assert.False(vm.CanProbeWidevine);
        vm.ProbeWidevine();

        Assert.Equal("Widevine check is available only in the Android app.", vm.WidevineDiagnostic);
    }

    [Fact]
    public async Task SyncLibraryAsync_WithoutProvider_ReportsNotConnected()
    {
        using var directory = new TemporaryDirectory();
        var vm = CreateViewModel(directory.Path);
        await vm.InitializeAsync();
        await vm.SyncLibraryAsync();
        Assert.Contains("Provider not connected", vm.SyncStatus);
        Assert.False(vm.CanSync);
        Assert.False(vm.IsSyncing);
    }

    [Fact]
    public async Task SyncLibraryAsync_WithProvider_UpdatesCatalogueAndTimestamp()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        var provider = new FakeCatalogProvider([new RemoteAudiobook("remote-1", "Remote title", "Remote author", "Narrator", "5h")]);
        var vm = new MainViewModel(repository, new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json")), new LibrarySyncService(provider, repository));
        await vm.InitializeAsync();
        await vm.SyncLibraryAsync();
        Assert.Contains(vm.Books, x => x.Id == "provider:remote-1");
        Assert.NotNull(vm.LastSuccessfulSync);
        Assert.Contains("1 audiobook metadata entry updated", vm.SyncStatus);
        Assert.False(vm.IsSyncing);
    }

    [Fact]
    public async Task SyncLibraryAsync_EmptyRemoteLibraryRemainsEmptyInsteadOfReseedingDemoBooks()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        var vm = new MainViewModel(
            repository,
            new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json")),
            new LibrarySyncService(new FakeCatalogProvider([]), repository));

        await vm.InitializeAsync();
        Assert.Empty(vm.Books);

        await vm.SyncLibraryAsync();

        Assert.Empty(vm.Books);
        Assert.Empty(await repository.GetBooksAsync());
        Assert.Contains("0 audiobook metadata entries updated", vm.SyncStatus);
    }

    [Fact]
    public async Task EmptyCatalogue_RemainsEmptyAfterRestart()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        var first = new MainViewModel(
            repository,
            new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json")),
            new LibrarySyncService(new FakeCatalogProvider([]), repository));

        await first.InitializeAsync();
        await first.SyncLibraryAsync();
        Assert.Empty(first.Books);

        var reopened = new MainViewModel(
            repository,
            new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json")));
        await reopened.InitializeAsync();

        Assert.Empty(reopened.Books);
        Assert.Empty(await repository.GetBooksAsync());
    }

    [Fact]
    public async Task SyncLibraryAsync_WhenProviderFails_ReportsSafeFailure()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        var vm = new MainViewModel(repository, new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json")), new LibrarySyncService(new FakeCatalogProvider(error: new IOException("secret detail")), repository));
        await vm.InitializeAsync();
        var before = vm.Books.Select(x => x.Id).ToArray();
        await vm.SyncLibraryAsync();
        Assert.Equal(before, vm.Books.Select(x => x.Id).ToArray());
        Assert.Contains("Sync failed", vm.SyncStatus);
        Assert.DoesNotContain("secret detail", vm.SyncStatus);
        Assert.Null(vm.LastSuccessfulSync);
    }

    [Fact]
    public async Task SyncLibraryAsync_WhenCancelled_ReportsCancellationWithoutThrowing()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        using var cts = new CancellationTokenSource();
        var provider = new FakeCatalogProvider(error: new OperationCanceledException());
        var vm = new MainViewModel(repository, new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json")), new LibrarySyncService(provider, repository));
        await vm.InitializeAsync();
        cts.Cancel();

        await vm.SyncLibraryAsync(cts.Token);

        Assert.Contains("Sync cancelled", vm.SyncStatus);
        Assert.False(vm.IsSyncing);
        Assert.Null(vm.LastSuccessfulSync);
    }

    [Fact]
    public async Task SyncLibraryAsync_ConcurrentCallDoesNotStartSecondProviderRequest()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        var provider = new BlockingCatalogProvider();
        var vm = new MainViewModel(repository, new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json")), new LibrarySyncService(provider, repository));
        await vm.InitializeAsync();

        var first = vm.SyncLibraryAsync();
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = vm.SyncLibraryAsync();
        await second;
        Assert.True(vm.IsSyncing);
        Assert.Equal(1, provider.CallCount);

        provider.Complete([]);
        await first;

        Assert.Equal(1, provider.CallCount);
        Assert.False(vm.IsSyncing);
    }

    [Fact]
    public async Task AddBookAsync_ValidEntryPersistsAndClearsEditor()
    {
        using var directory = new TemporaryDirectory();
        var vm = CreateViewModel(directory.Path);
        await vm.InitializeAsync();
        vm.NewTitle = "New audiobook";
        vm.NewAuthor = "New author";
        vm.NewNarrator = "New narrator";
        vm.NewLength = "6h";

        await vm.AddBookAsync();

        var added = Assert.Single((await new JsonLibraryRepository(Path.Combine(directory.Path, "library.json")).GetBooksAsync())
            .Where(x => x.Title == "New audiobook"));
        Assert.Equal("New author", added.Author);
        Assert.Equal("New narrator", added.Narrator);
        Assert.Equal("6h", added.Length);
        Assert.Empty(vm.NewTitle);
        Assert.Empty(vm.NewAuthor);
        Assert.False(vm.HasError);
    }

    [Fact]
    public async Task AddBookAsync_RequiresTitleAndAuthor()
    {
        using var directory = new TemporaryDirectory();
        var vm = CreateViewModel(directory.Path);
        await vm.InitializeAsync();
        vm.NewTitle = "Title only";

        await vm.AddBookAsync();

        Assert.Contains("title and author", vm.ErrorMessage);
        Assert.Empty(vm.Books);
    }

    [Fact]
    public async Task Edit_UpdatesEntryAndPreservesItsId()
    {
        using var directory = new TemporaryDirectory();
        var vm = CreateViewModel(directory.Path);
        await vm.InitializeAsync();
        vm.NewTitle = "Original";
        vm.NewAuthor = "Author";
        await vm.AddBookAsync();
        var original = Assert.Single(vm.Books.Where(x => x.Title == "Original"));

        vm.BeginEdit(original.Id);
        Assert.True(vm.IsEditing);
        vm.NewTitle = "Revised";
        vm.NewAuthor = "Revised author";
        await vm.AddBookAsync();

        var saved = Assert.Single((await new JsonLibraryRepository(Path.Combine(directory.Path, "library.json")).GetBooksAsync())
            .Where(x => x.Title == "Revised"));
        Assert.Equal(original.Id, saved.Id);
        Assert.Equal("Revised author", saved.Author);
        Assert.False(vm.IsEditing);
    }

    [Fact]
    public async Task Delete_RemovesImportedEntry()
    {
        using var directory = new TemporaryDirectory();
        var vm = CreateViewModel(directory.Path);
        await vm.InitializeAsync();
        vm.NewTitle = "To delete";
        vm.NewAuthor = "Author";
        await vm.AddBookAsync();
        var manual = Assert.Single(vm.Books.Where(x => x.Title == "To delete"));
        await vm.RemoveBookAsync(manual.Id);

        Assert.DoesNotContain(vm.Books, x => x.Id == manual.Id);
    }

    [Fact]
    public async Task AddBookAsync_PersistsSeriesGenreAndDescriptionAndSearchFindsThem()
    {
        using var directory = new TemporaryDirectory();
        var vm = CreateViewModel(directory.Path);
        await vm.InitializeAsync();
        vm.NewTitle = "The Archive";
        vm.NewAuthor = "A. Writer";
        vm.NewSeries = "Forgotten Worlds";
        vm.NewGenre = "Science Fiction";
        vm.NewDescription = "A journey through distant galaxies.";

        await vm.AddBookAsync();

        var saved = Assert.Single((await new JsonLibraryRepository(Path.Combine(directory.Path, "library.json")).GetBooksAsync())
            .Where(book => book.Title == "The Archive"));
        Assert.Equal("Forgotten Worlds", saved.Series);
        Assert.Equal("Science Fiction", saved.Genre);
        Assert.Equal("A journey through distant galaxies.", saved.Description);

        vm.SearchText = "Forgotten Worlds";
        Assert.Contains(vm.Books, book => book.Id == saved.Id);
        vm.SearchText = "distant galaxies";
        Assert.Contains(vm.Books, book => book.Id == saved.Id);
    }

    [Fact]
    public async Task SyncLibraryAsync_MapsExtendedProviderMetadata()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        var remote = new RemoteAudiobook("remote-rich", "The Archive", "A. Writer", "Narrator", "9h")
        {
            Series = "Forgotten Worlds",
            Genre = "Science Fiction",
            Description = "A journey through distant galaxies."
        };
        var vm = new MainViewModel(
            repository,
            new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json")),
            new LibrarySyncService(new FakeCatalogProvider([remote]), repository));

        await vm.InitializeAsync();
        await vm.SyncLibraryAsync();

        var saved = Assert.Single((await repository.GetBooksAsync()).Where(book => book.Id == "provider:remote-rich"));
        Assert.Equal("Forgotten Worlds", saved.Series);
        Assert.Equal("Science Fiction", saved.Genre);
        Assert.Equal("A journey through distant galaxies.", saved.Description);
    }

    [Fact]
    public async Task Search_FiltersByTitleAuthorAndNarrator()
    {
        using var directory = new TemporaryDirectory();
        var vm = CreateViewModel(directory.Path);
        await vm.InitializeAsync();

        vm.NewTitle = "Project Hail Mary";
        vm.NewAuthor = "Andy Weir";
        vm.NewNarrator = "Ray Porter";
        await vm.AddBookAsync();
        vm.SearchText = "Ray Porter";
        Assert.Contains(vm.Books, x => x.Title == "Project Hail Mary");
        Assert.Single(vm.Books);
        vm.SearchText = "not found";
        Assert.Empty(vm.Books);
    }

    [Fact]
    public async Task Search_RaisesEmptyMessageChangedOnlyOncePerFilter()
    {
        using var directory = new TemporaryDirectory();
        var vm = CreateViewModel(directory.Path);
        await vm.InitializeAsync();
        vm.NewTitle = "A real book";
        vm.NewAuthor = "An author";
        await vm.AddBookAsync();
        var notifications = 0;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.EmptyMessage)) notifications++;
        };

        vm.SearchText = "no matching title";

        Assert.Equal(1, notifications);
        Assert.Contains("No matching audiobooks", vm.EmptyMessage);
    }

    [Fact]
    public async Task Search_NoMatchesShowsNoResultsInsteadOfEmptyCatalogue()
    {
        using var directory = new TemporaryDirectory();
        var vm = CreateViewModel(directory.Path);
        await vm.InitializeAsync();
        vm.NewTitle = "Project Hail Mary";
        vm.NewAuthor = "Andy Weir";
        await vm.AddBookAsync();

        vm.SearchText = "Atomic Habits";
        Assert.Empty(vm.Books);
        Assert.Equal("No matching audiobooks. Try another title, author or narrator.", vm.EmptyMessage);
        Assert.Equal("0 of 1 audiobooks", vm.CatalogueSummaryLabel);

        vm.SearchText = "Project Hail Mary";
        Assert.Single(vm.Books);
        Assert.Empty(vm.EmptyMessage);
        Assert.Equal("1 of 1 audiobooks", vm.CatalogueSummaryLabel);
    }

    [Fact]
    public async Task Enqueue_AudibleCatalogueEntryShowsOfficialHandoffAndDoesNotQueue()
    {
        using var directory = new TemporaryDirectory();
        var queue = new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json"));
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        var vm = new MainViewModel(repository, queue,
            new LibrarySyncService(new FakeCatalogProvider([
                new RemoteAudiobook("audible-asin", "Audible title", "Author", "Narrator", "5h")
            ]), repository));
        await vm.InitializeAsync();
        await vm.SyncLibraryAsync();

        var book = Assert.Single(vm.Books.Where(item => item.Id == "provider:audible-asin"));
        Assert.True(book.CanQueueDownload);
        Assert.Equal("Download", book.DownloadActionLabel);

        // No download engine is attached in this test, so nothing may be queued.
        await vm.EnqueueAsync(book.Id);

        Assert.Empty(await queue.GetItemsAsync());
        Assert.Contains("not available", vm.ErrorMessage);
    }

    [Fact]
    public async Task QueueSummary_ReflectsPersistedStatusCounts()
    {
        using var directory = new TemporaryDirectory();
        var queue = new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json"));
        var vm = new MainViewModel(
            new JsonLibraryRepository(Path.Combine(directory.Path, "library.json")), queue);
        await vm.InitializeAsync();

        Assert.Equal("0 queued · 0 downloading · 0 completed · 0 failed", vm.QueueSummaryLabel);

        await vm.EnqueueAsync("book-1");
        Assert.Equal("1 queued · 0 downloading · 0 completed · 0 failed", vm.QueueSummaryLabel);

        await queue.UpdateStatusAsync("book-1", DownloadStatus.Downloading);
        await queue.UpdateStatusAsync("book-1", DownloadStatus.Completed);
        await vm.ReloadAsync();

        Assert.Equal("0 queued · 0 downloading · 1 completed · 0 failed", vm.QueueSummaryLabel);
    }

    [Fact]
    public async Task BackupImport_RequiresConfirmationBeforeReplacingCatalogue()
    {
        using var directory = new TemporaryDirectory();
        var vm = CreateViewModel(directory.Path);
        await vm.InitializeAsync();
        vm.NewTitle = "Current only";
        vm.NewAuthor = "Current author";
        await vm.AddBookAsync();

        await using var backup = new MemoryStream();
        await LibraryBackupService.ExportAsync(backup,
            [new Audiobook("restored-id", "Restored book", "Restored author", "", "", "Manually added")]);
        backup.Position = 0;
        await vm.PrepareImportAsync(backup);

        Assert.True(vm.HasPendingImport);
        Assert.Contains("1 entries", vm.PendingImportLabel);
        Assert.Contains(vm.Books, x => x.Title == "Current only");

        await vm.ConfirmImportAsync();

        Assert.False(vm.HasPendingImport);
        Assert.Single(vm.Books);
        Assert.Equal("Restored book", vm.Books[0].Title);
    }

    [Fact]
    public async Task BackupImport_InvalidFileReportsSafeErrorWithoutExposingExceptionDetails()
    {
        using var directory = new TemporaryDirectory();
        var vm = CreateViewModel(directory.Path);
        await vm.InitializeAsync();
        await using var invalidBackup = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("private-path-token: /storage/emulated/0/secret.json"));

        await vm.PrepareImportAsync(invalidBackup);

        Assert.False(vm.HasPendingImport);
        Assert.Equal("Could not read this backup file. Check that it is a valid catalogue backup and try again.", vm.ErrorMessage);
        Assert.DoesNotContain("/storage/emulated/0/secret.json", vm.ErrorMessage);
        Assert.DoesNotContain("private-path-token", vm.ErrorMessage);
    }

    [Fact]
    public async Task BackupImport_CanBeCancelledWithoutChangingCatalogue()
    {
        using var directory = new TemporaryDirectory();
        var vm = CreateViewModel(directory.Path);
        await vm.InitializeAsync();
        var initialCount = vm.Books.Count;

        await using var backup = new MemoryStream();
        await LibraryBackupService.ExportAsync(backup,
            [new Audiobook("other", "Other book", "Author", "", "", "Manually added")]);
        backup.Position = 0;
        await vm.PrepareImportAsync(backup);
        vm.CancelImport();

        Assert.False(vm.HasPendingImport);
        Assert.Equal(initialCount, vm.Books.Count);
    }


    [Fact]
    public async Task CatalogueSort_TogglesAlphabeticalDirection()
    {
        using var directory = new TemporaryDirectory();
        var vm = CreateViewModel(directory.Path);
        await vm.InitializeAsync();
        vm.NewTitle = "Project Hail Mary";
        vm.NewAuthor = "Andy Weir";
        await vm.AddBookAsync();
        vm.NewTitle = "The Three-Body Problem";
        vm.NewAuthor = "Cixin Liu";
        await vm.AddBookAsync();
        Assert.Equal("Project Hail Mary", vm.Books[0].Title);
        vm.ToggleSort();
        Assert.Equal("The Three-Body Problem", vm.Books[0].Title);
        Assert.Equal("Sort: Z-A", vm.SortLabel);
    }

    [Fact]
    public async Task CatalogueFilter_CyclesAllManualAndDemo()
    {
        using var directory = new TemporaryDirectory();
        var vm = CreateViewModel(directory.Path);
        await vm.InitializeAsync();
        vm.NewTitle = "Manual entry";
        vm.NewAuthor = "Author";
        await vm.AddBookAsync();
        vm.CycleCatalogueFilter();
        Assert.Equal("Filter: Manual", vm.FilterLabel);
        Assert.Single(vm.Books);
        Assert.Equal("Manual entry", vm.Books[0].Title);
        vm.CycleCatalogueFilter();
        Assert.Equal("Filter: Demo", vm.FilterLabel);
        Assert.Empty(vm.Books);
        vm.CycleCatalogueFilter();
        Assert.Single(vm.Books);
    }

    [Fact]
    public async Task ImportAudioAsync_AttachesFileToSelectedBookAndPersistsPath()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        var importService = new LocalAudioImportService(Path.Combine(directory.Path, "audio"));
        var vm = new MainViewModel(repository, new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json")), audioImportService: importService);
        await vm.InitializeAsync();
        vm.NewTitle = "Project Hail Mary";
        vm.NewAuthor = "Andy Weir";
        await vm.AddBookAsync();
        var book = Assert.Single(vm.Books.Where(x => x.Title == "Project Hail Mary"));
        await using var audio = new MemoryStream([1, 2, 3, 4, 5]);

        await vm.ImportAudioAsync(book.Id, "sample.m4b", audio);

        var saved = Assert.Single((await repository.GetBooksAsync()).Where(x => x.Id == book.Id));
        Assert.NotNull(saved.AudioFilePath);
        Assert.True(File.Exists(saved.AudioFilePath));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, await File.ReadAllBytesAsync(saved.AudioFilePath));
        Assert.Contains("Audio attached", vm.AudioImportStatus);
    }

    [Fact]
    public async Task ImportAudioAsync_RejectsUnsupportedFileAndDoesNotAttachPath()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        var vm = new MainViewModel(repository, new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json")),
            audioImportService: new LocalAudioImportService(Path.Combine(directory.Path, "audio")));
        await vm.InitializeAsync();
        vm.NewTitle = "Test book";
        vm.NewAuthor = "Test author";
        await vm.AddBookAsync();
        var book = vm.Books[0];
        await using var audio = new MemoryStream([1, 2, 3]);

        await vm.ImportAudioAsync(book.Id, "protected.aax", audio);

        var saved = Assert.Single((await repository.GetBooksAsync()).Where(x => x.Id == book.Id));
        Assert.Null(saved.AudioFilePath);
        Assert.Contains("Could not import", vm.AudioImportStatus);
    }
    [Fact]
    public async Task PlaybackPosition_IsPersistedAndClampedToZero()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        var vm = new MainViewModel(repository, new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json")),
            audioImportService: new LocalAudioImportService(Path.Combine(directory.Path, "audio")));
        await vm.InitializeAsync();
        vm.NewTitle = "Project Hail Mary";
        vm.NewAuthor = "Andy Weir";
        await vm.AddBookAsync();
        var book = vm.Books.First(x => x.Title == "Project Hail Mary");
        await using var audio = new MemoryStream([1, 2, 3]);
        await vm.ImportAudioAsync(book.Id, "sample.m4b", audio);

        await vm.SavePlaybackPositionAsync(book.Id, 123456);
        Assert.Equal(123456, vm.GetResumePositionMilliseconds(book.Id));

        await vm.SavePlaybackPositionAsync(book.Id, -50);
        Assert.Equal(0, vm.GetResumePositionMilliseconds(book.Id));

        var saved = Assert.Single((await repository.GetBooksAsync()).Where(x => x.Id == book.Id));
        Assert.Equal(0, saved.PlaybackPositionMilliseconds);
    }

    [Fact]
    public async Task PlaybackPosition_IsIgnoredWhenBookHasNoImportedAudio()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        var vm = new MainViewModel(repository, new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json")));
        await vm.InitializeAsync();
        vm.NewTitle = "A book";
        vm.NewAuthor = "An author";
        await vm.AddBookAsync();
        var book = Assert.Single(vm.Books);

        await vm.SavePlaybackPositionAsync(book.Id, 9000);

        Assert.Equal(0, vm.GetResumePositionMilliseconds(book.Id));
    }

    private static MainViewModel CreateViewModel(string directory)
        => new(new JsonLibraryRepository(Path.Combine(directory, "library.json")),
            new JsonDownloadQueue(Path.Combine(directory, "queue.json")));

    private sealed class FakeCatalogProvider(IReadOnlyList<RemoteAudiobook>? books = null, Exception? error = null) : ILibraryCatalogProvider
    {
        public Task<IReadOnlyList<RemoteAudiobook>> GetLibraryAsync(CancellationToken cancellationToken = default)
            => error is null ? Task.FromResult(books ?? (IReadOnlyList<RemoteAudiobook>)[]) : Task.FromException<IReadOnlyList<RemoteAudiobook>>(error);
    }

    private sealed class BlockingCatalogProvider : ILibraryCatalogProvider
    {
        private readonly TaskCompletionSource<IReadOnlyList<RemoteAudiobook>> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<RemoteAudiobook>> GetLibraryAsync(CancellationToken cancellationToken = default)
        {
            CallCount++;
            Started.TrySetResult(true);
            return _completion.Task;
        }

        public void Complete(IReadOnlyList<RemoteAudiobook> books) => _completion.TrySetResult(books);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "LibationMobileViewModelTests", Guid.NewGuid().ToString("N"));
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
