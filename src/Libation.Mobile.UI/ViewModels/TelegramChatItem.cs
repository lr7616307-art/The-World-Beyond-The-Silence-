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
    public string Preview { get; init; } = string.Empty;
    public DateTimeOffset? LastDate { get; init; }
    public int Unread { get; init; }
    public bool IsPinned { get; init; }
    public bool HasUnread => Unread > 0;
    public string UnreadText => Unread > 999 ? "999+" : Unread.ToString();
    public string TimeLabel
    {
        get
        {
            if (LastDate is not { } date) return string.Empty;
            var local = date.LocalDateTime;
            var today = DateTime.Now.Date;
            if (local.Date == today) return local.ToString("h:mm tt").ToLowerInvariant();
            if (local.Date == today.AddDays(-1)) return "Yesterday";
            return local.Year == today.Year ? local.ToString("d-MMM") : local.ToString("dd.MM.yy");
        }
    }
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
