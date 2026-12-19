using System.Net;
using System.Text;
using Libation.Mobile.Core.ArchiveOrg;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class ArchiveOrgCatalogueServiceTests
{
    [Fact]
    public async Task Search_UsesAudioDefaultPaginationFieldsAndDeduplicatesIdentifiers()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {"response":{"numFound":3,"docs":[
              {"identifier":"book-1","title":"Book One","creator":["Author A"],"subject":["Fiction"],"mediatype":"audio"},
              {"identifier":"book-1","title":"Duplicate"},
              {"identifier":"book-2","title":"Book Two","mediatype":"audio"}
            ]}}
            """));
        var page = await Create(handler).SearchAsync(new ArchiveOrgSearchQuery("", Page: 2, Rows: 30));

        Assert.Equal(3, page.TotalResults);
        Assert.Equal(2, page.Items.Count);
        Assert.Equal(2, page.Page);
        Assert.Equal(30, page.Rows);
        Assert.Contains("mediatype%3Aaudio", handler.LastUri!.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("page=2", handler.LastUri.Query);
        Assert.Contains("rows=30", handler.LastUri.Query);
        Assert.Contains("fl%5B%5D=identifier", handler.LastUri.Query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Search_UsesArchiveOrgDefaultRelevanceSortWhenSortIsNotSpecified()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{\"response\":{\"numFound\":0,\"docs\":[]}}"""));
        await Create(handler).SearchAsync(new ArchiveOrgSearchQuery("mediatype:audio AND (Hindi)"));
        Assert.DoesNotContain("sort%5B%5D", handler.LastUri!.Query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Search_UsesExplicitSortWhenRequested()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{\"response\":{\"numFound\":0,\"docs\":[]}}"""));
        await Create(handler).SearchAsync(new ArchiveOrgSearchQuery("mediatype:audio", Sort: "date desc"));
        Assert.Contains("sort%5B%5D=date%20desc", handler.LastUri!.Query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Search_UsesThirtyRowsWhenSharedContractDefaultIsUsed()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"response":{"numFound":0,"docs":[]}}"""));
        var page = await Create(handler).SearchAsync(new ArchiveOrgSearchQuery("title:test"));
        Assert.Equal(30, page.Rows);
        Assert.Contains("rows=30", handler.LastUri!.Query);
    }

    [Fact]
    public async Task Search_EmptyResponseReturnsEmptyPageAndClampsPageSize()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"response":{"numFound":0,"docs":[]}}"""));
        var page = await Create(handler).SearchAsync(new ArchiveOrgSearchQuery("title:test", Page: 0, Rows: 1000));

        Assert.Empty(page.Items);
        Assert.Equal(1, page.Page);
        Assert.Equal(100, page.Rows);
        Assert.Equal(0, page.TotalResults);
    }

    [Fact]
    public async Task Search_PreservesLanguageFilterAndDynamicFields()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"response":{"numFound":0,"docs":[]}}"""));
        await Create(handler).SearchAsync(new ArchiveOrgSearchQuery(
            "language:eng AND title:physics", Fields: ["identifier", "title", "licenseurl", "year"]));

        Assert.Contains("language%3Aeng", handler.LastUri!.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("licenseurl", handler.LastUri.Query);
        Assert.Contains("year", handler.LastUri.Query);
    }

    [Fact]
    public async Task Metadata_MapsOptionalFieldsAndFileDetails()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {"metadata":{"identifier":"item-1","title":"A Book","creator":["A","B"],
              "language":"eng","subject":["History"],"collection":["opensource_audio"],
              "licenseurl":"https://creativecommons.org/licenses/by/4.0/","rights":"Public domain"},
             "files":[{"name":"01.mp3","format":"MP3","size":"1024","md5":"abc","sha1":"def",
                       "mtime":"1700000000","source":"original","private":"false","encrypted":"true"}]}
            """));
        var metadata = await Create(handler).GetMetadataAsync("item-1");

        Assert.Equal("A Book", metadata.Title);
        Assert.Equal(2, metadata.Creators!.Count);
        Assert.Equal("eng", Assert.Single(metadata.Languages!));
        Assert.Contains("Public domain", metadata.Rights!);
        Assert.Contains("https://creativecommons.org/licenses/by/4.0/", metadata.Rights!);
        var file = Assert.Single(metadata.Files!);
        Assert.Equal(1024L, file.SizeBytes);
        Assert.Equal("abc", file.Md5);
        Assert.Equal("def", file.Sha1);
        Assert.Equal(1700000000L, file.ModifiedUnixTime);
        Assert.False(file.IsPrivate);
        Assert.True(file.IsEncrypted);
    }

    [Fact]
    public async Task Metadata_MissingOptionalFieldsAreSafe()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"metadata":{"identifier":"sparse"}}"""));
        var metadata = await Create(handler).GetMetadataAsync("sparse");

        Assert.Equal("sparse", metadata.Identifier);
        Assert.Null(metadata.Title);
        Assert.Empty(metadata.Files!);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../bad")]
    [InlineData("bad/id")]
    [InlineData("archiveorg:bad:id")]
    public async Task Metadata_RejectsInvalidIdentifiers(string identifier)
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Create(new StubHandler(_ => throw new InvalidOperationException())).GetMetadataAsync(identifier));
    }

    [Fact]
    public async Task MalformedJsonThrowsJsonException()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, "{broken"));
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() =>
            Create(handler).SearchAsync(new ArchiveOrgSearchQuery("test")));
    }

    [Fact]
    public async Task HttpFailureIsNotSilentlyConvertedToEmptyResults()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.InternalServerError, "failure"));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Create(handler).SearchAsync(new ArchiveOrgSearchQuery("test")));
    }

    [Fact]
    public async Task CancellationIsPropagated()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Create(new StubHandler(_ => throw new InvalidOperationException()))
                .SearchAsync(new ArchiveOrgSearchQuery("test"), cancellation.Token));
    }

    [Fact]
    public async Task MetadataCacheAvoidsRepeatedRequests()
    {
        var calls = 0;
        var handler = new StubHandler(_ =>
        {
            calls++;
            return Json(HttpStatusCode.OK, """{"metadata":{"identifier":"cached"}}""");
        });
        var service = Create(handler);

        await service.GetMetadataAsync("cached");
        await service.GetMetadataAsync("cached");

        Assert.Equal(1, calls);
    }

    private static ArchiveOrgCatalogueService Create(StubHandler handler)
        => new(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) });

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(responseFactory(request));
        }
    }
}
