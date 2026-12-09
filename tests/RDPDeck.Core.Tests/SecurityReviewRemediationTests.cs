using System.Text;
using RDPDeck.Core.History;
using RDPDeck.Core.Launching;
using RDPDeck.Core.Models;
using RDPDeck.Core.Query;
using RDPDeck.Core.RdpFiles;
using RDPDeck.Core.Services;
using RDPDeck.Core.Storage;
using RDPDeck.Core.Validation;
using Xunit;

namespace RDPDeck.Core.Tests;

/// <summary>
/// Regression tests verifying remediation of independent security review findings
/// RDP-001 through RDP-010 and hardening items H-001 through H-003.
/// </summary>
public sealed class SecurityReviewRemediationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"rdpdeck-remed-{Guid.NewGuid():N}");

    // Minimal valid 1x1 RGB PNG (67 bytes, valid IHDR with width=1, height=1)
    internal static readonly byte[] Valid1x1Png =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53,
        0xDE, 0x00, 0x00, 0x00, 0x0C, 0x49, 0x44, 0x41,
        0x54, 0x08, 0xD7, 0x63, 0xF8, 0xCF, 0xC0, 0x00,
        0x00, 0x03, 0x01, 0x01, 0x00, 0x18, 0xDD, 0x8D,
        0xB0, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E,
        0x44, 0xAE, 0x42, 0x60, 0x82
    ];

    // -------------------------------------------------------------------------
    // RDP-001: Duplicate connection identities
    // -------------------------------------------------------------------------

    [Fact]
    public void Rdp001_ImportRejectsDuplicateConnectionIds()
    {
        var svc = new ConfigPortabilityService();
        const string json = """
            {
              "schemaVersion": 1,
              "connections": [
                { "id": "dup-id", "friendlyName": "First", "originalEndpoint": "first.example", "host": "first.example" },
                { "id": "dup-id", "friendlyName": "Second", "originalEndpoint": "second.example", "host": "second.example" }
              ]
            }
            """;

        var result = svc.ParseAndValidateImport(json);
        Assert.False(result.IsValid);
        Assert.Contains("duplicate", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rdp001_LocalConfigLoad_HandlesDuplicateConnectionIdsWithoutAmbiguousProfiles()
    {
        Directory.CreateDirectory(_tempDir);
        var store = new ConfigStore(_tempDir);
        File.WriteAllText(store.ConfigFilePath, """
            {
              "schemaVersion": 1,
              "connections": [
                { "id": "dup-id", "friendlyName": "First", "originalEndpoint": "first.example", "host": "first.example" },
                { "id": "dup-id", "friendlyName": "Second", "originalEndpoint": "second.example", "host": "second.example" }
              ]
            }
            """);

        var loaded = store.Load();
        Assert.True(loaded.WasCorrupted);
        Assert.NotNull(loaded.CorruptedBackupPath);
        Assert.True(File.Exists(loaded.CorruptedBackupPath));
    }

    [Fact]
    public void Rdp001_LegitimateMultipleProfilesForSameEndpoint_WithDistinctIds_ArePreserved()
    {
        var svc = new ConfigPortabilityService();
        const string json = """
            {
              "schemaVersion": 1,
              "connections": [
                { "id": "prof-std", "friendlyName": "Server Standard", "originalEndpoint": "srv.example", "host": "srv.example" },
                { "id": "prof-adm", "friendlyName": "Server Admin", "originalEndpoint": "srv.example", "host": "srv.example", "rdpOptions": { "adminSession": true } }
              ]
            }
            """;

        var result = svc.ParseAndValidateImport(json);
        Assert.True(result.IsValid, result.ErrorMessage);
        Assert.Equal(2, result.Config!.Connections.Count);
    }

    // -------------------------------------------------------------------------
    // RDP-002: Endpoint and port consistency
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("target.example:3390", 3389)]
    [InlineData("target.example:3390", 3391)]
    [InlineData("192.0.2.42:3390", 3389)]
    [InlineData("[2001:db8::10]:3390", 3389)]
    [InlineData("[2001:db8::10]:3390", 3395)]
    public void Rdp002_EndpointParser_RejectsContradictoryEmbeddedAndExplicitPorts(string raw, int explicitPort)
    {
        var parsed = EndpointParser.TryParse(raw, explicitPort);
        Assert.False(parsed.IsValid);
        Assert.Null(parsed.Endpoint);
        Assert.Contains("port", parsed.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("target.example:3390", 3390, "target.example:3390", "target.example:3390")]
    [InlineData("192.0.2.42:3389", 3389, "192.0.2.42:3389", "192.0.2.42")]
    [InlineData("[2001:db8::10]:3390", 3390, "[2001:db8::10]:3390", "[2001:db8::10]:3390")]
    public void Rdp002_EndpointParser_AcceptsMatchingEmbeddedAndExplicitPorts(
        string raw,
        int explicitPort,
        string expectedNormalized,
        string expectedMstscTarget)
    {
        var parsed = EndpointParser.TryParse(raw, explicitPort);
        Assert.True(parsed.IsValid, parsed.ErrorMessage);
        Assert.Equal(expectedNormalized, parsed.Endpoint!.NormalizedKey);
        Assert.Equal(expectedMstscTarget, parsed.Endpoint.MstscTarget);
    }

    [Fact]
    public void Rdp002_ImportRejectsContradictoryOriginalEndpointAndPort()
    {
        var svc = new ConfigPortabilityService();
        const string json = """
            {
              "schemaVersion": 1,
              "connections": [
                {
                  "id": "c1",
                  "friendlyName": "Mismatch",
                  "originalEndpoint": "target.example:3390",
                  "host": "target.example",
                  "port": 3389
                }
              ]
            }
            """;

        var result = svc.ParseAndValidateImport(json);
        Assert.False(result.IsValid);
    }

    // -------------------------------------------------------------------------
    // RDP-006: Malformed JSON object-graph handling
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("""{ "schemaVersion": 1, "connections": [ null ] }""")]
    [InlineData("""{ "schemaVersion": 1, "groups": [ null ] }""")]
    [InlineData("""{ "schemaVersion": 1, "customIcons": [ null ] }""")]
    [InlineData("""{ "schemaVersion": 1, "deletedDiscoveredExclusions": [ null ] }""")]
    [InlineData("""{ "schemaVersion": 1, "hiddenDiscoveredKeys": [ null ] }""")]
    public void Rdp006_ImportHandlesNullCollectionElementsWithoutCrashing(string json)
    {
        var svc = new ConfigPortabilityService();
        var result = svc.ParseAndValidateImport(json);
        Assert.False(result.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public void Rdp006_LocalConfigLoad_HandlesNullElementsAndDuplicateGroupIdsGracefully()
    {
        Directory.CreateDirectory(_tempDir);
        var store = new ConfigStore(_tempDir);

        File.WriteAllText(store.ConfigFilePath, """{ "schemaVersion": 1, "connections": [ null ] }""");
        var nullResult = store.Load();
        Assert.True(nullResult.WasCorrupted);
        Assert.NotNull(nullResult.CorruptedBackupPath);

        File.WriteAllText(store.ConfigFilePath, """
            {
              "schemaVersion": 1,
              "groups": [
                { "id": "grp-dup", "name": "One" },
                { "id": "grp-dup", "name": "Two" }
              ]
            }
            """);
        var dupGroupResult = store.Load();
        Assert.True(dupGroupResult.WasCorrupted);
        Assert.NotNull(dupGroupResult.CorruptedBackupPath);

        // Even if duplicate groups are constructed directly in memory, ConnectionQueryService must not throw
        var inMemory = new RdpDeckConfig
        {
            Groups =
            [
                new ConnectionGroup { Id = "g1", Name = "First" },
                new ConnectionGroup { Id = "g1", Name = "Second" }
            ]
        };
        var sections = ConnectionQueryService.BuildSections(inMemory, "First", ConnectionSortBy.Name);
        Assert.NotNull(sections);
    }

    [Fact]
    public void Rdp006_BackupStore_ListBackupsIsolatesNullEntryBackupFiles()
    {
        Directory.CreateDirectory(_tempDir);
        var backupStore = new RdcHistoryBackupStore(_tempDir);

        // Write one valid backup and one malformed backup with null entry
        backupStore.CreateBackup(new RdcHistoryBackupDocument
        {
            TargetEndpoint = "valid.example",
            Entries =
            [
                new RdcHistoryBackupEntry
                {
                    ValueName = "MRU0",
                    ValueKind = RdcMruValueKind.String,
                    EndpointValue = "valid.example"
                }
            ]
        });

        File.WriteAllText(
            Path.Combine(_tempDir, "rdc-mru-backup-20261208-000000-nullitem.json"),
            """{ "schemaVersion": 1, "targetEndpoint": "x.example", "entries": [ null ] }""");

        var list = backupStore.ListBackups();
        Assert.Single(list);
        Assert.Equal("valid.example", list[0].Document.TargetEndpoint);
    }

    // -------------------------------------------------------------------------
    // RDP-007 & H-003: Restorable backups & strict structural consistency
    // -------------------------------------------------------------------------

    [Fact]
    public void Rdp007_CreateBackup_RejectsOversizedOrExcessiveEntryBackupsBeforeDeletion()
    {
        var backupStore = new RdcHistoryBackupStore(_tempDir);
        var hugeDoc = new RdcHistoryBackupDocument
        {
            TargetEndpoint = "many.example",
            Entries = Enumerable.Range(0, 500)
                .Select(i => new RdcHistoryBackupEntry
                {
                    ValueName = $"MRU{i}",
                    ValueKind = RdcMruValueKind.String,
                    EndpointValue = "many.example"
                })
                .ToList()
        };

        Assert.Throws<InvalidOperationException>(() => backupStore.CreateBackup(hugeDoc));
    }

    [Theory]
    [InlineData("""
        {
          "schemaVersion": 1,
          "targetEndpoint": "a.example",
          "entries": [
            { "valueName": "MRU0", "valueKind": 99, "endpointValue": "a.example" }
          ]
        }
        """)]
    [InlineData("""
        {
          "schemaVersion": 1,
          "targetEndpoint": "a.example",
          "entries": [
            { "valueName": "MRU0", "valueKind": "String", "endpointValue": "a.example" },
            { "valueName": "mru0", "valueKind": "String", "endpointValue": "a.example" }
          ]
        }
        """)]
    [InlineData("""
        {
          "schemaVersion": 1,
          "targetEndpoint": "a.example",
          "entries": [
            { "valueName": "MRU0", "valueKind": "String", "endpointValue": "different.example" }
          ]
        }
        """)]
    public void Rdp007_H003_LoadBackup_RejectsUndefinedKindDuplicateNamesAndTargetMismatch(string json)
    {
        Directory.CreateDirectory(_tempDir);
        var path = Path.Combine(_tempDir, $"rdc-mru-backup-20261208-000000-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);

        var store = new RdcHistoryBackupStore(_tempDir);
        var (isValid, _, error) = store.LoadBackup(path);
        Assert.False(isValid);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    // -------------------------------------------------------------------------
    // RDP-003 & RDP-004: Process blocking, lock conflict, and discriminated slot probing
    // -------------------------------------------------------------------------

    private sealed class RichInMemoryMruStore : IRdcMruRegistryStore
    {
        public Dictionary<string, RdcMruSlotProbeResult> Slots { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> WrittenSlots { get; } = [];
        public List<string> DeletedSlots { get; } = [];

        public string DefaultKeyDisplayPath => RdcHistoryBackupDocument.FixedDefaultKeyDisplayPath;

        public IReadOnlyList<RdcMruRegistryValue> ReadMruValues() =>
            Slots.Values
                .Where(s => s.State == RdcMruSlotState.SupportedValue && s.Value is not null)
                .Select(s => s.Value!)
                .ToList();

        public RdcMruRegistryValue? ReadSingleMruValue(string valueName) =>
            ProbeMruSlot(valueName) is { State: RdcMruSlotState.SupportedValue, Value: not null } probe
                ? probe.Value
                : null;

        public RdcMruSlotProbeResult ProbeMruSlot(string valueName) =>
            Slots.TryGetValue(valueName, out var probe)
                ? probe
                : new RdcMruSlotProbeResult(valueName, RdcMruSlotState.Absent);

        public void DeleteMruValue(string valueName)
        {
            Slots.Remove(valueName);
            DeletedSlots.Add(valueName);
        }

        public void WriteMruValue(string valueName, RdcMruValueKind valueKind, string value)
        {
            RdcMruMatcher.TryParseMruValueName(valueName, out var idx);
            Slots[valueName] = new RdcMruSlotProbeResult(
                valueName,
                RdcMruSlotState.SupportedValue,
                new RdcMruRegistryValue(valueName, valueKind, value, idx),
                valueKind.ToString());
            WrittenSlots.Add(valueName);
        }
    }

    private sealed class StubProcessInspector(bool running) : IRdcProcessInspector
    {
        public bool IsMstscRunning() => running;
    }

    [Fact]
    public void Rdp003_HistoryManager_RefusesDeletionAndRestorationWhenMstscIsRunning()
    {
        var store = new RichInMemoryMruStore();
        store.Slots["MRU0"] = new RdcMruSlotProbeResult(
            "MRU0",
            RdcMruSlotState.SupportedValue,
            new RdcMruRegistryValue("MRU0", RdcMruValueKind.String, "active.example", 0),
            "String");

        var backupStore = new RdcHistoryBackupStore(_tempDir);
        var manager = new RdcHistoryManager(
            store,
            backupStore,
            processInspector: new StubProcessInspector(running: true));

        var delResult = manager.DeleteMatchingEntries("active.example");
        Assert.Equal(RdcHistoryDeleteOutcome.RdcProcessRunning, delResult.Outcome);
        Assert.Empty(store.DeletedSlots);
        Assert.True(store.Slots.ContainsKey("MRU0"));

        var restoreDoc = new RdcHistoryBackupDocument
        {
            TargetEndpoint = "active.example",
            Entries = [new RdcHistoryBackupEntry { ValueName = "MRU1", ValueKind = RdcMruValueKind.String, EndpointValue = "active.example" }]
        };
        var restoreResult = manager.RestoreBackup(restoreDoc);
        Assert.True(restoreResult.HasErrors);
        Assert.Equal(0, restoreResult.RestoredCount);
        Assert.Empty(store.WrittenSlots);
    }

    [Fact]
    public void Rdp003_HistoryManager_FailsClosedWhenTransactionalMutationsRequiredOrUnavailable()
    {
        var nonTxStore = new RichInMemoryMruStore();
        nonTxStore.Slots["MRU0"] = new RdcMruSlotProbeResult(
            "MRU0",
            RdcMruSlotState.SupportedValue,
            new RdcMruRegistryValue("MRU0", RdcMruValueKind.String, "tx-req.example", 0),
            "String");

        var backupStore = new RdcHistoryBackupStore(_tempDir);
        var strictManager = new RdcHistoryManager(
            nonTxStore,
            backupStore,
            requireTransactionalMutations: true);

        var delResult = strictManager.DeleteMatchingEntries("tx-req.example");
        Assert.Equal(RdcHistoryDeleteOutcome.TransactionalUnavailable, delResult.Outcome);
        Assert.Empty(nonTxStore.DeletedSlots);
        Assert.True(nonTxStore.Slots.ContainsKey("MRU0"));

        var restoreDoc = new RdcHistoryBackupDocument
        {
            TargetEndpoint = "tx-req.example",
            Entries = [new RdcHistoryBackupEntry { ValueName = "MRU1", ValueKind = RdcMruValueKind.String, EndpointValue = "tx-req.example" }]
        };
        var restoreResult = strictManager.RestoreBackup(restoreDoc);
        Assert.True(restoreResult.HasErrors);
        Assert.Equal(0, restoreResult.RestoredCount);
        Assert.Empty(nonTxStore.WrittenSlots);
    }

    [Fact]
    public void Rdp003_HistoryManager_NeverFallsBackToNonTransactionalDeleteWhenTxRReturnsUnavailable()
    {
        var store = new UnavailableTransactionalMruStore();
        store.Slots["MRU0"] = new RdcMruSlotProbeResult(
            "MRU0",
            RdcMruSlotState.SupportedValue,
            new RdcMruRegistryValue("MRU0", RdcMruValueKind.String, "failclosed.example", 0),
            "String");

        var manager = new RdcHistoryManager(store, new RdcHistoryBackupStore(_tempDir), requireTransactionalMutations: true);

        var del = manager.DeleteMatchingEntries("failclosed.example");
        Assert.Equal(RdcHistoryDeleteOutcome.TransactionalUnavailable, del.Outcome);
        Assert.Equal(0, store.NonTransactionalDeleteCalls);
        Assert.True(store.Slots.ContainsKey("MRU0"));

        var restoreDoc = new RdcHistoryBackupDocument
        {
            TargetEndpoint = "failclosed.example",
            Entries = [new RdcHistoryBackupEntry { ValueName = "MRU1", ValueKind = RdcMruValueKind.String, EndpointValue = "failclosed.example" }]
        };
        var restore = manager.RestoreBackup(restoreDoc);
        Assert.True(restore.HasErrors);
        Assert.Equal(0, restore.RestoredCount);
        Assert.Equal(0, store.NonTransactionalWriteCalls);
    }

    private sealed class UnavailableTransactionalMruStore : IRdcMruRegistryStore, ITransactionalRdcMruRegistryStore
    {
        public Dictionary<string, RdcMruSlotProbeResult> Slots { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int NonTransactionalDeleteCalls { get; private set; }
        public int NonTransactionalWriteCalls { get; private set; }
        public string DefaultKeyDisplayPath => RdcHistoryBackupDocument.FixedDefaultKeyDisplayPath;

        public IReadOnlyList<RdcMruRegistryValue> ReadMruValues() =>
            Slots.Values.Where(s => s.Value is not null).Select(s => s.Value!).ToList();

        public RdcMruRegistryValue? ReadSingleMruValue(string valueName) =>
            ProbeMruSlot(valueName).Value;

        public RdcMruSlotProbeResult ProbeMruSlot(string valueName) =>
            Slots.TryGetValue(valueName, out var p) ? p : new RdcMruSlotProbeResult(valueName, RdcMruSlotState.Absent);

        public void DeleteMruValue(string valueName)
        {
            NonTransactionalDeleteCalls++;
            Slots.Remove(valueName);
        }

        public void WriteMruValue(string valueName, RdcMruValueKind valueKind, string value)
        {
            NonTransactionalWriteCalls++;
        }

        public AtomicMruDeleteResult TryDeleteMatchingEntriesAtomically(ParsedEndpoint target, IReadOnlyList<RdcMruRegistryValue> candidates) =>
            new(AtomicMruMutationStatus.TransactionalUnavailable, [], "Simulated ERROR_RM_NOT_ACTIVE (6801)");

        public AtomicMruRestoreResult TryRestoreEntryIfAbsentAtomically(RdcHistoryBackupEntry entry, ParsedEndpoint parsedEntryEndpoint) =>
            new(AtomicMruMutationStatus.TransactionalUnavailable, ErrorDetail: "Simulated ERROR_RM_NOT_ACTIVE (6801)");
    }

    [Fact]
    public void Rdp003_HistoryManager_ReportsConcurrencyConflictWhenCrossProcessLockTimesOut()
    {
        var store = new RichInMemoryMruStore();
        store.Slots["MRU0"] = new RdcMruSlotProbeResult(
            "MRU0",
            RdcMruSlotState.SupportedValue,
            new RdcMruRegistryValue("MRU0", RdcMruValueKind.String, "busy.example", 0),
            "String");

        var manager = new RdcHistoryManager(
            store,
            new RdcHistoryBackupStore(_tempDir),
            crossProcessLockFactory: () => throw new TimeoutException("Lock held by another RDPDeck instance."));

        var del = manager.DeleteMatchingEntries("busy.example");
        Assert.Equal(RdcHistoryDeleteOutcome.ConcurrencyConflict, del.Outcome);
        Assert.Empty(store.DeletedSlots);
    }

    [Fact]
    public void Rdp004_RestoreBackup_NeverOverwritesUnsupportedKindBlankOrUnreadableSlots()
    {
        var store = new RichInMemoryMruStore();
        store.Slots["MRU0"] = new RdcMruSlotProbeResult("MRU0", RdcMruSlotState.UnsupportedValueKind, RawKindDescription: "DWord");
        store.Slots["MRU1"] = new RdcMruSlotProbeResult("MRU1", RdcMruSlotState.UnsupportedValueKind, RawKindDescription: "Binary");
        store.Slots["MRU2"] = new RdcMruSlotProbeResult("MRU2", RdcMruSlotState.UnsupportedValueKind, RawKindDescription: "MultiString");
        store.Slots["MRU3"] = new RdcMruSlotProbeResult("MRU3", RdcMruSlotState.BlankOrMalformedValue, Detail: "[Existing empty string value]");
        store.Slots["MRU4"] = new RdcMruSlotProbeResult("MRU4", RdcMruSlotState.BlankOrMalformedValue, Detail: "[Existing whitespace-only string value]");
        store.Slots["MRU5"] = new RdcMruSlotProbeResult("MRU5", RdcMruSlotState.Unreadable, Detail: "Access denied");
        // MRU6 is genuinely absent and MUST be restored

        var backup = new RdcHistoryBackupDocument
        {
            TargetEndpoint = "restore.example",
            Entries =
            [
                new RdcHistoryBackupEntry { ValueName = "MRU0", ValueKind = RdcMruValueKind.String, EndpointValue = "restore.example" },
                new RdcHistoryBackupEntry { ValueName = "MRU1", ValueKind = RdcMruValueKind.String, EndpointValue = "restore.example" },
                new RdcHistoryBackupEntry { ValueName = "MRU2", ValueKind = RdcMruValueKind.String, EndpointValue = "restore.example" },
                new RdcHistoryBackupEntry { ValueName = "MRU3", ValueKind = RdcMruValueKind.String, EndpointValue = "restore.example" },
                new RdcHistoryBackupEntry { ValueName = "MRU4", ValueKind = RdcMruValueKind.String, EndpointValue = "restore.example" },
                new RdcHistoryBackupEntry { ValueName = "MRU5", ValueKind = RdcMruValueKind.String, EndpointValue = "restore.example" },
                new RdcHistoryBackupEntry { ValueName = "MRU6", ValueKind = RdcMruValueKind.String, EndpointValue = "restore.example" }
            ]
        };

        var manager = new RdcHistoryManager(store, new RdcHistoryBackupStore(_tempDir));
        var res = manager.RestoreBackup(backup);

        Assert.Equal(1, res.RestoredCount);
        Assert.Equal(["MRU6"], store.WrittenSlots);
        Assert.Equal(5, res.Conflicts.Count); // MRU0..MRU4 preserved as conflicts
        Assert.Single(res.Errors);            // MRU5 unreadable error
    }

    // -------------------------------------------------------------------------
    // RDP-005 / FU-001 / FU-002: Read-only preservation of legacy pending-exclusions.json
    // -------------------------------------------------------------------------

    [Fact]
    public void Rdp005_LegacyPendingExclusionInspector_PreservesFileUntouchedWithoutReplay()
    {
        // When absent, reports Exists = false without creating any file
        var absent = LegacyPendingExclusionInspector.Inspect(_tempDir);
        Assert.False(absent.Exists);
        Assert.Null(absent.WarningMessage);
        Assert.False(File.Exists(absent.FilePath));

        // When a legacy file exists from an earlier dev build, report an explicit warning and
        // preserve the exact file bytes untouched (never auto-replay or delete it).
        Directory.CreateDirectory(_tempDir);
        const string legacyJson = """
            {
              "schemaVersion": 1,
              "pendingExclusions": [
                { "profileId": "retained-id", "originalEndpoint": "old-target.example" }
              ]
            }
            """;
        File.WriteAllText(absent.FilePath, legacyJson, Encoding.UTF8);

        var detected = LegacyPendingExclusionInspector.Inspect(_tempDir);
        Assert.True(detected.Exists);
        Assert.Equal(1, detected.ParsedRecordCount);
        Assert.NotNull(detected.WarningMessage);
        Assert.Contains("preserved untouched", detected.WarningMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(legacyJson, File.ReadAllText(absent.FilePath, Encoding.UTF8));
    }

    // -------------------------------------------------------------------------
    // RDP-008: Direct .rdp file association inspection & trust metadata
    // -------------------------------------------------------------------------

    [Fact]
    public void Rdp008_AssociatedRdpFileInspection_IdentifiesDestinationHashDirectivesAndUncPath()
    {
        Directory.CreateDirectory(_tempDir);
        var rdpPath = Path.Combine(_tempDir, "direct.rdp");
        File.WriteAllText(rdpPath, """
            full address:s:actual-dest.example:3395
            authentication level:i:0
            drivestoredirect:s:*
            """, Encoding.UTF8);

        var parser = new RdpFileParser();
        var inspection1 = parser.InspectAssociatedFile(rdpPath);
        Assert.True(inspection1.Exists);
        Assert.True(inspection1.IsReadable);
        Assert.False(inspection1.IsNetworkPath);
        Assert.Equal("actual-dest.example:3395", inspection1.EffectiveAddress);
        Assert.Equal("actual-dest.example:3395", inspection1.NormalizedEndpointKey);
        Assert.NotNull(inspection1.ContentSha256Hex);
        Assert.Equal(64, inspection1.ContentSha256Hex!.Length);
        Assert.NotEmpty(inspection1.SecurityOrRedirectionDirectives);

        // Modify file on disk -> SHA-256 changes for tamper/modification detection
        File.WriteAllText(rdpPath, "full address:s:substituted-dest.example\r\n", Encoding.UTF8);
        var inspection2 = parser.InspectAssociatedFile(rdpPath);
        Assert.NotEqual(inspection1.ContentSha256Hex, inspection2.ContentSha256Hex);
        Assert.Equal("substituted-dest.example", inspection2.EffectiveAddress);

        // Direct launch plan clearly flags direct association (using Windows-style path to pass '/' switch guard)
        var windowsStylePath = @"C:\Users\Lab\direct.rdp";
        var profile = new ConnectionProfile
        {
            OriginalEndpoint = "displayed-host.example",
            Host = "displayed-host.example",
            RdpOptions = new RdpConnectionOptions { AssociatedRdpFilePath = windowsStylePath }
        };
        var plan = MstscLaunchPlanBuilder.Build(profile);
        Assert.True(plan.IsValid, plan.ErrorMessage);
        Assert.True(plan.Plan!.IsDirectAssociatedRdpFile);
        Assert.Contains("associated .rdp file", plan.Plan.TargetDisplay, StringComparison.OrdinalIgnoreCase);

        // Portable export strips both AssociatedRdpFilePath and AssociatedRdpFileSha256
        var cfg = new RdpDeckConfig { Connections = [profile] };
        profile.RdpOptions.AssociatedRdpFileSha256 = inspection1.ContentSha256Hex;
        var exported = new ConfigPortabilityService().ExportToJson(cfg);
        Assert.DoesNotContain(inspection1.ContentSha256Hex, exported, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("direct.rdp", exported, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // RDP-010: Explicit false display settings preserved in launch plan
    // -------------------------------------------------------------------------

    [Fact]
    public void Rdp010_ExplicitFalseFullScreenAndMultiMon_ArePreservedInGeneratedLaunchPlan()
    {
        var parser = new RdpFileParser();
        const string rdpContent = """
            full address:s:windowed.example
            screen mode id:i:1
            use multimon:i:0
            desktopwidth:i:1600
            desktopheight:i:900
            """;

        var imported = parser.ParseContent(rdpContent, "Windowed Host");
        Assert.True(imported.IsValid, imported.ErrorMessage);
        Assert.Equal(false, imported.Profile!.RdpOptions.FullScreen);
        Assert.Equal(false, imported.Profile.RdpOptions.UseAllMonitors);

        var planResult = MstscLaunchPlanBuilder.Build(imported.Profile);
        Assert.True(planResult.IsValid, planResult.ErrorMessage);
        Assert.True(planResult.Plan!.RequiresGeneratedRdpFile);
        Assert.Contains("screen mode id:i:1\r\n", planResult.Plan.GeneratedRdpContent!);
        Assert.Contains("use multimon:i:0\r\n", planResult.Plan.GeneratedRdpContent!);
        Assert.Contains("desktopwidth:i:1600\r\n", planResult.Plan.GeneratedRdpContent!);
        Assert.Contains("desktopheight:i:900\r\n", planResult.Plan.GeneratedRdpContent!);
    }

    // -------------------------------------------------------------------------
    // H-001: Icon dimension validation & bounded reads
    // -------------------------------------------------------------------------

    [Fact]
    public void H001_ValidateCustomIconBytes_RejectsTruncatedAndExtremeDimensionImages()
    {
        // Valid 1x1 PNG accepted
        var ok = EndpointParser.ValidateCustomIconBytes(Valid1x1Png);
        Assert.True(ok.IsValid, ok.ErrorMessage);

        // Truncated magic-only PNG rejected
        byte[] truncatedPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00];
        Assert.False(EndpointParser.ValidateCustomIconBytes(truncatedPng).IsValid);

        // Extreme aspect-ratio PNG (1 x 65535) rejected
        byte[] extremePng =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x01, // width = 1
            0x00, 0x00, 0xFF, 0xFF, // height = 65535
            0x08, 0x02, 0x00, 0x00, 0x00
        ];
        Assert.False(EndpointParser.ValidateCustomIconBytes(extremePng).IsValid);

        // BoundedFileReader enforces byte ceiling from a single stream handle
        Directory.CreateDirectory(_tempDir);
        var bigPath = Path.Combine(_tempDir, "big.bin");
        File.WriteAllBytes(bigPath, new byte[2048]);
        var bounded = BoundedFileReader.ReadAllBytes(bigPath, maxBytes: 1024);
        Assert.False(bounded.Success);
        Assert.True(bounded.ExceededLimit);
    }

    [Fact]
    public void Rdp002_RdpFileParser_RejectsConflictingFullAddressPortAndServerPort()
    {
        var parser = new RdpFileParser();
        const string conflicting = """
            full address:s:app.example:3390
            server port:i:3391
            """;

        var res = parser.ParseContent(conflicting);
        Assert.False(res.IsValid);
        Assert.Contains("port", res.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rdp001_ConnectionManager_RefusesAmbiguousDuplicateConnectionIdLookup()
    {
        var cfg = new RdpDeckConfig
        {
            Connections =
            [
                new ConnectionProfile { Id = "same", OriginalEndpoint = "one.example", Host = "one.example" },
                new ConnectionProfile { Id = "same", OriginalEndpoint = "two.example", Host = "two.example" }
            ]
        };

        Assert.False(ConnectionManager.DeleteFromRdpDeck(cfg, "same"));
        Assert.Equal(2, cfg.Connections.Count);

        // Reference-bound deletion deletes ONLY the exact profile instance
        var second = cfg.Connections[1];
        Assert.True(ConnectionManager.DeleteFromRdpDeck(cfg, second));
        Assert.Single(cfg.Connections);
        Assert.Equal("one.example", cfg.Connections[0].Host);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
