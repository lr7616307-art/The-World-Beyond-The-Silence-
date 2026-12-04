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

    public async Task<FfmpegResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        cancellationToken.ThrowIfCancellationRequested();

        // Conversions run one at a time, so stopping "all sessions" stops exactly this one.
        using var registration = cancellationToken.Register(CancelAll);
        DiagnosticLog.Write("ffmpeg-kit execute begin (async)");

        // ffmpeg-kit runs the conversion on its own Java thread, exactly as in LibriSync. No .NET
        // thread sits inside a minutes-long native call; we only ask now and then whether it is done.
        IntPtr session;
        try
        {
            session = await Task.Run(() => StartAsync(arguments), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            DiagnosticLog.Write($"ffmpeg-kit async start failed ({exception.GetType().Name}: {exception.Message}); using blocking call");
            var blocking = await Task.Run(() => Execute(arguments), CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return blocking;
        }

        try
        {
            while (true)
            {
                var finished = await Task.Run(() => TryReadResult(session), CancellationToken.None).ConfigureAwait(false);
                if (finished is { } result)
                {
                    DiagnosticLog.Write($"ffmpeg-kit execute end code={result.ExitCode}");
                    cancellationToken.ThrowIfCancellationRequested();
                    return result;
                }
                await Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            JNIEnv.DeleteGlobalRef(session);
        }
    }

    private static IntPtr StartAsync(IReadOnlyList<string> arguments)
    {
        var kit = JNIEnv.FindClass(KitClass);
        IntPtr array = IntPtr.Zero, local = IntPtr.Zero;
        try
        {
            var start = JNIEnv.GetStaticMethodID(
                kit, "executeWithArgumentsAsync",
                "([Ljava/lang/String;Lcom/arthenica/ffmpegkit/FFmpegSessionCompleteCallback;)Lcom/arthenica/ffmpegkit/FFmpegSession;");
            array = JNIEnv.NewArray(arguments.ToArray());
            local = JNIEnv.CallStaticObjectMethod(kit, start, new JValue(array), new JValue(IntPtr.Zero));
            if (local == IntPtr.Zero) throw new InvalidOperationException("ffmpeg did not start.");
            return JNIEnv.NewGlobalRef(local);
        }
        finally
        {
            foreach (var reference in new[] { local, array, kit })
                if (reference != IntPtr.Zero) JNIEnv.DeleteLocalRef(reference);
        }
    }

    /// <summary>Null while ffmpeg is still running; the result once its return code exists.</summary>
    private static FfmpegResult? TryReadResult(IntPtr session)
    {
        IntPtr sessionClass = IntPtr.Zero, returnCode = IntPtr.Zero, returnCodeClass = IntPtr.Zero, logs = IntPtr.Zero;
        try
        {
            sessionClass = JNIEnv.GetObjectClass(session);
            var getReturnCode = JNIEnv.GetMethodID(
                sessionClass, "getReturnCode", "()Lcom/arthenica/ffmpegkit/ReturnCode;");
            returnCode = JNIEnv.CallObjectMethod(session, getReturnCode);
            if (returnCode == IntPtr.Zero) return null;

            returnCodeClass = JNIEnv.GetObjectClass(returnCode);
            var exitCode = JNIEnv.CallIntMethod(returnCode, JNIEnv.GetMethodID(returnCodeClass, "getValue", "()I"));
            var getLogs = JNIEnv.GetMethodID(sessionClass, "getAllLogsAsString", "()Ljava/lang/String;");
            logs = JNIEnv.CallObjectMethod(session, getLogs);
            var log = logs == IntPtr.Zero ? string.Empty : JNIEnv.GetString(logs, JniHandleOwnership.DoNotTransfer) ?? string.Empty;
            return new FfmpegResult(exitCode, log);
        }
        finally
        {
            foreach (var reference in new[] { logs, returnCodeClass, returnCode, sessionClass })
                if (reference != IntPtr.Zero) JNIEnv.DeleteLocalRef(reference);
        }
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
