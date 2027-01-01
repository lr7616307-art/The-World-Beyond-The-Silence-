using Android.OS;
using Android.Content;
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

    /// <summary>
    /// When the app leaves the foreground (or memory gets tight), drop the decoded cover cache and
    /// collect, so the process stays small and Android's low-memory killer is less likely to pick it.
    /// Saved UI state and playback are untouched.
    /// </summary>
    internal static void TrimMemoryCaches(global::Android.Content.TrimMemory level)
    {
        if (level < global::Android.Content.TrimMemory.UiHidden) return;
        try
        {
            Libation.Mobile.UI.Controls.AsyncCoverImage.ReleaseCache();
            MainView.SaveUiStateOnPause();
            GC.Collect();
        }
        catch (Exception) { }
    }

    public override void OnTrimMemory(global::Android.Content.TrimMemory level)
    {
        base.OnTrimMemory(level);
        TrimMemoryCaches(level);
    }

    public override void OnCreate()
    {
        var startupClock = System.Diagnostics.Stopwatch.StartNew();
        base.OnCreate();
        Libation.Mobile.Core.DiagnosticLog.Write($"startup milestone: Android Application base OnCreate completed at {startupClock.ElapsedMilliseconds}ms");

        var localDataDirectory = global::System.Environment.GetFolderPath(
            global::System.Environment.SpecialFolder.LocalApplicationData);
        var appFilesDirectory = GetExternalFilesDir(null)?.AbsolutePath
            ?? FilesDir?.AbsolutePath
            ?? localDataDirectory;
        var persistentDownloadDirectory = GetExternalFilesDir("temp")?.AbsolutePath
            ?? Path.Combine(appFilesDirectory, "temp");
        Directory.CreateDirectory(appFilesDirectory);
        Directory.CreateDirectory(persistentDownloadDirectory);
        MainView.PlatformPersistentDownloadDirectory = persistentDownloadDirectory;

        // Record any crash so Settings → Diagnostics shows why the app closed.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Libation.Mobile.Core.DiagnosticLog.WriteFatal("UnhandledException: " + args.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, args) =>
            Libation.Mobile.Core.DiagnosticLog.WriteFatal("UnobservedTask: " + args.Exception);
        global::Android.Runtime.AndroidEnvironment.UnhandledExceptionRaiser += (_, args) =>
            Libation.Mobile.Core.DiagnosticLog.WriteFatal("AndroidUnhandled: " + args.Exception);

        // One shared queue instance and file, so status/progress cannot race.
        var queuePath = Path.Combine(
            global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.LocalApplicationData),
            "download-queue.json");
        var sharedDownloadQueue = new JsonDownloadQueue(queuePath);
        MainView.PlatformDownloadQueueFactory = () => sharedDownloadQueue;
        MainView.PlatformShareTextAction = (title, text) =>
        {
            var send = new Intent(Intent.ActionSend);
            send.SetType("text/plain");
            send.PutExtra(Intent.ExtraSubject, title);
            send.PutExtra(Intent.ExtraText, text);
            var chooser = Intent.CreateChooser(send, title);
            chooser.AddFlags(ActivityFlags.NewTask);
            StartActivity(chooser);
        };
        MainView.PlatformDownloadNotificationStartAction =
            title => AndroidDownloadNotificationService.Start(this, title);
        MainView.PlatformDownloadNotificationUpdateAction =
            info => AndroidDownloadNotificationService.Update(this, info);
        MainView.PlatformDownloadNotificationBookDoneAction =
            id => AndroidDownloadNotificationService.RemoveBook(this, id);
        MainView.PlatformDownloadNotificationFinishAction =
            () => AndroidDownloadNotificationService.Finish(this);
        MainView.PlatformDownloadNotificationCompletedAction =
            (title, text) => AndroidDownloadNotificationService.Complete(this, title, text);
        MainView.PlatformDownloadNotificationPausedAction =
            () => AndroidDownloadNotificationService.SetPaused(this);

        // Keep Android-only dependencies in the Android host. Both the complete
        // Audible identity and the minimum account session use encrypted storage.
        var secrets = new AndroidSecretStore(this);
        var snapshots = new AudibleIdentitySnapshotStore(secrets);
        var audiobookBayAccount = new AudiobookBayAccountService(secrets);
        MainView.PlatformAudiobookBayAccountServiceFactory = () => audiobookBayAccount;
        // Registration metadata must describe this real Android host. Do not send
        // an emulator fingerprint, fabricated Pixel model, or guessed carrier.
        var displayMetrics = Resources?.DisplayMetrics;
        var deviceInfo = new AudibleAndroidDeviceInfo(
            Build.Manufacturer ?? "Unknown",
            Build.Brand ?? "Unknown",
            Build.Model ?? "Unknown",
            Build.Device ?? "Unknown",
            Build.Product ?? "Unknown",
            Build.Fingerprint ?? "Unknown",
            Build.VERSION.Release ?? "Unknown",
            ((int)Build.VERSION.SdkInt).ToString(System.Globalization.CultureInfo.InvariantCulture),
            $"{Build.Manufacturer} {Build.Model}".Trim(),
            System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName,
            displayMetrics?.WidthPixels ?? 0,
            displayMetrics?.HeightPixels ?? 0);
        var deviceSerialStore = new AudibleAndroidDeviceSerialStore(this);
        var registrationClient = new AudiblePkceRegistrationClient(new HttpClient());
        var tokenRefresher = new AudibleTokenRefreshClient(new HttpClient(), new SystemDateTime());
        var authenticator = new AudibleAccountAuthenticator(
            snapshots, registrationClient, tokenRefresher, new SystemDateTime(),
            () => deviceInfo, () => deviceSerialStore.GetOrCreate());
        var connection = new AccountConnectionService(authenticator, new AccountSessionStore(secrets));
        var browser = new AndroidExternalBrowserLauncher(this);

        // Share one live view model so account state changes after login, sync and
        // disconnect are reflected by the account tile without rebuilding the view.
        var signInViewModel = new AudibleSignInViewModel(
            connection,
            browser,
            async cancellationToken =>
            {
                var savedIdentity = await snapshots.LoadAsync(cancellationToken);
                return AudibleAndroidRegistrationValidator.IsCurrentAndroidRegistration(savedIdentity);
            });
        MainView.PlatformSignInViewModelFactory = () => signInViewModel;
        MainView.PlatformAudibleMarketplaceProvider = () => signInViewModel.Marketplace;

        // The provider restores only the identity already stored on this device.
        // If the user has not signed in, sync reports that sign-in is required.
        MainView.PlatformLibraryCatalogProviderFactory =
            () => new SavedIdentityAudibleCatalogProvider(snapshots);
        MainView.PlatformUploadNotificationAction = AndroidUploadNotifier.Notify;
        Libation.Mobile.Core.BackgroundWork.ActiveChanged = active => AndroidBackgroundWorkService.Signal(this, active);
        MainView.PlatformDownloadNotificationAction = AndroidFileTransfers.Notify;
        MainView.PlatformSaveToDownloadsFunc = AndroidFileTransfers.SaveToDownloads;
        MainView.PlatformCancelNotificationAction = id =>
        {
            AndroidFileTransfers.Cancel(id);
            AndroidUploadNotifier.Cancel(id);
        };
        MainView.PlatformOpenFileAction = AndroidFileTransfers.Open;
        AndroidFileTransfers.ActionReceived = (id, op) => MainView.PlatformDownloadActionReceived?.Invoke(id, op);
        MainView.PlatformAudibleLibraryAddPageFactory =
            () => new AndroidAudibleLibraryAddPage(this, () => signInViewModel.Marketplace);
        var membershipChecker = new SavedIdentityAudibleMembershipChecker(snapshots);
        // Availability labels are off: Audible gave no reliable answer, and a wrong label is worse than none.
        _ = membershipChecker;
        MainView.PlatformAudiobookDetailsProviderFactory =
            () => new SavedIdentityAudibleBookDetailsProvider(snapshots);
        MainView.PlatformTelegramXAddon = new AndroidTelegramXAddon(this);
        MainView.PlatformOpenAudibleTitleFactory =
            asin => AndroidAudibleBookLauncher.OpenAsync(this, asin, signInViewModel.Marketplace);
        var audibleDownloadDirectory = Path.Combine(persistentDownloadDirectory, "audible-http");
        MainView.PlatformAudibleDownloadSourceFactory = async (quality, cancellationToken) =>
        {
            var source = await AudibleAudioDownloadSource.FromSavedIdentityAsync(
                snapshots, audibleDownloadDirectory, quality, cancellationToken);
            return (IAuthorizedAudioDownloadSource?)source;
        };
        // Downloads use the LibriSync pipeline: licence, download, unlock (AAXClean), validate.
        // It reads the identity saved at sign-in; the queue, notifications and folder
        // publishing stay exactly as they were.
        var rustBridge = new AndroidRustNativeBridge();
        var libriSyncDownloader = new RustAudiobookDownloader(
            rustBridge,
            new RustAccountStore(secrets),
            new AaxCleanDecryptor(),
            Path.Combine(global::System.Environment.GetFolderPath(
                global::System.Environment.SpecialFolder.LocalApplicationData), "librisync-downloads.db"),
            Path.Combine(persistentDownloadDirectory, "audible"),
            TimeProvider.System,
            accountSource: new SavedIdentityRustAccountSource(snapshots, tokenRefresher, rustBridge));
        var libriSyncFetcher = new LibriSyncDirectFetcher(libriSyncDownloader);
        MainView.PlatformDirectAudiobookFetcherFactory = () => libriSyncFetcher;
        MainView.PlatformLocalAudioPlayerFactory = () => new AndroidLocalAudioPlayer();
        var assemblyMetadata = System.Reflection.CustomAttributeExtensions
            .GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(typeof(AndroidApp).Assembly)
            .ToDictionary(x => x.Key, x => x.Value);
        AudiobookBayAccountService.BuiltInUsername = assemblyMetadata.GetValueOrDefault("AbbUsername") ?? string.Empty;
        AudiobookBayAccountService.BuiltInPassword = assemblyMetadata.GetValueOrDefault("AbbPassword") ?? string.Empty;
        var telegramKeys = Libation.Mobile.Telegram.TelegramAppKeys.TryCreate(
            assemblyMetadata.GetValueOrDefault("TelegramApiId"), assemblyMetadata.GetValueOrDefault("TelegramApiHash"));
        var telegramAccount = new Libation.Mobile.Telegram.TelegramAccountService(
            secrets,
            telegramKeys,
            Path.Combine(localDataDirectory, "telegram"),
            filesDirectory: persistentDownloadDirectory,
            deviceModel: $"{Build.Manufacturer} {Build.Model}".Trim(),
            platform: "Android",
            systemVersion: Build.VERSION.Release ?? string.Empty);
        MainView.PlatformTelegramAccountServiceFactory = () => telegramAccount;
        var telegramSource = new Libation.Mobile.Telegram.TelegramMessageSource(telegramAccount);
        MainView.PlatformTelegramMessageSourceFactory = () => telegramSource;
        MainView.PlatformTelegramTransportFactory = (store, staging, deleteArchives) =>
            new Libation.Mobile.Telegram.TelegramDownloadTransport(store, telegramSource, staging, deleteArchives);
        // DriveInfo reports 0 bytes free for the app folder on Android; StatFs gives the real number.
        Libation.Mobile.Core.StorageSpace.Provider = path =>
        {
            using var stat = new global::Android.OS.StatFs(path);
            return stat.AvailableBytes;
        };
        // Books kept in the user's own folder are content:// references; the uploader reads them through Android.
        Libation.Mobile.Core.AudioPath.ReferenceOpener = path =>
        {
            var resolver = global::Android.App.Application.Context.ContentResolver!;
            var uri = global::Android.Net.Uri.Parse(path)!;
            try
            {
                return resolver.OpenInputStream(uri) ?? throw new System.IO.IOException("That file could not be opened.");
            }
            catch (global::Java.Lang.SecurityException)
            {
                // A bare document address carries no permission of its own; re-address it through the folder the user granted.
                var viaTree = GrantedTreeDocumentUri(resolver, uri);
                if (viaTree is null)
                {
                    try
                    {
                        var grants = string.Join(" | ", resolver.PersistedUriPermissions.Select(g => g.Uri?.ToString()));
                        Libation.Mobile.Core.DiagnosticLog.Write($"No folder grant covers {uri}. Granted: [{grants}]");
                    }
                    catch (System.Exception) { }
                    throw new System.IO.IOException("Access to that folder was lost. Choose the download folder again in Settings.");
                }
                return resolver.OpenInputStream(viaTree) ?? throw new System.IO.IOException("That file could not be opened.");
            }
        };
        // Seekable, buffered read access (a real file descriptor) so tags can be read without copying the audio.
        Libation.Mobile.Core.AudioPath.ReferenceSeekableOpener = path =>
        {
            var resolver = global::Android.App.Application.Context.ContentResolver!;
            var uri = global::Android.Net.Uri.Parse(path)!;
            global::Android.OS.ParcelFileDescriptor? pfd;
            try { pfd = resolver.OpenFileDescriptor(uri, "r"); }
            catch (global::Java.Lang.SecurityException)
            {
                var viaTree = GrantedTreeDocumentUri(resolver, uri);
                if (viaTree is null) return null;
                pfd = resolver.OpenFileDescriptor(viaTree, "r");
            }
            if (pfd is null) return null;
            var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle((System.IntPtr)pfd.DetachFd(), true);
            var stream = new System.IO.FileStream(handle, System.IO.FileAccess.Read, 64 * 1024);
            return stream.CanSeek ? stream : null;
        };
        Libation.Mobile.Core.PlatformActions.ShareText = (title, text) =>
        {
            var send = new global::Android.Content.Intent(global::Android.Content.Intent.ActionSend);
            send.SetType("text/plain");
            send.PutExtra(global::Android.Content.Intent.ExtraSubject, title);
            send.PutExtra(global::Android.Content.Intent.ExtraText, text);
            var chooser = global::Android.Content.Intent.CreateChooser(send, "Share audiobook");
            chooser!.AddFlags(global::Android.Content.ActivityFlags.NewTask);
            global::Android.App.Application.Context.StartActivity(chooser);
        };
        Libation.Mobile.Core.PlatformActions.OpenFileLocation = path =>
        {
            try
            {
                string? parentDocId; string authority = "com.android.externalstorage.documents";
                if (path.StartsWith("content://", System.StringComparison.OrdinalIgnoreCase))
                {
                    var uri = global::Android.Net.Uri.Parse(path)!;
                    authority = uri.Authority ?? authority;
                    var docId = global::Android.Provider.DocumentsContract.GetDocumentId(uri);
                    var slash = docId?.LastIndexOf('/') ?? -1;
                    parentDocId = slash > 0 ? docId![..slash] : null;
                }
                else
                {
                    const string root = "/storage/emulated/0/";
                    if (!path.StartsWith(root, System.StringComparison.Ordinal)) return false;
                    var rel = path[root.Length..];
                    var slash = rel.LastIndexOf('/');
                    parentDocId = "primary:" + (slash > 0 ? rel[..slash] : string.Empty);
                }
                if (string.IsNullOrEmpty(parentDocId)) return false;
                var folder = global::Android.Provider.DocumentsContract.BuildDocumentUri(authority, parentDocId);
                var view = new global::Android.Content.Intent(global::Android.Content.Intent.ActionView);
                view.SetDataAndType(folder, global::Android.Provider.DocumentsContract.Document.MimeTypeDir);
                view.AddFlags(global::Android.Content.ActivityFlags.NewTask | global::Android.Content.ActivityFlags.GrantReadUriPermission);
                global::Android.App.Application.Context.StartActivity(view);
                return true;
            }
            catch (System.Exception) { return false; }
        };
        Libation.Mobile.Core.AudioPath.ReferenceDeleter = path =>
        {
            try
            {
                var resolver = global::Android.App.Application.Context.ContentResolver!;
                var uri = global::Android.Net.Uri.Parse(path)!;
                try { return global::Android.Provider.DocumentsContract.DeleteDocument(resolver, uri); }
                catch (global::Java.Lang.SecurityException)
                {
                    var viaTree = GrantedTreeDocumentUri(resolver, uri);
                    return viaTree is not null && global::Android.Provider.DocumentsContract.DeleteDocument(resolver, viaTree);
                }
            }
            catch (System.Exception) { return false; }
        };
        Libation.Mobile.Core.AudioPath.ReferenceFolderDeleter = path =>
        {
            try
            {
                var resolver = global::Android.App.Application.Context.ContentResolver!;
                var uri = global::Android.Net.Uri.Parse(path)!;
                var docId = global::Android.Provider.DocumentsContract.GetDocumentId(uri);
                var slash = docId.LastIndexOf('/');
                if (slash <= 0) return false;
                var parentId = docId[..slash];
                var authority = uri.Authority!;
                foreach (var grant in resolver.PersistedUriPermissions)
                {
                    if (!grant.IsWritePermission || grant.Uri is null) continue;
                    string rootId;
                    try { rootId = global::Android.Provider.DocumentsContract.GetTreeDocumentId(grant.Uri); } catch (System.Exception) { continue; }
                    // Only folders strictly inside the chosen root are ever deleted, never the root itself.
                    if (!parentId.StartsWith(rootId + "/", System.StringComparison.Ordinal)) continue;
                    var parentUri = global::Android.Provider.DocumentsContract.BuildDocumentUriUsingTree(grant.Uri, parentId);
                    return global::Android.Provider.DocumentsContract.DeleteDocument(resolver, parentUri!);
                }
            }
            catch (System.Exception) { }
            return false;
        };
        Libation.Mobile.Core.AppUiStateStore.Enabled = true;
        Libation.Mobile.Core.AudioPath.ReferencePersister = path =>
        {
            try
            {
                global::Android.App.Application.Context.ContentResolver!.TakePersistableUriPermission(
                    global::Android.Net.Uri.Parse(path)!, global::Android.Content.ActivityFlags.GrantReadUriPermission);
            }
            catch (System.Exception) { }
        };
        Libation.Mobile.Core.AudioPath.ReferenceNameResolver = path =>
        {
            try
            {
                using var cursor = global::Android.App.Application.Context.ContentResolver!.Query(global::Android.Net.Uri.Parse(path)!,
                    ["_display_name"], null, null, null);
                return cursor is not null && cursor.MoveToFirst() ? cursor.GetString(0) : null;
            }
            catch (System.Exception) { return null; }
        };
        AndroidAudioTranscoder.Install();
        Libation.Mobile.Core.PlatformActions.EnsureStorageAccess = () => MainActivity.EnsureAudioReadAccess();
        Libation.Mobile.Core.PlatformActions.FindAudioFiles = (names, size, ct) => System.Threading.Tasks.Task.Run<System.Collections.Generic.IReadOnlyList<string>>(() =>
        {
            var found = new System.Collections.Generic.List<string>();
            var wanted = new System.Collections.Generic.HashSet<string>(System.Linq.Enumerable.Select(names, n => n.ToLowerInvariant()));
            var audioExtensions = new[] { ".m4b", ".m4a", ".mp3", ".aac", ".ogg", ".opus", ".flac", ".wav", ".aax", ".aaxc" };
            bool Match(string? name, long length)
            {
                if (string.IsNullOrEmpty(name)) return false;
                var lower = name.ToLowerInvariant();
                if (wanted.Contains(lower)) return true;
                return size > 0 && length == size && System.Linq.Enumerable.Any(audioExtensions, e => lower.EndsWith(e, System.StringComparison.Ordinal));
            }
            var resolver = global::Android.App.Application.Context.ContentResolver!;
            try
            {
                var collection = global::Android.Provider.MediaStore.Audio.Media.ExternalContentUri!;
                using var cursor = resolver.Query(collection, ["_id", "_display_name", "_size"], null, null, null);
                while (cursor is not null && cursor.MoveToNext())
                {
                    ct.ThrowIfCancellationRequested();
                    if (Match(cursor.GetString(1), cursor.GetLong(2)))
                        found.Add(global::Android.Content.ContentUris.WithAppendedId(collection, cursor.GetLong(0))!.ToString()!);
                }
            }
            catch (System.OperationCanceledException) { throw; }
            catch (System.Exception) { }
            // Folders the person already gave the app access to (for example the download folder), searched down to six levels.
            try
            {
                foreach (var grant in resolver.PersistedUriPermissions)
                {
                    if (grant.Uri is null) continue;
                    string rootId;
                    try { rootId = global::Android.Provider.DocumentsContract.GetTreeDocumentId(grant.Uri); } catch (System.Exception) { continue; }
                    var stack = new System.Collections.Generic.Stack<(string Id, int Depth)>();
                    stack.Push((rootId, 0));
                    var visited = 0;
                    while (stack.Count > 0 && visited < 30000)
                    {
                        ct.ThrowIfCancellationRequested();
                        var (id, depth) = stack.Pop();
                        var children = global::Android.Provider.DocumentsContract.BuildChildDocumentsUriUsingTree(grant.Uri, id)!;
                        using var cursor = resolver.Query(children, ["document_id", "_display_name", "_size", "mime_type"], null, null, null);
                        while (cursor is not null && cursor.MoveToNext())
                        {
                            visited++;
                            var childId = cursor.GetString(0)!;
                            if (cursor.GetString(3) == global::Android.Provider.DocumentsContract.Document.MimeTypeDir)
                            { if (depth < 6) stack.Push((childId, depth + 1)); continue; }
                            if (Match(cursor.GetString(1), cursor.GetLong(2)))
                            {
                                var uri = global::Android.Provider.DocumentsContract.BuildDocumentUriUsingTree(grant.Uri, childId)!.ToString()!;
                                if (!found.Contains(uri)) found.Add(uri);
                            }
                        }
                    }
                }
            }
            catch (System.OperationCanceledException) { throw; }
            catch (System.Exception) { }
            return found;
        }, ct);
        MainView.PlatformTorrentFactory = (library, dataDirectory, downloadTempDirectory, deleteArchives) =>
            Libation.Mobile.Torrent.TorrentPlatform.Create(
                library, dataDirectory, deleteArchives, downloadTempDirectory);
        MainView.PlatformUnprotectedAudioConverterFactory =
            () => new AndroidUnprotectedAudioConverter(this);
    }

    internal static global::Android.Net.Uri? GrantedTreeDocumentUri(global::Android.Content.ContentResolver resolver, global::Android.Net.Uri document)
    {
        string? docId;
        try { docId = global::Android.Provider.DocumentsContract.GetDocumentId(document); }
        catch (System.Exception) { return null; }
        if (docId is null) return null;
        foreach (var grant in resolver.PersistedUriPermissions)
        {
            // A single picked file is also a persisted grant, but it is not a tree: skip it
            // instead of letting its exception end the search for the real folder grant.
            try
            {
                if (!grant.IsReadPermission || grant.Uri is not { } tree) continue;
                var treeId = global::Android.Provider.DocumentsContract.GetTreeDocumentId(tree);
                if (treeId is not null && (docId == treeId || docId.StartsWith(treeId + "/", System.StringComparison.Ordinal)))
                    return global::Android.Provider.DocumentsContract.BuildDocumentUriUsingTree(tree, docId);
            }
            catch (System.Exception) { }
        }
        return null;
    }

}
