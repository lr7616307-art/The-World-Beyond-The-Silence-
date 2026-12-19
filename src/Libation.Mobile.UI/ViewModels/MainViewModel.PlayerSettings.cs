using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    public string SkipBackLabel => $"{PlayerSettingsStore.Current.SkipBackSeconds} seconds";
    public string SkipForwardLabel => $"{PlayerSettingsStore.Current.SkipForwardSeconds} seconds";
    public string DefaultSpeedLabel => $"{PlayerSettingsStore.Current.DefaultSpeed:0.##}×";
    public string AutoRewindLabel => PlayerSettingsStore.Current.AutoRewindSeconds == 0 ? "Off" : $"{PlayerSettingsStore.Current.AutoRewindSeconds} seconds";
    public string KeepScreenOnLabel => PlayerSettingsStore.Current.KeepScreenOn ? "On" : "Off";

    private void RaisePlayerSettings()
    {
        OnPropertyChanged(nameof(SkipBackLabel));
        OnPropertyChanged(nameof(SkipForwardLabel));
        OnPropertyChanged(nameof(DefaultSpeedLabel));
        OnPropertyChanged(nameof(AutoRewindLabel));
        OnPropertyChanged(nameof(KeepScreenOnLabel));
    }

    private void UpdatePlayerSettings(Func<PlayerSettings, PlayerSettings> change)
    {
        PlayerSettingsStore.Save(change(PlayerSettingsStore.Current));
        RaisePlayerSettings();
    }

    public void CycleSkipBack() => UpdatePlayerSettings(s => s with { SkipBackSeconds = PlayerSettings.Next(PlayerSettings.SkipChoices, s.SkipBackSeconds) });
    public void CycleSkipForward() => UpdatePlayerSettings(s => s with { SkipForwardSeconds = PlayerSettings.Next(PlayerSettings.SkipChoices, s.SkipForwardSeconds) });
    public void CycleDefaultSpeed() => UpdatePlayerSettings(s => s with { DefaultSpeed = PlayerSettings.Next(PlayerSettings.SpeedChoices, s.DefaultSpeed) });
    public void CycleAutoRewind() => UpdatePlayerSettings(s => s with { AutoRewindSeconds = PlayerSettings.Next(PlayerSettings.AutoRewindChoices, s.AutoRewindSeconds) });
    public void ToggleKeepScreenOn() => UpdatePlayerSettings(s => s with { KeepScreenOn = !s.KeepScreenOn });
}
