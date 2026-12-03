using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Libation.Mobile.Core;

/// <summary>
/// A small timestamped trace of what the app was doing (never keys, tokens or signed URLs).
/// It survives a freeze or crash, so the last lines show where things stopped.
/// </summary>
public static class DiagnosticLog
{
    private const long MaxBytes = 300 * 1024;
    private static readonly object Gate = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static string? _path;

    /// <summary>The phase the download pipeline is in right now; the UI watchdog quotes it.</summary>
    public static volatile string Phase = "idle";

    public static string FilePath
    {
        get
        {
            if (_path is not null) return _path;
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(root)) root = Path.GetTempPath();
            return _path = Path.Combine(root, "diagnostics.log");
        }
        set => _path = value;
    }

    public static void Write(string message)
    {
        try
        {
            var line = string.Create(CultureInfo.InvariantCulture,
                $"{DateTime.Now:HH:mm:ss.fff} t{Environment.CurrentManagedThreadId} +{Clock.ElapsedMilliseconds}ms {message}{Environment.NewLine}");
            lock (Gate)
            {
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaxBytes)
                {
                    var keep = File.ReadAllText(FilePath);
                    File.WriteAllText(FilePath, keep[(keep.Length / 2)..]);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.AppendAllText(FilePath, line, Encoding.UTF8);
            }
        }
        catch (Exception) { /* Diagnostics must never break the app. */ }
    }

    /// <summary>Memory use in one short phrase.</summary>
    public static string Memory()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return $"mem working={process.WorkingSet64 / 1048576}MB managed={GC.GetTotalMemory(false) / 1048576}MB gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}";
        }
        catch (Exception) { return "mem n/a"; }
    }

    public static string ReadTail(int maxLines = 120)
    {
        try
        {
            lock (Gate)
            {
                if (!File.Exists(FilePath)) return "The log is empty.";
                var lines = File.ReadAllLines(FilePath);
                return string.Join('\n', lines.Skip(Math.Max(0, lines.Length - maxLines)));
            }
        }
        catch (Exception exception) { return "Could not read the log: " + exception.Message; }
    }

    public static void Clear()
    {
        try { lock (Gate) { if (File.Exists(FilePath)) File.Delete(FilePath); } }
        catch (Exception) { }
    }
}
