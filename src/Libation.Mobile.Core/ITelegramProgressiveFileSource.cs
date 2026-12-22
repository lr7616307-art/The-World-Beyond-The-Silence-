namespace Libation.Mobile.Core;

/// <summary>
/// Optional Telegram capability for consumers that can read media while TDLib is still downloading it.
/// The returned stream is seekable, read-only and waits asynchronously when it reaches the downloaded prefix.
/// Disposing the stream detaches the observer but does not cancel the underlying Telegram transfer.
/// </summary>
public interface ITelegramProgressiveFileSource
{
    Task<Stream> OpenProgressiveReadAsync(
        TelegramMediaItem item,
        IProgress<long>? downloadedBytes = null,
        CancellationToken cancellationToken = default);
}
