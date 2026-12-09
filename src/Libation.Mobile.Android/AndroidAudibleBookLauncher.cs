using Android.App;
using Android.Content;
using Libation.Mobile.Core;

namespace Libation.Mobile.Android;

/// <summary>Opens one Audible title page with the device's default handler and Audible's source attribution.</summary>
internal static class AndroidAudibleBookLauncher
{
    public static Task OpenAsync(Application application, string asin, string marketplace)
    {
        ArgumentNullException.ThrowIfNull(application);
        var titleUri = AudibleMarketplacePageAddress.CreateTitlePageUri(asin, marketplace);
        var uri = global::Android.Net.Uri.Parse(titleUri.AbsoluteUri);
        var appIntent = new Intent(Intent.ActionView, uri);
        appIntent.AddFlags(ActivityFlags.NewTask);

        try
        {
            application.StartActivity(appIntent);
        }
        catch (ActivityNotFoundException)
        {
            var browserIntent = new Intent(Intent.ActionView, uri);
            browserIntent.AddFlags(ActivityFlags.NewTask);
            application.StartActivity(browserIntent);
        }

        return Task.CompletedTask;
    }
}
