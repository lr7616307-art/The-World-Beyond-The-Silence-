using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

[Collection("PlayerSettingsStore")]
public sealed class PlaybackSpeedRulesTests
{
    [Theory]
    [InlineData(1.0f, 1, 1.1f)]
    [InlineData(1.1f, 1, 1.2f)]
    [InlineData(1.2f, 1, 1.3f)]
    [InlineData(1.0f, -1, 0.9f)]
    [InlineData(0.9f, -1, 0.8f)]
    [InlineData(0.8f, -1, 0.7f)]
    [InlineData(1.25f, 1, 1.35f)]
    public void StepBy_MovesExactlyOneTenth(float start, int direction, float expected)
        => Assert.Equal(expected, PlaybackSpeedRules.StepBy(start, direction));

    [Fact]
    public void StepBy_NeverLeavesRange()
    {
        Assert.Equal(PlaybackSpeedRules.Maximum, PlaybackSpeedRules.StepBy(3.95f, 1));
        Assert.Equal(PlaybackSpeedRules.Maximum, PlaybackSpeedRules.StepBy(PlaybackSpeedRules.Maximum, 1));
        Assert.Equal(PlaybackSpeedRules.Minimum, PlaybackSpeedRules.StepBy(0.3f, -1));
        Assert.Equal(PlaybackSpeedRules.Minimum, PlaybackSpeedRules.StepBy(PlaybackSpeedRules.Minimum, -1));
    }

    [Fact]
    public void RepeatedSteps_DoNotDrift()
    {
        var speed = 1f;
        for (var i = 0; i < 10; i++) speed = PlaybackSpeedRules.StepBy(speed, 1);
        Assert.Equal(2f, speed);
        for (var i = 0; i < 10; i++) speed = PlaybackSpeedRules.StepBy(speed, -1);
        Assert.Equal(1f, speed);
    }

    [Theory]
    [InlineData(0f, 0.25f)]
    [InlineData(9f, 4f)]
    [InlineData(float.NaN, 1f)]
    [InlineData(float.PositiveInfinity, 1f)]
    public void Normalize_ClampsAndRejectsInvalid(float input, float expected)
        => Assert.Equal(expected, PlaybackSpeedRules.Normalize(input));

    [Fact]
    public void Format_UsesTwoDecimalsAndMultiplySign()
        => Assert.Equal("1.00\u00D7", PlaybackSpeedRules.Format(1f));

    [Fact]
    public void BookSpeedStore_KeepsSpeedPerBookAcrossReload()
    {
        var dir = Path.Combine(Path.GetTempPath(), "book-speeds-" + Guid.NewGuid().ToString("N"));
        try
        {
            BookSpeedStore.UseDirectory(dir);
            BookSpeedStore.Set("book-a", 1.75f);
            BookSpeedStore.Set("book-b", 0.6f);
            BookSpeedStore.UseDirectory(dir); // forces a reload from disk
            Assert.Equal(1.75f, BookSpeedStore.Get("book-a"));
            Assert.Equal(0.6f, BookSpeedStore.Get("book-b"));
            Assert.Null(BookSpeedStore.Get("book-c"));
            Assert.Null(BookSpeedStore.Get(null));
        }
        finally
        {
            BookSpeedStore.UseDirectory(null);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
