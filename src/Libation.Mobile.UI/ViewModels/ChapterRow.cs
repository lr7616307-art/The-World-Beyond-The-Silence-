namespace Libation.Mobile.UI.ViewModels;

public sealed record ChapterRow(int Number, string Title, string StartTimeLabel, long StartPositionMilliseconds, bool IsSection = false)
{
    public bool IsNotSection => !IsSection;
    public Avalonia.Thickness RowMargin => IsSection ? new Avalonia.Thickness(0, 10, 0, 6) : new Avalonia.Thickness(14, 0, 0, 6);
    public Avalonia.Media.FontWeight TitleWeight => IsSection ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.SemiBold;
    public Avalonia.Media.IBrush RowBackground => Avalonia.Media.Brush.Parse(IsSection ? "#2B2240" : "#171321");
    public Avalonia.Thickness TitleMargin => IsSection ? new Avalonia.Thickness(0) : new Avalonia.Thickness(44, 0, 0, 0);
}
