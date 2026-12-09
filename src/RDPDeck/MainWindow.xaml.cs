using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32;
using RDPDeck.Core.Models;
using RDPDeck.Services;
using RDPDeck.ViewModels;
using RDPDeck.Views;
using RDPDeck.Windows.Integration;

namespace RDPDeck;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly ThemeManager _themeManager;
    private WindowsTrayIcon? _trayIcon;
    private HwndSource? _hwndSource;
    private bool _allowExit;

    public MainWindow(MainViewModel viewModel, ThemeManager themeManager)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));

        InitializeComponent();
        DataContext = _viewModel;

        _viewModel.MinimizeRequested += OnMinimizeRequested;
        _viewModel.ConfirmDirectAssociatedLaunch = ConfirmDirectAssociatedRdpLaunch;
        RestoreWindowBounds();
    }

    private bool ConfirmDirectAssociatedRdpLaunch(ConnectionProfile profile, Core.RdpFiles.AssociatedRdpFileInspection inspection)
    {
        var lines = new List<string>
        {
            $"This connection delegates directly to an external .rdp file without sanitization:",
            $"File: {profile.RdpOptions.AssociatedRdpFilePath}"
        };

        if (!string.IsNullOrWhiteSpace(inspection.EffectiveAddress))
        {
            lines.Add($"File destination (full address): {inspection.EffectiveAddress}");
        }
        else if (!string.IsNullOrWhiteSpace(inspection.ErrorMessage))
        {
            lines.Add($"File inspection note: {inspection.ErrorMessage}");
        }

        var hashChanged = !string.IsNullOrWhiteSpace(profile.RdpOptions.AssociatedRdpFileSha256)
            && !string.IsNullOrWhiteSpace(inspection.ContentSha256Hex)
            && !string.Equals(profile.RdpOptions.AssociatedRdpFileSha256, inspection.ContentSha256Hex, StringComparison.OrdinalIgnoreCase);

        if (hashChanged)
        {
            lines.Add("WARNING: This .rdp file has changed on disk since it was associated with this profile.");
        }

        if (inspection.IsNetworkPath)
        {
            lines.Add("Note: This file is located on a network share (UNC path).");
        }

        if (inspection.SecurityOrRedirectionDirectives.Count > 0)
        {
            lines.Add("Directives that Windows RDC will apply directly: " +
                string.Join(", ", inspection.SecurityOrRedirectionDirectives.Take(6)));
        }

        lines.Add(string.Empty);
        lines.Add("Launch Microsoft Remote Desktop Connection with this .rdp file?");

        var answer = MessageBox.Show(
            this,
            string.Join(Environment.NewLine, lines),
            "Confirm Direct .rdp File Launch",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        return answer == MessageBoxResult.Yes;
    }

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        _themeManager.ApplyWindowChrome(this);

        var handle = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(handle);
        if (_hwndSource is not null)
        {
            _trayIcon = new WindowsTrayIcon(handle, "RDPDeck — Remote Desktop Connection Launcher");
            _trayIcon.OpenRequested += RestoreFromTray;
            _trayIcon.ExitRequested += ExitApplicationFromTray;
            _hwndSource.AddHook(WndProcHook);
        }
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        return _trayIcon?.HandleWindowMessage(msg, wParam, lParam, ref handled) ?? IntPtr.Zero;
    }

    private void OnMinimizeRequested()
    {
        WindowState = WindowState.Minimized;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _viewModel.Config.Preferences.MinimizeToTray && _trayIcon is not null)
        {
            _trayIcon.Show();
            Hide();
        }
    }

    private void RestoreFromTray()
    {
        Dispatcher.Invoke(() =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
            _trayIcon?.Hide();
        });
    }

    private void ExitApplicationFromTray()
    {
        Dispatcher.Invoke(() =>
        {
            _allowExit = true;
            _trayIcon?.Dispose();
            Close();
        });
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        _viewModel.SaveWindowBounds(
            bounds.Left,
            bounds.Top,
            bounds.Width,
            bounds.Height,
            WindowState == WindowState.Maximized);

        if (!_allowExit)
        {
            _trayIcon?.Dispose();
        }

        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProcHook);
            _hwndSource = null;
        }
    }

    private void RestoreWindowBounds()
    {
        var prefs = _viewModel.Config.Preferences;
        if (!prefs.RememberWindowBounds)
        {
            return;
        }

        if (prefs.WindowWidth is >= 680 and <= 7680 && prefs.WindowHeight is >= 460 and <= 4320)
        {
            Width = prefs.WindowWidth.Value;
            Height = prefs.WindowHeight.Value;
        }

        if (prefs.WindowLeft.HasValue && prefs.WindowTop.HasValue)
        {
            var virtualLeft = SystemParameters.VirtualScreenLeft;
            var virtualTop = SystemParameters.VirtualScreenTop;
            var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
            var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

            if (prefs.WindowLeft.Value >= virtualLeft - 100
                && prefs.WindowLeft.Value <= virtualRight - 100
                && prefs.WindowTop.Value >= virtualTop - 50
                && prefs.WindowTop.Value <= virtualBottom - 100)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = prefs.WindowLeft.Value;
                Top = prefs.WindowTop.Value;
            }
        }

        if (prefs.WindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OpenAddConnectionDialog();
            e.Handled = true;
        }
        else if (e.Key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None)
        {
            _viewModel.RefreshHistory();
            e.Handled = true;
        }
        else if (e.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OpenSettingsDialog();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && !string.IsNullOrEmpty(_viewModel.SearchQuery))
        {
            _viewModel.SearchQuery = string.Empty;
            e.Handled = true;
        }
    }

    private void OnAddConnectionClick(object sender, RoutedEventArgs e) => OpenAddConnectionDialog();

    private void OpenAddConnectionDialog()
    {
        var dialog = new ConnectionEditorDialog(_viewModel, existingProfile: null, _themeManager)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OpenEditConnectionDialog(ConnectionTileViewModel tile)
    {
        var dialog = new ConnectionEditorDialog(_viewModel, tile.Profile, _themeManager)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OnImportRdpClick(object sender, RoutedEventArgs e)
    {
        var openDialog = new OpenFileDialog
        {
            Title = "Import Remote Desktop (.rdp) File",
            Filter = "Remote Desktop Files (*.rdp)|*.rdp|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        if (openDialog.ShowDialog(this) != true)
        {
            return;
        }

        var parseResult = _viewModel.ParseRdpFileForImport(openDialog.FileName);
        if (!parseResult.IsValid || parseResult.Profile is null)
        {
            MessageBox.Show(
                this,
                parseResult.ErrorMessage ?? "The selected .rdp file could not be imported.",
                "Import .rdp Failed",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var reviewDialog = new ImportRdpReviewDialog(_viewModel, parseResult, _themeManager)
        {
            Owner = this
        };
        reviewDialog.ShowDialog();
    }

    private void OnManageGroupsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ManageGroupsDialog(_viewModel, _themeManager)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OnManageHiddenClick(object sender, RoutedEventArgs e)
    {
        var dialog = new HiddenConnectionsDialog(_viewModel, _themeManager)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e) => OpenSettingsDialog();

    private void OpenSettingsDialog()
    {
        var dialog = new SettingsDialog(_viewModel, _themeManager)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void OnTileFavoriteButtonClick(object sender, RoutedEventArgs e)
    {
        // Stop click event from also triggering the outer tile's Connect action
        e.Handled = true;
        if (sender is FrameworkElement { Tag: ConnectionTileViewModel tile })
        {
            _viewModel.ToggleFavorite(tile.Id);
        }
    }

    private void OnTileContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu)
        {
            return;
        }

        if ((menu.PlacementTarget as FrameworkElement)?.DataContext is ConnectionTileViewModel targetTile)
        {
            menu.DataContext = targetTile;
        }

        if (menu.DataContext is not ConnectionTileViewModel tile)
        {
            return;
        }

        var removeWinHistoryItem = menu.Items
            .OfType<MenuItem>()
            .FirstOrDefault(m => string.Equals(m.Tag as string, "RemoveWindowsHistoryItem", StringComparison.Ordinal));

        if (removeWinHistoryItem is not null)
        {
            var matchingMru = _viewModel.FindMatchingWindowsMruEntries(tile.Profile);
            removeWinHistoryItem.IsEnabled = matchingMru.Count > 0;
            removeWinHistoryItem.ToolTip = matchingMru.Count > 0
                ? $"Removes {matchingMru.Count} matching MRU entry(ies) from Windows Remote Desktop Connection history and removes this connection from RDPDeck."
                : "No matching entries currently exist in Windows Remote Desktop Connection MRU history.";
        }

        var moveRoot = menu.Items
            .OfType<MenuItem>()
            .FirstOrDefault(m => string.Equals(m.Tag as string, "MoveToGroupRoot", StringComparison.Ordinal));

        if (moveRoot is null)
        {
            return;
        }

        moveRoot.Items.Clear();

        var ungroupedItem = new MenuItem
        {
            Header = "(Ungrouped)",
            IsCheckable = true,
            IsChecked = string.IsNullOrEmpty(tile.GroupId)
        };
        ungroupedItem.Click += (_, _) => _viewModel.MoveConnectionToGroup(tile.Id, null);
        moveRoot.Items.Add(ungroupedItem);

        if (_viewModel.Groups.Count > 0)
        {
            moveRoot.Items.Add(new Separator());
            foreach (var group in _viewModel.Groups)
            {
                var groupId = group.Id;
                var item = new MenuItem
                {
                    Header = group.Name,
                    IsCheckable = true,
                    IsChecked = string.Equals(tile.GroupId, groupId, StringComparison.Ordinal)
                };
                item.Click += (_, _) => _viewModel.MoveConnectionToGroup(tile.Id, groupId);
                moveRoot.Items.Add(item);
            }
        }
    }

    private static ConnectionTileViewModel? GetTileFromMenuItem(object sender)
    {
        return sender is MenuItem { DataContext: ConnectionTileViewModel tile } ? tile : null;
    }

    private void OnContextConnectClick(object sender, RoutedEventArgs e)
    {
        if (GetTileFromMenuItem(sender) is { } tile) _viewModel.LaunchConnection(tile);
    }

    private void OnContextEditClick(object sender, RoutedEventArgs e)
    {
        if (GetTileFromMenuItem(sender) is { } tile) OpenEditConnectionDialog(tile);
    }

    private void OnContextToggleFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (GetTileFromMenuItem(sender) is { } tile) _viewModel.ToggleFavorite(tile.Id);
    }

    private void OnContextMoveUpClick(object sender, RoutedEventArgs e)
    {
        if (GetTileFromMenuItem(sender) is { } tile) _viewModel.MoveConnectionOrder(tile.Id, -1, tile.GroupId);
    }

    private void OnContextMoveDownClick(object sender, RoutedEventArgs e)
    {
        if (GetTileFromMenuItem(sender) is { } tile) _viewModel.MoveConnectionOrder(tile.Id, +1, tile.GroupId);
    }

    private void OnContextDuplicateClick(object sender, RoutedEventArgs e)
    {
        if (GetTileFromMenuItem(sender) is { } tile) _viewModel.DuplicateConnection(tile.Id);
    }

    private void OnContextCopyEndpointClick(object sender, RoutedEventArgs e)
    {
        if (GetTileFromMenuItem(sender) is { } tile)
        {
            try
            {
                Clipboard.SetText(tile.OriginalEndpoint);
                _viewModel.NotifyEndpointCopied(tile.OriginalEndpoint);
            }
            catch
            {
                _viewModel.ShowStatus("Could not access the Windows clipboard.", StatusSeverity.Warning);
            }
        }
    }

    private void OnContextHideClick(object sender, RoutedEventArgs e)
    {
        if (GetTileFromMenuItem(sender) is { } tile)
        {
            _viewModel.HideConnection(tile.Profile);
        }
    }

    private void OnContextDeleteClick(object sender, RoutedEventArgs e)
    {
        if (GetTileFromMenuItem(sender) is not { } tile)
        {
            return;
        }

        var message = tile.IsDiscovered
            ? $"Delete '{tile.FriendlyName}' ({tile.EffectiveEndpoint}) from RDPDeck?\n\nThis removes the profile from RDPDeck and prevents it from reappearing automatically on refresh. Windows Remote Desktop history and saved credentials will not be modified."
            : $"Delete '{tile.FriendlyName}' ({tile.EffectiveEndpoint}) from RDPDeck?\n\nWindows Remote Desktop history and saved credentials will not be modified.";

        var confirm = MessageBox.Show(
            this,
            message,
            "Delete from RDPDeck",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        _viewModel.DeleteConnectionFromRdpDeck(tile.Profile);
    }

    private void OnContextRemoveWindowsHistoryClick(object sender, RoutedEventArgs e)
    {
        if (GetTileFromMenuItem(sender) is not { } tile)
        {
            return;
        }

        // RDP-001/RDP-002: Bind confirmation and removal to the exact profile instance & authoritative effective endpoint
        var (targetValid, confirmedTarget, targetError) = _viewModel.CreateConfirmedHistoryRemovalTarget(tile.Profile);
        if (!targetValid || confirmedTarget is null)
        {
            _viewModel.ShowStatus(targetError ?? "Could not validate the selected connection.", StatusSeverity.Error);
            return;
        }

        // Re-check live registry immediately before displaying confirmation
        var matchingEntries = _viewModel.FindMatchingWindowsMruEntries(tile.Profile);
        if (matchingEntries.Count == 0)
        {
            _viewModel.ShowStatus(
                $"No matching Windows RDC MRU entries exist for '{confirmedTarget.EffectiveEndpoint}'.",
                StatusSeverity.Info);
            return;
        }

        var isMstscOpen = _viewModel.IsMstscCurrentlyRunning();
        var confirmDialog = new ConfirmRemoveRdcHistoryDialog(
            confirmedTarget.FriendlyName,
            confirmedTarget.EffectiveEndpoint,
            matchingEntries,
            isMstscOpen,
            _themeManager)
        {
            Owner = this
        };

        if (confirmDialog.ShowDialog() != true)
        {
            return;
        }

        var result = _viewModel.RemoveFromWindowsRdcHistory(confirmedTarget);
        if (result.Outcome == Core.History.RdcHistoryDeleteOutcome.RegistryRemovedLocalSaveFailed)
        {
            var retry = MessageBox.Show(
                this,
                $"{result.Message}\n\nWould you like to retry saving local configuration now?",
                "Local Configuration Save Failed",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.Yes);

            if (retry == MessageBoxResult.Yes)
            {
                _viewModel.RetrySaveConfig();
            }
        }
        else if (!result.Succeeded && result.Outcome != Core.History.RdcHistoryDeleteOutcome.NothingToDelete)
        {
            var detail = string.IsNullOrWhiteSpace(result.ErrorDetail)
                ? result.Message
                : $"{result.Message}\n\nDetails: {result.ErrorDetail}";
            MessageBox.Show(
                this,
                detail,
                "Windows RDC History Removal",
                MessageBoxButton.OK,
                result.Outcome is Core.History.RdcHistoryDeleteOutcome.PartialFailure
                    or Core.History.RdcHistoryDeleteOutcome.RdcProcessRunning
                    or Core.History.RdcHistoryDeleteOutcome.ConcurrencyConflict
                    ? MessageBoxImage.Warning
                    : MessageBoxImage.Error);
        }
    }
}
