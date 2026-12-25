using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using Libation.Mobile.UI.ViewModels;

namespace Libation.Mobile.UI.Views;

/// <summary>
/// Renders the account card: avatar with the marketplace, connection state, library summary,
/// and the add or sign-out action.
/// </summary>
internal static class AudibleSignInPanel
{
    public static Control Create(
        AudibleSignInViewModel viewModel,
        Action addAccount)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(addAccount);

        static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));

        var badge = new TextBlock
        {
            FontSize = 24,
            FontWeight = FontWeight.Bold,
            Foreground = Brushes.White,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        badge.Bind(TextBlock.TextProperty, new Binding(nameof(viewModel.AccountBadge)));

        var avatar = new Border
        {
            Width = 72,
            Height = 72,
            CornerRadius = new CornerRadius(36),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop { Color = Color.Parse("#8B5CF6"), Offset = 0 }, new GradientStop { Color = Color.Parse("#4C2F8F"), Offset = 1 } }
            },
            Child = badge
        };

        var name = new TextBlock { FontSize = 22, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap };
        name.Bind(TextBlock.TextProperty, new Binding(nameof(viewModel.AccountDisplayName)));

        var connection = new TextBlock { FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Brush("#7EE0A3") };
        connection.Bind(TextBlock.TextProperty, new Binding(nameof(viewModel.ConnectionStatusLabel)));

        var marketplace = new TextBlock { FontSize = 13, Opacity = 0.85, TextWrapping = TextWrapping.Wrap };
        marketplace.Bind(TextBlock.TextProperty, new Binding(nameof(viewModel.MarketplaceLabel)));

        var accountId = new TextBlock { FontSize = 12, Opacity = 0.7 };
        accountId.Bind(TextBlock.TextProperty, new Binding(nameof(viewModel.AccountIdLabel)));

        var count = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold };
        count.Bind(TextBlock.TextProperty, new Binding(nameof(viewModel.SyncedAudiobookCountLabel)));

        var lastSync = new TextBlock { FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        lastSync.Bind(TextBlock.TextProperty, new Binding(nameof(viewModel.LastLibrarySyncLabel)));

        var details = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new Border { Height = 1, Background = Brush("#40324F"), Margin = new Thickness(0, 4) },
                marketplace, accountId, count, lastSync
            }
        };
        details.Bind(StackPanel.IsVisibleProperty, new Binding(nameof(viewModel.HasConnectedAccount)));

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 16,
            Children =
            {
                avatar,
                new StackPanel
                {
                    [Grid.ColumnProperty] = 1,
                    Spacing = 4,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    Children = { name, connection }
                }
            }
        };

        var card = new Border
        {
            CornerRadius = new CornerRadius(24),
            Padding = new Thickness(22),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop { Color = Color.Parse("#2A1F45"), Offset = 0 }, new GradientStop { Color = Color.Parse("#171321"), Offset = 1 } }
            },
            BorderBrush = Brush("#69568D"),
            BorderThickness = new Thickness(1),
            Child = new StackPanel { Spacing = 12 }
        };

        var add = new Button
        {
            Content = "Add your Audible account",
            MinHeight = 56,
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            CornerRadius = new CornerRadius(16),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Background = Brush("#8B5CF6"),
            Foreground = Brushes.White
        };
        add.Bind(Button.IsEnabledProperty, new Binding(nameof(viewModel.CanAddAccount)));
        add.Bind(Button.IsVisibleProperty, new Binding(nameof(viewModel.NoAccountConnected)));
        add.Click += (_, _) => addAccount();

        var refreshRegistration = new Button
        {
            Content = "Refresh Android registration",
            MinHeight = 46,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Background = Brush("#174B55")
        };
        refreshRegistration.Bind(Button.IsVisibleProperty,
            new Binding(nameof(viewModel.RequiresAndroidRegistrationRefresh)));
        refreshRegistration.Bind(Button.IsEnabledProperty,
            new Binding(nameof(viewModel.CanRefreshAndroidRegistration)));
        refreshRegistration.Click += async (_, _) => await viewModel.BeginSignInAsync();

        var refreshRegistrationNote = new TextBlock
        {
            Text = "Use this once when VØRATH reports an outdated Audible device profile. It refreshes the account registration; it is not an approval request for each audiobook.",
            FontSize = 11,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap
        };
        refreshRegistrationNote.Bind(TextBlock.IsVisibleProperty,
            new Binding(nameof(viewModel.RequiresAndroidRegistrationRefresh)));

        var detailMarketplace = new TextBlock { FontSize = 13, Opacity = 0.85, TextWrapping = TextWrapping.Wrap };
        detailMarketplace.Bind(TextBlock.TextProperty, new Binding(nameof(viewModel.MarketplaceLabel)));
        var detailAccountId = new TextBlock { FontSize = 12, Opacity = 0.7 };
        detailAccountId.Bind(TextBlock.TextProperty, new Binding(nameof(viewModel.AccountIdLabel)));
        var detailCount = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold };
        detailCount.Bind(TextBlock.TextProperty, new Binding(nameof(viewModel.SyncedAudiobookCountLabel)));
        var detailLastSync = new TextBlock { FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        detailLastSync.Bind(TextBlock.TextProperty, new Binding(nameof(viewModel.LastLibrarySyncLabel)));
        var detailContent = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Audible account details", FontSize = 17, FontWeight = FontWeight.Bold },
                new TextBlock { Text = "Marketplace", FontSize = 11, Opacity = 0.65 },
                detailMarketplace,
                new TextBlock { Text = "Account identifier", FontSize = 11, Opacity = 0.65 },
                detailAccountId,
                new TextBlock { Text = "Library", FontSize = 11, Opacity = 0.65 },
                detailCount,
                detailLastSync
            }
        };
        var detailPanel = new Border
        {
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(14),
            Background = Brush("#0B0A12"),
            BorderBrush = Brush("#302840"),
            BorderThickness = new Thickness(1),
            IsVisible = false,
            Child = detailContent
        };
        detailPanel.Bind(Border.IsVisibleProperty, new Binding(nameof(viewModel.HasConnectedAccount)) { Mode = BindingMode.OneWay });
        detailPanel.IsVisible = false;
        var detailButton = new Button
        {
            Content = "View account details",
            MinHeight = 44,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Background = Brushes.Transparent,
            BorderBrush = Brush("#51416B"),
            BorderThickness = new Thickness(1)
        };
        detailButton.Bind(Button.IsVisibleProperty, new Binding(nameof(viewModel.HasConnectedAccount)));
        detailButton.Click += (_, _) => detailPanel.IsVisible = !detailPanel.IsVisible;

        var disconnect = new Button
        {
            Content = "Sign out of this account",
            MinHeight = 52,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            CornerRadius = new CornerRadius(16),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Background = Brushes.Transparent,
            BorderBrush = Brush("#B04A5A"),
            BorderThickness = new Thickness(1),
            Foreground = Brush("#F2A0AA")
        };
        disconnect.Bind(Button.IsEnabledProperty, new Binding(nameof(viewModel.CanBegin)));
        disconnect.Bind(Button.IsVisibleProperty, new Binding(nameof(viewModel.HasConnectedAccount)));
        disconnect.Click += async (_, _) => await viewModel.DisconnectAsync();

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8 };
        status.Bind(TextBlock.TextProperty, new Binding(nameof(viewModel.Status)));

        ((StackPanel)card.Child!).Children.Add(header);
        ((StackPanel)card.Child!).Children.Add(details);
        ((StackPanel)card.Child!).Children.Add(disconnect);
        status.Bind(TextBlock.IsVisibleProperty, new Binding(nameof(viewModel.NoAccountConnected)));

        var panel = new Border
        {
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            Child = new StackPanel
            {
                Spacing = 12,
                Children = { card, detailButton, detailPanel, add, refreshRegistration, refreshRegistrationNote, status }
            },
            DataContext = viewModel
        };

        _ = viewModel.LoadStatusAsync();
        return panel;
    }
}
