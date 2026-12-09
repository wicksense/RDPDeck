using System.IO;
using System.Reflection;
using Microsoft.Win32;
using RDPDeck.Core.History;
using RDPDeck.Core.Launching;
using RDPDeck.Core.Models;
using RDPDeck.Core.Storage;
using RDPDeck.ViewModels;
using RDPDeck.Windows.Integration;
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
        var historyManager = new RdcHistoryManager(
            mruStore,
            backupStore,
            crossProcessLockFactory: () => mruStore.AcquireCrossProcessLock(),
            requireTransactionalMutations: true);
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

        // Execute Remove from Windows RDC History (completely independent of RDPDeck local config!)
        var configJsonBeforeHistoryDelete = File.ReadAllText(configStore.ConfigFilePath);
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

        // 3. Verify Windows RDC history removal NEVER mutated RDPDeck local profiles, exclusions, or config.json!
        Assert.Contains(vm.Config.Connections, c => c.Source == ConnectionSource.Manual && c.FriendlyName == "Manual Admin Profile");
        Assert.Contains(vm.Config.Connections, c => c.Source == ConnectionSource.Discovered && c.Host.Equals("DevHost.example.internal", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(vm.Config.DeletedDiscoveredExclusions);
        Assert.Equal(configJsonBeforeHistoryDelete, File.ReadAllText(configStore.ConfigFilePath));

        // 4. Verify Delete from RDPDeck works independently: removes only the discovered tile,
        // persists local exclusion so RefreshHistory does NOT resurrect it from Servers, and never modifies the registry!
        Assert.True(vm.DeleteConnectionFromRdpDeck(discovered).Success);
        Assert.Contains(vm.Config.Connections, c => c.Source == ConnectionSource.Manual && c.FriendlyName == "Manual Admin Profile");
        Assert.DoesNotContain(vm.Config.Connections, c => c.Source == ConnectionSource.Discovered && c.Host.Equals("DevHost.example.internal", StringComparison.OrdinalIgnoreCase));
        vm.RefreshHistory();
        Assert.DoesNotContain(vm.Config.Connections, c => c.Source == ConnectionSource.Discovered && c.Host.Equals("DevHost.example.internal", StringComparison.OrdinalIgnoreCase));

        // 5. Verify backup restoration & conflict protection against real Windows Registry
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

        // 6. Verify restoring local deleted exclusion works independently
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

    [Fact]
    public void Rdp004_WindowsMruStore_RestoreNeverOverwritesDwordBinaryMultiStringOrBlankValues()
    {
        byte[] binaryBytes = [0x01, 0x02, 0x03, 0x04];
        string[] multiStr = ["host1.example", "host2.example"];

        using (var defaultKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{_isolatedBasePath}\Default"))
        {
            defaultKey.SetValue("MRU0", 12345, RegistryValueKind.DWord);
            defaultKey.SetValue("MRU1", binaryBytes, RegistryValueKind.Binary);
            defaultKey.SetValue("MRU2", multiStr, RegistryValueKind.MultiString);
            defaultKey.SetValue("MRU3", string.Empty, RegistryValueKind.String);
            defaultKey.SetValue("MRU4", "   \t  ", RegistryValueKind.String);
            // MRU5 intentionally absent — should be restored
        }

        var mruStore = new WindowsRdcMruRegistryStore(_isolatedBasePath);
        var backupStore = new RdcHistoryBackupStore(Path.Combine(_tempDir, "Backups", "RdcHistory"));
        var historyManager = new RdcHistoryManager(
            mruStore,
            backupStore,
            crossProcessLockFactory: () => mruStore.AcquireCrossProcessLock(),
            requireTransactionalMutations: true);

        var backupDoc = new RdcHistoryBackupDocument
        {
            TargetEndpoint = "restored.example",
            Entries =
            [
                new RdcHistoryBackupEntry { ValueName = "MRU0", ValueKind = RdcMruValueKind.String, EndpointValue = "restored.example" },
                new RdcHistoryBackupEntry { ValueName = "MRU1", ValueKind = RdcMruValueKind.String, EndpointValue = "restored.example" },
                new RdcHistoryBackupEntry { ValueName = "MRU2", ValueKind = RdcMruValueKind.String, EndpointValue = "restored.example" },
                new RdcHistoryBackupEntry { ValueName = "MRU3", ValueKind = RdcMruValueKind.String, EndpointValue = "restored.example" },
                new RdcHistoryBackupEntry { ValueName = "MRU4", ValueKind = RdcMruValueKind.String, EndpointValue = "restored.example" },
                new RdcHistoryBackupEntry { ValueName = "MRU5", ValueKind = RdcMruValueKind.String, EndpointValue = "restored.example" }
            ]
        };

        var restore = historyManager.RestoreBackup(backupDoc);

        Assert.True(restore.SucceededWithoutErrors);
        Assert.Equal(1, restore.RestoredCount);
        Assert.Equal(5, restore.Conflicts.Count);

        using var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{_isolatedBasePath}\Default", writable: false)!;
        Assert.Equal(RegistryValueKind.DWord, check.GetValueKind("MRU0"));
        Assert.Equal(12345, check.GetValue("MRU0"));
        Assert.Equal(RegistryValueKind.Binary, check.GetValueKind("MRU1"));
        Assert.Equal(binaryBytes, check.GetValue("MRU1") as byte[]);
        Assert.Equal(RegistryValueKind.MultiString, check.GetValueKind("MRU2"));
        Assert.Equal(multiStr, check.GetValue("MRU2") as string[]);
        Assert.Equal(RegistryValueKind.String, check.GetValueKind("MRU3"));
        Assert.Equal(string.Empty, check.GetValue("MRU3") as string);
        Assert.Equal(RegistryValueKind.String, check.GetValueKind("MRU4"));
        Assert.Equal("   \t  ", check.GetValue("MRU4") as string);
        Assert.Equal("restored.example", check.GetValue("MRU5") as string);
    }

    [Fact]
    public void Rdp003_WindowsMruStore_CrossProcessMutexSerializesAndMstscBlocksMutation()
    {
        using (var defaultKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{_isolatedBasePath}\Default"))
        {
            defaultKey.SetValue("MRU0", "locked.example", RegistryValueKind.String);
        }

        var mruStore = new WindowsRdcMruRegistryStore(_isolatedBasePath);
        var backupStore = new RdcHistoryBackupStore(Path.Combine(_tempDir, "Backups", "RdcHistory"));

        // 1. Verify cross-process named Mutex blocks acquisition from a distinct OS thread/instance
        // (Note: Windows Mutex is thread-reentrant, so use a dedicated Thread rather than Task.Run)
        using (var heldLease = mruStore.AcquireCrossProcessLock(TimeSpan.FromSeconds(2)))
        {
            var timedOut = false;
            var worker = new Thread(() =>
            {
                try
                {
                    using var second = mruStore.AcquireCrossProcessLock(TimeSpan.FromMilliseconds(150));
                }
                catch (TimeoutException)
                {
                    timedOut = true;
                }
            });
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(5)));
            Assert.True(timedOut, "Second named-mutex acquisition from another thread should time out while first holds the lock.");
        }

        // 2. Verify running mstsc.exe causes hard refusal without modifying synthetic registry
        var blockingManager = new RdcHistoryManager(
            mruStore,
            backupStore,
            processInspector: new FakeProcessInspector(isRunning: true),
            crossProcessLockFactory: () => mruStore.AcquireCrossProcessLock());

        var blocked = blockingManager.DeleteMatchingEntries("locked.example");
        Assert.Equal(RdcHistoryDeleteOutcome.RdcProcessRunning, blocked.Outcome);

        using var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{_isolatedBasePath}\Default", writable: false)!;
        Assert.Equal("locked.example", check.GetValue("MRU0"));
    }

    [Fact]
    public void Rdp001_Rdp005_DecoupledHistoryRemovalNeverTouchesConfigAndLegacyJournalIsPreservedUntouched()
    {
        using (var defaultKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{_isolatedBasePath}\Default"))
        {
            defaultKey.SetValue("MRU0", "persist-fail.example", RegistryValueKind.String);
        }

        using (var srvKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{_isolatedBasePath}\Servers\persist-fail.example"))
        {
            srvKey.SetValue("UsernameHint", @"CORP\bob", RegistryValueKind.String);
        }

        var configDir = Path.Combine(_tempDir, "ConfigLockTest");
        var backupDir = Path.Combine(_tempDir, "Backups", "RdcHistory");
        var configStore = new ConfigStore(configDir);
        var mruStore = new WindowsRdcMruRegistryStore(_isolatedBasePath);
        var backupStore = new RdcHistoryBackupStore(backupDir);
        var processInspector = new FakeProcessInspector(isRunning: false);
        var historyManager = new RdcHistoryManager(
            mruStore,
            backupStore,
            processInspector: processInspector,
            crossProcessLockFactory: () => mruStore.AcquireCrossProcessLock(),
            requireTransactionalMutations: true);
        var reader = new WindowsRdcRegistryReader(_isolatedBasePath);

        var vm = new MainViewModel(configStore, reader, new NoOpLauncher(), null, null, historyManager, backupStore, processInspector);
        vm.Initialize();

        var discovered = vm.Config.Connections.Single(c => c.Host == "persist-fail.example");
        var (ok, target, err) = vm.CreateConfirmedHistoryRemovalTarget(discovered);
        Assert.True(ok, err);

        // 1. Even while config.json is exclusively locked, RemoveFromWindowsRdcHistory succeeds cleanly
        // because Windows RDC history removal is completely decoupled from local config.json persistence!
        using (var lockStream = new FileStream(configStore.ConfigFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = vm.RemoveFromWindowsRdcHistory(target!);
            Assert.Equal(RdcHistoryDeleteOutcome.Succeeded, result.Outcome);
            Assert.True(result.Succeeded);
            Assert.False(vm.HasPendingConfigSave);
            Assert.False(File.Exists(Path.Combine(configDir, LegacyPendingExclusionInspector.LegacyFileName)));
            Assert.Contains(vm.Config.Connections, c => ReferenceEquals(c, discovered));

            // 2. Ordinary local DeleteConnectionFromRdpDeck while config.json is locked reports truthful save failure!
            var localDelete = vm.DeleteConnectionFromRdpDeck(discovered);
            Assert.False(localDelete.Success);
            Assert.Equal(StatusSeverity.Error, vm.StatusSeverity);
            Assert.True(vm.HasPendingConfigSave);
        }

        // RetrySaveConfig succeeds once lock is released
        var retry = vm.RetrySaveConfig();
        Assert.True(retry.Success);
        Assert.False(vm.HasPendingConfigSave);

        // 3. Seed a legacy pending-exclusions.json with a stale profile ID referencing an unrelated endpoint
        var retained = new ConnectionProfile
        {
            Id = "retained-id",
            FriendlyName = "Unrelated Host",
            OriginalEndpoint = "unrelated.example",
            Host = "unrelated.example"
        };
        configStore.Save(new RdpDeckConfig
        {
            Preferences = new AppPreferences { AutoDiscoverRdcHistory = false },
            Connections = [retained]
        });

        var legacyPath = Path.Combine(configDir, LegacyPendingExclusionInspector.LegacyFileName);
        const string legacyJson = """{"schemaVersion":1,"pendingExclusions":[{"profileId":"retained-id","originalEndpoint":"old-target.example"}]}""";
        File.WriteAllText(legacyPath, legacyJson);

        var vmRestarted = new MainViewModel(configStore, reader, new NoOpLauncher(), null, null, historyManager, backupStore, processInspector);
        vmRestarted.Initialize();

        // Legacy file MUST be preserved untouched, no stale replay occurs, unrelated profile survives, explicit warning surfaced!
        Assert.True(vmRestarted.HasLegacyPendingJournal);
        Assert.Equal(StatusSeverity.Warning, vmRestarted.StatusSeverity);
        Assert.Equal(legacyJson, File.ReadAllText(legacyPath));
        Assert.Contains(vmRestarted.Config.Connections, c => c.Id == "retained-id" && c.Host == "unrelated.example");
        Assert.Empty(vmRestarted.Config.DeletedDiscoveredExclusions);
    }

    [Fact]
    public void Rdp003_ProductionRdcHistoryManager_PreservesExternalConcurrentWritersAcrossDeleteAndRestore()
    {
        // End-to-end production stress test exercising the REAL RdcHistoryManager + WindowsRdcMruRegistryStore
        // (with requireTransactionalMutations: true + cross-process named Mutex) against an uncoordinated
        // external non-transacted registry writer!
        using (Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{_isolatedBasePath}\Default")) { }

        var mruStore = new WindowsRdcMruRegistryStore(_isolatedBasePath);
        var backupStore = new RdcHistoryBackupStore(Path.Combine(_tempDir, "Backups", "RdcHistory"));
        var manager = new RdcHistoryManager(
            mruStore,
            backupStore,
            processInspector: new FakeProcessInspector(isRunning: false),
            crossProcessLockFactory: () => mruStore.AcquireCrossProcessLock(),
            requireTransactionalMutations: true);

        // 1. Delete linearizability under live external writer (50 contested rounds)
        var lostExternal = 0;
        for (var i = 0; i < 50; i++)
        {
            using (var seed = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{_isolatedBasePath}\Default", writable: true)!)
            {
                seed.SetValue("MRU0", "prod-target.example", RegistryValueKind.String);
            }

            using var barrier = new Barrier(2);
            var spin = (i % 8) * 60;
            var externalWriter = new Thread(() =>
            {
                barrier.SignalAndWait();
                Thread.SpinWait(spin);
                using var ext = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{_isolatedBasePath}\Default", writable: true)!;
                ext.SetValue("MRU0", "external-winner.example", RegistryValueKind.String);
            });
            externalWriter.Start();

            barrier.SignalAndWait();
            _ = manager.DeleteMatchingEntries("prod-target.example");
            externalWriter.Join();

            using var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{_isolatedBasePath}\Default", writable: false)!;
            if (!string.Equals(check.GetValue("MRU0") as string, "external-winner.example", StringComparison.Ordinal))
            {
                lostExternal++;
            }
        }
        Assert.Equal(0, lostExternal);

        // 2. Restore linearizability under live external writer (50 contested rounds)
        var backupDoc = new RdcHistoryBackupDocument
        {
            TargetEndpoint = "prod-restored.example",
            Entries = [new RdcHistoryBackupEntry { ValueName = "MRU0", ValueKind = RdcMruValueKind.String, EndpointValue = "prod-restored.example" }]
        };

        var overwroteExternal = 0;
        for (var i = 0; i < 50; i++)
        {
            using (var seed = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{_isolatedBasePath}\Default", writable: true)!)
            {
                seed.DeleteValue("MRU0", throwOnMissingValue: false);
            }

            using var barrier = new Barrier(2);
            var spin = (i % 8) * 60;
            var externalWriter = new Thread(() =>
            {
                barrier.SignalAndWait();
                Thread.SpinWait(spin);
                using var ext = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{_isolatedBasePath}\Default", writable: true)!;
                ext.SetValue("MRU0", "external-occupied.example", RegistryValueKind.String);
            });
            externalWriter.Start();

            barrier.SignalAndWait();
            _ = manager.RestoreBackup(backupDoc);
            externalWriter.Join();

            using var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{_isolatedBasePath}\Default", writable: false)!;
            if (!string.Equals(check.GetValue("MRU0") as string, "external-occupied.example", StringComparison.Ordinal))
            {
                overwroteExternal++;
            }
        }
        Assert.Equal(0, overwroteExternal);
    }

    [Fact]
    public void H004_WindowsTrayIcon_AppendMenuWUsesPointerSizedUIntPtrParameter()
    {
        var method = typeof(WindowsTrayIcon).GetMethod("AppendMenuW", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var parameters = method!.GetParameters();
        Assert.Equal(4, parameters.Length);
        Assert.Equal(typeof(nuint), parameters[2].ParameterType);
        Assert.Equal(8, IntPtr.Size); // 64-bit native x64 or ARM64 process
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
