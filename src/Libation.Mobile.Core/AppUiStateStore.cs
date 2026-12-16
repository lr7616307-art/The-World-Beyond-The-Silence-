using System.Text.Json;

namespace Libation.Mobile.Core;

/// <summary>Where the user was in the app, so a process killed in the background reopens in the same place.</summary>
public sealed record AppUiState(
    string Tab = "Home",
    string Filter = "All",
    string SearchQuery = "",
    string? OpenBookId = null,
    int LibraryScrollIndex = 0);

/// <summary>A tiny JSON file. Reads and writes never throw; a bad file just means default state.</summary>
public static class AppUiStateStore
{
    private static readonly object Gate = new();
    private static string? _directoryOverride;

    /// <summary>Off by default so tests never share state; the Android app turns it on.</summary>
    public static bool Enabled { get; set; }
    private static bool Active => Enabled || _directoryOverride is not null;

    public static void UseDirectory(string? directory) { lock (Gate) _directoryOverride = directory; }

    private static string FilePath => Path.Combine(
        _directoryOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ui-state"),
        "ui-state.json");

    public static readonly string[] Tabs = ["Home", "Library", "Account", "Settings"];

    public static AppUiState Load()
    {
        if (!Active) return new AppUiState();
        try
        {
            lock (Gate)
            {
                if (!File.Exists(FilePath)) return new AppUiState();
                return JsonSerializer.Deserialize<AppUiState>(File.ReadAllText(FilePath)) ?? new AppUiState();
            }
        }
        catch (Exception) { return new AppUiState(); }
    }

    public static void Save(AppUiState state)
    {
        if (!Active) return;
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(state));
                File.Move(tmp, FilePath, overwrite: true);
            }
        }
        catch (Exception) { }
    }
}
