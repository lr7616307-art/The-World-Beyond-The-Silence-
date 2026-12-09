using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Layout;
using Avalonia.Media;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>One message in a chat: a text bubble, or a file bubble that can be ticked to add to the library.</summary>
public sealed class TelegramMessageRow(TelegramChatMessage message, bool showSender) : INotifyPropertyChanged
{
    private static readonly IBrush Mine = new SolidColorBrush(Color.Parse("#3A2B66"));
    private static readonly IBrush Theirs = new SolidColorBrush(Color.Parse("#1F1A2C"));
    private static readonly IBrush Picked = new SolidColorBrush(Color.Parse("#5B3FA8"));
    private bool _isSelected;

    public long MessageId { get; } = message.Id;
    public bool IsFile { get; } = message.File is not null;
    public string Text { get; } = message.Text;
    public bool HasText { get; } = !string.IsNullOrWhiteSpace(message.Text);
    public string Sender { get; } = showSender && !message.Outgoing ? message.Sender : string.Empty;
    public bool HasSender => Sender.Length > 0;
    public string Time { get; } = message.Date.LocalDateTime.ToString("d MMM, HH:mm");
    public HorizontalAlignment Align { get; } = message.Outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    public string FileName { get; } = message.File is null ? string.Empty
        : string.IsNullOrWhiteSpace(message.File.AudioTitle) ? message.File.FileName : message.File.AudioTitle;
    public string Details { get; } = message.File is null ? string.Empty : string.Join(" · ", new[]
    {
        message.File.SizeBytes > 0 ? $"{message.File.SizeBytes / (1024d * 1024):0.0} MB" : "",
        message.File.DurationSeconds > 0 ? TimeSpan.FromSeconds(message.File.DurationSeconds).ToString(message.File.DurationSeconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss") : ""
    }.Where(x => x.Length > 0));
    private readonly bool _outgoing = message.Outgoing;
    public IBrush Fill => _isSelected ? Picked : _outgoing ? Mine : Theirs;
    public string SelectionMark => _isSelected ? "✓" : IsFile ? "○" : "";
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected == value) return; _isSelected = value; Raise(); Raise(nameof(SelectionMark)); Raise(nameof(Fill)); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
