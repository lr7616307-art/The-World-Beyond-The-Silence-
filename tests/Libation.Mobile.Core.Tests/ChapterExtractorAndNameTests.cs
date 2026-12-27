using System.Text;
using Libation.Mobile.Core;
using Libation.Mobile.Core.Chapters;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class ChapterExtractorAndNameTests
{
    private static byte[] SyncSafe(int n) => [(byte)((n >> 21) & 0x7F), (byte)((n >> 14) & 0x7F), (byte)((n >> 7) & 0x7F), (byte)(n & 0x7F)];
    private static byte[] Be32(long n) => [(byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n];

    private static byte[] Frame(string id, byte[] body)
    {
        var list = new List<byte>(Encoding.ASCII.GetBytes(id));
        list.AddRange(SyncSafe(body.Length));
        list.AddRange(new byte[] { 0, 0 });
        list.AddRange(body);
        return list.ToArray();
    }

    private static byte[] Chap(string element, int startMs, int endMs, string? title)
    {
        var body = new List<byte>(Encoding.ASCII.GetBytes(element)) { 0 };
        body.AddRange(Be32(startMs)); body.AddRange(Be32(endMs));
        body.AddRange(Be32(0xFFFFFFFF)); body.AddRange(Be32(0xFFFFFFFF));
        if (title is not null)
        {
            var text = new List<byte> { 3 };
            text.AddRange(Encoding.UTF8.GetBytes(title));
            body.AddRange(Frame("TIT2", text.ToArray()));
        }
        return Frame("CHAP", body.ToArray());
    }

    [Fact]
    public void Id3Chap_ReadsTitlesAndStartTimes_EvenWhenOutOfOrderOrUnnamed()
    {
        var frames = new List<byte>();
        frames.AddRange(Chap("c2", 60000, 120000, "Second"));
        frames.AddRange(Chap("c1", 0, 60000, "First"));
        frames.AddRange(Chap("c3", 120000, 180000, null));
        var tag = new List<byte>(Encoding.ASCII.GetBytes("ID3"));
        tag.AddRange(new byte[] { 4, 0, 0 });
        tag.AddRange(SyncSafe(frames.Count));
        tag.AddRange(frames);
        tag.AddRange(new byte[2000]); // "audio"

        var result = ChapterExtractor.Extract(new MemoryStream(tag.ToArray()), "book.mp3");

        Assert.Equal(3, result.Count);
        Assert.Equal("First", result[0].Title);
        Assert.Equal(60000, result[1].StartMs);
        Assert.Equal("Chapter 3", result[2].Title);
    }

    [Fact]
    public void Mp4Chpl_ReadsChapterTitlesAndStartTimes()
    {
        var chpl = new List<byte> { 1, 0, 0, 0, 0, 0, 0, 0, 2 };
        void Entry(long ms, string t)
        {
            var ticks = ms * 10_000;
            chpl.AddRange(Be32(ticks >> 32)); chpl.AddRange(Be32(ticks & 0xFFFFFFFF));
            var b = Encoding.UTF8.GetBytes(t); chpl.Add((byte)b.Length); chpl.AddRange(b);
        }
        Entry(0, "Intro"); Entry(90000, "Part One");
        byte[] Box(string type, byte[] payload) => Be32(payload.Length + 8).Concat(Encoding.ASCII.GetBytes(type)).Concat(payload).ToArray();
        var file = Box("ftyp", Encoding.ASCII.GetBytes("M4B \0\0\0\0"))
            .Concat(Box("mdat", new byte[500]))
            .Concat(Box("moov", Box("udta", Box("chpl", chpl.ToArray()))))
            .ToArray();

        var result = ChapterExtractor.Extract(new MemoryStream(file), "book.m4b");

        Assert.Equal(2, result.Count);
        Assert.Equal("Part One", result[1].Title);
        Assert.Equal(90000, result[1].StartMs);
    }

    [Fact]
    public void VorbisTags_ReadChapterNumbersAndNames()
    {
        var fields = new Dictionary<string, string>
        {
            ["CHAPTER001"] = "00:00:00.000", ["CHAPTER001NAME"] = "Start",
            ["CHAPTER002"] = "00:10:05.500", ["CHAPTER002NAME"] = "Next"
        };
        var result = ChapterExtractor.FromTagFields(fields);
        Assert.Equal(2, result.Count);
        Assert.Equal(605500, result[1].StartMs);
    }

    [Fact]
    public void NoChapters_ReturnsEmpty_NotFabricated()
        => Assert.Empty(ChapterExtractor.Extract(new MemoryStream(new byte[4096]), "x.mp3"));

    [Theory]
    [InlineData("Track 01", "Unknown", "Brian P. Moran - The 12 Week Year.mp3", "The 12 Week Year", "Brian P. Moran")]
    [InlineData(null, null, "Dune - Frank Herbert.m4b", "Dune", "Frank Herbert")]
    [InlineData("a9f3c2d81b7e4455aa01", null, "The Alchemist (Unabridged).mp3", "The Alchemist", "")]
    [InlineData("Deep Work", "Cal Newport", "01 random_upload.mp3", "Deep Work", "Cal Newport")]
    [InlineData("Chapter 1", "Atomic Habits", "file.mp3", "Atomic Habits", "")]
    public void Resolver_PicksSensibleTitleAndAuthor(string? tagTitle, string? tagArtist, string file, string title, string author)
    {
        var name = BookNameResolver.Resolve(tagTitle, null, tagArtist, null, null, file);
        Assert.Equal(title, name.Title);
        Assert.Equal(author, name.Author);
    }
}
