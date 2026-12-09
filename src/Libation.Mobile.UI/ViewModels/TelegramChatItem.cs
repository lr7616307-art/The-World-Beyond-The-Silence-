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
    /// <summary>The chat holds audio or archive files.</summary>
    public bool HasAudio { get; init; } = true;
    /// <summary>The user owns or administers it (or it is Saved Messages), so a book can be sent there.</summary>
    public bool CanPost { get; init; }
    private string? _avatarPath;
    public string? AvatarPath { get => _avatarPath; set { if (_avatarPath == value) return; _avatarPath = value; Raise(); Raise(nameof(HasAvatar)); Raise(nameof(NoAvatar)); } }
    public bool HasAvatar => !string.IsNullOrEmpty(_avatarPath);
    public bool NoAvatar => !HasAvatar;
    public string Initial => string.IsNullOrWhiteSpace(Title) ? "?" : Title.Trim()[..1].ToUpperInvariant();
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
