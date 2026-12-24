using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using System.Security.Cryptography;
using System.Text;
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
    private ArchiveOrgPage? _universalArchiveOrgPage;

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
            _archiveOrgPage = CreateArchiveOrgPage(new ArchiveOrgViewModel(_archiveOrgCatalogue!, _archiveOrgAccess!, _archiveOrgFileResolver!, _archiveOrgStreaming!));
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
            book = await EnsureArchiveOrgArtworkAsync(book);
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
            book = await EnsureArchiveOrgArtworkAsync(book);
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
            book = await EnsureArchiveOrgArtworkAsync(book);
            if (_downloadQueue is null)
                throw new InvalidOperationException("The shared Downloads queue is unavailable.");

            var displayTitle = $"{book.Title} · {track.Title ?? track.FileName}";
            await _downloadQueue.EnqueueProviderAsync(book.Id, displayTitle);
            await _downloadQueue.UpdateStatusAsync(book.Id, DownloadStatus.Downloading);
            await _viewModel.RefreshDownloadQueueAsync();

            var now = DateTimeOffset.UtcNow;
            var queueItem = new DownloadQueueItem(book.Id, DownloadStatus.Downloading, now, now, DisplayTitle: displayTitle);
            var progress = new Progress<DownloadQueueProgress>(value =>
            {
                _ = _downloadQueue.UpdateProgressAsync(book.Id, value.BytesReceived, value.TotalBytes);
                _viewModel.ReportDownloadSettingsStatus(value.TotalBytes is > 0
                    ? $"Archive.org · {value.Percentage:0}% · {FormatArchiveOrgBytes(value.BytesReceived)} of {FormatArchiveOrgBytes(value.TotalBytes.Value)}"
                    : $"Archive.org · {FormatArchiveOrgBytes(value.BytesReceived)} downloaded");
            });
            var stagingPath = await _archiveOrgTrackDownloads!.DownloadAsync(queueItem, track, progress);
            var updated = await _viewModel.SaveArchiveOrgDownloadedTrackAsync(metadata, track, stagingPath);
            await _downloadQueue.UpdateStatusAsync(book.Id, DownloadStatus.Completed);
            await _viewModel.RefreshDownloadQueueAsync();
            _viewModel.ReportAudioStatus($"Downloaded “{track.Title ?? track.FileName}” into “{updated.Title}”.");
        }
        catch (Exception exception)
        {
            if (_downloadQueue is not null)
            {
                try
                {
                    await _downloadQueue.UpdateStatusAsync(
                        AudiobookIds.ForArchiveOrg(metadata.Identifier),
                        DownloadStatus.Failed,
                        SafeArchiveOrgError(exception));
                    await _viewModel.RefreshDownloadQueueAsync();
                }
                catch { /* Preserve the original transfer error. */ }
            }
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
            book = await EnsureArchiveOrgArtworkAsync(book);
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

    private async Task<Audiobook> EnsureArchiveOrgArtworkAsync(Audiobook book)
    {
        if (!string.IsNullOrWhiteSpace(book.CoverImagePath) && File.Exists(book.CoverImagePath))
            return book;
        if (!Uri.TryCreate(book.CoverImageUrl, UriKind.Absolute, out var coverUri) ||
            coverUri.Scheme != Uri.UriSchemeHttps ||
            !coverUri.Host.Equals("archive.org", StringComparison.OrdinalIgnoreCase))
            return book;

        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "archiveorg-covers");
            Directory.CreateDirectory(directory);
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(book.Id))).ToLowerInvariant();
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            using var response = await client.GetAsync(coverUri);
            response.EnsureSuccessStatusCode();
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            var extension = mediaType switch
            {
                "image/png" => ".png",
                "image/webp" => ".webp",
                "image/jpeg" => ".jpg",
                _ => ".jpg"
            };
            var path = Path.Combine(directory, key + extension);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            if (bytes.Length == 0 || bytes.Length > 12 * 1024 * 1024)
                return book;
            await File.WriteAllBytesAsync(path, bytes);
            return await _viewModel.SetArchiveOrgCoverImagePathAsync(book.Id, path);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("Archive.org cover artwork could not be cached: " + SafeArchiveOrgError(exception));
            return book;
        }
    }

    private static string FormatArchiveOrgBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024d:0.##} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024):0.##} MB";
        return $"{bytes / (1024d * 1024 * 1024):0.##} GB";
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

    private ArchiveOrgPage CreateArchiveOrgPage(ArchiveOrgViewModel viewModel, bool initialize = true)
    {
        var page = new ArchiveOrgPage(viewModel, initialize);
        page.CloseRequested += () => _viewModel.CloseLibraryPage();
        page.AddToLibraryRequested += ArchiveOrgAddToLibraryRequested;
        page.DownloadItemRequested += ArchiveOrgDownloadItemRequested;
        page.DownloadTrackRequested += ArchiveOrgDownloadTrackRequested;
        page.DownloadTracksRequested += ArchiveOrgDownloadTracksRequested;
        page.PlayTrackRequested += ArchiveOrgPlayTrackRequested;
        page.OpenOriginalRequested += ArchiveOrgOpenOriginalRequested;
        page.ShareRequested += ArchiveOrgShareRequested;
        return page;
    }

    private static string ArchiveOrgAudioFormatSummary(string? formats)
    {
        if (string.IsNullOrWhiteSpace(formats)) return "Audio available";

        string[] supported = ["MP3", "M4B", "M4A", "OGG", "VORBIS", "FLAC", "WAV", "AAC", "OPUS"];
        var audioFormats = formats
            .Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => supported.Any(format => value.Contains(format, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (audioFormats.Length == 0) return "Audio available";
        var visible = string.Join(", ", audioFormats.Take(3));
        return audioFormats.Length > 3 ? visible + $" +{audioFormats.Length - 3} more" : visible;
    }

    private async Task<IReadOnlyList<UniversalSearchResult>> SearchArchiveOrgUniversalAsync(string query, CancellationToken cancellationToken)
    {
        EnsureArchiveOrgServices();
        var viewModel = new ArchiveOrgViewModel(_archiveOrgCatalogue!, _archiveOrgAccess!, _archiveOrgFileResolver!, _archiveOrgStreaming!);
        viewModel.OpenSearchSection();
        viewModel.SearchText = query;
        await viewModel.SearchAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (viewModel.Results.Count == 0 && viewModel.StatusMessage.StartsWith("Archive.org results could not be loaded", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(viewModel.StatusMessage);
        return viewModel.Results.Select(item => new UniversalSearchResult(
            "Archive.org",
            item.Identifier,
            item.DisplayTitle,
            item.DisplayCreator,
            item.Narrator ?? string.Empty,
            string.Empty,
            ArchiveOrgAudioFormatSummary(item.Format),
            item.Language ?? string.Empty,
            "https://archive.org/services/img/" + Uri.EscapeDataString(item.Identifier),
            new ArchiveOrgUniversalSearchContext(viewModel, item))).ToArray();
    }

    private async Task OpenUniversalArchiveOrgResultAsync(UniversalSearchResult result)
    {
        if (result.ProviderPayload is not ArchiveOrgUniversalSearchContext context) return;
        _viewModel.OpenArchiveOrgFromUniversalSearch();
        EnsureArchiveOrgServices();
        _universalArchiveOrgPage = CreateArchiveOrgPage(context.ViewModel, initialize: false);
        var pageHost = ResolveControl(ArchiveOrgPageHost, "ArchiveOrgPageHost")
            ?? throw new InvalidOperationException("The Archive.org page host is unavailable.");
        pageHost.Content = _universalArchiveOrgPage;
        await context.ViewModel.OpenDetailsAsync(context.Item);
    }

    private sealed record ArchiveOrgUniversalSearchContext(ArchiveOrgViewModel ViewModel, ArchiveOrgSearchItem Item);

}
