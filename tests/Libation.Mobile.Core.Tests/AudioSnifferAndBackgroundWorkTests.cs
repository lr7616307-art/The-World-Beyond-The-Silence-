using Libation.Mobile.Core;
using Libation.Mobile.Core.Conversion;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class AudioSnifferAndBackgroundWorkTests
{
    [Theory]
    [InlineData(new byte[] { 0x49, 0x44, 0x33, 3, 0, 0 }, ".mp3")]
    [InlineData(new byte[] { 0xFF, 0xFB, 0x90, 0x00 }, ".mp3")]
    [InlineData(new byte[] { 0xFF, 0xF3, 0x48, 0x00 }, ".mp3")]
    [InlineData(new byte[] { 0xFF, 0xF1, 0x50, 0x80 }, ".aac")]
    [InlineData(new byte[] { 0, 0, 0, 24, 0x66, 0x74, 0x79, 0x70, 0x4D, 0x34, 0x41, 0x20 }, ".m4a")]
    [InlineData(new byte[] { 0x4F, 0x67, 0x67, 0x53 }, ".ogg")]
    [InlineData(new byte[] { 0x66, 0x4C, 0x61, 0x43 }, ".flac")]
    public void Recognises_audio_by_content(byte[] head, string expected)
    {
        using var stream = new MemoryStream(head);
        stream.Position = 1;
        Assert.Equal(expected, AudioSniffer.DetectExtension(stream));
        Assert.Equal(1, stream.Position);
    }

    [Fact]
    public void Rejects_other_content() => Assert.Null(AudioSniffer.FromHeader("<html></html>"u8));

    [Fact]
    public void Bitrates_stay_between_16_and_64()
    {
        Assert.Equal(16, AudioConversion.ClampKbps(1));
        Assert.Equal(64, AudioConversion.ClampKbps(320));
        foreach (var format in Enum.GetValues<ConvertFormat>())
            foreach (var quality in Enum.GetValues<ConvertQuality>())
                Assert.InRange(AudioConversion.PresetKbps(format, quality), 16, 64);
    }

    [Fact]
    public void Background_work_signals_only_on_first_start_and_last_finish()
    {
        var signals = new List<bool>();
        var previous = BackgroundWork.ActiveChanged;
        BackgroundWork.ActiveChanged = signals.Add;
        try
        {
            var first = BackgroundWork.Begin("test");
            var second = BackgroundWork.Begin("test");
            first.Dispose();
            first.Dispose();
            Assert.Equal(new[] { true }, signals);
            second.Dispose();
            Assert.Equal(new[] { true, false }, signals);
        }
        finally { BackgroundWork.ActiveChanged = previous; }
    }
}
