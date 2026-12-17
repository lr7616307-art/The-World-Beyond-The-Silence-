using System.Diagnostics;
using Libation.Mobile.Core;

namespace Libation.Mobile.Android;

/// <summary>Monotonic cold-start milestones shared by Android and Avalonia.</summary>
internal static class StartupProfiler
{
    private static Stopwatch? _clock;

    public static void Start()
    {
        Interlocked.CompareExchange(ref _clock, Stopwatch.StartNew(), null);
        Mark("AndroidApp.OnCreate");
    }

    public static void Mark(string milestone)
    {
        var elapsed = Volatile.Read(ref _clock)?.ElapsedMilliseconds ?? -1;
        var message = $"{milestone}: {elapsed}ms";
        try { global::Android.Util.Log.Info("VORATH.Startup", message); }
        catch (Exception) { /* Logcat must not become a startup dependency. */ }
        _ = Task.Run(() =>
        {
            try { DiagnosticLog.Write($"startup milestone: {message}"); }
            catch (Exception) { /* Diagnostics must not block launch. */ }
        });
    }
}
