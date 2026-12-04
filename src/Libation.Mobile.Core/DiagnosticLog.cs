using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Libation.Mobile.Core;

/// <summary>
/// A small timestamped trace of what the app was doing (never keys, tokens or signed URLs).
/// Callers only queue a line; a separate thread writes it, so a slow or stuck disk can never
/// freeze the code that is being traced. Each line carries the time it was queued, and a
/// heartbeat runs while a download is active: after a stall, the gaps and the "late" / "slow"
/// lines show whether the whole app stopped or only the storage did.
/// </summary>
public static class DiagnosticLog
{
    private const long MaxBytes = 300 * 1024;
    private const string ClearMarker = "\u0001CLEAR";
    private static readonly object StartGate = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly BlockingCollection<string> Pending = new(new ConcurrentQueue<string>(), 4000);
    private static string? _path;
    private static bool _started;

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
        EnsureStarted();
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{DateTime.Now:HH:mm:ss.fff} t{Environment.CurrentManagedThreadId} +{Clock.ElapsedMilliseconds}ms {message}");
        Pending.TryAdd(line);
    }

    /// <summary>Writes straight to the file (no queue) so a line survives a dying process.</summary>
    public static void WriteFatal(string message)
    {
        try
        {
            File.AppendAllText(FilePath, string.Create(CultureInfo.InvariantCulture,
                $"{DateTime.Now:HH:mm:ss.fff} FATAL {message}{Environment.NewLine}"));
        }
        catch (Exception) { }
    }

    private static void EnsureStarted()
    {
        if (_started) return;
        lock (StartGate)
        {
            if (_started) return;
            _started = true;
            new Thread(WriterLoop) { IsBackground = true, Name = "diag-writer" }.Start();
            new Thread(HeartbeatLoop) { IsBackground = true, Name = "diag-heartbeat" }.Start();
        }
    }

    private static void WriterLoop()
    {
        FileStream? stream = null;
        try
        {
            foreach (var line in Pending.GetConsumingEnumerable())
            {
                try
                {
                    if (line == ClearMarker)
                    {
                        stream?.Dispose();
                        stream = null;
                        if (File.Exists(FilePath)) File.Delete(FilePath);
                        continue;
                    }

                    var started = Clock.ElapsedMilliseconds;
                    if (stream is null)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                        stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    }
                    var bytes = Encoding.UTF8.GetBytes(line + "\n");
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                    var took = Clock.ElapsedMilliseconds - started;
                    if (took > 400)
                    {
                        var note = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
                            $"{DateTime.Now:HH:mm:ss.fff} writer: this write to storage took {took}ms\n"));
                        stream.Write(note, 0, note.Length);
                        stream.Flush();
                    }
                    if (stream.Length > MaxBytes)
                    {
                        stream.Dispose();
                        stream = null;
                        var all = File.ReadAllText(FilePath);
                        File.WriteAllText(FilePath, all[(all.Length / 2)..]);
                    }
                }
                catch (Exception)
                {
                    stream?.Dispose();
                    stream = null;
                }
            }
        }
        catch (Exception) { /* Diagnostics must never break the app. */ }
    }

    /// <summary>
    /// Wakes every second while a download is active. A late wake-up means the whole app was
    /// stopped; a slow probe write means only the storage was.
    /// </summary>
    private static void HeartbeatLoop()
    {
        var last = Clock.ElapsedMilliseconds;
        var beats = 0;
        while (true)
        {
            Thread.Sleep(1000);
            var now = Clock.ElapsedMilliseconds;
            var late = now - last - 1000;
            last = now;
            if (late > 700)
                Write($"heartbeat: the app was stopped for about {late}ms (phase={Phase})");
            if (Phase == "idle") { beats = 0; continue; }

            long probeMs = -1;
            try
            {
                var started = Clock.ElapsedMilliseconds;
                File.WriteAllText(FilePath + ".probe", now.ToString(CultureInfo.InvariantCulture));
                probeMs = Clock.ElapsedMilliseconds - started;
            }
            catch (Exception) { }
            if (probeMs > 250) Write($"heartbeat: a tiny file write took {probeMs}ms (phase={Phase})");
            if (++beats % 5 == 0) Write($"hb phase={Phase} {Memory()}");
        }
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

    /// <summary>Free storage next to the given path, so a nearly full phone shows up in the trace.</summary>
    public static string FreeSpace(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path)) ?? "/";
            return $"free={new DriveInfo(root).AvailableFreeSpace / 1048576}MB";
        }
        catch (Exception) { return "free=n/a"; }
    }

    public static string ReadTail(int maxLines = 120)
    {
        try
        {
            if (!File.Exists(FilePath)) return "The log is empty.";
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return string.Join('\n', lines.Skip(Math.Max(0, lines.Length - maxLines)));
        }
        catch (Exception exception) { return "Could not read the log: " + exception.Message; }
    }

    public static void Clear()
    {
        EnsureStarted();
        Pending.TryAdd(ClearMarker);
    }
}
