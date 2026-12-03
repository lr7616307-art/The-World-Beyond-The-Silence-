using Android.OS;
using Android.Runtime;
using Libation.Mobile.Core;
using Libation.Mobile.Rust;

namespace Libation.Mobile.Android;

/// <summary>
/// Runs ffmpeg through the ffmpeg-kit library bundled in the APK (the same build LibriSync ships).
/// Calls go straight to its Java classes through JNI, so no binding project is needed.
/// </summary>
internal sealed class AndroidFfmpegRunner : IFfmpegRunner
{
    private const string KitClass = "com/arthenica/ffmpegkit/FFmpegKit";

    public Task<FfmpegResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        cancellationToken.ThrowIfCancellationRequested();

        // Blocks until ffmpeg exits, so it runs on a pool thread, never the UI thread.
        return Task.Run(() =>
        {
            // Conversions run one at a time, so stopping "all sessions" stops exactly this one.
            using var registration = cancellationToken.Register(CancelAll);
            // Unlocking a long book keeps a core and the storage busy for minutes. Running it at
            // background priority leaves the screen and touch handling their share of the phone.
            try { Process.SetThreadPriority(global::Android.OS.ThreadPriority.Background); } catch (Exception) { }
            DiagnosticLog.Write("ffmpeg-kit execute begin");
            FfmpegResult result;
            try { result = Execute(arguments); }
            finally { try { Process.SetThreadPriority(global::Android.OS.ThreadPriority.Default); } catch (Exception) { } }
            DiagnosticLog.Write($"ffmpeg-kit execute end code={result.ExitCode}");
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }, CancellationToken.None);
    }

    private static void CancelAll()
    {
        var kit = JNIEnv.FindClass(KitClass);
        try
        {
            var cancel = JNIEnv.GetStaticMethodID(kit, "cancel", "()V");
            JNIEnv.CallStaticVoidMethod(kit, cancel);
        }
        catch (Exception) { /* Nothing running, or the library is not loaded. */ }
        finally { JNIEnv.DeleteLocalRef(kit); }
    }

    private static FfmpegResult Execute(IReadOnlyList<string> arguments)
    {
        var kit = JNIEnv.FindClass(KitClass);
        IntPtr array = IntPtr.Zero, session = IntPtr.Zero, sessionClass = IntPtr.Zero;
        IntPtr returnCode = IntPtr.Zero, returnCodeClass = IntPtr.Zero, logs = IntPtr.Zero;
        try
        {
            var execute = JNIEnv.GetStaticMethodID(
                kit, "executeWithArguments", "([Ljava/lang/String;)Lcom/arthenica/ffmpegkit/FFmpegSession;");
            array = JNIEnv.NewArray(arguments.ToArray());
            session = JNIEnv.CallStaticObjectMethod(kit, execute, new JValue(array));
            if (session == IntPtr.Zero) return new FfmpegResult(-1, "ffmpeg did not start.");

            sessionClass = JNIEnv.GetObjectClass(session);
            var getReturnCode = JNIEnv.GetMethodID(
                sessionClass, "getReturnCode", "()Lcom/arthenica/ffmpegkit/ReturnCode;");
            returnCode = JNIEnv.CallObjectMethod(session, getReturnCode);

            var exitCode = -1;
            if (returnCode != IntPtr.Zero)
            {
                returnCodeClass = JNIEnv.GetObjectClass(returnCode);
                exitCode = JNIEnv.CallIntMethod(returnCode, JNIEnv.GetMethodID(returnCodeClass, "getValue", "()I"));
            }

            var getLogs = JNIEnv.GetMethodID(sessionClass, "getAllLogsAsString", "()Ljava/lang/String;");
            logs = JNIEnv.CallObjectMethod(session, getLogs);
            var log = logs == IntPtr.Zero ? string.Empty : JNIEnv.GetString(logs, JniHandleOwnership.DoNotTransfer) ?? string.Empty;
            return new FfmpegResult(exitCode, log);
        }
        finally
        {
            foreach (var reference in new[] { logs, returnCodeClass, returnCode, sessionClass, session, array, kit })
                if (reference != IntPtr.Zero) JNIEnv.DeleteLocalRef(reference);
        }
    }
}
