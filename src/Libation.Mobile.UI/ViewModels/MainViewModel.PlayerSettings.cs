using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    public int SkipBackSeconds => PlayerSettingsStore.Current.SkipBackSeconds;
    public int SkipForwardSeconds => PlayerSettingsStore.Current.SkipForwardSeconds;
    public string SkipBackLabel => $"{PlayerSettingsStore.Current.SkipBackSeconds} seconds";
    public string SkipForwardLabel => $"{PlayerSettingsStore.Current.SkipForwardSeconds} seconds";
    public string DefaultSpeedLabel => $"{PlayerSettingsStore.Current.DefaultSpeed:0.##}×";
    public string AutoRewindLabel => PlayerSettingsStore.Current.AutoRewindSeconds == 0 ? "Off" : $"{PlayerSettingsStore.Current.AutoRewindSeconds} seconds";
    public string KeepScreenOnLabel => PlayerSettingsStore.Current.KeepScreenOn ? "On" : "Off";
    public string SilenceTrimmingLabel => PlayerSettingsStore.Current.SilenceTrimming ? "On" : "Off";
    public string SilenceSensitivityLabel => PlayerSettings.SilenceSensitivityName(PlayerSettingsStore.Current.SilenceSensitivity);
    public string FadePauseResumeLabel => PlayerSettingsStore.Current.FadePauseResume ? "On" : "Off";
    public string FadeAtEndLabel => PlayerSettingsStore.Current.FadeAtEnd ? "On" : "Off";
    public string FadeLengthLabel => $"{PlayerSettingsStore.Current.FadeMilliseconds / 1000.0:0.#} seconds";

    public string NotificationPlayerLabel => PlayerSettingsStore.Current.NotificationPlayer switch
    {
        1 => "Classic 1 – skip buttons and Save note",
        3 => "Card – cover card with skip buttons and bookmark",
        _ => "Classic 2 – chapter buttons and skip buttons"
    };
    public void CycleNotificationPlayer() => UpdatePlayerSettings(s => s with { NotificationPlayer = s.NotificationPlayer switch { 1 => 2, 2 => 3, _ => 1 } });

    private void RaisePlayerSettings()
    {
        OnPropertyChanged(nameof(NotificationPlayerLabel));
        OnPropertyChanged(nameof(SkipBackLabel));
        OnPropertyChanged(nameof(SkipForwardLabel));
        OnPropertyChanged(nameof(SkipBackSeconds));
        OnPropertyChanged(nameof(SkipForwardSeconds));
        OnPropertyChanged(nameof(DefaultSpeedLabel));
        OnPropertyChanged(nameof(AutoRewindLabel));
        OnPropertyChanged(nameof(KeepScreenOnLabel));
        OnPropertyChanged(nameof(SilenceTrimmingLabel));
        OnPropertyChanged(nameof(SilenceSensitivityLabel));
        OnPropertyChanged(nameof(FadePauseResumeLabel));
        OnPropertyChanged(nameof(FadeAtEndLabel));
        OnPropertyChanged(nameof(FadeLengthLabel));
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
    public void ToggleSilenceTrimming() => UpdatePlayerSettings(s => s with { SilenceTrimming = !s.SilenceTrimming });
    public void CycleSilenceSensitivity() => UpdatePlayerSettings(s => s with { SilenceSensitivity = PlayerSettings.Next(PlayerSettings.SilenceSensitivityChoices, s.SilenceSensitivity) });
    public void ToggleFadePauseResume() => UpdatePlayerSettings(s => s with { FadePauseResume = !s.FadePauseResume });
    public void ToggleFadeAtEnd() => UpdatePlayerSettings(s => s with { FadeAtEnd = !s.FadeAtEnd });
    public void CycleFadeLength() => UpdatePlayerSettings(s => s with { FadeMilliseconds = PlayerSettings.Next(PlayerSettings.FadeChoices, s.FadeMilliseconds) });
}
