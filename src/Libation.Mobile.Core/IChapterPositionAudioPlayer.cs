namespace Libation.Mobile.Core;

/// <summary>Optional capability for forwarding chapter boundaries to native media controls.</summary>
public interface IChapterPositionAudioPlayer
{
    void SetChapterPositions(IEnumerable<long> chapterStartPositionsMilliseconds);

    /// <summary>Forwards chapter boundaries and display names to native media controls when supported.</summary>
    void SetChapterMetadata(IEnumerable<AudiobookChapter> chapters)
        => SetChapterPositions(chapters.Select(chapter => chapter.StartPositionMilliseconds));
}
