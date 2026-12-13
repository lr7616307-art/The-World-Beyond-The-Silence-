using System.ComponentModel;
using System.Runtime.CompilerServices;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public enum TelegramDownloadState { Queued, Downloading, Paused, Saving, Done, Failed }

/// <summary>One file downloaded straight from a Telegram chat (never added to the audiobook library).</summary>
public sealed class TelegramDownloadRow(long messageId, TelegramMediaItem file, string name, int notificationId, string title = "") : INotifyPropertyChanged
{
    private TelegramDownloadState _state = TelegramDownloadState.Queued;
    private long _done;
    private string _speed = string.Empty, _error = string.Empty, _savedUri = string.Empty;
    public long MessageId { get; } = messageId;
    public TelegramMediaItem File { get; } = file;
    public string Name { get; } = name;
    /// <summary>What the list shows: the message's own title when it has one; the file keeps its real name.</summary>
    public string DisplayName { get; } = TitleOrName(title, name);

    private static string TitleOrName(string title, string name)
    {
        var first = (title ?? string.Empty).Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (string.IsNullOrEmpty(first)) return name;
        return first.Length > 90 ? first[..90] + "…" : first;
    }
    private string? _coverPath;
    public string? CoverPath { get => _coverPath; set { if (_coverPath == value) return; _coverPath = value; Raise(); Raise(nameof(HasCover)); } }
    public bool HasCover => !string.IsNullOrEmpty(_coverPath);
    private bool _confirmingRemove;
    public bool IsConfirmingRemove { get => _confirmingRemove; set { if (_confirmingRemove == value) return; _confirmingRemove = value; Raise(); Raise(nameof(IsNotConfirmingRemove)); } }
    public bool IsNotConfirmingRemove => !_confirmingRemove;
    public int NotificationId { get; } = notificationId;
    public CancellationTokenSource? Cts { get; set; }
    public string? SavedUri { get => _savedUri.Length == 0 ? null : _savedUri; set => _savedUri = value ?? string.Empty; }

    public TelegramDownloadState State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            Raise(); Raise(nameof(StatusLabel)); Raise(nameof(ResumeLabel)); Raise(nameof(CanPause)); Raise(nameof(CanResume)); Raise(nameof(HasProgress)); Raise(nameof(IsDone)); Raise(nameof(CanRemove)); Raise(nameof(ProgressLabel));
        }
    }

    public long BytesDone { get => _done; set { _done = value; Raise(); Raise(nameof(Percent)); Raise(nameof(ProgressLabel)); } }
    public string Speed { get => _speed; set { if (_speed == value) return; _speed = value; Raise(); Raise(nameof(ProgressLabel)); } }
    public string Error { get => _error; set { _error = value; Raise(); Raise(nameof(HasError)); Raise(nameof(StatusLabel)); } }
    public bool HasError => _error.Length > 0;
    public double Percent => File.SizeBytes > 0 ? Math.Min(100, _done * 100d / File.SizeBytes) : 0;
    public bool CanPause => _state is TelegramDownloadState.Queued or TelegramDownloadState.Downloading;
    public bool CanResume => _state is TelegramDownloadState.Paused or TelegramDownloadState.Failed;
    public bool HasProgress => _state is TelegramDownloadState.Queued or TelegramDownloadState.Downloading or TelegramDownloadState.Paused or TelegramDownloadState.Saving;
    public bool CanRemove => _state is TelegramDownloadState.Done or TelegramDownloadState.Failed;
    public bool IsDone => _state == TelegramDownloadState.Done;
    public string ResumeLabel => _state == TelegramDownloadState.Failed ? "Retry" : "Resume";
    public string StatusLabel => _state switch
    {
        TelegramDownloadState.Queued => "Queued",
        TelegramDownloadState.Downloading => "Downloading",
        TelegramDownloadState.Paused => "Paused",
        TelegramDownloadState.Saving => "Saving",
        TelegramDownloadState.Done => "Done",
        _ => HasError ? "Failed" : "Failed"
    };
    public string ProgressLabel
    {
        get
        {
            var size = File.SizeBytes > 0 ? $"{_done / (1024d * 1024):0.0} / {File.SizeBytes / (1024d * 1024):0.0} MB" : $"{_done / (1024d * 1024):0.0} MB";
            return _state == TelegramDownloadState.Downloading && _speed.Length > 0 ? size + " · " + _speed : size;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
