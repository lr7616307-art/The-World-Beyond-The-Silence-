using Libation.Mobile.Core;
using Libation.Mobile.UI.ViewModels;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class FreeLibraryTests
{
    [Fact]
    public async Task FreeLibrary_CombinesTelegramTorrentAndLibriVox_AndExcludesAudible()
    {
        var dir = Path.Combine(Path.GetTempPath(), "FreeLibrary", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var repository = new JsonLibraryRepository(Path.Combine(dir, "library.json"));
            await repository.ReplaceAllAsync([
                new Audiobook("telegram:1:2", "Dune", "Frank Herbert", "", "", "Telegram"),
                new Audiobook("torrent:abc", "Emma", "Jane Austen", "", "", "Torrent"),
                new Audiobook("librivox:12345", "Pride and Prejudice", "Jane Austen", "", "12 hr", "LibriVox"),
                new Audiobook("provider:B1", "Foundation", "Isaac Asimov", "", "", "Audible")
            ]);
            var vm = new MainViewModel(repository, new JsonDownloadQueue(Path.Combine(dir, "queue.json")));
            await vm.InitializeAsync();

            Assert.Equal(3, vm.FreeLibraryBooks.Count);
            Assert.Contains(vm.FreeLibraryBooks, book => book.Source == AudiobookSource.Telegram);
            Assert.Contains(vm.FreeLibraryBooks, book => book.Source == AudiobookSource.Torrent);
            Assert.Contains(vm.FreeLibraryBooks, book => book.Source == AudiobookSource.LibriVox);
            Assert.DoesNotContain(vm.FreeLibraryBooks, book => book.Source == AudiobookSource.Audible);
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }
}
