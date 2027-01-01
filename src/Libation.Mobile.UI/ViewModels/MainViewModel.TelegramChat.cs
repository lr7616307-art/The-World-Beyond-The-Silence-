using System.Collections.ObjectModel;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>One Telegram chat as Telegram X shows it: newest at the bottom, older messages load upward, long-press to select.</summary>
public sealed partial class MainViewModel
{
    private const int ChatPage = 30;
    public ObservableCollection<TelegramMessageRow> TelegramChannelFiles { get; } = [];
    private TelegramChatItem? _channelChat;
    private int _channelGeneration;
    private bool _chatLoading, _chatHasOlder;
    private long _chatOldestId;
    private string _chatStatus = string.Empty;
    private TelegramMessageRow? _replyTo;
    private readonly HashSet<long> _sendingTelegramChats = [];
    private long _localMessageId;
    private string _telegramCompose = string.Empty;
    private List<long> _forwardIds = [];
    private int _tgSelectionCounter;

    public event Action? TgScrollToBottomRequested;
    public event Action? TgIncomingMessageAppended;

    /// <summary>Drops the subscriptions of a discarded view before a new one attaches to this view model.</summary>
    public void DetachViewHandlers()
    {
        PropertyChanged = null;
        TgScrollToBottomRequested = null;
        TgIncomingMessageAppended = null;
        AudiobookBayPageLoaded = null;
    }
    private bool _telegramLiveUpdatesAttached;

    private void AttachTelegramLiveUpdates()
    {
        if (_telegramCatalogue is null || _telegramLiveUpdatesAttached) return;
        _telegramCatalogue.SetLiveMessageChat(_channelChat?.Id);
        _telegramCatalogue.NewMessageReceived += OnTelegramNewMessageReceived;
        _telegramLiveUpdatesAttached = true;
    }

    private void DetachTelegramLiveUpdates()
    {
        if (_telegramCatalogue is null || !_telegramLiveUpdatesAttached) return;
        _telegramCatalogue.NewMessageReceived -= OnTelegramNewMessageReceived;
        _telegramCatalogue.SetLiveMessageChat(null);
        _telegramLiveUpdatesAttached = false;
    }

    private void OnTelegramNewMessageReceived(long chatId, TelegramChatMessage message)
    {
        var generation = Volatile.Read(ref _channelGeneration);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => AppendIncomingTelegramMessage(chatId, message, generation));
    }

    private void AppendIncomingTelegramMessage(long chatId, TelegramChatMessage message, int generation)
    {
        if (generation != _channelGeneration || _channelChat?.Id != chatId
            || _tgScreen is not (TgScreen.Chat or TgScreen.Forward)
            || message.Outgoing || message.Id <= 0
            || TelegramChannelFiles.Any(row => row.MessageId == message.Id))
            return;

        var group = _channelChat.Kind is not ("Chat" or "Saved Messages" or "Bot");
        var rows = TelegramChannelFiles.Select(row => row.Message).Append(message).ToArray();
        var row = new TelegramMessageRow(message, group, ReplyTextFor(message, rows), ReplyTitleFor(message, rows))
        {
            SelectMode = IsTgSelecting
        };

        // TDLib resolves sender metadata asynchronously; insert by message date so a burst
        // of updates cannot reorder bubbles when an earlier parse finishes later.
        var insertAt = 0;
        while (insertAt < TelegramChannelFiles.Count
            && TelegramChannelFiles[insertAt].Message.Date <= message.Date)
            insertAt++;
        TelegramChannelFiles.Insert(insertAt, row);
        RecomputeDateHeaders();
        TelegramChannelStatus = string.Empty;
        _ = LoadTgPreviewsAsync([row], generation);
        OnPropertyChanged(nameof(CanAddTelegramFiles));

        // Keep the reader's scroll position: the view auto-scrolls only when it was already
        // close to the bottom when this new message arrived.
        if (_tgScreen == TgScreen.Chat) TgIncomingMessageAppended?.Invoke();
    }

    public string TelegramChannelTitle => _channelChat?.Title ?? string.Empty;
    public string? TgChatAvatarPath => _channelChat?.AvatarPath;
    public bool TgChatHasAvatar => !string.IsNullOrEmpty(TgChatAvatarPath);
    public bool TgChatNoAvatar => !TgChatHasAvatar;
    public string TgChatInitial => _channelChat?.Initial ?? "?";
    public string TgChatSubtitle => _channelChat?.Kind ?? string.Empty;
    public bool IsTelegramChannelLoading => _chatLoading;
    public bool HasMoreOlderMessages => _chatHasOlder && !_chatLoading;
    public string TelegramChannelStatus { get => _chatStatus; private set { if (_chatStatus == value) return; _chatStatus = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasTelegramChannelStatus)); } }
    public bool HasTelegramChannelStatus => !string.IsNullOrWhiteSpace(_chatStatus);
    public string TelegramCompose { get => _telegramCompose; set { if (_telegramCompose == value) return; _telegramCompose = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(CanSendTelegramText)); OnPropertyChanged(nameof(CanSubmitTelegramText)); } }
    public bool CanSendTelegramText => _telegramCompose.Trim().Length > 0;
    public bool IsTelegramSendInProgress => _channelChat is { } chat && _sendingTelegramChats.Contains(chat.Id);
    public bool CanSubmitTelegramText => CanSendTelegramText && !IsTelegramSendInProgress;

    // ---- selection ----
    public int TgSelectedCount => TelegramChannelFiles.Count(r => r.IsSelected);
    public bool IsTgSelecting => TgSelectedCount > 0;
    public string TgSelectionLabel => TgSelectedCount.ToString();
    public bool CanTgReply => TgSelectedCount == 1;
    /// <summary>Downloadable files (video, audio, documents …) among the selected messages; text and photos are not offered.</summary>
    public bool CanTgDownloadSelected => IsTgSelecting && TelegramChannelFiles.Any(r => r.IsSelected && r.CanDownloadFile);

    public void DownloadSelectedTelegramFiles()
    {
        foreach (var row in TelegramChannelFiles.Where(r => r.IsSelected && r.CanDownloadFile).OrderBy(r => r.MessageId).ToList())
            _ = DownloadTelegramFileAsync(row);
        ClearTgSelection();
    }

    // ---- writing in a full page ----
    private bool _tgComposeExpanded;
    public bool IsTgComposeExpanded { get => _tgComposeExpanded; set { if (_tgComposeExpanded == value) return; _tgComposeExpanded = value; OnPropertyChanged(); } }

    // ---- confirm removing a finished download (shown inside the row) ----
    private TelegramDownloadRow? _pendingTgDelete;
    public bool IsTgFileDeletePopupVisible => _pendingTgDelete is not null;
    public string TgFileDeletePopupMessage => _pendingTgDelete is null ? string.Empty
        : $"Delete “{_pendingTgDelete.DisplayName}”? Anything already saved stays on your phone.";
    public void AskRemoveTelegramDownload(TelegramDownloadRow row)
    {
        row.IsConfirmingRemove = true;
        _pendingTgDelete = row;
        OnPropertyChanged(nameof(IsTgFileDeletePopupVisible));
        OnPropertyChanged(nameof(TgFileDeletePopupMessage));
    }
    public void CancelRemoveTelegramDownload(TelegramDownloadRow row)
    {
        row.IsConfirmingRemove = false;
        if (ReferenceEquals(_pendingTgDelete, row)) _pendingTgDelete = null;
        OnPropertyChanged(nameof(IsTgFileDeletePopupVisible));
    }
    public void ConfirmRemoveTelegramDownload(TelegramDownloadRow row)
    {
        if (ReferenceEquals(_pendingTgDelete, row)) _pendingTgDelete = null;
        OnPropertyChanged(nameof(IsTgFileDeletePopupVisible));
        row.IsConfirmingRemove = false;
        RemoveTelegramDownload(row);
    }
    public void CancelPendingTelegramDelete() { if (_pendingTgDelete is { } r) CancelRemoveTelegramDownload(r); }
    public void ConfirmPendingTelegramDelete() { if (_pendingTgDelete is { } r) ConfirmRemoveTelegramDownload(r); }

    public bool CanTgDelete => IsTgSelecting && TelegramChannelFiles.Where(r => r.IsSelected).All(r => r.Outgoing && r.MessageId > 0);
    public bool CanAddTelegramFiles => !_chatLoading && TelegramChannelFiles.Any(r => r.IsSelected && r.IsImportable);
    public bool CanTgImportAsOne => TelegramChannelFiles.Count(r => r.IsSelected && r.IsImportable) > 1;
    public bool ShowTgChatHeader => IsTgChatScreen && !IsTgSelecting;
    public bool ShowTgSelectionHeader => IsTgChatScreen && IsTgSelecting;
    public bool HasTgReply => _replyTo is not null;
    public string TgReplyTitle => _replyTo is null ? string.Empty : _replyTo.Outgoing ? "You" : string.IsNullOrEmpty(_replyTo.Message.Sender) ? TelegramChannelTitle : _replyTo.Message.Sender;
    public string TgReplyText => _replyTo is null ? string.Empty : ReplySummary(_replyTo);

    private static string ReplySummary(TelegramMessageRow r)
        => r.HasText ? r.Text : r.IsFile ? r.FileName : r.IsPhoto ? "Photo" : "Message";

    private void RaiseTgSelection()
    {
        var on = IsTgSelecting;
        foreach (var r in TelegramChannelFiles) r.SelectMode = on;
        OnPropertyChanged(nameof(TgSelectedCount)); OnPropertyChanged(nameof(IsTgSelecting)); OnPropertyChanged(nameof(TgSelectionLabel));
        OnPropertyChanged(nameof(CanTgReply)); OnPropertyChanged(nameof(CanTgDelete)); OnPropertyChanged(nameof(CanAddTelegramFiles));
        OnPropertyChanged(nameof(CanTgImportAsOne)); OnPropertyChanged(nameof(CanTgDownloadSelected)); OnPropertyChanged(nameof(ShowTgChatHeader)); OnPropertyChanged(nameof(ShowTgSelectionHeader));
    }

    public void ToggleTgSelect(TelegramMessageRow row)
    {
        row.IsSelected = !row.IsSelected;
        if (row.IsSelected) row.SelectionOrder = ++_tgSelectionCounter;
        RaiseTgSelection();
    }

    public void ClearTgSelection()
    {
        foreach (var r in TelegramChannelFiles) r.IsSelected = false;
        _tgSelectionCounter = 0;
        RaiseTgSelection();
    }

    public void SelectAllTgMessages()
    {
        foreach (var r in TelegramChannelFiles.Where(r => !r.IsSelected)) { r.IsSelected = true; r.SelectionOrder = ++_tgSelectionCounter; }
        RaiseTgSelection();
    }

    public string TgSelectedText() => string.Join("\n\n", TelegramChannelFiles.Where(r => r.IsSelected).OrderBy(r => r.MessageId)
        .Select(r => r.HasText ? r.Text : r.IsFile ? r.FileName : string.Empty).Where(t => t.Length > 0));

    // ---- opening and paging ----

    public async Task OpenTelegramChannelAsync(TelegramChatItem chat, TelegramFileHitRow? focusedHit = null)
    {
        if (_telegramCatalogue is null) return;
        _channelChat = chat;
        OnPropertyChanged(nameof(IsTelegramSendInProgress)); OnPropertyChanged(nameof(CanSubmitTelegramText));
        _tgChatReturn = _tgScreen is TgScreen.Archive ? TgScreen.Archive : TgScreen.Chats;
        _tgScreen = TgScreen.Chat;
        _channelGeneration++;
        AttachTelegramLiveUpdates();
        _replyTo = null;
        FocusedTelegramSearchHit = focusedHit;
        TelegramChannelFiles.Clear();
        _chatOldestId = focusedHit is { MessageId: > 0 } ? focusedHit.MessageId + 8 : 0;
        _chatHasOlder = true;
        _chatLoading = false;
        TelegramChannelStatus = string.Empty;
        TelegramCompose = string.Empty;
        OnPropertyChanged(nameof(TelegramChannelTitle)); OnPropertyChanged(nameof(TgChatAvatarPath)); OnPropertyChanged(nameof(TgChatHasAvatar));
        OnPropertyChanged(nameof(TgChatNoAvatar)); OnPropertyChanged(nameof(TgChatInitial)); OnPropertyChanged(nameof(TgChatSubtitle));
        OnPropertyChanged(nameof(HasTgReply)); OnPropertyChanged(nameof(TgReplyTitle)); OnPropertyChanged(nameof(TgReplyText));
        RaiseTgSelection();
        RaiseTgScreen();
        RaiseNavigationState();
        if (focusedHit is { MessageId: > 0 })
        {
            var openGeneration = _channelGeneration;
            _chatLoading = true;
            OnPropertyChanged(nameof(IsTelegramChannelLoading));
            TelegramChannelStatus = "Loading message context…";
            try
            {
                var page = await Task.Run(() => _telegramCatalogue.LoadChatMessagesAroundAsync(
                    chat.Id, chat.Title, chat.Kind, focusedHit.MessageId, 8, 8));
                if (_channelGeneration != openGeneration || _channelChat?.Id != chat.Id) return;

                _chatHasOlder = page.Messages.Count >= 17;
                _chatOldestId = page.Messages.Count > 0 ? page.Messages.Min(message => message.Id) : focusedHit.MessageId;
                var group = chat.Kind is not ("Chat" or "Saved Messages" or "Bot");
                foreach (var message in page.Messages.OrderBy(message => message.Id))
                {
                    var row = new TelegramMessageRow(message, group, ReplyTextFor(message, page.Messages),
                        ReplyTitleFor(message, page.Messages), message.Id == focusedHit.MessageId)
                    {
                        SelectMode = IsTgSelecting
                    };
                    TelegramChannelFiles.Add(row);
                }
                RecomputeDateHeaders();
                TelegramChannelStatus = TelegramChannelFiles.Count == 0
                    ? "The matching message is no longer available."
                    : TelegramChannelFiles.Any(row => row.IsSearchMatch)
                        ? string.Empty
                        : "The matching message could not be loaded; showing nearby channel messages.";
                _ = LoadTgPreviewsAsync(TelegramChannelFiles.ToList(), openGeneration);
                OnPropertyChanged(nameof(HasMoreOlderMessages));
                OnPropertyChanged(nameof(CanAddTelegramFiles));
                if (TelegramChannelFiles.Count > 0) TgScrollToBottomRequested?.Invoke();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (_channelGeneration == openGeneration)
                    TelegramChannelStatus = TelegramErrorMessages.Describe(ex.Message);
            }
            finally
            {
                if (_channelGeneration == openGeneration)
                {
                    _chatLoading = false;
                    OnPropertyChanged(nameof(IsTelegramChannelLoading));
                    OnPropertyChanged(nameof(HasMoreOlderMessages));
                }
            }
        }
        else
        {
            var added = await LoadOlderTelegramAsync();
            if (added > 0) TgScrollToBottomRequested?.Invoke();
        }
    }

    /// <summary>Loads the next older page above what is shown. Returns how many messages were added.</summary>
    public async Task<int> LoadOlderTelegramAsync()
    {
        if (_telegramCatalogue is null || _channelChat is not { } chat || _chatLoading || !_chatHasOlder) return 0;
        var generation = _channelGeneration;
        _chatLoading = true;
        OnPropertyChanged(nameof(IsTelegramChannelLoading));
        if (TelegramChannelFiles.Count == 0) TelegramChannelStatus = "Loading…";
        try
        {
            var page = await Task.Run(() => _telegramCatalogue.LoadChatMessagesBackwardAsync(chat.Id, chat.Title, chat.Kind, _chatOldestId, ChatPage));
            if (generation != _channelGeneration) return 0;
            _chatHasOlder = page.Read >= ChatPage && page.Messages.Count > 0;
            if (page.Messages.Count > 0) _chatOldestId = page.Messages.Min(m => m.Id);
            var group = chat.Kind != "Chat" && chat.Kind != "Saved Messages" && chat.Kind != "Bot";
            var existing = TelegramChannelFiles.Select(r => r.MessageId).ToHashSet();
            var added = new List<TelegramMessageRow>();
            var insertAt = 0;
            foreach (var message in page.Messages.OrderBy(m => m.Id))
            {
                if (existing.Contains(message.Id)) continue;
                var row = new TelegramMessageRow(message, group, ReplyTextFor(message, page.Messages), ReplyTitleFor(message, page.Messages)) { SelectMode = IsTgSelecting };
                TelegramChannelFiles.Insert(insertAt++, row);
                added.Add(row);
            }
            RecomputeDateHeaders();
            TelegramChannelStatus = TelegramChannelFiles.Count == 0 ? "No messages here yet." : string.Empty;
            _ = LoadTgPreviewsAsync(added, generation);
            return added.Count;
        }
        catch (TelegramFloodWaitException flood)
        {
            TelegramChannelStatus = $"Telegram asked to wait {flood.Seconds} seconds. Scroll again shortly.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TelegramChannelStatus = TelegramErrorMessages.Describe(ex.Message);
        }
        finally
        {
            if (generation == _channelGeneration) { _chatLoading = false; OnPropertyChanged(nameof(IsTelegramChannelLoading)); OnPropertyChanged(nameof(HasMoreOlderMessages)); OnPropertyChanged(nameof(CanAddTelegramFiles)); }
        }
        return 0;
    }

    private string ReplyTextFor(TelegramChatMessage message, IReadOnlyList<TelegramChatMessage> page)
    {
        if (message.ReplyToId <= 0) return string.Empty;
        var target = page.FirstOrDefault(m => m.Id == message.ReplyToId);
        if (target is null)
        {
            var row = TelegramChannelFiles.FirstOrDefault(r => r.MessageId == message.ReplyToId);
            return row is null ? "Message" : ReplySummary(row);
        }
        return !string.IsNullOrWhiteSpace(target.Text) ? target.Text : target.File is not null ? target.File.FileName : target.IsPhoto ? "Photo" : "Message";
    }

    private string ReplyTitleFor(TelegramChatMessage message, IReadOnlyList<TelegramChatMessage> page)
    {
        if (message.ReplyToId <= 0) return string.Empty;
        var target = page.FirstOrDefault(item => item.Id == message.ReplyToId);
        if (target is not null) return ReplyTitleFor(target);

        var loaded = TelegramChannelFiles.FirstOrDefault(row => row.MessageId == message.ReplyToId);
        return loaded is null ? "Reply" : ReplyTitleFor(loaded);
    }

    private string ReplyTitleFor(TelegramChatMessage message)
    {
        if (message.Outgoing) return "You";
        return !string.IsNullOrWhiteSpace(message.Sender)
            ? message.Sender
            : TelegramChannelTitle;
    }

    private string ReplyTitleFor(TelegramMessageRow row) => ReplyTitleFor(row.Message);

    private void RefreshReplyPreviews()
    {
        var loaded = new Dictionary<long, TelegramMessageRow>();
        foreach (var row in TelegramChannelFiles)
            if (row.MessageId > 0)
                loaded[row.MessageId] = row;

        foreach (var row in TelegramChannelFiles)
        {
            var replyToId = row.Message.ReplyToId;
            if (replyToId <= 0 || !loaded.TryGetValue(replyToId, out var target)) continue;
            row.SetReplyPreview(ReplyTitleFor(target), ReplySummary(target));
        }
    }

    private void RecomputeDateHeaders()
    {
        string? last = null;
        for (var index = 0; index < TelegramChannelFiles.Count; index++)
        {
            var row = TelegramChannelFiles[index];
            row.ShowDate = row.SortKeyDay != last;
            last = row.SortKeyDay;

            var groupedWithPrevious = index > 0 && CanGroupTelegramMessages(TelegramChannelFiles[index - 1], row);
            var groupedWithNext = index + 1 < TelegramChannelFiles.Count
                && CanGroupTelegramMessages(row, TelegramChannelFiles[index + 1]);
            row.SetGrouping(groupedWithPrevious, groupedWithNext);
        }

        // A reply can reference a message outside the current page. Resolve it again after history is inserted.
        RefreshReplyPreviews();
    }

    private static bool CanGroupTelegramMessages(TelegramMessageRow previous, TelegramMessageRow next)
    {
        if (previous.Outgoing != next.Outgoing || previous.SortKeyDay != next.SortKeyDay)
            return false;

        var gap = (next.Message.Date - previous.Message.Date).Duration();
        if (gap > TimeSpan.FromMinutes(5))
            return false;

        // In a group/channel the sender is distinct; if TDLib could not resolve it,
        // leave the messages visually separate rather than merging different authors.
        if (!previous.Outgoing && previous.ShowsSenderInThisChat)
        {
            if (string.IsNullOrWhiteSpace(previous.Message.Sender) || string.IsNullOrWhiteSpace(next.Message.Sender))
                return false;
            return string.Equals(previous.Message.Sender, next.Message.Sender, StringComparison.Ordinal);
        }

        // In a private chat, both incoming messages are from the same conversation partner;
        // outgoing messages are always from the signed-in user.
        return true;
    }

    /// <summary>Photos and file covers only: small previews, never the files themselves.</summary>
    private async Task LoadTgPreviewsAsync(IReadOnlyList<TelegramMessageRow> rows, int generation)
    {
        if (_telegramCatalogue is null || _channelChat is not { } chat) return;
        var dir = Path.Combine(TelegramAvatarDirectory, "previews");
        try
        {
            foreach (var row in rows.Where(r => r.NeedsPreview).Reverse())
            {
                if (generation != _channelGeneration) return;
                var path = await Task.Run(() => _telegramCatalogue.GetMessagePreviewAsync(chat.Id, row.MessageId, dir));
                if (path is not null && generation == _channelGeneration) row.PreviewPath = path;
            }
        }
        catch (Exception) { }
    }

    // ---- sending, reply, delete, forward ----

    public async Task SendTelegramTextAsync()
    {
        var text = _telegramCompose.Trim();
        if (_telegramCatalogue is null || _channelChat is not { } chat || text.Length == 0
            || _sendingTelegramChats.Contains(chat.Id))
            return;

        var catalogue = _telegramCatalogue;
        var generation = _channelGeneration;
        var reply = _replyTo;
        var replyId = reply?.MessageId ?? 0;
        _sendingTelegramChats.Add(chat.Id);
        OnPropertyChanged(nameof(IsTelegramSendInProgress));
        OnPropertyChanged(nameof(CanSubmitTelegramText));

        TelegramCompose = string.Empty;
        ClearTgReply();

        // Show the bubble immediately. A failed send removes it and restores its text.
        var message = new TelegramChatMessage(--_localMessageId, DateTimeOffset.Now, true,
            string.Empty, text, null, replyId);
        var row = new TelegramMessageRow(message, false,
            reply is null ? string.Empty : ReplySummary(reply),
            reply is null ? string.Empty : ReplyTitleFor(reply))
        {
            SelectMode = IsTgSelecting
        };
        row.SetDeliveryStatus("Sending…");
        TelegramChannelFiles.Add(row);
        RecomputeDateHeaders();
        TgScrollToBottomRequested?.Invoke();

        try
        {
            await Task.Run(() => catalogue.SendTextAsync(chat.Id, text, replyId));
            if (generation == _channelGeneration && _channelChat?.Id == chat.Id
                && TelegramChannelFiles.Contains(row))
            {
                row.SetDeliveryStatus("Sent");
                TelegramChannelStatus = string.Empty;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (generation == _channelGeneration && _channelChat?.Id == chat.Id)
            {
                TelegramChannelFiles.Remove(row);
                RecomputeDateHeaders();

                // Preserve any text typed while this send was in flight.
                TelegramCompose = string.IsNullOrWhiteSpace(_telegramCompose)
                    ? text
                    : text + Environment.NewLine + _telegramCompose;

                if (reply is not null && TelegramChannelFiles.Contains(reply) && _replyTo is null)
                {
                    _replyTo = reply;
                    OnPropertyChanged(nameof(HasTgReply));
                    OnPropertyChanged(nameof(TgReplyTitle));
                    OnPropertyChanged(nameof(TgReplyText));
                }
                TelegramChannelStatus = TelegramErrorMessages.Describe(ex.Message);
            }
        }
        finally
        {
            _sendingTelegramChats.Remove(chat.Id);
            if (_channelChat?.Id == chat.Id)
            {
                OnPropertyChanged(nameof(IsTelegramSendInProgress));
                OnPropertyChanged(nameof(CanSubmitTelegramText));
            }
        }
    }

    public void StartTgReply()
    {
        var row = TelegramChannelFiles.FirstOrDefault(r => r.IsSelected);
        if (row is null || row.MessageId <= 0) return;
        _replyTo = row;
        ClearTgSelection();
        OnPropertyChanged(nameof(HasTgReply)); OnPropertyChanged(nameof(TgReplyTitle)); OnPropertyChanged(nameof(TgReplyText));
    }

    public void ClearTgReply()
    {
        _replyTo = null;
        OnPropertyChanged(nameof(HasTgReply)); OnPropertyChanged(nameof(TgReplyTitle)); OnPropertyChanged(nameof(TgReplyText));
    }

    public async Task DeleteTgSelectedAsync()
    {
        if (_telegramCatalogue is null || _channelChat is not { } chat || !CanTgDelete) return;
        var rows = TelegramChannelFiles.Where(r => r.IsSelected).ToList();
        try
        {
            await Task.Run(() => _telegramCatalogue.DeleteMessagesAsync(chat.Id, rows.Select(r => r.MessageId).ToList()));
            foreach (var r in rows) TelegramChannelFiles.Remove(r);
            RecomputeDateHeaders();
            RaiseTgSelection();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TelegramChannelStatus = TelegramErrorMessages.Describe(ex.Message);
        }
    }

    public ObservableCollection<TelegramChatItem> TgForwardTargets { get; } = [];

    public void StartTgForward()
    {
        _forwardIds = TelegramChannelFiles.Where(r => r.IsSelected && r.MessageId > 0).OrderBy(r => r.MessageId).Select(r => r.MessageId).ToList();
        if (_forwardIds.Count == 0) return;
        TgForwardTargets.Clear();
        foreach (var c in _tgAllMain.Where(c => c.CanPost || c.Kind is "Chat" or "Bot")) TgForwardTargets.Add(c);
        _tgScreen = TgScreen.Forward;
        RaiseTgScreen();
    }

    public async Task ForwardTgToAsync(TelegramChatItem target)
    {
        if (_telegramCatalogue is null || _channelChat is not { } chat || _forwardIds.Count == 0) return;
        _tgScreen = TgScreen.Chat;
        RaiseTgScreen();
        try
        {
            await Task.Run(() => _telegramCatalogue.ForwardMessagesAsync(chat.Id, _forwardIds, target.Id));
            ClearTgSelection();
            TelegramChannelStatus = $"Forwarded to {target.Title}.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TelegramChannelStatus = TelegramErrorMessages.Describe(ex.Message);
        }
    }

    /// <summary>Adds the selected audio / zip messages to the library: all as one audiobook, or each as its own.</summary>
    public async Task AddTelegramFilesAsync(bool asOneBook)
    {
        if (_telegramCatalogue is null || _channelChat is null || !CanAddTelegramFiles) return;
        var ids = TelegramChannelFiles.Where(f => f.IsSelected && f.IsImportable).OrderBy(f => f.SelectionOrder).Select(f => f.MessageId).ToList();
        var chatId = _channelChat.Id;
        _chatLoading = true;
        OnPropertyChanged(nameof(IsTelegramChannelLoading));
        try
        {
            var added = await Task.Run(() => _telegramCatalogue.AddFilesAsync(chatId, ids, asOneBook));
            try { await CreateReconciler().RunAsync(CancellationToken.None, [AudiobookSource.Telegram]); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
            await ReloadAsync();
            TelegramScanStatus = added == 1 ? "Added 1 audiobook to your Telegram library." : $"Added {added} audiobooks to your Telegram library.";
            RaiseTelegramScanState();
            ClearTgSelection();
            TelegramChannelStatus = TelegramScanStatus;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TelegramChannelStatus = TelegramErrorMessages.Describe(ex.Message);
        }
        finally { _chatLoading = false; OnPropertyChanged(nameof(IsTelegramChannelLoading)); OnPropertyChanged(nameof(CanAddTelegramFiles)); }
    }

    /// <summary>Adds files chosen in the Telegram X add-on (by chat and message id) to the Telegram library.</summary>
    public async Task AddTelegramFilesFromAddonAsync(long chatId, IReadOnlyList<long> messageIds, bool asOneBook)
    {
        if (_telegramCatalogue is null)
        {
            TelegramScanStatus = "Sign in to Telegram in Account first, then pick the files again.";
            RaiseTelegramScanState();
            return;
        }
        TelegramScanStatus = "Adding the files you picked in Telegram X…";
        RaiseTelegramScanState();
        try
        {
            var added = await Task.Run(() => _telegramCatalogue.AddFilesFromChatAsync(chatId, messageIds, asOneBook));
            try { await CreateReconciler().RunAsync(CancellationToken.None, [AudiobookSource.Telegram]); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
            await ReloadAsync();
            TelegramScanStatus = added == 0
                ? "No audio files were found in that selection."
                : added == 1 ? "Added 1 audiobook to your Telegram library." : $"Added {added} audiobooks to your Telegram library.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TelegramScanStatus = TelegramErrorMessages.DescribeUpload(ex);
        }
        RaiseTelegramScanState();
    }

    // ---- delete confirmation -------------------------------------------------------------------------------
    private bool _tgDeleteConfirm;
    public bool IsTgDeleteConfirmVisible { get => _tgDeleteConfirm; private set { if (_tgDeleteConfirm == value) return; _tgDeleteConfirm = value; OnPropertyChanged(); } }
    public string TgDeleteConfirmText => TgSelectedCount == 1 ? "Delete this message for everyone?" : $"Delete {TgSelectedCount} messages for everyone?";
    public void AskTgDelete() { if (!CanTgDelete) return; OnPropertyChanged(nameof(TgDeleteConfirmText)); IsTgDeleteConfirmVisible = true; }
    public void CancelTgDelete() => IsTgDeleteConfirmVisible = false;
    public async Task ConfirmTgDeleteAsync() { IsTgDeleteConfirmVisible = false; await DeleteTgSelectedAsync(); }

    // ---- send files from the chat ----------------------------------------------------------------------------
    /// <summary>Sends picked files to the open chat as ordinary attachments; progress and result show as a notification.</summary>
    public Task SendTelegramFilesAsync(IReadOnlyList<string> paths, bool deleteAfter)
    {
        if (TelegramUploader is not { } uploader || _channelChat is not { } chat || paths.Count == 0) return Task.CompletedTask;
        var id = ++_uploadNotificationCounter;
        var title = paths.Count == 1 ? System.IO.Path.GetFileName(paths[0]) : $"{paths.Count} files";
        var destination = chat.Title;
        var notify = Views.MainView.PlatformUploadNotificationAction;
        var request = new TelegramUploadRequest(title, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, null, paths) { PlainFile = true };
        notify?.Invoke(id, title, $"Sending to {destination}…", true);
        _ = Task.Run(async () =>
        {
            try
            {
                await uploader.UploadAsync(chat.Id, request, new DirectProgress(text => notify?.Invoke(id, title, text, true)), CancellationToken.None);
                notify?.Invoke(id, title, $"Sent to {destination}.", false);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("Telegram send failed: " + ex.GetType().Name + ": " + ex.Message);
                notify?.Invoke(id, title, "Send failed: " + TelegramErrorMessages.DescribeUpload(ex), false);
            }
            finally
            {
                if (deleteAfter) foreach (var p in paths) { try { System.IO.File.Delete(p); } catch (Exception) { } }
            }
        });
        return Task.CompletedTask;
    }

    // ---- download any file straight to the phone -----------------------------------------------------------------
    public System.Collections.ObjectModel.ObservableCollection<TelegramDownloadRow> TelegramDownloads { get; } = [];
    public bool HasTelegramDownloads => TelegramDownloads.Count > 0;

    /// <summary>Set by the view: copies a finished file into the selected download folder (Telegram sub-folder) and returns its uri.</summary>
    public Func<string, string, string, Task<string?>>? SaveTelegramFileFunc { get; set; }

    /// <summary>Queues a direct download from the chat. Nothing is added to the audiobook library.</summary>
    public Task DownloadTelegramFileAsync(TelegramMessageRow row)
    {
        if (TelegramUploader is not ITelegramFileSource || row.Message.File is not { IsProtected: false } file) return Task.CompletedTask;
        var existing = TelegramDownloads.FirstOrDefault(d => d.MessageId == row.MessageId && d.File.ChatId == file.ChatId);
        if (existing is not null)
        {
            if (existing.CanResume) StartTelegramDownload(existing);
            return Task.CompletedTask;
        }
        var name = string.IsNullOrWhiteSpace(file.FileName) ? $"telegram-{row.MessageId}" : System.IO.Path.GetFileName(file.FileName);
        var item = new TelegramDownloadRow(row.MessageId, file, name, ++_uploadNotificationCounter, row.HasText ? row.Text : string.Empty);
        item.CoverPath = row.PreviewPath;
        row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(TelegramMessageRow.PreviewPath)) OnUi(() => item.CoverPath = row.PreviewPath); };
        TelegramDownloads.Add(item);
        HookNotificationActions();
        OnPropertyChanged(nameof(HasTelegramDownloads));
        SaveTelegramDownloads();
        StartTelegramDownload(item);
        return Task.CompletedTask;
    }

    public void PauseTelegramDownload(TelegramDownloadRow row)
    {
        if (!row.CanPause) return;
        row.State = TelegramDownloadState.Paused;
        row.Speed = string.Empty;
        try { row.Cts?.Cancel(); } catch (ObjectDisposedException) { }
        TelegramDownloadNotify(row, "Paused", false);
        SaveTelegramDownloads();
    }

    public void ResumeTelegramDownload(TelegramDownloadRow row)
    {
        if (row.CanResume) StartTelegramDownload(row);
    }

    public void RemoveTelegramDownload(TelegramDownloadRow row)
    {
        try { row.Cts?.Cancel(); } catch (ObjectDisposedException) { }
        TelegramDownloads.Remove(row);
        OnPropertyChanged(nameof(HasTelegramDownloads));
        Views.MainView.PlatformCancelNotificationAction?.Invoke(row.NotificationId);
        SaveTelegramDownloads();
    }

    private void TelegramDownloadNotify(TelegramDownloadRow row, string text, bool ongoing)
    {
        var notify = Views.MainView.PlatformDownloadNotificationAction ?? ((i, t, x, o, _, _) => Views.MainView.PlatformUploadNotificationAction?.Invoke(i, t, x, o));
        notify(row.NotificationId, row.DisplayName, text, ongoing, ongoing ? null : row.SavedUri, string.IsNullOrWhiteSpace(row.File.MimeType) ? "*/*" : row.File.MimeType);
    }

    private void StartTelegramDownload(TelegramDownloadRow row)
    {
        if (TelegramUploader is not ITelegramFileSource files) return;
        var cts = new CancellationTokenSource();
        row.Cts = cts;
        row.Error = string.Empty;
        row.State = TelegramDownloadState.Downloading;
        TelegramDownloadNotify(row, "Downloading… 0%", true);
        var file = row.File;
        var work = BackgroundWork.Begin("telegram download");
        _ = Task.Run(async () =>
        {
            string temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vorath-dl-" + Guid.NewGuid().ToString("N") + System.IO.Path.GetExtension(row.Name));
            try
            {
                var lastPercent = -1;
                var started = System.Diagnostics.Stopwatch.StartNew();
                var lastTick = 0L;
                var lastBytes = 0L;
                var progress = new DirectProgressLong(done =>
                {
                    var now = started.ElapsedMilliseconds;
                    var speed = string.Empty;
                    if (now - lastTick >= 1000)
                    {
                        speed = $"{(done - lastBytes) / 1024d / 1024d / Math.Max(0.001, (now - lastTick) / 1000d):0.0} MB/s";
                        lastTick = now; lastBytes = done;
                    }
                    if (row.State != TelegramDownloadState.Downloading) return;
                    var percent = file.SizeBytes > 0 ? (int)Math.Min(99, done * 100 / file.SizeBytes) : 0;
                    OnUi(() =>
                    {
                        row.BytesDone = done;
                        if (speed.Length > 0) row.Speed = speed;
                    });
                    if (percent == lastPercent) return;
                    lastPercent = percent;
                    TelegramDownloadNotify(row, $"Downloading… {percent}%", true);
                });
                var cached = await files.DownloadToCacheAsync(file, progress, cts.Token);
                if (cached is not null) { temp = cached; }
                else
                {
                    await using var output = new System.IO.FileStream(temp, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.None, 256 * 1024, true);
                    await files.DownloadAsync(file, output, 0, progress, cts.Token);
                }
                OnUi(() => row.State = TelegramDownloadState.Saving);
                var mime = string.IsNullOrWhiteSpace(file.MimeType) ? "application/octet-stream" : file.MimeType;
                var save = SaveTelegramFileFunc;
                var saved = save is null ? null : await save(temp, row.Name, mime);
                saved ??= Views.MainView.PlatformSaveToDownloadsFunc?.Invoke(temp, row.Name, mime);
                if (saved is null) throw new System.IO.IOException("The file could not be saved. Choose a download folder in Settings.");
                row.SavedUri = saved;
                OnUi(() => { row.BytesDone = file.SizeBytes; row.State = TelegramDownloadState.Done; SaveTelegramDownloads(); });
                TelegramDownloadNotify(row, "Saved to the Telegram folder. Tap to open.", false);
            }
            catch (OperationCanceledException)
            {
                // Pause or remove: the row already shows its state.
            }
            catch (Exception ex)
            {
                var reason = TelegramErrorMessages.Describe(ex.Message);
                DiagnosticLog.Write("Telegram download failed: " + ex.GetType().Name + ": " + ex.Message);
                OnUi(() => { row.Error = reason; row.State = TelegramDownloadState.Failed; SaveTelegramDownloads(); });
                TelegramDownloadNotify(row, "Download failed: " + reason, false);
            }
            finally
            {
                try { System.IO.File.Delete(temp); } catch (Exception) { }
                work.Dispose();
            }
        });
    }
}

internal sealed class DirectProgressLong(Action<long> report) : IProgress<long>
{
    public void Report(long value) => report(value);
}
