using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>A row of the Notes tab: either a small chapter heading or a note.</summary>
public sealed record NoteListItem(bool IsHeader, string HeaderText, ChapterNote? Note, string Title, string Subtitle, string NoteId)
{
    public bool IsNote => !IsHeader;

    public static NoteListItem Header(string text) => new(true, text, null, string.Empty, string.Empty, string.Empty);

    public static NoteListItem ForNote(ChapterNote note, bool showChapter)
    {
        var time = FormatTime(note.AbsolutePositionMs);
        var chapter = string.IsNullOrWhiteSpace(note.ChapterTitle) ? ChapterNoteLocator.NoChapterLabel : note.ChapterTitle!;
        return new NoteListItem(false, string.Empty, note, note.Title, showChapter ? chapter + " · " + time : time, note.Id);
    }

    public static string FormatTime(long milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return time.TotalHours >= 1
            ? time.ToString(@"h\:mm\:ss", System.Globalization.CultureInfo.InvariantCulture)
            : time.ToString(@"mm\:ss", System.Globalization.CultureInfo.InvariantCulture);
    }
}
