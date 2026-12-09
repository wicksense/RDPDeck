using System.Runtime.InteropServices;
using Microsoft.Win32;
using RDPDeck.Core.History;
using RDPDeck.Windows.Registry;
using Xunit;
using Xunit.Abstractions;

namespace RDPDeck.Windows.Tests;

/// <summary>
/// Isolated proof-of-concept and empirical validation suite for Windows Transactional Registry
/// (TxR / KTM: CreateTransaction, RegOpenKeyTransactedW, RegCreateKeyTransactedW, CommitTransaction,
/// RollbackTransaction) under synthetic HKCU keys on Windows 11 x64 and ARM64 (RDP-003).
/// Never touches real Windows RDC history.
/// </summary>
public sealed class WindowsTransactionalRegistryPocTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _isolatedBasePath = $@"Software\RDPDeck_AutomatedTests\TxR_{Guid.NewGuid():N}";
    private string DefaultPath => $@"{_isolatedBasePath}\Default";
    private string ServersPath => $@"{_isolatedBasePath}\Servers\dev.example";

    public WindowsTransactionalRegistryPocTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private void Report(string scenario, string detail)
    {
        var arch = RuntimeInformation.ProcessArchitecture;
        var os = RuntimeInformation.OSDescription;
        var line = $"[TXR-EMPIRICAL][{arch}] {scenario}: {detail} (OS={os})";
        _output.WriteLine(line);
    }

    [Fact]
    public void TxR_01_BasicUnprivilegedDeleteAndRestore_UnderSyntheticHkcu()
    {
        using (var seed = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(DefaultPath))
        {
            seed.SetValue("MRU0", "target.example", RegistryValueKind.String);
            seed.SetValue("MRU1", "keep.example", RegistryValueKind.String);
        }

        using (var srv = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(ServersPath))
        {
            srv.SetValue("UsernameHint", @"CORP\alice", RegistryValueKind.String);
        }

        var began = WindowsTransactionalRegistry.TryBeginTransaction("RDPDeck-PoC-01", out var tx, out var beginErr);
        Report("01-BeginTransaction", $"began={began}, err={beginErr}");
        Assert.True(began, $"CreateTransaction failed with Win32 error {beginErr}");
        Assert.NotNull(tx);

        using (tx)
        {
            var opened = WindowsTransactionalRegistry.TryOpenCurrentUserSubKeyTransacted(
                tx, DefaultPath, WindowsTransactionalRegistry.KeyReadWrite, out var txKey, out var openErr);
            Report("01-OpenKeyTransacted", $"opened={opened}, err={openErr}");

            if (!opened || txKey is null)
            {
                // Record exact OS failure code (e.g., ERROR_RM_NOT_ACTIVE = 6801) rather than masking it
                Report("01-Result", $"UNSUPPORTED_OR_RM_INACTIVE openErr={openErr}");
                return;
            }

            using (txKey)
            {
                var before = txKey.GetValue("MRU0", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                Assert.Equal("target.example", before);
                txKey.DeleteValue("MRU0", throwOnMissingValue: false);
            }

            var committed = WindowsTransactionalRegistry.TryCommitTransaction(tx, out var commitErr);
            Report("01-CommitDelete", $"committed={committed}, err={commitErr}");
            Assert.True(committed, $"CommitTransaction failed with Win32 error {commitErr}");
        }

        using (var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false))
        {
            Assert.NotNull(check);
            Assert.Null(check!.GetValue("MRU0"));
            Assert.Equal("keep.example", check.GetValue("MRU1"));
        }

        // Verify transactional restore works too
        Assert.True(WindowsTransactionalRegistry.TryBeginTransaction("RDPDeck-PoC-01-Restore", out var tx2, out _));
        Assert.NotNull(tx2);
        using (tx2)
        {
            Assert.True(WindowsTransactionalRegistry.TryCreateCurrentUserSubKeyTransacted(
                tx2, DefaultPath, WindowsTransactionalRegistry.KeyReadWrite, out var txKey2, out var createErr),
                $"RegCreateKeyTransactedW failed: {createErr}");
            Assert.NotNull(txKey2);
            using (txKey2)
            {
                txKey2.SetValue("MRU0", "target.example", RegistryValueKind.String);
            }

            Assert.True(WindowsTransactionalRegistry.TryCommitTransaction(tx2, out var cErr), $"Restore commit failed: {cErr}");
        }

        using (var check2 = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false))
        {
            Assert.Equal("target.example", check2!.GetValue("MRU0"));
        }

        // Verify Servers branch is untouched
        using (var srvCheck = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(ServersPath, writable: false))
        {
            Assert.Equal(@"CORP\alice", srvCheck!.GetValue("UsernameHint"));
        }
    }

    [Fact]
    public void TxR_02_ExplicitRollback_PreservesAllDeletedValuesAtomically()
    {
        using (var seed = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(DefaultPath))
        {
            seed.SetValue("MRU0", "target.example", RegistryValueKind.String);
            seed.SetValue("MRU1", "target.example:3389", RegistryValueKind.String);
        }

        Assert.True(WindowsTransactionalRegistry.TryBeginTransaction("RDPDeck-PoC-02", out var tx, out var beginErr), $"err={beginErr}");
        Assert.NotNull(tx);
        using (tx)
        {
            if (!WindowsTransactionalRegistry.TryOpenCurrentUserSubKeyTransacted(
                    tx, DefaultPath, WindowsTransactionalRegistry.KeyReadWrite, out var txKey, out var openErr))
            {
                Report("02-Rollback", $"SKIPPED openErr={openErr}");
                return;
            }

            using (txKey)
            {
                txKey.DeleteValue("MRU0", throwOnMissingValue: false);
                // Non-transacted reader MUST still see MRU0 before commit (isolation check)
                using var outsideKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false);
                var outsideDuringTx = outsideKey!.GetValue("MRU0") as string;
                Report("02-IsolationDuringTx", $"outsideReaderSeesMRU0='{outsideDuringTx}'");
                Assert.Equal("target.example", outsideDuringTx);
            }

            var rolledBack = WindowsTransactionalRegistry.TryRollbackTransaction(tx, out var rbErr);
            Report("02-Rollback", $"rolledBack={rolledBack}, err={rbErr}");
            Assert.True(rolledBack);
        }

        using (var after = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false))
        {
            Assert.Equal("target.example", after!.GetValue("MRU0"));
            Assert.Equal("target.example:3389", after.GetValue("MRU1"));
        }
    }

    [Fact]
    public void TxR_03_NonTransactedWrite_BetweenTransactedReadAndTransactedDelete()
    {
        // CRITICAL RACE WINDOW A:
        // 1. Tx opens key transacted and reads MRU0 == "target.example".
        // 2. External non-transacted writer (e.g. mstsc.exe / reg.exe) overwrites MRU0 = "external-new.example".
        // 3. Tx calls DeleteValue("MRU0") and CommitTransaction.
        // Question: Does Windows TxR abort/roll back and PRESERVE "external-new.example", or does it DELETE it?
        using (var seed = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(DefaultPath))
        {
            seed.SetValue("MRU0", "target.example", RegistryValueKind.String);
        }

        Assert.True(WindowsTransactionalRegistry.TryBeginTransaction("RDPDeck-PoC-03", out var tx, out _));
        Assert.NotNull(tx);
        using (tx)
        {
            if (!WindowsTransactionalRegistry.TryOpenCurrentUserSubKeyTransacted(
                    tx, DefaultPath, WindowsTransactionalRegistry.KeyReadWrite, out var txKey, out var openErr))
            {
                Report("03-ReadToDeleteRace", $"SKIPPED openErr={openErr}");
                return;
            }

            string? deleteException = null;
            using (txKey)
            {
                var observed = txKey.GetValue("MRU0", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                Assert.Equal("target.example", observed);

                // External non-transacted writer mutates MRU0 BEFORE our transacted DeleteValue
                using (var external = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true))
                {
                    external!.SetValue("MRU0", "external-new.example", RegistryValueKind.String);
                }

                try
                {
                    txKey.DeleteValue("MRU0", throwOnMissingValue: false);
                }
                catch (Exception ex)
                {
                    deleteException = $"{ex.GetType().Name}: {ex.Message}";
                }
            }

            var committed = WindowsTransactionalRegistry.TryCommitTransaction(tx, out var commitErr);
            using var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false);
            var finalValue = check!.GetValue("MRU0") as string;

            Report(
                "03-ReadToDeleteRace",
                $"deleteEx={deleteException ?? "none"}, committed={committed}, commitErr={commitErr}, finalMRU0='{finalValue ?? "<DELETED>"}', preservedExternal={finalValue == "external-new.example"}");
        }
    }

    [Fact]
    public void TxR_04_NonTransactedWrite_BetweenTransactedDeleteAndCommit()
    {
        // CRITICAL RACE WINDOW B:
        // 1. Tx opens key transacted, reads MRU0, calls DeleteValue("MRU0").
        // 2. External non-transacted writer overwrites MRU0 = "external-new.example" BEFORE CommitTransaction.
        // 3. Tx calls CommitTransaction.
        using (var seed = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(DefaultPath))
        {
            seed.SetValue("MRU0", "target.example", RegistryValueKind.String);
            seed.SetValue("MRU1", "sibling.example", RegistryValueKind.String);
        }

        Assert.True(WindowsTransactionalRegistry.TryBeginTransaction("RDPDeck-PoC-04", out var tx, out _));
        Assert.NotNull(tx);
        using (tx)
        {
            if (!WindowsTransactionalRegistry.TryOpenCurrentUserSubKeyTransacted(
                    tx, DefaultPath, WindowsTransactionalRegistry.KeyReadWrite, out var txKey, out var openErr))
            {
                Report("04-DeleteToCommitRace", $"SKIPPED openErr={openErr}");
                return;
            }

            string? externalException = null;
            using (txKey)
            {
                txKey.DeleteValue("MRU0", throwOnMissingValue: false);

                try
                {
                    using var external = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true);
                    external!.SetValue("MRU0", "external-new.example", RegistryValueKind.String);
                }
                catch (Exception ex)
                {
                    externalException = $"{ex.GetType().Name}: {ex.Message}";
                }
            }

            var committed = WindowsTransactionalRegistry.TryCommitTransaction(tx, out var commitErr);
            using var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false);
            var finalValue = check!.GetValue("MRU0") as string;

            Report(
                "04-DeleteToCommitRace",
                $"externalEx={externalException ?? "none"}, committed={committed}, commitErr={commitErr}, finalMRU0='{finalValue ?? "<DELETED>"}', preservedExternal={finalValue == "external-new.example"}");
        }
    }

    [Fact]
    public void TxR_05_NonTransactedWrite_BetweenTransactedAbsenceProbeAndTransactedSetValue()
    {
        // CRITICAL RACE WINDOW C (Restore absence-to-write):
        // 1. Tx probes MRU0 -> Absent.
        // 2. External non-transacted writer creates MRU0 = "external-occupied.example".
        // 3. Tx calls SetValue("MRU0", "restored.example") and CommitTransaction.
        using (Microsoft.Win32.Registry.CurrentUser.CreateSubKey(DefaultPath)) { }

        Assert.True(WindowsTransactionalRegistry.TryBeginTransaction("RDPDeck-PoC-05", out var tx, out _));
        Assert.NotNull(tx);
        using (tx)
        {
            if (!WindowsTransactionalRegistry.TryCreateCurrentUserSubKeyTransacted(
                    tx, DefaultPath, WindowsTransactionalRegistry.KeyReadWrite, out var txKey, out var openErr))
            {
                Report("05-RestoreAbsenceToWriteRace", $"SKIPPED openErr={openErr}");
                return;
            }

            string? setException = null;
            using (txKey)
            {
                Assert.Null(txKey.GetValue("MRU0"));

                using (var external = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true))
                {
                    external!.SetValue("MRU0", "external-occupied.example", RegistryValueKind.String);
                }

                try
                {
                    txKey.SetValue("MRU0", "restored.example", RegistryValueKind.String);
                }
                catch (Exception ex)
                {
                    setException = $"{ex.GetType().Name}: {ex.Message}";
                }
            }

            var committed = WindowsTransactionalRegistry.TryCommitTransaction(tx, out var commitErr);
            using var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false);
            var finalValue = check!.GetValue("MRU0") as string;

            Report(
                "05-RestoreAbsenceToWriteRace",
                $"setEx={setException ?? "none"}, committed={committed}, commitErr={commitErr}, finalMRU0='{finalValue ?? "<NULL>"}', preservedExternal={finalValue == "external-occupied.example"}");
        }
    }

    [Fact]
    public void TxR_06_NonTransactedWrite_BetweenTransactedSetValueAndCommit()
    {
        using (Microsoft.Win32.Registry.CurrentUser.CreateSubKey(DefaultPath)) { }

        Assert.True(WindowsTransactionalRegistry.TryBeginTransaction("RDPDeck-PoC-06", out var tx, out _));
        Assert.NotNull(tx);
        using (tx)
        {
            if (!WindowsTransactionalRegistry.TryCreateCurrentUserSubKeyTransacted(
                    tx, DefaultPath, WindowsTransactionalRegistry.KeyReadWrite, out var txKey, out var openErr))
            {
                Report("06-RestoreWriteToCommitRace", $"SKIPPED openErr={openErr}");
                return;
            }

            string? externalException = null;
            using (txKey)
            {
                txKey.SetValue("MRU0", "restored.example", RegistryValueKind.String);

                try
                {
                    using var external = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true);
                    external!.SetValue("MRU0", "external-occupied.example", RegistryValueKind.String);
                }
                catch (Exception ex)
                {
                    externalException = $"{ex.GetType().Name}: {ex.Message}";
                }
            }

            var committed = WindowsTransactionalRegistry.TryCommitTransaction(tx, out var commitErr);
            using var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false);
            var finalValue = check!.GetValue("MRU0") as string;

            Report(
                "06-RestoreWriteToCommitRace",
                $"externalEx={externalException ?? "none"}, committed={committed}, commitErr={commitErr}, finalMRU0='{finalValue ?? "<NULL>"}', preservedExternal={finalValue == "external-occupied.example"}");
        }
    }

    [Fact]
    public void TxR_07_TwoCompetingTransactedWriters_ConflictBehavior()
    {
        using (var seed = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(DefaultPath))
        {
            seed.SetValue("MRU0", "initial.example", RegistryValueKind.String);
        }

        Assert.True(WindowsTransactionalRegistry.TryBeginTransaction("RDPDeck-PoC-07-A", out var tx1, out _));
        Assert.True(WindowsTransactionalRegistry.TryBeginTransaction("RDPDeck-PoC-07-B", out var tx2, out _));
        Assert.NotNull(tx1);
        Assert.NotNull(tx2);
        using (tx1)
        using (tx2)
        {
            var open1 = WindowsTransactionalRegistry.TryOpenCurrentUserSubKeyTransacted(
                tx1, DefaultPath, WindowsTransactionalRegistry.KeyReadWrite, out var key1, out var err1);
            var open2 = WindowsTransactionalRegistry.TryOpenCurrentUserSubKeyTransacted(
                tx2, DefaultPath, WindowsTransactionalRegistry.KeyReadWrite, out var key2, out var err2);

            if (!open1 || !open2 || key1 is null || key2 is null)
            {
                key1?.Dispose();
                key2?.Dispose();
                Report("07-TwoTransactions", $"open1={open1}(err={err1}), open2={open2}(err={err2})");
                return;
            }

            string? op1Ex = null;
            string? op2Ex = null;
            using (key1)
            using (key2)
            {
                try { key1.DeleteValue("MRU0", throwOnMissingValue: false); }
                catch (Exception ex) { op1Ex = $"{ex.GetType().Name}: {ex.Message}"; }

                try { key2.SetValue("MRU0", "tx2.example", RegistryValueKind.String); }
                catch (Exception ex) { op2Ex = $"{ex.GetType().Name}: {ex.Message}"; }
            }

            var commit1 = WindowsTransactionalRegistry.TryCommitTransaction(tx1, out var cErr1);
            var commit2 = WindowsTransactionalRegistry.TryCommitTransaction(tx2, out var cErr2);
            using var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false);
            var finalValue = check!.GetValue("MRU0") as string;

            Report(
                "07-TwoTransactions",
                $"op1Ex={op1Ex ?? "none"}, op2Ex={op2Ex ?? "none"}, commit1={commit1}(err={cErr1}), commit2={commit2}(err={cErr2}), finalMRU0='{finalValue ?? "<DELETED>"}'");
        }
    }

    [Fact]
    public async Task TxR_08_ConcurrentNonTransactedWriterStressProbe()
    {
        // Empirical stress probe: background non-transacted thread flips MRU0 between "target.example"
        // and "keep-unrelated.example" while TxR attempts to read-verify-delete "target.example".
        // Directly measures whether ANY non-transacted unrelated value can be deleted in practice!
        using (var seed = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(DefaultPath))
        {
            seed.SetValue("MRU0", "target.example", RegistryValueKind.String);
        }

        var stop = 0;
        var writerFlips = 0;
        var writerTask = Task.Run(() =>
        {
            using var extKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true)!;
            var flip = false;
            while (Volatile.Read(ref stop) == 0)
            {
                flip = !flip;
                extKey.SetValue("MRU0", flip ? "keep-unrelated.example" : "target.example", RegistryValueKind.String);
                Interlocked.Increment(ref writerFlips);
            }
        });

        var committedDeletes = 0;
        var abortedCommits = 0;
        var skippedChanged = 0;
        var lostUnrelated = 0;

        try
        {
            for (var i = 0; i < 60; i++)
            {
                if (!WindowsTransactionalRegistry.TryBeginTransaction($"RDPDeck-Stress-{i}", out var tx, out _))
                {
                    continue;
                }

                using (tx)
                {
                    if (!WindowsTransactionalRegistry.TryOpenCurrentUserSubKeyTransacted(
                            tx, DefaultPath, WindowsTransactionalRegistry.KeyReadWrite, out var txKey, out _))
                    {
                        break;
                    }

                    bool attemptedDelete;
                    using (txKey)
                    {
                        var val = txKey.GetValue("MRU0", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                        if (string.Equals(val, "target.example", StringComparison.Ordinal))
                        {
                            // Yield briefly to expose the read-to-delete window to the competing writer!
                            Thread.Yield();
                            txKey.DeleteValue("MRU0", throwOnMissingValue: false);
                            attemptedDelete = true;
                        }
                        else
                        {
                            skippedChanged++;
                            attemptedDelete = false;
                        }
                    }

                    if (attemptedDelete)
                    {
                        // Snapshot what non-transacted view had immediately before commit
                        string? externalBeforeCommit;
                        using (var extCheck = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false))
                        {
                            externalBeforeCommit = extCheck!.GetValue("MRU0") as string;
                        }

                        var ok = WindowsTransactionalRegistry.TryCommitTransaction(tx, out _);
                        if (ok)
                        {
                            committedDeletes++;
                            if (string.Equals(externalBeforeCommit, "keep-unrelated.example", StringComparison.Ordinal))
                            {
                                lostUnrelated++;
                            }
                        }
                        else
                        {
                            abortedCommits++;
                        }
                    }
                }
            }
        }
        finally
        {
            Volatile.Write(ref stop, 1);
            await writerTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Report(
            "08-StressProbe",
            $"writerFlips={writerFlips}, committedDeletes={committedDeletes}, abortedCommits={abortedCommits}, skippedChanged={skippedChanged}, lostUnrelated={lostUnrelated}");
    }

    [Fact]
    public void TxR_09_UnsupportedRegistryKinds_ProbedSafelyUnderTransactedHandle()
    {
        using (var seed = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(DefaultPath))
        {
            seed.SetValue("MRU0", 42, RegistryValueKind.DWord);
            seed.SetValue("MRU1", new byte[] { 1, 2, 3 }, RegistryValueKind.Binary);
            seed.SetValue("MRU2", new[] { "a.example", "b.example" }, RegistryValueKind.MultiString);
            seed.SetValue("MRU3", string.Empty, RegistryValueKind.String);
            seed.SetValue("MRU4", "   ", RegistryValueKind.String);
        }

        Assert.True(WindowsTransactionalRegistry.TryBeginTransaction("RDPDeck-PoC-09", out var tx, out _));
        Assert.NotNull(tx);
        using (tx)
        {
            if (!WindowsTransactionalRegistry.TryOpenCurrentUserSubKeyTransacted(
                    tx, DefaultPath, WindowsTransactionalRegistry.KeyReadWrite, out var txKey, out var openErr))
            {
                Report("09-UnsupportedKinds", $"SKIPPED openErr={openErr}");
                return;
            }

            using (txKey)
            {
                Assert.Equal(RdcMruSlotState.UnsupportedValueKind, WindowsRdcMruRegistryStore.ProbeKeyValue(txKey, "MRU0", 0).State);
                Assert.Equal(RdcMruSlotState.UnsupportedValueKind, WindowsRdcMruRegistryStore.ProbeKeyValue(txKey, "MRU1", 1).State);
                Assert.Equal(RdcMruSlotState.UnsupportedValueKind, WindowsRdcMruRegistryStore.ProbeKeyValue(txKey, "MRU2", 2).State);
                Assert.Equal(RdcMruSlotState.BlankOrMalformedValue, WindowsRdcMruRegistryStore.ProbeKeyValue(txKey, "MRU3", 3).State);
                Assert.Equal(RdcMruSlotState.BlankOrMalformedValue, WindowsRdcMruRegistryStore.ProbeKeyValue(txKey, "MRU4", 4).State);
            }

            Assert.True(WindowsTransactionalRegistry.TryCommitTransaction(tx, out _));
            Report("09-UnsupportedKinds", "All 5 unsupported/blank slot kinds accurately classified under transacted handle.");
        }
    }

    // -------------------------------------------------------------------------
    // ENLIST-FIRST -> NON-TRANSACTED READ-ONLY VERIFY -> COMMIT PROTOCOL TESTS
    // -------------------------------------------------------------------------

    private (bool Committed, bool RolledBackConflict, int CommitErr) ExecuteEnlistFirstCompareAndDelete(
        string valueName,
        string expectedExactValue,
        Action? afterEnlistBeforeVerify = null,
        Action? afterVerifyBeforeCommit = null)
    {
        Assert.True(WindowsTransactionalRegistry.TryBeginTransaction("RDPDeck-EnlistFirst-Del", out var tx, out _));
        Assert.NotNull(tx);
        using (tx)
        {
            if (!WindowsTransactionalRegistry.TryOpenCurrentUserSubKeyTransacted(
                    tx, DefaultPath, WindowsTransactionalRegistry.KeyReadWrite, out var txKey, out var openErr))
            {
                return (false, false, openErr);
            }

            using (txKey)
            {
                // 1. ENLIST FIRST: delete inside isolated transaction so the kernel creates a write UoW on this key.
                txKey.DeleteValue(valueName, throwOnMissingValue: false);

                afterEnlistBeforeVerify?.Invoke();

                // 2. VERIFY LIVE UNCOMMITTED REGISTRY STATE via non-transacted read-only handle.
                using var liveReadKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false);
                if (liveReadKey is null)
                {
                    WindowsTransactionalRegistry.TryRollbackTransaction(tx, out _);
                    return (false, true, 0);
                }

                var probe = WindowsRdcMruRegistryStore.ProbeKeyValue(liveReadKey, valueName, 0);
                if (probe.State != RdcMruSlotState.SupportedValue
                    || probe.Value is null
                    || !string.Equals(probe.Value.RawValue, expectedExactValue, StringComparison.Ordinal))
                {
                    WindowsTransactionalRegistry.TryRollbackTransaction(tx, out _);
                    return (false, true, 0);
                }

                afterVerifyBeforeCommit?.Invoke();
            }

            // 3. COMMIT: Any non-transacted write between Step 1 and Step 3 already aborted tx (6704)!
            var committed = WindowsTransactionalRegistry.TryCommitTransaction(tx, out var commitErr);
            return (committed, !committed, commitErr);
        }
    }

    private (bool Committed, bool RolledBackConflict, int CommitErr) ExecuteEnlistFirstCreateIfAbsent(
        string valueName,
        string restoreValue,
        Action? afterEnlistBeforeVerify = null,
        Action? afterVerifyBeforeCommit = null)
    {
        Assert.True(WindowsTransactionalRegistry.TryBeginTransaction("RDPDeck-EnlistFirst-Restore", out var tx, out _));
        Assert.NotNull(tx);
        using (tx)
        {
            if (!WindowsTransactionalRegistry.TryCreateCurrentUserSubKeyTransacted(
                    tx, DefaultPath, WindowsTransactionalRegistry.KeyReadWrite, out var txKey, out var openErr))
            {
                return (false, false, openErr);
            }

            using (txKey)
            {
                // 1. ENLIST FIRST: write inside isolated transaction to create write UoW.
                txKey.SetValue(valueName, restoreValue, RegistryValueKind.String);

                afterEnlistBeforeVerify?.Invoke();

                // 2. VERIFY LIVE UNCOMMITTED REGISTRY SLOT IS ABSENT via non-transacted read-only handle.
                using var liveReadKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false);
                if (liveReadKey is not null)
                {
                    var exactName = liveReadKey.GetValueNames()
                        .FirstOrDefault(n => string.Equals(n, valueName, StringComparison.OrdinalIgnoreCase));
                    if (exactName is not null)
                    {
                        WindowsTransactionalRegistry.TryRollbackTransaction(tx, out _);
                        return (false, true, 0);
                    }
                }

                afterVerifyBeforeCommit?.Invoke();
            }

            // 3. COMMIT: Any non-transacted write between Step 1 and Step 3 already aborted tx (6704)!
            var committed = WindowsTransactionalRegistry.TryCommitTransaction(tx, out var commitErr);
            return (committed, !committed, commitErr);
        }
    }

    [Fact]
    public void TxR_10_EnlistFirstCompareAndDelete_NormalAndAllThreeRaceWindows()
    {
        // A. Normal uncontested delete MUST commit cleanly even after non-transacted read-only verify!
        using (var seed = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(DefaultPath))
        {
            seed.SetValue("MRU0", "target.example", RegistryValueKind.String);
            seed.SetValue("MRU1", "keep.example", RegistryValueKind.String);
        }

        var normal = ExecuteEnlistFirstCompareAndDelete("MRU0", "target.example");
        string? afterNormal;
        using (var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false)!)
        {
            afterNormal = check.GetValue("MRU0") as string;
        }
        Report("10A-EnlistFirst-NormalDelete", $"committed={normal.Committed}, err={normal.CommitErr}, finalMRU0='{afterNormal ?? "<DELETED>"}'");
        Assert.True(normal.Committed, $"Non-transacted read-only check unexpectedly aborted tx with err={normal.CommitErr}");
        Assert.Null(afterNormal);

        // B. Race Window 1: External writer changes MRU0 BEFORE enlist -> verify detects & rolls back!
        using (var seed = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true)!)
        {
            seed.SetValue("MRU0", "external-before-enlist.example", RegistryValueKind.String);
        }
        var win1 = ExecuteEnlistFirstCompareAndDelete("MRU0", "target.example");
        using (var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false)!)
        {
            var val = check.GetValue("MRU0") as string;
            Report("10B-EnlistFirst-BeforeEnlist", $"committed={win1.Committed}, conflict={win1.RolledBackConflict}, err={win1.CommitErr}, finalMRU0='{val ?? "<DELETED>"}'");
            Assert.False(win1.Committed);
            Assert.Equal("external-before-enlist.example", val);
        }

        // C. Race Window 2: External writer changes MRU0 AFTER enlist and BEFORE verify -> preserved!
        using (var seed = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true)!)
        {
            seed.SetValue("MRU0", "target.example", RegistryValueKind.String);
        }
        var win2 = ExecuteEnlistFirstCompareAndDelete("MRU0", "target.example", afterEnlistBeforeVerify: () =>
        {
            using var ext = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true)!;
            ext.SetValue("MRU0", "external-after-enlist.example", RegistryValueKind.String);
        });
        using (var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false)!)
        {
            var val = check.GetValue("MRU0") as string;
            Report("10C-EnlistFirst-AfterEnlist", $"committed={win2.Committed}, conflict={win2.RolledBackConflict}, err={win2.CommitErr}, finalMRU0='{val ?? "<DELETED>"}'");
            Assert.False(win2.Committed);
            Assert.Equal("external-after-enlist.example", val);
        }

        // D. Race Window 3: External writer changes MRU0 AFTER verify and BEFORE commit -> 6704 abort & preserved!
        using (var seed = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true)!)
        {
            seed.SetValue("MRU0", "target.example", RegistryValueKind.String);
        }
        var win3 = ExecuteEnlistFirstCompareAndDelete("MRU0", "target.example", afterVerifyBeforeCommit: () =>
        {
            using var ext = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true)!;
            ext.SetValue("MRU0", "external-before-commit.example", RegistryValueKind.String);
        });
        using (var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false)!)
        {
            var val = check.GetValue("MRU0") as string;
            Report("10D-EnlistFirst-BeforeCommit", $"committed={win3.Committed}, conflict={win3.RolledBackConflict}, err={win3.CommitErr}, finalMRU0='{val ?? "<DELETED>"}'");
            Assert.False(win3.Committed);
            Assert.Equal("external-before-commit.example", val);
        }
    }

    [Fact]
    public void TxR_11_EnlistFirstCreateIfAbsent_NormalUnsupportedAndAllThreeRaceWindows()
    {
        using (Microsoft.Win32.Registry.CurrentUser.CreateSubKey(DefaultPath)) { }

        // A. Normal uncontested restore into absent slot MUST commit cleanly!
        var normal = ExecuteEnlistFirstCreateIfAbsent("MRU0", "restored.example");
        using (var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false)!)
        {
            var val = check.GetValue("MRU0") as string;
            Report("11A-EnlistFirst-NormalRestore", $"committed={normal.Committed}, err={normal.CommitErr}, finalMRU0='{val ?? "<NULL>"}'");
            Assert.True(normal.Committed, $"Non-transacted read-only check unexpectedly aborted restore tx with err={normal.CommitErr}");
            Assert.Equal("restored.example", val);
        }

        // B. Pre-existing REG_DWORD MUST NOT be overwritten!
        using (var seed = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true)!)
        {
            seed.SetValue("MRU1", 999, RegistryValueKind.DWord);
        }
        var dwordRes = ExecuteEnlistFirstCreateIfAbsent("MRU1", "restored.example");
        using (var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false)!)
        {
            Report("11B-EnlistFirst-ExistingDWord", $"committed={dwordRes.Committed}, kind={check.GetValueKind("MRU1")}, val={check.GetValue("MRU1")}");
            Assert.False(dwordRes.Committed);
            Assert.Equal(RegistryValueKind.DWord, check.GetValueKind("MRU1"));
            Assert.Equal(999, check.GetValue("MRU1"));
        }

        // C. Race Window 2: External writer creates MRU2 AFTER enlist and BEFORE verify -> preserved!
        var win2 = ExecuteEnlistFirstCreateIfAbsent("MRU2", "restored.example", afterEnlistBeforeVerify: () =>
        {
            using var ext = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true)!;
            ext.SetValue("MRU2", "external-after-enlist.example", RegistryValueKind.String);
        });
        using (var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false)!)
        {
            var val = check.GetValue("MRU2") as string;
            Report("11C-EnlistFirst-RestoreAfterEnlist", $"committed={win2.Committed}, err={win2.CommitErr}, finalMRU2='{val ?? "<NULL>"}'");
            Assert.False(win2.Committed);
            Assert.Equal("external-after-enlist.example", val);
        }

        // D. Race Window 3: External writer creates MRU3 AFTER verify (Absent) and BEFORE commit -> 6704 abort & preserved!
        var win3 = ExecuteEnlistFirstCreateIfAbsent("MRU3", "restored.example", afterVerifyBeforeCommit: () =>
        {
            using var ext = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true)!;
            ext.SetValue("MRU3", "external-before-commit.example", RegistryValueKind.String);
        });
        using (var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false)!)
        {
            var val = check.GetValue("MRU3") as string;
            Report("11D-EnlistFirst-RestoreBeforeCommit", $"committed={win3.Committed}, err={win3.CommitErr}, finalMRU3='{val ?? "<NULL>"}'");
            Assert.False(win3.Committed);
            Assert.Equal("external-before-commit.example", val);
        }
    }

    [Fact]
    public void TxR_12_EnlistFirstLinearizabilityStress_100RoundsDeleteAndRestore()
    {
        // Airtight linearizability oracle:
        // In every round of Delete: MRU0 starts as "target.example". Thread B overwrites MRU0 with
        // "keep-unrelated.example" ONCE concurrently with Enlist-First Delete("target.example").
        // Under EVERY valid linearization (Delete-then-Write OR Write-then-Abort), final MRU0 MUST
        // equal "keep-unrelated.example" (NEVER null!).
        using (Microsoft.Win32.Registry.CurrentUser.CreateSubKey(DefaultPath)) { }

        var deleteCommitted = 0;
        var deleteAborted = 0;
        var deleteLostExternal = 0;

        for (var round = 0; round < 100; round++)
        {
            using (var seed = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true)!)
            {
                seed.SetValue("MRU0", "target.example", RegistryValueKind.String);
            }

            using var barrier = new Barrier(2);
            var spinTarget = (round % 10) * 50;
            var writer = new Thread(() =>
            {
                barrier.SignalAndWait();
                Thread.SpinWait(spinTarget);
                using var ext = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true)!;
                ext.SetValue("MRU0", "keep-unrelated.example", RegistryValueKind.String);
            });
            writer.Start();

            barrier.SignalAndWait();
            var res = ExecuteEnlistFirstCompareAndDelete("MRU0", "target.example");
            writer.Join();

            if (res.Committed) deleteCommitted++;
            else deleteAborted++;

            using var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false)!;
            var finalVal = check.GetValue("MRU0") as string;
            if (!string.Equals(finalVal, "keep-unrelated.example", StringComparison.Ordinal))
            {
                deleteLostExternal++;
            }
        }

        // Same airtight linearizability oracle for Restore:
        // MRU0 starts absent. Thread B creates MRU0="external-occupied.example" ONCE concurrently with
        // Enlist-First CreateIfAbsent("restored.example"). Under EVERY valid linearization, final MRU0
        // MUST equal "external-occupied.example" (NEVER "restored.example"!).
        var restoreCommitted = 0;
        var restoreAborted = 0;
        var restoreOverwroteExternal = 0;

        for (var round = 0; round < 100; round++)
        {
            using (var seed = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true)!)
            {
                seed.DeleteValue("MRU0", throwOnMissingValue: false);
            }

            using var barrier = new Barrier(2);
            var spinTarget = (round % 10) * 50;
            var writer = new Thread(() =>
            {
                barrier.SignalAndWait();
                Thread.SpinWait(spinTarget);
                using var ext = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: true)!;
                ext.SetValue("MRU0", "external-occupied.example", RegistryValueKind.String);
            });
            writer.Start();

            barrier.SignalAndWait();
            var res = ExecuteEnlistFirstCreateIfAbsent("MRU0", "restored.example");
            writer.Join();

            if (res.Committed) restoreCommitted++;
            else restoreAborted++;

            using var check = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DefaultPath, writable: false)!;
            var finalVal = check.GetValue("MRU0") as string;
            if (!string.Equals(finalVal, "external-occupied.example", StringComparison.Ordinal))
            {
                restoreOverwroteExternal++;
            }
        }

        Report(
            "12-EnlistFirst-LinearizabilityStress",
            $"Delete(committed={deleteCommitted}, aborted={deleteAborted}, lostExternal={deleteLostExternal}); " +
            $"Restore(committed={restoreCommitted}, aborted={restoreAborted}, overwroteExternal={restoreOverwroteExternal})");

        Assert.Equal(0, deleteLostExternal);
        Assert.Equal(0, restoreOverwroteExternal);
    }

    public void Dispose()
    {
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
