using System.Windows;
using Microsoft.Win32;
using RDPDeck.Core.Models;
using RDPDeck.Services;
using RDPDeck.ViewModels;

namespace RDPDeck.Views;

public partial class SettingsDialog : Window
{
    private readonly MainViewModel _viewModel;
    private readonly ThemeManager _themeManager;

    public SettingsDialog(MainViewModel viewModel, ThemeManager themeManager)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));

        InitializeComponent();
        LoadFromPreferences();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _themeManager.ApplyWindowChrome(this);
    }

    private void LoadFromPreferences()
    {
        var prefs = _viewModel.Config.Preferences;
        ThemeCombo.SelectedValue = prefs.Theme;
        ViewModeCombo.SelectedValue = prefs.ViewMode;
        TileSizeCombo.SelectedValue = prefs.TileSize;
        SortByCombo.SelectedValue = prefs.SortBy;

        AutoDiscoverCheck.IsChecked = prefs.AutoDiscoverRdcHistory;
        MinimizeAfterLaunchCheck.IsChecked = prefs.MinimizeAfterLaunch;
        RememberBoundsCheck.IsChecked = prefs.RememberWindowBounds;
        MinimizeToTrayCheck.IsChecked = prefs.MinimizeToTray;
        LaunchAtSignInCheck.IsChecked = prefs.LaunchAtSignIn;

        ConfigPathText.Text = $"Config folder: {_viewModel.ConfigDirectory}";
        BackupPathText.Text = $"Local MRU backups folder: {_viewModel.RdcHistoryBackupDirectory}";
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var updated = _viewModel.Config.Preferences.Clone();
        if (ThemeCombo.SelectedValue is ThemePreference theme) updated.Theme = theme;
        if (ViewModeCombo.SelectedValue is ViewMode viewMode) updated.ViewMode = viewMode;
        if (TileSizeCombo.SelectedValue is TileSizePreference tileSize) updated.TileSize = tileSize;
        if (SortByCombo.SelectedValue is ConnectionSortBy sortBy) updated.SortBy = sortBy;

        updated.AutoDiscoverRdcHistory = AutoDiscoverCheck.IsChecked == true;
        updated.MinimizeAfterLaunch = MinimizeAfterLaunchCheck.IsChecked == true;
        updated.RememberWindowBounds = RememberBoundsCheck.IsChecked == true;
        updated.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        updated.LaunchAtSignIn = LaunchAtSignInCheck.IsChecked == true;

        var res = _viewModel.UpdatePreferences(updated);
        if (!res.Success)
        {
            MessageBox.Show(this, res.ErrorMessage ?? "Could not save settings.", "Settings Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        DialogResult = true;
        Close();
    }

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export Portable RDPDeck Configuration",
            Filter = "RDPDeck Configuration (*.json)|*.json",
            FileName = "rdpdeck-config.json",
            DefaultExt = ".json"
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var res = _viewModel.ExportConfigurationToFile(dialog.FileName);
        if (!res.Success)
        {
            MessageBox.Show(this, res.ErrorMessage ?? "Export failed.", "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        else
        {
            MessageBox.Show(
                this,
                "Configuration exported successfully.\n\nNo passwords or Windows credentials were included.",
                "Export Complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private void OnImportMergeClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select RDPDeck Configuration to Merge",
            Filter = "RDPDeck Configuration (*.json)|*.json|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var validated = _viewModel.ValidateConfigurationImportFile(dialog.FileName);
        if (!validated.IsValid || validated.Config is null)
        {
            MessageBox.Show(this, validated.ErrorMessage ?? "Invalid configuration file.", "Import Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var (summary, saveResult) = _viewModel.ApplyConfigurationMerge(validated.Config);
        var warnings = validated.Warnings.Count > 0
            ? "\n\nNotes:\n- " + string.Join("\n- ", validated.Warnings)
            : string.Empty;

        if (!saveResult.Success)
        {
            MessageBox.Show(
                this,
                $"Merged in memory ({summary.ConnectionsAdded} added, {summary.ConnectionsUpdated} updated, {summary.GroupsAdded} groups added), but configuration could not be saved to disk:\n{saveResult.ErrorMessage}{warnings}",
                "Merge Save Warning",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        MessageBox.Show(
            this,
            $"Merge complete:\n• {summary.ConnectionsAdded} connections added\n• {summary.ConnectionsUpdated} connections updated\n• {summary.GroupsAdded} groups added\n• {summary.CustomIconsAdded} custom icons added{warnings}",
            "Merge Complete",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void OnImportReplaceClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select RDPDeck Configuration to Replace Current Settings",
            Filter = "RDPDeck Configuration (*.json)|*.json|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var validated = _viewModel.ValidateConfigurationImportFile(dialog.FileName);
        if (!validated.IsValid || validated.Config is null)
        {
            MessageBox.Show(this, validated.ErrorMessage ?? "Invalid configuration file.", "Import Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"Replace your entire RDPDeck configuration with this file ({validated.Config.Connections.Count} connections, {validated.Config.Groups.Count} groups)?\n\nExisting RDPDeck connections, groups, and preferences will be overwritten. Windows RDC history and saved credentials will not be affected.",
            "Confirm Replace Configuration",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        var saveResult = _viewModel.ApplyConfigurationReplace(validated.Config);
        LoadFromPreferences();
        if (!saveResult.Success)
        {
            MessageBox.Show(
                this,
                $"Configuration was replaced in memory, but could not be saved to disk:\n{saveResult.ErrorMessage}",
                "Save Failed",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OnRestoreRdcHistoryClick(object sender, RoutedEventArgs e)
    {
        var dialog = new RestoreRdcHistoryDialog(_viewModel, _themeManager)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OnManageHiddenAndDeletedClick(object sender, RoutedEventArgs e)
    {
        var dialog = new HiddenConnectionsDialog(_viewModel, _themeManager)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OnRestoreDefaultsClick(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            this,
            "Restore default application preferences (theme, layout, sorting, behavior)?\n\nYour connections and groups will be preserved.",
            "Restore Default Settings",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        var saveResult = _viewModel.RestoreDefaultSettings();
        LoadFromPreferences();
        if (!saveResult.Success)
        {
            MessageBox.Show(
                this,
                $"Default settings were applied in memory, but could not be saved to disk:\n{saveResult.ErrorMessage}",
                "Save Failed",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }
}
