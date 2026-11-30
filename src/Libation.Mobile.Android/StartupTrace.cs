namespace Libation.Mobile.Android;

/// <summary>
/// Writes cold-start checkpoints to logcat, measured from the moment Android
/// created the app process. Filter with: adb logcat -s VorathStartup
/// </summary>
internal static class StartupTrace
{
    private const string Tag = "VorathStartup";

    public static void Mark(string label)
    {
        var sinceProcessStart = global::Android.OS.SystemClock.ElapsedRealtime()
            - global::Android.OS.Process.StartElapsedRealtime();
        global::Android.Util.Log.Info(Tag, $"{label}: {sinceProcessStart} ms since process start");
    }
}
