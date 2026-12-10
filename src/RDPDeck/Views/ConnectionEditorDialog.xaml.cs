using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using RDPDeck.Core.Icons;
using RDPDeck.Core.Models;
using RDPDeck.Core.Validation;
using RDPDeck.Services;
using RDPDeck.ViewModels;

namespace RDPDeck.Views;

public partial class ConnectionEditorDialog : Window
{
    private sealed record GroupChoice(string? Id, string Name);

    private sealed record IconChoice(string Key, string DisplayName, Geometry? Geometry, ImageSource? CustomImage, bool IsCustom);

    private readonly MainViewModel _viewModel;
    private readonly ConnectionProfile? _existingProfile;
    private readonly ThemeManager _themeManager;
    private readonly ObservableCollection<IconChoice> _iconChoices = [];

    public ConnectionEditorDialog(
        MainViewModel viewModel,
        ConnectionProfile? existingProfile,
        ThemeManager themeManager)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _existingProfile = existingProfile;
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));

        InitializeComponent();

        Title = existingProfile is null ? "Add Connection" : $"Edit Connection — {existingProfile.DisplayTitle}";
        SaveButton.Content = existingProfile is null ? "Add Connection" : "Save Changes";

        PopulateGroups();
        PopulateIcons();
        PopulateFields();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _themeManager.ApplyWindowChrome(this);
    }

    private void PopulateGroups()
    {
        var choices = new List<GroupChoice> { new(null, "(Ungrouped)") };
        choices.AddRange(_viewModel.Groups.Select(g => new GroupChoice(g.Id, g.Name)));
        GroupComboBox.ItemsSource = choices;
        GroupComboBox.SelectedIndex = 0;
    }

    private void PopulateIcons()
    {
        _iconChoices.Clear();
        foreach (var builtIn in BuiltInIcons.All)
        {
            _iconChoices.Add(new IconChoice(
                builtIn.Key,
                builtIn.DisplayName,
                IconHelper.GetBuiltInGeometry(builtIn.Key),
                null,
                false));
        }

        foreach (var custom in _viewModel.Config.CustomIcons)
        {
            var img = IconHelper.DecodeBase64Image(custom.DataBase64);
            if (img is not null)
            {
                _iconChoices.Add(new IconChoice(
                    BuiltInIcons.MakeCustomKey(custom.Id),
                    custom.Name,
                    null,
                    img,
                    true));
            }
        }

        IconListBox.ItemsSource = _iconChoices;
    }

    private void PopulateFields()
    {
        if (_existingProfile is null)
        {
            IconListBox.SelectedIndex = 0;
            return;
        }

        FriendlyNameBox.Text = _existingProfile.FriendlyName;
        EndpointBox.Text = _existingProfile.Host;
        PortBox.Text = _existingProfile.HasNonDefaultPort ? _existingProfile.Port?.ToString() : string.Empty;
        UsernameBox.Text = _existingProfile.UsernameHint ?? string.Empty;
        DescriptionBox.Text = _existingProfile.Description ?? string.Empty;
        FavoriteCheckBox.IsChecked = _existingProfile.IsFavorite;

        if (_existingProfile.Source == ConnectionSource.Discovered)
        {
            EndpointBox.IsEnabled = false;
            PortBox.IsEnabled = false;
            DiscoveredEndpointHint.Visibility = Visibility.Visible;
        }

        GroupComboBox.SelectedValue = _existingProfile.GroupId;

        var selectedIcon = _iconChoices.FirstOrDefault(i =>
            string.Equals(i.Key, _existingProfile.IconKey, StringComparison.Ordinal))
            ?? _iconChoices.FirstOrDefault();
        IconListBox.SelectedItem = selectedIcon;

        var opts = _existingProfile.RdpOptions;
        SelectTriStateCombo(DisplayModeCombo, opts.FullScreen);
        SelectTriStateCombo(MultiMonCombo, opts.UseAllMonitors);
        AdminSessionCheckBox.IsChecked = opts.AdminSession == true;
        ClientCredentialPromptCheckBox.IsChecked = opts.PromptForCredentialsOnClient && !opts.HasAssociatedRdpFile;
        WidthBox.Text = opts.DesktopWidth?.ToString() ?? string.Empty;
        HeightBox.Text = opts.DesktopHeight?.ToString() ?? string.Empty;
        GatewayHostBox.Text = opts.GatewayHostname ?? string.Empty;
        RdpFilePathBox.Text = opts.AssociatedRdpFilePath ?? string.Empty;

        if (opts.GatewayUsageMethod.HasValue)
        {
            foreach (ComboBoxItem item in GatewayModeCombo.Items)
            {
                if (item.Tag is string tag && int.TryParse(tag, out var val) && val == opts.GatewayUsageMethod.Value)
                {
                    GatewayModeCombo.SelectedItem = item;
                    break;
                }
            }
        }

        if (opts.UnsupportedImportedSettings.Count > 0)
        {
            UnsupportedPanel.Visibility = Visibility.Visible;
            UnsupportedSettingsBox.Text = string.Join(Environment.NewLine, opts.UnsupportedImportedSettings);
        }

        if (opts.HasAnyOverride || opts.UnsupportedImportedSettings.Count > 0)
        {
            RdcOptionsExpander.IsExpanded = true;
        }

        UpdateResolutionEnabledState();
        UpdateAssociatedRdpFileNotice();
    }

    private void OnEndpointChanged(object sender, TextChangedEventArgs e)
    {
        ValidationErrorText.Visibility = Visibility.Collapsed;
        UpdateAssociatedRdpFileNotice();
    }

    private void OnDisplayModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateResolutionEnabledState();
    }

    private void OnRdpFilePathChanged(object sender, TextChangedEventArgs e)
    {
        UpdateAssociatedRdpFileNotice();
    }

    private void UpdateResolutionEnabledState()
    {
        if (WidthBox is null || HeightBox is null)
        {
            return;
        }

        var isFullScreen = ReadTriStateCombo(DisplayModeCombo) == true;
        WidthBox.IsEnabled = !isFullScreen;
        HeightBox.IsEnabled = !isFullScreen;
    }

    private void UpdateAssociatedRdpFileNotice()
    {
        if (AssociatedRdpNoticeBanner is null || AssociatedRdpNoticeText is null || RdpFilePathBox is null)
        {
            return;
        }

        var path = RdpFilePathBox.Text.Trim();
        var hasAssociatedRdp = !string.IsNullOrEmpty(path);
        if (ClientCredentialPromptCheckBox is not null)
        {
            ClientCredentialPromptCheckBox.IsEnabled = !hasAssociatedRdp;
        }

        if (ClientCredentialPromptAssociatedNote is not null)
        {
            ClientCredentialPromptAssociatedNote.Visibility = hasAssociatedRdp
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (!hasAssociatedRdp)
        {
            AssociatedRdpNoticeBanner.Visibility = Visibility.Collapsed;
            return;
        }

        var parts = new List<string>
        {
            "Direct .rdp association passes this file directly to Microsoft Remote Desktop Connection (mstsc.exe) without sanitizing its settings. Its internal target address, redirection, and security directives will be applied by Windows RDC. Use 'Import .rdp...' instead to import only sanitized settings."
        };

        var check = EndpointParser.ValidateAssociatedRdpFilePath(path);
        if (check.IsValid)
        {
            var inspection = _viewModel.InspectAssociatedRdpFile(path);
            if (inspection.IsNetworkPath)
            {
                parts.Add("Network path: opening or inspecting this UNC file may cause Windows to access the network share.");
            }

            if (inspection.Exists && inspection.IsReadable)
            {
                if (!string.IsNullOrWhiteSpace(inspection.EffectiveAddress))
                {
                    parts.Add($"File destination (full address): {inspection.EffectiveAddress}");
                }

                if (inspection.SecurityOrRedirectionDirectives.Count > 0)
                {
                    parts.Add("Unsanitized directives inside file: " + string.Join(", ", inspection.SecurityOrRedirectionDirectives.Take(5)));
                }
            }
            else if (!inspection.Exists)
            {
                parts.Add("Warning: the specified .rdp file does not currently exist on disk.");
            }
        }

        AssociatedRdpNoticeText.Text = string.Join(Environment.NewLine, parts);
        AssociatedRdpNoticeBanner.Visibility = Visibility.Visible;
    }

    private static void SelectTriStateCombo(ComboBox combo, bool? value)
    {
        var targetTag = value switch
        {
            true => "true",
            false => "false",
            _ => "default"
        };

        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag as string, targetTag, StringComparison.Ordinal))
            {
                combo.SelectedItem = item;
                return;
            }
        }

        combo.SelectedIndex = 0;
    }

    private static bool? ReadTriStateCombo(ComboBox combo)
    {
        if (combo.SelectedItem is ComboBoxItem { Tag: string tag })
        {
            return tag switch
            {
                "true" => true,
                "false" => false,
                _ => null
            };
        }

        return null;
    }

    private void OnImportCustomIconClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Custom Icon (PNG, ICO, or BMP)",
            Filter = "Icon Images (*.png;*.ico;*.bmp)|*.png;*.ico;*.bmp|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var result = _viewModel.AddCustomIconFromFile(dialog.FileName, out var asset);
        if (!result.Success || asset is null)
        {
            ShowError(result.ErrorMessage ?? "Could not import custom icon.");
            return;
        }

        PopulateIcons();
        var customKey = BuiltInIcons.MakeCustomKey(asset.Id);
        IconListBox.SelectedItem = _iconChoices.FirstOrDefault(i => i.Key == customKey);
    }

    private void OnBrowseRdpFileClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Associated .rdp Configuration File",
            Filter = "Remote Desktop Files (*.rdp)|*.rdp",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) == true)
        {
            RdpFilePathBox.Text = dialog.FileName;
        }
    }

    private void OnClearRdpFileClick(object sender, RoutedEventArgs e)
    {
        RdpFilePathBox.Text = string.Empty;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        int? explicitPort = null;
        var portText = PortBox.Text.Trim();
        if (!string.IsNullOrEmpty(portText))
        {
            if (!EndpointParser.TryParseStrictPort(portText, out var parsedPort))
            {
                ShowError("Port must be a valid integer between 1 and 65535.");
                return;
            }

            explicitPort = parsedPort;
        }

        int? width = null;
        int? height = null;
        var wText = WidthBox.Text.Trim();
        var hText = HeightBox.Text.Trim();
        if (!string.IsNullOrEmpty(wText) || !string.IsNullOrEmpty(hText))
        {
            if (!int.TryParse(wText, out var w) || !int.TryParse(hText, out var h))
            {
                ShowError("Custom resolution width and height must both be valid numbers.");
                return;
            }
            width = w;
            height = h;
        }

        int? gatewayMethod = null;
        var gatewayHost = GatewayHostBox.Text.Trim();
        if (!string.IsNullOrEmpty(gatewayHost)
            && GatewayModeCombo.SelectedItem is ComboBoxItem { Tag: string tagStr }
            && int.TryParse(tagStr, out var parsedMethod))
        {
            gatewayMethod = parsedMethod;
        }

        var fullScreenChoice = ReadTriStateCombo(DisplayModeCombo);
        var multiMonChoice = ReadTriStateCombo(MultiMonCombo);
        var associatedPath = string.IsNullOrWhiteSpace(RdpFilePathBox.Text) ? null : RdpFilePathBox.Text.Trim();
        string? associatedSha256 = null;
        if (!string.IsNullOrEmpty(associatedPath))
        {
            var inspection = _viewModel.InspectAssociatedRdpFile(associatedPath);
            if (inspection.Exists && inspection.IsReadable)
            {
                associatedSha256 = inspection.ContentSha256Hex;
            }
        }

        var options = new RdpConnectionOptions
        {
            FullScreen = fullScreenChoice,
            UseAllMonitors = multiMonChoice,
            AdminSession = AdminSessionCheckBox.IsChecked == true ? true : null,
            PromptForCredentialsOnClient = string.IsNullOrWhiteSpace(associatedPath) && ClientCredentialPromptCheckBox.IsChecked == true,
            DesktopWidth = fullScreenChoice == true ? null : width,
            DesktopHeight = fullScreenChoice == true ? null : height,
            GatewayHostname = string.IsNullOrWhiteSpace(gatewayHost) ? null : gatewayHost,
            GatewayUsageMethod = gatewayMethod,
            AssociatedRdpFilePath = associatedPath,
            AssociatedRdpFileSha256 = associatedSha256,
            UnsupportedImportedSettings = _existingProfile is not null
                ? [.. _existingProfile.RdpOptions.UnsupportedImportedSettings]
                : []
        };

        var selectedGroupId = GroupComboBox.SelectedValue as string;
        var selectedIconKey = (IconListBox.SelectedItem as IconChoice)?.Key ?? BuiltInIcons.DefaultIconKey;

        var res = _existingProfile is null
            ? _viewModel.AddManualConnection(
                EndpointBox.Text,
                explicitPort,
                FriendlyNameBox.Text,
                UsernameBox.Text,
                DescriptionBox.Text,
                selectedGroupId,
                FavoriteCheckBox.IsChecked == true,
                selectedIconKey,
                options)
            : _viewModel.UpdateConnection(
                _existingProfile.Id,
                EndpointBox.Text,
                explicitPort,
                FriendlyNameBox.Text,
                UsernameBox.Text,
                DescriptionBox.Text,
                selectedGroupId,
                FavoriteCheckBox.IsChecked == true,
                selectedIconKey,
                options);

        if (!res.Success)
        {
            ShowError(res.ErrorMessage ?? "Could not save connection.");
            return;
        }

        DialogResult = true;
        Close();
    }

    private void ShowError(string message)
    {
        ValidationErrorText.Text = message;
        ValidationErrorText.Visibility = Visibility.Visible;
    }
}
