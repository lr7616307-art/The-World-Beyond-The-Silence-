using System.Text.Json;

namespace Libation.Mobile.Core;

/// <summary>Playback preferences. Kept apart from the download settings.</summary>
public sealed record PlayerSettings(
    int SkipBackSeconds = 10,
    int SkipForwardSeconds = 10,
    float DefaultSpeed = 1f,
    int AutoRewindSeconds = 1,
    bool KeepScreenOn = false,
    bool SilenceTrimming = false,
    int SilenceSensitivity = 0,
    bool FadePauseResume = false,
    bool FadeAtEnd = false,
    int FadeMilliseconds = 1000,
    int NotificationPlayer = 2)
{
    public static readonly int[] SkipChoices = [5, 10, 15, 30];
    public static readonly float[] SpeedChoices = [0.75f, 1f, 1.25f, 1.5f, 1.75f, 2f];
    public static readonly int[] AutoRewindChoices = [1, 2, 3, 5];
    public static readonly int[] SilenceSensitivityChoices = [0, 1, 2];
    public static readonly int[] FadeChoices = [500, 1000, 2000, 3000, 5000];

    public static string SilenceSensitivityName(int sensitivity) => sensitivity switch
    {
        1 => "Medium",
        2 => "High",
        _ => "Low"
    };

    public PlayerSettings Normalize() => this with
    {
        SkipBackSeconds = SkipBackSeconds >= 30 ? 30 : SkipChoices.Contains(SkipBackSeconds) ? SkipBackSeconds : 10,
        SkipForwardSeconds = SkipForwardSeconds >= 30 ? 30 : SkipChoices.Contains(SkipForwardSeconds) ? SkipForwardSeconds : 10,
        DefaultSpeed = 1f,
        AutoRewindSeconds = AutoRewindSeconds >= 5 ? 5 : AutoRewindChoices.Contains(AutoRewindSeconds) ? AutoRewindSeconds : 1,
        SilenceSensitivity = SilenceSensitivityChoices.Contains(SilenceSensitivity) ? SilenceSensitivity : 0,
        FadeMilliseconds = FadeChoices.Contains(FadeMilliseconds) ? FadeMilliseconds : 1000,
        NotificationPlayer = NotificationPlayer is 1 or 3 ? NotificationPlayer : 2
    };

    public static T Next<T>(IReadOnlyList<T> choices, T current) where T : IEquatable<T>
    {
        for (var i = 0; i < choices.Count; i++)
            if (choices[i].Equals(current)) return choices[(i + 1) % choices.Count];
        return choices[0];
    }
}

/// <summary>Shared by the app and the playback service (same process). A tiny JSON file; never throws.</summary>
public static class PlayerSettingsStore
{
    private static readonly object Gate = new();
    private static string? _directoryOverride;
    private static PlayerSettings? _current;

    public static event Action? Changed;

    public static void UseDirectory(string? directory) { lock (Gate) { _directoryOverride = directory; _current = null; } }

    private static string FilePath => Path.Combine(
        _directoryOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "player"),
        "player-settings.json");

    public static PlayerSettings Current
    {
        get
        {
            lock (Gate)
            {
                if (_current is not null) return _current;
                try
                {
                    _current = File.Exists(FilePath)
                        ? (JsonSerializer.Deserialize<PlayerSettings>(File.ReadAllText(FilePath)) ?? new PlayerSettings()).Normalize()
                        : new PlayerSettings();
                }
                catch (Exception) { _current = new PlayerSettings(); }
                return _current;
            }
        }
    }

    public static void Save(PlayerSettings settings)
    {
        var normalized = settings.Normalize();
        lock (Gate)
        {
            _current = normalized;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(normalized));
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch (Exception) { }
        }
        Changed?.Invoke();
    }
}

/// <summary>
/// How silence trimming decides what to skip. Every level only removes silence that lasts
/// well beyond a normal pause between sentences, and keeps a short natural gap.
/// </summary>
public readonly record struct SilenceTrimmingProfile(
    long MinimumSilenceMicroseconds,
    float RetentionRatio,
    long MaxSilenceToKeepMicroseconds,
    int MinVolumeToKeepPercentage,
    short ThresholdLevel)
{
    /// <summary>Low (default) is the most conservative; High detects shorter, quieter gaps.</summary>
    public static SilenceTrimmingProfile For(int sensitivity) => sensitivity switch
    {
        // Threshold is a raw 16-bit sample level; 1024 is roughly -30 dBFS, so these are all quieter than that.
        2 => new(500_000, 0.15f, 300_000, 0, 700),
        1 => new(1_000_000, 0.2f, 500_000, 0, 450),
        _ => new(2_000_000, 0.25f, 600_000, 0, 300)
    };
}
