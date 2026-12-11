using Libation.Mobile.Core;
using Libation.Mobile.UI.ViewModels;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class AudibleAvailabilityTests
{
    [Fact]
    public void PlusCatalogueIsIncluded()
        => Assert.True(AudibleCatalogLookup.InMembershipFromJson("""{"plans":[{"plan_name":"US Minerva"},{"plan_name":"AccessViaMusic"}]}"""));

    [Fact]
    public void AyceFlagIsIncluded()
        => Assert.True(AudibleCatalogLookup.InMembershipFromJson("""{"is_ayce":true}"""));

    [Fact]
    public void CreditOrPurchaseOnlyIsBuy()
        => Assert.False(AudibleCatalogLookup.InMembershipFromJson("""{"plans":[{"plan_name":"AccessViaMusic"}],"price":{"list_price":{"base":599.0}}}"""));

    [Fact]
    public void PriceWithoutPlansIsBuy()
        => Assert.False(AudibleCatalogLookup.InMembershipFromJson("""{"price":{"list_price":{"base":10.0},"lowest_price":{"base":10.0}}}"""));

    [Fact]
    public void FreePriceIsIncluded()
        => Assert.True(AudibleCatalogLookup.InMembershipFromJson("""{"price":{"lowest_price":{"base":0.0},"list_price":{"base":0.0}}}"""));

    [Fact]
    public void NoInformationIsUnknown()
        => Assert.Null(AudibleCatalogLookup.InMembershipFromJson("""{"asin":"X"}"""));

    [Fact]
    public void HideMissingDropsAbsentPieces()
    {
        Assert.Equal(string.Empty, AudibleSearchItem.DetailLineFor(null, false, null, hideMissing: true));
        Assert.Equal("Language: English", AudibleSearchItem.DetailLineFor("", false, "English", hideMissing: true));
        Assert.Equal("Series: N/A, Language: N/A", AudibleSearchItem.DetailLineFor(null, false, null));
    }
}
