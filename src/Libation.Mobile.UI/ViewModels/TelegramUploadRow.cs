using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Libation.Mobile.UI.ViewModels;

public enum TelegramUploadState { Queued, Uploading, Paused, Done, Failed }

/// <summary>What is saved to disk for one upload, so a pause lasts as long as the user wants.</summary>
public sealed class TelegramUploadRecord
{
    public int Id { get; set; }
    public long ChatId { get; set; }
    public string Destination { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string Narrator { get; set; } = string.Empty;
    public string Length { get; set; } = string.Empty;
    public string SizeLabel { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? CoverPath { get; set; }
    public List<string> AudioPaths { get; set; } = [];
    public bool DetailsSent { get; set; }
    public int PartsSent { get; set; }
    public bool PlainFile { get; set; }
    public string UploadKey { get; set; } = string.Empty;
    public bool RetainedForRetry { get; set; }
    public string State { get; set; } = nameof(TelegramUploadState.Paused);
}

/// <summary>One line of the "Telegram uploads" card in Downloads.</summary>
public sealed class TelegramUploadRow(TelegramUploadRecord record) : INotifyPropertyChanged
{
    public TelegramUploadRecord Record { get; } = record;
    public CancellationTokenSource? Cts { get; set; }
    private TelegramUploadState _state = Enum.TryParse<TelegramUploadState>(record.State, out var s) ? s : TelegramUploadState.Paused;
    private string _status = string.Empty;

    public string Title => Record.Title;
    public string Destination => Record.Destination;
    public TelegramUploadState State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value; Record.State = value.ToString();
            Raise(); Raise(nameof(StatusLabel)); Raise(nameof(CanPause)); Raise(nameof(CanResume)); Raise(nameof(CanRemove)); Raise(nameof(ResumeLabel)); Raise(nameof(IsBusy));
        }
    }
    public string Status { get => _status; set { if (_status == value) return; _status = value; Raise(); Raise(nameof(StatusLabel)); } }
    public string StatusLabel => _state switch
    {
        TelegramUploadState.Queued => "Waiting",
        TelegramUploadState.Uploading => string.IsNullOrWhiteSpace(_status) ? "Uploading" : _status,
        TelegramUploadState.Paused => $"Paused · {Record.PartsSent} of {Math.Max(1, Record.AudioPaths.Count)} files sent",
        TelegramUploadState.Done => "Uploaded to " + Record.Destination,
        _ => string.IsNullOrWhiteSpace(_status) ? "Failed" : "Failed: " + _status
    };
    private bool _confirmingRemove;
    public bool IsConfirmingRemove { get => _confirmingRemove; set { if (_confirmingRemove == value) return; _confirmingRemove = value; Raise(); } }
    public bool IsBusy => _state is TelegramUploadState.Queued or TelegramUploadState.Uploading;
    public bool CanPause => IsBusy;
    public bool CanResume => _state is TelegramUploadState.Paused or TelegramUploadState.Failed;
    public string ResumeLabel => _state == TelegramUploadState.Failed ? "Retry" : "Resume";
    public bool CanRemove => _state is TelegramUploadState.Done or TelegramUploadState.Failed or TelegramUploadState.Paused;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
