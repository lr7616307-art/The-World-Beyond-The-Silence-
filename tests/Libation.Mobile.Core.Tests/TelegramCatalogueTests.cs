using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class TelegramCatalogueTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static TelegramMediaItem Audio(long id, string file, long group = 0, string caption = "", string title = "",
        string performer = "", int minutes = 0, double hours = 0, bool prot = false, long size = 1000)
        => new(7, id, group, T0.AddHours(hours).AddMinutes(id), file, "audio/mpeg", size, minutes * 60, title, performer, caption, prot);

    private static TelegramMediaItem Archive(long id, string file)
        => new(7, id, 0, T0.AddMinutes(id), file, "application/zip", 5000, 0, "", "", "", false);

    [Fact]
    public void MediaGroup_BecomesOneBook_InNumberOrder()
    {
        var books = TelegramCatalogueBuilder.Build(7, "Books", [
            Audio(12, "Dune 02.mp3", group: 99, caption: "Dune by Frank Herbert"),
            Audio(11, "Dune 01.mp3", group: 99),
            Audio(13, "Dune 03.mp3", group: 99)]);
        var book = Assert.Single(books);
        Assert.Equal(3, book.Files.Count);
        Assert.Equal([11L, 12, 13], book.Files.Select(f => f.MessageId));
        Assert.Equal("Dune by Frank Herbert", book.Title);
        Assert.Equal("telegram:7:11", book.Id);
        Assert.False(book.NeedsReview);
    }

    [Fact]
    public void CleanNumberedSeries_IsGrouped_WithoutAnAlbum()
    {
        var books = TelegramCatalogueBuilder.Build(7, "Books", [
            Audio(1, "Emma_Part_1.mp3"), Audio(2, "Emma_Part_2.mp3"), Audio(3, "Emma_Part_3.mp3"), Audio(4, "Emma_Part_4.mp3")]);
        var book = Assert.Single(books);
        Assert.Equal(4, book.Files.Count);
        Assert.Equal("Emma", book.Title);
    }

    [Fact]
    public void SeriesWithAGap_IsNotMerged_AndIsFlagged()
    {
        var books = TelegramCatalogueBuilder.Build(7, "Books", [
            Audio(1, "Emma 1.mp3"), Audio(2, "Emma 2.mp3"), Audio(3, "Emma 4.mp3")]);
        Assert.Equal(3, books.Count);
        Assert.All(books, b => Assert.True(b.NeedsReview));
    }

    [Fact]
    public void TwoFilesWithNumbers_AreNeverAutoMerged()
    {
        var books = TelegramCatalogueBuilder.Build(7, "Books", [Audio(1, "Emma 1.mp3"), Audio(2, "Emma 2.mp3")]);
        Assert.Equal(2, books.Count);
        Assert.All(books, b => Assert.True(b.NeedsReview));
    }

    [Fact]
    public void SeriesSpreadOverDays_IsNotMerged()
    {
        var books = TelegramCatalogueBuilder.Build(7, "Books", [
            Audio(1, "Emma 1.mp3", hours: 0), Audio(2, "Emma 2.mp3", hours: 40), Audio(3, "Emma 3.mp3", hours: 80)]);
        Assert.Equal(3, books.Count);
    }

    [Fact]
    public void SingleAudio_UsesTagTitleThenCaptionThenFilename_AndSplitsAuthor()
    {
        var tagged = Assert.Single(TelegramCatalogueBuilder.Build(7, "B", [Audio(1, "x.mp3", title: "Ikigai", performer: "Hector Garcia", minutes: 228)]));
        Assert.Equal("Ikigai", tagged.Title);
        Assert.Equal("Hector Garcia", tagged.Author);

        var captioned = Assert.Single(TelegramCatalogueBuilder.Build(7, "B", [Audio(1, "x.mp3", caption: "Atomic Habits\nBy James Clear")]));
        Assert.Equal("Atomic Habits", captioned.Title);

        var named = Assert.Single(TelegramCatalogueBuilder.Build(7, "B", [Audio(1, "James_Clear - Atomic_Habits.m4b")]));
        Assert.Equal("Atomic Habits", named.Title);
        Assert.Equal("James Clear", named.Author);
    }

    [Fact]
    public void GenericTagTitle_FallsBackToFilename()
    {
        var book = Assert.Single(TelegramCatalogueBuilder.Build(7, "B", [Audio(1, "The Hobbit.mp3", title: "Track 1")]));
        Assert.Equal("The Hobbit", book.Title);
    }

    [Fact]
    public void Archives_AreOneBookEach_AndSplitVolumesNeedReview()
    {
        var books = TelegramCatalogueBuilder.Build(7, "B", [Archive(1, "Book One.zip"), Archive(2, "Book Two.part1.rar")]);
        Assert.Equal(2, books.Count);
        Assert.True(books[0].IsArchive);
        Assert.False(books[0].NeedsReview);
        Assert.True(books[1].NeedsReview);
    }

    [Fact]
    public void ProtectedFilesAndOtherMedia_AreNotListed()
    {
        var books = TelegramCatalogueBuilder.Build(7, "B", [
            Audio(1, "Secret.mp3", prot: true),
            new TelegramMediaItem(7, 2, 0, T0, "pic.jpg", "image/jpeg", 10, 0, "", "", "", false),
            Audio(3, "Open.mp3")]);
        Assert.Equal("Open", Assert.Single(books).Title);
    }

    // ---- scan service ----

    private sealed class FakeSource(params TelegramMediaItem[] all) : ITelegramMessageSource
    {
        public List<TelegramMediaItem> Messages = [.. all];
        public List<TelegramChatInfo> Chats = [new TelegramChatInfo(7, "Books", "Channel")];
        public List<TelegramSearchHit> SearchHits = [];
        public int Reads;
        public Queue<int> FloodWaits = new();
        public int FailAfterPages = int.MaxValue;
        public event Action<long, TelegramChatMessage>? NewMessageReceived;
        public long? LiveMessageChatId { get; private set; }
        public void SetLiveMessageChat(long? chatId) => LiveMessageChatId = chatId;
        public void PublishNewMessage(long chatId, TelegramChatMessage message) => NewMessageReceived?.Invoke(chatId, message);

        public Task<IReadOnlyList<TelegramChatInfo>> ListChatsAsync(CancellationToken c = default)
            => Task.FromResult<IReadOnlyList<TelegramChatInfo>>(Chats);

        public Task<IReadOnlyList<TelegramSearchHit>> SearchMessagesAsync(string query, int limit, CancellationToken c = default)
            => Task.FromResult<IReadOnlyList<TelegramSearchHit>>(SearchHits.Take(limit).ToList());

        public Task<TelegramHistoryPage> ReadPageAsync(long chatId, long offsetId, long minId, int limit, CancellationToken c = default)
        {
            if (FloodWaits.Count > 0) throw new TelegramFloodWaitException(FloodWaits.Dequeue());
            if (++Reads > FailAfterPages) throw new IOException("network");
            var page = Messages.Where(m => (offsetId == 0 || m.MessageId < offsetId) && m.MessageId > minId)
                .OrderByDescending(m => m.MessageId).Take(limit).ToList();
            return Task.FromResult(new TelegramHistoryPage(page,
                page.Count == 0 ? 0 : page.Min(m => m.MessageId), page.Count == 0 ? 0 : page.Max(m => m.MessageId), page.Count));
        }
    }

    private sealed class MemoryStore : ITelegramCatalogueStore
    {
        public TelegramCatalogueData Data = new();
        public Task<TelegramCatalogueData> LoadAsync(CancellationToken c = default) => Task.FromResult(Data);
        public Task SaveAsync(TelegramCatalogueData data, CancellationToken c = default) { Data = data; return Task.CompletedTask; }
    }

    private sealed class MemoryLibrary : ILibraryRepository
    {
        public Dictionary<string, Audiobook> Books = [];
        public Task<IReadOnlyList<Audiobook>> GetBooksAsync(CancellationToken c = default) => Task.FromResult<IReadOnlyList<Audiobook>>(Books.Values.ToList());
        public Task EnsureInitializedAsync(IEnumerable<Audiobook> b, CancellationToken c = default) => Task.CompletedTask;
        public Task ReplaceAllAsync(IEnumerable<Audiobook> b, CancellationToken c = default) { Books = b.ToDictionary(x => x.Id); return Task.CompletedTask; }
        public Task UpsertAsync(Audiobook b, CancellationToken c = default) { Books[b.Id] = b; return Task.CompletedTask; }
        public Task<bool> RemoveAsync(string id, CancellationToken c = default) => Task.FromResult(Books.Remove(id));
    }

    private static async Task<(TelegramCatalogueService Svc, MemoryStore Store, MemoryLibrary Lib)> Setup(FakeSource source)
    {
        var store = new MemoryStore();
        var lib = new MemoryLibrary();
        var svc = new TelegramCatalogueService(source, store, lib) { Delay = (_, _) => Task.CompletedTask };
        await svc.RefreshChatsAsync();
        await svc.SetSelectedAsync(7, true);
        return (svc, store, lib);
    }

    private static TelegramMediaItem[] Many(int count) => Enumerable.Range(1, count)
        .Select(i => Audio(i, $"Book {i} title.mp3")).ToArray();

    [Fact]
    public void NewMessages_AreForwardedThroughTheCatalogueService()
    {
        var source = new FakeSource(Many(1));
        var service = new TelegramCatalogueService(source, new MemoryStore(), new MemoryLibrary());
        long receivedChatId = 0;
        TelegramChatMessage? receivedMessage = null;
        service.NewMessageReceived += (chatId, message) =>
        {
            receivedChatId = chatId;
            receivedMessage = message;
        };

        var incoming = new TelegramChatMessage(42, T0, false, "Reader", "New message", null);
        source.SetLiveMessageChat(7);
        Assert.Equal(7, source.LiveMessageChatId);
        source.PublishNewMessage(7, incoming);

        Assert.Equal(7, receivedChatId);
        Assert.Same(incoming, receivedMessage);
    }

    [Fact]
    public async Task Scan_ReadsAllHistory_InPages_AndAddsCards()
    {
        var source = new FakeSource(Many(250));
        var (svc, store, lib) = await Setup(source);
        var result = await svc.ScanAsync();
        Assert.Equal(250, result.BooksFound);
        Assert.False(result.Incomplete);
        Assert.Equal(250, lib.Books.Count(b => b.Value.Source == AudiobookSource.Telegram));
        Assert.True(store.Data.Chats[7].BackfillComplete);
        Assert.Equal(250, store.Data.Chats[7].NewestSeen);
    }

    [Fact]
    public async Task Scan_Interrupted_ResumesFromCheckpoint_WithoutRereadingEverything()
    {
        var source = new FakeSource(Many(250)) { FailAfterPages = 1 };
        var (svc, store, _) = await Setup(source);
        await Assert.ThrowsAsync<IOException>(() => svc.ScanAsync());
        Assert.Equal(100, store.Data.Chats[7].Items.Count);   // first page was checkpointed
        Assert.False(store.Data.Chats[7].BackfillComplete);

        source.FailAfterPages = int.MaxValue;
        source.Reads = 0;
        var result = await svc.ScanAsync();
        Assert.Equal(250, result.BooksFound);
        Assert.True(source.Reads <= 5);                        // continued, did not start over
    }

    [Fact]
    public async Task Scan_Again_OnlyFetchesNewMessages()
    {
        var source = new FakeSource(Many(30));
        var (svc, _, lib) = await Setup(source);
        await svc.ScanAsync();
        source.Messages.Add(Audio(31, "Brand new.mp3"));
        source.Reads = 0;
        var result = await svc.ScanAsync();
        Assert.Equal(31, result.BooksFound);
        Assert.Contains(lib.Books.Keys, k => k == "telegram:7:31");
        Assert.True(source.Reads <= 3);
    }

    [Fact]
    public async Task ShortFloodWait_IsWaitedOut_LongOneStopsWithMessage()
    {
        var source = new FakeSource(Many(10));
        source.FloodWaits.Enqueue(5);
        var (svc, _, _) = await Setup(source);
        Assert.Equal(10, (await svc.ScanAsync()).BooksFound);

        var source2 = new FakeSource(Many(10));
        source2.FloodWaits.Enqueue(7200);
        var (svc2, store2, _) = await Setup(source2);
        var result = await svc2.ScanAsync();
        Assert.True(result.Incomplete);
        Assert.Contains("wait", result.Message);
        Assert.False(store2.Data.Chats[7].BackfillComplete);
    }

    [Fact]
    public async Task Rescan_KeepsUserEditsAndDeviceState_OfExistingCards()
    {
        var source = new FakeSource(Many(3));
        var (svc, _, lib) = await Setup(source);
        await svc.ScanAsync();
        lib.Books["telegram:7:2"] = lib.Books["telegram:7:2"] with { Title = "My own title", AudioFilePath = "/x.mp3", PlaybackPositionMilliseconds = 5000 };
        await svc.ScanAsync();
        Assert.Equal("My own title", lib.Books["telegram:7:2"].Title);
        Assert.Equal("/x.mp3", lib.Books["telegram:7:2"].AudioFilePath);
    }

    [Fact]
    public async Task Search_IncludesResultsFromAccessibleChatsEvenWhenTheyAreNotSelected()
    {
        var photo = new TelegramSearchHit(8, "Private Group", "Group", 421, T0,
            TelegramSearchHitKind.Picture, "Lecture notes", "Physics lecture image");
        var protectedHit = new TelegramSearchHit(8, "Private Group", "Group", 422, T0,
            TelegramSearchHitKind.Picture, "Protected", "No-save content", IsProtected: true);
        var source = new FakeSource(Many(1))
        {
            Chats = [new TelegramChatInfo(7, "Books", "Channel"), new TelegramChatInfo(8, "Private Group", "Group", HasAudio: false)],
            SearchHits = [photo, protectedHit]
        };
        var svc = new TelegramCatalogueService(source, new MemoryStore(), new MemoryLibrary());
        var refreshed = await svc.RefreshChatsAsync();
        Assert.Contains(refreshed, entry => entry.Chat.Id == 8 && !entry.Selected);

        var hits = await svc.SearchMessagesAsync("lecture", 30);
        var hit = Assert.Single(hits);
        Assert.Equal(8, hit.ChatId);
        Assert.Equal(421, hit.MessageId);
        Assert.Equal(TelegramSearchHitKind.Picture, hit.Kind);
    }

    [Fact]
    public async Task UnselectedChats_AreNotScanned()
    {
        var source = new FakeSource(Many(5));
        var (svc, _, lib) = await Setup(source);
        await svc.SetSelectedAsync(7, false);
        var result = await svc.ScanAsync();
        Assert.Equal(0, result.ChatsScanned);
        Assert.Empty(lib.Books);
        Assert.Equal(0, source.Reads);
    }

    [Fact]
    public async Task JsonStore_RoundTrips()
    {
        var path = Path.Combine(Path.GetTempPath(), "tgstore", Guid.NewGuid().ToString("N"), "c.json");
        try
        {
            var store = new JsonTelegramCatalogueStore(path);
            var data = new TelegramCatalogueData();
            data.Chats[7] = new TelegramChatState { Title = "Books", Selected = true, NewestSeen = 9, Items = [Audio(9, "a.mp3")] };
            await store.SaveAsync(data);
            var back = await store.LoadAsync();
            Assert.Equal(9, back.Chats[7].NewestSeen);
            Assert.Equal("a.mp3", back.Chats[7].Items[0].FileName);
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch (Exception) { } }
    }
}
