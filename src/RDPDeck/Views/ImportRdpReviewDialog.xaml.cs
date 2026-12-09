using System.Windows;
using RDPDeck.Core.RdpFiles;
using RDPDeck.Services;
using RDPDeck.ViewModels;

namespace RDPDeck.Views;

public partial class ImportRdpReviewDialog : Window
{
    private sealed record GroupChoice(string? Id, string Name);

    private readonly MainViewModel _viewModel;
    private readonly RdpImportResult _result;
    private readonly ThemeManager _themeManager;

    public ImportRdpReviewDialog(
        MainViewModel viewModel,
        RdpImportResult result,
        ThemeManager themeManager)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _result = result ?? throw new ArgumentNullException(nameof(result));
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));

        InitializeComponent();
        PopulateDetails();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _themeManager.ApplyWindowChrome(this);
    }

    private void PopulateDetails()
    {
        var profile = _result.Profile!;
        FriendlyNameBox.Text = profile.FriendlyName;
        EndpointSummaryText.Text = $"Endpoint: {profile.OriginalEndpoint}";

        var options = new List<string>();
        if (!string.IsNullOrWhiteSpace(profile.UsernameHint)) options.Add($"Username hint: {profile.UsernameHint}");
        if (profile.RdpOptions.FullScreen == true) options.Add("Full-screen");
        if (profile.RdpOptions.UseAllMonitors == true) options.Add("All monitors");
        if (profile.RdpOptions.HasCustomResolution) options.Add($"Resolution: {profile.RdpOptions.DesktopWidth}×{profile.RdpOptions.DesktopHeight}");
        if (profile.RdpOptions.AdminSession == true) options.Add("Administrative session");
        if (profile.RdpOptions.HasGateway) options.Add($"RD Gateway: {profile.RdpOptions.GatewayHostname}");

        OptionsSummaryText.Text = options.Count > 0
            ? "Supported settings: " + string.Join(" · ", options)
            : "Standard native Remote Desktop Connection settings.";

        var groups = new List<GroupChoice> { new(null, "(Ungrouped)") };
        groups.AddRange(_viewModel.Groups.Select(g => new GroupChoice(g.Id, g.Name)));
        GroupComboBox.ItemsSource = groups;
        GroupComboBox.SelectedIndex = 0;

        var notices = new List<string>();
        if (_result.StrippedCredentialSettings.Count > 0)
        {
            notices.Add("Omitted embedded credential/binary fields: " + string.Join(", ", _result.StrippedCredentialSettings));
        }
        if (_result.BlockedSecuritySettings.Count > 0)
        {
            notices.Add("Blocked unsafe or security-weakening settings: " + string.Join(", ", _result.BlockedSecuritySettings));
        }

        if (notices.Count > 0)
        {
            SecurityNoticeCard.Visibility = Visibility.Visible;
            SecurityNoticeText.Text = string.Join("\n", notices);
        }

        if (_result.UnsupportedSettings.Count > 0)
        {
            UnsupportedCard.Visibility = Visibility.Visible;
            UnsupportedListBox.Text = string.Join(Environment.NewLine, _result.UnsupportedSettings);
        }
    }

    private void OnImportClick(object sender, RoutedEventArgs e)
    {
        var profile = _result.Profile!;
        if (!string.IsNullOrWhiteSpace(FriendlyNameBox.Text))
        {
            profile.FriendlyName = FriendlyNameBox.Text.Trim();
        }

        _viewModel.CommitImportedRdpProfile(
            profile,
            GroupComboBox.SelectedValue as string,
            FavoriteCheckBox.IsChecked == true);

        DialogResult = true;
        Close();
    }
}
