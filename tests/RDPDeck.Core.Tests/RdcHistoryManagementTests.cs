using RDPDeck.Core.Discovery;
using RDPDeck.Core.History;
using RDPDeck.Core.Models;
using RDPDeck.Core.Services;
using RDPDeck.Core.Storage;
using RDPDeck.Core.Validation;
using Xunit;

namespace RDPDeck.Core.Tests;

public sealed class RdcHistoryManagementTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"rdpdeck-hist-tests-{Guid.NewGuid():N}");

    private sealed class InMemoryMruStore : IRdcMruRegistryStore
    {
        public Dictionary<string, (RdcMruValueKind Kind, string Value)> Values { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public Func<string, Exception?>? OnDelete { get; set; }
        public Func<string, Exception?>? OnWrite { get; set; }
        public Func<Exception?>? OnReadAll { get; set; }
        public Action<string>? BeforeSingleRead { get; set; }
        public List<string> DeletedOrder { get; } = [];

        public string DefaultKeyDisplayPath => @"HKEY_CURRENT_USER\Software\Microsoft\Terminal Server Client\Default";

        public IReadOnlyList<RdcMruRegistryValue> ReadMruValues()
        {
            var err = OnReadAll?.Invoke();
            if (err is not null) throw err;

            var list = new List<RdcMruRegistryValue>();
            foreach (var (name, (kind, val)) in Values)
            {
                if (RdcMruMatcher.TryParseMruValueName(name, out var idx))
                {
                    list.Add(new RdcMruRegistryValue(name, kind, val, idx));
                }
            }

            return list;
        }

        public RdcMruRegistryValue? ReadSingleMruValue(string valueName)
        {
            var probe = ProbeMruSlot(valueName);
            return probe.State == RdcMruSlotState.SupportedValue ? probe.Value : null;
        }

        public RdcMruSlotProbeResult ProbeMruSlot(string valueName)
        {
            BeforeSingleRead?.Invoke(valueName);
            if (!RdcMruMatcher.TryParseMruValueName(valueName, out var idx))
            {
                throw new InvalidOperationException("Non-MRU value name rejected.");
            }

            if (!Values.TryGetValue(valueName, out var entry))
            {
                return new RdcMruSlotProbeResult(valueName, RdcMruSlotState.Absent);
            }

            if (string.IsNullOrWhiteSpace(entry.Value))
            {
                return new RdcMruSlotProbeResult(valueName, RdcMruSlotState.BlankOrMalformedValue, Detail: "[Existing blank string]");
            }

            return new RdcMruSlotProbeResult(
                valueName,
                RdcMruSlotState.SupportedValue,
                new RdcMruRegistryValue(valueName, entry.Kind, entry.Value, idx),
                entry.Kind.ToString());
        }

        public void DeleteMruValue(string valueName)
        {
            if (!RdcMruMatcher.TryParseMruValueName(valueName, out _))
            {
                throw new InvalidOperationException("Non-MRU value name rejected.");
            }

            var err = OnDelete?.Invoke(valueName);
            if (err is not null) throw err;

            Values.Remove(valueName);
            DeletedOrder.Add(valueName);
        }

        public void WriteMruValue(string valueName, RdcMruValueKind valueKind, string value)
        {
            if (!RdcMruMatcher.TryParseMruValueName(valueName, out _))
            {
                throw new InvalidOperationException("Non-MRU value name rejected.");
            }

            var err = OnWrite?.Invoke(valueName);
            if (err is not null) throw err;

            Values[valueName] = (valueKind, value);
        }
    }

    private sealed class FailingBackupStore : IRdcHistoryBackupStore
    {
        public string BackupDirectory => Path.Combine(Path.GetTempPath(), "failing-backups");
        public string CreateBackup(RdcHistoryBackupDocument document) => throw new IOException("Simulated disk full");
        public IReadOnlyList<RdcHistoryBackupInfo> ListBackups() => [];
        public (bool IsValid, RdcHistoryBackupDocument? Document, string? ErrorMessage) LoadBackup(string filePath) => (false, null, "Unavailable");
    }

    [Theory]
    [InlineData("DevHost.example.internal", "DevHost.example.internal", true)]
    [InlineData("DevHost.example.internal", "DEVHOST.EXAMPLE.INTERNAL", true)]
    [InlineData("DevHost.example.internal", "devhost.example.internal:3389", true)]
    [InlineData("DevHost.example.internal", "DevHost.example.internal:3390", false)]
    [InlineData("DevHost", "DevHost.example.internal", false)] // never substring match
    [InlineData("192.0.2.42", "192.0.2.42", true)]
    [InlineData("192.0.2.42", "192.0.2.42:3389", true)]
    [InlineData("192.0.2.42", "192.0.2.42:3390", false)]
    [InlineData("192.0.2.4", "192.0.2.42", false)] // never substring match
    [InlineData("2001:db8::10", "[2001:0DB8::0010]", true)]
    [InlineData("[2001:db8::10]:3390", "[2001:0db8::10]:3390", true)]
    [InlineData("[2001:db8::10]:3390", "[2001:db8::10]", false)]
    [InlineData("DevHost.example.internal", "host & calc.exe", false)] // malicious registry input
    [InlineData("DevHost.example.internal", "not-valid\r\nvalue", false)]
    public void ExactEndpointMatching_HandlesHostnamesIpv4Ipv6PortsAndRejectsSubstringsOrMalicious(
        string targetRaw,
        string candidateRaw,
        bool expectedMatch)
    {
        var parsed = EndpointParser.TryParse(targetRaw);
        Assert.True(parsed.IsValid);
        Assert.Equal(expectedMatch, RdcMruMatcher.IsExactEndpointMatch(parsed.Endpoint!, candidateRaw));
    }

    [Fact]
    public void DeleteMatchingEntries_RemovesMultipleMatches_PreservesUnrelated_DoesNotRenumber_AndCreatesLocalBackup()
    {
        var store = new InMemoryMruStore();
        store.Values["MRU0"] = (RdcMruValueKind.String, "DevHost.example.internal");
        store.Values["MRU1"] = (RdcMruValueKind.String, "192.0.2.42:3390");
        store.Values["MRU2"] = (RdcMruValueKind.String, "DEVHOST.example.internal:3389");
        store.Values["MRU5"] = (RdcMruValueKind.String, "other.example.internal");
        store.Values["NonMruSetting"] = (RdcMruValueKind.String, "DevHost.example.internal"); // non-MRU untouched!
        store.Values["MRU6"] = (RdcMruValueKind.String, "malicious & calc.exe"); // malformed untouched!

        var backupStore = new RdcHistoryBackupStore(_tempDir);
        var manager = new RdcHistoryManager(store, backupStore);

        var result = manager.DeleteMatchingEntries("DevHost.example.internal", null, "Dev Box");

        Assert.Equal(RdcHistoryDeleteOutcome.Succeeded, result.Outcome);
        Assert.True(result.VerificationPassed);
        Assert.Equal(2, result.DeletedEntries.Count);
        Assert.NotNull(result.BackupFilePath);
        Assert.True(File.Exists(result.BackupFilePath));

        // Matched MRU0 and MRU2 removed
        Assert.False(store.Values.ContainsKey("MRU0"));
        Assert.False(store.Values.ContainsKey("MRU2"));

        // Unrelated entries preserved at their EXACT original MRU indices (no renumbering!)
        Assert.Equal("192.0.2.42:3390", store.Values["MRU1"].Value);
        Assert.Equal("other.example.internal", store.Values["MRU5"].Value);
        Assert.Equal("DevHost.example.internal", store.Values["NonMruSetting"].Value);
        Assert.Equal("malicious & calc.exe", store.Values["MRU6"].Value);

        // Verify backup contains ONLY the affected MRU entries and timestamp
        var (valid, doc, err) = backupStore.LoadBackup(result.BackupFilePath!);
        Assert.True(valid, err);
        Assert.Equal(2, doc!.Entries.Count);
        Assert.Contains(doc.Entries, e => e.ValueName == "MRU0" && e.EndpointValue == "DevHost.example.internal");
        Assert.Contains(doc.Entries, e => e.ValueName == "MRU2" && e.EndpointValue == "DEVHOST.example.internal:3389");
        Assert.DoesNotContain(doc.Entries, e => e.ValueName == "MRU1" || e.ValueName == "MRU5");
    }

    [Fact]
    public void DeleteMatchingEntries_ConcurrentChangeBeforeDeletion_ProtectsUnrelatedNewValue()
    {
        var store = new InMemoryMruStore();
        store.Values["MRU0"] = (RdcMruValueKind.String, "DevHost.example.internal");
        store.Values["MRU1"] = (RdcMruValueKind.String, "192.0.2.42");

        // Simulate mstsc.exe shifting MRU0 to a different host right between enumeration and delete!
        store.BeforeSingleRead = name =>
        {
            if (string.Equals(name, "MRU0", StringComparison.OrdinalIgnoreCase))
            {
                store.Values["MRU0"] = (RdcMruValueKind.String, "completely-different.example.internal");
            }
        };

        var manager = new RdcHistoryManager(store, new RdcHistoryBackupStore(_tempDir));
        var result = manager.DeleteMatchingEntries("DevHost.example.internal");

        Assert.Equal(RdcHistoryDeleteOutcome.ConcurrencyConflict, result.Outcome);
        Assert.Empty(result.DeletedEntries);
        // The concurrently written unrelated host MUST NOT have been deleted!
        Assert.Equal("completely-different.example.internal", store.Values["MRU0"].Value);
        Assert.Equal("192.0.2.42", store.Values["MRU1"].Value);
    }

    [Fact]
    public void DeleteMatchingEntries_MissingEntries_ReturnsNothingToDeleteWithoutCreatingBackup()
    {
        var store = new InMemoryMruStore();
        store.Values["MRU0"] = (RdcMruValueKind.String, "192.0.2.42");

        var backupStore = new RdcHistoryBackupStore(_tempDir);
        var manager = new RdcHistoryManager(store, backupStore);

        var result = manager.DeleteMatchingEntries("missing.example.internal");

        Assert.Equal(RdcHistoryDeleteOutcome.NothingToDelete, result.Outcome);
        Assert.Null(result.BackupFilePath);
        Assert.Empty(backupStore.ListBackups());
    }

    [Fact]
    public void DeleteMatchingEntries_BackupFailure_AbortsDeletionWithoutTouchingRegistry()
    {
        var store = new InMemoryMruStore();
        store.Values["MRU0"] = (RdcMruValueKind.String, "DevHost.example.internal");

        var manager = new RdcHistoryManager(store, new FailingBackupStore());
        var result = manager.DeleteMatchingEntries("DevHost.example.internal");

        Assert.Equal(RdcHistoryDeleteOutcome.BackupFailed, result.Outcome);
        Assert.Empty(result.DeletedEntries);
        Assert.Empty(store.DeletedOrder);
        Assert.True(store.Values.ContainsKey("MRU0"));
    }

    [Fact]
    public void DeleteMatchingEntries_PermissionFailure_HandledGracefully()
    {
        var store = new InMemoryMruStore();
        store.Values["MRU0"] = (RdcMruValueKind.String, "DevHost.example.internal");
        store.OnDelete = _ => new UnauthorizedAccessException("Access to registry key denied.");

        var manager = new RdcHistoryManager(store, new RdcHistoryBackupStore(_tempDir));
        var result = manager.DeleteMatchingEntries("DevHost.example.internal");

        Assert.Equal(RdcHistoryDeleteOutcome.PermissionDenied, result.Outcome);
        Assert.Single(result.FailedEntries);
        Assert.True(store.Values.ContainsKey("MRU0"));
    }

    [Fact]
    public void DeleteMatchingEntries_PartialDeletionFailure_ReportsDeletedAndFailedEntries()
    {
        var store = new InMemoryMruStore();
        store.Values["MRU0"] = (RdcMruValueKind.String, "DevHost.example.internal");
        store.Values["MRU3"] = (RdcMruValueKind.String, "devhost.example.internal:3389");
        store.OnDelete = name => string.Equals(name, "MRU3", StringComparison.OrdinalIgnoreCase)
            ? new IOException("Simulated registry write fault")
            : null;

        var manager = new RdcHistoryManager(store, new RdcHistoryBackupStore(_tempDir));
        var result = manager.DeleteMatchingEntries("DevHost.example.internal");

        Assert.Equal(RdcHistoryDeleteOutcome.PartialFailure, result.Outcome);
        Assert.Single(result.DeletedEntries);
        Assert.Equal("MRU0", result.DeletedEntries[0].ValueName);
        Assert.Single(result.FailedEntries);
        Assert.Equal("MRU3", result.FailedEntries[0].ValueName);
        Assert.NotNull(result.BackupFilePath);
    }

    [Fact]
    public void RestoreBackup_RestoresDeletedValues_AndNeverOverwritesConflictingSlots()
    {
        var store = new InMemoryMruStore();
        store.Values["MRU0"] = (RdcMruValueKind.String, "DevHost.example.internal");
        store.Values["MRU2"] = (RdcMruValueKind.ExpandString, "devhost.example.internal:3389");

        var backupStore = new RdcHistoryBackupStore(_tempDir);
        var manager = new RdcHistoryManager(store, backupStore);

        var del = manager.DeleteMatchingEntries("DevHost.example.internal");
        Assert.Equal(RdcHistoryDeleteOutcome.Succeeded, del.Outcome);

        // Now user connects to a new machine via mstsc.exe, occupying MRU0!
        store.Values["MRU0"] = (RdcMruValueKind.String, "brandnew.example.internal");

        var (_, backupDoc, _) = backupStore.LoadBackup(del.BackupFilePath!);
        var restore = manager.RestoreBackup(backupDoc!);

        Assert.True(restore.SucceededWithoutErrors);
        Assert.Equal(1, restore.RestoredCount); // MRU2 restored
        Assert.True(restore.HasConflicts);
        Assert.Single(restore.Conflicts);
        Assert.Equal("MRU0", restore.Conflicts[0].ValueName);
        Assert.Equal("brandnew.example.internal", restore.Conflicts[0].ExistingEndpointValue);
        Assert.Equal("DevHost.example.internal", restore.Conflicts[0].BackupEndpointValue);

        // Unrelated MRU0 value was NOT overwritten!
        Assert.Equal("brandnew.example.internal", store.Values["MRU0"].Value);
        // MRU2 was restored with original value kind!
        Assert.Equal("devhost.example.internal:3389", store.Values["MRU2"].Value);
        Assert.Equal(RdcMruValueKind.ExpandString, store.Values["MRU2"].Kind);
    }

    [Fact]
    public void LocalExclusions_PreventReappearanceFromServers_PreserveManualProfiles_AndAllowIndependentRestore()
    {
        var config = new RdpDeckConfig();
        var discovery = new RdcDiscoveryService();

        // 1. Discover from both Default and Servers
        var snapshot = new RawRdcHistorySnapshot(
            MruEntries: [new RawMruEntry(0, "DevHost.example.internal")],
            ServerEntries: [new RawServerEntry("DevHost.example.internal", @"CORP\alice")]);
        discovery.MergeIntoConfig(config, snapshot);

        // 2. Also add an explicit manual profile for the exact same endpoint
        ConnectionManager.AddManualConnection(
            config,
            "DevHost.example.internal",
            null,
            "My Custom Manual Profile",
            @"CORP\admin",
            "Admin window",
            null,
            true,
            "terminal",
            new RdpConnectionOptions { AdminSession = true },
            out var manualProfile);

        var discoveredProfile = config.Connections.Single(c => c.Source == ConnectionSource.Discovered);

        // 3. Delete the discovered connection from RDPDeck
        Assert.True(ConnectionManager.DeleteFromRdpDeck(config, discoveredProfile.Id));
        Assert.Single(config.DeletedDiscoveredExclusions);

        // Manual profile for the same endpoint MUST remain untouched!
        Assert.Single(config.Connections);
        Assert.Equal(manualProfile!.Id, config.Connections[0].Id);

        // 4. Refresh discovery while Servers STILL contains DevHost.example.internal -> must NOT reappear!
        var serversOnlySnapshot = new RawRdcHistorySnapshot(
            MruEntries: [],
            ServerEntries: [new RawServerEntry("DevHost.example.internal", @"CORP\alice")]);
        var refreshMerge = discovery.MergeIntoConfig(config, serversOnlySnapshot);
        Assert.Equal(0, refreshMerge.AddedCount);
        Assert.Equal(1, refreshMerge.SkippedExcludedCount);
        Assert.Single(config.Connections); // only manual profile

        // 5. Restore the locally deleted connection independently of Windows RDC history!
        var exclusionKey = config.DeletedDiscoveredExclusions[0].NormalizedKey;
        Assert.True(ConnectionManager.RestoreDeletedExclusion(config, exclusionKey, out var restored));
        Assert.NotNull(restored);
        Assert.Empty(config.DeletedDiscoveredExclusions);
        Assert.Equal(2, config.Connections.Count);

        // 6. Export configuration must NOT include any local MRU backup files
        var portability = new ConfigPortabilityService();
        var exported = portability.ExportToJson(config);
        Assert.DoesNotContain("rdc-mru-backup", exported, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BackupStore_RejectsTamperedOrMaliciousBackupFiles()
    {
        Directory.CreateDirectory(_tempDir);
        var badNameFile = Path.Combine(_tempDir, "rdc-mru-backup-20261208-000000-bad1.json");
        File.WriteAllText(badNameFile, """
            {
              "schemaVersion": 1,
              "entries": [
                { "valueName": "NotAnMruKey", "valueKind": "String", "endpointValue": "192.0.2.42" }
              ]
            }
            """);

        var badEndpointFile = Path.Combine(_tempDir, "rdc-mru-backup-20261208-000000-bad2.json");
        File.WriteAllText(badEndpointFile, """
            {
              "schemaVersion": 1,
              "entries": [
                { "valueName": "MRU0", "valueKind": "String", "endpointValue": "host & calc.exe" }
              ]
            }
            """);

        var backupStore = new RdcHistoryBackupStore(_tempDir);
        Assert.False(backupStore.LoadBackup(badNameFile).IsValid);
        Assert.False(backupStore.LoadBackup(badEndpointFile).IsValid);
        Assert.Empty(backupStore.ListBackups());
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
