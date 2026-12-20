using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class LibrarySyncServiceTests
{
    [Fact]
    public async Task Sync_ReplacesProviderEntriesAndPreservesManualEntries()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        await repository.ReplaceAllAsync([
            new Audiobook("provider:old", "Old title", "Author", "", "", "Library"),
            new Audiobook("manual:1", "My book", "Me", "", "", "Manually added"),
            new Audiobook("demo:1", "Demo", "Demo author", "", "", "Demo")
        ]);
        var service = new LibrarySyncService(
            new FakeProvider([new RemoteAudiobook("aud-1", "  New title ", " Author ", " Narrator ", "8h")]),
            repository);

        var count = await service.SyncAsync();
        var saved = await repository.GetBooksAsync();

        Assert.Equal(1, count);
        Assert.Contains(saved, x => x.Id == "manual:1");
        Assert.Contains(saved, x => x.Id == "provider:aud-1" && x.Title == "New title");
        Assert.DoesNotContain(saved, x => x.Id == "provider:old");
        Assert.DoesNotContain(saved, x => x.Id == "demo:1");
    }

    [Fact]
    public async Task Sync_PutsNewOrUpdatedAudibleBooksBeforeUnchangedBooks()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        await repository.ReplaceAllAsync([
            new Audiobook("provider:existing", "Existing title", "Author", "", "8h", "Library")
            {
                LastSyncedOrUpdatedUtcTicks = 1
            }
        ]);
        var service = new LibrarySyncService(new FakeProvider([
            new RemoteAudiobook("existing", "Existing title", "Author", "", "8h"),
            new RemoteAudiobook("new", "New title", "Author", "", "8h")
        ]), repository);

        await service.SyncAsync();

        var saved = (await repository.GetBooksAsync())
            .Where(book => AudiobookIds.IsAudible(book.Id))
            .OrderByDescending(book => book.LastSyncedOrUpdatedUtcTicks)
            .ToArray();
        Assert.Equal("provider:new", saved[0].Id);
        Assert.Equal("provider:existing", saved[1].Id);
        Assert.True(saved[0].LastSyncedOrUpdatedUtcTicks > saved[1].LastSyncedOrUpdatedUtcTicks);
    }

    [Fact]
    public async Task Sync_PreservesLocallyEditedMetadataForExistingProviderBooks()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        await repository.ReplaceAllAsync([
            new Audiobook("provider:aud-1", "My corrected title", "My corrected author", "My narrator", "9h", "Library")
            {
                Chapters = [new AudiobookChapter("Cached chapter", 0)],
                FileSizeBytes = 18_000_000
            }
        ]);
        var service = new LibrarySyncService(
            new FakeProvider([new RemoteAudiobook("aud-1", "Remote title", "Remote author", "Remote narrator", "8h")]),
            repository);

        var count = await service.SyncAsync();
        var saved = Assert.Single(await repository.GetBooksAsync());

        Assert.Equal(1, count);
        Assert.Equal("provider:aud-1", saved.Id);
        Assert.Equal("My corrected title", saved.Title);
        Assert.Equal("My corrected author", saved.Author);
        Assert.Equal("My narrator", saved.Narrator);
        Assert.Equal("9h", saved.Length);
        Assert.Single(saved.Chapters);
        Assert.Equal(18_000_000, saved.FileSizeBytes);
        Assert.Empty(saved.CoverImageUrl);
    }

    [Fact]
    public async Task Sync_ReplacesOldNullTitleAndMissingMetadataWhilePreservingCachedCoverAndAvailability()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        await repository.ReplaceAllAsync([
            new Audiobook("provider:aud-1", "[null]", "Unknown author", "", "", "Library")
            {
                CoverImagePath = "/app/covers/aud-1.jpg",
                CoverImageUrl = "https://m.media-amazon.com/images/I/old.jpg",
                IsWidevineOfflineAvailable = true
            }
        ]);
        var service = new LibrarySyncService(
            new FakeProvider([
                new RemoteAudiobook("aud-1", "Recovered audiobook title", "Actual author", "Actual narrator", "7h 12m")
                {
                    Description = "Provider summary",
                    CoverImageUrl = "https://m.media-amazon.com/images/I/new.jpg",
                    IsPlayableOnAudible = true,
                    IsDownloadedOnAudible = false
                }
            ]),
            repository);

        await service.SyncAsync();

        var saved = Assert.Single(await repository.GetBooksAsync());
        Assert.Equal("Recovered audiobook title", saved.Title);
        Assert.Equal("Actual author", saved.Author);
        Assert.Equal("Actual narrator", saved.Narrator);
        Assert.Equal("7h 12m", saved.Length);
        Assert.Equal("Provider summary", saved.Description);
        Assert.Equal("/app/covers/aud-1.jpg", saved.CoverImagePath);
        Assert.Equal("https://m.media-amazon.com/images/I/new.jpg", saved.CoverImageUrl);
        Assert.True(saved.IsPlayableOnAudible);
        Assert.False(saved.IsDownloadedOnAudible);
        Assert.True(saved.IsWidevineOfflineAvailable);
    }

    [Fact]
    public async Task Sync_TrimsProviderIdAndNormalizesOptionalMetadata()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        var service = new LibrarySyncService(
            new FakeProvider([new RemoteAudiobook("  id-1  ", "  Title  ", "  Author  ", "   ", "  ")]),
            repository);

        var count = await service.SyncAsync();
        var saved = Assert.Single(await repository.GetBooksAsync());

        Assert.Equal(1, count);
        Assert.Equal("provider:id-1", saved.Id);
        Assert.Equal("Title", saved.Title);
        Assert.Equal("Author", saved.Author);
        Assert.Empty(saved.Narrator);
        Assert.Empty(saved.Length);
    }

    [Theory]
    [InlineData("", "Title", "Author")]
    [InlineData("id", "   ", "Author")]
    [InlineData("id", "Title", "\t ")]
    public async Task Sync_RejectsWhitespaceRequiredMetadataAtomically(string id, string title, string author)
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        await repository.ReplaceAllAsync([new Audiobook("manual:1", "Keep", "Author", "", "", "Manually added")]);
        var service = new LibrarySyncService(
            new FakeProvider([new RemoteAudiobook(id, title, author, "", "")]),
            repository);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.SyncAsync());
        var saved = Assert.Single(await repository.GetBooksAsync());
        Assert.Equal("manual:1", saved.Id);
    }

    [Fact]
    public async Task Sync_RejectsDuplicateIdsAfterTrimmingWithoutReplacingLocalCatalogue()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        await repository.ReplaceAllAsync([new Audiobook("manual:1", "Keep", "Author", "", "", "Manually added")]);
        var service = new LibrarySyncService(new FakeProvider([
            new RemoteAudiobook("same", "One", "Author", "", ""),
            new RemoteAudiobook(" same ", "Two", "Author", "", "")
        ]), repository);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.SyncAsync());
        Assert.Contains((await repository.GetBooksAsync()), x => x.Id == "manual:1");
    }

    [Fact]
    public async Task Sync_RejectsMissingRequiredMetadata()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        var service = new LibrarySyncService(new FakeProvider([new RemoteAudiobook("", "Title", "Author", "", "")]), repository);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.SyncAsync());
        Assert.Empty(await repository.GetBooksAsync());
    }

    [Fact]
    public async Task Sync_RejectsOversizedCatalogueWithoutReplacingLocalCatalogue()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        await repository.ReplaceAllAsync([new Audiobook("manual:1", "Keep", "Author", "", "", "Manually added")]);
        var oversized = Enumerable.Range(0, 5001)
            .Select(i => new RemoteAudiobook($"id-{i}", $"Title {i}", "Author", "", ""))
            .ToArray();
        var service = new LibrarySyncService(new FakeProvider(oversized), repository);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.SyncAsync());
        Assert.Contains((await repository.GetBooksAsync()), x => x.Id == "manual:1");
    }

    [Fact]
    public async Task Sync_PropagatesProviderFailureWithoutReplacingLocalCatalogue()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        await repository.ReplaceAllAsync([new Audiobook("manual:1", "Keep", "Author", "", "", "Manually added")]);
        var service = new LibrarySyncService(new ThrowingProvider(), repository);

        await Assert.ThrowsAsync<HttpRequestException>(() => service.SyncAsync());
        Assert.Contains((await repository.GetBooksAsync()), x => x.Id == "manual:1");
    }

    [Fact]
    public async Task Sync_HonorsCancellationBeforeWriting()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        await repository.ReplaceAllAsync([new Audiobook("manual:1", "Keep", "Author", "", "", "Manually added")]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var service = new LibrarySyncService(new FakeProvider([
            new RemoteAudiobook("new", "New", "Author", "", "")
        ]), repository);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SyncAsync(cancellation.Token));
        Assert.Contains((await repository.GetBooksAsync()), x => x.Id == "manual:1");
    }


    [Fact]
    public async Task Sync_CancellationAfterProviderReturnsDoesNotReplaceCatalogue()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        await repository.ReplaceAllAsync([new Audiobook("manual:1", "Keep", "Author", "", "", "Manually added")]);
        using var cancellation = new CancellationTokenSource();
        var service = new LibrarySyncService(
            new CancellingProvider(cancellation, [new RemoteAudiobook("new", "New", "Author", "", "")]),
            repository);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SyncAsync(cancellation.Token));

        var saved = Assert.Single(await repository.GetBooksAsync());
        Assert.Equal("manual:1", saved.Id);
    }

    [Fact]
    public async Task Sync_CancellationDuringRepositoryReadDoesNotReplaceCatalogue()
    {
        using var directory = new TemporaryDirectory();
        var inner = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        await inner.ReplaceAllAsync([new Audiobook("manual:1", "Keep", "Author", "", "", "Manually added")]);
        using var cancellation = new CancellationTokenSource();
        var repository = new CancellingReadRepository(inner, cancellation);
        var service = new LibrarySyncService(
            new FakeProvider([new RemoteAudiobook("new", "New", "Author", "", "")]),
            repository);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SyncAsync(cancellation.Token));

        var saved = Assert.Single(await inner.GetBooksAsync());
        Assert.Equal("manual:1", saved.Id);
        Assert.Equal(0, repository.ReplaceCalls);
    }

    private sealed class CancellingProvider(
        CancellationTokenSource cancellation,
        IReadOnlyList<RemoteAudiobook> books) : ILibraryCatalogProvider
    {
        public Task<IReadOnlyList<RemoteAudiobook>> GetLibraryAsync(CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            return Task.FromResult(books);
        }
    }

    private sealed class CancellingReadRepository(
        ILibraryRepository inner,
        CancellationTokenSource cancellation) : ILibraryRepository
    {
        public int ReplaceCalls { get; private set; }

        public async Task<IReadOnlyList<Audiobook>> GetBooksAsync(CancellationToken cancellationToken = default)
        {
            var books = await inner.GetBooksAsync(cancellationToken);
            cancellation.Cancel();
            return books;
        }

        public Task EnsureInitializedAsync(IEnumerable<Audiobook> initialBooks, CancellationToken cancellationToken = default)
            => inner.EnsureInitializedAsync(initialBooks, cancellationToken);

        public Task ReplaceAllAsync(IEnumerable<Audiobook> books, CancellationToken cancellationToken = default)
        {
            ReplaceCalls++;
            return inner.ReplaceAllAsync(books, cancellationToken);
        }

        public Task UpsertAsync(Audiobook book, CancellationToken cancellationToken = default)
            => inner.UpsertAsync(book, cancellationToken);

        public Task<bool> RemoveAsync(string audiobookId, CancellationToken cancellationToken = default)
            => inner.RemoveAsync(audiobookId, cancellationToken);
    }

    [Fact]
    public async Task Sync_UpdatesProviderCoverUrlAndPreservesImportedLocalCover()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        await repository.ReplaceAllAsync([
            new Audiobook("provider:aud-1", "Local title", "Local author", "", "", "Library")
            {
                CoverImagePath = "/app/covers/local.jpg",
                CoverImageUrl = "https://m.media-amazon.com/images/I/old.jpg"
            }
        ]);
        var service = new LibrarySyncService(
            new FakeProvider([
                new RemoteAudiobook("aud-1", "Remote title", "Remote author", "", "")
                {
                    CoverImageUrl = "https://m.media-amazon.com/images/I/new.jpg"
                },
                new RemoteAudiobook("aud-2", "Second title", "Author", "", "")
                {
                    CoverImageUrl = "https://example.com/not-audible-cover.jpg"
                }
            ]),
            repository);

        await service.SyncAsync();

        var saved = await repository.GetBooksAsync();
        var existing = Assert.Single(saved, book => book.Id == "provider:aud-1");
        Assert.Equal("/app/covers/local.jpg", existing.CoverImagePath);
        Assert.Equal("https://m.media-amazon.com/images/I/new.jpg", existing.CoverImageUrl);
        var newBook = Assert.Single(saved, book => book.Id == "provider:aud-2");
        Assert.Empty(newBook.CoverImageUrl);
    }

    [Fact]
    public async Task Sync_PreservesAudibleSearchAddsAndDownloadedPodcastEpisodes()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        await repository.ReplaceAllAsync([
            new Audiobook("provider:search-only", "Search result", "Author", "", "5h", "Added from Audible search"),
            new Audiobook("provider:episode-1", "Podcast episode", "Host", "", "20m", "Podcast episode")
            {
                ContentKind = "Episode",
                ParentAsin = "podcast-parent",
                ProtectedAudioFileName = "episode-1.aax"
            }
        ]);
        var service = new LibrarySyncService(
            new FakeProvider([new RemoteAudiobook("purchased-1", "Purchased title", "Author", "", "7h")]),
            repository);

        await service.SyncAsync();

        var saved = await repository.GetBooksAsync();
        Assert.Contains(saved, book => book.Id == "provider:search-only" && book.Status == "Added from Audible search");
        Assert.Contains(saved, book => book.Id == "provider:episode-1"
            && book.ContentKind == "Episode"
            && book.ParentAsin == "podcast-parent"
            && book.ProtectedAudioFileName == "episode-1.aax");
        Assert.Contains(saved, book => book.Id == "provider:purchased-1");
    }

    private sealed class FakeProvider(IReadOnlyList<RemoteAudiobook> books) : ILibraryCatalogProvider
    {
        public Task<IReadOnlyList<RemoteAudiobook>> GetLibraryAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(books);
        }
    }

    private sealed class ThrowingProvider : ILibraryCatalogProvider
    {
        public Task<IReadOnlyList<RemoteAudiobook>> GetLibraryAsync(CancellationToken cancellationToken = default)
            => throw new HttpRequestException("Simulated provider transport failure.");
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "LibationMobileSyncTests", Guid.NewGuid().ToString("N"));
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
