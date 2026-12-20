using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Libation.Mobile.Core;
using Libation.Mobile.Core.ArchiveOrg;
using Libation.Mobile.UI.ViewModels;

namespace Libation.Mobile.UI.Views;

/// <summary>Connects the standalone Archive.org discovery surface to the existing VØRATH library, queue and player.</summary>
public partial class MainView
{
    private ArchiveOrgCatalogueService? _archiveOrgCatalogue;
    private ArchiveOrgAccessService? _archiveOrgAccess;
    private ArchiveOrgFileResolver? _archiveOrgFileResolver;
    private ArchiveOrgStreamingService? _archiveOrgStreaming;
    private ArchiveOrgTrackDownloadService? _archiveOrgTrackDownloads;
    private ArchiveOrgPage? _archiveOrgPage;

    private void EnsureArchiveOrgServices()
    {
        if (_archiveOrgCatalogue is not null) return;
        _archiveOrgCatalogue = new ArchiveOrgCatalogueService(new HttpClient { Timeout = TimeSpan.FromSeconds(30) });
        _archiveOrgAccess = new ArchiveOrgAccessService();
        _archiveOrgFileResolver = new ArchiveOrgFileResolver();
        _archiveOrgStreaming = new ArchiveOrgStreamingService(_archiveOrgCatalogue, _archiveOrgAccess);
        var dataDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _archiveOrgTrackDownloads = new ArchiveOrgTrackDownloadService(
            _archiveOrgCatalogue, _archiveOrgAccess,
            new AudioFileDownloader(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }),
            Path.Combine(dataDirectory, "archiveorg-track-staging"));
    }

    private IDownloadTransport CreateArchiveOrgDownloadTransport(string dataDirectory)
    {
        EnsureArchiveOrgServices();
        return new ArchiveOrgDownloadTransport(
            _archiveOrgCatalogue!, _archiveOrgAccess!, _archiveOrgFileResolver!,
            new AudioFileDownloader(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }),
            Path.Combine(dataDirectory, "archiveorg-staging"));
    }

    private void FreeLibraryArchiveOrgClicked(object? sender, RoutedEventArgs e)
    {
        _viewModel.OpenFreeLibraryArchiveOrg();
        EnsureArchiveOrgServices();
        if (_archiveOrgPage is null)
        {
            var page = new ArchiveOrgPage(_archiveOrgCatalogue!, _archiveOrgAccess!, _archiveOrgFileResolver!, _archiveOrgStreaming!);
            page.CloseRequested += () => _viewModel.CloseLibraryPage();
            page.AddToLibraryRequested += ArchiveOrgAddToLibraryRequested;
            page.DownloadItemRequested += ArchiveOrgDownloadItemRequested;
            page.DownloadTrackRequested += ArchiveOrgDownloadTrackRequested;
            page.DownloadTracksRequested += ArchiveOrgDownloadTracksRequested;
            page.PlayTrackRequested += ArchiveOrgPlayTrackRequested;
            page.OpenOriginalRequested += ArchiveOrgOpenOriginalRequested;
            page.ShareRequested += ArchiveOrgShareRequested;
            _archiveOrgPage = page;
        }
        // Android/Avalonia can leave generated x:Name fields unset even after XAML loads.
        // Resolve the host from the live visual tree, as the other MainView controls do.
        var pageHost = ResolveControl(ArchiveOrgPageHost, "ArchiveOrgPageHost")
            ?? throw new InvalidOperationException("The Archive.org page host is unavailable.");
        pageHost.Content = _archiveOrgPage;
    }

    private async void ArchiveOrgAddToLibraryRequested(ArchiveOrgItemMetadata metadata)
    {
        try
        {
            var book = await _viewModel.AddArchiveOrgItemAsync(metadata);
            _archiveOrgPage?.ViewModel.MarkAddedToLibrary(metadata.Identifier);
            _viewModel.ReportAudioStatus($"Added “{book.Title}” to Free Library.");
        }
        catch (Exception exception)
        {
            _archiveOrgPage?.ViewModel.MarkAddToLibraryFailed(metadata.Identifier, SafeArchiveOrgError(exception));
            _viewModel.ReportAudioStatus("Could not add this Archive.org item: " + SafeArchiveOrgError(exception));
        }
    }

    private async void ArchiveOrgDownloadItemRequested(ArchiveOrgItemMetadata metadata)
    {
        try
        {
            var book = await _viewModel.AddArchiveOrgItemAsync(metadata);
            if (_downloadQueue is null)
                throw new InvalidOperationException("The shared download queue is unavailable.");
            await _viewModel.EnqueueSourceDownloadAsync(book);
            await _viewModel.RefreshDownloadQueueAsync();
            await StartPendingDownloadsAsync(book.Id);
            var item = (await _downloadQueue.GetItemsAsync()).FirstOrDefault(entry => entry.AudiobookId == book.Id);
            _viewModel.ReportAudioStatus(item?.Status switch
            {
                DownloadStatus.Completed => $"“{book.Title}” downloaded and added to your library.",
                DownloadStatus.Failed => item.ErrorMessage ?? "The Archive.org download failed.",
                DownloadStatus.Downloading => "Archive.org download started. Progress is available in Downloads.",
                _ => "Archive.org audiobook added to the download queue."
            });
        }
        catch (Exception exception)
        {
            _viewModel.ReportAudioStatus("Could not queue the Archive.org audiobook: " + SafeArchiveOrgError(exception));
        }
    }

    private async void ArchiveOrgDownloadTrackRequested(ArchiveOrgItemMetadata metadata, ArchiveOrgAudioTrack track)
    {
        await DownloadArchiveOrgTrackAsync(metadata, track);
    }

    private async void ArchiveOrgDownloadTracksRequested(
        ArchiveOrgItemMetadata metadata, IReadOnlyList<ArchiveOrgAudioTrack> tracks)
    {
        for (var index = 0; index < tracks.Count; index++)
        {
            await DownloadArchiveOrgTrackAsync(metadata, tracks[index]);
            if (index < tracks.Count - 1)
                await Task.Yield();
        }
    }

    private async Task DownloadArchiveOrgTrackAsync(ArchiveOrgItemMetadata metadata, ArchiveOrgAudioTrack track)
    {
        try
        {
            var book = await _viewModel.AddArchiveOrgItemAsync(metadata);
            var now = DateTimeOffset.UtcNow;
            var queueItem = new DownloadQueueItem(book.Id, DownloadStatus.Queued, now, now, DisplayTitle: book.Title);
            var progress = new Progress<DownloadQueueProgress>(value =>
                _viewModel.ReportDownloadSettingsStatus(value.TotalBytes is > 0
                    ? $"Archive.org · {value.Percentage:0}% · {value.BytesReceived / 1048576d:0.0} MB"
                    : $"Archive.org · {value.BytesReceived / 1048576d:0.0} MB downloaded"));
            var stagingPath = await _archiveOrgTrackDownloads!.DownloadAsync(queueItem, track, progress);
            var updated = await _viewModel.SaveArchiveOrgDownloadedTrackAsync(metadata, track, stagingPath);
            _viewModel.ReportAudioStatus($"Downloaded “{track.Title ?? track.FileName}” into “{updated.Title}”.");
        }
        catch (Exception exception)
        {
            _viewModel.ReportAudioStatus($"Could not download “{track.Title ?? track.FileName}”: " + SafeArchiveOrgError(exception));
        }
    }

    private async void ArchiveOrgPlayTrackRequested(ArchiveOrgItemMetadata metadata, ArchiveOrgAudioTrack track, Uri streamUri)
    {
        try
        {
            var book = await _viewModel.SetArchiveOrgStreamingUriAsync(metadata, track, streamUri);
            await PlayArchiveOrgAudiobookAsync(book);
        }
        catch (Exception exception)
        {
            _viewModel.ReportAudioStatus("Could not start Archive.org streaming: " + SafeArchiveOrgError(exception));
        }
    }

    private async Task PlayArchiveOrgAudiobookAsync(Audiobook book)
    {
        if (!Uri.TryCreate(book.StreamingAudioUri, UriKind.Absolute, out var streamUri) ||
            streamUri.Scheme != Uri.UriSchemeHttps)
        {
            _viewModel.ReportAudioStatus("This Archive.org item has no valid HTTPS stream address.");
            return;
        }
        _localAudioPlayer ??= PlatformLocalAudioPlayerFactory?.Invoke();
        if (_localAudioPlayer is not IStreamingAudioPlayer streamingPlayer)
        {
            _viewModel.ReportAudioStatus("This platform's current player does not support remote HTTPS streams.");
            return;
        }
        try
        {
            var generation = System.Threading.Interlocked.Increment(ref _playbackSessionGeneration);
            var title = string.IsNullOrWhiteSpace(book.StreamingTrackTitle)
                ? book.Title : book.Title + " — " + book.StreamingTrackTitle;
            streamingPlayer.PlayStream(streamUri, Math.Max(0, book.PlaybackPositionMilliseconds), title);
            _localAudioPlayer.SetArtwork(book.CoverImagePath);
            _playingAudiobookId = book.Id;
            ApplySavedBookSpeed(book.Id);
            _viewModel.SetNowPlayingBook(book.Id);
            _playbackProgressTimer.Start();
            _playbackCheckpointTimer.Start();
            RestoreSleepTimerUi();
            await _viewModel.MarkArchiveOrgPlaybackStartedAsync(book.Id);
            if (generation != System.Threading.Interlocked.Read(ref _playbackSessionGeneration)) return;
            _viewModel.ReportAudioStatus("Streaming from Archive.org: " + title);
            UpdatePlaybackProgressUi();
        }
        catch (Exception exception)
        {
            _viewModel.ReportAudioStatus("Archive.org streaming failed: " + SafeArchiveOrgError(exception));
        }
    }

    private async void ArchiveOrgOpenOriginalRequested(Uri uri)
    {
        try
        {
            var topLevel = TopLevel.GetTopLevel(this)
                ?? throw new InvalidOperationException("The application window is unavailable.");
            await topLevel.Launcher.LaunchUriAsync(uri);
        }
        catch (Exception exception)
        {
            _viewModel.ReportAudioStatus("Could not open Archive.org: " + SafeArchiveOrgError(exception));
        }
    }

    private async void ArchiveOrgShareRequested(string url)
    {
        try
        {
            if (PlatformShareTextAction is { } share)
            {
                share("Share Archive.org audiobook", url);
                _viewModel.ReportAudioStatus("Android share sheet opened.");
                return;
            }

            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard
                ?? throw new InvalidOperationException("Clipboard access is unavailable.");
            await clipboard.SetTextAsync(url);
            _viewModel.ReportAudioStatus("Archive.org item link copied.");
        }
        catch (Exception exception)
        {
            _viewModel.ReportAudioStatus("Could not share the Archive.org link: " + SafeArchiveOrgError(exception));
        }
    }

    private static string SafeArchiveOrgError(Exception exception)
    {
        var message = string.IsNullOrWhiteSpace(exception.Message) ? exception.GetType().Name : exception.Message.Trim();
        return message.Length > 240 ? message[..240] : message;
    }
}
