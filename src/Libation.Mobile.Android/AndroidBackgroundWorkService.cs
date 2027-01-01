using Android.App;
using Android.Content;
using Android.OS;
using Libation.Mobile.Core;

namespace Libation.Mobile.Android;

/// <summary>
/// Foreground service with a CPU and Wi-Fi lock, held while conversions or Telegram transfers run,
/// so they continue with the screen off, in another app or after the app is swiped from Recents.
/// </summary>
[Service(Name = "org.libationmobile.app.AndroidBackgroundWorkService", Exported = false)]
public sealed class AndroidBackgroundWorkService : Service
{
    private const string ChannelId = "vorath_background_work";
    private const int NotificationId = 2440;
    private PowerManager.WakeLock? _wakeLock;
    private global::Android.Net.Wifi.WifiManager.WifiLock? _wifiLock;

    /// <summary>Tells the service to look at the job count again.</summary>
    public static void Signal(Context context, bool active)
    {
        var intent = new Intent(context, typeof(AndroidBackgroundWorkService));
        try
        {
            if (active && Build.VERSION.SdkInt >= BuildVersionCodes.O) context.StartForegroundService(intent);
            else context.StartService(intent);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("background service not started: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        // Foreground first: Android requires it after StartForegroundService, even if we stop at once.
        StartForeground(NotificationId, Build());
        if (BackgroundWork.Count > 0)
        {
            Acquire();
        }
        else
        {
            Release();
            StopForeground(StopForegroundFlags.Remove);
            StopSelf(startId);
        }
        return StartCommandResult.NotSticky;
    }

    private Notification Build()
    {
        if (global::Android.OS.Build.VERSION.SdkInt >= BuildVersionCodes.O
            && GetSystemService(NotificationService) is NotificationManager manager)
            manager.CreateNotificationChannel(new NotificationChannel(ChannelId, "Background work", NotificationImportance.Low));
        var builder = global::Android.OS.Build.VERSION.SdkInt >= BuildVersionCodes.O
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);
        var open = PackageManager?.GetLaunchIntentForPackage(PackageName!);
        if (open is not null)
            builder.SetContentIntent(PendingIntent.GetActivity(this, NotificationId, open,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable));
        return builder
            .SetContentTitle("VØRATH is working")
            .SetContentText("Keeping conversions and transfers running")
            .SetSmallIcon(global::Android.Resource.Drawable.StatSysDownload)
            .SetOngoing(true)
            .Build()!;
    }

    private void Acquire()
    {
        try
        {
            if (_wakeLock is null && GetSystemService(PowerService) is PowerManager power)
                _wakeLock = power.NewWakeLock(WakeLockFlags.Partial, "VORATH:BackgroundWork");
            if (_wakeLock is { IsHeld: false }) _wakeLock.Acquire();
            if (_wifiLock is null && ApplicationContext?.GetSystemService(WifiService) is global::Android.Net.Wifi.WifiManager wifi)
                _wifiLock = wifi.CreateWifiLock(global::Android.Net.WifiMode.FullHighPerf, "VORATH:BackgroundWork");
            if (_wifiLock is { IsHeld: false }) _wifiLock.Acquire();
        }
        catch (Exception ex) { DiagnosticLog.Write("background locks failed: " + ex.Message); }
    }

    private void Release()
    {
        try
        {
            if (_wakeLock is { IsHeld: true }) _wakeLock.Release();
            if (_wifiLock is { IsHeld: true }) _wifiLock.Release();
        }
        catch (Exception ex) { DiagnosticLog.Write("background lock release failed: " + ex.Message); }
    }

    public override void OnTaskRemoved(Intent? rootIntent)
    {
        DiagnosticLog.Write($"app removed from Recents; {BackgroundWork.Count} background job(s) keep running");
        base.OnTaskRemoved(rootIntent);
    }

    public override void OnDestroy()
    {
        Release();
        base.OnDestroy();
    }

    public override IBinder? OnBind(Intent? intent) => null;
}
