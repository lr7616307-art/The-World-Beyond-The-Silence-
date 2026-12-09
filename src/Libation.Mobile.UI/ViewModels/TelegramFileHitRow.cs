using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>A Telegram search result with its originating chat and exact message location.</summary>
public sealed class TelegramFileHitRow(TelegramSearchHit hit)
{
    public long ChatId { get; } = hit.ChatId;
    public long MessageId { get; } = hit.MessageId;
    public TelegramSearchHitKind Kind { get; } = hit.Kind;
    public string KindLabel { get; } = hit.Kind switch
    {
        TelegramSearchHitKind.AudiobookCover => "Audiobook cover",
        TelegramSearchHitKind.Picture => "Picture",
        _ => "Audio"
    };
    public string Name { get; } = string.IsNullOrWhiteSpace(hit.Title) ? "Untitled result" : hit.Title;
    public string ChatTitle { get; } = hit.ChatTitle;
    public string Caption { get; } = hit.Caption;
    public bool HasCaption => !string.IsNullOrWhiteSpace(Caption);
    public string Details { get; } = $"{hit.ChatKind} · {hit.ChatTitle} · Message #{hit.MessageId} · {hit.Date.LocalDateTime:d MMM yyyy}";
}
