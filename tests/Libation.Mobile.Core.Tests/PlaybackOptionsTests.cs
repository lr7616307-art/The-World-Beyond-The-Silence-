using System.Text.Json;
using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

[Collection("PlayerSettingsStore")]
public sealed class PlaybackOptionsTests
{
    [Fact]
    public void NewOptions_AreOffByDefault()
    {
        var s = new PlayerSettings();
        Assert.False(s.SilenceTrimming);
        Assert.False(s.FadePauseResume);
        Assert.False(s.FadeAtEnd);
        Assert.Equal(0, s.SilenceSensitivity);
    }

    [Fact]
    public void OldSettingsFile_WithoutNewFields_StillLoads()
    {
        const string oldJson = "{\"SkipBackSeconds\":30,\"SkipForwardSeconds\":15,\"DefaultSpeed\":1.5,\"AutoRewindSeconds\":5,\"KeepScreenOn\":true}";
        var s = JsonSerializer.Deserialize<PlayerSettings>(oldJson)!.Normalize();
        Assert.Equal(30, s.SkipBackSeconds);
        Assert.True(s.KeepScreenOn);
        Assert.False(s.SilenceTrimming);
        Assert.Equal(1000, s.FadeMilliseconds);
    }

    [Fact]
    public void Normalize_RepairsInvalidSensitivityAndFade()
    {
        var s = new PlayerSettings(SilenceSensitivity: 9, FadeMilliseconds: 123).Normalize();
        Assert.Equal(0, s.SilenceSensitivity);
        Assert.Equal(1000, s.FadeMilliseconds);
    }

    [Fact]
    public void SilenceProfiles_LowIsMostConservative()
    {
        var low = SilenceTrimmingProfile.For(0);
        var medium = SilenceTrimmingProfile.For(1);
        var high = SilenceTrimmingProfile.For(2);
        // Longer required silence and a quieter threshold both protect speech.
        Assert.True(low.MinimumSilenceMicroseconds > medium.MinimumSilenceMicroseconds);
        Assert.True(medium.MinimumSilenceMicroseconds > high.MinimumSilenceMicroseconds);
        Assert.True(low.ThresholdLevel < medium.ThresholdLevel);
        Assert.True(medium.ThresholdLevel < high.ThresholdLevel);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void SilenceProfiles_NeverSkipOrdinarySentencePauses(int sensitivity)
    {
        var profile = SilenceTrimmingProfile.For(sensitivity);
        // Sentence gaps are well under half a second; trimming must not even start before that.
        Assert.True(profile.MinimumSilenceMicroseconds >= 500_000);
        Assert.InRange(profile.RetentionRatio, 0f, 1f);
        // Threshold must stay below the engine default (1024), which already treats soft speech as speech.
        Assert.True(profile.ThresholdLevel < 1024);
    }

    [Fact]
    public void Toggles_PersistThroughTheStore()
    {
        var dir = Path.Combine(Path.GetTempPath(), "playback-options-" + Guid.NewGuid().ToString("N"));
        try
        {
            PlayerSettingsStore.UseDirectory(dir);
            PlayerSettingsStore.Save(new PlayerSettings(SilenceTrimming: true, SilenceSensitivity: 2, FadePauseResume: true, FadeAtEnd: true, FadeMilliseconds: 3000));
            PlayerSettingsStore.UseDirectory(dir);
            var s = PlayerSettingsStore.Current;
            Assert.True(s.SilenceTrimming);
            Assert.Equal(2, s.SilenceSensitivity);
            Assert.True(s.FadePauseResume);
            Assert.True(s.FadeAtEnd);
            Assert.Equal(3000, s.FadeMilliseconds);
        }
        finally
        {
            PlayerSettingsStore.UseDirectory(null);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
