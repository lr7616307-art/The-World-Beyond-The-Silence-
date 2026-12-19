using System.Text.Json;

namespace Libation.Mobile.Core;

/// <summary>Playback preferences. Kept apart from the download settings.</summary>
public sealed record PlayerSettings(
    int SkipBackSeconds = 10,
    int SkipForwardSeconds = 10,
    float DefaultSpeed = 1f,
    int AutoRewindSeconds = 0,
    bool KeepScreenOn = false)
{
    public static readonly int[] SkipChoices = [10, 15, 30, 60];
    public static readonly float[] SpeedChoices = [0.75f, 1f, 1.25f, 1.5f, 1.75f, 2f];
    public static readonly int[] AutoRewindChoices = [0, 3, 5, 10, 15];

    public PlayerSettings Normalize() => this with
    {
        SkipBackSeconds = SkipChoices.Contains(SkipBackSeconds) ? SkipBackSeconds : 10,
        SkipForwardSeconds = SkipChoices.Contains(SkipForwardSeconds) ? SkipForwardSeconds : 10,
        DefaultSpeed = SpeedChoices.Any(s => Math.Abs(s - DefaultSpeed) < 0.01f) ? DefaultSpeed : 1f,
        AutoRewindSeconds = AutoRewindChoices.Contains(AutoRewindSeconds) ? AutoRewindSeconds : 0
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
