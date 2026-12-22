using System.Net;
using System.Net.Http.Headers;
using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class SegmentedDownloadTests
{
    private static byte[] Payload(int length)
    {
        var data = new byte[length];
        new Random(42).NextBytes(data);
        return data;
    }

    /// <summary>A small in-memory server that honours byte ranges, with switches for misbehaviour.</summary>
    private sealed class RangeServer(byte[] data) : HttpMessageHandler
    {
        public bool SupportRanges = true;
        public bool WrongContentRange;
        public int FailFirstRangeRequests;
        public int RangeRequests;
        public int FullRequests;
        public int OpenEndedAfterFailure;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            if (range is null || !SupportRanges)
            {
                Interlocked.Increment(ref FullRequests);
                var full = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
                full.Headers.ETag = EntityTagHeaderValue.Parse("\"range-v1\"");
                if (SupportRanges) full.Headers.AcceptRanges.Add("bytes");
                return Task.FromResult(full);
            }
            Interlocked.Increment(ref RangeRequests);
            if (Interlocked.Decrement(ref FailFirstRangeRequests) >= 0)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var from = range.From ?? 0;
            var to = Math.Min(range.To ?? data.Length - 1, data.Length - 1);
            var part = new ByteArrayContent(data, (int)from, (int)(to - from + 1));
            part.Headers.ContentRange = WrongContentRange
                ? new ContentRangeHeaderValue(from + 1, to + 1, data.Length)
                : new ContentRangeHeaderValue(from, to, data.Length);
            var partial = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = part };
            partial.Headers.ETag = EntityTagHeaderValue.Parse("\"range-v1\"");
            return Task.FromResult(partial);
        }
    }

    private static AudioFileDownloader Downloader(RangeServer server)
        => new(new HttpClient(server), segmentedMinimumBytes: 64 * 1024);

    [Fact]
    public async Task LargeFileWithRangeSupport_IsAssembledExactly()
    {
        using var dir = new TemporaryDirectory();
        var data = Payload(900_001);
        var server = new RangeServer(data);
        var destination = Path.Combine(dir.Path, "book.m4b");

        var result = await Downloader(server).DownloadAsync(new Uri("https://provider.example/a"), destination);

        Assert.Equal(data, await File.ReadAllBytesAsync(destination));
        Assert.Equal(data.Length, result.BytesReceived);
        Assert.True(server.RangeRequests >= 3, "expected a probe plus several parallel parts");
        Assert.False(File.Exists(destination + ".part"));
        Assert.False(File.Exists(destination + ".part.progress"));
    }

    [Fact]
    public async Task ServerWithoutRanges_FallsBackToSingleStream()
    {
        using var dir = new TemporaryDirectory();
        var data = Payload(300_000);
        var server = new RangeServer(data) { SupportRanges = false };
        var destination = Path.Combine(dir.Path, "book.m4b");

        await Downloader(server).DownloadAsync(new Uri("https://provider.example/a"), destination);

        Assert.Equal(data, await File.ReadAllBytesAsync(destination));
        Assert.Equal(0, server.RangeRequests);
    }

    [Fact]
    public async Task InvalidContentRange_IsRejectedAndFallsBackToSingleStream()
    {
        using var dir = new TemporaryDirectory();
        var data = Payload(300_000);
        var server = new RangeServer(data) { WrongContentRange = true };
        var destination = Path.Combine(dir.Path, "book.m4b");

        await Downloader(server).DownloadAsync(new Uri("https://provider.example/a"), destination);

        Assert.Equal(data, await File.ReadAllBytesAsync(destination));
    }

    [Fact]
    public async Task FailedPart_IsRetriedAlone_AndFileStaysCorrect()
    {
        using var dir = new TemporaryDirectory();
        var data = Payload(700_000);
        // The probe is request 1; the next two part requests fail once and are retried.
        var server = new RangeServer(data) { FailFirstRangeRequests = 0 };
        var destination = Path.Combine(dir.Path, "book.m4b");
        var failing = new FailAfterProbe(server, failures: 2);

        var downloader = new AudioFileDownloader(new HttpClient(failing), segmentedMinimumBytes: 64 * 1024);
        await downloader.DownloadAsync(new Uri("https://provider.example/a"), destination);

        Assert.Equal(data, await File.ReadAllBytesAsync(destination));
    }

    private sealed class FailAfterProbe(HttpMessageHandler inner, int failures) : DelegatingHandler(inner)
    {
        private int _ranges;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Headers.Range is not null)
            {
                var n = Interlocked.Increment(ref _ranges);
                if (n > 1 && n <= 1 + failures)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            return base.SendAsync(request, token);
        }
    }

    [Theory]
    [InlineData(0, 100, 4)]
    [InlineData(7, 100, 3)]
    [InlineData(0, 1, 2)]
    [InlineData(1234, 9_999_999, 4)]
    public void Split_CoversEveryByteExactlyOnce(long start, long total, int count)
    {
        var ranges = SegmentedHttpDownload.Split(start, total, count);
        Assert.Equal(start, ranges[0].From);
        Assert.Equal(total - 1, ranges[^1].To);
        for (var i = 1; i < ranges.Count; i++) Assert.Equal(ranges[i - 1].To + 1, ranges[i].From);
        Assert.Equal(total - start, ranges.Sum(r => r.To - r.From + 1));
    }

    [Fact]
    public void ConnectionCountStaysSmall()
    {
        Assert.Equal(2, SegmentedHttpDownload.SegmentCount(30L * 1024 * 1024));
        Assert.Equal(3, SegmentedHttpDownload.SegmentCount(100L * 1024 * 1024));
        Assert.Equal(4, SegmentedHttpDownload.SegmentCount(900L * 1024 * 1024));
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "LibationMobileSegmentedTests", Guid.NewGuid().ToString("N"));
        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
