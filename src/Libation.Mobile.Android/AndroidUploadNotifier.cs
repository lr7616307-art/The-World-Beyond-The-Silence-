using Android.App;
using Android.Content;
using Android.OS;

namespace Libation.Mobile.Android;

/// <summary>Shows "uploading…" and "uploaded" notifications for Telegram uploads that run in the background.</summary>
internal static class AndroidUploadNotifier
{
    private const string ChannelId = "vorath_uploads";

    public static void Cancel(int id)
    {
        try
        {
            var context = Application.Context;
            (context.GetSystemService(Context.NotificationService) as NotificationManager)?.Cancel(id);
        }
        catch (Exception) { }
    }

    public static void Notify(int id, string title, string text, bool ongoing)
    {
        try
        {
            var context = Application.Context;
            if (context.GetSystemService(Context.NotificationService) is not NotificationManager manager) return;
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
                manager.CreateNotificationChannel(new NotificationChannel(ChannelId, "Telegram uploads", NotificationImportance.Default)
                {
                    Description = "Progress and results of audiobook uploads to Telegram"
                });
            var launch = context.PackageManager?.GetLaunchIntentForPackage(context.PackageName ?? string.Empty);
            var open = launch is null
                ? null
                : PendingIntent.GetActivity(context, 2501, launch, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            var builder = new Notification.Builder(context, ChannelId)
                .SetSmallIcon(Resource.Drawable.vorath_notification)
                .SetContentTitle(title)
                .SetContentText(text)
                .SetStyle(new Notification.BigTextStyle().BigText(text))
                .SetOnlyAlertOnce(true)
                .SetOngoing(ongoing)
                .SetAutoCancel(!ongoing);
            if (ongoing)
            {
                var match = System.Text.RegularExpressions.Regex.Match(text, @"(\d{1,3})%");
                if (match.Success) builder.SetProgress(100, Math.Min(100, int.Parse(match.Groups[1].Value)), false);
                else builder.SetProgress(0, 0, true);
            }
            if (open is not null) builder.SetContentIntent(open);
            if (!ongoing && Build.VERSION.SdkInt >= BuildVersionCodes.O)
                builder.SetTimeoutAfter(10_000);
            manager.Notify(id, builder.Build());
        }
        catch (Exception) { }
    }
}
