using System.IO;
using System.IO.Packaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using RDPDeck.Core.Launching;
using RDPDeck.Core.Models;
using RDPDeck.Core.Storage;
using RDPDeck.Services;
using RDPDeck.ViewModels;
using RDPDeck.Windows.Registry;
using Xunit;

namespace RDPDeck.Windows.Tests;

/// <summary>
/// Controlled Windows x64 and native ARM64 smoke tests covering startup, registry discovery,
/// tile view-model rendering, search/filtering, editing, theme switching, persistence, and
/// controlled process launching without establishing any real network connections.
/// </summary>
public sealed class WindowsSmokeTests : IDisposable
{
    private readonly string _tempConfigDir = Path.Combine(Path.GetTempPath(), $"rdpdeck-smoke-{Guid.NewGuid():N}");
    private readonly string _isolatedRegistryBase = $@"Software\RDPDeck_AutomatedTests\Smoke_{Guid.NewGuid():N}";

    private sealed class ControlledFakeLauncher : IRdpLauncher
    {
        public List<ConnectionProfile> LaunchedProfiles { get; } = [];

        public LaunchResult Launch(ConnectionProfile profile)
        {
            LaunchedProfiles.Add(profile.Clone());
            return new LaunchResult(true, $"Launched Remote Desktop Connection for {profile.DisplayTitle}.", null, 12345);
        }
    }

    [Fact]
    public void SmokeTest_EndToEndWorkflow_DiscoverySearchEditThemePersistenceAndLaunch()
    {
        // Confirm native architecture in CI logs/assertions
        Assert.True(
            RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64,
            $"Unexpected process architecture: {RuntimeInformation.ProcessArchitecture}");

        // Seed isolated synthetic registry history
        using (var def = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{_isolatedRegistryBase}\Default"))
        {
            def.SetValue("MRU0", "DevHost.example.internal", RegistryValueKind.String);
            def.SetValue("MRU1", "192.0.2.42:3390", RegistryValueKind.String);
        }
        using (var srv = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{_isolatedRegistryBase}\Servers\DevHost.example.internal"))
        {
            srv.SetValue("UsernameHint", @"CORP\smokeuser", RegistryValueKind.String);
        }

        var appliedThemes = new List<ThemePreference>();
        var configStore = new ConfigStore(_tempConfigDir);
        var registryReader = new WindowsRdcRegistryReader(_isolatedRegistryBase);
        var fakeLauncher = new ControlledFakeLauncher();

        var vm = new MainViewModel(configStore, registryReader, fakeLauncher, startupManager: null, appliedThemes.Add);

        // 1. Startup + automatic discovery
        vm.Initialize();
        Assert.Equal(2, vm.VisibleConnectionCount);
        Assert.Single(appliedThemes, ThemePreference.System);

        // 2. Search & filtering
        vm.SearchQuery = "3390";
        Assert.Single(vm.Sections);
        Assert.Single(vm.Sections[0].Tiles);
        Assert.Equal("192.0.2.42", vm.Sections[0].Tiles[0].EndpointDisplay);
        vm.SearchQuery = string.Empty;

        // 3. Connection editing & group assignment
        Assert.True(vm.CreateGroup("Lab").Success);
        var labGroupId = vm.Groups.Single(g => g.Name == "Lab").Id;
        var workTile = vm.Sections.SelectMany(s => s.Tiles).First(t => t.EndpointDisplay == "DevHost.example.internal");
        Assert.True(vm.UpdateConnection(
            workTile.Id,
            null,
            null,
            "Smoke Test Workstation",
            @"CORP\smokeuser",
            "Verified on Windows",
            labGroupId,
            true,
            "workstation",
            new RdpConnectionOptions { FullScreen = true }).Success);

        // 4. Controlled launch updates local launch timestamp
        var updatedTile = vm.Sections.SelectMany(s => s.Tiles).First(t => t.Id == workTile.Id);
        var launchRes = vm.LaunchConnection(updatedTile);
        Assert.True(launchRes.Launched);
        Assert.Single(fakeLauncher.LaunchedProfiles);
        Assert.NotNull(vm.Config.Connections.First(c => c.Id == workTile.Id).LastLaunchedUtc);

        // 5. Theme switching
        var prefs = vm.Config.Preferences.Clone();
        prefs.Theme = ThemePreference.Dark;
        Assert.True(vm.UpdatePreferences(prefs).Success);
        Assert.Equal(ThemePreference.Dark, appliedThemes.Last());

        // 6. Configuration persistence across restart
        var vmReloaded = new MainViewModel(configStore, registryReader, fakeLauncher);
        vmReloaded.Initialize();
        Assert.Equal(ThemePreference.Dark, vmReloaded.Config.Preferences.Theme);
        var persisted = vmReloaded.Config.Connections.Single(c => c.Id == workTile.Id);
        Assert.Equal("Smoke Test Workstation", persisted.FriendlyName);
        Assert.True(persisted.IsFavorite);
        Assert.Equal(labGroupId, persisted.GroupId);
    }

    [Fact]
    public void SmokeTest_WpfThemesAndVectorIcons_LoadOnStaThread()
    {
        Exception? staException = null;

        var thread = new Thread(() =>
        {
            try
            {
                // Register WPF's pack://application:,,, URI scheme and Application host in xUnit
                if (!UriParser.IsKnownScheme("pack"))
                {
                    _ = PackUriHelper.UriSchemePack;
                }

                if (Application.Current is null)
                {
                    _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                }

                // Verify all built-in icon geometries parse cleanly on WPF Media thread
                foreach (var desc in Core.Icons.BuiltInIcons.All)
                {
                    var geom = IconHelper.GetBuiltInGeometry(desc.Key);
                    Assert.NotNull(geom);
                    Assert.False(geom.IsEmpty());
                }

                // Verify Light, Dark, and Styles compiled BAML resource dictionaries load cleanly
                var light = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/RDPDeck;component/Themes/LightTheme.xaml", UriKind.Absolute)
                };
                var dark = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/RDPDeck;component/Themes/DarkTheme.xaml", UriKind.Absolute)
                };
                var styles = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/RDPDeck;component/Themes/Styles.xaml", UriKind.Absolute)
                };

                Assert.True(light.Contains("AppBackgroundBrush"));
                Assert.True(dark.Contains("AppBackgroundBrush"));
                Assert.True(styles.Contains("ConnectionTileButtonStyle"));

                // Verify live ThemeManager switching (Fluent ThemeMode + semantic palette swap)
                // Seed LightTheme.xaml first (mirroring App.xaml) to ensure Dark overrides Light cleanly
                var currentApp = Application.Current!;
                currentApp.Resources.MergedDictionaries.Add(light);
                using var themeManager = new ThemeManager();
                themeManager.ApplyTheme(ThemePreference.Dark);
                Assert.True(themeManager.IsDarkThemeActive);
                var darkBg = Assert.IsType<System.Windows.Media.SolidColorBrush>(currentApp.Resources["AppBackgroundBrush"]);
                Assert.Equal(System.Windows.Media.Color.FromRgb(0x20, 0x20, 0x20), darkBg.Color);

                themeManager.ApplyTheme(ThemePreference.Light);
                Assert.False(themeManager.IsDarkThemeActive);
                var lightBg = Assert.IsType<System.Windows.Media.SolidColorBrush>(currentApp.Resources["AppBackgroundBrush"]);
                Assert.Equal(System.Windows.Media.Color.FromRgb(0xF3, 0xF3, 0xF3), lightBg.Color);
            }
            catch (Exception ex)
            {
                staException = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(staException);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempConfigDir))
        {
            Directory.Delete(_tempConfigDir, recursive: true);
        }

        try
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(_isolatedRegistryBase, throwOnMissingSubKey: false);
        }
        catch
        {
            // Ignore cleanup failure
        }
    }
}
