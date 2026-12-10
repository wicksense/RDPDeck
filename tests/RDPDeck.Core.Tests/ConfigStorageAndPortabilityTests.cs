using RDPDeck.Core.Discovery;
using RDPDeck.Core.Icons;
using RDPDeck.Core.Launching;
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
        byte[] validPng = SecurityReviewRemediationTests.Valid1x1Png;
        ConnectionManager.AddCustomIcon(config, "LabBadge", validPng, out var icon);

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
        byte[] validPng = SecurityReviewRemediationTests.Valid1x1Png;
        ConnectionManager.AddCustomIcon(source, "WorkIcon", validPng, out var customIcon);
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

    [Fact]
    public void ConfigStore_LegacyConfigWithoutPromptForCredentialsOnClient_DefaultsToDisabledAndPreservesLaunchBehavior()
    {
        Directory.CreateDirectory(_tempDir);
        var store = new ConfigStore(_tempDir);
        const string legacyJson = """
            {
              "schemaVersion": 1,
              "connections": [
                {
                  "id": "legacy-with-options",
                  "friendlyName": "Legacy Windows VM",
                  "originalEndpoint": "winvm.internal",
                  "host": "winvm.internal",
                  "source": 1,
                  "rdpOptions": {
                    "fullScreen": true
                  }
                },
                {
                  "id": "legacy-without-options",
                  "friendlyName": "Legacy Default Host",
                  "originalEndpoint": "192.0.2.25",
                  "host": "192.0.2.25",
                  "source": 1
                }
              ]
            }
            """;
        File.WriteAllText(store.ConfigFilePath, legacyJson);

        var loaded = store.Load();

        Assert.False(loaded.WasMissing);
        Assert.False(loaded.WasCorrupted);
        Assert.Equal(2, loaded.Config.Connections.Count);

        var withOpts = Assert.Single(loaded.Config.Connections, c => c.Id == "legacy-with-options");
        Assert.False(withOpts.RdpOptions.PromptForCredentialsOnClient);
        var withOptsPlan = MstscLaunchPlanBuilder.Build(withOpts);
        Assert.True(withOptsPlan.IsValid);
        Assert.False(withOptsPlan.Plan!.RequiresGeneratedRdpFile);
        Assert.Equal(["/v:winvm.internal", "/f"], withOptsPlan.Plan.Arguments);

        var withoutOpts = Assert.Single(loaded.Config.Connections, c => c.Id == "legacy-without-options");
        Assert.False(withoutOpts.RdpOptions.PromptForCredentialsOnClient);
        var withoutOptsPlan = MstscLaunchPlanBuilder.Build(withoutOpts);
        Assert.True(withoutOptsPlan.IsValid);
        Assert.False(withoutOptsPlan.Plan!.RequiresGeneratedRdpFile);
        Assert.Equal(["/v:192.0.2.25"], withoutOptsPlan.Plan.Arguments);
    }

    [Fact]
    public void ClientCredentialPrompting_PreservedAcrossPersistenceEditingDiscoveryRefreshDuplicationExportAndImport()
    {
        var store = new ConfigStore(_tempDir);
        var portability = new ConfigPortabilityService();
        var discovery = new RdcDiscoveryService();

        var config = new RdpDeckConfig();

        // 1. Add manual connection with client-side credential prompting enabled
        var addRes = ConnectionManager.AddManualConnection(
            config,
            "ubuntu-xrdp.internal",
            3390,
            "Ubuntu xrdp VM",
            "devuser",
            "Linux desktop",
            null,
            true,
            "linux",
            new RdpConnectionOptions { PromptForCredentialsOnClient = true },
            out var created);
        Assert.True(addRes.Success, addRes.ErrorMessage);
        Assert.NotNull(created);
        Assert.True(created!.RdpOptions.PromptForCredentialsOnClient);

        // 2. Also discover an RDC history entry and enable client-side credential prompting on it
        discovery.MergeIntoConfig(config, new RawRdcHistorySnapshot(
            MruEntries: [new RawMruEntry(0, "xrdp-discovered.internal")],
            ServerEntries: []));
        var discovered = Assert.Single(config.Connections, c => c.Source == ConnectionSource.Discovered);
        Assert.False(discovered.RdpOptions.PromptForCredentialsOnClient);

        var editDiscoveredRes = ConnectionManager.UpdateConnection(
            config,
            discovered.Id,
            null,
            null,
            discovered.FriendlyName,
            discovered.UsernameHint,
            discovered.Description,
            discovered.GroupId,
            discovered.IsFavorite,
            discovered.IconKey,
            new RdpConnectionOptions { PromptForCredentialsOnClient = true });
        Assert.True(editDiscoveredRes.Success, editDiscoveredRes.ErrorMessage);

        // Re-running discovery refresh must preserve the user's client-side credential prompting override
        discovery.MergeIntoConfig(config, new RawRdcHistorySnapshot(
            MruEntries: [new RawMruEntry(0, "xrdp-discovered.internal")],
            ServerEntries: [new RawServerEntry("xrdp-discovered.internal", "alice")]));
        Assert.True(discovered.RdpOptions.PromptForCredentialsOnClient);

        // 3. Persist and reload from disk
        store.Save(config);
        var reloaded = store.Load();
        Assert.False(reloaded.WasCorrupted);
        var reloadedManual = Assert.Single(reloaded.Config.Connections, c => c.Id == created.Id);
        var reloadedDiscovered = Assert.Single(reloaded.Config.Connections, c => c.Id == discovered.Id);
        Assert.True(reloadedManual.RdpOptions.PromptForCredentialsOnClient);
        Assert.True(reloadedDiscovered.RdpOptions.PromptForCredentialsOnClient);

        // 4. Edit manual connection (disable then re-enable)
        Assert.True(ConnectionManager.UpdateConnection(
            reloaded.Config,
            reloadedManual.Id,
            reloadedManual.OriginalEndpoint,
            null,
            reloadedManual.FriendlyName,
            reloadedManual.UsernameHint,
            reloadedManual.Description,
            reloadedManual.GroupId,
            reloadedManual.IsFavorite,
            reloadedManual.IconKey,
            new RdpConnectionOptions { PromptForCredentialsOnClient = false }).Success);
        Assert.False(reloadedManual.RdpOptions.PromptForCredentialsOnClient);

        Assert.True(ConnectionManager.UpdateConnection(
            reloaded.Config,
            reloadedManual.Id,
            reloadedManual.OriginalEndpoint,
            null,
            reloadedManual.FriendlyName,
            reloadedManual.UsernameHint,
            reloadedManual.Description,
            reloadedManual.GroupId,
            reloadedManual.IsFavorite,
            reloadedManual.IconKey,
            new RdpConnectionOptions { PromptForCredentialsOnClient = true }).Success);
        Assert.True(reloadedManual.RdpOptions.PromptForCredentialsOnClient);

        // 5. Duplicate connection preserves PromptForCredentialsOnClient
        var duplicate = ConnectionManager.DuplicateConnection(reloaded.Config, reloadedManual.Id);
        Assert.NotNull(duplicate);
        Assert.NotEqual(reloadedManual.Id, duplicate!.Id);
        Assert.True(duplicate.RdpOptions.PromptForCredentialsOnClient);

        // 6. Export and import (add via merge, update existing via merge, and replace)
        var exportedJson = portability.ExportToJson(reloaded.Config);
        Assert.Contains("promptForCredentialsOnClient", exportedJson);
        Assert.DoesNotContain("password", exportedJson, StringComparison.OrdinalIgnoreCase);

        var imported = portability.ParseAndValidateImport(exportedJson);
        Assert.True(imported.IsValid, imported.ErrorMessage);
        Assert.All(imported.Config!.Connections, c => Assert.True(c.RdpOptions.PromptForCredentialsOnClient));

        // 6a. Merge adding new connections into empty target
        var emptyTarget = new RdpDeckConfig();
        var addMerge = portability.MergeInto(emptyTarget, imported.Config);
        Assert.Equal(3, addMerge.ConnectionsAdded);
        Assert.All(emptyTarget.Connections, c => Assert.True(c.RdpOptions.PromptForCredentialsOnClient));

        // 6b. Merge updating an existing matching connection whose only imported override is PromptForCredentialsOnClient
        var existingTarget = new RdpDeckConfig();
        existingTarget.Connections.Add(new ConnectionProfile
        {
            Id = reloadedManual.Id,
            FriendlyName = "Ubuntu xrdp VM",
            OriginalEndpoint = "ubuntu-xrdp.internal:3390",
            Host = "ubuntu-xrdp.internal",
            Port = 3390,
            Source = ConnectionSource.Manual,
            RdpOptions = new RdpConnectionOptions { PromptForCredentialsOnClient = false }
        });
        var updateMerge = portability.MergeInto(existingTarget, imported.Config);
        Assert.Equal(1, updateMerge.ConnectionsUpdated);
        var updatedTargetConn = Assert.Single(existingTarget.Connections, c => c.Id == reloadedManual.Id);
        Assert.True(updatedTargetConn.RdpOptions.PromptForCredentialsOnClient);

        // 6c. Replace preserves PromptForCredentialsOnClient
        var replaced = portability.PrepareReplacement(imported.Config);
        Assert.Equal(3, replaced.Connections.Count);
        Assert.All(replaced.Connections, c => Assert.True(c.RdpOptions.PromptForCredentialsOnClient));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
