using Android.Runtime;

namespace Libation.Mobile.Android;

/// <summary>
/// Records unhandled and recovered errors, with the full .NET stack, to logcat and to
/// files/crash.log, because Android's own crash report shows only the exception message.
/// </summary>
internal static class CrashLog
{
    private const string Tag = "VorathCrash";
    private static string? _path;

    public static void Install(string filesDirectory)
    {
        _path = Path.Combine(filesDirectory, "crash.log");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Write("AppDomain", e.ExceptionObject as Exception);
        AndroidEnvironment.UnhandledExceptionRaiser += (_, e) => Write("Android", e.Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => Write("Task", e.Exception);
    }

    public static void Write(string where, Exception? exception)
    {
        var text = $"{DateTimeOffset.Now:u} [{where}] {exception}";
        try { global::Android.Util.Log.Error(Tag, text); } catch (Exception) { }
        try
        {
            if (_path is null) return;
            var existing = File.Exists(_path) ? File.ReadAllText(_path) : string.Empty;
            if (existing.Length > 20_000) existing = existing[^10_000..];
            File.WriteAllText(_path, existing + text + Environment.NewLine);
        }
        catch (Exception) { }
    }
}
