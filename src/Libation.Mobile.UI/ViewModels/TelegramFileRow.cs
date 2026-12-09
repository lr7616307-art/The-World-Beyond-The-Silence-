using System.ComponentModel;
using System.Runtime.CompilerServices;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>One audio file of a Telegram channel or group, with a tick box.</summary>
public sealed class TelegramFileRow(TelegramMediaItem item) : INotifyPropertyChanged
{
    private bool _isSelected;
    public long MessageId { get; } = item.MessageId;
    public string Name { get; } = string.IsNullOrWhiteSpace(item.AudioTitle) ? item.FileName : item.AudioTitle;
    public string Details { get; } = string.Join(" · ", new[]
    {
        item.SizeBytes > 0 ? $"{item.SizeBytes / (1024d * 1024):0.0} MB" : "",
        item.DurationSeconds > 0 ? TimeSpan.FromSeconds(item.DurationSeconds).ToString(item.DurationSeconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss") : "",
        item.Date.LocalDateTime.ToString("d MMM yyyy")
    }.Where(x => x.Length > 0));
    public string SelectionMark => _isSelected ? "✓" : "";
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected == value) return; _isSelected = value; Raise(); Raise(nameof(SelectionMark)); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
