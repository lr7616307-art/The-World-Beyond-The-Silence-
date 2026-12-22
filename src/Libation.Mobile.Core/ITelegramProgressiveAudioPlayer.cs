namespace Libation.Mobile.Core;

/// <summary>
/// Optional platform playback capability for media streams that are still being downloaded.
/// Implementations take ownership of the stream and must release it when playback is stopped.
/// </summary>
public interface ITelegramProgressiveAudioPlayer
{
    void PlayProgressive(Stream stream, string mimeType, long startPositionMilliseconds = 0, string? title = null);
}
