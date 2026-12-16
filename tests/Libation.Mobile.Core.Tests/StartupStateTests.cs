using Libation.Mobile.Core;
using Libation.Mobile.UI.ViewModels;
using Xunit;

namespace Libation.Mobile.Core.Tests;

[Collection("ChapterNoteStore")]
public sealed class StartupStateTests
{
    [Fact]
    public void ShowEmptyLibraryState_IsFalseWhileInitialLoadIsRunning()
    {
        var directoryPath = Path.Combine(Path.GetTempPath(), "startup-" + Guid.NewGuid().ToString("N"));
        var vm = new MainViewModel(new JsonLibraryRepository(Path.Combine(directoryPath, "library.json")), new JsonDownloadQueue(Path.Combine(directoryPath, "queue.json")));
        Assert.True(vm.IsInitialLibraryLoading);
        Assert.False(vm.HasLoadedLibraryOnce);
        Assert.False(vm.ShowEmptyLibraryState);
    }

    [Fact]
    public async Task ShowEmptyLibraryState_IsTrueOnlyAfterLoadFinishesWithNoBooks()
    {
        var directoryPath = Path.Combine(Path.GetTempPath(), "startup-" + Guid.NewGuid().ToString("N"));
        var vm = new MainViewModel(new JsonLibraryRepository(Path.Combine(directoryPath, "library.json")), new JsonDownloadQueue(Path.Combine(directoryPath, "queue.json")));
        await vm.InitializeAsync();
        Assert.False(vm.IsInitialLibraryLoading);
        Assert.True(vm.HasLoadedLibraryOnce);
        Assert.True(vm.ShowEmptyLibraryState);
    }

    [Fact]
    public void UiStateStore_PersistsAndRestoresTabAndFilter()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ui-state-" + Guid.NewGuid().ToString("N"));
        try
        {
            AppUiStateStore.UseDirectory(dir);
            Assert.Equal("Home", AppUiStateStore.Load().Tab);
            AppUiStateStore.Save(new AppUiState("Settings", "In progress", "bob", "book-1", 7));
            var back = AppUiStateStore.Load();
            Assert.Equal("Settings", back.Tab);
            Assert.Equal("In progress", back.Filter);
            Assert.Equal("bob", back.SearchQuery);
            Assert.Equal("book-1", back.OpenBookId);
            Assert.Equal(7, back.LibraryScrollIndex);
        }
        finally { AppUiStateStore.UseDirectory(null); try { Directory.Delete(dir, true); } catch (Exception) { } }
    }
}
