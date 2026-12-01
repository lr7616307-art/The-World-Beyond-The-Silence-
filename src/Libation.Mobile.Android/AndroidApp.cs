using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Dinah.Core;
using Libation.Mobile.Audible;
using Libation.Mobile.Core;
using Libation.Mobile.Rust;
using Libation.Mobile.UI;
using Libation.Mobile.UI.Views;
using Libation.Mobile.UI.ViewModels;

namespace Libation.Mobile.Android;

[Application]
public class AndroidApp : AvaloniaAndroidApplication<App>
{
    protected AndroidApp(nint javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    public override void OnCreate()
    {
        StartupTrace.Mark("Application.OnCreate begin");
        base.OnCreate();
        CrashLog.Install(FilesDir?.AbsolutePath ?? System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData));

        // Keep Android-only dependencies in the Android host. Sign-in and library sync run
        // on LibriSync's Rust core; the account lives in Android Keystore-encrypted storage.
        var secrets = new AndroidSecretStore(this);
        var legacySnapshots = new AudibleIdentitySnapshotStore(secrets);
        var rustBridge = new AndroidRustNativeBridge();
        var rustAccounts = new RustAccountStore(secrets);
        var rustDatabase = Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
            "rust", "librisync.db");
        var authenticator = new RustAccountAuthenticator(
            rustBridge, rustAccounts, TimeProvider.System, rustDatabase,
            token => legacySnapshots.ClearAsync(token));
        var connection = new AccountConnectionService(authenticator, new AccountSessionStore(secrets));
        var browser = new AndroidExternalBrowserLauncher(this);

        MainView.PlatformSignInViewModelFactory =
            () => new AudibleSignInViewModel(connection, browser);

        // The provider restores only the account already stored on this device.
        // If the user has not signed in, sync reports that sign-in is required.
        MainView.PlatformLibraryCatalogProviderFactory =
            () => new RustLibraryCatalogProvider(rustBridge, rustAccounts, rustDatabase, TimeProvider.System);
        MainView.PlatformErrorReporter = CrashLog.Write;
        MainView.PlatformLocalAudioPlayerFactory = () => new AndroidLocalAudioPlayer();

        // Purchased titles: licence, download and unlock the way LibriSync does, with the
        // downloads kept alive by a foreground service when the app is in the background.
        MainView.PlatformProviderDownloaderFactory = () =>
            new ProviderAudiobookDownloader(new RustAudiobookDownloader(
                rustBridge, rustAccounts, new AndroidFfmpegRunner(), rustDatabase,
                Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "downloads"),
                TimeProvider.System));
        MainView.PlatformDownloadKeepAliveFactory = () => new AndroidDownloadKeepAlive(this);
        MainView.PlatformWidevineDiagnosticFactory = () =>
        {
            var result = new AndroidWidevineCapabilityProbe().Probe();
            return result.IsSupported
                ? $"Widevine supported. Security level: {result.SecurityLevel ?? "not reported"}. {result.Diagnostic}"
                : $"Widevine not available. {result.Diagnostic}";
        };
        StartupTrace.Mark("Application.OnCreate end");
    }
}
