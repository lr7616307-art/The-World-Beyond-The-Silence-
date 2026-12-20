using System.Collections.ObjectModel;
using Avalonia.Threading;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    public ObservableCollection<PlaybackHistoryEntry> PlaybackHistoryEntries { get; } = [];
    public ObservableCollection<PlaybackLogEntry> PlaybackLogEntries { get; } = [];
    public bool HasPlaybackLogEntries => PlaybackLogEntries.Count > 0;
    public bool HasNoPlaybackLogEntries => !HasPlaybackLogEntries;

    public void RefreshPlaybackLog(string? audiobookId)
    {
        var entries = string.IsNullOrWhiteSpace(audiobookId) ? Array.Empty<PlaybackLogEntry>() : PlaybackLogStore.GetForBook(audiobookId).ToArray();
        PlaybackLogEntries.Clear();
        foreach (var entry in entries) PlaybackLogEntries.Add(entry);
        OnPropertyChanged(nameof(HasPlaybackLogEntries));
        OnPropertyChanged(nameof(HasNoPlaybackLogEntries));
    }

    public async Task RecordPlaybackLogAsync(string audiobookId, string action, long positionMilliseconds, long durationMilliseconds = 0, CancellationToken cancellationToken = default)
    {
        var book = _allBooks.FirstOrDefault(item => item.Id == audiobookId);
        if (book is null) return;
        var chapters = AudiobookChapterService.Normalize(book.Chapters, durationMilliseconds);
        var index = AudiobookChapterService.FindCurrentChapterIndex(chapters, Math.Max(0, positionMilliseconds));
        var chapterTitle = index >= 0 ? chapters[index].Title : null;
        try
        {
            await Task.Run(() => PlaybackLogStore.Record(audiobookId, book.Title, action, chapterTitle, positionMilliseconds), cancellationToken);
            RefreshPlaybackLog(audiobookId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { DiagnosticLog.Write("playback event log save failed: " + ex.GetType().Name); }
    }
    public ObservableCollection<Audiobook> UpNextBooks { get; } = [];
    public bool HasUpNextBooks => UpNextBooks.Count > 0;
    public bool HasNoUpNextBooks => !HasUpNextBooks;
    private bool _isPlayerHistoryPanelVisible;
    public bool IsPlayerHistoryPanelVisible { get => _isPlayerHistoryPanelVisible; set { if (_isPlayerHistoryPanelVisible == value) return; _isPlayerHistoryPanelVisible = value; OnPropertyChanged(nameof(IsPlayerHistoryPanelVisible)); } }
    private bool _isPlayerDetailsPanelVisible;
    public bool IsPlayerDetailsPanelVisible { get => _isPlayerDetailsPanelVisible; set { if (_isPlayerDetailsPanelVisible == value) return; _isPlayerDetailsPanelVisible = value; OnPropertyChanged(nameof(IsPlayerDetailsPanelVisible)); } }
    private bool _isUpNextPanelVisible;
    public bool IsUpNextPanelVisible { get => _isUpNextPanelVisible; set { if (_isUpNextPanelVisible == value) return; _isUpNextPanelVisible = value; OnPropertyChanged(nameof(IsUpNextPanelVisible)); } }
    public void RefreshUpNext()
    {
        var books = ListeningQueueStore.GetAll().Select(item => _allBooks.FirstOrDefault(book => book.Id == item.AudiobookId))
            .Where(book => book is not null).Cast<Audiobook>().ToArray();
        UpNextBooks.Clear();
        foreach (var book in books) UpNextBooks.Add(book);
        OnPropertyChanged(nameof(HasUpNextBooks));
        OnPropertyChanged(nameof(HasNoUpNextBooks));
    }
    public bool AddToUpNext(string audiobookId)
    {
        if (!_allBooks.Any(book => book.Id == audiobookId)) return false;
        var added = ListeningQueueStore.Add(audiobookId);
        RefreshUpNext();
        return added;
    }
    public void RemoveFromUpNext(string audiobookId) { ListeningQueueStore.Remove(audiobookId); RefreshUpNext(); }
    public void MoveUpNext(string audiobookId, int targetIndex) { ListeningQueueStore.Move(audiobookId, targetIndex); RefreshUpNext(); }
    public Audiobook? TakeNextFromUpNext()
    {
        var id = ListeningQueueStore.TakeNext();
        RefreshUpNext();
        return id is null ? null : _allBooks.FirstOrDefault(book => book.Id == id);
    }
    public bool HasPlaybackHistory => PlaybackHistoryEntries.Count > 0;
    public bool HasNoPlaybackHistory => !HasPlaybackHistory;

    public void RefreshPlaybackHistory()
    {
        var entries = PlaybackHistoryStore.GetAll()
            .Where(entry => _allBooks.Any(book => book.Id == entry.AudiobookId))
            .Take(30)
            .ToArray();
        PlaybackHistoryEntries.Clear();
        foreach (var entry in entries) PlaybackHistoryEntries.Add(entry);
        OnPropertyChanged(nameof(HasPlaybackHistory));
        OnPropertyChanged(nameof(HasNoPlaybackHistory));
    }

    public async Task RecordPlaybackHistoryAsync(
        string audiobookId, long positionMilliseconds, long durationMilliseconds,
        bool completed = false, CancellationToken cancellationToken = default)
    {
        var book = _allBooks.FirstOrDefault(item => item.Id == audiobookId);
        if (book is null) return;
        var chapters = AudiobookChapterService.Normalize(book.Chapters, durationMilliseconds);
        var chapterIndex = AudiobookChapterService.FindCurrentChapterIndex(chapters, Math.Max(0, positionMilliseconds));
        var chapterTitle = chapterIndex >= 0 ? chapters[chapterIndex].Title : null;

        try
        {
            await Task.Run(() => PlaybackHistoryStore.Record(
                audiobookId, book.Title, chapterTitle, positionMilliseconds,
                durationMilliseconds, completed), cancellationToken);
            RefreshPlaybackHistory();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DiagnosticLog.Write("playback history save failed: " + ex.GetType().Name);
        }
    }

    public async Task RemovePlaybackHistoryEntryAsync(string entryId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Run(() => PlaybackHistoryStore.Remove(entryId), cancellationToken);
        RefreshPlaybackHistory();
    }

    public async Task ClearPlaybackHistoryAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Run(PlaybackHistoryStore.Clear, cancellationToken);
        RefreshPlaybackHistory();
    }

    public ObservableCollection<AudiobookPlaylist> Playlists { get; } = [];
    public ObservableCollection<Audiobook> SelectedPlaylistBooks { get; } = [];
    private string? _selectedPlaylistId;
    public string? SelectedPlaylistId { get => _selectedPlaylistId; set { if (_selectedPlaylistId == value) return; _selectedPlaylistId = value; OnPropertyChanged(nameof(SelectedPlaylistId)); RefreshSelectedPlaylist(); } }
    private string _playlistNameDraft = "";
    public string PlaylistNameDraft { get => _playlistNameDraft; set { if (_playlistNameDraft == value) return; _playlistNameDraft = value; OnPropertyChanged(nameof(PlaylistNameDraft)); } }
    public AudiobookPlaylist? SelectedPlaylist => Playlists.FirstOrDefault(p => p.Id == SelectedPlaylistId);
    public bool HasPlaylists => Playlists.Count > 0;
    public bool HasNoPlaylists => !HasPlaylists;
    public bool HasSelectedPlaylist => SelectedPlaylist is not null;
    public bool HasNoSelectedPlaylistBooks => SelectedPlaylistBooks.Count == 0;
    public void RefreshPlaylists()
    {
        var selected = SelectedPlaylistId;
        Playlists.Clear();
        foreach (var playlist in AudiobookPlaylistStore.GetAll()) Playlists.Add(playlist);
        _selectedPlaylistId = selected is not null && Playlists.Any(p => p.Id == selected) ? selected : Playlists.FirstOrDefault()?.Id;
        OnPropertyChanged(nameof(SelectedPlaylistId)); OnPropertyChanged(nameof(HasPlaylists)); OnPropertyChanged(nameof(HasNoPlaylists));
        RefreshSelectedPlaylist();
    }
    public void RefreshSelectedPlaylist()
    {
        var playlist = Playlists.FirstOrDefault(p => p.Id == SelectedPlaylistId);
        SelectedPlaylistBooks.Clear();
        if (playlist is not null)
            foreach (var id in playlist.AudiobookIds)
                if (_allBooks.FirstOrDefault(b => b.Id == id) is { } book) SelectedPlaylistBooks.Add(book);
        OnPropertyChanged(nameof(SelectedPlaylist)); OnPropertyChanged(nameof(HasSelectedPlaylist));
        OnPropertyChanged(nameof(HasNoSelectedPlaylistBooks));
    }
    public bool CreatePlaylistFromDraft()
    {
        try { var p = AudiobookPlaylistStore.Create(PlaylistNameDraft); PlaylistNameDraft = ""; RefreshPlaylists(); SelectedPlaylistId = p.Id; return true; }
        catch (ArgumentException) { return false; } catch (InvalidOperationException) { return false; }
    }
    public bool RenameSelectedPlaylist()
    {
        if (SelectedPlaylistId is null || !AudiobookPlaylistStore.Rename(SelectedPlaylistId, PlaylistNameDraft)) return false;
        PlaylistNameDraft = ""; RefreshPlaylists(); return true;
    }
    public bool DeleteSelectedPlaylist()
    {
        if (SelectedPlaylistId is null || !AudiobookPlaylistStore.Delete(SelectedPlaylistId)) return false;
        _selectedPlaylistId = null; RefreshPlaylists(); return true;
    }
    public bool AddBookToSelectedPlaylist(string audiobookId)
    {
        if (SelectedPlaylistId is null || !_allBooks.Any(b => b.Id == audiobookId)) return false;
        var changed = AudiobookPlaylistStore.AddBook(SelectedPlaylistId, audiobookId); RefreshPlaylists(); return changed;
    }
    public bool RemoveBookFromSelectedPlaylist(string audiobookId)
    {
        if (SelectedPlaylistId is null) return false;
        var changed = AudiobookPlaylistStore.RemoveBook(SelectedPlaylistId, audiobookId); RefreshPlaylists(); return changed;
    }

}
