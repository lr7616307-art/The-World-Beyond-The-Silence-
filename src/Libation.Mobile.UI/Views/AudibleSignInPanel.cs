using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Libation.Mobile.UI.ViewModels;

namespace Libation.Mobile.UI.Views;

/// <summary>
/// Compact Audible overview card and the dedicated Audible account details page.
/// The sign-in view model and its authentication pipeline remain the single source of truth.
/// </summary>
internal static class AudibleSignInPanel
{
    private static IBrush Brush(string color) => new SolidColorBrush(ThemeMap.Color(color));

    private static Control Icon(string geometry, double size = 20)
        => new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(geometry),
            Width = size,
            Height = size,
            Stretch = Avalonia.Media.Stretch.Uniform,
            Stroke = Brush("#D7C5EA"),
            Fill = Brushes.Transparent,
            StrokeThickness = 1.7,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };

    private static TextBlock BoundText(AudibleSignInViewModel viewModel, string property,
        double size, FontWeight weight = FontWeight.Normal, string? foreground = null)
    {
        var text = new TextBlock
        {
            FontSize = size,
            FontWeight = weight,
            TextWrapping = TextWrapping.Wrap,
            Foreground = foreground is null ? ThemeMap.Brush("#FFFFFF") : Brush(foreground)
        };
        text.Bind(TextBlock.TextProperty, new Binding(property) { Source = viewModel });
        return text;
    }

    private static Control CreateLogo(double size)
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://Libation.Mobile.UI/Assets/VorathAudibleIcon.png"));
            return new Image { Source = new Bitmap(stream), Width = size, Height = size, Stretch = Avalonia.Media.Stretch.Uniform };
        }
        catch
        {
            return new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(size / 2),
                Background = Brush("#3A2107"),
                Child = new TextBlock
                {
                    Text = "A",
                    FontSize = size * 0.58,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brush("#FF9900"),
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                }
            };
        }
    }

    private static Avalonia.Controls.Shapes.Path FactIcon(string data, int row) => new()
    {
        [Grid.RowProperty] = row,
        Width = 20,
        Height = 20,
        Stretch = Stretch.Uniform,
        Data = Geometry.Parse(data),
        Stroke = Brush("#E8DDF6"),
        StrokeThickness = 1.7,
        StrokeLineCap = PenLineCap.Round,
        StrokeJoin = PenLineJoin.Round,
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
    };

    private static StackPanel LogOutContent() => new()
    {
        Orientation = Avalonia.Layout.Orientation.Horizontal,
        Spacing = 10,
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        Children =
        {
            new Avalonia.Controls.Shapes.Path { Width = 20, Height = 20, Stretch = Stretch.Uniform, Data = Geometry.Parse("M 9,4 H 5 V 20 H 9 M 16,8 L 20,12 L 16,16 M 20,12 H 9"),
                Stroke = Brush("#FF7886"), StrokeThickness = 2, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round },
            new TextBlock { Text = "Log Out", FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Brush("#FF7886"), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }
        }
    };

    private static Border StatusBadge(AudibleSignInViewModel viewModel)
    {
        var label = BoundText(viewModel, nameof(viewModel.ConnectionStatusLabel), 11, FontWeight.SemiBold, "#8EE3A8");
        return new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(10, 5),
            Background = Brush("#173A28"),
            Child = label,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
    }

    /// <summary>Overview card matching the reference: concise, tappable, and without inline details.</summary>
    public static Control Create(AudibleSignInViewModel viewModel, Action openDetails, Action connect)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(openDetails);
        ArgumentNullException.ThrowIfNull(connect);

        var title = BoundText(viewModel, nameof(viewModel.AccountDisplayName), 18, FontWeight.Bold);
        var marketplace = BoundText(viewModel, nameof(viewModel.MarketplaceValueLabel), 12, foreground: "#D3C4E8");
        var count = BoundText(viewModel, nameof(viewModel.LibraryCountValueLabel), 13, FontWeight.SemiBold);
        var lastSync = BoundText(viewModel, nameof(viewModel.LastSyncValueLabel), 12, foreground: "#D3C4E8");

        var top = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("54,*,Auto,Auto"),
            ColumnSpacing = 10,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        top.Children.Add(CreateLogo(50));
        top.Children.Add(new StackPanel
        {
            [Grid.ColumnProperty] = 1,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Spacing = 3,
            Children = { title, marketplace }
        });
        top.Children.Add(new Border
        {
            [Grid.ColumnProperty] = 2,
            Child = StatusBadge(viewModel),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        });
        top.Children.Add(new TextBlock
        {
            [Grid.ColumnProperty] = 3,
            Text = "›",
            FontSize = 28,
            Foreground = Brush("#E9DDF6"),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 0, 0)
        });

        var facts = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("26,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            RowSpacing = 10,
            ColumnSpacing = 8,
            Margin = new Thickness(0, 12, 0, 0)
        };
        facts.Children.Add(FactIcon("M 4,5 H 20 M 4,10 H 20 M 4,15 H 20 M 4,20 H 14", 0));
        facts.Children.Add(new Border { [Grid.ColumnProperty] = 1, [Grid.RowProperty] = 0, Child = count, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        facts.Children.Add(FactIcon("M 20,12 A 8,8 0 1 1 17.7,6.3 M 20,3 V 8 H 15", 1));
        facts.Children.Add(new Border { [Grid.ColumnProperty] = 1, [Grid.RowProperty] = 1, Child = lastSync, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });

        var card = new Border
        {
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(14, 15),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop { Color = Color.Parse(ThemeMap.Map("#171021")), Offset = 0 },
                    new GradientStop { Color = Color.Parse(ThemeMap.Map("#0D0A14")), Offset = 1 }
                }
            },
            BorderBrush = Brush("#5B3B78"),
            BorderThickness = new Thickness(1),
            Child = new StackPanel { Spacing = 0, Children = { top, new Border { Height = 1, Background = Brush("#3D2D4C"), Margin = new Thickness(0, 12, 0, 0) }, facts } }
        };
        var button = new Button
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            Content = card,
            DataContext = viewModel
        };
        button.Click += (_, _) =>
        {
            if (viewModel.HasConnectedAccount) openDetails();
            else connect();
        };
        return button;
    }

    /// <summary>Dedicated details view; all values are bound to the live Audible account state.</summary>
    public static Control CreateDetailsPage(
        AudibleSignInViewModel viewModel,
        Action back,
        Func<Task> syncLibrary,
        Func<Task> disconnect)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(back);
        ArgumentNullException.ThrowIfNull(syncLibrary);
        ArgumentNullException.ThrowIfNull(disconnect);

        static Border Row(string geometry, string heading, Control value)
        {
            var icon = Icon(geometry, 21);
            var content = new StackPanel
            {
                Spacing = 2,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = heading, FontSize = 11, Foreground = Brush("#BBAFC8") },
                    value
                }
            };
            return new Border
            {
                Padding = new Thickness(12, 11),
                BorderBrush = Brush("#33263F"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("34,*"),
                    ColumnSpacing = 10,
                    Children =
                    {
                        icon,
                        new StackPanel { [Grid.ColumnProperty] = 1, Children = { content } }
                    }
                }
            };
        }

        var backButton = new Button
        {
            Content = "‹",
            Width = 42,
            Height = 42,
            MinWidth = 42,
            MinHeight = 42,
            FontSize = 32,
            Padding = new Thickness(0, 0, 0, 5),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = ThemeMap.Brush("#FFFFFF")
        };
        backButton.Click += (_, _) => back();

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 10,
            Children =
            {
                backButton,
                new TextBlock
                {
                    [Grid.ColumnProperty] = 1,
                    Text = "Audible",
                    FontSize = 24,
                    FontWeight = FontWeight.Bold,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                }
            }
        };

        var hero = new Border
        {
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(16),
            BorderBrush = Brush("#6B431D"),
            BorderThickness = new Thickness(1),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop { Color = Color.Parse(ThemeMap.Map("#21150C")), Offset = 0 },
                    new GradientStop { Color = Color.Parse(ThemeMap.Map("#0E0A12")), Offset = 1 }
                }
            },
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("64,*,Auto"),
                ColumnSpacing = 12,
                Children =
                {
                    new Avalonia.Controls.Shapes.Path
                    {
                        [Grid.ColumnSpanProperty] = 3,
                        Data = Geometry.Parse("M 0,62 C 55,8 110,78 170,42 S 260,18 320,58"),
                        Stroke = Brush("#E18A2E"),
                        StrokeThickness = 2.2,
                        Opacity = 0.42,
                        Stretch = Avalonia.Media.Stretch.Fill,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom,
                        Height = 74
                    },
                    CreateLogo(60),
                    new StackPanel
                    {
                        [Grid.ColumnProperty] = 1,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                        Spacing = 5,
                        Children =
                        {
                            new TextBlock { Text = "Audible", FontSize = 20, FontWeight = FontWeight.Bold },
                            StatusBadge(viewModel),
                            BoundText(viewModel, nameof(viewModel.MarketplaceValueLabel), 12, foreground: "#D8C3A8")
                        }
                    }
                }
            }
        };

        var tokenDetails = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Children =
            {
                new StackPanel
                {
                    [Grid.ColumnProperty] = 0,
                    Spacing = 2,
                    Children =
                    {
                        BoundText(viewModel, nameof(viewModel.AccessTokenStatusLabel), 14, FontWeight.SemiBold, "#62DF83"),
                        BoundText(viewModel, nameof(viewModel.AccessTokenExpiresLabel), 11, foreground: "#D8CFE3"),
                        BoundText(viewModel, nameof(viewModel.AccessTokenRemainingLabel), 11, foreground: "#D8CFE3")
                    }
                }
            }
        };
        var refreshToken = new Button
        {
            [Grid.ColumnProperty] = 1,
            Content = Icon("M 20,7 A 9,9 0 1 0 21,13 M 20,3 V 8 H 15", 20),
            Width = 36,
            Height = 36,
            MinWidth = 36,
            MinHeight = 36,
            Padding = new Thickness(6),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        refreshToken.Bind(Button.IsEnabledProperty, new Binding(nameof(viewModel.CanBegin)) { Source = viewModel });
        refreshToken.Click += async (_, _) => await viewModel.RefreshAccessTokenAsync();
        tokenDetails.Children.Add(refreshToken);

        var details = new Border
        {
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(2),
            Background = Brush("#0D0A14"),
            BorderBrush = Brush("#4A315F"),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 0,
                Children =
                {
                    Row("M 3,5 H 21 V 19 H 3 Z M 7,9 H 17 M 7,13 H 13", "Account ID", BoundText(viewModel, nameof(viewModel.AccountIdLabel), 13)),
                    Row("M 12,2 A 10,10 0 1 0 12,22 A 10,10 0 0 0 12,2 Z M 2,12 H 22 M 12,2 C 7,6 7,18 12,22 M 12,2 C 17,6 17,18 12,22", "Marketplace", BoundText(viewModel, nameof(viewModel.MarketplaceValueLabel), 14)),
                    Row("M 12,22 C 12,22 4,13 4,9 A 8,8 0 1 1 20,9 C 20,13 12,22 12,22 Z M 12,12 A 3,3 0 1 0 12,6 A 3,3 0 0 0 12,12 Z", "Region", BoundText(viewModel, nameof(viewModel.MarketplaceRegionLabel), 14)),
                    Row("M 3,4 H 9 C 11,4 12,5 12,7 V 20 C 12,18 10,17 8,17 H 3 Z M 21,4 H 15 C 13,4 12,5 12,7 V 20 C 12,18 14,17 16,17 H 21 Z", "Library", BoundText(viewModel, nameof(viewModel.LibraryCountValueLabel), 15, FontWeight.SemiBold)),
                    Row("M 20,7 A 9,9 0 1 0 21,13 M 20,3 V 8 H 15", "Last Synced", BoundText(viewModel, nameof(viewModel.LastSyncValueLabel), 13))
                }
            }
        };

        var sync = new Button
        {
            Content = "↻   Sync Library",
            MinHeight = 52,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            CornerRadius = new CornerRadius(14),
            Background = Brush("#21122D"),
            BorderBrush = Brush("#B85CFF"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };
        sync.Bind(Button.IsEnabledProperty, new Binding(nameof(viewModel.CanSyncLibrary)) { Source = viewModel });
        sync.Click += async (_, _) => await syncLibrary();

        var signOut = new Button
        {
            Content = LogOutContent(),
            MinHeight = 52,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            CornerRadius = new CornerRadius(14),
            Background = Brushes.Transparent,
            BorderBrush = Brush("#E24C63"),
            BorderThickness = new Thickness(1),
            Foreground = Brush("#FF7886"),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };
        signOut.Bind(Button.IsEnabledProperty, new Binding(nameof(viewModel.CanBegin)) { Source = viewModel });
        signOut.Click += async (_, _) => await disconnect();

        var refreshRegistration = new Button
        {
            Content = "Refresh Android registration",
            MinHeight = 44,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        };
        refreshRegistration.Bind(Button.IsVisibleProperty,
            new Binding(nameof(viewModel.RequiresAndroidRegistrationRefresh)) { Source = viewModel });
        refreshRegistration.Bind(Button.IsEnabledProperty,
            new Binding(nameof(viewModel.CanRefreshAndroidRegistration)) { Source = viewModel });
        refreshRegistration.Click += async (_, _) => await viewModel.BeginSignInAsync();

        var refreshNote = new TextBlock
        {
            Text = "Use this when VØRATH reports an outdated Audible device profile.",
            FontSize = 11,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap
        };
        refreshNote.Bind(TextBlock.IsVisibleProperty,
            new Binding(nameof(viewModel.RequiresAndroidRegistrationRefresh)) { Source = viewModel });

        var status = BoundText(viewModel, nameof(viewModel.Status), 12, foreground: "#C7B5DC");

        return new StackPanel
        {
            Spacing = 14,
            DataContext = viewModel,
            Children =
            {
                header,
                hero,
                details,
                sync,
                signOut,
                refreshRegistration,
                refreshNote,
                status
            }
        };
    }
}
