using System.Text.Json;
using System.Security.Cryptography;
using Libation.Mobile.Core;
using Libation.Mobile.Telegram.Tdlib;

namespace Libation.Mobile.Telegram;

/// <summary>
/// Reads the user's chats and their audio/archive files through TDLib, sends plain text, uploads books and
/// downloads files. Voice notes and files Telegram protects from saving are never listed.
/// Ids at this boundary are the ones the catalogue has always stored (chat numbers without the -100 prefix,
/// and Telegram's own message numbers), so books added earlier keep working.
/// </summary>
public sealed class TelegramMessageSource(TelegramAccountService account) : ITelegramMessageSource, ITelegramFileSource, ITelegramProgressiveFileSource, ITelegramUploader
{
    private sealed record ChatEntry(long TdId, string Title, string Kind, bool CanPost, bool Protected, int PhotoFileId, long UnreadCount,
        string Preview, long LastDate, bool Pinned);

    private readonly Dictionary<long, ChatEntry> _chats = [];
    private readonly Dictionary<long, string> _userNames = [];
    private readonly Dictionary<long, string> _chatTitles = [];
    private int _generation = -1;
    private readonly object _incomingMessageGate = new();
    private Action<long, TelegramChatMessage>? _newMessageReceived;
    private long _liveMessageChatId;

    public void SetLiveMessageChat(long? chatId)
        => Interlocked.Exchange(ref _liveMessageChatId, chatId.GetValueOrDefault());

    public event Action<long, TelegramChatMessage>? NewMessageReceived
    {
        add
        {
            if (value is null) return;
            lock (_incomingMessageGate)
            {
                var wasEmpty = _newMessageReceived is null;
                _newMessageReceived += value;
                if (wasEmpty) account.RawUpdate += OnAccountUpdate;
            }
        }
        remove
        {
            if (value is null) return;
            lock (_incomingMessageGate)
            {
                _newMessageReceived -= value;
                if (_newMessageReceived is null) account.RawUpdate -= OnAccountUpdate;
            }
        }
    }

    private void OnAccountUpdate(JsonElement update)
    {
        if (Td.Type(update) != "updateNewMessage") return;
        var message = Td.Get(update, "message");
        if (message.ValueKind != JsonValueKind.Object || Td.Bool(message, "is_outgoing")) return;

        var tdChatId = Td.Long(message, "chat_id");
        if (tdChatId == 0) return;
        var chatId = Td.ToCatalogueChatId(tdChatId);
        if (Interlocked.Read(ref _liveMessageChatId) != chatId) return;

        // The active chat is already in this cache. Ignore unrelated updates so the receive
        // thread never performs extra TDLib lookups or starts unnecessary work.
        lock (_chats)
            if (!_chats.ContainsKey(chatId)) return;

        _ = PublishIncomingMessageAsync(chatId, message);
    }

    private async Task PublishIncomingMessageAsync(long chatId, JsonElement rawMessage)
    {
        try
        {
            var client = await ClientAsync(CancellationToken.None);
            ChatEntry? chat;
            lock (_chats) _chats.TryGetValue(chatId, out chat);
            if (chat is null) return;

            var page = await ToMessagePageAsync(client, chatId, chat, [rawMessage], CancellationToken.None);
            if (page.Messages.Count == 0) return;

            Action<long, TelegramChatMessage>? handlers;
            lock (_incomingMessageGate) handlers = _newMessageReceived;
            try { handlers?.Invoke(chatId, page.Messages[0]); }
            catch (Exception ex) { DiagnosticLog.Write("Telegram live message handler: " + ex.GetType().Name + ": " + ex.Message); }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Telegram live message parse failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private void SyncGeneration()
    {
        if (_generation == account.Generation) return;
        _generation = account.Generation;
        lock (_chats) { _chats.Clear(); _userNames.Clear(); _chatTitles.Clear(); }
    }

    private async Task<TdClient> ClientAsync(CancellationToken token)
    {
        var client = await account.GetReadyClientAsync(token);
        SyncGeneration();
        return client;
    }

    /// <summary>Runs one request; a FLOOD_WAIT answer becomes the exception the scan understands.</summary>
    private static async Task<JsonElement> CallAsync(TdClient client, Dictionary<string, object?> request, CancellationToken token)
    {
        try { return await client.SendAsync(request, token); }
        catch (TdException ex) when (ex.Message.Contains("FLOOD_WAIT", StringComparison.OrdinalIgnoreCase) || ex.Code == 429)
        {
            var digits = new string(ex.Message.Where(char.IsDigit).ToArray());
            throw new TelegramFloodWaitException(int.TryParse(digits, out var s) ? s : 30);
        }
    }

    // ---- chats -------------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<TelegramChatInfo>> ListChatsAsync(CancellationToken cancellationToken = default)
        => await ListChatListAsync("chatListMain", cancellationToken);

    /// <summary>Chats you archived in Telegram.</summary>
    public async Task<IReadOnlyList<TelegramChatInfo>> ListArchivedChatsAsync(CancellationToken cancellationToken = default)
        => await ListChatListAsync("chatListArchive", cancellationToken);

    private async Task<IReadOnlyList<TelegramChatInfo>> ListChatListAsync(string listType, CancellationToken token)
    {
        var client = await ClientAsync(token);
        var list = () => Td.Obj(listType);
        // TDLib loads chats in pieces; keep asking until it says the list is complete.
        for (var i = 0; i < 25; i++)
        {
            try { await client.SendAsync(Td.Request("loadChats", ("chat_list", list()), ("limit", 100)), token); }
            catch (TdException ex) when (ex.Code == 404) { break; }
        }
        var ids = await client.SendAsync(Td.Request("getChats", ("chat_list", list()), ("limit", 2000)), token);
        var chatIds = Td.Items(ids, "chat_ids").Select(e => e.ValueKind == JsonValueKind.String ? long.Parse(e.GetString()!) : e.GetInt64()).ToList();

        var entries = new (long Legacy, ChatEntry Entry, bool Saved)?[chatIds.Count];
        using var limiter = new SemaphoreSlim(8);
        await Task.WhenAll(chatIds.Select(async (id, index) =>
        {
            await limiter.WaitAsync(token);
            try { entries[index] = await BuildEntryAsync(client, id, token); }
            catch (Exception ex) when (ex is not OperationCanceledException) { DiagnosticLog.Write("telegram chat skipped: " + ex.Message); }
            finally { limiter.Release(); }
        }));

        var result = new List<TelegramChatInfo>();
        TelegramChatInfo? saved = null;
        foreach (var item in entries)
        {
            if (item is not { } e) continue;
            lock (_chats) _chats[e.Legacy] = e.Entry;
            var info = new TelegramChatInfo(e.Legacy, e.Entry.Title, e.Entry.Kind, HasAudio: true, CanPost: e.Entry.CanPost,
                Preview: e.Entry.Preview, LastDateUnix: e.Entry.LastDate, Unread: (int)Math.Min(e.Entry.UnreadCount, int.MaxValue), IsPinned: e.Entry.Pinned);
            if (e.Saved) saved = info; else result.Add(info);
        }
        if (saved is not null && listType == "chatListMain") result.Insert(0, saved);
        return result;
    }

    /// <summary>The one-line text under a chat's name, as Telegram shows it.</summary>
    private static string Preview(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object) return string.Empty;
        var content = Td.Get(message, "content");
        var caption = Td.Str(Td.Get(content, "caption"), "text");
        var text = Td.Type(content) switch
        {
            "messageText" => Td.Str(Td.Get(content, "text"), "text"),
            "messageAudio" => "🎵 " + (Td.Str(Td.Get(content, "audio"), "title") is { Length: > 0 } t ? t : Td.Str(Td.Get(content, "audio"), "file_name")),
            "messageDocument" => "📄 " + Td.Str(Td.Get(content, "document"), "file_name"),
            "messagePhoto" => "🖼 Photo" + (caption.Length > 0 ? ", " + caption : string.Empty),
            "messageVoiceNote" => "🎤 Voice message",
            "messageVideo" => "🎬 Video",
            "messageSticker" => "Sticker",
            "messageAnimation" => "GIF",
            _ => "Message"
        };
        text = text.Replace('\n', ' ').Trim();
        return Td.Bool(message, "is_outgoing") ? "You: " + text : text;
    }

    public async Task SetChatArchivedAsync(long chatId, bool archived, CancellationToken cancellationToken = default)
    {
        var client = await ClientAsync(cancellationToken);
        var chat = await EntryAsync(chatId, cancellationToken);
        await client.SendAsync(Td.Request("addChatToList", ("chat_id", chat.TdId),
            ("chat_list", Td.Obj(archived ? "chatListArchive" : "chatListMain"))), cancellationToken);
    }

    private async Task<(long Legacy, ChatEntry Entry, bool Saved)?> BuildEntryAsync(TdClient client, long tdId, CancellationToken token)
    {
        var chat = await client.SendAsync(Td.Request("getChat", ("chat_id", tdId)), token);
        var type = Td.Get(chat, "type");
        var title = Td.Str(chat, "title");
        string kind;
        bool canPost;
        var saved = false;
        switch (Td.Type(type))
        {
            case "chatTypePrivate":
                saved = Td.Long(type, "user_id") == account.MyUserId;
                kind = saved ? "Saved Messages" : "Chat";
                if (saved) title = "Saved Messages";
                canPost = true;
                break;
            case "chatTypeSupergroup":
            {
                var channel = Td.Bool(type, "is_channel");
                kind = channel ? "Channel" : "Group";
                var group = await client.SendAsync(Td.Request("getSupergroup", ("supergroup_id", Td.Long(type, "supergroup_id"))), token);
                canPost = CanSend(Td.Get(group, "status"), Td.Get(chat, "permissions"), channel);
                break;
            }
            case "chatTypeBasicGroup":
            {
                kind = "Group";
                var group = await client.SendAsync(Td.Request("getBasicGroup", ("basic_group_id", Td.Long(type, "basic_group_id"))), token);
                canPost = CanSend(Td.Get(group, "status"), Td.Get(chat, "permissions"), false);
                break;
            }
            default: return null; // secret chats are not supported
        }
        var entry = new ChatEntry(tdId, string.IsNullOrWhiteSpace(title) ? $"Chat {tdId}" : title, kind, canPost,
            Td.Bool(chat, "has_protected_content"), Td.Int(Td.Get(Td.Get(chat, "photo"), "small"), "id"), Td.Long(chat, "unread_count"),
            Preview(Td.Get(chat, "last_message")), Td.Long(Td.Get(chat, "last_message"), "date"),
            Td.Items(chat, "positions").Any(p => Td.Type(Td.Get(p, "list")) == "chatListMain" && Td.Bool(p, "is_pinned")));
        return (Td.ToCatalogueChatId(tdId), entry, saved);
    }

    /// <summary>Whether you can write in the chat: owner or admin, a member of a group that allows messages, or an unrestricted member.</summary>
    private static bool CanSend(JsonElement status, JsonElement defaultPermissions, bool isChannel)
    {
        switch (Td.Type(status))
        {
            case "chatMemberStatusCreator": return true;
            case "chatMemberStatusAdministrator": return true;
            case "chatMemberStatusMember": return !isChannel && Td.Bool(defaultPermissions, "can_send_basic_messages");
            case "chatMemberStatusRestricted":
                return !isChannel && Td.Bool(status, "is_member") && Td.Bool(Td.Get(status, "permissions"), "can_send_basic_messages");
            default: return false;
        }
    }

    private async Task<ChatEntry> EntryAsync(long catalogueId, CancellationToken token)
    {
        lock (_chats) { if (_chats.TryGetValue(catalogueId, out var known)) return known; }
        await ListChatsAsync(token);
        lock (_chats) { if (_chats.TryGetValue(catalogueId, out var found)) return found; }
        await ListArchivedChatsAsync(token);
        lock (_chats) { if (_chats.TryGetValue(catalogueId, out var found)) return found; }
        throw new InvalidOperationException("This chat is no longer available.");
    }

    // ---- reading messages -------------------------------------------------------------------------------------

    private static long Id(JsonElement message) => Td.Long(message, "id");

    private static async Task<List<JsonElement>> HistoryAsync(TdClient client, long tdChat, long fromTdId, int offset, int limit, CancellationToken token)
    {
        var answer = await CallAsync(client, Td.Request("getChatHistory", ("chat_id", tdChat), ("from_message_id", fromTdId),
            ("offset", offset), ("limit", Math.Clamp(limit, 1, 100)), ("only_local", false)), token);
        return Td.Items(answer, "messages").ToList();
    }

    /// <summary>Up to <paramref name="limit"/> messages newer than <paramref name="afterId"/>, oldest first.</summary>
    private async Task<List<JsonElement>> ReadAfterAsync(TdClient client, ChatEntry chat, long afterId, int limit, CancellationToken token)
    {
        var floor = Td.ToTdMessageId(afterId);
        var cursor = afterId > 0 ? floor : 1;
        var seen = new HashSet<long>();
        var result = new List<JsonElement>();
        while (result.Count < limit)
        {
            var n = Math.Min(99, limit - result.Count);
            var batch = await HistoryAsync(client, chat.TdId, cursor, -n, n + 1, token);
            var fresh = batch.Where(m => Id(m) > floor && seen.Add(Id(m))).ToList();
            if (fresh.Count == 0) break;
            result.AddRange(fresh);
            cursor = fresh.Max(Id);
        }
        return result.OrderBy(Id).Take(limit).ToList();
    }

    /// <summary>Up to <paramref name="limit"/> messages older than <paramref name="beforeId"/> (0 = from the newest), newest first.</summary>
    private async Task<List<JsonElement>> ReadBeforeAsync(TdClient client, ChatEntry chat, long beforeId, long minId, int limit, CancellationToken token)
    {
        var from = beforeId > 0 ? Td.ToTdMessageId(beforeId) : 0;
        var floor = Td.ToTdMessageId(minId);
        var seen = new HashSet<long>();
        var result = new List<JsonElement>();
        var cursor = from;
        while (result.Count < limit)
        {
            var batch = await HistoryAsync(client, chat.TdId, cursor, 0, limit - result.Count, token);
            var fresh = batch.Where(m => (from == 0 || Id(m) < from) && Id(m) > floor && seen.Add(Id(m))).ToList();
            var reachedFloor = minId > 0 && batch.Any(m => Id(m) <= floor);
            if (fresh.Count == 0) break;
            result.AddRange(fresh);
            cursor = batch.Min(Id);
            if (reachedFloor) break;
        }
        return result.OrderByDescending(Id).Take(limit).ToList();
    }

    public async Task<TelegramHistoryPage> ReadPageAsync(long chatId, long offsetId, long minId, int limit, CancellationToken cancellationToken = default)
    {
        var client = await ClientAsync(cancellationToken);
        var chat = await EntryAsync(chatId, cancellationToken);
        var messages = await ReadBeforeAsync(client, chat, offsetId, minId, limit, cancellationToken);
        return ToHistoryPage(chatId, chat, messages);
    }

    public async Task<TelegramHistoryPage> ReadForwardAsync(long chatId, long afterId, int limit, CancellationToken cancellationToken = default)
    {
        var client = await ClientAsync(cancellationToken);
        var chat = await EntryAsync(chatId, cancellationToken);
        var messages = await ReadAfterAsync(client, chat, afterId, limit, cancellationToken);
        return ToHistoryPage(chatId, chat, messages);
    }

    private static TelegramHistoryPage ToHistoryPage(long chatId, ChatEntry chat, List<JsonElement> messages)
    {
        var items = new List<TelegramMediaItem>();
        long oldest = 0, newest = 0;
        foreach (var m in messages)
        {
            var server = Td.ToServerMessageId(Id(m));
            if (oldest == 0 || server < oldest) oldest = server;
            if (server > newest) newest = server;
            if (ToMediaItem(chatId, m, chat.Protected) is { } item) items.Add(item);
        }
        return new TelegramHistoryPage(items, oldest, newest, messages.Count);
    }

    /// <summary>Messages newer than <paramref name="afterId"/>, oldest first, as text and files.</summary>
    public async Task<TelegramMessagePage> ReadMessagesForwardAsync(long chatId, long afterId, int limit, CancellationToken cancellationToken = default)
    {
        var client = await ClientAsync(cancellationToken);
        var chat = await EntryAsync(chatId, cancellationToken);
        var messages = await ReadAfterAsync(client, chat, afterId, limit, cancellationToken);
        return await ToMessagePageAsync(client, chatId, chat, messages, cancellationToken);
    }

    /// <summary>Messages older than <paramref name="beforeId"/> (0 = the newest), returned oldest first.</summary>
    public async Task<TelegramMessagePage> ReadMessagesBackwardAsync(long chatId, long beforeId, int limit, CancellationToken cancellationToken = default)
    {
        var client = await ClientAsync(cancellationToken);
        var chat = await EntryAsync(chatId, cancellationToken);
        var messages = await ReadBeforeAsync(client, chat, beforeId, 0, limit, cancellationToken);
        messages.Reverse();
        return await ToMessagePageAsync(client, chatId, chat, messages, cancellationToken);
    }

    private async Task<TelegramMessagePage> ToMessagePageAsync(TdClient client, long chatId, ChatEntry chat, List<JsonElement> messages, CancellationToken token)
    {
        var result = new List<TelegramChatMessage>();
        long newest = 0;
        foreach (var message in messages)
        {
            var server = Td.ToServerMessageId(Id(message));
            if (server > newest) newest = server;
            var file = ToMediaItem(chatId, message, chat.Protected, includeMedia: true);
            var isPhoto = Td.Type(Td.Get(message, "content")) == "messagePhoto";
            var formatted = MessageText(message, file is not null || isPhoto);
            if (file is null && !isPhoto && formatted.Text.Length == 0) continue;

            int photoWidth = 0, photoHeight = 0;
            if (isPhoto && PickPhotoSize(Td.Get(Td.Get(message, "content"), "photo")) is { } size)
            {
                photoWidth = Td.Int(size, "width");
                photoHeight = Td.Int(size, "height");
            }

            var replyTo = Td.Get(message, "reply_to");
            var replyId = Td.Has(replyTo, "message_id") ? Td.ToServerMessageId(Td.Long(replyTo, "message_id")) : 0;
            var sender = chat.Kind is "Chat" or "Saved Messages"
                ? string.Empty
                : await SenderNameAsync(client, Td.Get(message, "sender_id"), token);
            var forwardedFrom = await ForwardedFromAsync(client, message, token);

            result.Add(new TelegramChatMessage(
                server,
                DateTimeOffset.FromUnixTimeSeconds(Td.Long(message, "date")),
                Td.Bool(message, "is_outgoing"),
                sender,
                formatted.Text,
                file,
                replyId,
                isPhoto,
                photoWidth,
                photoHeight,
                formatted.Entities,
                forwardedFrom));
        }
        return new TelegramMessagePage(result, newest, messages.Count);
    }

    private async Task<string> SenderNameAsync(TdClient client, JsonElement sender, CancellationToken token)
    {
        if (Td.Type(sender) == "messageSenderChat") return string.Empty;
        return await UserNameAsync(client, Td.Long(sender, "user_id"), token);
    }

    private async Task<string> UserNameAsync(TdClient client, long userId, CancellationToken token)
    {
        if (userId <= 0) return string.Empty;
        lock (_chats) { if (_userNames.TryGetValue(userId, out var cached)) return cached; }

        try
        {
            var user = await client.SendAsync(Td.Request("getUser", ("user_id", userId)), token);
            var name = string.Join(' ', new[] { Td.Str(user, "first_name"), Td.Str(user, "last_name") }.Where(value => value.Length > 0));
            if (name.Length == 0)
                name = Td.Items(Td.Get(user, "usernames"), "active_usernames")
                    .Select(value => value.GetString())
                    .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
            lock (_chats) _userNames[userId] = name;
            return name;
        }
        catch (TdException) { return string.Empty; }
    }

    private async Task<string> ChatTitleAsync(TdClient client, long tdChatId, CancellationToken token)
    {
        if (tdChatId == 0) return string.Empty;
        var catalogueId = Td.ToCatalogueChatId(tdChatId);
        lock (_chats)
        {
            if (_chats.TryGetValue(catalogueId, out var known)) return known.Title;
            if (_chatTitles.TryGetValue(tdChatId, out var cached)) return cached;
        }

        try
        {
            var chat = await client.SendAsync(Td.Request("getChat", ("chat_id", tdChatId)), token);
            var title = Td.Str(chat, "title");
            if (title.Length > 0)
            {
                lock (_chats) _chatTitles[tdChatId] = title;
            }
            return title;
        }
        catch (TdException) { return string.Empty; }
    }

    private async Task<string> ForwardedFromAsync(TdClient client, JsonElement message, CancellationToken token)
    {
        var forwardInfo = Td.Get(message, "forward_info");
        var origin = Td.Get(forwardInfo, "origin");
        if (!Td.Has(forwardInfo, "origin")) return string.Empty;

        string name;
        switch (Td.Type(origin))
        {
            case "messageOriginUser":
                name = await UserNameAsync(client, Td.Long(origin, "sender_user_id"), token);
                break;
            case "messageOriginHiddenUser":
                name = Td.Str(origin, "sender_name");
                break;
            case "messageOriginChat":
            {
                name = await ChatTitleAsync(client, Td.Long(origin, "sender_chat_id"), token);
                var signature = Td.Str(origin, "author_signature");
                if (signature.Length > 0) name = name.Length == 0 ? signature : $"{name} · {signature}";
                break;
            }
            case "messageOriginChannel":
            {
                name = await ChatTitleAsync(client, Td.Long(origin, "chat_id"), token);
                var signature = Td.Str(origin, "author_signature");
                if (signature.Length > 0) name = name.Length == 0 ? signature : $"{name} · {signature}";
                break;
            }
            default:
                name = string.Empty;
                break;
        }

        return string.IsNullOrWhiteSpace(name) ? "Telegram message" : name.Trim();
    }

    private static TelegramFormattedText MessageText(JsonElement message, bool hasFile)
    {
        var content = Td.Get(message, "content");
        var type = Td.Type(content);
        var formatted = TelegramFormattedTextParser.Parse(Td.Get(content, type == "messageText" ? "text" : "caption"));
        if (formatted.Text.Length > 0 || hasFile) return formatted;

        var fallback = type switch
        {
            "messagePhoto" => "Photo",
            "messageVoiceNote" => "Voice message",
            "messageVideo" => "Video",
            "messageSticker" => "Sticker",
            "messageAnimation" => "GIF",
            "messageVideoNote" => "Video message",
            "messageContact" => "👤 Contact",
            "messageLocation" or "messageVenue" => "📍 Location",
            "messagePoll" => "📊 Poll",
            "messageDice" => "🎲 Dice",
            "messageDocument" or "messageAudio" => string.Empty,
            _ => string.Empty
        };
        return new TelegramFormattedText(fallback, Array.Empty<TelegramTextEntity>());
    }

    private static TelegramMediaItem? ToMediaItem(long chatId, JsonElement message, bool chatProtected, bool includeMedia = false)
    {
        var content = Td.Get(message, "content");
        var type = Td.Type(content);
        JsonElement file, thumb = default;
        string name, mime, audioTitle = string.Empty, performer = string.Empty;
        var duration = 0;
        string kind = string.Empty;
        int width = 0, height = 0;
        if (includeMedia && type is "messageVideo" or "messageAnimation")
        {
            var video = Td.Get(content, type == "messageVideo" ? "video" : "animation");
            file = Td.Get(video, type == "messageVideo" ? "video" : "animation");
            name = Td.Str(video, "file_name");
            mime = Td.Str(video, "mime_type");
            duration = Td.Int(video, "duration");
            width = Td.Int(video, "width"); height = Td.Int(video, "height");
            thumb = Td.Get(video, "thumbnail");
            kind = type == "messageVideo" ? "video" : "animation";
        }
        else if (includeMedia && type == "messageVideoNote")
        {
            var note = Td.Get(content, "video_note");
            file = Td.Get(note, "video");
            name = "video-note.mp4"; mime = "video/mp4";
            duration = Td.Int(note, "duration");
            width = height = Td.Int(note, "length");
            thumb = Td.Get(note, "thumbnail");
            kind = "videonote";
        }
        else if (includeMedia && type == "messageVoiceNote")
        {
            var voice = Td.Get(content, "voice_note");
            file = Td.Get(voice, "voice");
            name = "voice-message.ogg"; mime = Td.Str(voice, "mime_type");
            duration = Td.Int(voice, "duration");
            kind = "voice";
        }
        else if (type == "messageDocument")
        {
            var doc = Td.Get(content, "document");
            file = Td.Get(doc, "document");
            name = Td.Str(doc, "file_name");
            mime = Td.Str(doc, "mime_type");
            thumb = Td.Get(doc, "thumbnail");
        }
        else if (type == "messageAudio")
        {
            var audio = Td.Get(content, "audio");
            file = Td.Get(audio, "audio");
            name = Td.Str(audio, "file_name");
            mime = Td.Str(audio, "mime_type");
            audioTitle = Td.Str(audio, "title");
            performer = Td.Str(audio, "performer");
            duration = Td.Int(audio, "duration");
            thumb = Td.Get(audio, "album_cover_thumbnail");
        }
        else return null;
        if (!Td.Has(file, "id")) return null;
        var size = Td.Long(file, "size");
        if (size == 0) size = Td.Long(file, "expected_size");
        var isProtected = chatProtected || (Td.Has(message, "can_be_saved") && !Td.Bool(message, "can_be_saved"));
        return new TelegramMediaItem(
            chatId, Td.ToServerMessageId(Id(message)), Td.Long(message, "media_album_id"),
            DateTimeOffset.FromUnixTimeSeconds(Td.Long(message, "date")),
            name, mime, size, duration, audioTitle, performer,
            Td.Str(Td.Get(content, "caption"), "text"), isProtected, Td.Has(thumb, "file"), kind, width, height);
    }

    public async Task SendTextAsync(long chatId, string text, long replyToMessageId = 0, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var client = await ClientAsync(cancellationToken);
        var chat = await EntryAsync(chatId, cancellationToken);
        var request = Td.Request("sendMessage", ("chat_id", chat.TdId),
            ("input_message_content", Td.Obj("inputMessageText", ("text", Td.Obj("formattedText", ("text", text.Trim()))))));
        if (replyToMessageId > 0)
            request["reply_to"] = Td.Obj("inputMessageReplyToMessage", ("message_id", Td.ToTdMessageId(replyToMessageId)));
        await CallAsync(client, request, cancellationToken);
    }

    /// <summary>Deletes your own messages for everyone.</summary>
    public async Task DeleteMessagesAsync(long chatId, IReadOnlyList<long> messageIds, CancellationToken cancellationToken = default)
    {
        if (messageIds.Count == 0) return;
        var client = await ClientAsync(cancellationToken);
        var chat = await EntryAsync(chatId, cancellationToken);
        await CallAsync(client, Td.Request("deleteMessages", ("chat_id", chat.TdId),
            ("message_ids", messageIds.Select(Td.ToTdMessageId).Select(x => (object)x.ToString()).ToArray()), ("revoke", true)), cancellationToken);
    }

    public async Task ForwardMessagesAsync(long fromChatId, IReadOnlyList<long> messageIds, long toChatId, CancellationToken cancellationToken = default)
    {
        if (messageIds.Count == 0) return;
        var client = await ClientAsync(cancellationToken);
        var from = await EntryAsync(fromChatId, cancellationToken);
        var to = await EntryAsync(toChatId, cancellationToken);
        await CallAsync(client, Td.Request("forwardMessages", ("chat_id", to.TdId), ("from_chat_id", from.TdId),
            ("message_ids", messageIds.Select(Td.ToTdMessageId).Select(x => (object)x.ToString()).ToArray())), cancellationToken);
    }

    /// <summary>The photo size to show in a chat: about 320 px wide, never the original.</summary>
    private static JsonElement? PickPhotoSize(JsonElement photo)
    {
        JsonElement? best = null;
        foreach (var size in Td.Items(photo, "sizes"))
        {
            var w = Td.Int(size, "width");
            if (best is null) { best = size; continue; }
            var bw = Td.Int(best.Value, "width");
            if ((bw < 300 && w > bw) || (w >= 300 && w < bw)) best = size;
        }
        return best;
    }

    public async Task<byte[]?> DownloadMessagePreviewAsync(long chatId, long messageId, CancellationToken cancellationToken = default)
    {
        var client = await ClientAsync(cancellationToken);
        var chat = await EntryAsync(chatId, cancellationToken);
        JsonElement message;
        try { message = await client.SendAsync(Td.Request("getMessage", ("chat_id", chat.TdId), ("message_id", Td.ToTdMessageId(messageId))), cancellationToken); }
        catch (TdException) { return null; }
        var content = Td.Get(message, "content");
        JsonElement fileRef = default;
        switch (Td.Type(content))
        {
            case "messagePhoto":
                if (PickPhotoSize(Td.Get(content, "photo")) is { } size) fileRef = Td.Get(size, "photo");
                break;
            case "messageAudio": fileRef = Td.Get(Td.Get(Td.Get(content, "audio"), "album_cover_thumbnail"), "file"); break;
            case "messageDocument": fileRef = Td.Get(Td.Get(Td.Get(content, "document"), "thumbnail"), "file"); break;
            case "messageVideo": fileRef = Td.Get(Td.Get(Td.Get(content, "video"), "thumbnail"), "file"); break;
            case "messageAnimation": fileRef = Td.Get(Td.Get(Td.Get(content, "animation"), "thumbnail"), "file"); break;
            case "messageVideoNote": fileRef = Td.Get(Td.Get(Td.Get(content, "video_note"), "thumbnail"), "file"); break;
        }
        var fileId = Td.Int(fileRef, "id");
        if (fileId == 0) return null;
        var path = await TelegramFiles.DownloadAsync(account, client, fileId, null, cancellationToken);
        return path is not null && File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken) : null;
    }

    // ---- search ------------------------------------------------------------------------------------------------

    private async Task<List<JsonElement>> SearchAsync(TdClient client, string query, string filterType, int limit, CancellationToken token)
    {
        var answer = await CallAsync(client, Td.Request("searchMessages", ("query", query.Trim()), ("offset", string.Empty),
            ("limit", Math.Clamp(limit, 1, 100)), ("filter", Td.Obj(filterType))), token);
        return Td.Items(answer, "messages").ToList();
    }

    public async Task<IReadOnlyList<TelegramFileHit>> SearchFilesAsync(string query, int limit, CancellationToken cancellationToken = default)
    {
        var messages = await SearchMessagesAsync(query, limit, cancellationToken);
        return messages.Where(h => h.Kind == TelegramSearchHitKind.Audio)
            .Select(h => new TelegramFileHit(new TelegramMediaItem(h.ChatId, h.MessageId, 0, h.Date, h.Title, string.Empty, 0, 0, h.Title, string.Empty, h.Caption, h.IsProtected), h.ChatTitle))
            .ToList();
    }

    /// <summary>Searches your chats for audio, archives and photos by name or caption.</summary>
    public async Task<IReadOnlyList<TelegramSearchHit>> SearchMessagesAsync(string query, int limit, CancellationToken cancellationToken = default)
    {
        var client = await ClientAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(query)) return [];
        await ListChatsAsync(cancellationToken);
        var hits = new List<TelegramSearchHit>();
        var seen = new HashSet<(long, long)>();
        foreach (var filter in new[] { "searchMessagesFilterAudio", "searchMessagesFilterDocument", "searchMessagesFilterPhoto" })
        {
            foreach (var message in await SearchAsync(client, query, filter, limit, cancellationToken))
            {
                var legacy = Td.ToCatalogueChatId(Td.Long(message, "chat_id"));
                ChatEntry? chat;
                lock (_chats) _chats.TryGetValue(legacy, out chat);
                if (chat is null || !seen.Add((legacy, Td.ToServerMessageId(Id(message))))) continue;
                var isProtected = chat.Protected || (Td.Has(message, "can_be_saved") && !Td.Bool(message, "can_be_saved"));
                if (isProtected) continue;
                var caption = Td.Str(Td.Get(Td.Get(message, "content"), "caption"), "text");
                var server = Td.ToServerMessageId(Id(message));
                var date = DateTimeOffset.FromUnixTimeSeconds(Td.Long(message, "date"));
                if (Td.Type(Td.Get(message, "content")) == "messagePhoto")
                {
                    hits.Add(new TelegramSearchHit(legacy, chat.Title, chat.Kind, server, date,
                        IsAudiobookCoverCaption(caption) ? TelegramSearchHitKind.AudiobookCover : TelegramSearchHitKind.Picture,
                        FirstCaptionLine(caption, "Photo"), caption));
                    continue;
                }
                if (ToMediaItem(legacy, message, false) is not { } item || !(item.IsAudio || item.IsArchive)) continue;
                hits.Add(new TelegramSearchHit(legacy, chat.Title, chat.Kind, item.MessageId, item.Date, TelegramSearchHitKind.Audio,
                    string.IsNullOrWhiteSpace(item.AudioTitle) ? item.FileName : item.AudioTitle, item.Caption));
            }
        }
        return hits.OrderByDescending(h => h.Date).Take(Math.Clamp(limit, 1, 100) * 3).ToList();
    }

    private static string FirstCaptionLine(string caption, string fallback)
        => caption.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? fallback;

    /// <summary>Recognises the cover-caption format VØRATH sends before an audiobook's audio tracks.</summary>
    private static bool IsAudiobookCoverCaption(string caption)
    {
        var text = caption.TrimStart();
        return text.StartsWith("📖", StringComparison.Ordinal)
            || (caption.Contains("Author:", StringComparison.OrdinalIgnoreCase) && caption.Contains("Narrator:", StringComparison.OrdinalIgnoreCase));
    }

    // ---- files -------------------------------------------------------------------------------------------------

    private async Task<(JsonElement Message, ChatEntry Chat)> FindMessageAsync(TdClient client, TelegramMediaItem item, CancellationToken token)
    {
        ChatEntry chat;
        try { chat = await EntryAsync(item.ChatId, token); }
        catch (InvalidOperationException) { throw new TelegramDownloadException("You no longer have access to this Telegram channel or group."); }
        try
        {
            var message = await client.SendAsync(Td.Request("getMessage", ("chat_id", chat.TdId), ("message_id", Td.ToTdMessageId(item.MessageId))), token);
            return (message, chat);
        }
        catch (TdException) { throw new TelegramDownloadException("This file was removed from the Telegram channel or group."); }
    }

    async Task<Stream> ITelegramProgressiveFileSource.OpenProgressiveReadAsync(
        TelegramMediaItem item, IProgress<long>? downloadedBytes, CancellationToken cancellationToken)
        => await StartProgressiveDownloadAsync(item, downloadedBytes, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Starts a TDLib download and returns a stream as soon as its cache path is available.
    /// Reads from the contiguous downloaded prefix and wait for subsequent bytes as TDLib writes them.
    /// Disposing the stream detaches this observer but deliberately leaves the TDLib download running.
    /// </summary>
    public async Task<TelegramProgressiveFileStream> StartProgressiveDownloadAsync(
        TelegramMediaItem item, IProgress<long>? bytesWritten = null, CancellationToken cancellationToken = default)
    {
        var (client, fileId) = await ResolveFileAsync(item, cancellationToken);
        var progress = bytesWritten is null ? null : new ImmediateProgress(done => bytesWritten.Report(done));
        var session = await TelegramFiles.StartProgressiveAsync(account, client, fileId, progress, cancellationToken);
        try
        {
            // Wait for the first byte so TDLib has materialized the cache file before opening it.
            await session.WaitForPrefixAsync(1, cancellationToken);
            var path = await session.WaitForPathAsync(cancellationToken);
            if (!File.Exists(path))
                throw new TelegramDownloadException("Telegram has not created its progressive cache file yet.");
            return new TelegramProgressiveFileStream(session, path);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>Downloads into TDLib's persistent cache and returns its completed local file path.</summary>
    public async Task<string?> DownloadToCacheAsync(TelegramMediaItem item, IProgress<long> bytesWritten, CancellationToken cancellationToken = default)
    {
        var (client, fileId) = await ResolveFileAsync(item, cancellationToken);
        try
        {
            var progress = new ImmediateProgress(done => bytesWritten.Report(done));
            var local = await TelegramFiles.DownloadAsync(account, client, fileId, progress, cancellationToken);
            if (local is null || !File.Exists(local)) throw new TelegramDownloadException("Telegram could not provide this file. Please retry.");
            return local;
        }
        catch (TdException ex) when (ex.Message.Contains("FLOOD_WAIT", StringComparison.OrdinalIgnoreCase) || ex.Code == 429)
        {
            var digits = new string(ex.Message.Where(char.IsDigit).ToArray());
            throw new TelegramFloodWaitException(int.TryParse(digits, out var s) ? s : 30);
        }
    }

    public async Task<long> GetCachedBytesAsync(TelegramMediaItem item, CancellationToken cancellationToken = default)
    {
        var (client, fileId) = await ResolveFileAsync(item, cancellationToken);
        var file = await client.SendAsync(Td.Request("getFile", ("file_id", fileId)), cancellationToken);
        return Math.Max(0, Td.Long(Td.Get(file, "local"), "downloaded_size"));
    }

    public async Task ReleaseCachedFileAsync(TelegramMediaItem item, CancellationToken cancellationToken = default)
    {
        var (client, fileId) = await ResolveFileAsync(item, cancellationToken);
        await client.SendAsync(Td.Request("deleteFile", ("file_id", fileId)), cancellationToken);
    }

    public async Task RemoveCachedFileAsync(TelegramMediaItem item, CancellationToken cancellationToken = default)
    {
        var (client, fileId) = await ResolveFileAsync(item, cancellationToken);
        try
        {
            await client.SendAsync(
                Td.Request("cancelDownloadFile", ("file_id", fileId), ("only_if_pending", false)),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DiagnosticLog.Write("telegram partial-cache cancel ignored: " + ex.GetType().Name);
        }

        await client.SendAsync(Td.Request("deleteFile", ("file_id", fileId)), cancellationToken);
    }

    private async Task<(TdClient Client, int FileId)> ResolveFileAsync(TelegramMediaItem item, CancellationToken cancellationToken)
    {
        var client = await ClientAsync(cancellationToken);
        var (message, chat) = await FindMessageAsync(client, item, cancellationToken);
        if (chat.Protected || (Td.Has(message, "can_be_saved") && !Td.Bool(message, "can_be_saved")))
            throw new TelegramDownloadException("Telegram marks this file as protected, so it cannot be saved.");
        var content = Td.Get(message, "content");
        var file = Td.Type(content) switch
        {
            "messageDocument" => Td.Get(Td.Get(Td.Get(content, "document"), "document"), "id"),
            "messageAudio" => Td.Get(Td.Get(Td.Get(content, "audio"), "audio"), "id"),
            "messageVideo" => Td.Get(Td.Get(Td.Get(content, "video"), "video"), "id"),
            "messageAnimation" => Td.Get(Td.Get(Td.Get(content, "animation"), "animation"), "id"),
            "messageVideoNote" => Td.Get(Td.Get(Td.Get(content, "video_note"), "video"), "id"),
            "messageVoiceNote" => Td.Get(Td.Get(Td.Get(content, "voice_note"), "voice"), "id"),
            _ => default
        };
        if (file.ValueKind == JsonValueKind.Undefined)
            throw new TelegramDownloadException("This file was removed from the Telegram channel or group.");
        return (client, file.GetInt32());
    }

    public async Task DownloadAsync(TelegramMediaItem item, Stream destination, long resumeFrom, IProgress<long> bytesWritten, CancellationToken cancellationToken = default)
    {
        var client = await ClientAsync(cancellationToken);
        var (message, chat) = await FindMessageAsync(client, item, cancellationToken);
        if (chat.Protected || (Td.Has(message, "can_be_saved") && !Td.Bool(message, "can_be_saved")))
            throw new TelegramDownloadException("Telegram marks this file as protected, so it cannot be saved.");
        var content = Td.Get(message, "content");
        var file = Td.Type(content) switch
        {
            "messageDocument" => Td.Get(Td.Get(Td.Get(content, "document"), "document"), "id"),
            "messageAudio" => Td.Get(Td.Get(Td.Get(content, "audio"), "audio"), "id"),
            "messageVideo" => Td.Get(Td.Get(Td.Get(content, "video"), "video"), "id"),
            "messageAnimation" => Td.Get(Td.Get(Td.Get(content, "animation"), "animation"), "id"),
            "messageVideoNote" => Td.Get(Td.Get(Td.Get(content, "video_note"), "video"), "id"),
            "messageVoiceNote" => Td.Get(Td.Get(Td.Get(content, "voice_note"), "voice"), "id"),
            _ => default
        };
        if (file.ValueKind == JsonValueKind.Undefined)
            throw new TelegramDownloadException("This file was removed from the Telegram channel or group.");
        var fileId = file.GetInt32();

        string? local;
        try
        {
            var progress = new ImmediateProgress(done => bytesWritten.Report(Math.Max(resumeFrom, done)));
            local = await TelegramFiles.DownloadAsync(account, client, fileId, progress, cancellationToken);
        }
        catch (TdException ex) when (ex.Message.Contains("FLOOD_WAIT", StringComparison.OrdinalIgnoreCase))
        {
            var digits = new string(ex.Message.Where(char.IsDigit).ToArray());
            throw new TelegramFloodWaitException(int.TryParse(digits, out var s) ? s : 30);
        }
        if (local is null || !File.Exists(local)) throw new TelegramDownloadException("Telegram could not provide this file. Please retry.");

        // TDLib keeps its own copy; hand the bytes on from where the caller stopped, then free the space.
        await using (var input = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 256 * 1024, useAsync: true))
        {
            input.Seek(resumeFrom, SeekOrigin.Begin);
            var buffer = new byte[256 * 1024];
            var written = resumeFrom;
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                written += read;
                bytesWritten.Report(written);
            }
        }
        try { await client.SendAsync(Td.Request("deleteFile", ("file_id", fileId)), CancellationToken.None); } catch (Exception) { }
    }

    private sealed class ImmediateProgress(Action<long> action) : IProgress<long>
    {
        public void Report(long value) => action(value);
    }

    public async Task<byte[]?> DownloadThumbnailAsync(TelegramMediaItem item, CancellationToken cancellationToken = default)
    {
        var client = await ClientAsync(cancellationToken);
        var (message, _) = await FindMessageAsync(client, item, cancellationToken);
        var content = Td.Get(message, "content");
        var thumb = Td.Type(content) switch
        {
            "messageAudio" => Td.Get(Td.Get(content, "audio"), "album_cover_thumbnail"),
            "messageDocument" => Td.Get(Td.Get(content, "document"), "thumbnail"),
            _ => default
        };
        var fileId = Td.Int(Td.Get(thumb, "file"), "id");
        if (fileId == 0) return null;
        var path = await TelegramFiles.DownloadAsync(account, client, fileId, null, cancellationToken);
        return path is not null && File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken) : null;
    }

    public async Task<byte[]?> DownloadChatPhotoAsync(long chatId, CancellationToken cancellationToken = default)
    {
        var client = await ClientAsync(cancellationToken);
        var chat = await EntryAsync(chatId, cancellationToken);
        if (chat.PhotoFileId == 0) return null;
        var path = await TelegramFiles.DownloadAsync(account, client, chat.PhotoFileId, null, cancellationToken);
        return path is not null && File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken) : null;
    }

    // ---- upload ------------------------------------------------------------------------------------------------

    public async Task UploadAsync(long chatId, TelegramUploadRequest request, IProgress<string> status, CancellationToken cancellationToken = default)
    {
        var client = await ClientAsync(cancellationToken);
        ChatEntry chat;
        try { chat = await EntryAsync(chatId, cancellationToken); }
        catch (InvalidOperationException) { throw new TelegramDownloadException("You no longer have access to this Telegram channel or group."); }

        var temp = account.UploadDirectory;
        Directory.CreateDirectory(temp);
        try
        {
            // 1. Details (with the cover when there is one) and the "about" text as a quoted block.
            if (!request.PlainFile && !request.DetailsAlreadySent)
            {
            status.Report("Sending details…");
            var caption = TelegramUploadCaption.Build(request);
            var entities = caption.QuoteLength > 0
                ? new object[] { Td.Obj("textEntity", ("offset", caption.QuoteOffset), ("length", caption.QuoteLength), ("type", Td.Obj("textEntityTypeExpandableBlockQuote"))) }
                : Array.Empty<object>();
            var formatted = Td.Obj("formattedText", ("text", caption.Text), ("entities", entities));
            if (!string.IsNullOrWhiteSpace(request.CoverPath) && AudioPath.Exists(request.CoverPath))
            {
                var coverPath = await StageUploadFileAsync(request.CoverPath, "cover.jpg", cancellationToken);
                await SendFileAsync(client, chat, "photo", coverPath, formatted, false, null, cancellationToken);
            }
            else
            {
                await SendAndWaitAsync(client, chat, Td.Obj("inputMessageText", ("text", formatted)), null, cancellationToken);
            }
            request.OnDetailsSent?.Invoke();
            }

            // 2. The audio, one message per file, in order.
            var total = request.AudioPaths.Count;
            // The next file is copied to the cache while the current one is being sent, so the network never waits for the disk.
            Task<string> Prepare(int index)
            {
                var source = request.AudioPaths[index];
                var fallback = total == 1 ? SafeName(request.Title) + ".m4b" : $"{SafeName(request.Title)} {index + 1:000}.mp3";
                var name = AudioPath.FileName(source, fallback);
                return StageUploadFileAsync(source, name, cancellationToken);
            }
            var first = Math.Max(0, request.StartPart);
            Task<string>? pending = first < total ? Prepare(first) : null;
            for (var i = first; i < total; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var label = total == 1 ? "Uploading" : $"Uploading {i + 1} of {total}";
                status.Report(label + "…");
                var local = await pending!;
                pending = i + 1 < total ? Prepare(i + 1) : null;
                DiagnosticLog.Write($"telegram upload part {i + 1}/{total}: sending \"{Path.GetFileName(local)}\" ({new FileInfo(local).Length / (1024 * 1024)} MB), plain={request.PlainFile}");
                var sendProgress = new ImmediateProgress(sent => status.Report(sent > 0 ? $"{label}: {sent / (1024 * 1024)} MB sent" : label));
                var playable = !request.PlainFile && new[] { ".mp3", ".m4a", ".m4b", ".aac", ".ogg", ".opus", ".flac" }.Contains(Path.GetExtension(local).ToLowerInvariant());
                if (playable)
                {
                    // A playable music message (player, title, author) instead of a plain document.
                    var audioTitle = total == 1 ? request.Title : $"{request.Title} – Part {i + 1}";
                    var extra = new Dictionary<string, object?> { ["title"] = audioTitle, ["performer"] = request.Author };
                    try { await SendFileAsync(client, chat, "audio", local, null, false, sendProgress, cancellationToken, extra); DiagnosticLog.Write("telegram upload: sent as music"); }
                    catch (Exception audioException) when (audioException is not OperationCanceledException)
                    {
                        DiagnosticLog.Write("Telegram audio send failed, sending as a document: " + audioException.Message);
                        await SendFileAsync(client, chat, "document", local, null, false, sendProgress, cancellationToken);
                    }
                }
                else
                    await SendFileAsync(client, chat, "document", local, null, request.PlainFile, sendProgress, cancellationToken);
                // Keep the content-addressed staged file. Reusing this exact path lets TDLib
                // find its persisted file node and any still-valid partial remote upload.
                request.OnPartSent?.Invoke(i + 1);
            }
            status.Report("Sent to Telegram.");
        }
        finally
        {
            // Deliberately retain staged files. Deleting or renaming an inputFileLocal path
            // would give TDLib a new file identity and lose the chance to reuse uploaded parts.
        }
    }


    /// <summary>
    /// Newer TDLib versions wrap the file ("document":{"@type":"inputDocument","file":…}); older ones take the file directly.
    /// Try the shape the library accepts, remembering which one worked.
    /// </summary>
    private static int _fileShape;

    private static Dictionary<string, object?> FileContent(string kind, string path, int shape, Dictionary<string, object?>? caption, bool plain, Dictionary<string, object?>? extra = null)
    {
        if (kind == "audio")
        {
            var audio = Td.Obj("inputMessageAudio", ("audio", Td.Obj("inputFileLocal", ("path", path))));
            if (extra is not null) foreach (var pair in extra) audio[pair.Key] = pair.Value;
            if (caption is not null) audio["caption"] = caption;
            return audio;
        }
        var local = Td.Obj("inputFileLocal", ("path", path));
        object? inner = shape switch
        {
            0 => local,
            1 => Td.Obj(kind == "photo" ? "inputPhoto" : "inputDocument", ("file", local)),
            _ => Td.Obj(kind == "photo" ? "inputPhoto" : "inputDocument", ("photo", local), ("document", local), ("file", local))
        };
        var content = Td.Obj(kind == "photo" ? "inputMessagePhoto" : "inputMessageDocument", (kind == "photo" ? "photo" : "document", inner));
        if (caption is not null) content["caption"] = caption;
        if (kind != "photo" && plain && shape == 0) content["disable_content_type_detection"] = true;
        return content;
    }

    private async Task SendFileAsync(TdClient client, ChatEntry chat, string kind, string path, Dictionary<string, object?>? caption, bool plain, IProgress<long>? progress, CancellationToken token, Dictionary<string, object?>? extra = null)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var shape = (_fileShape + attempt) % 3;
            try
            {
                await SendAndWaitAsync(client, chat, FileContent(kind, path, shape, caption, plain, extra), progress, token);
                _fileShape = shape;
                return;
            }
            catch (Exception ex) when (ex.Message.Contains("InputFile", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("not specified", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("Can't parse", StringComparison.OrdinalIgnoreCase))
            {
                DiagnosticLog.Write($"Telegram file shape {shape} rejected: {ex.Message}");
                last = ex;
            }
        }
        throw last ?? new TelegramDownloadException("Telegram did not accept the file.");
    }

    /// <summary>
    /// Stages an upload under a content-addressed, stable path. A retry of unchanged content
    /// therefore supplies TDLib the same inputFileLocal path and can reuse its persisted upload node.
    /// </summary>
    private async Task<string> StageUploadFileAsync(string source, string fallbackName, CancellationToken token)
    {
        Directory.CreateDirectory(account.UploadDirectory);
        var sourceName = AudioPath.FileName(source, fallbackName);
        var extension = Path.GetExtension(sourceName).ToLowerInvariant();
        if (extension.Length > 12 || extension.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch != '.'))
            extension = string.Empty;

        var temporary = Path.Combine(account.UploadDirectory, ".stage-" + Guid.NewGuid().ToString("N"));
        try
        {
            string hash;
            long length = 0;
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = AudioPath.OpenRead(source))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true))
            {
                var buffer = new byte[1024 * 1024];
                int read;
                while ((read = await input.ReadAsync(buffer, token)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    digest.AppendData(buffer, 0, read);
                    length += read;
                }
                await output.FlushAsync(token);
            }

            hash = Convert.ToHexString(digest.GetHashAndReset()).ToLowerInvariant();
            // Same content always lands on the same path (so a retry can reuse the partial upload), and the
            // folder is named by the content while the file keeps its real name, which is what Telegram shows.
            var shownName = new string(sourceName.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray()).Trim();
            if (shownName.Length == 0) shownName = hash + extension;
            var folder = Path.Combine(account.UploadDirectory, hash);
            Directory.CreateDirectory(folder);
            var destination = Path.Combine(folder, shownName);
            if (File.Exists(destination))
            {
                var existing = new FileInfo(destination);
                if (existing.Length == length)
                {
                    await using var existingStream = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
                    var existingHash = Convert.ToHexString(await SHA256.HashDataAsync(existingStream, token)).ToLowerInvariant();
                    if (string.Equals(existingHash, hash, StringComparison.Ordinal))
                        return destination;
                }
            }

            File.Move(temporary, destination, overwrite: true);
            return destination;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
        }
    }

    private static async Task CopyOutAsync(string source, string target, CancellationToken token)
    {
        await using var input = AudioPath.OpenRead(source);
        await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true);
        await input.CopyToAsync(output, 1024 * 1024, token);
    }

    /// <summary>Sends one message and waits until Telegram has accepted it (TDLib reports that with an update).</summary>
    private async Task SendAndWaitAsync(TdClient client, ChatEntry chat, Dictionary<string, object?> content, IProgress<long>? progress, CancellationToken token)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // An answer can arrive before we know the pending message's id, so every outcome is remembered by id.
        var outcomes = new System.Collections.Concurrent.ConcurrentDictionary<long, string?>();
        long pendingId = 0;
        var fileId = 0;
        string? failure = null;
        void Check()
        {
            var id = Interlocked.Read(ref pendingId);
            if (id == 0 || !outcomes.TryGetValue(id, out var error)) return;
            failure = error;
            done.TrySetResult(error is null);
        }
        void OnUpdate(JsonElement update)
        {
            switch (Td.Type(update))
            {
                case "updateMessageSendSucceeded":
                    outcomes[Td.Long(update, "old_message_id")] = null;
                    Check();
                    break;
                case "updateMessageSendFailed":
                    outcomes[Td.Long(update, "old_message_id")] = Td.Str(update, "error_message") is { Length: > 0 } text ? text : "UNKNOWN";
                    Check();
                    break;
                case "updateFile":
                    var file = Td.Get(update, "file");
                    var watched = Volatile.Read(ref fileId);
                    if (watched != 0 && Td.Int(file, "id") == watched) progress?.Report(Td.Long(Td.Get(file, "remote"), "uploaded_size"));
                    break;
            }
        }
        account.RawUpdate += OnUpdate;
        try
        {
            // Do not cancel the TDLib request itself: if cancellation races the sendMessage
            // response, we still need its message id to remove the pending message and let
            // TDLib cancel the upload while retaining its reusable partial remote location.
            var sendTask = CallAsync(client,
                Td.Request("sendMessage", ("chat_id", chat.TdId), ("input_message_content", content)),
                CancellationToken.None);
            JsonElement sent;
            try
            {
                sent = await sendTask.WaitAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _ = CancelMessageWhenAcceptedAsync(sendTask, client, chat);
                throw;
            }
            Volatile.Write(ref fileId, Td.Int(Td.Get(Td.Get(Td.Get(sent, "content"), "document"), "document"), "id"));
            Interlocked.Exchange(ref pendingId, Id(sent));
            Check();
            using var registration = token.Register(() => done.TrySetCanceled(token));
            if (!await done.Task) throw new TelegramDownloadException("Telegram did not accept the upload: " + TelegramErrorMessages.Describe(failure));
        }
        catch (OperationCanceledException)
        {
            // Pausing must stop the file being sent, otherwise resuming sends a second copy.
            var id = Interlocked.Read(ref pendingId);
            if (id != 0 && !outcomes.ContainsKey(id))
            {
                try { await CallAsync(client, Td.Request("deleteMessages", ("chat_id", chat.TdId), ("message_ids", new long[] { id }), ("revoke", true)), CancellationToken.None); }
                catch (Exception) { }
            }
            throw;
        }
        finally { account.RawUpdate -= OnUpdate; }
    }

    private static async Task CancelMessageWhenAcceptedAsync(Task<JsonElement> sendTask, TdClient client, ChatEntry chat)
    {
        try
        {
            var sent = await sendTask.ConfigureAwait(false);
            var id = Id(sent);
            if (id <= 0) return;
            await CallAsync(client,
                Td.Request("deleteMessages", ("chat_id", chat.TdId), ("message_ids", new long[] { id }), ("revoke", true)),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Telegram cancelled upload cleanup failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static string SafeName(string title)
    {
        var clean = new string(title.Where(c => !Path.GetInvalidFileNameChars().Contains(c)).ToArray()).Trim();
        return clean.Length == 0 ? "Audiobook" : clean;
    }

    private static string SafeFile(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Length > 120 ? name[^120..] : name;
    }
}
