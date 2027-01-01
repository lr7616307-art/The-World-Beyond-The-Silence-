namespace Libation.Mobile.Core;

/// <summary>
/// Counts long-running jobs (conversion, Telegram transfers) so the platform can hold one
/// foreground service and wake lock while at least one is running.
/// </summary>
public static class BackgroundWork
{
    private static readonly object Gate = new();
    private static int _count;

    /// <summary>Set by the platform host. Called with true when work starts and false when the last job ends.</summary>
    public static Action<bool>? ActiveChanged { get; set; }

    public static int Count { get { lock (Gate) return _count; } }

    /// <summary>Marks one job as running until the returned handle is disposed (safe to dispose twice).</summary>
    public static IDisposable Begin(string kind)
    {
        lock (Gate)
        {
            if (++_count == 1) Signal(true);
            DiagnosticLog.Write($"background work started: {kind} (running {_count})");
        }
        return new Handle(kind);
    }

    private static void Signal(bool active)
    {
        try { ActiveChanged?.Invoke(active); }
        catch (Exception ex) { DiagnosticLog.Write("background work host failed: " + ex.GetType().Name + ": " + ex.Message); }
    }

    private sealed class Handle(string kind) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            lock (Gate)
            {
                _count--;
                DiagnosticLog.Write($"background work finished: {kind} (running {_count})");
                if (_count == 0) Signal(false);
            }
        }
    }
}
