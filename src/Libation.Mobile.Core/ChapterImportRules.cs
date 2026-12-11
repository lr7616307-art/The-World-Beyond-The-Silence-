namespace Libation.Mobile.Core;

public sealed record ChapterImportDecision(bool Allowed, string Message, IReadOnlyList<AudiobookChapter> Chapters);

/// <summary>
/// Decides whether Audible's chapter list may be applied to a local audiobook.
/// Only when both durations agree within two minutes; otherwise nothing is imported.
/// </summary>
public static class ChapterImportRules
{
    public const long ToleranceMilliseconds = 120_000;

    public static ChapterImportDecision Evaluate(IReadOnlyList<AudiobookChapter>? audibleChapters, long audibleRuntimeMs, long localDurationMs)
    {
        if (localDurationMs <= 0)
            return Refuse("Not imported: the length of this audiobook file is unknown.");
        if (audibleRuntimeMs <= 0)
            return Refuse("Not imported: Audible did not give a length for this title.");
        var chapters = AudiobookChapterService.Normalize(audibleChapters);
        if (chapters.Count == 0)
            return Refuse("Not imported: Audible has no chapter list for this title.");
        var difference = localDurationMs - audibleRuntimeMs;
        if (Math.Abs(difference) > ToleranceMilliseconds)
        {
            var minutes = Math.Round(Math.Abs(difference) / 60000d);
            return Refuse($"Not imported: this audiobook is {minutes:0} min {(difference > 0 ? "longer" : "shorter")} than the Audible version.");
        }
        if (chapters[^1].StartPositionMilliseconds >= localDurationMs)
            return Refuse("Not imported: Audible's last chapter starts after the end of this file.");
        return new ChapterImportDecision(true, $"Imported {chapters.Count} chapters from Audible.", chapters);
    }

    private static ChapterImportDecision Refuse(string message) => new(false, message, []);

    /// <summary>Best known length of a local book: the sum of its tracks, else its stored length text (minute precision).</summary>
    public static long LocalDurationMs(Audiobook book)
    {
        if (book.DurationMilliseconds > 0) return book.DurationMilliseconds;
        if (book.Tracks.Count > 0)
        {
            var total = book.Tracks.Sum(t => t.SafeDuration);
            if (total > 0) return total;
        }
        var seconds = BookMatcher.ParseLengthSeconds(book.Length);
        // The text only has minute precision, so take the middle of that minute.
        return seconds is > 0 ? seconds.Value * 1000L + 30_000L : 0;
    }
}
