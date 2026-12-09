using System.Windows;
using RDPDeck.Core.History;
using RDPDeck.Services;

namespace RDPDeck.Views;

public partial class ConfirmRemoveRdcHistoryDialog : Window
{
    private readonly ThemeManager _themeManager;

    public ConfirmRemoveRdcHistoryDialog(
        string friendlyName,
        string exactEndpoint,
        IReadOnlyList<RdcMruRegistryValue> matchingEntries,
        bool isMstscRunning,
        ThemeManager themeManager)
    {
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));

        InitializeComponent();

        FriendlyNameText.Text = friendlyName;
        EndpointText.Text = exactEndpoint;

        if (matchingEntries.Count > 1)
        {
            var valueNames = string.Join(", ", matchingEntries.Select(e => e.ValueName));
            MultipleMatchesText.Text =
                $"{matchingEntries.Count} matching Windows RDC history entries ({valueNames}) will be removed.";
            MultipleMatchesBanner.Visibility = Visibility.Visible;
        }

        if (isMstscRunning)
        {
            MstscOpenBanner.Visibility = Visibility.Visible;
            // RDP-003: Refuse registry mutation while mstsc.exe is running rather than merely warning
            RemoveButton.IsEnabled = false;
            RemoveButton.ToolTip = "Close Remote Desktop Connection (mstsc.exe) before removing Windows RDC history.";
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _themeManager.ApplyWindowChrome(this);
    }

    private void OnDialogLoaded(object sender, RoutedEventArgs e)
    {
        // Keep Cancel focused and default so pressing Enter never accidentally deletes Windows history
        CancelButton.Focus();
    }

    private void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
