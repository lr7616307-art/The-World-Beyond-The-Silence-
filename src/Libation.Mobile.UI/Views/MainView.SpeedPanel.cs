using Avalonia.Controls;
using Avalonia.Interactivity;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.Views;

/// <summary>
/// Playback-speed panel for the full player: slider, ±0.10× buttons, presets and reset.
/// Every control drives the existing ILocalAudioPlayer, so the notification player and the
/// service stay in step. Speed is remembered per audiobook through <see cref="BookSpeedStore"/>.
/// </summary>
public partial class MainView
{
    // The slider is rounded to 0.05× while dragging so the engine is not flooded with tiny changes.
    private const float SliderRoundingStep = 0.05f;
    private bool _isSyncingSpeedUi;
    private bool _speedDragNeedsSave;
    private float _speedShown = PlaybackSpeedRules.Default;

    private sealed class SpeedSliderObserver(MainView owner) : IObserver<double>
    {
        public void OnNext(double value) => owner.SpeedSliderValueChanged((float)value);
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    private void WireSpeedPanel()
    {
        if (ResolveControl(SpeedSlider, "SpeedSlider") is not { } slider) return;
        Avalonia.AvaloniaObjectExtensions.GetObservable(
            slider, Avalonia.Controls.Primitives.RangeBase.ValueProperty)
            .Subscribe(new SpeedSliderObserver(this));
        // Persist once when the finger lifts instead of on every drag step.
        slider.AddHandler(PointerReleasedEvent, (_, _) => SaveSpeedAfterDrag(),
            RoutingStrategies.Bubble, handledEventsToo: true);
        slider.AddHandler(PointerCaptureLostEvent, (_, _) => SaveSpeedAfterDrag(),
            RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void SetSpeedSheetVisible(bool visible)
    {
        var sheet = ResolveControl(SpeedSheet, "SpeedSheet");
        if (sheet is not null) sheet.IsVisible = visible;
    }

    private void PlaybackSpeedClicked(object? sender, RoutedEventArgs e)
    {
        if (_localAudioPlayer is null || _playingAudiobookId is null)
        {
            _viewModel.ReportAudioStatus("Playback speed is available when an audiobook is playing.");
            return;
        }
        ShowSpeedInUi(_speedShown);
        SetSpeedSheetVisible(true);
    }

    private void CloseSpeedSheetClicked(object? sender, RoutedEventArgs e) => SetSpeedSheetVisible(false);

    private void SpeedSheetBodyTapped(object? sender, Avalonia.Input.TappedEventArgs e) => e.Handled = true;

    private void SpeedMinusClicked(object? sender, RoutedEventArgs e) => StepSpeed(-1);

    private void SpeedPlusClicked(object? sender, RoutedEventArgs e) => StepSpeed(+1);

    private void SpeedResetClicked(object? sender, RoutedEventArgs e) => ApplySpeed(PlaybackSpeedRules.Default, persist: true);

    private void SpeedPresetClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }
            && float.TryParse(tag, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var speed))
            ApplySpeed(speed, persist: true);
    }

    private void StepSpeed(int direction)
    {
        // Step from the last value shown, not the engine's, which updates asynchronously.
        ApplySpeed(PlaybackSpeedRules.StepBy(_speedShown, direction), persist: true);
    }

    private void SpeedSliderValueChanged(float rawValue)
    {
        if (_isSyncingSpeedUi) return;
        var rounded = PlaybackSpeedRules.Normalize(
            (float)Math.Round(rawValue / SliderRoundingStep) * SliderRoundingStep);
        _speedDragNeedsSave = true;
        ApplySpeed(rounded, persist: false);
    }

    private void SaveSpeedAfterDrag()
    {
        if (!_speedDragNeedsSave) return;
        _speedDragNeedsSave = false;
        if (_localAudioPlayer is not null)
            BookSpeedStore.Set(_playingAudiobookId, _speedShown);
    }

    /// <summary>Sends the speed to the playback engine first, then reflects it in the UI.</summary>
    private void ApplySpeed(float requested, bool persist)
    {
        if (_localAudioPlayer is null) return;
        var speed = PlaybackSpeedRules.Normalize(requested);
        try
        {
            _localAudioPlayer.SetPlaybackSpeed(speed);
        }
        catch (Exception)
        {
            _viewModel.ReportAudioStatus("Could not change playback speed.");
            return;
        }
        if (persist)
        {
            _speedDragNeedsSave = false;
            BookSpeedStore.Set(_playingAudiobookId, speed);
        }
        ShowSpeedInUi(speed);
        UpdatePlaybackProgressUi();
    }

    private void ShowSpeedInUi(float speed)
    {
        speed = PlaybackSpeedRules.Normalize(speed);
        _speedShown = speed;
        _isSyncingSpeedUi = true;
        try
        {
            if (ResolveControl(SpeedValueLabel, "SpeedValueLabel") is { } label)
                label.Text = PlaybackSpeedRules.Format(speed);
            if (ResolveControl(PlaybackSpeedValueLabel, "PlaybackSpeedValueLabel") is { } buttonLabel)
                buttonLabel.Text = FormatCompactSpeed(speed);
            if (ResolveControl(SpeedSlider, "SpeedSlider") is { } slider && Math.Abs(slider.Value - speed) > 0.001)
                slider.Value = speed;
        }
        finally { _isSyncingSpeedUi = false; }
    }

    private static string FormatCompactSpeed(float speed)
        => PlaybackSpeedRules.Normalize(speed).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "x";

    /// <summary>Applies the remembered speed, or the configured default, immediately after playback starts.</summary>
    private void ApplySavedBookSpeed(string? bookId)
    {
        if (_localAudioPlayer is null) return;
        var speed = BookSpeedStore.Get(bookId) ?? PlayerSettingsStore.Current.DefaultSpeed;
        try
        {
            _localAudioPlayer.SetPlaybackSpeed(speed);
            ShowSpeedInUi(speed);
        }
        catch (Exception) { }
    }

    // ---- Settings page handlers for silence trimming and fades ----
    private void ToggleSilenceTrimmingClicked(object? sender, RoutedEventArgs e) => _viewModel.ToggleSilenceTrimming();
    private void CycleSilenceSensitivityClicked(object? sender, RoutedEventArgs e) => _viewModel.CycleSilenceSensitivity();
    private void ToggleFadePauseResumeClicked(object? sender, RoutedEventArgs e) => _viewModel.ToggleFadePauseResume();
    private void ToggleFadeAtEndClicked(object? sender, RoutedEventArgs e) => _viewModel.ToggleFadeAtEnd();
    private void CycleFadeLengthClicked(object? sender, RoutedEventArgs e) => _viewModel.CycleFadeLength();
}
