using System.Text.Json;
using Libation.Mobile.Core.Conversion;

namespace Libation.Mobile.Core;

/// <summary>Conversion and notification-player options. Everything is off / classic by default.</summary>
public sealed record FeatureSettings
{
    public bool AutoConvert { get; init; }
    public ConvertFormat AutoFormat { get; init; } = ConvertFormat.Mp3;
    public ConvertQuality AutoQuality { get; init; } = ConvertQuality.Normal;
    public bool AutoOnlyAboveSize { get; init; }
    public int AutoMinSizeMb { get; init; } = 100;
    public bool AutoOnlyWhileCharging { get; init; }
    public bool AutoKeepOriginal { get; init; } = true;
    /// <summary>"classic" (today's notification) or "card" (the new light player card).</summary>
    public string NotificationStyle { get; init; } = "classic";
}

public static class FeatureSettingsStore
{
    private static readonly object Gate = new();
    private static FeatureSettings? _current;
    public static event Action? Changed;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "player", "feature-settings.json");

    public static FeatureSettings Current
    {
        get
        {
            lock (Gate)
            {
                if (_current is not null) return _current;
                try { _current = File.Exists(FilePath) ? JsonSerializer.Deserialize<FeatureSettings>(File.ReadAllText(FilePath)) ?? new() : new(); }
                catch (Exception) { _current = new(); }
                // Formats removed since the setting was saved fall back to MP3.
                if (!Enum.IsDefined(_current.AutoFormat)) _current = _current with { AutoFormat = ConvertFormat.Mp3 };
                return _current;
            }
        }
    }

    public static void Update(Func<FeatureSettings, FeatureSettings> change)
    {
        lock (Gate)
        {
            _current = change(Current);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(_current));
            }
            catch (Exception) { }
        }
        Changed?.Invoke();
    }
}
