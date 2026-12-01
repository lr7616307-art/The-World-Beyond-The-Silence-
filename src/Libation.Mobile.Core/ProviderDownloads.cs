namespace Libation.Mobile.Core;

/// <summary>Where a provider download has got to, for the screen and the notification.</summary>
public sealed record ProviderDownloadProgress(string Message, double? Percentage);

public sealed record ProviderDownloadReport(
    string AudiobookId, string Title, string Message, double? Percentage);

/// <summary>A finished, playable audio file in the downloader's working folder.</summary>
public sealed record ProviderDownloadResult(string FilePath, long SizeBytes);

/// <summary>
/// Downloads a purchased title from the account's provider and hands back a ready-to-play file.
/// The message of this exception is written for the user and is safe to store and show.
/// </summary>
public sealed class ProviderDownloadException(string userMessage) : Exception(userMessage);

public interface IProviderAudiobookDownloader
{
    /// <exception cref="ProviderDownloadException">The provider refused or the title cannot be fetched.</exception>
    Task<ProviderDownloadResult> DownloadAsync(
        Audiobook book,
        IProgress<ProviderDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Lets the platform keep the process alive while a long download runs with the app in the
/// background (on Android, a foreground service with a progress notification).
/// </summary>
public interface IDownloadKeepAlive
{
    /// <summary>Starts keeping the process alive. Dispose the result when downloads end.</summary>
    IDisposable Begin();

    void Update(string title, string message, double? percentage);
}
