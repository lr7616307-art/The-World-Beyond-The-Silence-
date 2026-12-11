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
        Assert.Equal(inMembership switch { true => "Included in membership", false => "Buy", _ => string.Empty }, item.AvailabilityNote);
    }

    [Fact]
    public void TitleAlreadyInVorathLibrary_RemainsMarkedAddedAndCannotBeOpenedAgain()
    {
        var result = new AudibleSearchResult(
            "B012345678", "Example audiobook", "Example author", "", "", "", "", "1h", false);
        var item = new AudibleSearchItem(result, isAdded: true);

        Assert.False(item.CanAdd);
        Assert.Equal("Added", item.AddLabel);
        Assert.Equal("Owned", item.AvailabilityNote);
    }

    [Fact]
    public void OpeningStateTemporarilyDisablesAddButton()
    {
        var result = new AudibleSearchResult(
            "B012345678", "Example audiobook", "Example author", "", "", "", "", "1h", false);
        var item = new AudibleSearchItem(result, isAdded: false) { IsAdding = true };

        Assert.False(item.CanAdd);
        Assert.Equal("Opening…", item.AddLabel);
    }

    [Theory]
    [InlineData("The Example Series", true, "English", "Series: The Example Series, Podcast, Language: English")]
    [InlineData("", true, "English", "Series: N/A, Podcast, Language: English")]
    [InlineData("The Example Series", false, "English", "Series: The Example Series, Language: English")]
    [InlineData("", false, "", "Series: N/A, Language: N/A")]
    public void DetailLineKeepsSeriesPodcastAndLanguageTogether(string series, bool podcast, string language, string expected)
        => Assert.Equal(expected, AudibleSearchItem.DetailLineFor(series, podcast, language));
}
