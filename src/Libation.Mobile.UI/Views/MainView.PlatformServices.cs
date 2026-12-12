using Avalonia.Controls;
using Libation.Mobile.Core;
using Libation.Mobile.UI.ViewModels;

namespace Libation.Mobile.UI.Views;

public interface IAudibleWidevinePlaybackCoordinator : IAudibleOfflineDownloadBackend
{
    Task<AudibleWidevineRenewalProbeResult> ProbeOfflineLicenseRenewalAsync(string asin, CancellationToken cancellationToken = default);
    Task AcquireOfflineLicenseAsync(string asin, CancellationToken cancellationToken = default);
    Task DownloadOfflineMediaAsync(string asin, CancellationToken cancellationToken = default);
    Task PlayAsync(string asin, string title, long startPositionMilliseconds = 0, bool autoPlay = true, CancellationToken cancellationToken = default);
    Task RemoveOfflineLicenseAsync(string asin, CancellationToken cancellationToken = default);
    Task RemoveAllOfflineLicensesAsync(CancellationToken cancellationToken = default);
}

public partial class MainView
{
    /// <summary>Starts the Android foreground notification for the regular ADRM download queue.</summary>
    public static Action<string>? PlatformDownloadNotificationStartAction { get; set; }

    /// <summary>Updates the active download notification with bytes, speed and ETA.</summary>
    public static Action<DownloadNotificationInfo>? PlatformDownloadNotificationUpdateAction { get; set; }

    /// <summary>Stops the foreground download notification after the queue finishes.</summary>
    public static Action? PlatformDownloadNotificationFinishAction { get; set; }

    /// <summary>Shows a dismissible "finished" notification (title, text) when a run ends.</summary>
    public static Action<string, string>? PlatformDownloadNotificationCompletedAction { get; set; }

    /// <summary>Keeps a paused queue visible in notifications with a Resume action.</summary>
    public static Action? PlatformDownloadNotificationPausedAction { get; set; }

    /// <summary>Removes the separate notification of one book that stopped downloading.</summary>
    public static Action<string>? PlatformDownloadNotificationBookDoneAction { get; set; }

    /// <summary>Notification action callbacks routed to the same ADRM queue worker as the UI.</summary>
    public static Action? PlatformDownloadQueuePauseAction { get; set; }
    public static Action? PlatformDownloadQueueResumeAction { get; set; }
    public static Action<string>? PlatformDownloadPauseBookAction { get; set; }
    public static Action<string>? PlatformDownloadResumeBookAction { get; set; }

    /// <summary>Creates an authorized Widevine offline-licence/playback coordinator on demand.</summary>
    public static Func<CancellationToken, Task<IAudibleWidevinePlaybackCoordinator?>>? PlatformWidevinePlaybackCoordinatorFactory { get; set; }

    /// <summary>Starts the provider-authorized offline download in Android's foreground service.</summary>
    public static Action<string, string>? PlatformAudibleOfflineDownloadStartAction { get; set; }

    /// <summary>Called after the foreground service verifies the offline licence and all DASH byte ranges.</summary>
    public static Action<string>? PlatformWidevineOfflineDownloadCompletedAction { get; set; }

    /// <summary>Set by the platform host before Avalonia creates the main view.</summary>
    public static Func<AudibleSignInViewModel>? PlatformSignInViewModelFactory { get; set; }

    /// <summary>Returns the active Audible account marketplace (in, us, uk, etc.) for catalogue searches.</summary>
    public static Func<string>? PlatformAudibleMarketplaceProvider { get; set; }

    /// <summary>
    /// Supplies a provider that restores the already-saved identity on demand.
    /// The shared UI remains usable without platform-specific account services.
    /// </summary>
    public static Func<ILibraryCatalogProvider>? PlatformLibraryCatalogProviderFactory { get; set; }

    /// <summary>Runs a non-invasive, platform-specific Widevine capability diagnostic.</summary>
    public static Func<string>? PlatformWidevineDiagnosticFactory { get; set; }

    /// <summary>Shares the app's single durable queue instance with Android background services.</summary>
    public static Func<IDownloadQueue>? PlatformDownloadQueueFactory { get; set; }

    /// <summary>Pauses an active provider-authorized Audible Widevine download.</summary>
    public static Action<string, string>? PlatformAudibleOfflineDownloadPauseAction { get; set; }

    /// <summary>Raised by the foreground service after it persists a queue status or progress update.</summary>
    public static Action? PlatformWidevineOfflineDownloadQueueChangedAction { get; set; }

    /// <summary>Creates the in-app Audible title-page flow; completion is verified by library sync.</summary>
    public static Func<IAudibleLibraryAddPage?>? PlatformAudibleLibraryAddPageFactory { get; set; }
    /// <summary>(id, title, text, ongoing) → a system notification for background Telegram uploads.</summary>
    public static Action<int, string, string, bool>? PlatformUploadNotificationAction { get; set; }
    /// <summary>(id, title, text, ongoing, openUri, mimeType) → a notification that can open the saved file.</summary>
    public static Action<int, string, string, bool, string?, string?>? PlatformDownloadNotificationAction { get; set; }
    /// <summary>(temp file, display name, mime type) → copies the file into the phone's Downloads folder; returns its content uri.</summary>
    /// <summary>Set by the view model: a notification button (pause/resume) was tapped for this notification id.</summary>
    public static Action<int, string>? PlatformDownloadActionReceived { get; set; }
    /// <summary>(uri, mime type) → opens a saved file in the phone's own player/viewer chooser.</summary>
    public static Action<string, string>? PlatformOpenFileAction { get; set; }
    /// <summary>Checks Audible availability as the signed-in account.</summary>
    public static IAudibleMembershipChecker? PlatformAudibleMembershipChecker { get; set; }
    public static Action<int>? PlatformCancelNotificationAction { get; set; }
    public static Func<string, string, string, string?>? PlatformSaveToDownloadsFunc { get; set; }

    /// <summary>Creates an on-demand provider metadata reader for book details.</summary>
    public static Func<IAudiobookDetailsProvider>? PlatformAudiobookDetailsProviderFactory { get; set; }

    /// <summary>Optional pipeline that fetches a finished, unlocked file for Audible titles.</summary>
    public static Func<IDirectAudiobookFetcher?>? PlatformDirectAudiobookFetcherFactory { get; set; }

    /// <summary>Creates an authorized Audible media source from the saved account identity.</summary>
    public static Func<AudibleDownloadQuality, CancellationToken, Task<IAuthorizedAudioDownloadSource?>>? PlatformAudibleDownloadSourceFactory { get; set; }

    /// <summary>Legacy external title launcher, retained for non-download navigation only.</summary>
    public static Func<string, Task>? PlatformOpenAudibleTitleFactory { get; set; }

    /// <summary>Optional Telegram X add-on (separate app). Null on platforms without one.</summary>
    public static ITelegramXAddon? PlatformTelegramXAddon { get; set; }

    private static (long Chat, bool AsOne, long[] Ids)? _pendingTelegramAdd;
    private static MainView? _liveInstance;

    /// <summary>Called by the host when the Telegram X add-on sends picked files: vorath://telegram-add?chat=&mode=&ids=</summary>
    public static void QueueTelegramAdd(long chat, bool asOne, long[] ids)
    {
        _pendingTelegramAdd = (chat, asOne, ids);
        _liveInstance?.RunPendingTelegramAdd();
    }

    private void RunPendingTelegramAdd()
    {
        if (_pendingTelegramAdd is not { } job) return;
        _pendingTelegramAdd = null;
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            _viewModel.SelectTab(1);
            _viewModel.SelectLibrarySource(1); // Telegram
            await _viewModel.AddTelegramFilesFromAddonAsync(job.Chat, job.Ids, job.AsOne);
        });
    }

    /// <summary>The user's Telegram account service; null on platforms without Telegram support.</summary>
    public static Func<ITelegramAccountService?>? PlatformTelegramAccountServiceFactory { get; set; }

    /// <summary>Creates the independent Audiobook Bay web-account session service.</summary>
    public static Func<IAudiobookBayAccountService?>? PlatformAudiobookBayAccountServiceFactory { get; set; }

    /// <summary>Reads the user's Telegram chats and files; null where Telegram is unsupported.</summary>
    public static Func<ITelegramMessageSource?>? PlatformTelegramMessageSourceFactory { get; set; }

    /// <summary>Builds the Telegram download transport from (catalogue store, staging folder, delete-archives setting).</summary>
    public static Func<ITelegramCatalogueStore, string, Func<bool>, IDownloadTransport?>? PlatformTelegramTransportFactory { get; set; }

    /// <summary>Builds the torrent services from (library, data folder, delete-archives setting); null where torrents are unsupported.</summary>
    public static Func<ILibraryRepository, string, Func<bool>, TorrentServices?>? PlatformTorrentFactory { get; set; }

    /// <summary>Creates the platform audio player before the shared view is shown.</summary>
    public static Func<ILocalAudioPlayer>? PlatformLocalAudioPlayerFactory { get; set; }

    /// <summary>Creates a converter for already-unprotected local audio. Protected AAX/AAXC is rejected.</summary>
    public static Func<IUnprotectedAudioConverter>? PlatformUnprotectedAudioConverterFactory { get; set; }

    public static MainView CreatePlatformView()
    {
        var view = new MainView();
        var signInViewModel = PlatformSignInViewModelFactory?.Invoke();
        if (signInViewModel is not null
            && view.FindControl<StackPanel>("AccountContentPanel") is { } accountStack)
        {
            // Navigation uses visibility-switched page panels, not a TabControl.
            // Attach the account tile directly beneath the Accounts heading so
            // it is present even on a fresh, logged-out installation.
            accountStack.Children.Insert(
                Math.Min(1, accountStack.Children.Count),
                AudibleSignInPanel.Create(
                    signInViewModel,
                    () => view.AudibleSignInClicked(null, new Avalonia.Interactivity.RoutedEventArgs())));
        }

        return view;
    }
}

/// <summary>Everything the download notification shows. Empty text means "not known yet".</summary>
public sealed record DownloadNotificationInfo(
    string Title, string Stage, int? Percent, string SizeText, string SpeedText, string EtaText,
    string? AudiobookId = null, int RunningCount = 1);
