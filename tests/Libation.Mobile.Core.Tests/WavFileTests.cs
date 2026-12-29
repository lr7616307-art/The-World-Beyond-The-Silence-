using System.Buffers.Binary;
using ATL;
using Libation.Mobile.Core.Conversion;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class WavFileTests
{
    [Fact]
    public void Finish_FillsInSizesAndTheResultPassesTheConversionCheck()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            using (var wav = new WavFile(path, 8000, 1))
            {
                var second = new short[8000];
                for (var i = 0; i < 5; i++) wav.Write(second, second.Length);
                wav.Finish();
            }
            var bytes = File.ReadAllBytes(path);
            Assert.Equal(44 + 80000, bytes.Length);
            Assert.Equal((uint)(bytes.Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));
            Assert.Equal(80000u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40)));
            var check = ConversionTagWriter.Verify(path, 5000, 0);
            Assert.True(check.Ok, check.Detail);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TagWriter_KeepsTitleAndChaptersInFlac()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".flac");
        try
        {
            // The smallest FLAC file: the marker and a STREAMINFO block (10 s of 8 kHz mono 16-bit), no audio frames.
            var file = new byte[4 + 4 + 34];
            "fLaC"u8.CopyTo(file);
            file[4] = 0x80; file[7] = 34;
            BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(8), 4096);
            BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(10), 4096);
            BinaryPrimitives.WriteUInt64BigEndian(file.AsSpan(18), (8000UL << 44) | (15UL << 36) | 80000UL);
            File.WriteAllBytes(path, file);

            var chapters = new[] { new AudiobookChapter("One", 0), new AudiobookChapter("Two", 5000) };
            ConversionTagWriter.Write(path, new ConvertTags("Book", "Author", "Narrator", "", "", "", "", "", chapters, null, 10000), includeChapters: true);

            var track = new Track(path);
            Assert.Equal("Book", track.Title);
            Assert.Equal(2, track.Chapters.Count);
        }
        finally { File.Delete(path); }
    }
}
