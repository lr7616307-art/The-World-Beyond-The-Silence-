using Libation.Mobile.Core;
using TL;

namespace Libation.Mobile.Telegram;

/// <summary>
/// Reads the user's chats and their audio/archive files through WTelegramClient.
/// Reads metadata only. Voice notes and files Telegram protects from saving are never listed.
/// </summary>
public sealed class TelegramMessageSource(TelegramAccountService account) : ITelegramMessageSource, ITelegramFileSource, ITelegramUploader
{
    private readonly Dictionary<long, InputPeer> _peers = [];
    private readonly Dictionary<long, bool> _chatProtected = [];
    private readonly Dictionary<long, ChatBase> _chatObjects = [];

    private int _generation = -1;
    private readonly Dictionary<long, bool> _hasAudio = [];

    /// <summary>Chat data belongs to one account and one connection: drop it when either changes.</summary>
    private void SyncGeneration()
    {
        if (_generation == account.Generation) return;
        _generation = account.Generation;
        _peers.Clear(); _chatProtected.Clear(); _chatObjects.Clear(); _hasAudio.Clear();
    }

    private static bool IsConnectionFailure(Exception ex)
        => ex is not TL.RpcException
        || ex.Message.Contains("AUTH_KEY", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("CONNECTION", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<TelegramChatInfo>> ListChatsAsync(CancellationToken cancellationToken = default)
    {
        var dialogs = await CallAsync(c => c.Messages_GetAllDialogs(), cancellationToken);
        var client = await RequireClientAsync(cancellationToken);
        var result = new List<TelegramChatInfo>();
        var seen = new HashSet<long>();
        // Same order as Telegram itself (most recent first), every chat on one list: groups, channels, people and bots.
        foreach (var dialog in dialogs.dialogs)
        {
            var id = dialog.Peer.ID;
            if (!seen.Add(id)) continue;
            if (dialogs.chats.TryGetValue(id, out var chat))
            {
                if (!chat.IsActive) continue;
                var kind = chat is Channel ch0 && ch0.flags.HasFlag(Channel.Flags.broadcast) ? "Channel" : "Group";
                var canPost = chat switch
                {
                    Channel c => c.flags.HasFlag(Channel.Flags.creator) || c.admin_rights != null,
                    Chat g => g.flags.HasFlag(Chat.Flags.creator) || g.admin_rights != null,
                    _ => false
                };
                _peers[id] = chat.ToInputPeer();
                _chatObjects[id] = chat;
                _chatProtected[id] = (chat is Channel ch1 && ch1.flags.HasFlag(Channel.Flags.noforwards))
                    || (chat is Chat ch2 && ch2.flags.HasFlag(Chat.Flags.noforwards));
                result.Add(new TelegramChatInfo(id, chat.Title ?? $"Chat {id}", kind, HasAudio: true, CanPost: canPost));
            }
            else if (dialogs.users.TryGetValue(id, out var user) && !user.flags.HasFlag(User.Flags.deleted) && user.id != client.User?.id)
            {
                _peers[id] = user.ToInputPeer();
                _chatProtected[id] = false;
                var name = string.Join(' ', new[] { user.first_name, user.last_name }.Where(x => !string.IsNullOrWhiteSpace(x)));
                if (name.Length == 0) name = user.username ?? $"User {id}";
                result.Add(new TelegramChatInfo(id, name, user.flags.HasFlag(User.Flags.bot) ? "Bot" : "Chat", HasAudio: true, CanPost: true));
            }
        }
        if (client.User is { } me)
        {
            _peers[me.id] = new InputPeerSelf();
            _chatProtected[me.id] = false;
            result.Insert(0, new TelegramChatInfo(me.id, "Saved Messages", "Saved Messages", HasAudio: true, CanPost: true));
        }
        return result;
    }

    /// <summary>Messages newer than <paramref name="afterId"/>, oldest first, as text and files.</summary>
    public async Task<TelegramMessagePage> ReadMessagesForwardAsync(long chatId, long afterId, int limit, CancellationToken cancellationToken = default)
    {
        await RequireClientAsync(cancellationToken);
        if (!_peers.ContainsKey(chatId)) await ListChatsAsync(cancellationToken);
        if (!_peers.TryGetValue(chatId, out var peer))
            throw new InvalidOperationException("This chat is no longer available.");
        var chatProtected = _chatProtected.GetValueOrDefault(chatId);
        var history = await CallAsync(c => c.Messages_GetHistory(peer, offset_id: (int)Math.Max(afterId, 1), add_offset: -limit, limit: limit), cancellationToken);
        var messages = new List<TelegramChatMessage>();
        long newest = 0;
        var read = 0;
        foreach (var message in history.Messages.OfType<Message>().OrderBy(m => m.id))
        {
            read++;
            if (message.id > newest) newest = message.id;
            var file = ToMediaItem(chatId, message, chatProtected);
            var text = message.message ?? string.Empty;
            if (file is null && text.Length == 0)
                text = message.media switch
                {
                    MessageMediaPhoto => "Photo",
                    MessageMediaDocument => "Voice message or other file",
                    null => string.Empty,
                    _ => "Attachment"
                };
            if (file is null && text.Length == 0) continue;
            var sender = message.from_id is { } from ? (history.UserOrChat(from) switch
            {
                User u => string.Join(' ', new[] { u.first_name, u.last_name }.Where(x => !string.IsNullOrWhiteSpace(x))),
                ChatBase c => c.Title,
                _ => string.Empty
            }) : string.Empty;
            messages.Add(new TelegramChatMessage(message.id, new DateTimeOffset(message.Date, TimeSpan.Zero),
                message.flags.HasFlag(Message.Flags.out_), sender, text, file));
        }
        return new TelegramMessagePage(messages, newest, read);
    }

    public async Task SendTextAsync(long chatId, string text, CancellationToken cancellationToken = default)
    {
        var client = await RequireClientAsync(cancellationToken);
        if (!_peers.ContainsKey(chatId)) await ListChatsAsync(cancellationToken);
        if (!_peers.TryGetValue(chatId, out var peer))
            throw new InvalidOperationException("This chat is no longer available.");
        if (string.IsNullOrWhiteSpace(text)) return;
        await client.SendMessageAsync(peer, text.Trim());
    }

    public async Task UploadAsync(long chatId, TelegramUploadRequest request, IProgress<string> status, CancellationToken cancellationToken = default)
    {
        var client = await RequireClientAsync(cancellationToken);
        if (!_peers.ContainsKey(chatId)) await ListChatsAsync(cancellationToken);
        if (!_peers.TryGetValue(chatId, out var peer))
            throw new TelegramDownloadException("You no longer have access to this Telegram channel or group.");

        // 1. Details (with the cover when there is one) and the "about" text as a quoted block.
        status.Report("Sending details…");
        var caption = TelegramUploadCaption.Build(request);
        MessageEntity[]? entities = caption.QuoteLength > 0
            ? [new MessageEntityBlockquote { offset = caption.QuoteOffset, length = caption.QuoteLength, flags = MessageEntityBlockquote.Flags.collapsed }]
            : null;
        if (!string.IsNullOrWhiteSpace(request.CoverPath) && AudioPath.Exists(request.CoverPath))
        {
            await using var cover = AudioPath.OpenRead(request.CoverPath);
            var coverFile = await client.UploadFileAsync(cover, "cover.jpg").WaitAsync(cancellationToken);
            await client.SendMessageAsync(peer, caption.Text, new InputMediaUploadedPhoto { file = coverFile }, entities: entities);
        }
        else
        {
            await client.SendMessageAsync(peer, caption.Text, entities: entities);
        }

        // 2. The audio, one message per file, in order.
        var total = request.AudioPaths.Count;
        for (var i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = request.AudioPaths[i];
            var fallback = total == 1 ? SafeName(request.Title) + ".m4b" : $"{SafeName(request.Title)} {i + 1:000}.mp3";
            var name = AudioPath.FileName(path, fallback);
            await using var input = AudioPath.OpenRead(path);
            var length = input.CanSeek ? input.Length : 0;
            var label = total == 1 ? "Uploading" : $"Uploading {i + 1} of {total}";
            var file = await client.UploadFileAsync(input, name,
                (transmitted, size) => status.Report(size > 0 ? (transmitted >= size ? $"{label}: finishing…" : $"{label}: {transmitted * 100 / size}%") : label)).WaitAsync(cancellationToken);
            var mime = MimeFor(name);
            await client.SendMediaAsync(peer, string.Empty, file, mime);
        }
        status.Report("Sent to Telegram.");
    }

    private static string SafeName(string title)
    {
        var clean = new string(title.Where(c => !Path.GetInvalidFileNameChars().Contains(c)).ToArray()).Trim();
        return clean.Length == 0 ? "Audiobook" : clean;
    }

    private static string MimeFor(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".m4b" or ".m4a" => "audio/mp4",
        ".aac" => "audio/aac",
        ".flac" => "audio/flac",
        ".ogg" or ".opus" => "audio/ogg",
        ".wav" => "audio/wav",
        _ => "audio/mpeg"
    };

    public async Task<byte[]?> DownloadChatPhotoAsync(long chatId, CancellationToken cancellationToken = default)
    {
        if (!_chatObjects.TryGetValue(chatId, out var chat)) return null;
        var client = await RequireClientAsync(cancellationToken);
        using var stream = new MemoryStream();
        await client.DownloadProfilePhotoAsync(chat, stream).WaitAsync(cancellationToken);
        return stream.Length > 0 ? stream.ToArray() : null;
    }

    public Task<TelegramHistoryPage> ReadPageAsync(long chatId, long offsetId, long minId, int limit, CancellationToken cancellationToken = default)
        => ReadHistoryAsync(chatId, offsetId, 0, minId, limit, cancellationToken);

    /// <summary>One page of messages newer than <paramref name="afterId"/> (oldest page first), for reading a chat in upload order.</summary>
    public Task<TelegramHistoryPage> ReadForwardAsync(long chatId, long afterId, int limit, CancellationToken cancellationToken = default)
        => ReadHistoryAsync(chatId, Math.Max(afterId, 1), -limit, 0, limit, cancellationToken);

    private async Task<TelegramHistoryPage> ReadHistoryAsync(long chatId, long offsetId, int addOffset, long minId, int limit, CancellationToken cancellationToken)
    {
        await RequireClientAsync(cancellationToken);
        if (!_peers.ContainsKey(chatId)) await ListChatsAsync(cancellationToken);
        if (!_peers.TryGetValue(chatId, out var peer))
            throw new InvalidOperationException("This chat is no longer available.");
        var chatProtected = _chatProtected.GetValueOrDefault(chatId);

        var history = await CallAsync(c => c.Messages_GetHistory(peer, offset_id: (int)offsetId, add_offset: addOffset, limit: limit, min_id: (int)minId), cancellationToken);
        var items = new List<TelegramMediaItem>();
        long oldest = 0, newest = 0;
        var read = 0;
        foreach (var message in history.Messages.OfType<Message>())
        {
            read++;
            if (oldest == 0 || message.id < oldest) oldest = message.id;
            if (message.id > newest) newest = message.id;
            if (ToMediaItem(chatId, message, chatProtected) is { } item) items.Add(item);
        }
        return new TelegramHistoryPage(items, oldest, newest, read);
    }

    private static TelegramMediaItem? ToMediaItem(long chatId, Message message, bool chatProtected)
    {
        if (message.media is not MessageMediaDocument { document: Document document }) return null;
        var attributes = document.attributes ?? [];
        var audio = attributes.OfType<DocumentAttributeAudio>().FirstOrDefault();
        if (audio is { flags: var f } && f.HasFlag(DocumentAttributeAudio.Flags.voice)) return null; // voice notes
        var name = attributes.OfType<DocumentAttributeFilename>().FirstOrDefault()?.file_name ?? string.Empty;
        var isProtected = chatProtected || message.flags.HasFlag(Message.Flags.noforwards);
        return new TelegramMediaItem(
            chatId, message.id, message.grouped_id, new DateTimeOffset(message.Date, TimeSpan.Zero),
            name, document.mime_type ?? string.Empty, document.size,
            audio is null ? 0 : (int)audio.duration,
            audio?.title ?? string.Empty, audio?.performer ?? string.Empty,
            message.message ?? string.Empty, isProtected,
            document.thumbs?.OfType<PhotoSize>().Any() == true);
    }

    /// <summary>Finds audio and archive files by name or caption across all chats.</summary>
    public async Task<IReadOnlyList<TelegramFileHit>> SearchFilesAsync(string query, int limit, CancellationToken cancellationToken = default)
    {
        var messages = await SearchMessagesAsync(query, limit, cancellationToken);
        var files = new List<TelegramFileHit>();
        foreach (var hit in messages.Where(h => h.Kind == TelegramSearchHitKind.Audio))
        {
            // The legacy file search contract is retained for callers that need a TelegramMediaItem.
            if (_peers.TryGetValue(hit.ChatId, out var peer))
            {
                var result = await CallAsync(c => c.GetMessages(peer, new InputMessageID { id = (int)hit.MessageId }), cancellationToken);
                var message = result.Messages.OfType<Message>().FirstOrDefault();
                if (message is not null && ToMediaItem(hit.ChatId, message, false) is { } item)
                    files.Add(new TelegramFileHit(item, hit.ChatTitle));
            }
        }
        return files;
    }

    /// <summary>Searches accessible chats for audio/document metadata and photo captions.</summary>
    public async Task<IReadOnlyList<TelegramSearchHit>> SearchMessagesAsync(string query, int limit, CancellationToken cancellationToken = default)
    {
        await RequireClientAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(query)) return [];

        // Refresh peer/protection data for the current account. Search is deliberately not limited
        // to chats selected for audiobook import.
        var chats = await ListChatsAsync(cancellationToken);
        var chatKinds = chats.ToDictionary(c => c.Id, c => c.Kind);
        var filters = new MessagesFilter[]
        {
            new InputMessagesFilterMusic(),
            new InputMessagesFilterDocument(),
            new InputMessagesFilterPhotos()
        };
        var hits = new List<TelegramSearchHit>();
        var seen = new HashSet<(long ChatId, long MessageId)>();

        foreach (var filter in filters)
        {
            var result = await CallAsync(c => c.Messages_SearchGlobal(query.Trim(), filter, limit: Math.Clamp(limit, 1, 100)), cancellationToken);
            foreach (var message in result.Messages.OfType<Message>())
            {
                var chatId = message.peer_id?.ID ?? 0;
                // Global search can return public results that are not part of this account's
                // dialog list. This feature intentionally covers the account's accessible chats only.
                if (chatId == 0 || !chatKinds.ContainsKey(chatId)
                    || result.UserOrChat(message.peer_id) is not ChatBase chat) continue;
                if (!seen.Add((chatId, message.id))) continue;

                var isProtected = _chatProtected.GetValueOrDefault(chatId)
                    || message.flags.HasFlag(Message.Flags.noforwards);
                if (isProtected) continue;

                var chatTitle = chat.Title ?? $"Chat {chatId}";
                var chatKind = chatKinds.GetValueOrDefault(chatId, chat is Channel channel
                    ? (channel.flags.HasFlag(Channel.Flags.broadcast) ? "Channel" : "Group")
                    : "Group");
                var caption = message.message ?? string.Empty;

                if (message.media is MessageMediaPhoto)
                {
                    hits.Add(new TelegramSearchHit(chatId, chatTitle, chatKind, message.id,
                        new DateTimeOffset(message.Date, TimeSpan.Zero),
                        IsAudiobookCoverCaption(caption) ? TelegramSearchHitKind.AudiobookCover : TelegramSearchHitKind.Picture,
                        FirstCaptionLine(caption, "Photo"), caption));
                    continue;
                }

                if (ToMediaItem(chatId, message, isProtected) is not { } item) continue;
                if (item.IsAudio || item.IsArchive)
                {
                    hits.Add(new TelegramSearchHit(chatId, chatTitle, chatKind, item.MessageId, item.Date,
                        TelegramSearchHitKind.Audio,
                        string.IsNullOrWhiteSpace(item.AudioTitle) ? item.FileName : item.AudioTitle,
                        item.Caption));
                }
                else if (IsImageDocument(item))
                {
                    hits.Add(new TelegramSearchHit(chatId, chatTitle, chatKind, item.MessageId, item.Date,
                        IsAudiobookCoverCaption(caption) ? TelegramSearchHitKind.AudiobookCover : TelegramSearchHitKind.Picture,
                        FirstCaptionLine(caption, string.IsNullOrWhiteSpace(item.FileName) ? "Picture" : item.FileName),
                        caption));
                }
            }
        }

        return hits.OrderByDescending(hit => hit.Date).Take(Math.Clamp(limit, 1, 100) * 3).ToList();
    }

    private static bool IsImageDocument(TelegramMediaItem item)
        => item.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
           || new[] { ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp" }
               .Contains(Path.GetExtension(item.FileName), StringComparer.OrdinalIgnoreCase);

    private static string FirstCaptionLine(string caption, string fallback)
        => caption.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? fallback;

    /// <summary>Recognises the cover-caption format VØRATH sends before an audiobook's audio tracks.</summary>
    private static bool IsAudiobookCoverCaption(string caption)
    {
        var text = caption.TrimStart();
        return text.StartsWith("📖", StringComparison.Ordinal)
            || (caption.Contains("Author:", StringComparison.OrdinalIgnoreCase)
                && caption.Contains("Narrator:", StringComparison.OrdinalIgnoreCase));
    }

    public async Task DownloadAsync(TelegramMediaItem item, Stream destination, long resumeFrom, IProgress<long> bytesWritten, CancellationToken cancellationToken = default)
    {
        var document = await FindDocumentAsync(item, cancellationToken);
        var client = await RequireClientAsync(cancellationToken);
        try
        {
            if (!await TryChunkedAsync(client, document, destination, resumeFrom, bytesWritten, cancellationToken))
            {
                // The file lives on a CDN or the fast path failed: use the library's own downloader from the start.
                destination.SetLength(0);
                destination.Seek(0, SeekOrigin.Begin);
                await client.DownloadFileAsync(document, destination, progress: (transmitted, total) => bytesWritten.Report(transmitted))
                    .WaitAsync(cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not TelegramDownloadException
            && ex.Message.Contains("FLOOD_WAIT", StringComparison.OrdinalIgnoreCase))
        {
            var digits = new string(ex.Message.Where(char.IsDigit).ToArray());
            throw new TelegramFloodWaitException(int.TryParse(digits, out var s) ? s : 60);
        }
    }

    private const int Parallel = 4;

    /// <summary>
    /// Fetches the file in 512 KB pieces, several requests in flight at once (WTelegram's own downloader asks
    /// for one piece at a time, which is slow), writing them in order. Returns false to fall back.
    /// </summary>
    private async Task<bool> TryChunkedAsync(WTelegram.Client client, Document document, Stream destination, long resumeFrom,
        IProgress<long> bytesWritten, CancellationToken token)
    {
        const int chunk = ITelegramFileSource.ChunkSize;
        var size = document.size;
        if (size <= 0) return false;
        WTelegram.Client media;
        try { media = await client.GetClientForDC(document.dc_id, true); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write("telegram fast path: no media connection: " + ex.GetType().Name);
            return false;
        }
        var location = document.ToFileLocation();
        var pending = new Queue<(long Offset, Task<byte[]?> Task)>();
        long nextRequest = resumeFrom, written = resumeFrom;
        try
        {
            while (written < size)
            {
                token.ThrowIfCancellationRequested();
                while (pending.Count < Parallel && nextRequest < size)
                {
                    var offset = nextRequest;
                    pending.Enqueue((offset, FetchChunkAsync(media, location, offset, chunk, token)));
                    nextRequest += chunk;
                }
                var (at, task) = pending.Dequeue();
                var data = await task.WaitAsync(token);
                if (data is null) return false; // CDN redirect
                var expected = (int)Math.Min(chunk, size - at);
                if (data.Length < expected) throw new TelegramDownloadException("The download ended early. Please retry.");
                await destination.WriteAsync(data.AsMemory(0, expected), token);
                written += expected;
                bytesWritten.Report(written);
            }
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not TelegramDownloadException
            && !ex.Message.Contains("FLOOD_WAIT", StringComparison.OrdinalIgnoreCase) && written == resumeFrom)
        {
            // Nothing arrived through the fast path: let the library try.
            DiagnosticLog.Write("telegram fast path failed: " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
        finally
        {
            // Pieces still in flight after a pause: let them end quietly.
            foreach (var entry in pending) _ = entry.Task.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
        }
    }

    private static async Task<byte[]?> FetchChunkAsync(WTelegram.Client media, InputFileLocationBase location, long offset, int limit, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var result = await media.Upload_GetFile(location, offset, limit);
                return result is Upload_File file ? file.bytes : null;
            }
            catch (Exception ex) when (attempt < 3 && ex is not OperationCanceledException
                && !ex.Message.Contains("FLOOD_WAIT", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(400 * (attempt + 1)), token);
            }
        }
    }

    private async Task<Document> FindDocumentAsync(TelegramMediaItem item, CancellationToken cancellationToken)
    {
        await RequireClientAsync(cancellationToken);
        if (!_peers.ContainsKey(item.ChatId)) await ListChatsAsync(cancellationToken);
        if (!_peers.TryGetValue(item.ChatId, out var peer))
            throw new TelegramDownloadException("You no longer have access to this Telegram channel or group.");

        var fetched = await CallAsync(c => c.GetMessages(peer, new InputMessageID { id = (int)item.MessageId }), cancellationToken);
        var message = fetched.Messages.OfType<Message>().FirstOrDefault();
        if (message?.media is not MessageMediaDocument { document: Document document })
            throw new TelegramDownloadException("This file was removed from the Telegram channel or group.");
        if (_chatProtected.GetValueOrDefault(item.ChatId) || message.flags.HasFlag(Message.Flags.noforwards))
            throw new TelegramDownloadException("Telegram marks this file as protected, so it cannot be saved.");
        return document;
    }

    public async Task<byte[]?> DownloadThumbnailAsync(TelegramMediaItem item, CancellationToken cancellationToken = default)
    {
        var document = await FindDocumentAsync(item, cancellationToken);
        var thumb = document.thumbs?.OfType<PhotoSize>().OrderByDescending(t => t.w).FirstOrDefault();
        if (thumb is null) return null;
        var client = await RequireClientAsync(cancellationToken);
        using var stream = new MemoryStream();
        await client.DownloadFileAsync(document, stream, thumb).WaitAsync(cancellationToken);
        return stream.Length > 0 ? stream.ToArray() : null;
    }

    private async Task<WTelegram.Client> RequireClientAsync(CancellationToken cancellationToken)
    {
        var client = await account.GetConnectedClientAsync(cancellationToken)
            ?? throw new InvalidOperationException("Could not reach Telegram. Check your connection and try again.");
        SyncGeneration();
        return client;
    }

    /// <summary>
    /// Runs one request. A dropped connection is rebuilt from the saved session and the request retried once;
    /// FLOOD_WAIT becomes the exception the scan understands.
    /// </summary>
    private async Task<T> CallAsync<T>(Func<WTelegram.Client, Task<T>> request, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var client = await RequireClientAsync(cancellationToken);
            try { return await request(client); }
            catch (Exception ex) when (ex is not OperationCanceledException && ex.Message.Contains("FLOOD_WAIT", StringComparison.OrdinalIgnoreCase))
            {
                var digits = new string(ex.Message.Where(char.IsDigit).ToArray());
                throw new TelegramFloodWaitException(int.TryParse(digits, out var s) ? s : 60);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt == 0 && IsConnectionFailure(ex))
            {
                DiagnosticLog.Write("telegram request failed, reconnecting: " + ex.GetType().Name + ": " + ex.Message);
                await account.ResetConnectionAsync(cancellationToken);
            }
        }
    }
}
