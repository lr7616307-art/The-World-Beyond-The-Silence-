using Libation.Mobile.Core;
using Libation.Mobile.UI.ViewModels;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class UiRuleTests
{
    private static async Task<(MainViewModel Vm, JsonLibraryRepository Repo, JsonDownloadQueue Queue, string Dir)> CreateAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vorath-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var repo = new JsonLibraryRepository(Path.Combine(dir, "library.json"));
        var queue = new JsonDownloadQueue(Path.Combine(dir, "queue.json"));
        var vm = new MainViewModel(repo, queue);
        return (vm, repo, queue, dir);
    }

    private static Audiobook Provider(string id, string audioPath = "")
        => new($"provider:{id}", $"Title {id}", "Author", "", "1h", "Catalogue") { AudioFilePath = audioPath };

    [Fact]
    public async Task DownloadedBook_IsListedOnceAndNeverWhileItsQueueEntryIsActive()
    {
        var (vm, repo, queue, dir) = await CreateAsync();
        try
        {
            var file = Path.Combine(dir, "a.m4b");
            await File.WriteAllBytesAsync(file, [1, 2, 3]);
            await repo.UpsertAsync(Provider("A", file));
            await queue.EnqueueAsync("provider:A");
            await queue.UpdateStatusAsync("provider:A", DownloadStatus.Downloading);

            await vm.InitializeAsync();
            Assert.Empty(vm.DownloadedBooks);

            await queue.UpdateStatusAsync("provider:A", DownloadStatus.Completed);
            await vm.ReloadAsync();
            Assert.Single(vm.DownloadedBooks);
            Assert.Empty(vm.QueueItems);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Details_OffersPlayForDownloadedAndDownloadOtherwise()
    {
        var (vm, repo, _, dir) = await CreateAsync();
        try
        {
            var file = Path.Combine(dir, "b.m4b");
            await File.WriteAllBytesAsync(file, [1, 2, 3]);
            await repo.UpsertAsync(Provider("B", file));
            await repo.UpsertAsync(Provider("C"));
            await vm.InitializeAsync();

            vm.OpenBookDetails("provider:B");
            Assert.True(vm.DetailCanPlay);
            Assert.False(vm.DetailCanDownload);

            vm.OpenBookDetails("provider:C");
            Assert.False(vm.DetailCanPlay);
            Assert.True(vm.DetailCanDownload);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task SyncStatus_ShowsNothingUntilThereIsSomethingToSay()
    {
        var (vm, _, _, dir) = await CreateAsync();
        try
        {
            Assert.False(vm.HasSyncStatus);
            await vm.SyncLibraryAsync();
            Assert.False(vm.HasSyncStatus);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task BookMenu_OpensForDownloadedBooksButOffersEditingOnlyForImportedOnes()
    {
        var (vm, repo, _, dir) = await CreateAsync();
        try
        {
            var file = Path.Combine(dir, "d.m4b");
            await File.WriteAllBytesAsync(file, [1, 2, 3]);
            await repo.UpsertAsync(Provider("D", file));
            await repo.UpsertAsync(new Audiobook("local-1", "Mine", "Me", "", "1h", "Imported"));
            await vm.InitializeAsync();

            vm.OpenBookMenu("provider:D");
            Assert.NotNull(vm.MenuBook);
            Assert.False(vm.IsMenuBookOwned);

            vm.OpenBookMenu("local-1");
            Assert.True(vm.IsMenuBookOwned);
        }
        finally { Directory.Delete(dir, true); }
    }
}
