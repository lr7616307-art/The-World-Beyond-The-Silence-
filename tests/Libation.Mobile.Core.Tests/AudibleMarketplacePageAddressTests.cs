using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class AudibleMarketplacePageAddressTests
{
    [Theory]
    [InlineData("in", "B0ABCDE123", "https://www.audible.in/pd/B0ABCDE123?source_code=ASSORAP0511160007")]
    [InlineData("uk", "b012345678", "https://www.audible.co.uk/pd/B012345678?source_code=ASSORAP0511160007")]
    [InlineData("us", "B012345678", "https://www.audible.com/pd/B012345678?source_code=ASSORAP0511160007")]
    [InlineData("au", "B012345678", "https://www.audible.com.au/pd/B012345678?source_code=ASSORAP0511160007")]
    [InlineData("jp", "B012345678", "https://www.audible.co.jp/pd/B012345678?source_code=ASSORAP0511160007")]
    public void CreateTitlePageUri_UsesMarketplaceAndAudibleSourceCode(string marketplace, string asin, string expected)
        => Assert.Equal(new Uri(expected), AudibleMarketplacePageAddress.CreateTitlePageUri(asin, marketplace));

    [Theory]
    [InlineData("", "in")]
    [InlineData("B0123", "in")]
    [InlineData("B01234567/", "in")]
    [InlineData("B012345678", "xx")]
    public void CreateTitlePageUri_RejectsInvalidAsinOrMarketplace(string asin, string marketplace)
        => Assert.Throws<ArgumentException>(() => AudibleMarketplacePageAddress.CreateTitlePageUri(asin, marketplace));

    [Theory]
    [InlineData("https://www.audible.in/pd/B012345678?source_code=ASSORAP0511160007", "in", true)]
    [InlineData("https://signin.amazon.in/ap/signin", "in", true)]
    [InlineData("https://www.amazon.com/ap/signin", "in", true)]
    [InlineData("https://evil-audible.in/pd/B012345678", "in", false)]
    [InlineData("https://audible.in.evil.example/pd/B012345678", "in", false)]
    [InlineData("http://www.audible.in/pd/B012345678", "in", false)]
    [InlineData("https://www.amazon.co.uk/ap/signin", "in", false)]
    public void IsAllowedNavigation_RestrictsTopLevelPagesToOfficialMarketplaceHosts(string url, string marketplace, bool expected)
        => Assert.Equal(expected, AudibleMarketplacePageAddress.IsAllowedNavigation(new Uri(url), marketplace));

    [Fact]
    public void CookieDomains_ContainAudibleAndMarketplaceAmazonHosts()
    {
        var domains = AudibleMarketplacePageAddress.GetCookieDomains("in");
        Assert.Contains("audible.in", domains);
        Assert.Contains("amazon.in", domains);
        Assert.Contains("amazon.com", domains);
    }
}
