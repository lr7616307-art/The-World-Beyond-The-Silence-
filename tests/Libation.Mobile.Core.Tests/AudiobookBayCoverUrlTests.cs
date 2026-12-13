using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class AudiobookBayCoverUrlTests
{
    [Fact] public void AmazonImageIsAccepted() => Assert.True(AudiobookBayAccountService.IsDirectCoverImageUrl("https://m.media-amazon.com/images/W/BW_MEDIAX_AVIF_MEASUREMENT_1306696-T4/images/I/81-I82QU3-L._SL1500_.jpg"));
    [Fact] public void PageLinkIsRejected() => Assert.False(AudiobookBayAccountService.IsDirectCoverImageUrl("https://audiobookbay.lu/ddeaatr"));
    [Fact] public void AdBannerIsRejected() => Assert.False(AudiobookBayAccountService.IsDirectCoverImageUrl("https://ads.example.com/usenet/banner.jpg"));
    [Fact] public void PlainJpgIsAccepted() => Assert.True(AudiobookBayAccountService.IsDirectCoverImageUrl("https://audiobookbay.lu/images/book.jpg"));
}
