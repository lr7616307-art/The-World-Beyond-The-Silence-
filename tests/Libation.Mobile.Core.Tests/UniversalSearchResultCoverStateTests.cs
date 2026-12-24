using Libation.Mobile.UI.ViewModels;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class UniversalSearchResultCoverStateTests
{
    [Fact]
    public void MissingCover_UsesDefaultPlaceholderState()
    {
        var result = Create(coverUrl: string.Empty);

        Assert.True(result.HasNoCover);
        Assert.False(result.HasCover);
        Assert.False(result.IsCoverLoading);
        Assert.False(result.HasCoverFailed);
    }

    [Fact]
    public void SuppliedCover_StartsInLoadingState()
    {
        var result = Create(coverUrl: "https://example.org/cover.jpg");

        Assert.True(result.IsCoverLoading);
        Assert.False(result.HasNoCover);
        Assert.False(result.HasCoverFailed);
    }

    [Fact]
    public void SuccessfulCoverPath_ReplacesLoadingStatePermanently()
    {
        var result = Create(coverUrl: "https://example.org/cover.jpg");

        result.CoverPath = "/cache/cover.jpg";

        Assert.True(result.HasCover);
        Assert.False(result.IsCoverLoading);
        Assert.False(result.HasNoCover);
        Assert.False(result.HasCoverFailed);
    }

    [Fact]
    public void FailedCoverRetrieval_UsesPermanentFailureState()
    {
        var result = Create(coverUrl: "https://example.org/cover.jpg");

        result.FailCoverLoad();

        Assert.True(result.HasCoverFailed);
        Assert.False(result.IsCoverLoading);
        Assert.False(result.HasNoCover);
        Assert.False(result.HasCover);
    }

    private static UniversalSearchResult Create(string coverUrl)
        => new("LibriVox", "book-1", "Example", "Author", string.Empty, "1h", "MP3", "English",
            coverUrl, providerPayload: null);
}
