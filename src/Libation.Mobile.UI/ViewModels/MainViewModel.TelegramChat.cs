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
    private long _localMessageId;
    private string _telegramCompose = string.Empty;
    private List<long> _forwardIds = [];
    private int _tgSelectionCounter;

    public event Action? TgScrollToBottomRequested;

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
    public string TelegramCompose { get => _telegramCompose; set { if (_telegramCompose == value) return; _telegramCompose = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(CanSendTelegramText)); } }
    public bool CanSendTelegramText => _telegramCompose.Trim().Length > 0;

    // ---- selection ----
    public int TgSelectedCount => TelegramChannelFiles.Count(r => r.IsSelected);
    public bool IsTgSelecting => TgSelectedCount > 0;
    public string TgSelectionLabel => TgSelectedCount.ToString();
    public bool CanTgReply => TgSelectedCount == 1;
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
        OnPropertyChanged(nameof(CanTgImportAsOne)); OnPropertyChanged(nameof(ShowTgChatHeader)); OnPropertyChanged(nameof(ShowTgSelectionHeader));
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
        _tgChatReturn = _tgScreen is TgScreen.Archive ? TgScreen.Archive : TgScreen.Chats;
        _tgScreen = TgScreen.Chat;
        _channelGeneration++;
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
        var added = await LoadOlderTelegramAsync();
        if (added > 0) TgScrollToBottomRequested?.Invoke();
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
                var row = new TelegramMessageRow(message, group, ReplyTextFor(message, page.Messages)) { SelectMode = IsTgSelecting };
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

    private void RecomputeDateHeaders()
    {
        string? last = null;
        foreach (var row in TelegramChannelFiles)
        {
            row.ShowDate = row.SortKeyDay != last;
            last = row.SortKeyDay;
        }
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
        if (_telegramCatalogue is null || _channelChat is not { } chat || text.Length == 0) return;
        var reply = _replyTo;
        TelegramCompose = string.Empty;
        ClearTgReply();
        try
        {
            await Task.Run(() => _telegramCatalogue.SendTextAsync(chat.Id, text, reply?.MessageId ?? 0));
            var message = new TelegramChatMessage(--_localMessageId, DateTimeOffset.Now, true, string.Empty, text, null, reply?.MessageId ?? 0);
            TelegramChannelFiles.Add(new TelegramMessageRow(message, false, reply is null ? string.Empty : ReplySummary(reply)) { SelectMode = IsTgSelecting });
            RecomputeDateHeaders();
            TgScrollToBottomRequested?.Invoke();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TelegramCompose = text;
            TelegramChannelStatus = TelegramErrorMessages.Describe(ex.Message);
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
            catch (Exception ex) { notify?.Invoke(id, title, "Send failed: " + TelegramErrorMessages.DescribeUpload(ex), false); }
            finally
            {
                if (deleteAfter) foreach (var p in paths) { try { System.IO.File.Delete(p); } catch (Exception) { } }
            }
        });
        return Task.CompletedTask;
    }

    // ---- download any file straight to the phone -----------------------------------------------------------------
    private readonly HashSet<long> _tgDownloading = [];

    /// <summary>Downloads one chat file to the Downloads folder only. Nothing is added to the audiobook library.</summary>
    public Task DownloadTelegramFileAsync(TelegramMessageRow row)
    {
        if (TelegramUploader is not ITelegramFileSource files || row.Message.File is not { IsProtected: false } file) return Task.CompletedTask;
        if (!_tgDownloading.Add(row.MessageId)) return Task.CompletedTask;
        var id = ++_uploadNotificationCounter;
        var name = string.IsNullOrWhiteSpace(file.FileName) ? $"telegram-{row.MessageId}" : System.IO.Path.GetFileName(file.FileName);
        var notify = Views.MainView.PlatformDownloadNotificationAction ?? ((i, t, x, o, _, _) => Views.MainView.PlatformUploadNotificationAction?.Invoke(i, t, x, o));
        var save = Views.MainView.PlatformSaveToDownloadsFunc;
        notify(id, name, "Downloading… 0%", true, null, null);
        _ = Task.Run(async () =>
        {
            var temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vorath-dl-" + Guid.NewGuid().ToString("N"));
            try
            {
                var lastPercent = -1;
                var progress = new DirectProgressLong(done =>
                {
                    var percent = file.SizeBytes > 0 ? (int)Math.Min(99, done * 100 / file.SizeBytes) : 0;
                    if (percent == lastPercent) return;
                    lastPercent = percent;
                    notify(id, name, $"Downloading… {percent}%", true, null, null);
                });
                await using (var output = new System.IO.FileStream(temp, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.None, 256 * 1024, true))
                    await files.DownloadAsync(file, output, 0, progress, CancellationToken.None);
                var saved = save?.Invoke(temp, name, string.IsNullOrWhiteSpace(file.MimeType) ? "application/octet-stream" : file.MimeType);
                notify(id, name, saved is null ? "Download finished, but it could not be saved to Downloads." : "Saved to Downloads. Tap to open.", false,
                    saved, string.IsNullOrWhiteSpace(file.MimeType) ? "*/*" : file.MimeType);
            }
            catch (Exception ex) { notify(id, name, "Download failed: " + TelegramErrorMessages.Describe(ex.Message), false, null, null); }
            finally
            {
                try { System.IO.File.Delete(temp); } catch (Exception) { }
                lock (_tgDownloading) _tgDownloading.Remove(row.MessageId);
            }
        });
        return Task.CompletedTask;
    }
}

internal sealed class DirectProgressLong(Action<long> report) : IProgress<long>
{
    public void Report(long value) => report(value);
}
