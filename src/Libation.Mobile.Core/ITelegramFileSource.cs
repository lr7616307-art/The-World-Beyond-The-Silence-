namespace Libation.Mobile.Core;

/// <summary>Downloads the media of one Telegram message. The real one is in Libation.Mobile.Telegram.</summary>
public interface ITelegramFileSource
{
    /// <summary>Size of one download request. Resuming always continues at a multiple of this.</summary>
    public const int ChunkSize = 512 * 1024;

    /// <summary>
    /// Writes the file to <paramref name="destination"/>, which is already positioned at
    /// <paramref name="resumeFrom"/> (a multiple of <see cref="ChunkSize"/>). Reports the
    /// total bytes of the file present so far (including the resumed part).
    /// </summary>
    Task DownloadAsync(TelegramMediaItem item, Stream destination, long resumeFrom, IProgress<long> bytesWritten, CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads straight into the source's own cache and returns that file's path, so the caller can copy it
    /// to its final place once (no extra temporary copy). Null when this source cannot do that.
    /// </summary>
    Task<string?> DownloadToCacheAsync(TelegramMediaItem item, IProgress<long> bytesWritten, CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(null);

    /// <summary>Bytes already held in the source's persistent partial-file cache.</summary>
    Task<long> GetCachedBytesAsync(TelegramMediaItem item, CancellationToken cancellationToken = default)
        => Task.FromResult(0L);

    /// <summary>Releases the source's completed cache entry after the transport has moved its file.</summary>
    Task ReleaseCachedFileAsync(TelegramMediaItem item, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>Cancels and removes a cached partial file when its queue entry is removed.</summary>
    Task RemoveCachedFileAsync(TelegramMediaItem item, CancellationToken cancellationToken = default)
        => ReleaseCachedFileAsync(item, cancellationToken);

    /// <summary>Small thumbnail (cover) of the file, or null when it has none.</summary>
    Task<byte[]?> DownloadThumbnailAsync(TelegramMediaItem item, CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);
}

/// <summary>A Telegram download failed for a reason the user can act on (protected, removed, no access).</summary>
public sealed class TelegramDownloadException(string message, Exception? inner = null) : IOException(message, inner);
