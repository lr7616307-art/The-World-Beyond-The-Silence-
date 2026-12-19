using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class DownloadFoldersTests
{
    private static Audiobook CreateBook(AudiobookSource source, string title = "Moby Dick")
    {
        var id = source switch
        {
            AudiobookSource.Audible => "provider:B012345678",
            AudiobookSource.Telegram => "telegram:123:456",
            AudiobookSource.Torrent => "torrent:0123456789abcdef0123456789abcdef01234567",
            _ => "local-book"
        };

        return new Audiobook(id, title, "Herman Melville", "Narrator", "24h", "Not started")
        {
            Series = "The Classics"
        };
    }

    [Theory]
    [InlineData(AudiobookSource.Audible, "")]
    [InlineData(AudiobookSource.Telegram, "tg_")]
    [InlineData(AudiobookSource.Torrent, "tr_")]
    [InlineData(AudiobookSource.Local, "")]
    public void BookFolderName_PrefixesOnlyTelegramAndTorrent(AudiobookSource source, string expectedPrefix)
    {
        var book = CreateBook(source);
        Assert.Equal(expectedPrefix + "Moby Dick", DownloadFolders.BookFolderName(book));
    }

    [Theory]
    [InlineData(AudiobookSource.Audible, "Moby Dick")]
    [InlineData(AudiobookSource.Telegram, "tg_Moby Dick")]
    [InlineData(AudiobookSource.Torrent, "tr_Moby Dick")]
    public void AuthorBook_UsesOneSharedAuthorHierarchy(AudiobookSource source, string expectedBookFolder)
    {
        var book = CreateBook(source);
        Assert.Equal(new[] { "Herman Melville", expectedBookFolder },
            DownloadFolders.GetOrganizationSegments(book, DownloadFolderOrganization.AuthorBook));
    }

    [Theory]
    [InlineData(AudiobookSource.Audible, "Moby Dick")]
    [InlineData(AudiobookSource.Telegram, "tg_Moby Dick")]
    [InlineData(AudiobookSource.Torrent, "tr_Moby Dick")]
    public void AuthorSeriesBook_PrefixesOnlyTheBookFolder(AudiobookSource source, string expectedBookFolder)
    {
        var book = CreateBook(source);
        Assert.Equal(new[] { "Herman Melville", "The Classics", expectedBookFolder },
            DownloadFolders.GetOrganizationSegments(book, DownloadFolderOrganization.AuthorSeriesBook));
    }

    [Fact]
    public void BookOnly_UsesOnlyTheBookFolder()
    {
        var book = new Audiobook("a:1", "My Book", "Some Author", "N", "1h", "Not started");
        var segments = DownloadFolders.GetOrganizationSegments(book, DownloadFolderOrganization.BookOnly);
        Assert.Single(segments);
        Assert.Contains("My Book", segments[0]);
    }

    [Fact]
    public void AuthorSeriesBook_UsesOtherWhenSeriesIsMissing()
    {
        var book = CreateBook(AudiobookSource.Telegram) with { Series = string.Empty };
        Assert.Equal(new[] { "Herman Melville", "Other", "tg_Moby Dick" },
            DownloadFolders.GetOrganizationSegments(book, DownloadFolderOrganization.AuthorSeriesBook));
    }

    [Theory]
    [InlineData(AudiobookSource.Audible, "Moby Dick")]
    [InlineData(AudiobookSource.Telegram, "tg_Moby Dick")]
    [InlineData(AudiobookSource.Torrent, "tr_Moby Dick")]
    public void FlatMultiFile_UsesBookFolderWithoutSourceParent(AudiobookSource source, string expectedFolder)
    {
        var book = CreateBook(source);
        Assert.Empty(DownloadFolders.GetOrganizationSegments(book, DownloadFolderOrganization.Flat));
        Assert.Equal(new[] { expectedFolder },
            DownloadFolders.GetPublicationSegments(book, DownloadFolderOrganization.Flat, isMultiFile: true));
    }

    [Theory]
    [InlineData(AudiobookSource.Audible, "Moby Dick [provider_B].m4b")]
    [InlineData(AudiobookSource.Telegram, "tg_Moby Dick [telegram_1].m4b")]
    [InlineData(AudiobookSource.Torrent, "tr_Moby Dick [torrent_01].m4b")]
    public void FlatSingleFile_PrefixesFileNameOnlyBecauseThereIsNoBookFolder(AudiobookSource source, string expected)
    {
        var book = CreateBook(source);
        Assert.Equal(expected,
            DownloadFolders.GetSingleFileName(book, ".m4b", DownloadFolderOrganization.Flat));
    }

    [Theory]
    [InlineData(AudiobookSource.Audible, "Moby Dick [provider_B].m4b")]
    [InlineData(AudiobookSource.Telegram, "Moby Dick [telegram_1].m4b")]
    [InlineData(AudiobookSource.Torrent, "Moby Dick [torrent_01].m4b")]
    public void OrganizedSingleFile_LeavesFileNameUnchanged(AudiobookSource source, string expected)
    {
        var book = CreateBook(source);
        Assert.Equal(expected,
            DownloadFolders.GetSingleFileName(book, ".m4b", DownloadFolderOrganization.AuthorBook));
    }
}
