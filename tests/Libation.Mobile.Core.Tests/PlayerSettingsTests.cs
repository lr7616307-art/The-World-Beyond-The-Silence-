using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

[Collection("PlayerSettingsStore")]
public sealed class PlayerSettingsTests
{
    [Fact]
    public void Normalize_ReplacesUnknownValuesWithDefaults()
    {
        var s = new PlayerSettings(SkipBackSeconds: 7, SkipForwardSeconds: 99, DefaultSpeed: 9f, AutoRewindSeconds: 4).Normalize();
        Assert.Equal(10, s.SkipBackSeconds);
        Assert.Equal(30, s.SkipForwardSeconds);
        Assert.Equal(1f, s.DefaultSpeed);
        Assert.Equal(1, s.AutoRewindSeconds);
    }

    [Fact]
    public void Normalize_ClampsLegacySkipAndRewindValuesAndLocksDefaultSpeed()
    {
        var settings = new PlayerSettings(SkipBackSeconds: 60, SkipForwardSeconds: 45,
            DefaultSpeed: 2f, AutoRewindSeconds: 30).Normalize();

        Assert.Equal(30, settings.SkipBackSeconds);
        Assert.Equal(30, settings.SkipForwardSeconds);
        Assert.Equal(1f, settings.DefaultSpeed);
        Assert.Equal(5, settings.AutoRewindSeconds);
    }

    [Fact]
    public void Choices_ContainOnlySupportedIntervals()
    {
        Assert.Equal(new[] { 5, 10, 15, 30 }, PlayerSettings.SkipChoices);
        Assert.Equal(new[] { 1, 2, 3, 5 }, PlayerSettings.AutoRewindChoices);
        Assert.Equal(1f, new PlayerSettings(DefaultSpeed: 1.75f).Normalize().DefaultSpeed);
    }

    [Fact]
    public void Next_CyclesAndWraps()
    {
        Assert.Equal(15, PlayerSettings.Next(PlayerSettings.SkipChoices, 10));
        Assert.Equal(5, PlayerSettings.Next(PlayerSettings.SkipChoices, 30));
    }

    [Fact]
    public void Store_SavesAndReloads()
    {
        var dir = Path.Combine(Path.GetTempPath(), "player-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            PlayerSettingsStore.UseDirectory(dir);
            PlayerSettingsStore.Save(new PlayerSettings(SkipBackSeconds: 30, KeepScreenOn: true));
            PlayerSettingsStore.UseDirectory(dir);
            Assert.Equal(30, PlayerSettingsStore.Current.SkipBackSeconds);
            Assert.True(PlayerSettingsStore.Current.KeepScreenOn);
        }
        finally
        {
            PlayerSettingsStore.UseDirectory(null);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
