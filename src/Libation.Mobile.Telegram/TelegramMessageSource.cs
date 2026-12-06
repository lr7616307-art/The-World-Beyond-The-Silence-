using Libation.Mobile.Core;
using TL;

namespace Libation.Mobile.Telegram;

/// <summary>
/// Reads the user's chats and their audio/archive files through WTelegramClient.
/// Reads metadata only. Voice notes and files Telegram protects from saving are never listed.
/// </summary>
public sealed class TelegramMessageSource(TelegramAccountService account) : ITelegramMessageSource, ITelegramFileSource
{
    private readonly Dictionary<long, InputPeer> _peers = [];
    private readonly Dictionary<long, bool> _chatProtected = [];

    public async Task<IReadOnlyList<TelegramChatInfo>> ListChatsAsync(CancellationToken cancellationToken = default)
    {
        var client = await RequireClientAsync(cancellationToken);
        var dialogs = await Call(() => client.Messages_GetAllDialogs());
        var result = new List<TelegramChatInfo>();
        foreach (var (id, chat) in dialogs.chats)
        {
            if (!chat.IsActive) continue;
            var kind = chat is Channel ch0 && ch0.flags.HasFlag(Channel.Flags.broadcast) ? "Channel" : "Group";
            result.Add(new TelegramChatInfo(id, chat.Title ?? $"Chat {id}", kind));
            _peers[id] = chat.ToInputPeer();
            _chatProtected[id] = (chat is Channel ch1 && ch1.flags.HasFlag(Channel.Flags.noforwards))
                || (chat is Chat ch2 && ch2.flags.HasFlag(Chat.Flags.noforwards));
        }
        return result.OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<TelegramHistoryPage> ReadPageAsync(long chatId, long offsetId, long minId, int limit, CancellationToken cancellationToken = default)
    {
        var client = await RequireClientAsync(cancellationToken);
        if (!_peers.ContainsKey(chatId)) await ListChatsAsync(cancellationToken);
        if (!_peers.TryGetValue(chatId, out var peer))
            throw new InvalidOperationException("This chat is no longer available.");
        var chatProtected = _chatProtected.GetValueOrDefault(chatId);

        var history = await Call(() => client.Messages_GetHistory(peer, offset_id: (int)offsetId, limit: limit, min_id: (int)minId));
        var items = new List<TelegramMediaItem>();
        long oldest = 0, newest = 0;
        var read = 0;
        foreach (var message in history.Messages.OfType<Message>())
        {
            read++;
            if (oldest == 0 || message.id < oldest) oldest = message.id;
            if (message.id > newest) newest = message.id;
            if (message.media is not MessageMediaDocument { document: Document document }) continue;
            var attributes = document.attributes ?? [];
            var audio = attributes.OfType<DocumentAttributeAudio>().FirstOrDefault();
            if (audio is { flags: var f } && f.HasFlag(DocumentAttributeAudio.Flags.voice)) continue; // voice notes
            var name = attributes.OfType<DocumentAttributeFilename>().FirstOrDefault()?.file_name ?? string.Empty;
            var isProtected = chatProtected || message.flags.HasFlag(Message.Flags.noforwards);
            items.Add(new TelegramMediaItem(
                chatId, message.id, message.grouped_id, new DateTimeOffset(message.Date, TimeSpan.Zero),
                name, document.mime_type ?? string.Empty, document.size,
                audio is null ? 0 : (int)audio.duration,
                audio?.title ?? string.Empty, audio?.performer ?? string.Empty,
                message.message ?? string.Empty, isProtected));
        }
        return new TelegramHistoryPage(items, oldest, newest, read);
    }

    public async Task DownloadAsync(TelegramMediaItem item, Stream destination, IProgress<long> bytesWritten, CancellationToken cancellationToken = default)
    {
        var client = await RequireClientAsync(cancellationToken);
        if (!_peers.ContainsKey(item.ChatId)) await ListChatsAsync(cancellationToken);
        if (!_peers.TryGetValue(item.ChatId, out var peer))
            throw new TelegramDownloadException("You no longer have access to this Telegram chat.");

        var fetched = await Call(() => client.GetMessages(peer, new InputMessageID { id = (int)item.MessageId }));
        var message = fetched.Messages.OfType<Message>().FirstOrDefault();
        if (message?.media is not MessageMediaDocument { document: Document document })
            throw new TelegramDownloadException("This file was removed from the Telegram chat.");
        if (_chatProtected.GetValueOrDefault(item.ChatId) || message.flags.HasFlag(Message.Flags.noforwards))
            throw new TelegramDownloadException("Telegram marks this file as protected, so it cannot be saved.");

        try
        {
            await client.DownloadFileAsync(document, destination, progress: (transmitted, total) => bytesWritten.Report(transmitted))
                .WaitAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not TelegramDownloadException
            && ex.Message.Contains("FLOOD_WAIT", StringComparison.OrdinalIgnoreCase))
        {
            var digits = new string(ex.Message.Where(char.IsDigit).ToArray());
            throw new TelegramFloodWaitException(int.TryParse(digits, out var s) ? s : 60);
        }
    }

    private async Task<WTelegram.Client> RequireClientAsync(CancellationToken cancellationToken)
        => await account.GetConnectedClientAsync(cancellationToken)
           ?? throw new InvalidOperationException("Telegram is not connected.");

    /// <summary>Maps Telegram's FLOOD_WAIT errors to the exception the scan understands.</summary>
    private static async Task<T> Call<T>(Func<Task<T>> request)
    {
        try { return await request(); }
        catch (Exception ex) when (ex.Message.Contains("FLOOD_WAIT", StringComparison.OrdinalIgnoreCase))
        {
            var digits = new string(ex.Message.Where(char.IsDigit).ToArray());
            throw new TelegramFloodWaitException(int.TryParse(digits, out var s) ? s : 60);
        }
    }
}
