using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class PlaybackLibraryCollectionsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vorath-player-tests", Guid.NewGuid().ToString("N"));
    public PlaybackLibraryCollectionsTests()
    {
        PlaybackHistoryStore.UseDirectory(_directory);
        ListeningQueueStore.UseDirectory(_directory);
        AudiobookPlaylistStore.UseDirectory(_directory);
    }
    public void Dispose()
    {
        PlaybackHistoryStore.UseDirectory(null);
        ListeningQueueStore.UseDirectory(null);
        AudiobookPlaylistStore.UseDirectory(null);
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Fact]
    public void HistoryUpdatesOneActiveSessionAndRetainsCompletedSessions()
    {
        var start = DateTimeOffset.UtcNow;
        var first = PlaybackHistoryStore.Record("book-a", "Book A", "Chapter 1", 10_000, 100_000, now: start);
        var update = PlaybackHistoryStore.Record("book-a", "Book A", "Chapter 2", 25_000, 100_000, now: start.AddMinutes(2));
        Assert.Equal(first.Id, update.Id);
        Assert.Equal(25_000, update.PositionMilliseconds);
        Assert.Equal("Chapter 2", update.ChapterTitle);

        var completed = PlaybackHistoryStore.Record("book-a", "Book A", "Chapter 5", 100_000, 100_000, completed: true, now: start.AddMinutes(5));
        var restarted = PlaybackHistoryStore.Record("book-a", "Book A", "Chapter 1", 0, 100_000, now: start.AddDays(1));
        Assert.NotEqual(completed.Id, restarted.Id);
        Assert.Equal(2, PlaybackHistoryStore.GetAll().Count);
        Assert.True(PlaybackHistoryStore.GetAll().Single(e => e.Id == completed.Id).IsCompleted);
    }

    [Fact]
    public void HistoryClampsInvalidPositionsAndPersistsAcrossReload()
    {
        var entry = PlaybackHistoryStore.Record("book", "Title", null, 500, 100);
        Assert.Equal(100, entry.PositionMilliseconds);
        PlaybackHistoryStore.UseDirectory(_directory);
        Assert.Equal(100, Assert.Single(PlaybackHistoryStore.GetAll()).PositionMilliseconds);
        Assert.Equal(1, entry.Progress);
    }

    [Fact]
    public void QueueRejectsDuplicatesAndCanReorderAndTakeNext()
    {
        Assert.True(ListeningQueueStore.Add("a"));
        Assert.False(ListeningQueueStore.Add("a"));
        ListeningQueueStore.Add("b");
        ListeningQueueStore.Add("c");
        Assert.True(ListeningQueueStore.Move("c", 0));
        Assert.Equal(new[] { "c", "a", "b" }, ListeningQueueStore.GetAll().Select(x => x.AudiobookId));
        Assert.Equal("c", ListeningQueueStore.TakeNext());
        Assert.Equal(new[] { "a", "b" }, ListeningQueueStore.GetAll().Select(x => x.AudiobookId));
    }

    [Fact]
    public void PlaylistSupportsCreateRenameAndUniqueMembership()
    {
        var playlist = AudiobookPlaylistStore.Create("  Research  ");
        Assert.True(AudiobookPlaylistStore.AddBook(playlist.Id, "book-a"));
        Assert.False(AudiobookPlaylistStore.AddBook(playlist.Id, "book-a"));
        Assert.True(AudiobookPlaylistStore.AddBook(playlist.Id, "book-b"));
        Assert.True(AudiobookPlaylistStore.Rename(playlist.Id, "Physics"));
        Assert.Equal(new[] { "book-a", "book-b" }, Assert.Single(AudiobookPlaylistStore.GetAll()).AudiobookIds);
        Assert.Throws<InvalidOperationException>(() => AudiobookPlaylistStore.Create("physics"));
        Assert.True(AudiobookPlaylistStore.RemoveBook(playlist.Id, "book-a"));
        Assert.True(AudiobookPlaylistStore.Delete(playlist.Id));
        Assert.Empty(AudiobookPlaylistStore.GetAll());
    }
}
