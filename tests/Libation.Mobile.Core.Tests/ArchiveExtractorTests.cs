using System.IO.Compression;
using Libation.Mobile.Archives;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class ArchiveExtractorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ArchiveTests", Guid.NewGuid().ToString("N"));
    public ArchiveExtractorTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (Exception) { } }

    private string MakeZip(string name, params (string Entry, byte[] Data)[] entries)
    {
        var path = Path.Combine(_root, name);
        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (entry, data) in entries)
        {
            using var s = zip.CreateEntry(entry).Open();
            s.Write(data);
        }
        return path;
    }

    private static byte[] Bytes(int n) => Enumerable.Range(0, n).Select(i => (byte)(i % 251)).ToArray();
    private string Dest(string name = "out") => Path.Combine(_root, name);

    [Fact]
    public async Task Extracts_AudioAndCover_IgnoresJunkAndSamples()
    {
        var zip = MakeZip("book.zip",
            ("Book/01.mp3", Bytes(100)), ("Book/02.mp3", Bytes(200)), ("Book/cover.jpg", Bytes(50)),
            ("Book/info.nfo", Bytes(10)), ("Book/readme.txt", Bytes(10)), ("Book/Sample/sample.mp3", Bytes(10)),
            ("__MACOSX/Book/._01.mp3", Bytes(10)));
        var result = await ArchiveExtractor.ExtractAsync(zip, Dest());
        // Everything but operating-system junk is kept: tracks, cover, info files and the sample.
        Assert.Equal(6, result.Files.Count);
        Assert.All(result.Files, f => Assert.True(File.Exists(f)));
        Assert.Equal(1, result.IgnoredEntries);
        Assert.True(File.Exists(zip)); // archive is kept
    }

    [Fact]
    public async Task UnsafePath_IsRejected_AndNothingEscapes()
    {
        var zip = MakeZip("evil.zip", ("ok.mp3", Bytes(10)), ("../escape.mp3", Bytes(10)));
        await Assert.ThrowsAsync<ArchiveUnsafeEntryException>(() => ArchiveExtractor.ExtractAsync(zip, Dest()));
        Assert.False(File.Exists(Path.Combine(_root, "escape.mp3")));
        Assert.False(File.Exists(Path.Combine(Dest(), "ok.mp3"))); // partial output cleaned up
    }

    [Fact]
    public async Task NestedArchive_IsUnpacked_UpToDepthTwo()
    {
        var inner = MakeZip("inner.zip", ("part.mp3", Bytes(20)));
        var outer = MakeZip("outer.zip", ("inner.zip", File.ReadAllBytes(inner)));
        var result = await ArchiveExtractor.ExtractAsync(outer, Dest());
        Assert.Single(result.Files);
        Assert.EndsWith("part.mp3", result.Files[0]);
        Assert.False(File.Exists(Path.Combine(Dest(), "inner.zip"))); // temporary inner removed
    }

    [Fact]
    public async Task NestedBeyondDepth_IsIgnored()
    {
        var level3 = MakeZip("l3.zip", ("deep.mp3", Bytes(20)));
        var level2 = MakeZip("l2.zip", ("l3.zip", File.ReadAllBytes(level3)));
        var level1 = MakeZip("l1.zip", ("l2.zip", File.ReadAllBytes(level2)));
        var outer = MakeZip("l0.zip", ("l1.zip", File.ReadAllBytes(level1)));
        var result = await ArchiveExtractor.ExtractAsync(outer, Dest());
        Assert.Empty(result.Files); // l0 -> l1 (1) -> l2 (2) -> l3 would be depth 3
    }

    [Fact]
    public async Task DamagedArchive_ThrowsCorrupt()
    {
        var zip = MakeZip("ok.zip", ("a.mp3", Bytes(5000)));
        var bytes = File.ReadAllBytes(zip);
        var broken = Path.Combine(_root, "broken.zip");
        File.WriteAllBytes(broken, bytes.Take(bytes.Length / 2).ToArray());
        await Assert.ThrowsAnyAsync<ArchiveException>(() => ArchiveExtractor.ExtractAsync(broken, Dest()));

        var garbage = Path.Combine(_root, "garbage.zip");
        File.WriteAllBytes(garbage, Bytes(300));
        await Assert.ThrowsAsync<ArchiveCorruptException>(() => ArchiveExtractor.ExtractAsync(garbage, Dest("g")));
    }

    [Fact]
    public async Task EncryptedFlag_ThrowsPasswordRequired()
    {
        var zip = MakeZip("enc.zip", ("a.mp3", Bytes(100)));
        var bytes = File.ReadAllBytes(zip);
        // Set the "encrypted" general-purpose bit in the local (PK 03 04) and central (PK 01 02) headers.
        for (var i = 0; i < bytes.Length - 10; i++)
        {
            if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 0x03 && bytes[i + 3] == 0x04) bytes[i + 6] |= 1;
            if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 0x01 && bytes[i + 3] == 0x02) bytes[i + 8] |= 1;
        }
        var path = Path.Combine(_root, "enc2.zip");
        File.WriteAllBytes(path, bytes);
        await Assert.ThrowsAsync<ArchivePasswordRequiredException>(() => ArchiveExtractor.ExtractAsync(path, Dest()));
    }

    [Fact]
    public async Task NotEnoughSpace_IsReportedBeforeWriting()
    {
        var zip = MakeZip("big.zip", ("a.mp3", Bytes(10_000)));
        var options = new ArchiveExtractionOptions { FreeSpace = _ => 1_000, ReserveFreeBytes = 0 };
        await Assert.ThrowsAsync<ArchiveTooLargeException>(() => ArchiveExtractor.ExtractAsync(zip, Dest(), options));
    }

    [Fact]
    public async Task TotalSizeCap_StopsDecompressionBombs()
    {
        var zip = MakeZip("bomb.zip", ("a.mp3", new byte[50_000]));
        var options = new ArchiveExtractionOptions { MaxTotalBytes = 10_000, FreeSpace = _ => null };
        await Assert.ThrowsAsync<ArchiveTooLargeException>(() => ArchiveExtractor.ExtractAsync(zip, Dest(), options));
    }

    [Fact]
    public async Task DuplicateNames_DoNotOverwrite()
    {
        var zip = MakeZip("dup.zip", ("a/01.mp3", Bytes(10)), ("b/01.mp3", Bytes(11)));
        var result = await ArchiveExtractor.ExtractAsync(zip, Dest());
        Assert.Equal(2, result.Files.Distinct().Count());
    }

    [Theory]
    [InlineData("../x.mp3", false)]
    [InlineData("a/../../x.mp3", false)]
    [InlineData("/etc/x.mp3", false)]
    [InlineData("C:\\x.mp3", false)]
    [InlineData("..\\x.mp3", false)]
    [InlineData("./a/x.mp3", true)]
    [InlineData("a\\b\\x.mp3", true)]
    public void ResolveSafePath_GuardsAgainstZipSlip(string entry, bool safe)
        => Assert.Equal(safe, ArchiveRules.ResolveSafePath(Path.Combine(Path.GetTempPath(), "root"), entry) is not null);

    [Theory]
    [InlineData("Sample/part.mp3", true)]
    [InlineData("book-sample.mp3", true)]
    [InlineData("sample.mp3", true)]
    [InlineData("book.nfo", true)]
    [InlineData("Chapter 01.mp3", false)]
    [InlineData("Samuel Part 1.mp3", false)]
    public void IsIgnored_Rules(string name, bool ignored) => Assert.Equal(ignored, ArchiveRules.IsIgnored(name));

    [Fact]
    public void Cleanup_DeletesOnlyWhenEnabledAndImportSucceeded()
    {
        var f = Path.Combine(_root, "x.zip");
        File.WriteAllText(f, "x");
        Assert.False(ArchiveCleanup.TryDeleteAfterImport(f, deleteSetting: true, importSucceeded: false));
        Assert.False(ArchiveCleanup.TryDeleteAfterImport(f, deleteSetting: false, importSucceeded: true));
        Assert.True(File.Exists(f));
        Assert.True(ArchiveCleanup.TryDeleteAfterImport(f, true, true));
        Assert.False(File.Exists(f));
    }
}
