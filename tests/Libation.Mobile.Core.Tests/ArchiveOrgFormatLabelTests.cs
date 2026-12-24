using Libation.Mobile.Core.ArchiveOrg;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class ArchiveOrgFormatLabelTests
{
    [Fact]
    public void OnlyRealAudioFormatsAreListed()
    {
        var formats = "128Kbps MP3, 64Kbps MP3, Abbyy GZ, Archive BitTorrent, Audiobook, DjVuTXT, JPEG, Ogg Vorbis, VBR MP3, Text PDF, hOCR";
        Assert.Equal(new[] { "MP3", "Ogg" }, ArchiveOrgSearchItem.AudioFormats(formats));
    }

    [Fact]
    public void EmptyFormatListGivesNothing() => Assert.Empty(ArchiveOrgSearchItem.AudioFormats(null));
}
