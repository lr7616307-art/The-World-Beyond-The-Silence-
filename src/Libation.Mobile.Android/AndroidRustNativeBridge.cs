using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Libation.Mobile.Rust;

namespace Libation.Mobile.Android;

/// <summary>
/// Calls LibriSync's Rust core (librust_core.so) directly. The library exports its functions
/// under JNI names, <c>Java_expo_modules_rustbridge_ExpoRustBridgeModule_native*</c>, each taking
/// (JNIEnv*, jclass, jstring) and returning a jstring. Rather than declaring a Java class with
/// matching native methods, this bridge passes the current JNIEnv and a dummy class straight in.
/// The Rust side ignores the class, so the library runs exactly as LibriSync ships it.
/// </summary>
internal sealed class AndroidRustNativeBridge : IRustNativeBridge
{
    private const string LibraryName = "librust_core.so";
    private const string ExportPrefix = "Java_expo_modules_rustbridge_ExpoRustBridgeModule_native";

    private readonly Lazy<IntPtr> _library = new(
        () => NativeLibrary.Load(LibraryName), LazyThreadSafetyMode.ExecutionAndPublication);
    private readonly ConcurrentDictionary<string, IntPtr> _exports = new(StringComparer.Ordinal);

    public unsafe string Invoke(string function, string parametersJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(function);
        ArgumentNullException.ThrowIfNull(parametersJson);

        // Plain function pointers, with no delegate marshalling stubs that ahead-of-time
        // compilation could strip. The exported signature is (JNIEnv*, jclass, jstring) -> jstring.
        var export = _exports.GetOrAdd(function,
            name => NativeLibrary.GetExport(_library.Value, ExportPrefix + name));
        var call = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr>)export;

        // The JNIEnv pointer belongs to the calling thread, so it is read here, on that thread.
        var env = global::Android.Runtime.JNIEnv.Handle;
        var javaClass = global::Android.Runtime.JNIEnv.FindClass("java/lang/Object");
        var javaParameters = global::Android.Runtime.JNIEnv.NewString(parametersJson);
        try
        {
            var result = call(env, javaClass, javaParameters);
            if (result == IntPtr.Zero)
                throw new RustBridgeException("The Rust core returned no response.");
            return global::Android.Runtime.JNIEnv.GetString(
                       result, global::Android.Runtime.JniHandleOwnership.TransferLocalRef)
                   ?? throw new RustBridgeException("The Rust core returned an empty response.");
        }
        finally
        {
            global::Android.Runtime.JNIEnv.DeleteLocalRef(javaParameters);
            global::Android.Runtime.JNIEnv.DeleteLocalRef(javaClass);
        }
    }
}
