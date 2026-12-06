namespace Libation.Mobile.Core;

/// <summary>Downloads the media of one Telegram message. The real one is in Libation.Mobile.Telegram.</summary>
public interface ITelegramFileSource
{
    /// <summary>Writes the file to <paramref name="destination"/>, reporting bytes written so far.</summary>
    Task DownloadAsync(TelegramMediaItem item, Stream destination, IProgress<long> bytesWritten, CancellationToken cancellationToken = default);
}

/// <summary>A Telegram download failed for a reason the user can act on (protected, removed, no access).</summary>
public sealed class TelegramDownloadException(string message, Exception? inner = null) : IOException(message, inner);
