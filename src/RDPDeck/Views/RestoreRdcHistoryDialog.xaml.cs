using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using RDPDeck.Core.History;
using RDPDeck.Services;
using RDPDeck.ViewModels;

namespace RDPDeck.Views;

public partial class RestoreRdcHistoryDialog : Window
{
    private sealed record BackupRow(
        RdcHistoryBackupInfo Info,
        string TitleDisplay,
        string EndpointDisplay,
        string TimestampDisplay,
        string EntriesSummary);

    private readonly MainViewModel _viewModel;
    private readonly ThemeManager _themeManager;

    public RestoreRdcHistoryDialog(MainViewModel viewModel, ThemeManager themeManager)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));

        InitializeComponent();
        BackupPathText.Text = $"Local backups folder: {_viewModel.RdcHistoryBackupDirectory}";
        LoadBackups();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _themeManager.ApplyWindowChrome(this);
    }

    private void LoadBackups()
    {
        var backups = _viewModel.ListRdcHistoryBackups();
        var rows = backups.Select(b =>
        {
            var doc = b.Document;
            var title = string.IsNullOrWhiteSpace(doc.FriendlyName) ? doc.TargetEndpoint : doc.FriendlyName;
            var localTime = doc.DeletedAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
            var values = string.Join(", ", doc.Entries.Select(e => $"{e.ValueName}={e.EndpointValue}"));
            return new BackupRow(
                Info: b,
                TitleDisplay: title,
                EndpointDisplay: doc.TargetEndpoint,
                TimestampDisplay: localTime,
                EntriesSummary: $"{doc.Entries.Count} entry(ies): {values}");
        }).ToList();

        BackupsListBox.ItemsSource = rows;
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BackupsListBox.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RestoreButton.IsEnabled = false;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RestoreButton.IsEnabled = BackupsListBox.SelectedItem is BackupRow;
    }

    private void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        if (BackupsListBox.SelectedItem is not BackupRow selected)
        {
            return;
        }

        var result = _viewModel.RestoreRdcHistoryBackup(selected.Info.Document);

        var lines = new List<string> { result.SummaryMessage };
        if (result.HasConflicts)
        {
            lines.Add("Conflicts (existing values preserved and not overwritten):");
            foreach (var conflict in result.Conflicts)
            {
                lines.Add($"• {conflict.ValueName}: registry currently contains '{conflict.ExistingEndpointValue}' (backup had '{conflict.BackupEndpointValue}')");
            }
        }

        if (result.HasErrors)
        {
            lines.Add("Errors:");
            foreach (var error in result.Errors)
            {
                lines.Add($"• {error}");
            }
        }

        ResultBannerText.Text = string.Join(Environment.NewLine, lines);
        ResultBanner.Visibility = Visibility.Visible;
    }
}
