using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Avalonia.Android;
using Libation.Mobile.UI.Views;

namespace Libation.Mobile.Android;

[Activity(
    Label = "VØRATH",
    // AvaloniaMainActivity derives from AppCompatActivity. A platform Material
    // theme does not satisfy AppCompatDelegate and crashes during onCreate.
    Theme = "@style/VorathLaunchTheme",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize
        | ConfigChanges.Density | ConfigChanges.UiMode | ConfigChanges.KeyboardHidden,
    LaunchMode = LaunchMode.SingleTop)]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = "vorath", DataHost = "telegram-add")]
public class MainActivity : AvaloniaMainActivity
{
    private static readonly System.Diagnostics.Stopwatch ColdStartClock = System.Diagnostics.Stopwatch.StartNew();

    private void OnPlayerSettingsChanged() => RunOnUiThread(ApplyKeepScreenOn);

    private void ApplyKeepScreenOn()
    {
        try
        {
            if (Libation.Mobile.Core.PlayerSettingsStore.Current.KeepScreenOn)
                Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
            else
                Window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
        }
        catch (Exception) { }
    }

    protected override void OnDestroy()
    {
        Libation.Mobile.Core.DiagnosticLog.Write($"lifecycle: activity destroyed (finishing={IsFinishing}, background jobs={Libation.Mobile.Core.BackgroundWork.Count})");
        Libation.Mobile.Core.PlayerSettingsStore.Changed -= OnPlayerSettingsChanged;
        base.OnDestroy();
    }

    internal static MainActivity? Current { get; private set; }

    /// <summary>True when the app may look at audio files outside its own folders; otherwise asks and returns false.</summary>
    internal static bool EnsureAudioReadAccess()
    {
        var activity = Current;
        if (activity is null) return false;
        var permission = Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu ? "android.permission.READ_MEDIA_AUDIO" : "android.permission.READ_EXTERNAL_STORAGE";
        if (activity.CheckSelfPermission(permission) == Permission.Granted) return true;
        activity.RunOnUiThread(() => activity.RequestPermissions(new[] { permission }, 4711));
        return false;
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Current = this;
        Libation.Mobile.Core.DiagnosticLog.Write($"startup milestone: MainActivity OnCreate entered at {ColdStartClock.ElapsedMilliseconds}ms");
        Libation.Mobile.Core.DiagnosticLog.Write($"lifecycle: activity created (restored={savedInstanceState is not null}, process age={ColdStartClock.ElapsedMilliseconds}ms, background jobs={Libation.Mobile.Core.BackgroundWork.Count})");
        base.OnCreate(savedInstanceState);

        // Keep Android document-provider access validation aligned with playback.
        // Opening the URI here verifies the persisted SAF grant and catches removed files.
        Libation.Mobile.Core.AudioPath.ReferenceOpener ??= path =>
            ContentResolver?.OpenInputStream(global::Android.Net.Uri.Parse(path))
            ?? throw new FileNotFoundException("The selected Android document is no longer available.", path);

        ApplyKeepScreenOn();
        Libation.Mobile.Core.PlayerSettingsStore.Changed += OnPlayerSettingsChanged;
        Libation.Mobile.Core.DiagnosticLog.Write($"startup milestone: Avalonia Activity base OnCreate completed at {ColdStartClock.ElapsedMilliseconds}ms");
        HandleAddonIntent(Intent);
        if (savedInstanceState is null && Intent?.GetBooleanExtra("open_player", false) == true) MainView.OpenPlayerFromNotification();
    }

    public override void OnTrimMemory(TrimMemory level)
    {
        base.OnTrimMemory(level);
        AndroidApp.TrimMemoryCaches(level);
    }

    protected override void OnPause()
    {
        MainView.SaveUiStateOnPause();
        base.OnPause();
    }

    protected override void OnStop()
    {
        MainView.SaveUiStateOnPause();
        base.OnStop();
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        HandleAddonIntent(intent);
        if (intent?.GetBooleanExtra("open_player", false) == true) MainView.OpenPlayerFromNotification();
    }

    /// <summary>vorath://telegram-add?chat=&lt;id&gt;&amp;mode=one|separate&amp;ids=1,2,3 from the Telegram X add-on.</summary>
    private static void HandleAddonIntent(Intent? intent)
    {
        var uri = intent?.Data;
        if (uri is null || uri.Scheme != "vorath" || uri.Host != "telegram-add") return;
        try
        {
            if (!long.TryParse(uri.GetQueryParameter("chat"), out var chat)) return;
            var ids = (uri.GetQueryParameter("ids") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => long.TryParse(x, out var id) ? id : 0).Where(id => id > 0).ToArray();
            if (ids.Length == 0) return;
            MainView.QueueTelegramAdd(chat, uri.GetQueryParameter("mode") != "separate", ids);
        }
        catch (Exception) { /* a malformed link is ignored */ }
    }

    public override void OnBackPressed()
    {
        // Consume Back while an app page, overlay, search, or player screen
        // can handle it. Do not finish the activity and tear down playback.
        if (MainView.TryHandleSystemBack())
            return;

        base.OnBackPressed();
    }
}
