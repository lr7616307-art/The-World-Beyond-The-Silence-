namespace Libation.Mobile.Android;

internal sealed record PlaybackRecoverySnapshot(
    string FilePath, string Title, long PositionMilliseconds, long DurationMilliseconds,
    float PlaybackSpeed, bool WasPlaying, string? CoverImagePath = null,
    string[]? TrackPaths = null, long[]? TrackDurations = null);

/// <summary>Small durable checkpoint stored in app-private Android preferences.</summary>
internal static class PlaybackRecoveryStore
{
    private const string PreferencesName = "vorath_playback_recovery";
    private const string FilePathKey = "file_path";
    private const string TitleKey = "title";
    private const string PositionKey = "position_ms";
    private const string DurationKey = "duration_ms";
    private const string SpeedKey = "speed";
    private const string WasPlayingKey = "was_playing";
    private const string CoverImagePathKey = "cover_image_path";
    private const string TrackPathsKey = "track_paths";
    private const string TrackDurationsKey = "track_durations";
    private const char Separator = '\u001f';

    public static PlaybackRecoverySnapshot? Load(global::Android.Content.Context context)
    {
        var preferences = context.GetSharedPreferences(PreferencesName, global::Android.Content.FileCreationMode.Private);
        var path = preferences?.GetString(FilePathKey, null);
        if (string.IsNullOrWhiteSpace(path)) return null;
        var speed = preferences?.GetFloat(SpeedKey, 1f) ?? 1f;
        if (float.IsNaN(speed) || float.IsInfinity(speed)) speed = 1f;
        return new PlaybackRecoverySnapshot(path,
            preferences?.GetString(TitleKey, "Audiobook") ?? "Audiobook",
            Math.Max(0, preferences?.GetLong(PositionKey, 0) ?? 0),
            Math.Max(0, preferences?.GetLong(DurationKey, 0) ?? 0),
            Libation.Mobile.Core.PlaybackSpeedRules.Normalize(speed), preferences?.GetBoolean(WasPlayingKey, false) ?? false,
            preferences?.GetString(CoverImagePathKey, null),
            ReadTrackPaths(preferences), ReadTrackDurations(preferences));
    }

    public static void Save(global::Android.Content.Context context, PlaybackRecoverySnapshot snapshot)
    {
        var editor = context.GetSharedPreferences(PreferencesName, global::Android.Content.FileCreationMode.Private)?.Edit();
        editor?.PutString(FilePathKey, snapshot.FilePath);
        editor?.PutString(TitleKey, snapshot.Title);
        editor?.PutLong(PositionKey, Math.Max(0, snapshot.PositionMilliseconds));
        editor?.PutLong(DurationKey, Math.Max(0, snapshot.DurationMilliseconds));
        editor?.PutFloat(SpeedKey, Libation.Mobile.Core.PlaybackSpeedRules.Normalize(snapshot.PlaybackSpeed));
        editor?.PutBoolean(WasPlayingKey, snapshot.WasPlaying);
        editor?.PutString(CoverImagePathKey, snapshot.CoverImagePath);
        var multi = snapshot.TrackPaths is { Length: > 1 };
        editor?.PutString(TrackPathsKey, multi ? string.Join(Separator, snapshot.TrackPaths!) : null);
        editor?.PutString(TrackDurationsKey, multi && snapshot.TrackDurations is not null
            ? string.Join(Separator, snapshot.TrackDurations) : null);
        // Apply persists asynchronously so the five-second checkpoint never blocks
        // the main looper or causes audible playback stutter.
        editor?.Apply();
    }

    private static string[]? ReadTrackPaths(global::Android.Content.ISharedPreferences? preferences)
    {
        var raw = preferences?.GetString(TrackPathsKey, null);
        if (string.IsNullOrEmpty(raw)) return null;
        var parts = raw.Split(Separator);
        return parts.Length > 1 ? parts : null;
    }

    private static long[]? ReadTrackDurations(global::Android.Content.ISharedPreferences? preferences)
    {
        var raw = preferences?.GetString(TrackDurationsKey, null);
        if (string.IsNullOrEmpty(raw)) return null;
        return raw.Split(Separator).Select(x => long.TryParse(x, out var v) ? Math.Max(0, v) : 0).ToArray();
    }

    public static void Clear(global::Android.Content.Context context)
        => context.GetSharedPreferences(PreferencesName, global::Android.Content.FileCreationMode.Private)?.Edit()?.Clear()?.Apply();
}
