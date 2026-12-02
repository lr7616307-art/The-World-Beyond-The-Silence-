using System.Text.Json.Nodes;
using Libation.Mobile.Core;
using Libation.Mobile.Rust;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class DirectFetchTests
{
    [Fact]
    public async Task Worker_UsesDirectFetcher_PublishesAndCleansUp()
    {
        using var directory = new TemporaryDirectory();
        var queue = new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json"));
        await queue.EnqueueAsync("provider:B000000001");
        var file = Path.Combine(directory.Path, "B000000001.m4b");
        await File.WriteAllBytesAsync(file, [1, 2, 3]);
        var handler = new Handler();
        var fetcher = new Fetcher(file);
        var worker = new DownloadQueueWorker(
            queue, new AudioFileDownloader(new HttpClient()),
            new NeverSource(), handler, fetcher, () => AudibleDownloadQuality.Normal);

        Assert.True(await worker.ProcessNextAsync());

        Assert.Equal(DownloadStatus.Completed, Assert.Single(await queue.GetItemsAsync()).Status);
        Assert.Equal([1, 2, 3], handler.Bytes);
        Assert.Equal(AudibleDownloadQuality.Normal, fetcher.Quality);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Worker_ShowsSafeFailureMessageFromDirectFetcher()
    {
        using var directory = new TemporaryDirectory();
        var queue = new JsonDownloadQueue(Path.Combine(directory.Path, "queue.json"));
        await queue.EnqueueAsync("provider:B000000002");
        var worker = new DownloadQueueWorker(
            queue, new AudioFileDownloader(new HttpClient()),
            new NeverSource(), null, new Fetcher(null));

        await worker.ProcessNextAsync();

        var item = Assert.Single(await queue.GetItemsAsync());
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal("Audible refused to license this title for download.", item.ErrorMessage);
    }

    [Fact]
    public void SavedIdentity_MapsToRustAccount()
    {
        var locale = JsonNode.Parse("""{"country_code":"de","domain":"audible.de","name":"Germany","with_username":true}""")!;
        var saved = new SavedIdentityFields("germany", "tok", new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero),
            "ref", "key", "adp", [new("session-id", "abc")], "serial", "A10KISP2GWF0E4", "dev", "AMZN1", "store");

        var account = SavedIdentityRustAccount.Build(saved, locale);

        Assert.Equal("AMZN1:de", account["account_id"]!.GetValue<string>());
        var identity = account["identity"]!;
        Assert.Equal("tok", identity["access_token"]!["token"]!.GetValue<string>());
        Assert.Equal("2026-12-01T10:00:00.000Z", identity["access_token"]!["expires_at"]!.GetValue<string>());
        Assert.Equal("abc", identity["cookies"]!["session-id"]!.GetValue<string>());
        Assert.Equal("EU", identity["customer_info"]!["home_region"]!.GetValue<string>());
        Assert.Equal("AMZN1", identity["customer_info"]!["user_id"]!.GetValue<string>());
        Assert.Equal("de", identity["locale"]!["country_code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("us", "us")]
    [InlineData("uk", "uk")]
    [InlineData("germany", "de")]
    [InlineData("Japan", "jp")]
    public void LocaleNames_MapToCountryCodes(string name, string code)
        => Assert.Equal(code, SavedIdentityRustAccount.ToCountryCode(name));

    [Theory]
    [InlineData("https://m.media-amazon.com/images/I/51abc._SL250_.jpg", "https://m.media-amazon.com/images/I/51abc._SL500_.jpg")]
    [InlineData("https://example.com/cover.jpg", "https://example.com/cover.jpg")]
    [InlineData("", "")]
    public void CoverUrls_AskForFiveHundredPixels(string input, string expected)
        => Assert.Equal(expected, CoverUrls.Upgrade(input));

    [Fact]
    public void UnknownLocale_IsRejected()
        => Assert.Throws<InvalidOperationException>(() => SavedIdentityRustAccount.ToCountryCode("mars"));

    private sealed class Handler : IAudioDownloadCompletionHandler
    {
        public byte[] Bytes { get; private set; } = [];
        public async Task PublishAsync(DownloadQueueItem item, string path, CancellationToken ct = default)
            => Bytes = await File.ReadAllBytesAsync(path, ct);
    }

    private sealed class Fetcher(string? path) : IDirectAudiobookFetcher
    {
        public AudibleDownloadQuality? Quality { get; private set; }
        public Func<DownloadQueueItem, CancellationToken, Task<DirectBookInfo?>>? BookInfoLookup { get; set; }
        public bool CanHandle(DownloadQueueItem item) => item.AudiobookId.StartsWith("provider:");
        public Task<string> FetchAsync(DownloadQueueItem item, AudibleDownloadQuality quality,
            IProgress<DownloadQueueProgress>? progress, CancellationToken ct = default)
        {
            Quality = quality;
            progress?.Report(new DownloadQueueProgress(item.AudiobookId, 50, 100, 50));
            if (path is null)
                throw new DownloadFailureException("Audible refused to license this title for download.");
            return Task.FromResult(path);
        }
    }

    private sealed class NeverSource : IAuthorizedAudioDownloadSource
    {
        public Task<AuthorizedAudioDownload> ResolveAsync(string audiobookId, CancellationToken ct = default)
            => throw new InvalidOperationException("The generic source must not be used.");
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "direct-fetch-" + Guid.NewGuid().ToString("N"));

        public TemporaryDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }
}
