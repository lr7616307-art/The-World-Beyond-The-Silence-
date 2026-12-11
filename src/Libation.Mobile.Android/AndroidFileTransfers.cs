using Android.App;
using Android.Content;
using Android.OS;
using Android.Provider;

namespace Libation.Mobile.Android;

/// <summary>Saves finished Telegram downloads to the phone's Downloads folder and tells the user about them.</summary>
internal static class AndroidFileTransfers
{
    private const string ChannelId = "vorath_downloads";

    /// <summary>Copies the file to Downloads/Telegram (shown in the Files app and "recent downloads"); returns its uri.</summary>
    public static string? SaveToDownloads(string tempPath, string fileName, string mimeType)
    {
        try
        {
            var resolver = Application.Context.ContentResolver;
            if (resolver is null) return null;
            var values = new ContentValues();
            values.Put(MediaStore.IMediaColumns.DisplayName, fileName);
            values.Put(MediaStore.IMediaColumns.MimeType, mimeType);
            values.Put(MediaStore.IMediaColumns.RelativePath, global::Android.OS.Environment.DirectoryDownloads + "/Telegram");
            values.Put(MediaStore.IMediaColumns.IsPending, 1);
            var uri = resolver.Insert(MediaStore.Downloads.ExternalContentUri!, values);
            if (uri is null) return null;
            using (var output = resolver.OpenOutputStream(uri))
            using (var input = File.OpenRead(tempPath))
            {
                if (output is null) return null;
                input.CopyTo(output, 256 * 1024);
            }
            var done = new ContentValues();
            done.Put(MediaStore.IMediaColumns.IsPending, 0);
            resolver.Update(uri, done, null, null);
            return uri.ToString();
        }
        catch (Exception) { return null; }
    }

    public static void Cancel(int id)
    {
        try { (Application.Context.GetSystemService(Context.NotificationService) as NotificationManager)?.Cancel(id); }
        catch (Exception) { }
    }

    public static void Notify(int id, string title, string text, bool ongoing, string? openUri, string? mimeType)
    {
        try
        {
            var context = Application.Context;
            if (context.GetSystemService(Context.NotificationService) is not NotificationManager manager) return;
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
                manager.CreateNotificationChannel(new NotificationChannel(ChannelId, "Telegram downloads", NotificationImportance.Default)
                {
                    Description = "Progress and results of files downloaded from Telegram"
                });
            PendingIntent? open = null;
            if (!ongoing && !string.IsNullOrEmpty(openUri))
            {
                var view = new Intent(Intent.ActionView);
                view.SetDataAndType(global::Android.Net.Uri.Parse(openUri), string.IsNullOrWhiteSpace(mimeType) ? "*/*" : mimeType);
                view.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
                open = PendingIntent.GetActivity(context, id, view, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            }
            else
            {
                var launch = context.PackageManager?.GetLaunchIntentForPackage(context.PackageName ?? string.Empty);
                if (launch is not null) open = PendingIntent.GetActivity(context, 2502, launch, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            }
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
            manager.Notify(id, builder.Build());
        }
        catch (Exception) { }
    }
}
