using System.Text.Json;

namespace Libation.Mobile.Core;

/// <summary>Single source of truth for the playback-speed range, step and rounding.</summary>
public static class PlaybackSpeedRules
{
    public const float Minimum = 0.25f;
    public const float Maximum = 4f;
    public const float Default = 1f;
    public const float Step = 0.1f;

    /// <summary>Clamps to the supported range and rounds to 0.01 so repeated steps never drift.</summary>
    public static float Normalize(float speed)
    {
        if (float.IsNaN(speed) || float.IsInfinity(speed)) return Default;
        return (float)Math.Round(Math.Clamp(speed, Minimum, Maximum), 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>Moves by exactly one 0.10x step in the given direction (+1 or -1).</summary>
    public static float StepBy(float current, int direction)
        => Normalize(Normalize(current) + Math.Sign(direction) * Step);

    public static string Format(float speed) => Normalize(speed).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "\u00D7";
}

/// <summary>
/// Remembers the playback speed chosen for each audiobook (keyed by the stable library id,
/// not the file path). A tiny JSON file next to the player settings; never throws.
/// </summary>
public static class BookSpeedStore
{
    private static readonly object Gate = new();
    private static string? _directoryOverride;
    private static Dictionary<string, float>? _speeds;

    public static void UseDirectory(string? directory) { lock (Gate) { _directoryOverride = directory; _speeds = null; } }

    private static string FilePath => Path.Combine(
        _directoryOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "player"),
        "book-speeds.json");

    private static Dictionary<string, float> Load()
    {
        if (_speeds is not null) return _speeds;
        try
        {
            _speeds = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<Dictionary<string, float>>(File.ReadAllText(FilePath)) ?? new()
                : new();
        }
        catch (Exception) { _speeds = new(); }
        return _speeds;
    }

    public static float? Get(string? bookId)
    {
        if (string.IsNullOrWhiteSpace(bookId)) return null;
        lock (Gate) return Load().TryGetValue(bookId, out var speed) ? PlaybackSpeedRules.Normalize(speed) : null;
    }

    public static void Set(string? bookId, float speed)
    {
        if (string.IsNullOrWhiteSpace(bookId)) return;
        lock (Gate)
        {
            var map = Load();
            map[bookId] = PlaybackSpeedRules.Normalize(speed);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(map));
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch (Exception) { }
        }
    }
}
