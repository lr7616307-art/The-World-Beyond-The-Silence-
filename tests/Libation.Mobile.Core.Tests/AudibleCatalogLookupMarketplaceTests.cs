using System.Net;
using System.Text;
using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class AudibleCatalogLookupMarketplaceTests
{
    [Theory]
    [InlineData("us", 0)]
    [InlineData("uk", 1)]
    [InlineData("in", 2)]
    [InlineData("de", 3)]
    [InlineData("fr", 4)]
    [InlineData("ca", 5)]
    [InlineData("au", 6)]
    [InlineData("it", 7)]
    [InlineData("es", 8)]
    [InlineData("jp", 9)]
    [InlineData("br", 10)]
    public void GetMarketIndex_MapsAccountMarketplaceToItsAudibleCatalogue(string marketplace, int expected)
        => Assert.Equal(expected, AudibleCatalogLookup.GetMarketIndex(marketplace));

    [Fact]
    public void GetMarketIndex_RejectsUnknownMarketplaceInsteadOfChoosingAnotherStore()
        => Assert.Throws<ArgumentException>(() => AudibleCatalogLookup.GetMarketIndex("unknown"));

    [Fact]
    public async Task SearchPageAsync_QueriesOnlyTheSelectedIndianCatalogueAndKeepsItsAsin()
    {
        var handler = new RecordingHandler("""
            {"products":[{"asin":"B0FB36G3JL","title":"Chanakya Neeti (Hindi Edition)"}]}
            """);
        using var client = new HttpClient(handler);
        var lookup = new AudibleCatalogLookup(client);

        var page = await lookup.SearchPageAsync(
            "Chanakya Neeti",
            page: 0,
            marketIndex: AudibleCatalogLookup.GetMarketIndex("in"));

        Assert.Single(handler.Requests);
        Assert.Equal("api.audible.in", handler.Requests[0].Host);
        Assert.Equal("B0FB36G3JL", Assert.Single(page.Results).Asin);
        Assert.Equal(2, page.Market);
    }

    private sealed class RecordingHandler(string responseJson) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            });
        }
    }
}
