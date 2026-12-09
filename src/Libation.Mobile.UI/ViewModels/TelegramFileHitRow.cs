using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>A file found by searching messages; tapping it opens the chat it was posted in.</summary>
public sealed class TelegramFileHitRow(TelegramFileHit hit)
{
    public long ChatId { get; } = hit.Item.ChatId;
    public string ChatTitle { get; } = hit.ChatTitle;
    public string Name { get; } = string.IsNullOrWhiteSpace(hit.Item.AudioTitle) ? hit.Item.FileName : hit.Item.AudioTitle;
    public string Details { get; } = $"{hit.ChatTitle} · {hit.Item.Date.LocalDateTime:d MMM yyyy}";
}
