using Avalonia.Threading;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    private bool _notesTabSelected;
    private IReadOnlyList<NoteListItem> _noteItems = [];
    private string _noteToast = string.Empty;
    private int _noteToastGeneration;
    private ChapterNote? _noteMenuTarget;
    private bool _isNoteMenuVisible;
    private bool _isNoteRenameVisible;
    private bool _isNoteDeleteVisible;
    private string _noteRenameText = string.Empty;
    private string _noteRenameError = string.Empty;
    private bool _noteStoreHooked;

    public bool IsChaptersTabSelected => !_notesTabSelected;
    public bool IsNotesTabSelected => _notesTabSelected;
    public IReadOnlyList<NoteListItem> NowPlayingNoteItems => _noteItems;
    public bool HasNowPlayingNotes => _noteItems.Count > 0;
    public bool HasNoNowPlayingNotes => _noteItems.Count == 0;
    public string NoteToast => _noteToast;
    public bool HasNoteToast => _noteToast.Length > 0;
    public bool IsNoteMenuVisible => _isNoteMenuVisible;
    public bool IsNoteRenameVisible => _isNoteRenameVisible;
    public bool IsNoteDeleteVisible => _isNoteDeleteVisible;
    public string NoteMenuTitle => _noteMenuTarget?.Title ?? string.Empty;
    public string NoteRenameError => _noteRenameError;
    public bool HasNoteRenameError => _noteRenameError.Length > 0;
    public string NoteRenameText
    {
        get => _noteRenameText;
        set { if (_noteRenameText == value) return; _noteRenameText = value; OnPropertyChanged(); }
    }

    private void HookNoteStoreIfNeeded() => HookNoteStore();

    private void HookNoteStore()
    {
        if (_noteStoreHooked) return;
        _noteStoreHooked = true;
        // Notes saved from the notification arrive here too, so the list never goes stale.
        ChapterNoteStore.Changed += () => Dispatcher.UIThread.Post(RefreshNotes);
    }

    /// <summary>Chapters is always the first tab shown; Notes is never reopened just because it was used last.</summary>
    public void ShowChaptersTab() { _notesTabSelected = false; RaiseNotesState(); }
    public void ShowNotesTab() { HookNoteStore(); RefreshNotes(); _notesTabSelected = true; RaiseNotesState(); }
    private void ResetChaptersTab() { _notesTabSelected = false; HookNoteStore(); RefreshNotes(); }

    public void RefreshNotes()
    {
        var book = NowPlayingBook;
        if (book is null) { _noteItems = []; RaiseNotesState(); return; }
        var notes = ChapterNoteStore.Get(book.Id);
        var grouped = notes.Count > 0 && notes.All(n => !string.IsNullOrWhiteSpace(n.ChapterTitle));
        var items = new List<NoteListItem>();
        string? lastChapter = null;
        foreach (var note in notes)
        {
            if (grouped && !string.Equals(note.ChapterId, lastChapter, StringComparison.Ordinal))
            {
                lastChapter = note.ChapterId;
                items.Add(NoteListItem.Header(note.ChapterTitle!));
            }
            items.Add(NoteListItem.ForNote(note, showChapter: !grouped));
        }
        _noteItems = items;
        RaiseNotesState();
    }

    /// <summary>Saves a note at <paramref name="positionMilliseconds"/>, taken from the live player. Never touches playback.</summary>
    public bool SaveNoteAt(long positionMilliseconds)
    {
        var book = NowPlayingBook;
        if (book is null) { ShowNoteToast("Start an audiobook to save a note."); return false; }
        try
        {
            var starts = book.Chapters.Select(c => c.StartPositionMilliseconds).ToArray();
            var titles = book.Chapters.Select(c => c.Title).ToArray();
            var tracks = book.IsMultiTrack ? book.Tracks : null;
            var location = ChapterNoteLocator.Locate(
                positionMilliseconds, starts, titles,
                tracks?.Select(t => t.Path).ToArray(), tracks?.Select(t => t.DurationMilliseconds).ToArray());
            ChapterNoteStore.Add(book.Id, positionMilliseconds, location);
            ShowNoteToast("Note saved · " + NoteListItem.FormatTime(positionMilliseconds));
            return true;
        }
        catch (Exception)
        {
            ShowNoteToast("Could not save the note.");
            return false;
        }
    }

    public void ShowNoteToast(string message)
    {
        _noteToast = message;
        var generation = ++_noteToastGeneration;
        OnPropertyChanged(nameof(NoteToast));
        OnPropertyChanged(nameof(HasNoteToast));
        _ = Task.Run(async () =>
        {
            await Task.Delay(2200).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _noteToastGeneration) return;
                _noteToast = string.Empty;
                OnPropertyChanged(nameof(NoteToast));
                OnPropertyChanged(nameof(HasNoteToast));
            });
        });
    }

    public void OpenNoteMenu(string noteId)
    {
        var note = _noteItems.FirstOrDefault(i => i.NoteId == noteId)?.Note;
        if (note is null) return;
        _noteMenuTarget = note;
        _isNoteMenuVisible = true;
        RaiseNotesState();
    }

    public void CloseNoteDialogs()
    {
        _isNoteMenuVisible = false;
        _isNoteRenameVisible = false;
        _isNoteDeleteVisible = false;
        _noteRenameError = string.Empty;
        RaiseNotesState();
    }

    public void BeginRenameNote()
    {
        if (_noteMenuTarget is null) return;
        _isNoteMenuVisible = false;
        _isNoteRenameVisible = true;
        _noteRenameError = string.Empty;
        NoteRenameText = _noteMenuTarget.Title;
        RaiseNotesState();
    }

    public void ConfirmRenameNote()
    {
        if (_noteMenuTarget is null) return;
        if (string.IsNullOrWhiteSpace(_noteRenameText))
        {
            _noteRenameError = "Enter a title.";
            RaiseNotesState();
            return;
        }
        var ok = ChapterNoteStore.Rename(_noteMenuTarget.Id, _noteRenameText);
        CloseNoteDialogs();
        if (!ok) ShowNoteToast("Could not rename the note.");
        RefreshNotes();
    }

    public void BeginDeleteNote()
    {
        if (_noteMenuTarget is null) return;
        _isNoteMenuVisible = false;
        _isNoteDeleteVisible = true;
        RaiseNotesState();
    }

    public void ConfirmDeleteNote()
    {
        if (_noteMenuTarget is null) return;
        var ok = ChapterNoteStore.Delete(_noteMenuTarget.Id);
        CloseNoteDialogs();
        if (!ok) ShowNoteToast("Could not delete the note.");
        RefreshNotes();
    }

    private void RaiseNotesState()
    {
        OnPropertyChanged(nameof(IsChaptersTabSelected));
        OnPropertyChanged(nameof(IsNotesTabSelected));
        OnPropertyChanged(nameof(NowPlayingNoteItems));
        OnPropertyChanged(nameof(HasNowPlayingNotes));
        OnPropertyChanged(nameof(HasNoNowPlayingNotes));
        OnPropertyChanged(nameof(IsNoteMenuVisible));
        OnPropertyChanged(nameof(IsNoteRenameVisible));
        OnPropertyChanged(nameof(IsNoteDeleteVisible));
        OnPropertyChanged(nameof(NoteMenuTitle));
        OnPropertyChanged(nameof(NoteRenameError));
        OnPropertyChanged(nameof(HasNoteRenameError));
    }
}
