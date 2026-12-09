using Android.App;
using Android.Content;
using Android.OS;
using Libation.Mobile.UI.Views;

namespace Libation.Mobile.Android;

/// <summary>
/// Keeps the ordinary authorized ADRM download worker alive and visible while
/// the user switches apps. Queue execution remains owned by the shared worker;
/// this service supplies the Android foreground notification and its actions.
/// </summary>
[Service(
    Name = "org.libationmobile.app.AndroidDownloadNotificationService",
    Exported = false)]
public sealed class AndroidDownloadNotificationService : Service
{
    private const string ChannelId = "vorath_downloads";
    private const int NotificationId = 2430;
    private const int DoneNotificationId = 2434;
    private const string DoneChannelId = "vorath_downloads_done";
    private const string ActionStart = "org.libationmobile.app.action.DOWNLOAD_NOTIFICATION_START";
    private const string ActionUpdate = "org.libationmobile.app.action.DOWNLOAD_NOTIFICATION_UPDATE";
    private const string ActionPause = "org.libationmobile.app.action.DOWNLOAD_NOTIFICATION_PAUSE";
    private const string ActionResume = "org.libationmobile.app.action.DOWNLOAD_NOTIFICATION_RESUME";
    private const string ActionPaused = "org.libationmobile.app.action.DOWNLOAD_NOTIFICATION_PAUSED";
    private const string ActionPauseBook = "org.libationmobile.app.action.DOWNLOAD_NOTIFICATION_PAUSE_BOOK";
    private const string ActionResumeBook = "org.libationmobile.app.action.DOWNLOAD_NOTIFICATION_RESUME_BOOK";
    private const string ExtraBookId = "audiobook_id";
    private const string ActionFinish = "org.libationmobile.app.action.DOWNLOAD_NOTIFICATION_FINISH";
    private const string ExtraTitle = "title";
    private const string ExtraText = "text";
    private const string ExtraPercent = "percent";
    private const string ExtraIndeterminate = "indeterminate";
    private const string ExtraStage = "stage";
    private const string ExtraSize = "size";
    private const string ExtraSpeed = "speed";
    private const string ExtraEta = "eta";

    private static AndroidDownloadNotificationService? current;
    private string activeTitle = "VØRATH downloads";
    private string stageText = "Starting";
    private string sizeText = string.Empty;
    private string speedText = string.Empty;
    private string etaText = string.Empty;
    private int? percentage;
    private bool indeterminate = true;
    private bool paused;
    private bool isForeground;
    private PowerManager.WakeLock? downloadWakeLock;

    public static void Start(Context context, string title)
    {
        var intent = CreateIntent(context, ActionStart);
        intent.PutExtra(ExtraTitle, title);
        StartServiceCompat(context, intent);
    }

    public static void Update(Context context, DownloadNotificationInfo info)
    {
        if (current is { } service)
        {
            service.AcquireDownloadWakeLock();
            if (info.RunningCount > 1 && info.AudiobookId is not null)
            {
                // Several books at once: the foreground notification is a short summary and every
                // book gets its own notification with its own progress.
                service.Apply($"Downloading {info.RunningCount} audiobooks", "In progress", null, string.Empty, string.Empty, string.Empty);
                service.indeterminate = false;
                service.Notify("Pause");
                service.NotifyBook(info);
                return;
            }
            service.ClearBookNotifications();
            service.Apply(info.Title, info.Stage, info.Percent, info.SizeText, info.SpeedText, info.EtaText);
            service.Notify("Pause");
            return;
        }

        var intent = CreateIntent(context, ActionUpdate);
        intent.PutExtra(ExtraTitle, info.Title);
        intent.PutExtra(ExtraStage, info.Stage);
        intent.PutExtra(ExtraSize, info.SizeText);
        intent.PutExtra(ExtraSpeed, info.SpeedText);
        intent.PutExtra(ExtraEta, info.EtaText);
        intent.PutExtra(ExtraIndeterminate, info.Percent is null);
        if (info.Percent is { } value)
            intent.PutExtra(ExtraPercent, value);
        StartServiceCompat(context, intent);
    }

    public static void RemoveBook(Context context, string audiobookId)
        => current?.CancelBook(audiobookId);

    private readonly Dictionary<string, int> bookNotificationIds = new();
    private readonly Dictionary<string, string> bookTitles = new();

    private int BookNotificationId(string audiobookId)
    {
        if (!bookNotificationIds.TryGetValue(audiobookId, out var id))
        {
            id = 2500 + bookNotificationIds.Count % 90;
            while (bookNotificationIds.ContainsValue(id)) id++;
            bookNotificationIds[audiobookId] = id;
        }
        return id;
    }

    private void NotifyBook(DownloadNotificationInfo info)
    {
        try
        {
            var manager = (NotificationManager?)GetSystemService(NotificationService);
            if (manager is null || info.AudiobookId is null) return;
            bookTitles[info.AudiobookId] = info.Title;
            var pct = info.Percent is { } p ? $"{p}%" : string.Empty;
            var lines = new List<string>
            {
                string.Join(" · ", new[] { info.Stage, pct }.Where(x => x.Length > 0))
            };
            if (info.SizeText.Length > 0) lines.Add(info.SizeText);
            var rate = string.Join(" · ", new[] { info.SpeedText, info.EtaText }.Where(x => x.Length > 0));
            if (rate.Length > 0) lines.Add(rate);
            var summary = string.Join(" · ", new[] { info.Stage, pct, info.SpeedText }.Where(x => x.Length > 0));
            var builder = new Notification.Builder(this, ChannelId)
                .SetSmallIcon(Resource.Drawable.vorath_notification)
                .SetContentTitle(info.Title)
                .SetContentText(summary)
                .SetStyle(new Notification.BigTextStyle().SetBigContentTitle(info.Title).BigText(string.Join("\n", lines)))
                .SetCategory(Notification.CategoryProgress)
                .SetOnlyAlertOnce(true)
                .SetOngoing(true);
            if (info.Percent is { } value) builder.SetProgress(100, Math.Clamp(value, 0, 100), false);
            else builder.SetProgress(0, 0, true);
            builder.AddAction(Resource.Drawable.vorath_notification, new Java.Lang.String("Pause"),
                BookActionIntent(ActionPauseBook, info.AudiobookId));
            manager.Notify(BookNotificationId(info.AudiobookId), builder.Build());
        }
        catch (Exception) { /* a missing per-book notification must never affect the download */ }
    }

    private PendingIntent BookActionIntent(string action, string audiobookId)
    {
        var intent = new Intent(this, typeof(AndroidDownloadNotificationService));
        intent.SetAction(action);
        intent.PutExtra(ExtraBookId, audiobookId);
        var request = BookNotificationId(audiobookId) * 2 + (action == ActionPauseBook ? 0 : 1);
        return PendingIntent.GetService(this, request, intent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
    }

    /// <summary>A stopped book keeps its own notification with a Resume button.</summary>
    private void NotifyBookPaused(string audiobookId, string title)
    {
        try
        {
            var manager = (NotificationManager?)GetSystemService(NotificationService);
            if (manager is null) return;
            var builder = new Notification.Builder(this, ChannelId)
                .SetSmallIcon(Resource.Drawable.vorath_notification)
                .SetContentTitle(title)
                .SetContentText("Paused")
                .SetCategory(Notification.CategoryProgress)
                .SetOnlyAlertOnce(true)
                .SetOngoing(false);
            builder.AddAction(Resource.Drawable.vorath_notification, new Java.Lang.String("Resume"),
                BookActionIntent(ActionResumeBook, audiobookId));
            manager.Notify(BookNotificationId(audiobookId), builder.Build());
        }
        catch (Exception) { }
    }

    private void CancelBook(string audiobookId)
    {
        if (!bookNotificationIds.Remove(audiobookId, out var id)) return;
        ((NotificationManager?)GetSystemService(NotificationService))?.Cancel(id);
    }

    private void ClearBookNotifications()
    {
        var manager = (NotificationManager?)GetSystemService(NotificationService);
        foreach (var id in bookNotificationIds.Values) manager?.Cancel(id);
        bookNotificationIds.Clear();
    }

    private void Apply(string title, string stage, int? percent, string size, string speed, string eta)
    {
        activeTitle = title;
        stageText = stage;
        percentage = percent;
        indeterminate = percent is null;
        sizeText = size;
        speedText = speed;
        etaText = eta;
        paused = false;
    }

    public static void SetPaused(Context context)
    {
        if (current is { } service)
        {
            service.ClearBookNotifications();
            service.paused = true;
            service.ReleaseDownloadWakeLock();
            service.stageText = "Paused";
            service.sizeText = string.Empty;
            service.speedText = string.Empty;
            service.etaText = string.Empty;
            service.indeterminate = false;
            service.Notify("Resume");
            return;
        }

        StartServiceCompat(context, CreateIntent(context, ActionPaused));
    }

    public static void Finish(Context context)
    {
        if (current is { } service)
        {
            service.ClearBookNotifications();
            service.Notify(null, "Download queue finished");
            service.ReleaseDownloadWakeLock();
            service.StopForeground(StopForegroundFlags.Detach);
            service.isForeground = false;
            service.StopSelf();
            return;
        }

        StartServiceCompat(context, CreateIntent(context, ActionFinish));
    }

    /// <summary>
    /// Ends the progress notification and leaves a normal, dismissible "finished" one that
    /// opens the app when tapped.
    /// </summary>
    public static void Complete(Context context, string title, string text)
    {
        if (current is { } service)
        {
            service.ClearBookNotifications();
            service.ReleaseDownloadWakeLock();
            service.StopForeground(StopForegroundFlags.Remove);
            service.isForeground = false;
            service.StopSelf();
        }
        else
        {
            // The service may already be gone; make sure no stale progress notification is left.
            (context.GetSystemService(NotificationService) as NotificationManager)?.Cancel(NotificationId);
        }

        try
        {
            var manager = context.GetSystemService(NotificationService) as NotificationManager;
            if (manager is null) return;
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
                manager.CreateNotificationChannel(new NotificationChannel(
                    DoneChannelId, "Finished downloads", NotificationImportance.Default)
                {
                    Description = "Tells you when an audiobook is ready"
                });

            var launch = context.PackageManager?.GetLaunchIntentForPackage(context.PackageName ?? string.Empty);
            PendingIntent? open = launch is null
                ? null
                : PendingIntent.GetActivity(context, 2433, launch, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            var builder = new Notification.Builder(context, DoneChannelId)
                .SetSmallIcon(Resource.Drawable.vorath_notification)
                .SetContentTitle(title)
                .SetContentText(text.Length > 180 ? text[..180] : text)
                .SetCategory(Notification.CategoryStatus)
                .SetAutoCancel(true)
                .SetOngoing(false);
            if (open is not null) builder.SetContentIntent(open);
            manager.Notify(DoneNotificationId, builder.Build());
        }
        catch (Exception)
        {
            // A missing "finished" notification must never affect the download itself.
        }
    }

    private static Intent CreateIntent(Context context, string action)
    {
        var intent = new Intent(context, typeof(AndroidDownloadNotificationService));
        intent.SetAction(action);
        return intent;
    }

    private static void StartServiceCompat(Context context, Intent intent)
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            context.StartForegroundService(intent);
        else
            context.StartService(intent);
    }

    public override void OnCreate()
    {
        base.OnCreate();
        current = this;
        EnsureNotificationChannel();
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var action = intent?.Action;
        if (action == ActionFinish)
        {
            ReleaseDownloadWakeLock();
            StopForeground(StopForegroundFlags.Remove);
            isForeground = false;
            StopSelf(startId);
            return StartCommandResult.NotSticky;
        }

        if (action == ActionStart || action == ActionUpdate || action == ActionPaused)
        {
            activeTitle = intent?.GetStringExtra(ExtraTitle) ?? activeTitle;
            if (action == ActionPaused)
            {
                stageText = "Paused";
                sizeText = speedText = etaText = string.Empty;
            }
            else
            {
                stageText = intent?.GetStringExtra(ExtraStage) ?? stageText;
                sizeText = intent?.GetStringExtra(ExtraSize) ?? string.Empty;
                speedText = intent?.GetStringExtra(ExtraSpeed) ?? string.Empty;
                etaText = intent?.GetStringExtra(ExtraEta) ?? string.Empty;
            }
            percentage = intent?.HasExtra(ExtraPercent) == true ? intent.GetIntExtra(ExtraPercent, 0) : percentage;
            indeterminate = intent?.HasExtra(ExtraIndeterminate) == true
                ? intent.GetBooleanExtra(ExtraIndeterminate, true)
                : action != ActionPaused && percentage is null;
            paused = action == ActionPaused;
            if (paused)
                ReleaseDownloadWakeLock();
            else
                AcquireDownloadWakeLock();
            var notification = BuildNotification(paused ? "Resume" : "Pause");
            if (!isForeground)
            {
                StartForeground(NotificationId, notification);
                isForeground = true;
            }
            else
            {
                ((NotificationManager?)GetSystemService(NotificationService))?.Notify(NotificationId, notification);
            }
            return StartCommandResult.Sticky;
        }

        if (action == ActionPauseBook && intent?.GetStringExtra(ExtraBookId) is { Length: > 0 } pauseId)
        {
            NotifyBookPaused(pauseId, bookTitles.GetValueOrDefault(pauseId) ?? "Audiobook download");
            MainView.PlatformDownloadPauseBookAction?.Invoke(pauseId);
            return StartCommandResult.Sticky;
        }

        if (action == ActionResumeBook && intent?.GetStringExtra(ExtraBookId) is { Length: > 0 } resumeId)
        {
            CancelBook(resumeId);
            AcquireDownloadWakeLock();
            MainView.PlatformDownloadResumeBookAction?.Invoke(resumeId);
            return StartCommandResult.Sticky;
        }

        if (action == ActionPause)
        {
            paused = true;
            stageText = "Pausing";
            sizeText = speedText = etaText = string.Empty;
            // Hide actions until the worker has fully unwound. MainView will
            // publish the Resume action only after the .part checkpoint is flushed.
            Notify(null);
            MainView.PlatformDownloadQueuePauseAction?.Invoke();
            return StartCommandResult.Sticky;
        }

        if (action == ActionResume)
        {
            paused = false;
            AcquireDownloadWakeLock();
            stageText = "Resuming";
            sizeText = speedText = etaText = string.Empty;
            Notify("Pause");
            MainView.PlatformDownloadQueueResumeAction?.Invoke();
            return StartCommandResult.Sticky;
        }

        return StartCommandResult.NotSticky;
    }

    private void Notify(string? actionLabel, string? overrideText = null)
    {
        if (overrideText is not null)
        {
            stageText = overrideText;
            sizeText = speedText = etaText = string.Empty;
        }
        var notification = BuildNotification(actionLabel);
        if (!isForeground)
        {
            StartForeground(NotificationId, notification);
            isForeground = true;
        }
        else
        {
            ((NotificationManager?)GetSystemService(NotificationService))?.Notify(NotificationId, notification);
        }
    }

    private Notification BuildNotification(string? actionLabel)
    {
        // Collapsed view: one line of status. Expanded view: the full title and every detail.
        var pct = percentage is { } pc ? $"{pc}%" : string.Empty;
        var summary = paused || stageText is "Pausing" or "Resuming"
            ? stageText
            : string.Join(" · ", new[] { stageText, pct, speedText }.Where(x => x.Length > 0));

        var lines = new List<string>();
        if (paused || stageText is "Pausing" or "Resuming")
        {
            lines.Add(stageText);
        }
        else
        {
            lines.Add(string.Join(" · ", new[] { stageText, pct }.Where(x => x.Length > 0)));
            if (sizeText.Length > 0) lines.Add(sizeText);
            var rate = string.Join(" · ", new[] { speedText, etaText }.Where(x => x.Length > 0));
            if (rate.Length > 0) lines.Add(rate);
        }
        var bigText = string.Join("\n", lines);

        var builder = new Notification.Builder(this, ChannelId)
            .SetSmallIcon(Resource.Drawable.vorath_notification)
            .SetContentTitle(activeTitle)
            .SetContentText(summary)
            .SetStyle(new Notification.BigTextStyle()
                .SetBigContentTitle(activeTitle)
                .BigText(bigText))
            .SetCategory(Notification.CategoryProgress)
            .SetOnlyAlertOnce(true)
            .SetOngoing(actionLabel is not null);

        if (indeterminate)
            builder.SetProgress(0, 0, true);
        else if (percentage is { } value)
            builder.SetProgress(100, Math.Clamp(value, 0, 100), false);

        if (actionLabel is not null)
        {
            var action = new Intent(this, typeof(AndroidDownloadNotificationService));
            action.SetAction(actionLabel == "Pause" ? ActionPause : ActionResume);
            var pendingIntent = PendingIntent.GetService(
                this,
                actionLabel == "Pause" ? 2431 : 2432,
                action,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            builder.AddAction(
                Resource.Drawable.vorath_notification,
                new Java.Lang.String(actionLabel),
                pendingIntent);
        }

        return builder.Build();
    }

    private void AcquireDownloadWakeLock()
    {
        var powerManager = (PowerManager?)GetSystemService(PowerService);
        downloadWakeLock ??= powerManager?.NewWakeLock(
            WakeLockFlags.Partial, "VORATH:ADRMDownload");
        if (downloadWakeLock is { IsHeld: false })
            downloadWakeLock.Acquire();
    }

    private void ReleaseDownloadWakeLock()
    {
        if (downloadWakeLock is { IsHeld: true })
            downloadWakeLock.Release();
    }

    private void EnsureNotificationChannel()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.O)
            return;
        var manager = (NotificationManager?)GetSystemService(NotificationService);
        manager?.CreateNotificationChannel(new NotificationChannel(
            ChannelId,
            "Audiobook downloads",
            NotificationImportance.Low)
        {
            Description = "Download progress with Pause and Resume controls"
        });
    }

    public override void OnDestroy()
    {
        ReleaseDownloadWakeLock();
        downloadWakeLock?.Dispose();
        downloadWakeLock = null;
        if (ReferenceEquals(current, this))
            current = null;
        base.OnDestroy();
    }

    public override IBinder? OnBind(Intent? intent) => null;
}
