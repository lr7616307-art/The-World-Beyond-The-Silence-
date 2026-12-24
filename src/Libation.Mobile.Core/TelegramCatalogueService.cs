using System.Text.Json;

namespace Libation.Mobile.Core;

/// <summary>Telegram told us to wait. The scan sleeps (short waits) or stops and resumes later (long ones).</summary>
public sealed class TelegramFloodWaitException(int seconds)
    : Exception($"Telegram asked to wait {seconds} seconds.")
{
    public int Seconds { get; } = seconds;
}

public sealed record TelegramFileHit(TelegramMediaItem Item, string ChatTitle);

public enum TelegramSearchHitKind { Audio, Picture, AudiobookCover }

/// <summary>A message-level search result. MessageId is retained so the UI can reopen the exact source location.</summary>
public sealed record TelegramSearchHit(
    long ChatId,
    string ChatTitle,
    string ChatKind,
    long MessageId,
    DateTimeOffset Date,
    TelegramSearchHitKind Kind,
    string Title,
    string Caption,
    bool IsProtected = false);

/// <summary>A Telegram formatting entity. Offsets and lengths use UTF-16 code units.</summary>
public sealed record TelegramTextEntity(int Offset, int Length, string Type, string Argument = "");

/// <summary>Formatted message or caption text plus its Telegram entities.</summary>
public sealed record TelegramFormattedText(string Text, IReadOnlyList<TelegramTextEntity> Entities);

/// <summary>One message as Telegram shows it: plain text and/or one audio or archive file.</summary>
public sealed record TelegramChatMessage(long Id, DateTimeOffset Date, bool Outgoing, string Sender, string Text, TelegramMediaItem? File,
    long ReplyToId = 0, bool IsPhoto = false, int PhotoWidth = 0, int PhotoHeight = 0,
    IReadOnlyList<TelegramTextEntity>? Entities = null, string ForwardedFrom = "");

public sealed record TelegramMessagePage(IReadOnlyList<TelegramChatMessage> Messages, long NewestId, int Read);

public sealed record TelegramFilePage(IReadOnlyList<TelegramMediaItem> Items, long NextAfterId, bool HasMore);

public sealed record TelegramHistoryPage(IReadOnlyList<TelegramMediaItem> Items, long OldestMessageId, long NewestMessageId, int MessagesRead);

/// <summary>Reads chats and history from Telegram. The real one lives in Libation.Mobile.Telegram.</summary>
public interface ITelegramMessageSource
{
    /// <summary>Fires for a new incoming message while a consumer is listening. Chat ids use catalogue ids.</summary>
    event Action<long, TelegramChatMessage>? NewMessageReceived
    {
        add { }
        remove { }
    }

    /// <summary>Limits live-message updates to the currently open chat; null disables them.</summary>
    void SetLiveMessageChat(long? chatId) { }

    Task<IReadOnlyList<TelegramChatInfo>> ListChatsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// One page of messages, newest first. <paramref name="offsetId"/> 0 starts at the newest message,
    /// otherwise the page holds messages older than it. <paramref name="minId"/> stops at messages newer than it.
    /// </summary>
    Task<TelegramHistoryPage> ReadPageAsync(long chatId, long offsetId, long minId, int limit, CancellationToken cancellationToken = default);

    /// <summary>One page of messages newer than <paramref name="afterId"/>, so a chat can be read in upload order.</summary>
    Task<TelegramHistoryPage> ReadForwardAsync(long chatId, long afterId, int limit, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    /// <summary>Messages newer than <paramref name="afterId"/>, oldest first, text and files together.</summary>
    Task<TelegramMessagePage> ReadMessagesForwardAsync(long chatId, long afterId, int limit, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    /// <summary>Chats you archived in Telegram.</summary>
    Task<IReadOnlyList<TelegramChatInfo>> ListArchivedChatsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<TelegramChatInfo>>([]);

    /// <summary>Moves a chat into or out of Telegram's archive (the real one, on your account).</summary>
    Task SetChatArchivedAsync(long chatId, bool archived, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    /// <summary>Messages older than <paramref name="beforeId"/> (0 = the newest), returned oldest first.</summary>
    Task<TelegramMessagePage> ReadMessagesBackwardAsync(long chatId, long beforeId, int limit, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    /// <summary>Sends a plain text message. Nothing else can be sent from the chat view.</summary>
    Task SendTextAsync(long chatId, string text, long replyToMessageId = 0, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    /// <summary>Deletes your own messages for everyone.</summary>
    Task DeleteMessagesAsync(long chatId, IReadOnlyList<long> messageIds, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    /// <summary>Forwards messages to another chat.</summary>
    Task ForwardMessagesAsync(long fromChatId, IReadOnlyList<long> messageIds, long toChatId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    /// <summary>A small preview picture of a message (a photo, or a file's cover thumbnail), or null. Never downloads the file itself.</summary>
    Task<byte[]?> DownloadMessagePreviewAsync(long chatId, long messageId, CancellationToken cancellationToken = default)
        => Task.FromResult<byte[]?>(null);

    /// <summary>Audio and archive files whose name or caption matches the text, across all chats.</summary>
    Task<IReadOnlyList<TelegramFileHit>> SearchFilesAsync(string query, int limit, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<TelegramFileHit>>([]);

    /// <summary>Searches audio, picture and audiobook-cover messages across every accessible chat, independent of chat selection.</summary>
    async Task<IReadOnlyList<TelegramSearchHit>> SearchMessagesAsync(string query, int limit, CancellationToken cancellationToken = default)
    {
        var files = await SearchFilesAsync(query, limit, cancellationToken);
        return files.Select(hit => new TelegramSearchHit(
            hit.Item.ChatId, hit.ChatTitle, "Chat", hit.Item.MessageId, hit.Item.Date,
            TelegramSearchHitKind.Audio,
            string.IsNullOrWhiteSpace(hit.Item.AudioTitle) ? hit.Item.FileName : hit.Item.AudioTitle,
            hit.Item.Caption, hit.Item.IsProtected)).ToArray();
    }

    /// <summary>Small profile picture of a channel or group as JPEG bytes, or null when it has none.</summary>
    Task<byte[]?> DownloadChatPhotoAsync(long chatId, CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);

    /// <summary>The embedded cover thumbnail of a file (an MP3's album art), or null.</summary>
    Task<byte[]?> DownloadThumbnailAsync(TelegramMediaItem item, CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);
}

public sealed class TelegramChatState
{
    public string Title { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public bool Selected { get; set; }
    /// <summary>Highest message id ever read (new messages are fetched above it).</summary>
    public long NewestSeen { get; set; }
    /// <summary>Oldest message id read so far; the next backfill page starts below it.</summary>
    public long BackfillCursor { get; set; }
    public bool BackfillComplete { get; set; }
    public long MessagesScanned { get; set; }
    public List<TelegramMediaItem> Items { get; set; } = [];
    /// <summary>Books the user put together by hand: each list is the message ids of one book. They override automatic grouping.</summary>
    public List<List<long>> ManualGroups { get; set; } = [];
}

public sealed class TelegramCatalogueData
{
    public Dictionary<long, TelegramChatState> Chats { get; set; } = [];
}

public interface ITelegramCatalogueStore
{
    Task<TelegramCatalogueData> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(TelegramCatalogueData data, CancellationToken cancellationToken = default);
}

public sealed class JsonTelegramCatalogueStore(string filePath) : ITelegramCatalogueStore
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<TelegramCatalogueData> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(filePath)) return new TelegramCatalogueData();
            await using var stream = File.OpenRead(filePath);
            return await JsonSerializer.DeserializeAsync<TelegramCatalogueData>(stream, Options, cancellationToken)
                ?? new TelegramCatalogueData();
        }
        catch (JsonException) { return new TelegramCatalogueData(); }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(TelegramCatalogueData data, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
            var temp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await using (var stream = File.Create(temp))
                await JsonSerializer.SerializeAsync(stream, data, Options, cancellationToken);
            File.Move(temp, filePath, overwrite: true);
        }
        finally { _gate.Release(); }
    }
}

public sealed record TelegramScanProgress(string ChatTitle, int ChatsDone, int ChatsTotal, long MessagesScanned, int BooksFound, string? Note = null);

public sealed record TelegramScanResult(int ChatsScanned, int BooksFound, int NeedsReview, bool Incomplete, string? Message);

/// <summary>
/// Scans the chats the user selected: all available history, in pages, with a checkpoint after
/// every page so an interrupted scan resumes. Only metadata is read; downloads happen on tap.
/// </summary>
public sealed class TelegramCatalogueService(
    ITelegramMessageSource source,
    ITelegramCatalogueStore store,
    ILibraryRepository library)
{
    public const int PageSize = 100;
    /// <summary>Where cover thumbnails taken from Telegram are saved. Null disables the cover import.</summary>
    public string? CoverDirectory { get; set; }
    public static TimeSpan MaxInlineFloodWait { get; set; } = TimeSpan.FromMinutes(2);
    /// <summary>Test hook; production waits for real.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = (t, c) => Task.Delay(t, c);

    public event Action<long, TelegramChatMessage>? NewMessageReceived
    {
        add => source.NewMessageReceived += value;
        remove => source.NewMessageReceived -= value;
    }

    public void SetLiveMessageChat(long? chatId) => source.SetLiveMessageChat(chatId);

    public async Task<IReadOnlyList<TelegramChatState>> GetChatsAsync(CancellationToken cancellationToken = default)
    {
        var data = await store.LoadAsync(cancellationToken);
        return data.Chats.Select(kv => kv.Value).ToList();
    }

    /// <summary>Size and file count of every book that is plain audio (archives hide their contents).</summary>
    public async Task<IReadOnlyDictionary<string, SourceFileSet>> GetFileSetsAsync(CancellationToken cancellationToken = default)
    {
        var data = await store.LoadAsync(cancellationToken);
        return data.Chats
            .SelectMany(kv => BooksOf(kv.Key, kv.Value))
            .Where(b => !b.IsArchive && b.TotalBytes > 0)
            .ToDictionary(b => b.Id, b => new SourceFileSet(b.TotalBytes, b.Files.Count));
    }

    /// <summary>Finds the saved Telegram source files behind a library audiobook id.</summary>
    public async Task<TelegramBook?> FindBookByIdAsync(string audiobookId, CancellationToken cancellationToken = default)
    {
        if (!AudiobookIds.IsTelegram(audiobookId))
            return null;

        var identity = audiobookId[AudiobookIds.TelegramPrefix.Length..].Split(':');
        if (identity.Length != 2 ||
            !long.TryParse(identity[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var chatId) ||
            !long.TryParse(identity[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _))
            return null;

        var data = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!data.Chats.TryGetValue(chatId, out var state))
            return null;

        return BooksOf(chatId, state).FirstOrDefault(book =>
            string.Equals(book.Id, audiobookId, StringComparison.Ordinal));
    }

    /// <summary>Refreshes the list of chats from Telegram, keeping each chat's selection and checkpoint.</summary>
    public async Task<IReadOnlyList<(TelegramChatInfo Chat, bool Selected)>> RefreshChatsAsync(CancellationToken cancellationToken = default)
    {
        var chats = await source.ListChatsAsync(cancellationToken);
        var data = await store.LoadAsync(cancellationToken);
        foreach (var chat in chats)
        {
            if (!data.Chats.TryGetValue(chat.Id, out var state)) data.Chats[chat.Id] = state = new TelegramChatState();
            state.Title = chat.Title;
            state.Kind = chat.Kind;
        }
        await store.SaveAsync(data, cancellationToken);
        return chats.Select(c => (c, data.Chats[c.Id].Selected)).ToList();
    }

    /// <summary>Your chats in Telegram's order, nothing stored.</summary>
    public Task<IReadOnlyList<TelegramChatInfo>> ListAllChatsAsync(CancellationToken cancellationToken = default)
        => source.ListChatsAsync(cancellationToken);

    public Task<IReadOnlyList<TelegramChatInfo>> ListArchivedChatsAsync(CancellationToken cancellationToken = default)
        => source.ListArchivedChatsAsync(cancellationToken);

    public Task SetArchivedAsync(long chatId, bool archived, CancellationToken cancellationToken = default)
        => source.SetChatArchivedAsync(chatId, archived, cancellationToken);

    /// <summary>Forgets everything read from the previous Telegram account (catalogue, selections, avatars).</summary>
    public async Task ClearAsync(string? avatarDirectory = null, CancellationToken cancellationToken = default)
    {
        await store.SaveAsync(new TelegramCatalogueData(), cancellationToken);
        try { if (avatarDirectory is not null && Directory.Exists(avatarDirectory)) Directory.Delete(avatarDirectory, true); }
        catch (IOException) { }
    }

    public async Task SetSelectedAsync(long chatId, bool selected, CancellationToken cancellationToken = default)
    {
        var data = await store.LoadAsync(cancellationToken);
        if (!data.Chats.TryGetValue(chatId, out var state)) data.Chats[chatId] = state = new TelegramChatState();
        state.Selected = selected;
        await store.SaveAsync(data, cancellationToken);
    }

    /// <summary>
    /// Path of a channel/group picture saved under <paramref name="directory"/> (downloaded on first use).
    /// Null when the chat has no picture or Telegram could not be reached; never throws.
    /// </summary>
    public async Task<string?> GetChatAvatarAsync(long chatId, string directory, CancellationToken cancellationToken = default)
    {
        var file = Path.Combine(directory, $"chat-{chatId}.jpg");
        var none = Path.Combine(directory, $"chat-{chatId}.none");
        try
        {
            if (File.Exists(file)) return file;
            if (File.Exists(none) && DateTime.UtcNow - File.GetLastWriteTimeUtc(none) < TimeSpan.FromDays(7)) return null;
            Directory.CreateDirectory(directory);
            var bytes = await source.DownloadChatPhotoAsync(chatId, cancellationToken);
            if (bytes is { Length: > 0 })
            {
                await File.WriteAllBytesAsync(file, bytes, cancellationToken);
                return file;
            }
            await File.WriteAllBytesAsync(none, [], cancellationToken);
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return null; }
    }

    /// <summary>Books of one chat: everything for a chosen chat, only hand-made books for the others.</summary>
    private static IReadOnlyList<TelegramBook> BooksOf(long chatId, TelegramChatState state)
        => state.Selected
            ? TelegramCatalogueBuilder.Build(chatId, state.Title, state.Items, state.ManualGroups)
            : state.ManualGroups.Count > 0
                ? TelegramCatalogueBuilder.Build(chatId, state.Title, state.Items, state.ManualGroups, manualOnly: true)
                : [];

    /// <summary>
    /// Reads the next stretch of one channel or group in upload order (oldest first) and returns its audio and archive files.
    /// Call again with the returned cursor for the following stretch.
    /// </summary>
    public async Task<TelegramFilePage> LoadChatFilesPageAsync(long chatId, string title, string kind, long afterId, int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var data = await store.LoadAsync(cancellationToken);
        if (!data.Chats.TryGetValue(chatId, out var state)) data.Chats[chatId] = state = new TelegramChatState();
        state.Title = title;
        state.Kind = kind;
        TelegramHistoryPage page;
        for (var attempt = 0; ; attempt++)
        {
            try { page = await source.ReadForwardAsync(chatId, afterId, limit, cancellationToken); break; }
            catch (TelegramFloodWaitException flood) when (attempt < 3 && TimeSpan.FromSeconds(flood.Seconds) <= MaxInlineFloodWait)
            { await Delay(TimeSpan.FromSeconds(flood.Seconds + 1), cancellationToken); }
        }
        var known = state.Items.Select(i => i.MessageId).ToHashSet();
        state.Items.AddRange(page.Items.Where(i => known.Add(i.MessageId)));
        await store.SaveAsync(data, cancellationToken);
        var files = page.Items.Where(i => !i.IsProtected && (i.IsAudio || i.IsArchive)).OrderBy(i => i.MessageId).ToList();
        return new TelegramFilePage(files, page.NewestMessageId, page.MessagesRead >= limit && page.NewestMessageId > afterId);
    }

    /// <summary>The next stretch of a chat in upload order, as messages; files are remembered so they can be added as books.</summary>
    public async Task<TelegramMessagePage> LoadChatMessagesPageAsync(long chatId, string title, string kind, long afterId, int limit = 40,
        CancellationToken cancellationToken = default)
    {
        var data = await store.LoadAsync(cancellationToken);
        if (!data.Chats.TryGetValue(chatId, out var state)) data.Chats[chatId] = state = new TelegramChatState();
        state.Title = title;
        state.Kind = kind;
        TelegramMessagePage page;
        for (var attempt = 0; ; attempt++)
        {
            try { page = await source.ReadMessagesForwardAsync(chatId, afterId, limit, cancellationToken); break; }
            catch (TelegramFloodWaitException flood) when (attempt < 3 && TimeSpan.FromSeconds(flood.Seconds) <= MaxInlineFloodWait)
            { await Delay(TimeSpan.FromSeconds(flood.Seconds + 1), cancellationToken); }
        }
        var known = state.Items.Select(i => i.MessageId).ToHashSet();
        state.Items.AddRange(page.Messages.Where(m => m.File is not null).Select(m => m.File!).Where(i => known.Add(i.MessageId)));
        await store.SaveAsync(data, cancellationToken);
        return page;
    }

    public Task SendTextAsync(long chatId, string text, long replyToMessageId = 0, CancellationToken cancellationToken = default)
        => source.SendTextAsync(chatId, text, replyToMessageId, cancellationToken);

    public Task DeleteMessagesAsync(long chatId, IReadOnlyList<long> messageIds, CancellationToken cancellationToken = default)
        => source.DeleteMessagesAsync(chatId, messageIds, cancellationToken);

    public Task ForwardMessagesAsync(long fromChatId, IReadOnlyList<long> messageIds, long toChatId, CancellationToken cancellationToken = default)
        => source.ForwardMessagesAsync(fromChatId, messageIds, toChatId, cancellationToken);

    /// <summary>Cached preview picture of one message; the path is reused on later visits.</summary>
    public async Task<string?> GetMessagePreviewAsync(long chatId, long messageId, string directory, CancellationToken cancellationToken = default)
    {
        var file = Path.Combine(directory, $"msg-{chatId}-{messageId}.jpg");
        try
        {
            if (File.Exists(file)) return file;
            var bytes = await source.DownloadMessagePreviewAsync(chatId, messageId, cancellationToken);
            if (bytes is not { Length: > 0 }) return null;
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(file, bytes, cancellationToken);
            return file;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return null; }
    }

    /// <summary>One page of a chat ending at <paramref name="beforeId"/> (0 = the newest), oldest first. Files are remembered so they can be added as books.</summary>
    public async Task<TelegramMessagePage> LoadChatMessagesBackwardAsync(long chatId, string title, string kind, long beforeId, int limit = 30,
        CancellationToken cancellationToken = default)
    {
        var data = await store.LoadAsync(cancellationToken);
        if (!data.Chats.TryGetValue(chatId, out var state)) data.Chats[chatId] = state = new TelegramChatState();
        state.Title = title;
        state.Kind = kind;
        TelegramMessagePage page;
        for (var attempt = 0; ; attempt++)
        {
            try { page = await source.ReadMessagesBackwardAsync(chatId, beforeId, limit, cancellationToken); break; }
            catch (TelegramFloodWaitException flood) when (attempt < 3 && TimeSpan.FromSeconds(flood.Seconds) <= MaxInlineFloodWait)
            { await Delay(TimeSpan.FromSeconds(flood.Seconds + 1), cancellationToken); }
        }
        var known = state.Items.Select(i => i.MessageId).ToHashSet();
        state.Items.AddRange(page.Messages.Where(m => m.File is not null).Select(m => m.File!).Where(i => known.Add(i.MessageId)));
        await store.SaveAsync(data, cancellationToken);
        return page;
    }

    /// <summary>Loads a bounded window around a search hit so the opened chat shows both earlier and later context.</summary>
    public async Task<TelegramMessagePage> LoadChatMessagesAroundAsync(long chatId, string title, string kind, long messageId,
        int messagesBefore = 8, int messagesAfter = 8, CancellationToken cancellationToken = default)
    {
        if (messageId <= 0)
            return await LoadChatMessagesBackwardAsync(chatId, title, kind, 0, messagesBefore + messagesAfter + 1, cancellationToken);

        var data = await store.LoadAsync(cancellationToken);
        if (!data.Chats.TryGetValue(chatId, out var state)) data.Chats[chatId] = state = new TelegramChatState();
        state.Title = title;
        state.Kind = kind;

        var afterId = Math.Max(0, messageId - Math.Max(0, messagesBefore) - 1);
        TelegramMessagePage page;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                page = await source.ReadMessagesForwardAsync(chatId, afterId,
                    Math.Clamp(messagesBefore + messagesAfter + 1, 1, 50), cancellationToken);
                break;
            }
            catch (TelegramFloodWaitException flood) when (attempt < 3 && TimeSpan.FromSeconds(flood.Seconds) <= MaxInlineFloodWait)
            {
                await Delay(TimeSpan.FromSeconds(flood.Seconds + 1), cancellationToken);
            }
        }

        var known = state.Items.Select(item => item.MessageId).ToHashSet();
        state.Items.AddRange(page.Messages.Where(message => message.File is not null)
            .Select(message => message.File!).Where(item => known.Add(item.MessageId)));
        await store.SaveAsync(data, cancellationToken);
        return page;
    }

    /// <summary>Finds audio and archive files by name or caption across all chats.</summary>
    public async Task<IReadOnlyList<TelegramFileHit>> SearchFilesAsync(string query, int limit = 30, CancellationToken cancellationToken = default)
    {
        var hits = await source.SearchFilesAsync(query, limit, cancellationToken);
        return hits.Where(h => !h.Item.IsProtected && (h.Item.IsAudio || h.Item.IsArchive)).ToList();
    }

    /// <summary>Searches message metadata across all accessible chats; selected-chat state is only for library import.</summary>
    public async Task<IReadOnlyList<TelegramSearchHit>> SearchMessagesAsync(string query, int limit = 30, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var hits = await source.SearchMessagesAsync(query.Trim(), limit, cancellationToken);
        return hits.Where(hit => !hit.IsProtected && hit.MessageId > 0)
            .DistinctBy(hit => (hit.ChatId, hit.MessageId))
            .ToList();
    }

    /// <summary>Reads the whole history of one channel or group and returns its audio files, oldest first.</summary>
    public async Task<IReadOnlyList<TelegramMediaItem>> LoadChatFilesAsync(long chatId, string title, string kind,
        IProgress<TelegramScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var data = await store.LoadAsync(cancellationToken);
        if (!data.Chats.TryGetValue(chatId, out var state)) data.Chats[chatId] = state = new TelegramChatState();
        state.Title = title;
        state.Kind = kind;
        await ScanChatAsync(chatId, state, data, 0, 1, progress, cancellationToken);
        return state.Items.Where(i => !i.IsProtected && (i.IsAudio || i.IsArchive)).OrderBy(i => i.MessageId).ToList();
    }

    /// <summary>
    /// Turns the chosen files of a chat into library books by hand: one book from all of them, or one book per file.
    /// Returns how many books were added.
    /// </summary>
    public async Task<int> AddFilesAsync(long chatId, IReadOnlyList<long> messageIds, bool asOneBook, CancellationToken cancellationToken = default)
    {
        if (messageIds.Count == 0) return 0;
        var data = await store.LoadAsync(cancellationToken);
        if (!data.Chats.TryGetValue(chatId, out var state)) return 0;
        var chosen = messageIds.Distinct().ToHashSet();
        // A file belongs to one hand-made book only; drop it from older ones first.
        foreach (var group in state.ManualGroups) group.RemoveAll(chosen.Contains);
        state.ManualGroups.RemoveAll(g => g.Count == 0);
        if (asOneBook) state.ManualGroups.Add(messageIds.Distinct().ToList()); // selection order, not message order
        else foreach (var id in messageIds.Distinct()) state.ManualGroups.Add([id]);
        await store.SaveAsync(data, cancellationToken);
        var books = await PublishAsync(data, cancellationToken);
        return asOneBook ? 1 : chosen.Count;
    }

    /// <summary>
    /// Adds files picked in another Telegram app (the Telegram X add-on) by chat and message id.
    /// Their details are read from Telegram first when this app has not seen them yet.
    /// </summary>
    public async Task<int> AddFilesFromChatAsync(long chatId, IReadOnlyList<long> messageIds, bool asOneBook,
        CancellationToken cancellationToken = default)
    {
        var wanted = messageIds.Distinct().ToList();
        if (wanted.Count == 0) return 0;
        var data = await store.LoadAsync(cancellationToken);
        if (!data.Chats.TryGetValue(chatId, out var state))
        {
            data.Chats[chatId] = state = new TelegramChatState { Title = "Telegram chat", Kind = "Chat" };
            await store.SaveAsync(data, cancellationToken);
        }
        var missing = wanted.Where(id => state.Items.All(i => i.MessageId != id)).ToHashSet();
        long before = missing.Count == 0 ? 0 : wanted.Max() + 1;
        for (var pages = 0; missing.Count > 0 && pages < 40; pages++)
        {
            var page = await LoadChatMessagesBackwardAsync(chatId, state.Title, state.Kind, before, 100, cancellationToken);
            if (page.Messages.Count == 0) break;
            missing.RemoveWhere(id => state.Items.Any(i => i.MessageId == id));
            var oldest = page.Messages.Min(m => m.Id);
            if (oldest >= before) break;
            before = oldest;
            if (oldest < missing.DefaultIfEmpty(long.MaxValue).Min()) break;
        }
        data = await store.LoadAsync(cancellationToken);
        var known = data.Chats.TryGetValue(chatId, out var fresh)
            ? wanted.Where(id => fresh.Items.Any(i => i.MessageId == id && !i.IsProtected && (i.IsAudio || i.IsArchive))).ToList()
            : [];
        return known.Count == 0 ? 0 : await AddFilesAsync(chatId, known, asOneBook, cancellationToken);
    }

    public async Task<int> SelectedCountAsync(CancellationToken cancellationToken = default)
        => (await store.LoadAsync(cancellationToken)).Chats.Values.Count(c => c.Selected);

    public async Task<TelegramScanResult> ScanAsync(IProgress<TelegramScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var data = await store.LoadAsync(cancellationToken);
        var selected = data.Chats.Where(kv => kv.Value.Selected).ToList();
        var done = 0;
        var incomplete = false;
        string? message = null;
        foreach (var (chatId, state) in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ScanChatAsync(chatId, state, data, done, selected.Count, progress, cancellationToken);
            }
            catch (TelegramFloodWaitException flood)
            {
                incomplete = true;
                message = $"Telegram asked to wait {FormatWait(flood.Seconds)}. The scan keeps its place and will continue next time.";
                await store.SaveAsync(data, cancellationToken);
                break;
            }
            done++;
        }
        var books = await PublishAsync(data, cancellationToken);
        var review = books.Count(b => b.NeedsReview);
        incomplete |= selected.Any(kv => !kv.Value.BackfillComplete);
        return new TelegramScanResult(done, books.Count, review, incomplete, message);
    }

    private async Task ScanChatAsync(long chatId, TelegramChatState state, TelegramCatalogueData data, int done, int total,
        IProgress<TelegramScanProgress>? progress, CancellationToken token)
    {
        void Report(string? note = null) => progress?.Report(new TelegramScanProgress(
            state.Title, done, total, state.MessagesScanned,
            TelegramCatalogueBuilder.Build(chatId, state.Title, state.Items, state.ManualGroups).Count, note));

        // Pass A: anything newer than what we have already seen (everything, on the first run).
        await TraverseAsync(chatId, state, data, offsetId: 0, minId: state.NewestSeen, trackCursor: !state.BackfillComplete && state.BackfillCursor == 0, Report, token);
        // Pass B: carry on backwards from the checkpoint until the start of the chat.
        if (!state.BackfillComplete && state.BackfillCursor > 0)
            await TraverseAsync(chatId, state, data, offsetId: state.BackfillCursor, minId: 0, trackCursor: true, Report, token);
        state.BackfillComplete = true;
        await store.SaveAsync(data, token);
        Report();
    }

    private async Task TraverseAsync(long chatId, TelegramChatState state, TelegramCatalogueData data, long offsetId, long minId,
        bool trackCursor, Action<string?> report, CancellationToken token)
    {
        var offset = offsetId;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var page = await ReadWithWaitAsync(chatId, offset, minId, report, token);
            if (page.MessagesRead == 0) break;
            var known = state.Items.Select(i => i.MessageId).ToHashSet();
            state.Items.AddRange(page.Items.Where(i => known.Add(i.MessageId)));
            state.MessagesScanned += page.MessagesRead;
            if (page.NewestMessageId > state.NewestSeen) state.NewestSeen = page.NewestMessageId;
            if (trackCursor && (state.BackfillCursor == 0 || page.OldestMessageId < state.BackfillCursor))
                state.BackfillCursor = page.OldestMessageId;
            await store.SaveAsync(data, token); // checkpoint after every page
            report(null);
            if (page.MessagesRead < PageSize || page.OldestMessageId <= 1) break;
            offset = page.OldestMessageId;
        }
    }

    private async Task<TelegramHistoryPage> ReadWithWaitAsync(long chatId, long offset, long minId, Action<string?> report, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await source.ReadPageAsync(chatId, offset, minId, PageSize, token); }
            catch (TelegramFloodWaitException flood) when (attempt < 3 && TimeSpan.FromSeconds(flood.Seconds) <= MaxInlineFloodWait)
            {
                report($"Waiting {FormatWait(flood.Seconds)} (Telegram asked us to slow down)…");
                await Delay(TimeSpan.FromSeconds(flood.Seconds + 1), token);
            }
        }
    }

    /// <summary>Rebuilds the Telegram cards of every chat and merges them into the library.</summary>
    private async Task<IReadOnlyList<TelegramBook>> PublishAsync(TelegramCatalogueData data, CancellationToken token)
    {
        var books = data.Chats.SelectMany(kv => BooksOf(kv.Key, kv.Value)).ToList();
        var existing = (await library.GetBooksAsync(token)).Where(b => b.Source == AudiobookSource.Telegram).ToDictionary(b => b.Id);
        var wantedIds = books.Select(b => b.Id).ToHashSet();

        foreach (var book in books)
        {
            if (existing.TryGetValue(book.Id, out var card))
            {
                // The user's edits and device state always win; only a missing size is filled in.
                if (string.IsNullOrWhiteSpace(card.AudioFilePath) && card.Tracks.Count == 0)
                {
                    var type = FileTypeOf(book);
                    var size = card.FileSizeBytes <= 0 && book.TotalBytes > 0 ? book.TotalBytes : card.FileSizeBytes;
                    if (size != card.FileSizeBytes || (card.SourceFileType != type && type.Length > 0))
                        await library.UpsertAsync(card with { FileSizeBytes = size, SourceFileType = type }, token);
                }
                continue;
            }
            await library.UpsertAsync(ToAudiobook(book), token);
        }
        await ImportCoversAsync(books, token);
        // Metadata-only cards that no longer match a group (a series just grew) are replaced, never ones with audio.
        foreach (var old in existing.Values.Where(b => !wantedIds.Contains(b.Id)
                     && string.IsNullOrWhiteSpace(b.AudioFilePath) && b.Tracks.Count == 0 && b.PlaybackPositionMilliseconds == 0))
            await library.RemoveAsync(old.Id, token);
        return books;
    }

    /// <summary>Saves the embedded thumbnail of each book's first file as its cover. Best effort; stops on any Telegram wait.</summary>
    private async Task ImportCoversAsync(IReadOnlyList<TelegramBook> books, CancellationToken token)
    {
        if (CoverDirectory is null) return;
        var cards = (await library.GetBooksAsync(token)).Where(b => b.Source == AudiobookSource.Telegram).ToDictionary(b => b.Id);
        var fetched = 0;
        foreach (var book in books)
        {
            if (fetched >= 150) break;
            if (!cards.TryGetValue(book.Id, out var card) || !string.IsNullOrWhiteSpace(card.CoverImagePath)) continue;
            var file = book.Files.FirstOrDefault(f => f.HasThumbnail && !f.IsArchive);
            if (file is null) continue;
            token.ThrowIfCancellationRequested();
            try
            {
                fetched++;
                var bytes = await source.DownloadThumbnailAsync(file, token);
                if (bytes is not { Length: > 0 }) continue;
                Directory.CreateDirectory(CoverDirectory);
                var path = Path.Combine(CoverDirectory, $"telegram-{book.ChatId}-{book.Files.Min(f => f.MessageId)}.jpg");
                await File.WriteAllBytesAsync(path, bytes, token);
                await library.UpsertAsync(card with { CoverImagePath = path }, token);
            }
            catch (OperationCanceledException) { throw; }
            catch (TelegramFloodWaitException) { break; }
            catch (Exception) { /* a missing cover never fails a scan */ }
        }
    }

    public static Audiobook ToAudiobook(TelegramBook book) => new(
        book.Id, book.Title, book.Author, string.Empty,
        book.DurationSeconds > 0 ? FormatDuration(book.DurationSeconds) : string.Empty,
        book.NeedsReview ? TelegramCatalogueBuilder.ReviewStatus : TelegramCatalogueBuilder.SourceStatus)
    {
        FileSizeBytes = book.TotalBytes,
        SourceFileType = FileTypeOf(book),
        Description = book.NeedsReview && book.ReviewReason is not null
            ? $"{book.ReviewReason}\n\n{book.Description}".Trim()
            : book.Description
    };

    private static string FileTypeOf(TelegramBook book)
    {
        var types = book.Files.Select(f => Path.GetExtension(f.FileName).TrimStart('.').ToUpperInvariant())
            .Where(t => t.Length > 0).Distinct().ToList();
        return types.Count == 1 ? types[0] : types.Count > 1 ? string.Join("/", types.Take(2)) : string.Empty;
    }

    private static string FormatDuration(int seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" : $"{Math.Max(1, t.Minutes)}m";
    }

    private static string FormatWait(int seconds)
        => seconds >= 3600 ? $"{(seconds + 3599) / 3600} h" : seconds >= 60 ? $"{(seconds + 59) / 60} min" : $"{seconds} s";
}
