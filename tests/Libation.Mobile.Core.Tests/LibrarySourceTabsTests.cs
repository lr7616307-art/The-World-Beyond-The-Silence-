using Libation.Mobile.Core;
using Libation.Mobile.UI.ViewModels;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class LibrarySourceTabsTests
{
    private static async Task<(MainViewModel Vm, string Dir)> CreateAsync(params Audiobook[] books)
    {
        var dir = Path.Combine(Path.GetTempPath(), "SourceTabs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var repository = new JsonLibraryRepository(Path.Combine(dir, "library.json"));
        await repository.ReplaceAllAsync(books);
        var vm = new MainViewModel(repository, new JsonDownloadQueue(Path.Combine(dir, "queue.json")));
        await vm.InitializeAsync();
        return (vm, dir);
    }

    [Fact]
    public async Task EmptyFreeLibrary_ShowsCombinedImportMessage_AndAudibleIsDefault()
    {
        var (vm, dir) = await CreateAsync();
        try
        {
            Assert.True(vm.IsAudibleSourceSelected);
            vm.SelectLibrarySource(1);
            Assert.True(vm.IsFreeLibrarySourceSelected);
            Assert.True(vm.HasNoFreeLibraryBooks);
            Assert.Contains("Telegram", vm.FreeLibraryEmptyMessage);
            Assert.False(vm.CanSyncActiveSource);
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }

    [Fact]
    public async Task FreeLibrary_CombinesTelegramTorrentAndLibriVox_WithOneSearch()
    {
        var (vm, dir) = await CreateAsync(
            new Audiobook("telegram:1:2", "Dune Part One", "Herbert", "", "", "Telegram"),
            new Audiobook("telegram:1:3", "Emma", "Austen", "", "", "Telegram"),
            new Audiobook("torrent:abc", "Dune Torrent", "Herbert", "", "", "Torrent"),
            new Audiobook("librivox:123", "Dune LibriVox", "Herbert", "", "", "LibriVox"),
            new Audiobook("provider:B1", "Dune Audible", "Herbert", "", "", "Audible"));
        try
        {
            vm.SelectTab(1);
            Assert.Equal(2, vm.TelegramBooks.Count);
            Assert.Single(vm.AudibleBooks);

            vm.SelectLibrarySource(1);
            Assert.True(vm.IsFreeLibrarySourceSelected);
            Assert.Equal(4, vm.FreeLibraryBooks.Count);
            vm.ActiveLibrarySearchText = "dune";
            Assert.Equal(3, vm.FreeLibraryBooks.Count);
            Assert.Single(vm.AudibleBooks); // Audible results are not changed by Free Library search.
            Assert.Equal(string.Empty, vm.AudibleSearchText);

            vm.SelectLibrarySource(0);
            Assert.Equal(string.Empty, vm.ActiveLibrarySearchText);
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }

    [Fact]
    public async Task AddButton_FromEitherLibrarySection_OpensTheSameUnifiedPicker()
    {
        var (vm, dir) = await CreateAsync();
        try
        {
            vm.SelectTab(1);
            vm.SelectLibrarySource(0);
            vm.OpenLibraryMenu();
            Assert.True(vm.IsFreeLibraryPickerPage);
            Assert.False(vm.IsAudibleSearchPage);

            vm.SelectLibrarySource(1);
            vm.OpenLibraryMenu();
            Assert.True(vm.IsFreeLibraryPickerPage);
            Assert.False(vm.IsAudibleSearchPage);

            // The Audible card opens the existing provider-specific catalogue search.
            vm.OpenAudibleAddPage();
            Assert.True(vm.IsAudibleSearchPage);
            Assert.False(vm.IsFreeLibraryPickerPage);

            // The Free Library Add entry point returns to the same shared picker.
            vm.OpenFreeLibraryAddPage();
            Assert.True(vm.IsFreeLibraryPickerPage);
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }


    [Fact]
    public async Task UniversalSearch_OpensAsItsOwnPageAndBackReturnsToUnifiedPicker()
    {
        var (vm, dir) = await CreateAsync();
        try
        {
            vm.SelectTab(1);
            vm.SelectLibrarySource(0);
            vm.OpenLibraryMenu();
            Assert.True(vm.IsFreeLibraryPickerPage);

            vm.OpenUniversalSearchPage();
            Assert.True(vm.IsUniversalSearchPage);
            Assert.False(vm.IsAudibleSearchPage);
            Assert.False(vm.IsFreeLibraryPickerPage);

            vm.CloseLibraryPage();
            Assert.True(vm.IsFreeLibraryPickerPage);
            Assert.False(vm.IsUniversalSearchPage);
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }

    [Fact]
    public async Task SearchIcon_TogglesAndBackClosesIt()
    {
        var (vm, dir) = await CreateAsync();
        try
        {
            vm.SelectTab(1);
            vm.ToggleLibrarySearch();
            Assert.True(vm.IsLibrarySearchOpen);
            Assert.True(vm.TryNavigateBack());
            Assert.False(vm.IsLibrarySearchOpen);
            Assert.True(vm.IsAudibleLibraryTab);
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }
}
