using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using RDPDeck.Core.Discovery;
using RDPDeck.Core.History;
using RDPDeck.Core.Launching;
using RDPDeck.Core.Models;
using RDPDeck.Core.Storage;
using RDPDeck.Core.Validation;
using RDPDeck.ViewModels;
using RDPDeck.Windows.Registry;
using Xunit;

namespace RDPDeck.Windows.Tests;

/// <summary>
/// Native Windows x64 / ARM64 integration regressions executing against isolated synthetic HKCU
/// registry keys (never touching the real Terminal Server Client branch, real credentials, or mstsc.exe).
///
/// Includes all 12 independent follow-up reviewer native Windows regression cases plus deterministic
/// native KTM/TxR rollback tests (exact value change, kind change, multi-value rollback, concurrent
/// key deletion/replacement, and decoupled ViewModel/FU-003/FU-004 assertions).
/// </summary>
public sealed class FollowUpNativeSecurityRegressionTests : IDisposable
{
    private readonly string _isolatedBasePath = $@"Software\RDPDeck_AutomatedTests\FollowUp_{Guid.NewGuid():N}";
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"rdpdeck-win-followup-{Guid.NewGuid():N}");

    private string DefaultPath => $@"{_isolatedBasePath}\Default";
    private string ServersSentinelPath => $@"{_isolatedBasePath}\Servers\sentinel.example";

    public FollowUpNativeSecurityRegressionTests()
    {
        Directory.CreateDirectory(_tempDir);
        SeedSentinels();
    }

    private void SeedSentinels()
    {
        using (var def = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(DefaultPath))
        {
            def.SetValue("UnrelatedMetadata", "keep-verbatim", RegistryValueKind.String);
        }

        using (var srv = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(ServersSentinelPath))
        {
            srv.SetValue("UsernameHint", @"CORP\sentinel", RegistryValueKind.String);
        }
    }

    private void AssertSentinelsUntouched()
    {
        using var def = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false);
        Assert.NotNull(def);
        Assert.Equal("keep-verbatim", def!.GetValue("UnrelatedMetadata", null, RegistryValueOptions.DoNotExpandEnvironmentNames));

        using var srv = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(ServersSentinelPath, writable: false);
        Assert.NotNull(srv);
        Assert.Equal(@"CORP\sentinel", srv!.GetValue("UsernameHint", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
    }

    private void SetDefault(string name, object value, RegistryValueKind kind)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(DefaultPath);
        k.SetValue(name, value, kind);
    }

    private object? ReadDefault(string name)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false);
        return k?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    }

    private RegistryValueKind ReadDefaultKind(string name)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false)!;
        return k.GetValueKind(name);
    }

    private WindowsRdcMruRegistryStore CreateStore() => new(_isolatedBasePath);

    private RdcHistoryManager CreateManager(Action? afterBackup = null) =>
        new(
            CreateStore(),
            new HookBackupStore(new RdcHistoryBackupStore(Path.Combine(_tempDir, Guid.NewGuid().ToString("N"))), afterBackup),
            requireTransactionalMutations: true);

    // -------------------------------------------------------------------------
    // Reviewer's 12 Native Windows Regression Cases (exact parity + sentinels)
    // -------------------------------------------------------------------------

    [Fact]
    public void Case01_NormalMultipleDelete_PositiveControl()
    {
        SetDefault("MRU0", "target.example", RegistryValueKind.String);
        SetDefault("MRU1", "target.example:3389", RegistryValueKind.ExpandString);
        SetDefault("MRU2", "unrelated.example", RegistryValueKind.String);

        var result = CreateManager().DeleteMatchingEntries("target.example");

        Assert.True(result.Succeeded, $"Expected Succeeded but got {result.Outcome}: {result.ErrorDetail}");
        Assert.True(result.VerificationPassed);
        Assert.Equal(2, result.DeletedEntries.Count);
        Assert.Null(ReadDefault("MRU0"));
        Assert.Null(ReadDefault("MRU1"));
        Assert.Equal("unrelated.example", ReadDefault("MRU2"));
        AssertSentinelsUntouched();
    }

    [Fact]
    public void Case02_ExactRawChangeAfterBackup_MustAbortAndPreserveReplacement()
    {
        SetDefault("MRU0", "target.example", RegistryValueKind.String);

        var result = CreateManager(() => SetDefault("MRU0", "TARGET.EXAMPLE:3389", RegistryValueKind.String))
            .DeleteMatchingEntries("target.example");

        Assert.Equal(RdcHistoryDeleteOutcome.ConcurrencyConflict, result.Outcome);
        Assert.False(result.Succeeded);
        Assert.Empty(result.DeletedEntries);
        Assert.Equal("TARGET.EXAMPLE:3389", ReadDefault("MRU0"));
        Assert.Equal(RegistryValueKind.String, ReadDefaultKind("MRU0"));
        AssertSentinelsUntouched();
    }

    [Fact]
    public void Case03_ExactKindChangeAfterBackup_MustAbortAndPreserveReplacement()
    {
        SetDefault("MRU0", "target.example", RegistryValueKind.String);

        var result = CreateManager(() => SetDefault("MRU0", "target.example", RegistryValueKind.ExpandString))
            .DeleteMatchingEntries("target.example");

        Assert.Equal(RdcHistoryDeleteOutcome.ConcurrencyConflict, result.Outcome);
        Assert.False(result.Succeeded);
        Assert.Empty(result.DeletedEntries);
        Assert.Equal("target.example", ReadDefault("MRU0"));
        Assert.Equal(RegistryValueKind.ExpandString, ReadDefaultKind("MRU0"));
        AssertSentinelsUntouched();
    }

    [Fact]
    public void Case04_MultipleDeleteOneChanged_MustRollbackAllStagedDeletes()
    {
        SetDefault("MRU0", "target.example", RegistryValueKind.String);
        SetDefault("MRU1", "target.example", RegistryValueKind.String);

        var result = CreateManager(() => SetDefault("MRU1", "TARGET.EXAMPLE:3389", RegistryValueKind.String))
            .DeleteMatchingEntries("target.example");

        Assert.Equal(RdcHistoryDeleteOutcome.ConcurrencyConflict, result.Outcome);
        Assert.False(result.Succeeded);
        Assert.Empty(result.DeletedEntries);
        Assert.Equal("target.example", ReadDefault("MRU0"));
        Assert.Equal("TARGET.EXAMPLE:3389", ReadDefault("MRU1"));
        AssertSentinelsUntouched();
    }

    [Fact]
    public void Case05_MovedTargetSlot_MustNotReportVerifiedNothingRemains()
    {
        SetDefault("MRU0", "target.example", RegistryValueKind.String);

        var result = CreateManager(() =>
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true)!;
            key.DeleteValue("MRU0");
            key.SetValue("MRU1", "target.example", RegistryValueKind.String);
        }).DeleteMatchingEntries("target.example");

        Assert.Equal("target.example", ReadDefault("MRU1"));
        Assert.False(result.VerificationPassed);
        Assert.Equal(RdcHistoryDeleteOutcome.ConcurrencyConflict, result.Outcome);
        Assert.NotEqual(RdcHistoryDeleteOutcome.NothingToDelete, result.Outcome);
        AssertSentinelsUntouched();
    }

    public static IEnumerable<object[]> OccupiedRestoreCases()
    {
        yield return ["DWord", RegistryValueKind.DWord, 123];
        yield return ["Binary", RegistryValueKind.Binary, new byte[] { 1, 2, 3 }];
        yield return ["MultiString", RegistryValueKind.MultiString, new[] { "original", "preserve" }];
        yield return ["EmptyString", RegistryValueKind.String, ""];
        yield return ["WhitespaceString", RegistryValueKind.String, "  "];
        yield return ["ExpandStringUnrelated", RegistryValueKind.ExpandString, "unrelated.example"];
        // Also verify same normalized endpoint with different kind or raw casing is preserved as a conflict
        yield return ["ExpandStringSameText", RegistryValueKind.ExpandString, "target.example"];
        yield return ["StringDifferentRawCasing", RegistryValueKind.String, "TARGET.EXAMPLE:3389"];
    }

    [Theory]
    [MemberData(nameof(OccupiedRestoreCases))]
    public void Cases06To11_RestorePreservesOccupiedSlotsVerbatim(string label, RegistryValueKind kind, object value)
    {
        Assert.False(string.IsNullOrEmpty(label));
        SetDefault("MRU0", value, kind);
        var beforeSerialized = JsonSerializer.Serialize(ReadDefault("MRU0"));

        var entry = new RdcHistoryBackupEntry
        {
            ValueName = "MRU0",
            ValueKind = RdcMruValueKind.String,
            EndpointValue = "target.example"
        };
        var parsed = EndpointParser.TryParse("target.example").Endpoint!;
        var result = CreateStore().TryRestoreEntryIfAbsentAtomically(entry, parsed);

        Assert.Equal(AtomicMruMutationStatus.ConflictDetected, result.Status);
        Assert.Equal(kind, ReadDefaultKind("MRU0"));
        Assert.Equal(beforeSerialized, JsonSerializer.Serialize(ReadDefault("MRU0")));
        AssertSentinelsUntouched();
    }

    [Fact]
    public void Case12_RestoreAbsentSlot_PositiveControl()
    {
        var entry = new RdcHistoryBackupEntry
        {
            ValueName = "MRU0",
            ValueKind = RdcMruValueKind.String,
            EndpointValue = "target.example"
        };
        var parsed = EndpointParser.TryParse("target.example").Endpoint!;

        var result = CreateStore().TryRestoreEntryIfAbsentAtomically(entry, parsed);

        Assert.Equal(AtomicMruMutationStatus.Committed, result.Status);
        Assert.Equal("target.example", ReadDefault("MRU0"));
        Assert.Equal(RegistryValueKind.String, ReadDefaultKind("MRU0"));
        AssertSentinelsUntouched();
    }

    // -------------------------------------------------------------------------
    // Additional Deterministic Native KTM/TxR & ViewModel Regressions
    // -------------------------------------------------------------------------

    [Fact]
    public void NativeTxR_ConcurrentKeyDeletionAndReplacementAfterEnlistment_AbortsAndPreservesReplacement()
    {
        // Deterministic test exercising real KTM/TxR key deletion & recreation between enlistment and commit.
        SetDefault("MRU0", "target.example", RegistryValueKind.String);

        Assert.True(WindowsTransactionalRegistry.TryBeginTransaction("RDPDeck KeyReplace Test", out var tx, out var beginErr), $"Begin failed: {beginErr}");
        using (tx)
        {
            Assert.True(
                WindowsTransactionalRegistry.TryOpenCurrentUserSubKeyTransacted(tx, DefaultPath, WindowsTransactionalRegistry.KeyReadWrite, out var txKey, out var openErr),
                $"Open transacted failed: {openErr}");

            using (txKey)
            {
                // Enlist a write UoW inside the transaction
                txKey.DeleteValue("MRU0", throwOnMissingValue: true);

                // External non-transacted writer deletes and recreates the Default key with replacement data!
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(DefaultPath, throwOnMissingSubKey: false);
                using (var recreated = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(DefaultPath))
                {
                    recreated.SetValue("UnrelatedMetadata", "keep-verbatim", RegistryValueKind.String);
                    recreated.SetValue("MRU0", "replacement.example", RegistryValueKind.String);
                }
            }

            // Commit MUST fail (transaction aborted by KTM/CM) and replacement data MUST survive intact!
            var committed = WindowsTransactionalRegistry.TryCommitTransaction(tx, out var commitErr);
            Assert.False(committed);
            Assert.NotEqual(0, commitErr);
        }

        Assert.Equal("replacement.example", ReadDefault("MRU0"));
        AssertSentinelsUntouched();
    }

    [Fact]
    public void NativeWin_Fu004_UninspectableOversizedAssociatedRdpFileRefusesLaunch()
    {
        var configStore = new ConfigStore(Path.Combine(_tempDir, "fu004-cfg"));
        var backupStore = new RdcHistoryBackupStore(Path.Combine(_tempDir, "fu004-bak"));
        var oversizedPath = Path.Combine(_tempDir, "oversized-associated.rdp");
        File.WriteAllText(oversizedPath, "full address:s:unrelated.example\n" + new string('x', 300_000));

        var profile = new ConnectionProfile
        {
            Id = "assoc-1",
            FriendlyName = "Direct File",
            OriginalEndpoint = "target.example",
            Host = "target.example",
            RdpOptions = new RdpConnectionOptions
            {
                AssociatedRdpFilePath = oversizedPath,
                AssociatedRdpFileSha256 = new string('a', 64)
            }
        };
        configStore.Save(new RdpDeckConfig
        {
            Preferences = new AppPreferences { AutoDiscoverRdcHistory = false },
            Connections = [profile]
        });

        var launcher = new CaptureLauncher();
        var vm = new MainViewModel(
            configStore,
            new EmptyRegistryReader(),
            launcher,
            historyManager: new RdcHistoryManager(CreateStore(), backupStore, requireTransactionalMutations: true),
            backupStore: backupStore);
        vm.Initialize();

        var tile = new ConnectionTileViewModel(vm.Config.Connections.Single(), null, []);
        var result = vm.LaunchConnection(tile);

        Assert.False(result.Launched);
        Assert.False(launcher.WasCalled);
        Assert.Equal(StatusSeverity.Error, vm.StatusSeverity);
        Assert.Contains("could not be inspected", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NativeWin_Fu003_MergeExceeding200GroupsRejectedWithoutCorruptingDiskOrMemory()
    {
        var configStore = new ConfigStore(Path.Combine(_tempDir, "fu003-cfg"));
        var backupStore = new RdcHistoryBackupStore(Path.Combine(_tempDir, "fu003-bak"));
        var initial = new RdpDeckConfig
        {
            Preferences = new AppPreferences { AutoDiscoverRdcHistory = false },
            Groups = Enumerable.Range(0, ConfigValidator.MaxGroups)
                .Select(i => new ConnectionGroup { Id = $"g{i}", Name = $"Group {i}" })
                .ToList()
        };
        configStore.Save(initial);

        var vm = new MainViewModel(
            configStore,
            new EmptyRegistryReader(),
            new CaptureLauncher(),
            historyManager: new RdcHistoryManager(CreateStore(), backupStore, requireTransactionalMutations: true),
            backupStore: backupStore);
        vm.Initialize();

        var portability = new ConfigPortabilityService();
        var extraImport = portability.ParseAndValidateImport(
            JsonSerializer.Serialize(new RdpDeckConfig { Groups = [new ConnectionGroup { Id = "extra", Name = "Extra" }] }, ConfigStore.JsonOptions));
        Assert.True(extraImport.IsValid);

        var (_, saveResult) = vm.ApplyConfigurationMerge(extraImport.Config!);
        Assert.False(saveResult.Success);
        Assert.Equal(StatusSeverity.Error, vm.StatusSeverity);
        Assert.Equal(ConfigValidator.MaxGroups, vm.Config.Groups.Count);

        var reloaded = configStore.Load();
        Assert.False(reloaded.WasCorrupted);
        Assert.Equal(ConfigValidator.MaxGroups, reloaded.Config.Groups.Count);
    }

    private sealed class EmptyRegistryReader : IRdcRegistryReader
    {
        public RawRdcHistorySnapshot ReadCurrentUserHistory() => RawRdcHistorySnapshot.Empty;
    }

    private sealed class CaptureLauncher : IRdpLauncher
    {
        public bool WasCalled { get; private set; }
        public LaunchResult Launch(ConnectionProfile profile)
        {
            WasCalled = true;
            return new LaunchResult(true, "Captured");
        }
    }

    private sealed class HookBackupStore(IRdcHistoryBackupStore inner, Action? afterBackup) : IRdcHistoryBackupStore
    {
        public string BackupDirectory => inner.BackupDirectory;
        public string CreateBackup(RdcHistoryBackupDocument document)
        {
            var path = inner.CreateBackup(document);
            afterBackup?.Invoke();
            return path;
        }
        public IReadOnlyList<RdcHistoryBackupInfo> ListBackups() => inner.ListBackups();
        public (bool IsValid, RdcHistoryBackupDocument? Document, string? ErrorMessage) LoadBackup(string filePath) => inner.LoadBackup(filePath);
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
