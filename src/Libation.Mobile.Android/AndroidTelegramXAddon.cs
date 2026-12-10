using Android.App;
using Android.Content;
using Libation.Mobile.Core;

namespace Libation.Mobile.Android;

/// <summary>Detects, opens and links to the separate Telegram X add-on app.</summary>
internal sealed class AndroidTelegramXAddon(Application application) : ITelegramXAddon
{
    /// <summary>Package id the add-on is built with. Change here (and in the manifest queries) to switch.</summary>
    public const string AddonPackage = "org.libationmobile.tgx";
    /// <summary>Where the add-on file is published.</summary>
    public const string DownloadPage = "https://github.com/lr7616307-art/The-World-Beyond-The-Silence-/releases/tag/telegram-x-addon";

    public string PackageName => AddonPackage;

    public bool IsInstalled
    {
        get
        {
            try { return application.PackageManager?.GetLaunchIntentForPackage(AddonPackage) is not null; }
            catch (Exception) { return false; }
        }
    }

    public bool TryOpen()
    {
        try
        {
            var intent = application.PackageManager?.GetLaunchIntentForPackage(AddonPackage);
            if (intent is null) return false;
            intent.AddFlags(ActivityFlags.NewTask);
            application.StartActivity(intent);
            return true;
        }
        catch (Exception) { return false; }
    }

    public bool TryOpenDownloadPage()
    {
        try
        {
            var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(DownloadPage));
            intent.AddFlags(ActivityFlags.NewTask);
            application.StartActivity(intent);
            return true;
        }
        catch (Exception) { return false; }
    }
}
