namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    private bool _homeGridView;
    public bool IsHomeGridView => _homeGridView;
    public bool IsHomeListView => !_homeGridView;
    public Avalonia.Media.IBrush HomeListButtonBackground => _homeGridView ? Avalonia.Media.Brushes.Transparent : new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(ThemeMap.Map("#7045B8")));
    public Avalonia.Media.IBrush HomeGridButtonBackground => _homeGridView ? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(ThemeMap.Map("#7045B8"))) : Avalonia.Media.Brushes.Transparent;

    public void SetHomeGridView(bool grid)
    {
        if (_homeGridView == grid) return;
        _homeGridView = grid;
        OnPropertyChanged(nameof(IsHomeGridView));
        OnPropertyChanged(nameof(IsHomeListView));
        OnPropertyChanged(nameof(HomeListButtonBackground));
        OnPropertyChanged(nameof(HomeGridButtonBackground));
    }
}
