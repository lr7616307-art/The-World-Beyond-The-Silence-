using Libation.Mobile.Core.ArchiveOrg;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class ArchiveOrgFileResolverTests
{
    [Fact]
    public void ResolveAudioTracks_GroupsAlternativeFormatsAndBitratesIntoSameChapterOrder()
    {
        var metadata = new ArchiveOrgItemMetadata(
            "thescarecrowofoz",
            Files:
            [
                new ArchiveOrgFile("thescarcrowofoz 08 baum.mp3", Format: "MP3", SizeBytes: 100),
                new ArchiveOrgFile("thescarcrowofoz 08 baum.ogg", Format: "Ogg Vorbis", SizeBytes: 90),
                new ArchiveOrgFile("thescarcrowofoz 08 baum 64kb.mp3", Format: "MP3", SizeBytes: 80),
                new ArchiveOrgFile("thescarcrowofoz 08 baum 128kb.mp3", Format: "MP3", SizeBytes: 110),
                new ArchiveOrgFile("thescarcrowofoz 09 baum.mp3", Format: "MP3", SizeBytes: 100),
                new ArchiveOrgFile("thescarcrowofoz 09 baum 64kb.mp3", Format: "MP3", SizeBytes: 80),
                new ArchiveOrgFile("thescarcrowofoz 10 baum.mp3", Format: "MP3", SizeBytes: 100)
            ]);

        var tracks = new ArchiveOrgFileResolver().ResolveAudioTracks(metadata);
        var chapter08 = tracks.Where(track => track.FileName.Contains(" 08 ", StringComparison.Ordinal)).ToArray();
        var chapter09 = tracks.Where(track => track.FileName.Contains(" 09 ", StringComparison.Ordinal)).ToArray();
        var chapter10 = tracks.Where(track => track.FileName.Contains(" 10 ", StringComparison.Ordinal)).ToArray();

        Assert.Equal(4, chapter08.Length);
        Assert.Single(chapter08.Select(track => track.Order).Distinct());
        Assert.Equal(2, chapter09.Length);
        Assert.Single(chapter09.Select(track => track.Order).Distinct());
        Assert.Single(chapter10);
        Assert.NotEqual(chapter08[0].Order, chapter09[0].Order);
        Assert.NotEqual(chapter09[0].Order, chapter10[0].Order);
        Assert.Contains(chapter08, track => track.Version == "64 kbps");
        Assert.Contains(chapter08, track => track.Version == "128 kbps");
    }
}
