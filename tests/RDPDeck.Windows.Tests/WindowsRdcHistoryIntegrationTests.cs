using System.IO;
using Microsoft.Win32;
using RDPDeck.Core.History;
using RDPDeck.Core.Launching;
using RDPDeck.Core.Models;
using RDPDeck.Core.Storage;
using RDPDeck.ViewModels;
using RDPDeck.Windows.Registry;
using Xunit;

namespace RDPDeck.Windows.Tests;

/// <summary>
/// Isolated Windows Registry integration tests for MRU deletion, backup, restoration,
/// and Servers branch protection. Uses a dedicated synthetic key under HKCU and never
/// touches the real Windows RDC history.
/// </summary>
public sealed class WindowsRdcHistoryIntegrationTests : IDisposable
{
    private readonly string _isolatedBasePath = $@"Software\RDPDeck_AutomatedTests\History_{Guid.NewGuid():N}";
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"rdpdeck-win-hist-{Guid.NewGuid():N}");

    private sealed class NoOpLauncher : IRdpLauncher
    {
        public LaunchResult Launch(ConnectionProfile profile) => new(true, "No-op");
    }

    private sealed class FakeProcessInspector(bool isRunning) : IRdcProcessInspector
    {
        public bool IsMstscRunning() => isRunning;
    }

    [Fact]
    public void WindowsMruStore_DeletesOnlyMatchingMruValues_NeverRenumberingOrTouchingServersBranch()
    {
        // Seed isolated synthetic Default + Servers registry trees
        using (var defaultKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{_isolatedBasePath}\Default"))
        {
            defaultKey.SetValue("MRU0", "DevHost.example.internal", RegistryValueKind.String);
            defaultKey.SetValue("MRU1", "192.0.2.42:3390", RegistryValueKind.String);
            defaultKey.SetValue("MRU2", "DEVHOST.EXAMPLE.INTERNAL:3389", RegistryValueKind.String);
            defaultKey.SetValue("MRU5", "[2001:db8::10]:3395", RegistryValueKind.String);
            defaultKey.SetValue("UnrelatedSetting", "DevHost.example.internal", RegistryValueKind.String);
        }

        byte[] certHash = [0xDE, 0xAD, 0xBE, 0xEF];
        using (var serverKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{_isolatedBasePath}\Servers\DevHost.example.internal"))
        {
            serverKey.SetValue("UsernameHint", @"CORP\alice", RegistryValueKind.String);
            serverKey.SetValue("CertHash", certHash, RegistryValueKind.Binary);
        }

        var mruStore = new WindowsRdcMruRegistryStore(_isolatedBasePath);
        var backupStore = new RdcHistoryBackupStore(Path.Combine(_tempDir, "Backups", "RdcHistory"));
        var historyManager = new RdcHistoryManager(mruStore, backupStore);
        var reader = new WindowsRdcRegistryReader(_isolatedBasePath);
        var configStore = new ConfigStore(Path.Combine(_tempDir, "Config"));

        var vm = new MainViewModel(
            configStore,
            reader,
            new NoOpLauncher(),
            startupManager: null,
            applyTheme: null,
            historyManager: historyManager,
            backupStore: backupStore,
            processInspector: new FakeProcessInspector(false));

        vm.Initialize();

        // Also add a manually configured profile for the same endpoint
        Assert.True(vm.AddManualConnection(
            "DevHost.example.internal",
            null,
            "Manual Admin Profile",
            @"CORP\admin",
            "Keep this profile",
            null,
            true,
            "terminal",
            new RdpConnectionOptions { AdminSession = true }).Success);

        var discovered = vm.Config.Connections.Single(c =>
            c.Source == ConnectionSource.Discovered && c.Host.Equals("DevHost.example.internal", StringComparison.OrdinalIgnoreCase));

        // Verify matching MRU entries detected (MRU0 and MRU2)
        var matches = vm.FindMatchingWindowsMruEntries(discovered);
        Assert.Equal(2, matches.Count);

        // Execute Remove from Windows RDC History
        var deleteResult = vm.RemoveFromWindowsRdcHistory(discovered.Id);
        Assert.Equal(RdcHistoryDeleteOutcome.Succeeded, deleteResult.Outcome);
        Assert.True(deleteResult.VerificationPassed);
        Assert.Equal(2, deleteResult.DeletedEntries.Count);
        Assert.True(File.Exists(deleteResult.BackupFilePath));

        // 1. Verify Default registry key still exists, MRU0 & MRU2 deleted, MRU1 & MRU5 NOT renumbered, UnrelatedSetting untouched!
        using (var defaultCheck = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{_isolatedBasePath}\Default", writable: false))
        {
            Assert.NotNull(defaultCheck);
            Assert.Null(defaultCheck!.GetValue("MRU0"));
            Assert.Null(defaultCheck.GetValue("MRU2"));
            Assert.Equal("192.0.2.42:3390", defaultCheck.GetValue("MRU1"));
            Assert.Equal("[2001:db8::10]:3395", defaultCheck.GetValue("MRU5"));
            Assert.Equal("DevHost.example.internal", defaultCheck.GetValue("UnrelatedSetting"));
        }

        // 2. Verify Servers branch (UsernameHint & CertHash) is 100% UNTOUCHED!
        using (var serverCheck = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{_isolatedBasePath}\Servers\DevHost.example.internal", writable: false))
        {
            Assert.NotNull(serverCheck);
            Assert.Equal(@"CORP\alice", serverCheck!.GetValue("UsernameHint"));
            Assert.Equal(certHash, serverCheck.GetValue("CertHash") as byte[]);
        }

        // 3. Verify manual profile for the same endpoint was preserved and discovered connection does not reappear on Refresh
        Assert.Contains(vm.Config.Connections, c => c.Source == ConnectionSource.Manual && c.FriendlyName == "Manual Admin Profile");
        Assert.DoesNotContain(vm.Config.Connections, c => c.Source == ConnectionSource.Discovered && c.Host.Equals("DevHost.example.internal", StringComparison.OrdinalIgnoreCase));
        vm.RefreshHistory();
        Assert.DoesNotContain(vm.Config.Connections, c => c.Source == ConnectionSource.Discovered && c.Host.Equals("DevHost.example.internal", StringComparison.OrdinalIgnoreCase));

        // 4. Verify backup restoration & conflict protection against real Windows Registry
        using (var defaultWrite = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{_isolatedBasePath}\Default", writable: true))
        {
            defaultWrite!.SetValue("MRU0", "occupied-by-new-host.example.internal", RegistryValueKind.String);
        }

        var backups = vm.ListRdcHistoryBackups();
        Assert.Single(backups);
        var restoreResult = vm.RestoreRdcHistoryBackup(backups[0].Document);

        Assert.True(restoreResult.SucceededWithoutErrors);
        Assert.Equal(1, restoreResult.RestoredCount); // MRU2 restored
        Assert.Single(restoreResult.Conflicts);       // MRU0 conflict preserved
        Assert.Equal("MRU0", restoreResult.Conflicts[0].ValueName);

        using (var defaultAfterRestore = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{_isolatedBasePath}\Default", writable: false))
        {
            Assert.Equal("occupied-by-new-host.example.internal", defaultAfterRestore!.GetValue("MRU0"));
            Assert.Equal("DEVHOST.EXAMPLE.INTERNAL:3389", defaultAfterRestore.GetValue("MRU2"));
        }

        // 5. Verify restoring local deleted exclusion works independently
        Assert.Single(vm.DeletedExclusions);
        vm.RestoreDeletedExclusion(vm.DeletedExclusions[0].NormalizedKey);
        Assert.Empty(vm.DeletedExclusions);
        Assert.Contains(vm.Config.Connections, c => c.Source == ConnectionSource.Discovered && c.Host.Equals("DevHost.example.internal", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void WindowsMruStore_RefusesNonMruValueNames()
    {
        var mruStore = new WindowsRdcMruRegistryStore(_isolatedBasePath);

        Assert.Throws<InvalidOperationException>(() => mruStore.DeleteMruValue("UsernameHint"));
        Assert.Throws<InvalidOperationException>(() => mruStore.DeleteMruValue("MRU"));
        Assert.Throws<InvalidOperationException>(() => mruStore.DeleteMruValue("MRU-1"));
        Assert.Throws<InvalidOperationException>(() => mruStore.WriteMruValue("NotMru", RdcMruValueKind.String, "192.0.2.1"));
        Assert.Throws<InvalidOperationException>(() => mruStore.ReadSingleMruValue("Servers"));
    }

    [Fact]
    public void WindowsRdcProcessInspector_DetectsProcessStateWithoutThrowing()
    {
        var inspector = new Windows.Integration.WindowsRdcProcessInspector();
        // Should return cleanly without elevating or terminating anything
        _ = inspector.IsMstscRunning();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }

        try
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(_isolatedBasePath, throwOnMissingSubKey: false);
        }
        catch
        {
            // Ignore cleanup failure
        }
    }
}
