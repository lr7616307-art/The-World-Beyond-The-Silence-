using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Libation.Mobile.Core;

namespace Libation.Mobile.Android;

/// <summary>
/// Foreground service that keeps the process running, with a progress notification, while an
/// audiobook downloads and is unlocked, even if the user leaves the app.
/// </summary>
[Service(Name = "org.libationmobile.app.AndroidDownloadService", Exported = false,
    ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class AndroidDownloadService : Service
{
    internal const int NotificationId = 4107;
    internal const string ChannelId = "audiobook-downloads";

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        EnsureChannel(this);
        // Must be promoted promptly after startForegroundService().
        StartForeground(NotificationId, BuildNotification(this, "Audiobook download", "Starting…", null),
            ForegroundService.TypeDataSync);
        return StartCommandResult.NotSticky;
    }

    internal static void EnsureChannel(Context context)
    {
        var manager = (NotificationManager?)context.GetSystemService(NotificationService);
        manager?.CreateNotificationChannel(new NotificationChannel(
            ChannelId, "Audiobook downloads", NotificationImportance.Low)
        {
            Description = "Progress of audiobook downloads"
        });
    }

    internal static Notification BuildNotification(Context context, string title, string message, double? percentage)
    {
        var builder = new Notification.Builder(context, ChannelId)
            .SetContentTitle(title)
            .SetContentText(message)
            .SetSmallIcon(global::Android.Resource.Drawable.StatSysDownload)
            .SetOngoing(true)
            .SetOnlyAlertOnce(true);
        if (percentage is { } p) builder.SetProgress(100, (int)Math.Clamp(p, 0, 100), false);
        else builder.SetProgress(0, 0, true);
        return builder.Build()!;
    }
}

internal sealed class AndroidDownloadKeepAlive(Context context) : IDownloadKeepAlive
{
    public IDisposable Begin()
    {
        try
        {
            context.StartForegroundService(new Intent(context, typeof(AndroidDownloadService)));
        }
        catch (Exception)
        {
            // Downloads still run while the app is open; only background survival is lost.
        }
        return new Session(context);
    }

    public void Update(string title, string message, double? percentage)
    {
        try
        {
            var manager = (NotificationManager?)context.GetSystemService(Context.NotificationService);
            manager?.Notify(AndroidDownloadService.NotificationId,
                AndroidDownloadService.BuildNotification(context, title, message, percentage));
        }
        catch (Exception) { /* A notification failure must never stop a download. */ }
    }

    private sealed class Session(Context context) : IDisposable
    {
        public void Dispose()
        {
            try { context.StopService(new Intent(context, typeof(AndroidDownloadService))); }
            catch (Exception) { }
        }
    }
}
