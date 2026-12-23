using System.Text.Json;
using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class TelegramFormattedTextTests
{
    [Fact]
    public void ParsesTextAndKeepsBoldAndTextUrlEntities()
    {
        using var document = JsonDocument.Parse("""
        {
          "@type": "formattedText",
          "text": "Read this guide",
          "entities": [
            { "@type": "textEntity", "offset": 0, "length": 4, "type": { "@type": "textEntityTypeBold" } },
            { "@type": "textEntity", "offset": 5, "length": 10, "type": { "@type": "textEntityTypeTextUrl", "url": "https://example.com/guide" } }
          ]
        }
        """);

        var result = TelegramFormattedTextParser.Parse(document.RootElement);

        Assert.Equal("Read this guide", result.Text);
        Assert.Equal(2, result.Entities.Count);
        Assert.Equal("textEntityTypeBold", result.Entities[0].Type);
        Assert.Equal((0, 4), (result.Entities[0].Offset, result.Entities[0].Length));
        Assert.Equal("textEntityTypeTextUrl", result.Entities[1].Type);
        Assert.Equal("https://example.com/guide", result.Entities[1].Argument);
    }

    [Fact]
    public void SortsEntitiesAndDropsRangesOutsideUtf16TextLength()
    {
        using var document = JsonDocument.Parse("""
        {
          "text": "A😀B",
          "entities": [
            { "offset": 3, "length": 1, "type": { "@type": "textEntityTypeBold" } },
            { "offset": 1, "length": 2, "type": { "@type": "textEntityTypeItalic" } },
            { "offset": 4, "length": 1, "type": { "@type": "textEntityTypeUnderline" } },
            { "offset": 0, "length": 0, "type": { "@type": "textEntityTypeBold" } }
          ]
        }
        """);

        var result = TelegramFormattedTextParser.Parse(document.RootElement);

        Assert.Equal(2, result.Entities.Count);
        Assert.Equal(1, result.Entities[0].Offset);
        Assert.Equal(2, result.Entities[0].Length);
        Assert.Equal(3, result.Entities[1].Offset);
        Assert.Equal(1, result.Entities[1].Length);
    }

    [Fact]
    public void MissingFormattedTextReturnsAnEmptyResult()
    {
        using var document = JsonDocument.Parse("null");

        var result = TelegramFormattedTextParser.Parse(document.RootElement);

        Assert.Equal(string.Empty, result.Text);
        Assert.Empty(result.Entities);
    }

    [Fact]
    public void PreservesMentionNameAndPreCodeArguments()
    {
        using var document = JsonDocument.Parse("""
        {
          "text": "Alice\ncode",
          "entities": [
            { "offset": 0, "length": 5, "type": { "@type": "textEntityTypeMentionName", "user_id": "987654321" } },
            { "offset": 6, "length": 4, "type": { "@type": "textEntityTypePreCode", "language": "csharp" } }
          ]
        }
        """);

        var result = TelegramFormattedTextParser.Parse(document.RootElement);

        Assert.Equal("987654321", result.Entities[0].Argument);
        Assert.Equal("csharp", result.Entities[1].Argument);
    }
}
