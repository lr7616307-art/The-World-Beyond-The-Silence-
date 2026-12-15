using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

[Collection("ChapterNoteStore")]
public sealed class ChapterNotesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "notes-" + Guid.NewGuid().ToString("N"));
    public ChapterNotesTests() => ChapterNoteStore.UseDirectory(_dir);
    public void Dispose()
    {
        ChapterNoteStore.UseDirectory(null);
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static NoteLocation Where(long position)
        => ChapterNoteLocator.Locate(position, [0, 60_000, 120_000], ["Intro", "Basics", "Advanced"], null, null);

    [Fact]
    public void NotesGetUniqueAutomaticNames_AndSurviveRestart()
    {
        var a = ChapterNoteStore.Add("book-1", 5_000, Where(5_000), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var b = ChapterNoteStore.Add("book-1", 70_000, Where(70_000), new DateTime(2026, 1, 1, 0, 1, 0, DateTimeKind.Utc));
        Assert.Equal("Note 1", a.Title);
        Assert.Equal("Note 2", b.Title);
        ChapterNoteStore.UseDirectory(_dir); // a fresh start reads the same file
        Assert.Equal(2, ChapterNoteStore.Get("book-1").Count);
    }

    [Fact]
    public void NotesAreIsolatedPerAudiobook()
    {
        ChapterNoteStore.Add("a", 1_000, Where(1_000));
        ChapterNoteStore.Add("b", 2_000, Where(2_000));
        Assert.Single(ChapterNoteStore.Get("a"));
        Assert.Single(ChapterNoteStore.Get("b"));
        var id = ChapterNoteStore.Get("a")[0].Id;
        Assert.True(ChapterNoteStore.Delete(id));
        Assert.Empty(ChapterNoteStore.Get("a"));
        Assert.Single(ChapterNoteStore.Get("b"));
    }

    [Fact]
    public void NotesAreOrderedByListeningPosition_NotCreationTime()
    {
        ChapterNoteStore.Add("a", 90_000, Where(90_000), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        ChapterNoteStore.Add("a", 10_000, Where(10_000), new DateTime(2026, 1, 1, 0, 5, 0, DateTimeKind.Utc));
        Assert.Equal([10_000L, 90_000L], ChapterNoteStore.Get("a").Select(n => n.AbsolutePositionMs));
    }

    [Fact]
    public void RenameChangesOnlyTheTitle_AndRejectsEmpty()
    {
        var note = ChapterNoteStore.Add("a", 70_000, Where(70_000));
        Assert.False(ChapterNoteStore.Rename(note.Id, "   "));
        Assert.True(ChapterNoteStore.Rename(note.Id, "  Key idea "));
        var renamed = ChapterNoteStore.Get("a")[0];
        Assert.Equal("Key idea", renamed.Title);
        Assert.Equal(note with { Title = "Key idea" }, renamed);
    }

    [Fact]
    public void NewNumberNeverReusesAnExistingOne()
    {
        var first = ChapterNoteStore.Add("a", 1_000, Where(1_000), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        ChapterNoteStore.Add("a", 2_000, Where(2_000), new DateTime(2026, 1, 1, 0, 1, 0, DateTimeKind.Utc));
        ChapterNoteStore.Delete(first.Id);
        var third = ChapterNoteStore.Add("a", 3_000, Where(3_000), new DateTime(2026, 1, 1, 0, 2, 0, DateTimeKind.Utc));
        Assert.Equal("Note 3", third.Title);
    }

    [Fact]
    public void ReplayedEventCreatesOneNote_ButDeliberateRepeatsStay()
    {
        var t = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        ChapterNoteStore.Add("a", 5_000, Where(5_000), t);
        ChapterNoteStore.Add("a", 5_000, Where(5_000), t.AddMilliseconds(100));
        Assert.Single(ChapterNoteStore.Get("a"));
        ChapterNoteStore.Add("a", 5_000, Where(5_000), t.AddSeconds(3));
        Assert.Equal(2, ChapterNoteStore.Get("a").Count);
    }

    [Fact]
    public void DamagedFileIsSetAside_NotACrash()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "notes.json"), "{ not json");
        Assert.Empty(ChapterNoteStore.Get("a"));
        var note = ChapterNoteStore.Add("a", 1_000, Where(1_000));
        Assert.Equal("Note 1", note.Title);
        Assert.True(File.Exists(Path.Combine(_dir, "notes.json.damaged")));
    }

    [Fact]
    public void ChangedEventFires()
    {
        var count = 0;
        void Handler() => count++;
        ChapterNoteStore.Changed += Handler;
        try
        {
            var note = ChapterNoteStore.Add("a", 1_000, Where(1_000));
            ChapterNoteStore.Rename(note.Id, "x");
            ChapterNoteStore.Delete(note.Id);
        }
        finally { ChapterNoteStore.Changed -= Handler; }
        Assert.Equal(3, count);
    }

    [Fact]
    public void ActiveBookMatchesOnlyTheSameFile()
    {
        ChapterNoteStore.SetActive("book-9", "/books/a.m4b");
        Assert.Equal("book-9", ChapterNoteStore.ResolveActive("/books/a.m4b"));
        Assert.Null(ChapterNoteStore.ResolveActive("/books/other.m4b"));
        Assert.Null(ChapterNoteStore.ResolveActive(null));
    }

    [Fact]
    public void LocatorFindsChapterAndRelativePosition()
    {
        var where = ChapterNoteLocator.Locate(95_000, [0, 60_000, 120_000], ["Intro", "Basics", "Advanced"], null, null);
        Assert.Equal("Basics", where.ChapterTitle);
        Assert.Equal("2", where.ChapterId);
        Assert.Equal(35_000, where.ChapterPositionMs);
    }

    [Fact]
    public void LocatorWithoutChapterMetadataStillWorks()
    {
        var where = ChapterNoteLocator.Locate(95_000, null, null, null, null);
        Assert.Null(where.ChapterTitle);
        Assert.Equal(95_000, where.ChapterPositionMs);
    }

    [Fact]
    public void LocatorUsesFilesOfAMultiFileBook()
    {
        var where = ChapterNoteLocator.Locate(130_000, null, null, ["/x/one.mp3", "/x/two.mp3"], [100_000, 100_000]);
        Assert.Equal(1, where.TrackIndex);
        Assert.Equal(30_000, where.TrackPositionMs);
        Assert.Equal("two.mp3", where.TrackId);
        Assert.Equal("two.mp3", where.ChapterTitle);
    }

    [Fact]
    public void BookPositionComesBackFromTrackCoordinates()
    {
        var tracks = new[] { new AudioTrack("/x/one.mp3", 100_000), new AudioTrack("/x/two.mp3", 100_000) };
        var note = ChapterNoteStore.Add("a", 130_000, ChapterNoteLocator.Locate(130_000, null, null, ["/x/one.mp3", "/x/two.mp3"], [100_000, 100_000]));
        Assert.Equal(130_000, ChapterNoteLocator.ResolveBookPosition(note, tracks, 200_000));
        // A different file order means the note no longer points anywhere safe.
        var changed = new[] { new AudioTrack("/x/two.mp3", 100_000), new AudioTrack("/x/one.mp3", 100_000) };
        Assert.Null(ChapterNoteLocator.ResolveBookPosition(note, changed, 200_000));
        // A position beyond the end is refused.
        Assert.Null(ChapterNoteLocator.ResolveBookPosition(note with { TrackIndex = null }, null, 50_000));
    }
}
