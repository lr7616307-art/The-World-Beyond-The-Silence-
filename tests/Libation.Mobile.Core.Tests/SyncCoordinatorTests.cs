using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class SyncCoordinatorTests
{
    private sealed class Library : ILibraryRepository
    {
        public Dictionary<string, Audiobook> Books = [];
        public Task<IReadOnlyList<Audiobook>> GetBooksAsync(CancellationToken c = default) => Task.FromResult<IReadOnlyList<Audiobook>>(Books.Values.ToList());
        public Task EnsureInitializedAsync(IEnumerable<Audiobook> b, CancellationToken c = default) => Task.CompletedTask;
        public Task ReplaceAllAsync(IEnumerable<Audiobook> b, CancellationToken c = default) { Books = b.ToDictionary(x => x.Id); return Task.CompletedTask; }
        public Task UpsertAsync(Audiobook b, CancellationToken c = default) { Books[b.Id] = b; return Task.CompletedTask; }
        public Task<bool> RemoveAsync(string id, CancellationToken c = default) => Task.FromResult(Books.Remove(id));
    }

    private static Audiobook Local(string id, string title, string author = "", string length = "", long bytes = 0, int tracks = 0) => new(id, title, author, "", length, "Library")
    {
        AudioFilePath = $"/private/{id}.mp3", FileSizeBytes = bytes,
        Tracks = Enumerable.Range(0, tracks).Select(i => new AudioTrack($"/private/{id}-{i}.mp3", 1000, null)).ToList()
    };
    private static Audiobook Card(string id, string title, string author = "", string length = "") => new(id, title, author, "", length, "Telegram");

    // ---- coordinator ----
    [Fact]
    public async Task FailingSource_IsReported_OthersStillRun_AndKeepTheirData()
    {
        var lib = new Library();
        lib.Books["provider:A1"] = new Audiobook("provider:A1", "Audible Book", "", "", "", "Library");
        lib.Books["telegram:7:1"] = Card("telegram:7:1", "Telegram Book");
        var jobs = new ISourceSyncJob[]
        {
            new SourceSyncJob("Audible", _ => Task.FromResult(new SourceSyncOutcome(true, "1 book"))),
            new SourceSyncJob("Telegram", _ => throw new IOException("network down")),
            new SourceSyncJob("Torrent", _ => Task.FromResult(new SourceSyncOutcome(true, "", Skipped: true)))
        };
        var summary = await new LibrarySyncCoordinator().RunAsync(jobs);
        Assert.True(summary.AnyFailed);
        Assert.True(summary.AnySucceeded);
        Assert.Contains("Audible: 1 book", summary.Text);
        Assert.Contains("Telegram could not sync: network down", summary.Text);
        Assert.DoesNotContain("Torrent", summary.Text);
        Assert.Equal(2, lib.Books.Count); // nothing was removed
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var jobs = new ISourceSyncJob[] { new SourceSyncJob("A", c => { cts.Cancel(); c.ThrowIfCancellationRequested(); return Task.FromResult(new SourceSyncOutcome(true, "")); }) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new LibrarySyncCoordinator().RunAsync(jobs, cts.Token));
    }

    [Fact]
    public async Task AllSkipped_ExplainsWhatToDo()
    {
        var summary = await new LibrarySyncCoordinator().RunAsync([new SourceSyncJob("A", _ => Task.FromResult(new SourceSyncOutcome(true, "", Skipped: true)))]);
        Assert.Contains("Nothing to sync", summary.Text);
        Assert.False(summary.AnyFailed);
    }

    // ---- matcher ----
    [Theory]
    [InlineData("The Hobbit (Unabridged)", "hobbit")]
    [InlineData("  Café   Müller [Audiobook] ", "cafe muller")]
    [InlineData("Pride & Prejudice", "pride and prejudice")]
    public void Normalize_StripsNoise(string input, string expected) => Assert.Equal(expected, BookMatcher.Normalize(input));

    [Theory]
    [InlineData("5h 3m", 18180)]
    [InlineData("12h", 43200)]
    [InlineData("45m", 2700)]
    [InlineData("", null)]
    [InlineData("long", null)]
    public void ParseLength(string text, int? expected) => Assert.Equal(expected, BookMatcher.ParseLengthSeconds(text));

    [Fact]
    public void SameFiles_BeatsMetadata()
    {
        var locals = new[] { Local("a", "Something Else", bytes: 5000, tracks: 3), Local("b", "Dune", "Frank Herbert", bytes: 1) };
        var m = BookMatcher.Find(Card("telegram:7:1", "Dune"), locals, new SourceFileSet(5000, 3));
        Assert.Equal(BookMatchKind.SameFiles, m.Kind);
        Assert.Equal("a", m.Book!.Id);
    }

    [Fact]
    public void Metadata_RequiresTitle_AndCompatibleAuthorAndDuration()
    {
        var locals = new[] { Local("a", "Dune", "Frank Herbert", "21h 2m") };
        Assert.Equal(BookMatchKind.Metadata, BookMatcher.Find(Card("t:1", "Dune (Unabridged)", "frank herbert", "21h 0m"), locals).Kind);
        Assert.Equal(BookMatchKind.None, BookMatcher.Find(Card("t:1", "Dune", "Someone Else"), locals).Kind);
        Assert.Equal(BookMatchKind.None, BookMatcher.Find(Card("t:1", "Dune", "Frank Herbert", "9h 0m"), locals).Kind); // another recording
        Assert.Equal(BookMatchKind.None, BookMatcher.Find(Card("t:1", "Emma"), locals).Kind);
    }

    [Fact]
    public void UnknownAuthor_NeedsAgreeingDuration_OtherwiseAmbiguous()
    {
        var locals = new[] { Local("a", "Dune", "Frank Herbert", "21h 2m") };
        Assert.Equal(BookMatchKind.Metadata, BookMatcher.Find(Card("t:1", "Dune", "", "21h 1m"), locals).Kind);
        Assert.Equal(BookMatchKind.Ambiguous, BookMatcher.Find(Card("t:1", "Dune"), locals).Kind);
    }

    [Fact]
    public void TwoEqualCandidates_AreNeverMerged()
    {
        var locals = new[] { Local("a", "Dune", "Frank Herbert"), Local("b", "Dune", "Frank Herbert") };
        var m = BookMatcher.Find(Card("t:1", "Dune", "Frank Herbert"), locals);
        Assert.Equal(BookMatchKind.Ambiguous, m.Kind);
        Assert.Null(m.Book);
        Assert.Equal(2, m.Candidates.Count);
    }

    // ---- reconciler ----
    [Fact]
    public async Task Reconciler_LinksClearMatch_FlagsAmbiguous_LeavesOthersAlone_AndKeepsLocal()
    {
        var lib = new Library();
        var dune = Local("loc1", "Dune", "Frank Herbert", "21h 2m", bytes: 100);
        lib.Books[dune.Id] = dune;
        lib.Books["loc2"] = Local("loc2", "Emma", "Jane Austen");
        lib.Books["loc3"] = Local("loc3", "Emma", "Jane Austen");
        lib.Books["telegram:7:1"] = Card("telegram:7:1", "Dune", "Frank Herbert");
        lib.Books["telegram:7:2"] = Card("telegram:7:2", "Emma", "Jane Austen");
        lib.Books["telegram:7:3"] = Card("telegram:7:3", "Unknown Book");
        lib.Books["provider:A1"] = new Audiobook("provider:A1", "Dune", "Frank Herbert", "", "", "Library");

        var result = await new LocalMediaReconciler(lib).RunAsync();
        Assert.Equal(1, result.Linked);
        Assert.Equal(1, result.NeedsReview);

        var linked = lib.Books["telegram:7:1"];
        Assert.Equal(dune.AudioFilePath, linked.AudioFilePath);
        Assert.Equal("21h 2m", linked.Length);
        Assert.Equal("Downloaded", linked.Status);
        Assert.Equal(dune.AudioFilePath, lib.Books["loc1"].AudioFilePath);            // the import is untouched

        var review = lib.Books["telegram:7:2"];
        Assert.Equal(TelegramCatalogueBuilder.ReviewStatus, review.Status);
        Assert.Null(review.AudioFilePath);
        Assert.Contains("Emma", review.Description);

        Assert.Null(lib.Books["telegram:7:3"].AudioFilePath);
        Assert.Null(lib.Books["provider:A1"].AudioFilePath);                          // Audible has its own linking
    }

    [Fact]
    public async Task Reconciler_UsesFileSets_AndSkipsCardsAlreadyInReview()
    {
        var lib = new Library();
        lib.Books["loc1"] = Local("loc1", "recording 0042", bytes: 7777, tracks: 2);
        lib.Books["telegram:7:1"] = Card("telegram:7:1", "Totally Different Title");
        lib.Books["telegram:7:2"] = Card("telegram:7:2", "recording 0042") with { Status = TelegramCatalogueBuilder.ReviewStatus };
        var sets = new Dictionary<string, SourceFileSet> { ["telegram:7:1"] = new(7777, 2) };

        var result = await new LocalMediaReconciler(lib, _ => Task.FromResult<IReadOnlyDictionary<string, SourceFileSet>>(sets)).RunAsync();
        Assert.Equal(1, result.Linked);
        Assert.NotNull(lib.Books["telegram:7:1"].AudioFilePath);
        Assert.Null(lib.Books["telegram:7:2"].AudioFilePath);
    }

    [Fact]
    public async Task Reconciler_FileSetFailure_FallsBackToMetadata_AndNoLocalsIsANoOp()
    {
        var lib = new Library();
        lib.Books["telegram:7:1"] = Card("telegram:7:1", "Dune", "Frank Herbert");
        Assert.Equal(new ReconcileResult(0, 0), await new LocalMediaReconciler(lib).RunAsync());

        lib.Books["loc1"] = Local("loc1", "Dune", "Frank Herbert");
        var result = await new LocalMediaReconciler(lib, _ => throw new IOException("store unreadable")).RunAsync();
        Assert.Equal(1, result.Linked);
    }

    [Fact]
    public async Task Reconciler_OnlyTouchesTheRequestedSource()
    {
        var lib = new Library();
        lib.Books["loc1"] = Local("loc1", "Dune", "Frank Herbert");
        lib.Books["telegram:7:1"] = Card("telegram:7:1", "Dune", "Frank Herbert");
        lib.Books["torrent:" + new string('a', 40)] = new Audiobook("torrent:" + new string('a', 40), "Dune", "Frank Herbert", "", "", "Torrent");

        var result = await new LocalMediaReconciler(lib).RunAsync(default, [AudiobookSource.Torrent]);
        Assert.Equal(1, result.Linked);
        Assert.Null(lib.Books["telegram:7:1"].AudioFilePath);
        Assert.NotNull(lib.Books["torrent:" + new string('a', 40)].AudioFilePath);
    }
}
