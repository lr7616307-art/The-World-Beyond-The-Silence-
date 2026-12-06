namespace Libation.Mobile.Core;

/// <summary>Platform adapter for playing an app-managed local audiobook file.</summary>
public interface ILocalAudioPlayer : IDisposable
{
    bool IsPlaying { get; }
    string? CurrentFilePath { get; }
    long PositionMilliseconds { get; }
    long DurationMilliseconds { get; }
    float PlaybackSpeed { get; }
    void Play(string filePath, long startPositionMilliseconds = 0, string? title = null);
    /// <summary>Plays several files as one continuous book; positions are on the whole-book timeline.</summary>
    void PlayTracks(IReadOnlyList<AudioTrack> tracks, long startPositionMilliseconds = 0, string? title = null)
    {
        if (tracks.Count == 0) throw new ArgumentException("At least one track is required.", nameof(tracks));
        Play(tracks[0].Path, startPositionMilliseconds, title);
    }
    void Pause();
    void Resume();
    void Seek(long positionMilliseconds);
    void SetPlaybackSpeed(float speed);
    /// <summary>Optional artwork path for the platform media notification.</summary>
    void SetArtwork(string? coverImagePath) { }
}


/// <summary>
/// Optional live-state notifications for platform players. The playback engine
/// remains the source of truth; consumers reread its current snapshot on change.
/// </summary>
public interface ILocalAudioPlayerStateNotifier
{
    event EventHandler? PlaybackStateChanged;
}

/// <summary>Raised only when a locally playable audiobook reaches its natural end.</summary>
public sealed class AudioPlaybackCompletedEventArgs(string filePath, long durationMilliseconds) : EventArgs
{
    public string FilePath { get; } = filePath;
    public long DurationMilliseconds { get; } = Math.Max(0, durationMilliseconds);
}

/// <summary>
/// Optional notification for natural end-of-file events. Explicit Stop/Pause,
/// view unload and decoder errors must not be reported as successful completion.
/// </summary>
public interface ILocalAudioPlayerCompletionNotifier
{
    event EventHandler<AudioPlaybackCompletedEventArgs>? PlaybackCompleted;
}
