using System.Net;
using System.Text;
using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class LibriVoxCatalogueServiceTests
{
    [Fact]
    public async Task GetBookAsync_LoadsCoverGenresAndRealChapterReaders()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri?.AbsolutePath.Contains("/api/feed/audiobooks", StringComparison.OrdinalIgnoreCase) == true)
                return Json(HttpStatusCode.OK, """
                    {"books":[{
                      "id":"42","title":"Gods of the Jungle","description":"A public-domain science fiction story.",
                      "language":"English","copyright_year":"1940","num_sections":"2",
                      "totaltime":"00:40:00","totaltimesecs":"2400",
                      "url_zip_file":"https://archive.org/download/gods/gods_64kb_mp3.zip",
                      "url_librivox":"https://librivox.org/gods-of-the-jungle-by-nelson-s-bond/",
                      "url_iarchive":"https://archive.org/details/gods",
                      "url_text_source":"https://example.org/source",
                      "coverart_jpg":"https://librivox.org/covers/gods.jpg",
                      "authors":[{"first_name":"Nelson S.","last_name":"Bond"}],
                      "genres":[{"id":"3","name":"Science Fiction"}],
                      "sections":[
                        {"id":"101","section_number":"1","title":"Chapter I","listen_url":"https://archive.org/download/gods/01.mp3","language":"English","playtime":"1200","file_name":"01.mp3","readers":[{"display_name":"cyndajm"}]},
                        {"id":"102","section_number":"2","title":"Chapter II","listen_url":"https://archive.org/download/gods/02.mp3","language":"English","playtime":"1200","file_name":"02.mp3","readers":[{"display_name":"cyndajm"}]}
                      ]
                    }]}
                    """);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    <html><body>
                    <h3>Production details</h3>
                    <table>
                      <tr><th>Running Time:</th><td>06:22:39</td></tr>
                      <tr><th>Zip file size:</th><td>180MB</td></tr>
                      <tr><th>Catalog date:</th><td>2026-04-19</td></tr>
                      <tr><th>Read by:</th><td><a href="/reader/cyndajm/">cyndajm</a></td></tr>
                      <tr><th>Book Coordinator:</th><td>cyndajm</td></tr>
                      <tr><th>Meta Coordinator:</th><td>Christine Rottger</td></tr>
                      <tr><th>Proof Listener:</th><td>Christine Rottger</td></tr>
                    </table>
                    <p>Keyword(s): <a>adventure</a> (1109), <a>time travel</a> (51), <a>classic science fiction</a> (40)</p>
                    <p><a href="https://en.wikipedia.org/wiki/Nelson_S._Bond">Wikipedia - Nelson S. Bond</a></p>
                    </body></html>
                    """, Encoding.UTF8, "text/html")
            };
        });
        var book = await new LibriVoxCatalogueService(new HttpClient(handler)).GetBookAsync("42");

        Assert.Equal("Gods of the Jungle", book.Title);
        Assert.Equal("Nelson S. Bond", book.AuthorsLabel);
        Assert.Equal("https://librivox.org/covers/gods.jpg", book.CoverImageUrl);
        Assert.Equal(2400, book.DurationSeconds);
        Assert.Equal(2, book.SectionCount);
        Assert.Equal("Science Fiction", Assert.Single(book.Genres));
        Assert.Equal(2, book.Sections.Count);
        Assert.Equal("Chapter II", book.Sections[1].Title);
        Assert.Equal("cyndajm", book.Sections[0].ReaderLabel);
        Assert.Equal("00:20:00", book.Sections[0].DurationLabel);
        Assert.Contains("extended=1", handler.RequestUris[0].Query);
        Assert.Contains("coverart=1", handler.RequestUris[0].Query);
        Assert.Equal("2026-04-19", book.CatalogDate);
        Assert.Equal("180MB", book.ZipFileSize);
        Assert.Equal("cyndajm", book.ReadBy);
        Assert.Equal("cyndajm", book.BookCoordinator);
        Assert.Equal("Christine Rottger", book.MetaCoordinator);
        Assert.Equal("Christine Rottger", book.ProofListener);
        Assert.Equal(["adventure", "time travel", "classic science fiction"], book.Keywords);
        Assert.Equal("https://en.wikipedia.org/wiki/Nelson_S._Bond", book.WikipediaUrl);
    }

    [Fact]
    public async Task GetBookAsync_MapsAssociativeObjectCollectionsAsWellAsArrays()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {"books":[{
              "id":"84","title":"Object-backed collections","language":"English",
              "authors":{"0":{"first_name":"Reader","last_name":"Author"}},
              "genres":{"0":{"name":"Mystery"}},
              "sections":{"0":{
                "id":"s1","section_number":"1","title":"Object section",
                "listen_url":"https://archive.org/download/example/01.mp3",
                "playtime":"75","readers":{"0":{"display_name":"reader-one"}}
              }}
            }]}
            """));
        var book = await new LibriVoxCatalogueService(new HttpClient(handler)).GetBookAsync("84");

        Assert.Equal("Reader Author", book.AuthorsLabel);
        Assert.Equal("Mystery", Assert.Single(book.Genres));
        var section = Assert.Single(book.Sections);
        Assert.Equal("Object section", section.Title);
        Assert.Equal("reader-one", section.ReaderLabel);
        Assert.Equal("00:01:15", section.DurationLabel);
    }

    [Fact]
    public async Task GetLatestAsync_RequestsTwentyItemsAtRequestedOffset()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"books":[]}"""));
        var results = await new LibriVoxCatalogueService(new HttpClient(handler))
            .GetLatestAsync(offset: 20, limit: 20);

        Assert.Empty(results);
        Assert.Contains("offset=20", handler.LastUri!.Query);
        Assert.Contains("limit=20", handler.LastUri.Query);
        Assert.Contains("extended=0", handler.LastUri.Query);
        Assert.Contains("coverart=1", handler.LastUri.Query);
    }

    [Fact]
    public async Task SearchAsync_FallsBackToAuthorAndPreservesOffset()
    {
        var calls = 0;
        var handler = new StubHandler(_ =>
        {
            calls++;
            return calls == 1
                ? Json(HttpStatusCode.OK, """{"books":[]}""")
                : Json(HttpStatusCode.OK, """{"books":[{"id":"7","title":"The Odyssey","authors":[{"first_name":"Homer","last_name":""}],"language":"English","url_librivox":"https://librivox.org/odyssey/"}]}""");
        });
        var results = await new LibriVoxCatalogueService(new HttpClient(handler))
            .SearchAsync("Homer", offset: 20, limit: 20);

        Assert.Single(results);
        Assert.Contains("title=%5EHomer", handler.RequestUris[0].Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("author=%5EHomer", handler.RequestUris[1].Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("offset=20", handler.RequestUris[1].Query);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }
        public List<Uri> RequestUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastUri = request.RequestUri;
            if (request.RequestUri is { } uri) RequestUris.Add(uri);
            return Task.FromResult(responseFactory(request));
        }
    }
}
