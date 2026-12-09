using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class TelegramUploadCaptionTests
{
    private static TelegramUploadRequest Request(string about) =>
        new("Dune", "Frank Herbert", "Scott Brick", "21h 2m", "512 MB", about, null, ["a.mp3"]);

    [Fact]
    public void Caption_ListsDetailsThenQuotesTheAbout()
    {
        var caption = TelegramUploadCaption.Build(Request("A desert planet."));
        Assert.StartsWith("📖 Dune", caption.Text);
        Assert.Contains("Narrator: Scott Brick", caption.Text);
        Assert.Contains("Size: 512 MB", caption.Text);
        Assert.Equal("A desert planet.", caption.Text.Substring(caption.QuoteOffset, caption.QuoteLength));
    }

    [Fact]
    public void Caption_TruncatesLongAboutToTheLimit()
    {
        var caption = TelegramUploadCaption.Build(Request(new string('x', 5000)));
        Assert.True(caption.Text.Length <= TelegramUploadCaption.MaxLength);
        Assert.EndsWith("…", caption.Text);
        Assert.Equal(caption.Text.Length, caption.QuoteOffset + caption.QuoteLength);
    }

    [Fact]
    public void Caption_WithoutAboutHasNoQuote()
    {
        var caption = TelegramUploadCaption.Build(Request("  "));
        Assert.Equal(0, caption.QuoteLength);
    }
}
