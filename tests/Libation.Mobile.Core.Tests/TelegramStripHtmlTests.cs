using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class TelegramStripHtmlTests
{
    [Fact] public void RemovesParagraphTags() => Assert.Equal("In 48 Laws, power.", TelegramUploadCaption.StripHtml("<p>In 48 Laws, power.</p>"));
    [Fact] public void RemovesTagAfterDanda() => Assert.Equal("वाक्य।", TelegramUploadCaption.StripHtml("<p>वाक्य।</p> <p>"));
    [Fact] public void DecodesEntities() => Assert.Equal("Tom & Jerry", TelegramUploadCaption.StripHtml("Tom &amp; Jerry"));
}
