using Android.Runtime;
using AndroidX.Media3.Common;
using AndroidX.Media3.ExoPlayer;

namespace Libation.Mobile.Android;

/// <summary>
/// Calls a tiny Java bridge because Media3's DataSource.Factory is a Java interface.
/// The bridge adapts Android MediaDataSource to Media3 without introducing an HTTP server.
/// </summary>
internal static class TelegramProgressivePlaybackBridge
{
    public static void SetMediaSource(IExoPlayer player, MediaItem mediaItem, global::Android.Media.MediaDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(mediaItem);
        ArgumentNullException.ThrowIfNull(dataSource);

        var bridgeClass = Java.Lang.Class.ForName("org.libationmobile.app.TelegramProgressivePlaybackBridge");
        var method = bridgeClass.GetMethod(
            "setMediaSource",
            new[]
            {
                Java.Lang.Class.ForName("java.lang.Object"),
                Java.Lang.Class.ForName("androidx.media3.common.MediaItem"),
                Java.Lang.Class.ForName("android.media.MediaDataSource")
            });
        if (method is null)
            throw new MissingMethodException("The Telegram progressive Media3 bridge is unavailable.");

        // IExoPlayer is a generated Java interface binding. Convert the underlying JNI
        // object to Java.Lang.Object before passing it to reflection; a CLR cast is not
        // sufficient for Xamarin/.NET Android interface wrappers.
        var javaPlayer = player.JavaCast<Java.Lang.Object>()
            ?? throw new InvalidOperationException("Media3 ExoPlayer is not backed by a Java object.");
        method.Invoke(null, new Java.Lang.Object[] { javaPlayer, mediaItem, dataSource });
    }
}
