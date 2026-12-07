namespace Libation.Mobile.UI.ViewModels;

/// <summary>One line of the chapter list.</summary>
public sealed record ChapterRow(int Number, string Title, string StartTimeLabel, long StartPositionMilliseconds);
