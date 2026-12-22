using Libation.Mobile.Core;

namespace Libation.Mobile.UI.Services;

/// <summary>
/// Sends Audible catalogue IDs to the authenticated Audible licence source and
/// keeps ordinary direct-URL downloads on their existing provider-neutral path.
/// </summary>
public sealed class RoutedAudioDownloadSource : IAuthorizedAudioDownloadSource, IDownloadCacheCleaner
{
    private readonly IAuthorizedAudioDownloadSource _ordinarySource;
    private readonly Func<CancellationToken, Task<IAuthorizedAudioDownloadSource?>> _audibleSourceFactory;

    public RoutedAudioDownloadSource(
        IAuthorizedAudioDownloadSource ordinarySource,
        Func<CancellationToken, Task<IAuthorizedAudioDownloadSource?>> audibleSourceFactory)
    {
        _ordinarySource = ordinarySource ?? throw new ArgumentNullException(nameof(ordinarySource));
        _audibleSourceFactory = audibleSourceFactory ?? throw new ArgumentNullException(nameof(audibleSourceFactory));
    }

    public Task<AuthorizedAudioDownload> ResolveAsync(
        string audiobookId,
        CancellationToken cancellationToken = default)
    {
        if (!AudiobookIds.IsAudible(audiobookId))
            return _ordinarySource.ResolveAsync(audiobookId, cancellationToken);

        return ResolveAudibleAsync(audiobookId[AudiobookIds.AudiblePrefix.Length..], cancellationToken);
    }

    public Task<AuthorizedAudioDownload> ResolveAsync(
        DownloadQueueItem item,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!AudiobookIds.IsAudible(item.AudiobookId))
            return _ordinarySource.ResolveAsync(item, cancellationToken);

        return ResolveAudibleAsync(item.AudiobookId[AudiobookIds.AudiblePrefix.Length..], cancellationToken);
    }

    public async Task RemovePartialCacheAsync(DownloadQueueItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (AudiobookIds.IsAudible(item.AudiobookId))
        {
            var source = await _audibleSourceFactory(cancellationToken).ConfigureAwait(false);
            if (source is IDownloadCacheCleaner audibleCleaner)
                await audibleCleaner.RemovePartialCacheAsync(item, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_ordinarySource is IDownloadCacheCleaner ordinaryCleaner)
            await ordinaryCleaner.RemovePartialCacheAsync(item, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AuthorizedAudioDownload> ResolveAudibleAsync(
        string asin,
        CancellationToken cancellationToken)
    {
        var source = await _audibleSourceFactory(cancellationToken).ConfigureAwait(false);
        if (source is null)
            throw new InvalidOperationException(
                "No saved Audible account is available. Sign in to Audible, sync your library, and retry.");
        return await source.ResolveAsync(asin, cancellationToken).ConfigureAwait(false);
    }
}
