using RDPDeck.Core.Icons;
using RDPDeck.Core.Models;
using RDPDeck.Core.Services;
using RDPDeck.Core.Storage;
using Xunit;

namespace RDPDeck.Core.Tests;

public sealed class ConfigStorageAndPortabilityTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"rdpdeck-tests-{Guid.NewGuid():N}");

    [Fact]
    public void ConfigStore_MissingFile_ReturnsDefaultConfig()
    {
        var store = new ConfigStore(_tempDir);
        var loaded = store.Load();

        Assert.True(loaded.WasMissing);
        Assert.False(loaded.WasCorrupted);
        Assert.Equal(RdpDeckConfig.CurrentSchemaVersion, loaded.Config.SchemaVersion);
        Assert.False(loaded.Config.Preferences.LaunchAtSignIn);
    }

    [Fact]
    public void ConfigStore_SaveAndLoad_PersistsAllFieldsAtomically()
    {
        var store = new ConfigStore(_tempDir);
        var config = new RdpDeckConfig();
        config.Preferences.Theme = ThemePreference.Dark;
        config.Preferences.ViewMode = ViewMode.List;
        config.Preferences.TileSize = TileSizePreference.Large;
        config.Preferences.MinimizeAfterLaunch = true;

        ConnectionManager.CreateGroup(config, "Virtual Machines", out var group);
        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02, 0x03];
        ConnectionManager.AddCustomIcon(config, "LabBadge", fakePng, out var icon);

        ConnectionManager.AddManualConnection(
            config,
            "192.0.2.42",
            3390,
            "Build Host",
            @"CORP\builder",
            "Nightly compile server",
            group!.Id,
            true,
            BuiltInIcons.MakeCustomKey(icon!.Id),
            new RdpConnectionOptions { FullScreen = true, GatewayHostname = "gw.corp.internal" },
            out var created);

        var launchTime = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        ConnectionManager.RecordLaunchAttempt(created!, launchTime);
        config.HiddenDiscoveredKeys.Add("retired.internal:3389");

        store.Save(config);

        var reloaded = store.Load();
        Assert.False(reloaded.WasMissing);
        Assert.False(reloaded.WasCorrupted);
        Assert.Equal(ThemePreference.Dark, reloaded.Config.Preferences.Theme);
        Assert.Equal(ViewMode.List, reloaded.Config.Preferences.ViewMode);
        Assert.Single(reloaded.Config.Groups);
        Assert.Single(reloaded.Config.CustomIcons);
        Assert.Single(reloaded.Config.Connections);
        Assert.Equal("Build Host", reloaded.Config.Connections[0].FriendlyName);
        Assert.Equal(3390, reloaded.Config.Connections[0].Port);
        Assert.Equal(launchTime, reloaded.Config.Connections[0].LastLaunchedUtc);
        Assert.Equal("gw.corp.internal", reloaded.Config.Connections[0].RdpOptions.GatewayHostname);
        Assert.Contains("retired.internal:3389", reloaded.Config.HiddenDiscoveredKeys);
    }

    [Fact]
    public void ConfigStore_CorruptedFile_PreservesBackupAndReturnsWarning()
    {
        Directory.CreateDirectory(_tempDir);
        var store = new ConfigStore(_tempDir);
        const string brokenJson = "{ \"schemaVersion\": 1, \"connections\": [ BROKEN";
        File.WriteAllText(store.ConfigFilePath, brokenJson);

        var loaded = store.Load();

        Assert.True(loaded.WasCorrupted);
        Assert.NotNull(loaded.CorruptedBackupPath);
        Assert.True(File.Exists(loaded.CorruptedBackupPath));
        Assert.Equal(brokenJson, File.ReadAllText(loaded.CorruptedBackupPath!));
        Assert.Equal(brokenJson, File.ReadAllText(store.ConfigFilePath));
    }

    [Fact]
    public void Portability_ExportImportMergeReplaceAndRestoreDefaults()
    {
        var svc = new ConfigPortabilityService();

        var source = new RdpDeckConfig();
        source.Preferences.WindowLeft = 250;
        source.Preferences.LaunchAtSignIn = true;
        ConnectionManager.CreateGroup(source, "Work", out var workGroup);
        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0xAA, 0xBB];
        ConnectionManager.AddCustomIcon(source, "WorkIcon", fakePng, out var customIcon);
        ConnectionManager.AddManualConnection(
            source,
            "DevHost.example.internal",
            null,
            "Work VM",
            "alice",
            "Main VM",
            workGroup!.Id,
            true,
            BuiltInIcons.MakeCustomKey(customIcon!.Id),
            new RdpConnectionOptions { AssociatedRdpFilePath = @"C:\Users\Alice\local.rdp", FullScreen = true },
            out _);

        var exportedJson = svc.ExportToJson(source);
        Assert.DoesNotContain(@"C:\Users\Alice\local.rdp", exportedJson);
        Assert.DoesNotContain("password", exportedJson, StringComparison.OrdinalIgnoreCase);

        var validated = svc.ParseAndValidateImport(exportedJson);
        Assert.True(validated.IsValid, validated.ErrorMessage);
        Assert.Null(validated.Config!.Preferences.WindowLeft);
        Assert.False(validated.Config.Preferences.LaunchAtSignIn);
        Assert.Single(validated.Config.CustomIcons);
        Assert.Null(validated.Config.Connections[0].RdpOptions.AssociatedRdpFilePath);

        // Merge into an existing target that already has a "work" group (case-insensitive) and another connection
        var target = new RdpDeckConfig();
        ConnectionManager.CreateGroup(target, "work", out _);
        ConnectionManager.AddManualConnection(target, "10.0.0.5", null, "Home NAS", null, null, null, false, "server", null, out _);

        var summary = svc.MergeInto(target, validated.Config);
        Assert.Equal(0, summary.GroupsAdded); // matched existing "work" group
        Assert.Equal(1, summary.ConnectionsAdded);
        Assert.Equal(1, summary.CustomIconsAdded);
        Assert.Equal(2, target.Connections.Count);

        // Replace
        var replaced = svc.PrepareReplacement(validated.Config);
        Assert.Single(replaced.Connections);
        Assert.Equal("Work VM", replaced.Connections[0].FriendlyName);

        // Restore default preferences keeps connections & groups
        replaced.Preferences.Theme = ThemePreference.Dark;
        svc.RestoreDefaultPreferences(replaced);
        Assert.Equal(ThemePreference.System, replaced.Preferences.Theme);
        Assert.Single(replaced.Connections);
        Assert.Single(replaced.Groups);
    }

    [Fact]
    public void Portability_ImportRejectsMaliciousEndpoints()
    {
        var svc = new ConfigPortabilityService();
        const string maliciousJson = """
            {
              "schemaVersion": 1,
              "connections": [
                {
                  "id": "1",
                  "friendlyName": "Evil",
                  "originalEndpoint": "server & calc.exe",
                  "host": "server & calc.exe"
                }
              ]
            }
            """;

        var result = svc.ParseAndValidateImport(maliciousJson);
        Assert.False(result.IsValid);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
