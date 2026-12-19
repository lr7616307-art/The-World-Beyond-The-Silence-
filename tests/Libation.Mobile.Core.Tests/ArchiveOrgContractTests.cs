using Libation.Mobile.Core.ArchiveOrg;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class ArchiveOrgContractTests
{
    [Theory]
    [InlineData("abc123", "archiveorg:abc123")]
    [InlineData(" archiveorg:abc123 ", "archiveorg:abc123")]
    public void ForItem_UsesStableArchiveOrgPrefix(string identifier, string expected)
        => Assert.Equal(expected, ArchiveOrgIds.ForItem(identifier));

    [Fact]
    public void TryGetIdentifier_RejectsOtherProvidersAndEmptyIdentifiers()
    {
        Assert.False(ArchiveOrgIds.TryGetIdentifier("librivox:123", out _));
        Assert.False(ArchiveOrgIds.TryGetIdentifier("archiveorg:", out _));
        Assert.True(ArchiveOrgIds.TryGetIdentifier("archiveorg:abc123", out var identifier));
        Assert.Equal("abc123", identifier);
    }

    [Fact]
    public void AudiobookIdAndSourceMappingPreserveArchiveOrgIdentity()
    {
        var id = AudiobookIds.ForArchiveOrg("sample-audio");

        Assert.Equal("archiveorg:sample-audio", id);
        Assert.True(AudiobookIds.IsArchiveOrg(id));
        Assert.Equal(AudiobookSource.ArchiveOrg, AudiobookIds.SourceOf(id));
        Assert.True(ArchiveOrgIds.TryGetIdentifier(id, out var identifier));
        Assert.Equal("sample-audio", identifier);
    }

    [Fact]
    public void MetadataSupportsMissingFieldsAndMultipleCreators()
    {
        var metadata = new ArchiveOrgItemMetadata(
            "abc123",
            Creators: ["Creator One", "Creator Two"],
            Files:
            [
                new ArchiveOrgFile("01.mp3", Version: "2", SizeBytes: 1024),
                new ArchiveOrgFile("02.mp3", Version: "2", SizeBytes: 2048)
            ]);

        Assert.Null(metadata.Title);
        Assert.Equal(2, metadata.Creators!.Count);
        Assert.Equal("2", metadata.Files![0].Version);
    }

    [Fact]
    public void AudioTracksRetainChapterOrderAndTiming()
    {
        var track = new ArchiveOrgAudioTrack(
            "part-1.mp3",
            Order: 1,
            Chapters:
            [
                new ArchiveOrgChapter("Opening", 0, 1),
                new ArchiveOrgChapter("Chapter 1", 120_000, 2)
            ]);

        Assert.Equal(new[] { 1, 2 }, track.Chapters!.Select(chapter => chapter.Order));
        Assert.Equal(120_000, track.Chapters[1].StartPositionMilliseconds);
    }
}
