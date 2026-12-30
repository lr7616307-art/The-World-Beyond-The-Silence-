using Android.Runtime;
using Libation.Mobile.Core;

namespace Libation.Mobile.Android;

/// <summary>The .NET side of Java/PcmDecoder: blocks of 16-bit samples from any audio Android can read.</summary>
internal sealed class JavaPcm : IDisposable
{
    public const int BlockSize = 64 * 1024;
    private static IntPtr _class, _create, _read, _rate, _channels, _position, _close;
    private IntPtr _decoder, _block;

    /// <summary>Called once from the main thread, where the app's Java classes can be found.</summary>
    public static void Load()
    {
        if (_class != IntPtr.Zero) return;
        var local = JNIEnv.FindClass("org/libationmobile/app/PcmDecoder");
        _class = JNIEnv.NewGlobalRef(local);
        JNIEnv.DeleteLocalRef(local);
        _create = JNIEnv.GetMethodID(_class, "<init>", "(Landroid/content/Context;Ljava/lang/String;ZJJZ)V");
        _read = JNIEnv.GetMethodID(_class, "read", "([S)I");
        _rate = JNIEnv.GetMethodID(_class, "sampleRate", "()I");
        _channels = JNIEnv.GetMethodID(_class, "channels", "()I");
        _position = JNIEnv.GetMethodID(_class, "positionUs", "()J");
        _close = JNIEnv.GetMethodID(_class, "close", "()V");
    }

    public JavaPcm(string source, long startUs, long endUs, bool mono)
    {
        var path = JNIEnv.NewString(source);
        try
        {
            var local = JNIEnv.NewObject(_class, _create,
                new JValue(global::Android.App.Application.Context.Handle), new JValue(path),
                new JValue(AudioPath.IsReference(source)), new JValue(startUs), new JValue(endUs), new JValue(mono));
            _decoder = JNIEnv.NewGlobalRef(local);
            JNIEnv.DeleteLocalRef(local);
        }
        finally { JNIEnv.DeleteLocalRef(path); }
        var array = JNIEnv.NewArray(new short[BlockSize]);
        _block = JNIEnv.NewGlobalRef(array);
        JNIEnv.DeleteLocalRef(array);
    }

    /// <summary>Fills <paramref name="into"/> (of <see cref="BlockSize"/>); returns the sample count, or -1 at the end.</summary>
    public int Read(short[] into)
    {
        var count = JNIEnv.CallIntMethod(_decoder, _read, new JValue(_block));
        if (count > 0) JNIEnv.CopyArray(_block, into);
        return count;
    }

    public int SampleRate => JNIEnv.CallIntMethod(_decoder, _rate);
    public int Channels => JNIEnv.CallIntMethod(_decoder, _channels);
    public long PositionUs => JNIEnv.CallLongMethod(_decoder, _position);

    public void Dispose()
    {
        if (_decoder != IntPtr.Zero)
        {
            try { JNIEnv.CallVoidMethod(_decoder, _close); } catch (Exception) { }
            JNIEnv.DeleteGlobalRef(_decoder);
            _decoder = IntPtr.Zero;
        }
        if (_block != IntPtr.Zero) { JNIEnv.DeleteGlobalRef(_block); _block = IntPtr.Zero; }
    }
}
