using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class ChapterImportRulesTests
{
    private static readonly AudiobookChapter[] Chapters = [new("One", 0), new("Two", 600_000), new("Three", 1_200_000)];

    [Theory]
    [InlineData(3_600_000, 3_600_000, true)]
    [InlineData(3_600_000, 3_480_000, true)]   // file 120 s longer: allowed
    [InlineData(3_480_000, 3_600_000, true)]   // file 120 s shorter: allowed
    [InlineData(3_601_000, 3_480_000, false)]  // 121 s: refused
    [InlineData(3_479_000, 3_600_000, false)]
    [InlineData(4_200_000, 3_600_000, false)]  // 10 min
    public void ToleranceIsTwoMinutes(long local, long audible, bool allowed)
        => Assert.Equal(allowed, ChapterImportRules.Evaluate(Chapters, audible, local).Allowed);

    [Fact]
    public void RefusalExplainsTheDifference()
    {
        var decision = ChapterImportRules.Evaluate(Chapters, 3_600_000, 4_260_000);
        Assert.False(decision.Allowed);
        Assert.Contains("11 min longer", decision.Message);
        Assert.Empty(decision.Chapters);
    }

    [Fact]
    public void EmptyChapterListIsRefused()
        => Assert.False(ChapterImportRules.Evaluate([], 3_600_000, 3_600_000).Allowed);

    [Fact]
    public void UnknownLengthsAreRefused()
    {
        Assert.False(ChapterImportRules.Evaluate(Chapters, 0, 3_600_000).Allowed);
        Assert.False(ChapterImportRules.Evaluate(Chapters, 3_600_000, 0).Allowed);
    }

    [Fact]
    public void ChapterAfterTheEndOfTheFileIsRefused()
        => Assert.False(ChapterImportRules.Evaluate([new("A", 0), new("B", 3_650_000)], 3_600_000, 3_600_000).Allowed);
}
