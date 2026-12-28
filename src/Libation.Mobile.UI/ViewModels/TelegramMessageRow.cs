using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Layout;
using Avalonia.Media;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>One message in a chat, drawn like a Telegram X bubble: text, photo, or an audio / zip file card.</summary>
public sealed class TelegramMessageRow(TelegramChatMessage message, bool showSender, string replyText = "", string replyTitle = "", bool isSearchMatch = false) : INotifyPropertyChanged
{
    private static readonly IBrush Mine = new SolidColorBrush(Color.Parse(ThemeMap.Map("#2B5278")));
    private static readonly IBrush Theirs = new SolidColorBrush(Color.Parse(ThemeMap.Map("#182533")));
    private static readonly IBrush PickedRow = new SolidColorBrush(Color.Parse(ThemeMap.Map("#553390EC")));
    private static readonly IBrush SearchMatchBorder = new SolidColorBrush(Color.Parse(ThemeMap.Map("#A68CFF")));
    private static readonly IBrush NormalBubbleBorder = new SolidColorBrush(Color.Parse(ThemeMap.Map("#304252")));
    private static readonly IBrush Clear = Brushes.Transparent;
    private static readonly string[] SenderColors = ["#FF8A80", "#A5D6A7", "#FFD180", "#80D8FF", "#CFB3FF", "#F48FB1", "#80CBC4", "#FFAB91"];
    private bool _isSelected, _selectMode, _showDate;
    private readonly bool _showGroupSender = showSender;
    private bool _senderVisible = showSender && !message.Outgoing;
    private Avalonia.CornerRadius _bubbleCorners = message.Outgoing
        ? new Avalonia.CornerRadius(16, 16, 4, 16)
        : new Avalonia.CornerRadius(16, 16, 16, 4);
    private string? _previewPath;
    private string _deliveryStatus = string.Empty;
    private string _replyText = replyText;
    private string _replyTitle = replyTitle;

    public TelegramChatMessage Message { get; } = message;
    public long MessageId => Message.Id;
    public bool IsSearchMatch { get; } = isSearchMatch;
    public IBrush BubbleBorderBrush => IsSearchMatch ? SearchMatchBorder : NormalBubbleBorder;
    public Avalonia.Thickness BubbleBorderThickness => IsSearchMatch ? new Avalonia.Thickness(2) : new Avalonia.Thickness(1);
    public bool Outgoing => Message.Outgoing;
    public bool IsFile { get; } = message.File is not null;
    public bool IsPhoto { get; } = message.IsPhoto;
    public bool IsVideo { get; } = message.File is { IsVideo: true };
    public bool HasFileCard => IsFile && !IsVideo;
    public bool IsRoundVideo { get; } = message.File is { MediaKind: "videonote" };
    public double VideoWidth { get; } = message.File is { IsVideo: true } v ? (v.MediaKind == "videonote" ? 200 : ScaleW(v.Width, v.Height)) : 0;
    public double VideoHeight { get; } = message.File is { IsVideo: true } v ? (v.MediaKind == "videonote" ? 200 : ScaleH(v.Width, v.Height)) : 0;
    public Avalonia.CornerRadius VideoCorners { get; } = message.File is { MediaKind: "videonote" } ? new Avalonia.CornerRadius(100) : new Avalonia.CornerRadius(8);
    public string DurationBadge { get; } = message.File is { IsVideo: true, DurationSeconds: > 0 } d
        ? TimeSpan.FromSeconds(d.DurationSeconds).ToString(d.DurationSeconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss") : string.Empty;
    public bool HasDurationBadge => DurationBadge.Length > 0;
    public string VideoSize => message.File is { IsVideo: true, SizeBytes: > 0 } sz ? $"{sz.SizeBytes / (1024d * 1024):0.0} MB" : string.Empty;
    public bool IsImportable { get; } = message.File is { } f && (f.IsAudio || f.IsArchive) && !f.IsProtected;
    public string Text { get; } = message.Text;
    public IReadOnlyList<TelegramTextEntity> TextEntities { get; } = message.Entities ?? Array.Empty<TelegramTextEntity>();
    public bool HasText { get; } = !string.IsNullOrWhiteSpace(message.Text);
    public string ForwardedFromLabel { get; } = string.IsNullOrWhiteSpace(message.ForwardedFrom) ? string.Empty : "Forwarded from " + message.ForwardedFrom;
    public bool HasForwardedFrom => ForwardedFromLabel.Length > 0;
    public string Sender => _senderVisible ? Message.Sender : string.Empty;
    public bool HasSender => Sender.Length > 0;
    public bool ShowsSenderInThisChat => _showGroupSender;
    public IBrush SenderBrush { get; } = new SolidColorBrush(Color.Parse(
        SenderColors[(int)((uint)(message.Sender ?? string.Empty).GetHashCode() % SenderColors.Length)]));
    public string Time { get; } = message.Date.LocalDateTime.ToString("h:mm tt").ToLowerInvariant();
    public string MetaLine => _deliveryStatus.Length == 0 ? Time : $"{Time} · {_deliveryStatus}";
    public string SortKeyDay { get; } = message.Date.LocalDateTime.ToString("yyyyMMdd");
    public string DateHeader { get; } = DateLabel(message.Date.LocalDateTime);
    public string ReplyText => _replyText;
    public string ReplyTitle => _replyTitle;
    public bool HasReply => !string.IsNullOrWhiteSpace(_replyText);
    public HorizontalAlignment Align { get; } = message.Outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    public string FileName { get; } = message.File is null ? string.Empty
        : string.IsNullOrWhiteSpace(message.File.AudioTitle) ? message.File.FileName : message.File.AudioTitle;
    public string Details { get; } = message.File is null ? string.Empty : string.Join(" · ", new[]
    {
        message.File.SizeBytes > 0 ? $"{message.File.SizeBytes / (1024d * 1024):0.0} MB" : "",
        message.File.DurationSeconds > 0 ? TimeSpan.FromSeconds(message.File.DurationSeconds).ToString(message.File.DurationSeconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss") : ""
    }.Where(x => x.Length > 0));
    public string FileGlyph { get; } = message.File is null ? "" : "↓";
    public bool CanDownloadFile { get; } = message.File is { IsProtected: false };
    public Avalonia.CornerRadius BubbleCorners
    {
        get => _bubbleCorners;
        private set { if (_bubbleCorners.Equals(value)) return; _bubbleCorners = value; Raise(); }
    }
    public double PhotoWidth { get; } = ScaleW(message.PhotoWidth, message.PhotoHeight);
    public double PhotoHeight { get; } = ScaleH(message.PhotoWidth, message.PhotoHeight);
    public IBrush Fill => Outgoing ? Mine : Theirs;
    public IBrush RowFill => _isSelected ? PickedRow : Clear;

    public string? PreviewPath { get => _previewPath; set { if (_previewPath == value) return; _previewPath = value; Raise(); Raise(nameof(HasPreview)); Raise(nameof(NoPreview)); } }
    public bool HasPreview => !string.IsNullOrEmpty(_previewPath);
    public bool NoPreview => !HasPreview;
    public bool NeedsPreview => IsPhoto || Message.File is { HasThumbnail: true };

    /// <summary>Updates sender labels and corner shapes when adjacent messages belong to one short group.</summary>
    public void SetGrouping(bool groupedWithPrevious, bool groupedWithNext)
    {
        var showSender = _showGroupSender && !Outgoing && !groupedWithPrevious;
        if (_senderVisible != showSender)
        {
            _senderVisible = showSender;
            Raise(nameof(Sender));
            Raise(nameof(HasSender));
        }

        BubbleCorners = Outgoing
            ? new Avalonia.CornerRadius(16, groupedWithPrevious ? 4 : 16, groupedWithNext ? 16 : 4, 16)
            : new Avalonia.CornerRadius(groupedWithPrevious ? 4 : 16, 16, 16, groupedWithNext ? 16 : 4);
    }

    public void SetDeliveryStatus(string status)
    {
        if (_deliveryStatus == status) return;
        _deliveryStatus = status;
        Raise(nameof(MetaLine));
    }

    public void SetReplyPreview(string title, string text)
    {
        title ??= string.Empty;
        text ??= string.Empty;
        var changed = false;
        if (_replyTitle != title)
        {
            _replyTitle = title;
            Raise(nameof(ReplyTitle));
            changed = true;
        }
        if (_replyText != text)
        {
            _replyText = text;
            Raise(nameof(ReplyText));
            changed = true;
        }
        if (changed) Raise(nameof(HasReply));
    }

    /// <summary>The order this message was picked in; imports keep it.</summary>
    public int SelectionOrder { get; set; }
    public bool ShowDate { get => _showDate; set { if (_showDate == value) return; _showDate = value; Raise(); } }
    public bool SelectMode { get => _selectMode; set { if (_selectMode == value) return; _selectMode = value; Raise(); } }
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected == value) return; _isSelected = value; Raise(); Raise(nameof(RowFill)); }
    }

    private static double ScaleW(int w, int h) => w <= 0 || h <= 0 ? 240 : Math.Min(260, w >= h ? Math.Min(w, 260) : Math.Max(120, 260.0 * w / h * 0.8));
    private static double ScaleH(int w, int h)
    {
        if (w <= 0 || h <= 0) return 180;
        var width = ScaleW(w, h);
        return Math.Clamp(width * h / w, 80, 340);
    }

    private static string DateLabel(DateTime local)
    {
        var today = DateTime.Now.Date;
        if (local.Date == today) return "Today";
        if (local.Date == today.AddDays(-1)) return "Yesterday";
        return local.Year == today.Year ? local.ToString("d MMMM") : local.ToString("d MMMM yyyy");
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
