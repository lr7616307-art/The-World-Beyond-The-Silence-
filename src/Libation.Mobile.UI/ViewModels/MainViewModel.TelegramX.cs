using System.Collections.ObjectModel;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public enum TgScreen { None, Chats, Archive, Chat, Forward }

/// <summary>
/// The full-screen Telegram opened by the + button: one list of every chat (like Telegram X), the archive,
/// and a chat. Only the phone's Back button leaves it.
/// </summary>
public sealed partial class MainViewModel
{
    private TgScreen _tgScreen;
    private TgScreen _tgChatReturn = TgScreen.Chats;
    private readonly List<TelegramChatItem> _tgAllMain = [];
    private readonly List<TelegramChatItem> _tgAllArchived = [];
    private bool _tgLoading;
    private string _tgStatus = string.Empty;
    private bool _tgSearchOpen;
    private const int TgAvatarFetchConcurrency = 4;
    private const int TgAvatarPageSize = 24;
    private readonly SemaphoreSlim _tgAvatarLoadGate = new(1, 1);
    private readonly HashSet<long> _tgAvatarAttempted = [];
    private CancellationTokenSource? _tgAvatarLoadCts;

    public bool IsTelegramFullScreen => _tgScreen != TgScreen.None;
    public bool IsTgChatsScreen => _tgScreen == TgScreen.Chats;
    public bool IsTgArchiveScreen => _tgScreen == TgScreen.Archive;
    public bool IsTgChatScreen => _tgScreen == TgScreen.Chat;
    public bool IsTgForwardScreen => _tgScreen == TgScreen.Forward;
    public bool IsTgListScreen => _tgScreen is TgScreen.Chats or TgScreen.Archive;

    public ObservableCollection<TelegramChatItem> TgChats { get; } = [];
    public ObservableCollection<TelegramChatItem> TgArchivedChats { get; } = [];
    public bool HasTgArchive => _tgScreen == TgScreen.Chats && _tgAllArchived.Count > 0 && string.IsNullOrWhiteSpace(_telegramChatSearch);
    public string TgArchiveSummary => string.Join(", ", _tgAllArchived.Take(3).Select(c => c.Title));
    public bool IsTgLoading { get => _tgLoading; private set { if (_tgLoading == value) return; _tgLoading = value; OnPropertyChanged(); } }
    public string TgStatus { get => _tgStatus; private set { if (_tgStatus == value) return; _tgStatus = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasTgStatus)); } }
    public bool HasTgStatus => !string.IsNullOrWhiteSpace(_tgStatus);
    public bool IsTgSearchOpen
    {
        get => _tgSearchOpen;
        set
        {
            if (_tgSearchOpen == value) return;
            _tgSearchOpen = value;
            OnPropertyChanged();
            if (!value) TelegramChatSearch = string.Empty;
        }
    }

    private void RaiseTgScreen()
    {
        OnPropertyChanged(nameof(IsTelegramFullScreen));
        OnPropertyChanged(nameof(IsTgChatsScreen));
        OnPropertyChanged(nameof(IsTgArchiveScreen));
        OnPropertyChanged(nameof(IsTgChatScreen));
        OnPropertyChanged(nameof(IsTgForwardScreen));
        OnPropertyChanged(nameof(IsTgListScreen));
        OnPropertyChanged(nameof(ShowTgChatHeader));
        OnPropertyChanged(nameof(ShowTgSelectionHeader));
        OnPropertyChanged(nameof(HasTgArchive));
    }

    /// <summary>The + button on the Telegram tab.</summary>
    public async Task OpenTelegramFullAsync()
    {
        if (_telegramCatalogue is null) return;
        CancelTgAvatarLoading();
        _tgAvatarAttempted.Clear();
        _tgAvatarLoadCts = new CancellationTokenSource();
        _telegramReturnToUniversalSearch = false;
        _tgScreen = TgScreen.Chats;
        IsTgSearchOpen = false;
        RaiseTgScreen();
        await LoadTgChatsAsync();
    }

    public async Task LoadTgChatsAsync()
    {
        if (_telegramCatalogue is null || IsTgLoading) return;
        IsTgLoading = true;
        TgStatus = _tgAllMain.Count == 0 ? "Loading chats…" : string.Empty;
        try
        {
            var main = await Task.Run(() => _telegramCatalogue.ListAllChatsAsync());
            var archived = await Task.Run(() => _telegramCatalogue.ListArchivedChatsAsync());
            _tgAllMain.Clear(); _tgAllArchived.Clear();
            _tgAllMain.AddRange(main.Select(ToTgItem));
            _tgAllArchived.AddRange(archived.Select(ToTgItem));
            TelegramChats.Clear();
            foreach (var item in _tgAllMain.Concat(_tgAllArchived)) TelegramChats.Add(item);
            RefreshTgLists();
            TgStatus = _tgAllMain.Count + _tgAllArchived.Count == 0 ? "No chats found in this Telegram account." : string.Empty;
            // Load only the first page for the visible chat list. The archive is loaded
            // on demand when opened, and later pages follow the list's scroll position.
            _ = LoadTgAvatarPageAsync(TgChats.Take(TgAvatarPageSize).ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TgStatus = TelegramErrorMessages.Describe(ex.Message);
        }
        finally { IsTgLoading = false; }
    }

    private static TelegramChatItem ToTgItem(TelegramChatInfo c) => new(c.Id, c.Title, c.Kind)
    {
        HasAudio = c.HasAudio, CanPost = c.CanPost, Preview = c.Preview, Unread = c.Unread, IsPinned = c.IsPinned,
        LastDate = c.LastDateUnix > 0 ? DateTimeOffset.FromUnixTimeSeconds(c.LastDateUnix) : null
    };

    private async Task LoadTgAvatarPageAsync(IReadOnlyList<TelegramChatItem> items)
    {
        var catalogue = _telegramCatalogue;
        var cancellation = _tgAvatarLoadCts;
        if (catalogue is null || cancellation is null || items.Count == 0 || !IsTelegramFullScreen)
            return;
        var token = cancellation.Token;

        // Ignore scroll bursts while a page is in flight instead of queuing many
        // redundant requests behind the semaphore.
        if (!await _tgAvatarLoadGate.WaitAsync(0))
            return;

        try
        {
            var pending = items
                .Where(item => string.IsNullOrEmpty(item.AvatarPath) && !_tgAvatarAttempted.Contains(item.Id))
                .Take(TgAvatarPageSize)
                .ToList();
            if (pending.Count == 0)
                return;

            using var concurrency = new SemaphoreSlim(TgAvatarFetchConcurrency);
            var results = await Task.WhenAll(pending.Select(async item =>
            {
                await concurrency.WaitAsync(token);
                try
                {
                    var path = await catalogue.GetChatAvatarAsync(item.Id, TelegramAvatarDirectory, token);
                    return (Item: item, Path: path, Completed: true);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    return (Item: item, Path: (string?)null, Completed: false);
                }
                finally
                {
                    concurrency.Release();
                }
            }));

            foreach (var result in results)
            {
                if (!result.Completed)
                    continue;
                _tgAvatarAttempted.Add(result.Item.Id);
                if (result.Path is not null && !token.IsCancellationRequested && IsTelegramFullScreen)
                    result.Item.AvatarPath = result.Path;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            _tgAvatarLoadGate.Release();
        }
    }

    /// <summary>Loads the next small page for whichever Telegram chat list is visible.</summary>
    public Task LoadMoreTgAvatarsAsync(bool archived)
    {
        if (!IsTelegramFullScreen || archived != (_tgScreen == TgScreen.Archive))
            return Task.CompletedTask;

        var source = archived ? TgArchivedChats : TgChats;
        var nextPage = source
            .Where(item => string.IsNullOrEmpty(item.AvatarPath) && !_tgAvatarAttempted.Contains(item.Id))
            .Take(TgAvatarPageSize)
            .ToList();
        return LoadTgAvatarPageAsync(nextPage);
    }

    private void CancelTgAvatarLoading()
    {
        var cancellation = Interlocked.Exchange(ref _tgAvatarLoadCts, null);
        if (cancellation is null)
            return;
        cancellation.Cancel();
        cancellation.Dispose();
    }

    /// <summary>Applies the search box to both lists (chat names; message results come from the search code above).</summary>
    private void RefreshTgLists()
    {
        var query = _telegramChatSearch.Trim();
        bool Match(TelegramChatItem c) => query.Length == 0 || c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase);
        TgChats.Clear();
        foreach (var c in _tgAllMain.Where(Match)) TgChats.Add(c);
        TgArchivedChats.Clear();
        foreach (var c in _tgAllArchived.Where(Match)) TgArchivedChats.Add(c);
        OnPropertyChanged(nameof(HasTgArchive));
        OnPropertyChanged(nameof(TgArchiveSummary));
    }

    public void OpenTgArchive()
    {
        _tgScreen = TgScreen.Archive;
        RaiseTgScreen();
        _ = LoadTgAvatarPageAsync(TgArchivedChats.Take(TgAvatarPageSize).ToList());
    }

    /// <summary>Swiping a chat: archive it, or take it back out of the archive.</summary>
    public async Task ArchiveTgChatAsync(TelegramChatItem chat)
    {
        if (_telegramCatalogue is null) return;
        var archive = _tgAllMain.Contains(chat);
        try
        {
            await Task.Run(() => _telegramCatalogue.SetArchivedAsync(chat.Id, archive));
            (archive ? _tgAllMain : _tgAllArchived).Remove(chat);
            (archive ? _tgAllArchived : _tgAllMain).Insert(0, chat);
            if (!archive) _tgAllMain.Sort((a, b) => Nullable.Compare(b.LastDate, a.LastDate));
            RefreshTgLists();
            if (_tgScreen == TgScreen.Archive && _tgAllArchived.Count == 0) { _tgScreen = TgScreen.Chats; RaiseTgScreen(); }
            TgStatus = string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TgStatus = TelegramErrorMessages.Describe(ex.Message);
        }
    }

    /// <summary>System Back inside Telegram: chat → list, archive → list, list → closes Telegram.</summary>
    private void BackTg()
    {
        switch (_tgScreen)
        {
            case TgScreen.Forward:
                _tgScreen = TgScreen.Chat;
                break;
            case TgScreen.Chat when IsTgSelecting:
                ClearTgSelection();
                break;
            case TgScreen.Chat:
                DetachTelegramLiveUpdates();
                ClearTgReply();
                FocusedTelegramSearchHit = null;
                _channelGeneration++;
                _channelChat = null;
                if (_telegramReturnToUniversalSearch)
                {
                    _telegramReturnToUniversalSearch = false;
                    CancelTgAvatarLoading();
                    _tgScreen = TgScreen.None;
                }
                else
                {
                    _tgScreen = _tgChatReturn;
                }
                break;
            case TgScreen.Archive:
                _tgScreen = TgScreen.Chats;
                break;
            default:
                CancelTgAvatarLoading();
                _fileSearchCts?.Cancel();
                IsTgSearchOpen = false;
                _tgScreen = TgScreen.None;
                break;
        }
        RaiseTgScreen();
        RaiseNavigationState();
    }
}
