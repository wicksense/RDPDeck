using System.Windows;
using RDPDeck.Services;
using RDPDeck.ViewModels;

namespace RDPDeck.Views;

public partial class HiddenConnectionsDialog : Window
{
    private readonly MainViewModel _viewModel;
    private readonly ThemeManager _themeManager;

    public HiddenConnectionsDialog(MainViewModel viewModel, ThemeManager themeManager)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));

        InitializeComponent();
        DataContext = _viewModel;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _themeManager.ApplyWindowChrome(this);
    }

    private void OnRestoreHiddenClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
        {
            _viewModel.RestoreHiddenConnection(id);
        }
    }

    private void OnRestoreAllHiddenClick(object sender, RoutedEventArgs e)
    {
        _viewModel.RestoreAllHiddenConnections();
    }

    private void OnRestoreDeletedClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string normalizedKey })
        {
            _viewModel.RestoreDeletedExclusion(normalizedKey);
        }
    }

    private void OnRestoreAllDeletedClick(object sender, RoutedEventArgs e)
    {
        _viewModel.RestoreAllDeletedExclusions();
    }
}
