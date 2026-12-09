using Libation.Mobile.Core;
using Libation.Mobile.UI.ViewModels;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class AudibleSearchItemTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void AddRemainsEnabledForAnyAudibleMembershipAvailability(bool? inMembership)
    {
        var result = new AudibleSearchResult(
            "B012345678", "Example audiobook", "Example author", "", "", "", "", "1h", inMembership);
        var item = new AudibleSearchItem(result, isAdded: false);

        Assert.True(item.CanAdd);
        Assert.Equal(inMembership == true ? "Available" : "Unavailable", item.AvailabilityNote);
    }

    [Fact]
    public void TitleAlreadyInVorathLibrary_RemainsMarkedAddedAndCannotBeOpenedAgain()
    {
        var result = new AudibleSearchResult(
            "B012345678", "Example audiobook", "Example author", "", "", "", "", "1h", inMembership: false);
        var item = new AudibleSearchItem(result, isAdded: true);

        Assert.False(item.CanAdd);
        Assert.Equal("Added", item.AddLabel);
    }

    [Fact]
    public void OpeningStateTemporarilyDisablesAddButton()
    {
        var result = new AudibleSearchResult(
            "B012345678", "Example audiobook", "Example author", "", "", "", "", "1h", inMembership: false);
        var item = new AudibleSearchItem(result, isAdded: false) { IsAdding = true };

        Assert.False(item.CanAdd);
        Assert.Equal("Opening…", item.AddLabel);
    }
}
