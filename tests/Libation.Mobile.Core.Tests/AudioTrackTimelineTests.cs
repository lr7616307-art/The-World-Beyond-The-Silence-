using System.Text.Json;
using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class AudioTrackTimelineTests
{
    private static AudioTrack[] Tracks(params long[] durations)
        => durations.Select((d, i) => new AudioTrack($"/t/{i + 1}.mp3", d, $"Part {i + 1}")).ToArray();

    [Fact]
    public void Total_And_Starts_AreCumulative()
    {
        var t = Tracks(1000, 2000, 3000);
        Assert.Equal(6000, AudioTrackTimeline.TotalDuration(t));
        Assert.Equal([0L, 1000, 3000], AudioTrackTimeline.Starts(t));
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(999, 0, 999)]
    [InlineData(1000, 1, 0)]
    [InlineData(2999, 1, 1999)]
    [InlineData(3000, 2, 0)]
    [InlineData(5999, 2, 2999)]
    [InlineData(9999, 2, 6999)] // past the end stays on the last track
    [InlineData(-5, 0, 0)]
    public void Locate_MapsBookPositionToTrack(long position, int index, long offset)
        => Assert.Equal((index, offset), AudioTrackTimeline.Locate(Tracks(1000, 2000, 3000), position));

    [Fact]
    public void Locate_And_ToBookPosition_RoundTrip_ForThirtyTracks()
    {
        var t = Tracks(Enumerable.Repeat(60_000L, 30).ToArray());
        for (long p = 0; p < AudioTrackTimeline.TotalDuration(t); p += 7_321)
        {
            var (i, o) = AudioTrackTimeline.Locate(t, p);
            Assert.Equal(p, AudioTrackTimeline.ToBookPosition(t, i, o));
        }
    }

    [Fact]
    public void Locate_DoesNotSkipUnknownLengthTrackInTheMiddle()
    {
        // Unknown length can't be skipped over reliably; position resolves before it.
        var (i, _) = AudioTrackTimeline.Locate(Tracks(1000, 0, 1000), 1500);
        Assert.Equal(2, i);
    }

    [Fact]
    public void Locate_EmptyList_IsZero()
        => Assert.Equal((0, 0L), AudioTrackTimeline.Locate([], 500));

    [Fact]
    public void ChaptersFromTracks_OnePerTrackAtStart()
    {
        var chapters = AudioTrackTimeline.ChaptersFromTracks(Tracks(1000, 2000));
        Assert.Equal(["Part 1", "Part 2"], chapters.Select(c => c.Title));
        Assert.Equal([0L, 1000], chapters.Select(c => c.StartPositionMilliseconds));
    }

    [Fact]
    public void ChaptersFromTracks_UsesFallbackName()
    {
        var chapters = AudioTrackTimeline.ChaptersFromTracks([new AudioTrack("/a.mp3", 10), new AudioTrack("/b.mp3", 10)]);
        Assert.Equal("Part 2", chapters[1].Title);
    }

    [Fact]
    public void NaturalOrder_PutsTwoBeforeTen()
    {
        var names = new[] { "Track 10.mp3", "track 2.mp3", "Track 1.mp3", "Track 03.mp3" };
        Assert.Equal(["Track 1.mp3", "track 2.mp3", "Track 03.mp3", "Track 10.mp3"],
            AudioTrackTimeline.NaturalOrder(names, x => x));
    }

    [Fact]
    public void LegacyBookJson_HasNoTracks_AndTracksRoundTrip()
    {
        var legacy = JsonSerializer.Deserialize<Audiobook>(
            """{"Id":"abc","Title":"t","Author":"a","Narrator":"","Length":"","Status":"s","AudioFilePath":"/x.m4b"}""")!;
        Assert.Empty(legacy.Tracks);
        Assert.False(legacy.IsMultiTrack);

        var book = legacy with { Tracks = Tracks(1000, 2000), AudioFilePath = "/t/1.mp3" };
        var back = JsonSerializer.Deserialize<Audiobook>(JsonSerializer.Serialize(book))!;
        Assert.True(back.IsMultiTrack);
        Assert.Equal(2, back.Tracks.Count);
        Assert.Equal(2000, back.Tracks[1].DurationMilliseconds);
    }

    [Fact]
    public void DefaultPlayTracks_PlaysFirstFile()
    {
        var player = new RecordingPlayer();
        ((ILocalAudioPlayer)player).PlayTracks(Tracks(1, 2), 55, "T");
        Assert.Equal(("/t/1.mp3", 55L, "T"), player.Last);
    }

    private sealed class RecordingPlayer : ILocalAudioPlayer
    {
        public (string, long, string?) Last;
        public bool IsPlaying => false;
        public string? CurrentFilePath => null;
        public long PositionMilliseconds => 0;
        public long DurationMilliseconds => 0;
        public float PlaybackSpeed => 1;
        public void Play(string filePath, long startPositionMilliseconds = 0, string? title = null) => Last = (filePath, startPositionMilliseconds, title);
        public void Pause() { }
        public void Resume() { }
        public void Seek(long positionMilliseconds) { }
        public void SetPlaybackSpeed(float speed) { }
        public void Dispose() { }
    }
}
