namespace Libation.Mobile.Core;

/// <summary>Optional capability for players that can play provider-approved remote HTTPS streams.</summary>
public interface IStreamingAudioPlayer
{
    void PlayStream(Uri streamUri, long startPositionMilliseconds = 0, string? title = null);
}
