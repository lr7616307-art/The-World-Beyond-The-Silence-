using System.Text.Json;
using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class AudiobookSourceTests
{
    [Theory]
    [InlineData("provider:B01ABC", AudiobookSource.Audible)]
    [InlineData("telegram:123:456", AudiobookSource.Telegram)]
    [InlineData("torrent:abcdef", AudiobookSource.Torrent)]
    [InlineData("a40c2396deadbeef", AudiobookSource.Local)]
    [InlineData("manual:1", AudiobookSource.Local)]
    public void SourceOf_DerivesFromId(string id, AudiobookSource expected)
    {
        Assert.Equal(expected, AudiobookIds.SourceOf(id));
        Assert.Equal(expected, new Audiobook(id, "t", "a", "", "", "").Source);
    }

    [Fact]
    public void OnlyAudibleIsProviderCatalogueEntry()
    {
        Assert.True(new Audiobook("provider:x", "t", "a", "", "", "").IsProviderCatalogueEntry);
        Assert.False(new Audiobook("telegram:1:2", "t", "a", "", "", "").IsProviderCatalogueEntry);
    }

    [Fact]
    public void Builders_ProduceExpectedIds()
    {
        Assert.Equal("provider:X", AudiobookIds.ForAudible("X"));
        Assert.Equal("telegram:1:2", AudiobookIds.ForTelegram(1, 2));
        Assert.Equal("torrent:abc", AudiobookIds.ForTorrent(" ABC "));
    }

    [Fact]
    public void Source_IsNotSerialised()
    {
        var json = JsonSerializer.Serialize(new Audiobook("telegram:1:2", "t", "a", "", "", ""));
        Assert.DoesNotContain("\"Source\"", json);
    }

    [Fact]
    public async Task Sync_PreservesTelegramAndTorrentEntries()
    {
        using var directory = new TemporaryDirectory();
        var repository = new JsonLibraryRepository(Path.Combine(directory.Path, "library.json"));
        await repository.ReplaceAllAsync([
            new Audiobook("telegram:1:2", "Tg", "A", "", "", "Telegram"),
            new Audiobook("torrent:abc", "Tor", "A", "", "", "Torrent")
        ]);
        await new LibrarySyncService(new EmptyProvider(), repository).SyncAsync();
        var saved = await repository.GetBooksAsync();
        Assert.Contains(saved, x => x.Id == "telegram:1:2");
        Assert.Contains(saved, x => x.Id == "torrent:abc");
    }

    private sealed class EmptyProvider : ILibraryCatalogProvider
    {
        public Task<IReadOnlyList<RemoteAudiobook>> GetLibraryAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RemoteAudiobook>>([]);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "LibationMobileSourceTests", Guid.NewGuid().ToString("N"));
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
