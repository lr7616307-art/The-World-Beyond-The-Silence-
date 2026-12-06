using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>One Telegram channel or group in the chat picker.</summary>
public sealed class TelegramChatItem(long id, string title, string kind) : INotifyPropertyChanged
{
    private bool _isSelected;
    public long Id { get; } = id;
    public string Title { get; } = title;
    public string Kind { get; } = kind;
    public string SelectionMark => _isSelected ? "✓" : "";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            Raise();
            Raise(nameof(SelectionMark));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
