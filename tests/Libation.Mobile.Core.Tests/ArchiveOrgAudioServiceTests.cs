using System.Net;
using Libation.Mobile.Core;
using Libation.Mobile.Core.ArchiveOrg;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class ArchiveOrgAudioServiceTests
{
    [Fact]
    public async Task Transport_DownloadsAuthorizedTrackAndPreservesArchiveOrgIdentity()
    {
        var root = Temp();
        try
        {
            var payload = System.Text.Encoding.UTF8.GetBytes("fixture-audio");
            var checksum = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(payload)).ToLowerInvariant();
            var catalogue = new Catalogue(new ArchiveOrgItemMetadata(
                "fixture-book",
                Files: [new ArchiveOrgFile("01 - Opening.mp3", SizeBytes: payload.Length, Md5: checksum)],
                AccessStatus: ArchiveOrgAccessStatus.Public));
            var downloader = new AudioFileDownloader(new HttpClient(new FixtureHandler(payload)));
            var transport = new ArchiveOrgDownloadTransport(
                catalogue, new Access(), new Resolver(new ArchiveOrgAudioTrack("01 - Opening.mp3", Order: 0, SizeBytes: payload.Length)),
                downloader, root);
            var now = DateTimeOffset.UtcNow;
            var item = new DownloadQueueItem("archiveorg:fixture-book", DownloadStatus.Queued, now, now);
            var progress = new List<DownloadQueueProgress>();

            var result = await transport.FetchAsync(item, new InlineProgress(progress.Add));

            Assert.True(File.Exists(result));
            Assert.Equal(payload, await File.ReadAllBytesAsync(result));
            Assert.All(progress, update => Assert.Equal(item.AudiobookId, update.AudiobookId));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task Transport_RejectsUnknownAccessBeforeNetworkTransfer()
    {
        var root = Temp();
        try
        {
            var catalogue = new Catalogue(new ArchiveOrgItemMetadata(
                "fixture-book", Files: [new ArchiveOrgFile("track.mp3")], AccessStatus: ArchiveOrgAccessStatus.Unknown));
            var handler = new FixtureHandler([]);
            var transport = new ArchiveOrgDownloadTransport(catalogue, new Access(), new Resolver(
                new ArchiveOrgAudioTrack("track.mp3")), new AudioFileDownloader(new HttpClient(handler)), root);
            var now = DateTimeOffset.UtcNow;
            var item = new DownloadQueueItem("archiveorg:fixture-book", DownloadStatus.Queued, now, now);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => transport.FetchAsync(item, new InlineProgress(_ => { })));
            Assert.Equal(0, handler.RequestCount);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task Transport_RejectsStreamOnlyItemsBeforeDownload()
    {
        var root = Temp();
        try
        {
            var catalogue = new Catalogue(new ArchiveOrgItemMetadata(
                "stream-only", Collections: ["stream_only"], Files: [new ArchiveOrgFile("track.mp3")]));
            var handler = new FixtureHandler([]);
            var transport = new ArchiveOrgDownloadTransport(
                catalogue, new ArchiveOrgAccessService(), new ArchiveOrgFileResolver(),
                new AudioFileDownloader(new HttpClient(handler)), root);
            var now = DateTimeOffset.UtcNow;
            var item = new DownloadQueueItem("archiveorg:stream-only", DownloadStatus.Queued, now, now);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                transport.FetchAsync(item, new InlineProgress(_ => { })));
            Assert.Equal(0, handler.RequestCount);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task Streaming_UsesServeEndpointForStreamOnlyItems()
    {
        var metadata = new ArchiveOrgItemMetadata(
            "stream-only", Collections: ["stream_only"], Files: [new ArchiveOrgFile("track.mp3")]);
        var streaming = new ArchiveOrgStreamingService(new Catalogue(metadata), new ArchiveOrgAccessService());

        var uri = await streaming.ResolveStreamUriAsync(metadata, new ArchiveOrgAudioTrack("track.mp3"));

        Assert.Equal("https", uri.Scheme);
        Assert.Equal("https://archive.org/serve/stream-only/track.mp3", uri.AbsoluteUri);
    }

    [Fact]
    public async Task Streaming_ResolvesCanonicalHttpsUrlOnlyAfterAccessApproval()
    {
        var metadata = new ArchiveOrgItemMetadata("fixture-book", Files: [new ArchiveOrgFile("folder/track.mp3")],
            AccessStatus: ArchiveOrgAccessStatus.Public);
        var streaming = new ArchiveOrgStreamingService(new Catalogue(metadata), new Access());

        var uri = await streaming.ResolveStreamUriAsync(metadata, new ArchiveOrgAudioTrack("folder/track.mp3"));

        Assert.Equal("https", uri.Scheme);
        Assert.Equal("https://archive.org/download/fixture-book/folder/track.mp3", uri.AbsoluteUri);
    }

    private static string Temp()
    {
        var path = Path.Combine(Path.GetTempPath(), "vorath-archive-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try { Directory.Delete(path, true); } catch (IOException) { }
    }

    private sealed class Catalogue(ArchiveOrgItemMetadata metadata) : IArchiveOrgCatalogueService
    {
        public Task<ArchiveOrgSearchPage> SearchAsync(ArchiveOrgSearchQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<ArchiveOrgItemMetadata> GetMetadataAsync(string identifier, CancellationToken cancellationToken = default)
            => Task.FromResult(metadata);
    }

    private sealed class Access : IArchiveOrgAccessService
    {
        public Task<ArchiveOrgAccessDecision> EvaluateItemAccessAsync(ArchiveOrgItemMetadata metadata, CancellationToken cancellationToken = default)
            => Task.FromResult(new ArchiveOrgAccessDecision(metadata.AccessStatus, metadata.AccessStatus == ArchiveOrgAccessStatus.Public));
        public Task<ArchiveOrgAccessDecision> EvaluateFileAccessAsync(ArchiveOrgItemMetadata metadata, ArchiveOrgFile file, CancellationToken cancellationToken = default)
            => Task.FromResult(new ArchiveOrgAccessDecision(metadata.AccessStatus, metadata.AccessStatus == ArchiveOrgAccessStatus.Public));
    }

    private sealed class Resolver(ArchiveOrgAudioTrack track) : IArchiveOrgFileResolver
    {
        public IReadOnlyList<ArchiveOrgAudioTrack> ResolveAudioTracks(ArchiveOrgItemMetadata metadata) => [track];
    }

    private sealed class FixtureHandler(byte[] payload) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            Assert.Equal("https", request.RequestUri!.Scheme);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            });
        }
    }

    private sealed class InlineProgress(Action<DownloadQueueProgress> report) : IProgress<DownloadQueueProgress>
    {
        public void Report(DownloadQueueProgress value) => report(value);
    }
}
