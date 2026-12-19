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
        Assert.Equal(10, s.SkipForwardSeconds);
        Assert.Equal(1f, s.DefaultSpeed);
        Assert.Equal(0, s.AutoRewindSeconds);
    }

    [Fact]
    public void Next_CyclesAndWraps()
    {
        Assert.Equal(15, PlayerSettings.Next(PlayerSettings.SkipChoices, 10));
        Assert.Equal(10, PlayerSettings.Next(PlayerSettings.SkipChoices, 60));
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
