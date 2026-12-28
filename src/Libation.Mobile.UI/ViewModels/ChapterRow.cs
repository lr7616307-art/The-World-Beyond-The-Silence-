namespace Libation.Mobile.UI.ViewModels;

public sealed record ChapterRow(int Number, string Title, string DurationLabel, long StartPositionMilliseconds, bool IsSection = false, bool IsCurrent = false)
{
    public Avalonia.Media.IBrush RowBorder => Avalonia.Media.Brush.Parse(IsCurrent ? ThemeMap.Map("#A68CFF") : ThemeMap.Map("#262338"));
    public Avalonia.Media.IBrush TitleBrush => Avalonia.Media.Brush.Parse(IsCurrent ? ThemeMap.Map("#C9B2FF") : ThemeMap.Map("#FFFFFF"));
    public Avalonia.Thickness RowBorderThickness => new(IsCurrent ? 2 : 1);
    public bool IsNotSection => !IsSection;
    public Avalonia.Thickness RowMargin => IsSection ? new Avalonia.Thickness(0, 10, 0, 6) : new Avalonia.Thickness(14, 0, 0, 6);
    public Avalonia.Media.FontWeight TitleWeight => IsSection ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.SemiBold;
    public Avalonia.Media.IBrush RowBackground => Avalonia.Media.Brush.Parse(IsSection ? ThemeMap.Map("#2B2240") : IsCurrent ? ThemeMap.Map("#2A2050") : ThemeMap.Map("#171321"));
    public Avalonia.Thickness TitleMargin => IsSection ? new Avalonia.Thickness(0) : new Avalonia.Thickness(44, 0, 0, 0);
}
