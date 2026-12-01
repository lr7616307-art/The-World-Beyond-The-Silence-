using Avalonia.Controls;
using Libation.Mobile.Core;
using Libation.Mobile.UI.ViewModels;

namespace Libation.Mobile.UI.Views;

public partial class MainView
{
    /// <summary>Set by the platform host before Avalonia creates the main view.</summary>
    public static Func<AudibleSignInViewModel>? PlatformSignInViewModelFactory { get; set; }

    /// <summary>
    /// Supplies a provider that restores the already-saved identity on demand.
    /// The shared UI remains usable without platform-specific account services.
    /// </summary>
    public static Func<ILibraryCatalogProvider>? PlatformLibraryCatalogProviderFactory { get; set; }

    /// <summary>Runs a non-invasive, platform-specific Widevine capability diagnostic.</summary>
    public static Func<string>? PlatformWidevineDiagnosticFactory { get; set; }

    /// <summary>Creates the platform audio player before the shared view is shown.</summary>
    public static Func<ILocalAudioPlayer>? PlatformLocalAudioPlayerFactory { get; set; }

    /// <summary>Creates the downloader for purchased Audible titles (licence, download, unlock).</summary>
    public static Func<IProviderAudiobookDownloader>? PlatformProviderDownloaderFactory { get; set; }

    /// <summary>Keeps the process alive while a download runs in the background.</summary>
    public static Func<IDownloadKeepAlive>? PlatformDownloadKeepAliveFactory { get; set; }

    /// <summary>Receives errors the UI recovered from, so the platform can record them.</summary>
    public static Action<string, Exception>? PlatformErrorReporter { get; set; }

    public static MainView CreatePlatformView()
    {
        var view = new MainView();
        var signInViewModel = PlatformSignInViewModelFactory?.Invoke();
        if (signInViewModel is not null
            && view.Content is TabControl tabs)
        {
            var accountTab = tabs.Items
                .OfType<TabItem>()
                .FirstOrDefault(tab => string.Equals(
                    tab.Header?.ToString(), "Account", StringComparison.Ordinal));

            if (accountTab?.Content is ScrollViewer { Content: StackPanel accountStack })
            {
                // Keep the native sign-in panel inside the visible Account tab,
                // rather than trying to insert it into the TabControl's root.
                accountStack.Children.Insert(
                    Math.Min(2, accountStack.Children.Count),
                    AudibleSignInPanel.Create(signInViewModel));
            }
        }

        return view;
    }
}
