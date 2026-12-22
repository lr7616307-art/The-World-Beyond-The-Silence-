using System.Diagnostics;
using Avalonia.Threading;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.Services;

/// <summary>
/// Notices when the screen thread stops answering and writes how long it was stuck and what the
/// download pipeline was doing, so a freeze leaves a trace instead of a guess.
/// </summary>
public sealed class UiStallWatchdog : IDisposable
{
    private const int StallThresholdMs = 700;
    private readonly Timer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _postedAt = -1;
    private bool _reported;

    public UiStallWatchdog() => _timer = new Timer(Tick, null, 500, 250);

    /// <summary>Stops polling while the view is detached; no UI work is queued in the background.</summary>
    public void Pause()
    {
        _timer.Change(Timeout.Infinite, Timeout.Infinite);
        Interlocked.Exchange(ref _postedAt, -1);
        _reported = false;
    }

    /// <summary>Restarts polling when the view returns to the foreground.</summary>
    public void Resume() => _timer.Change(500, 250);

    private void Tick(object? state)
    {
        var posted = Interlocked.Read(ref _postedAt);
        var now = _clock.ElapsedMilliseconds;
        if (posted < 0)
        {
            Interlocked.Exchange(ref _postedAt, now);
            Dispatcher.UIThread.Post(Acknowledge, DispatcherPriority.Send);
            return;
        }

        var waited = now - posted;
        if (waited >= StallThresholdMs && !_reported)
        {
            _reported = true;
            DiagnosticLog.Write($"UI THREAD BLOCKED >{waited}ms phase={DiagnosticLog.Phase} {DiagnosticLog.Memory()}");
        }
    }

    private void Acknowledge()
    {
        var posted = Interlocked.Exchange(ref _postedAt, -1);
        if (posted < 0) return;
        var waited = _clock.ElapsedMilliseconds - posted;
        if (_reported)
            DiagnosticLog.Write($"UI thread answered again after {waited}ms phase={DiagnosticLog.Phase}");
        _reported = false;
    }

    public void Dispose() => _timer.Dispose();
}
