using Android.App;
using Android.Content.PM;
using Android.OS;
using Avalonia.Android;

namespace Libation.Mobile.Android;

[Activity(
    Label = "VØRATH",
    // AvaloniaMainActivity derives from AppCompatActivity. A platform Material
    // theme does not satisfy AppCompatDelegate and crashes during onCreate.
    Theme = "@style/Theme.AppCompat.Light.NoActionBar",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        StartupTrace.Mark("MainActivity.OnCreate begin");
        try { base.OnCreate(savedInstanceState); }
        catch (Exception exception)
        {
            CrashLog.Write("MainActivity.OnCreate", exception);
            throw;
        }
        StartupTrace.Mark("MainActivity.OnCreate end");
    }

    protected override void OnResume()
    {
        base.OnResume();
        StartupTrace.Mark("MainActivity.OnResume");
    }
}
