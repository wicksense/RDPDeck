using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using RDPDeck.Core.Discovery;
using RDPDeck.Core.History;
using RDPDeck.Core.Models;
using RDPDeck.Core.Services;
using RDPDeck.Core.Storage;
using RDPDeck.Core.Validation;
using Xunit;

namespace RDPDeck.Core.Tests;

/// <summary>
/// Platform-independent regression tests verifying every finding from the independent
/// follow-up security review (RDP-003, RDP-004, RDP-005, FU-001..FU-005, H-001 ICO DIB).
/// </summary>
public sealed class FollowUpSecurityRemediationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"rdpdeck-followup-core-{Guid.NewGuid():N}");

    // -------------------------------------------------------------------------
    // RDP-003: Missing native API fail-closed, exact backup binding, moved MRU slot
    // -------------------------------------------------------------------------

    private sealed class ThrowingTxMruStore : IRdcMruRegistryStore, ITransactionalRdcMruRegistryStore
    {
        private readonly Exception _exceptionToThrow;
        public Dictionary<string, RdcMruRegistryValue> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int NonTransactionalMutationCalls { get; private set; }

        public ThrowingTxMruStore(Exception exceptionToThrow) => _exceptionToThrow = exceptionToThrow;

        public string DefaultKeyDisplayPath => RdcHistoryBackupDocument.FixedDefaultKeyDisplayPath;
        public IReadOnlyList<RdcMruRegistryValue> ReadMruValues() => Values.Values.ToList();
        public RdcMruRegistryValue? ReadSingleMruValue(string valueName) => Values.GetValueOrDefault(valueName);
        public RdcMruSlotProbeResult ProbeMruSlot(string valueName) =>
            Values.TryGetValue(valueName, out var v)
                ? new RdcMruSlotProbeResult(valueName, RdcMruSlotState.SupportedValue, v)
                : new RdcMruSlotProbeResult(valueName, RdcMruSlotState.Absent);

        public void DeleteMruValue(string valueName)
        {
            NonTransactionalMutationCalls++;
            Values.Remove(valueName);
        }

        public void WriteMruValue(string valueName, RdcMruValueKind valueKind, string value)
        {
            NonTransactionalMutationCalls++;
            Values[valueName] = new RdcMruRegistryValue(valueName, valueKind, value, 0);
        }

        public AtomicMruDeleteResult TryDeleteMatchingEntriesAtomically(ParsedEndpoint target, IReadOnlyList<RdcMruRegistryValue> candidates) =>
            throw _exceptionToThrow;

        public AtomicMruRestoreResult TryRestoreEntryIfAbsentAtomically(RdcHistoryBackupEntry entry, ParsedEndpoint parsedEntryEndpoint) =>
            throw _exceptionToThrow;
    }

    [Fact]
    public void Rdp003_MissingNativeApiExceptions_FailClosedWithoutFallbackOnDeleteAndRestore()
    {
        Exception[] nativeExceptions =
        [
            new DllNotFoundException("ktmw32.dll not found"),
            new EntryPointNotFoundException("CreateTransaction not found"),
            new PlatformNotSupportedException("TxR unsupported")
        ];

        foreach (var ex in nativeExceptions)
        {
            var store = new ThrowingTxMruStore(ex);
            store.Values["MRU0"] = new RdcMruRegistryValue("MRU0", RdcMruValueKind.String, "target.example", 0);
            var backupStore = new RdcHistoryBackupStore(Path.Combine(_tempDir, Guid.NewGuid().ToString("N")));
            var manager = new RdcHistoryManager(store, backupStore, requireTransactionalMutations: true);

            var deleteResult = manager.DeleteMatchingEntries("target.example");
            Assert.Equal(RdcHistoryDeleteOutcome.TransactionalUnavailable, deleteResult.Outcome);
            Assert.False(deleteResult.Succeeded);
            Assert.False(deleteResult.VerificationPassed);
            Assert.Empty(deleteResult.DeletedEntries);
            Assert.Equal(0, store.NonTransactionalMutationCalls);
            Assert.True(store.Values.ContainsKey("MRU0"));

            var backupDoc = new RdcHistoryBackupDocument
            {
                TargetEndpoint = "restore.example",
                Entries = [new RdcHistoryBackupEntry { ValueName = "MRU1", ValueKind = RdcMruValueKind.String, EndpointValue = "restore.example" }]
            };
            var restoreResult = manager.RestoreBackup(backupDoc);
            Assert.True(restoreResult.HasErrors);
            Assert.Equal(0, restoreResult.RestoredCount);
            Assert.Equal(0, store.NonTransactionalMutationCalls);
            Assert.False(store.Values.ContainsKey("MRU1"));
        }
    }

    private sealed class MovedSlotTxStore : IRdcMruRegistryStore, ITransactionalRdcMruRegistryStore
    {
        public Dictionary<string, RdcMruRegistryValue> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string DefaultKeyDisplayPath => RdcHistoryBackupDocument.FixedDefaultKeyDisplayPath;
        public IReadOnlyList<RdcMruRegistryValue> ReadMruValues() => Values.Values.ToList();
        public RdcMruRegistryValue? ReadSingleMruValue(string valueName) => Values.GetValueOrDefault(valueName);
        public RdcMruSlotProbeResult ProbeMruSlot(string valueName) =>
            Values.TryGetValue(valueName, out var v)
                ? new RdcMruSlotProbeResult(valueName, RdcMruSlotState.SupportedValue, v)
                : new RdcMruSlotProbeResult(valueName, RdcMruSlotState.Absent);
        public void DeleteMruValue(string valueName) => Values.Remove(valueName);
        public void WriteMruValue(string valueName, RdcMruValueKind valueKind, string value) =>
            Values[valueName] = new RdcMruRegistryValue(valueName, valueKind, value, int.Parse(valueName[3..]));

        public AtomicMruDeleteResult TryDeleteMatchingEntriesAtomically(ParsedEndpoint target, IReadOnlyList<RdcMruRegistryValue> candidates)
        {
            // Simulate target moving from MRU0 to MRU1 right before enlistment so staged MRU0 is absent
            Values.Remove("MRU0");
            Values["MRU1"] = new RdcMruRegistryValue("MRU1", RdcMruValueKind.String, "target.example", 1);
            return new AtomicMruDeleteResult(AtomicMruMutationStatus.NothingToDelete, []);
        }

        public AtomicMruRestoreResult TryRestoreEntryIfAbsentAtomically(RdcHistoryBackupEntry entry, ParsedEndpoint parsedEntryEndpoint) =>
            new(AtomicMruMutationStatus.Committed);
    }

    [Fact]
    public void Rdp003_MovedMruSlot_MustNotReportVerifiedNothingToDelete()
    {
        var store = new MovedSlotTxStore();
        store.Values["MRU0"] = new RdcMruRegistryValue("MRU0", RdcMruValueKind.String, "target.example", 0);
        var backupStore = new RdcHistoryBackupStore(Path.Combine(_tempDir, "moved"));
        var manager = new RdcHistoryManager(store, backupStore, requireTransactionalMutations: true);

        var result = manager.DeleteMatchingEntries("target.example");

        Assert.Equal(RdcHistoryDeleteOutcome.ConcurrencyConflict, result.Outcome);
        Assert.False(result.Succeeded);
        Assert.False(result.VerificationPassed);
        Assert.Empty(result.DeletedEntries);
        Assert.True(store.Values.ContainsKey("MRU1"));
    }

    private sealed class MutatingOnProbeNonTxStore : IRdcMruRegistryStore
    {
        public Dictionary<string, RdcMruRegistryValue> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Action? BeforeProbe { get; set; }
        public int DeleteCalls { get; private set; }

        public string DefaultKeyDisplayPath => RdcHistoryBackupDocument.FixedDefaultKeyDisplayPath;
        public IReadOnlyList<RdcMruRegistryValue> ReadMruValues() => Values.Values.ToList();
        public RdcMruRegistryValue? ReadSingleMruValue(string valueName) => Values.GetValueOrDefault(valueName);
        public RdcMruSlotProbeResult ProbeMruSlot(string valueName)
        {
            BeforeProbe?.Invoke();
            BeforeProbe = null;
            return Values.TryGetValue(valueName, out var v)
                ? new RdcMruSlotProbeResult(valueName, RdcMruSlotState.SupportedValue, v)
                : new RdcMruSlotProbeResult(valueName, RdcMruSlotState.Absent);
        }

        public void DeleteMruValue(string valueName)
        {
            DeleteCalls++;
            Values.Remove(valueName);
        }

        public void WriteMruValue(string valueName, RdcMruValueKind valueKind, string value) =>
            Values[valueName] = new RdcMruRegistryValue(valueName, valueKind, value, int.Parse(valueName[3..]));
    }

    [Fact]
    public void Rdp003_NonTxMockPath_AlsoEnforcesExactRawStringAndKindComparison()
    {
        // Changed raw string (same normalized endpoint) must not be deleted
        var store1 = new MutatingOnProbeNonTxStore();
        store1.Values["MRU0"] = new RdcMruRegistryValue("MRU0", RdcMruValueKind.String, "target.example", 0);
        store1.BeforeProbe = () => store1.Values["MRU0"] = new RdcMruRegistryValue("MRU0", RdcMruValueKind.String, "TARGET.EXAMPLE:3389", 0);
        var res1 = new RdcHistoryManager(store1, new RdcHistoryBackupStore(Path.Combine(_tempDir, "nontx1"))).DeleteMatchingEntries("target.example");
        Assert.Equal(RdcHistoryDeleteOutcome.ConcurrencyConflict, res1.Outcome);
        Assert.False(res1.VerificationPassed);
        Assert.Equal(0, store1.DeleteCalls);

        // Changed value kind (String -> ExpandString) must not be deleted
        var store2 = new MutatingOnProbeNonTxStore();
        store2.Values["MRU0"] = new RdcMruRegistryValue("MRU0", RdcMruValueKind.String, "target.example", 0);
        store2.BeforeProbe = () => store2.Values["MRU0"] = new RdcMruRegistryValue("MRU0", RdcMruValueKind.ExpandString, "target.example", 0);
        var res2 = new RdcHistoryManager(store2, new RdcHistoryBackupStore(Path.Combine(_tempDir, "nontx2"))).DeleteMatchingEntries("target.example");
        Assert.Equal(RdcHistoryDeleteOutcome.ConcurrencyConflict, res2.Outcome);
        Assert.False(res2.VerificationPassed);
        Assert.Equal(0, store2.DeleteCalls);
    }

    // -------------------------------------------------------------------------
    // FU-003: Configuration save/load consistency across limits & merges
    // -------------------------------------------------------------------------

    [Fact]
    public void Fu003_ConfigStoreSave_RejectsExceedingLimitsAndPreservesExistingValidConfig()
    {
        var store = new ConfigStore(Path.Combine(_tempDir, "save-limits"));
        var valid = new RdpDeckConfig
        {
            Groups = Enumerable.Range(0, ConfigValidator.MaxGroups)
                .Select(i => new ConnectionGroup { Id = $"g{i}", Name = $"Group {i}" })
                .ToList()
        };
        store.Save(valid);
        var originalJson = File.ReadAllText(store.ConfigFilePath);

        // Attempt to save 201 groups — must be rejected BEFORE touching disk
        var invalid = valid.Clone();
        invalid.Groups.Add(new ConnectionGroup { Id = "g-extra", Name = "Extra Group" });
        var (saved, error) = store.TrySave(invalid);
        Assert.False(saved);
        Assert.NotNull(error);
        Assert.Contains("maximum group count", error, StringComparison.OrdinalIgnoreCase);

        // Existing valid config on disk must remain intact and load cleanly
        Assert.Equal(originalJson, File.ReadAllText(store.ConfigFilePath));
        var reloaded = store.Load();
        Assert.False(reloaded.WasCorrupted);
        Assert.Equal(ConfigValidator.MaxGroups, reloaded.Config.Groups.Count);
    }

    [Fact]
    public void Fu003_ConfigPortabilityMerge_RejectsLimitOverflowWithoutMutatingTarget()
    {
        var portability = new ConfigPortabilityService();
        var target = new RdpDeckConfig
        {
            Groups = Enumerable.Range(0, ConfigValidator.MaxGroups)
                .Select(i => new ConnectionGroup { Id = $"g{i}", Name = $"Group {i}" })
                .ToList()
        };
        var extraImport = new RdpDeckConfig
        {
            Groups = [new ConnectionGroup { Id = "extra", Name = "Extra Group" }]
        };

        var merged = portability.TryMergeInto(target, extraImport, out _, out var err);
        Assert.False(merged);
        Assert.NotNull(err);
        Assert.Equal(ConfigValidator.MaxGroups, target.Groups.Count);
        Assert.DoesNotContain(target.Groups, g => g.Id == "extra");

        // Save + Load round-trip must succeed cleanly
        var store = new ConfigStore(Path.Combine(_tempDir, "merge-roundtrip"));
        store.Save(target);
        Assert.False(store.Load().WasCorrupted);
    }

    [Fact]
    public void Fu003_ConfigStoreSave_RejectsSerializedSizeExceedingMaxConfigBytes()
    {
        var store = new ConfigStore(Path.Combine(_tempDir, "oversized-save"));

        // 50 valid 120 KiB custom PNG icons = ~8 MiB base64 JSON (> 5 MiB limit) while count <= 100
        var oversized = new RdpDeckConfig();
        var bigPng = BuildPaddedValidPng(120 * 1024);
        var b64 = Convert.ToBase64String(bigPng);
        for (var i = 0; i < 45; i++)
        {
            oversized.CustomIcons.Add(new CustomIconAsset
            {
                Id = $"icon-{i}",
                Name = $"Icon {i}",
                ContentType = "image/png",
                DataBase64 = b64
            });
        }

        var (saved, error) = store.TrySave(oversized);
        Assert.False(saved);
        Assert.NotNull(error);
        Assert.Contains("maximum allowed file size", error, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(store.ConfigFilePath));
    }

    [Fact]
    public void Fu003_ConnectionManagerAndDiscovery_EnforceMaxLimits()
    {
        var config = new RdpDeckConfig();
        for (var i = 0; i < ConfigValidator.MaxGroups; i++)
        {
            Assert.True(ConnectionManager.CreateGroup(config, $"Group {i}", out _).Success);
        }
        Assert.False(ConnectionManager.CreateGroup(config, "Group Overflow", out _).Success);
        Assert.Equal(ConfigValidator.MaxGroups, config.Groups.Count);

        for (var i = 0; i < ConfigValidator.MaxConnections; i++)
        {
            config.Connections.Add(new ConnectionProfile
            {
                Id = $"c{i}",
                FriendlyName = $"Host {i}",
                OriginalEndpoint = $"host{i}.example",
                Host = $"host{i}.example"
            });
        }

        Assert.False(ConnectionManager.AddManualConnection(config, "overflow.example", null, "Overflow", null, null, null, false, null, null, out _).Success);
        Assert.Null(ConnectionManager.DuplicateConnection(config, "c0"));

        var discovery = new RdcDiscoveryService();
        var merge = discovery.MergeIntoConfig(config, new RawRdcHistorySnapshot(
            [new RawMruEntry(0, "discovered-overflow.example")],
            []));
        Assert.Equal(0, merge.AddedCount);
        Assert.Equal(ConfigValidator.MaxConnections, config.Connections.Count);
        Assert.NotEmpty(merge.Warnings);

        var (valid, _, err) = ConfigStore.ValidateAndSerializeForSave(config);
        Assert.True(valid, err);
    }

    // -------------------------------------------------------------------------
    // FU-005: Discovery identity consistency
    // -------------------------------------------------------------------------

    [Fact]
    public void Fu005_ConfigValidator_RejectsConflictingDiscoveredKeyAndExclusionKey()
    {
        var portability = new ConfigPortabilityService();

        var badConnConfig = new RdpDeckConfig
        {
            Connections =
            [
                new ConnectionProfile
                {
                    Id = "p1",
                    OriginalEndpoint = "target.example",
                    Host = "target.example",
                    Source = ConnectionSource.Discovered,
                    DiscoveredKey = "unrelated.example:3389"
                }
            ]
        };

        var connJson = JsonSerializer.Serialize(badConnConfig, ConfigStore.JsonOptions);
        var connImport = portability.ParseAndValidateImport(connJson);
        Assert.False(connImport.IsValid);
        Assert.Contains("discovery key", connImport.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        var badExclusionConfig = new RdpDeckConfig
        {
            DeletedDiscoveredExclusions =
            [
                new DeletedDiscoveredExclusion
                {
                    NormalizedKey = "unrelated.example:3389",
                    OriginalEndpoint = "target.example"
                }
            ]
        };

        var exclJson = JsonSerializer.Serialize(badExclusionConfig, ConfigStore.JsonOptions);
        var exclImport = portability.ParseAndValidateImport(exclJson);
        Assert.False(exclImport.IsValid);
        Assert.Contains("normalized key", exclImport.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Fu005_ConnectionManager_AlwaysDerivesExclusionKeyFromAuthoritativeEndpoint()
    {
        var profile = new ConnectionProfile
        {
            Id = "p1",
            OriginalEndpoint = "target.example:3390",
            Host = "target.example",
            Port = 3390,
            Source = ConnectionSource.Discovered,
            DiscoveredKey = "unrelated.example:3389" // Untrusted/tampered metadata
        };
        var config = new RdpDeckConfig { Connections = [profile] };

        Assert.True(ConnectionManager.DeleteFromRdpDeck(config, profile, forceDiscoveryExclusion: true));

        Assert.DoesNotContain(config.DeletedDiscoveredExclusions, e => e.NormalizedKey == "unrelated.example:3389");
        var exclusion = Assert.Single(config.DeletedDiscoveredExclusions);
        Assert.Equal("target.example:3390", exclusion.NormalizedKey);
        Assert.Equal("target.example:3390", exclusion.OriginalEndpoint);
    }

    // -------------------------------------------------------------------------
    // H-001: ICO non-PNG inner DIB header and payload validation
    // -------------------------------------------------------------------------

    [Fact]
    public void H001_IcoValidation_RejectsOversizedMismatchedOrTruncatedDibPayloads()
    {
        // 1. Exact reviewer PoC: 32x32 directory entry wrapping DIB claiming 1,000,000 x 2,000,000
        var hugeDib = new byte[62];
        hugeDib[2] = 1;
        hugeDib[4] = 1;
        hugeDib[6] = 32;
        hugeDib[7] = 32;
        BinaryPrimitives.WriteUInt32LittleEndian(hugeDib.AsSpan(14), 40);
        BinaryPrimitives.WriteUInt32LittleEndian(hugeDib.AsSpan(18), 22);
        BinaryPrimitives.WriteUInt32LittleEndian(hugeDib.AsSpan(22), 40);
        BinaryPrimitives.WriteInt32LittleEndian(hugeDib.AsSpan(26), 1_000_000);
        BinaryPrimitives.WriteInt32LittleEndian(hugeDib.AsSpan(30), 2_000_000);
        Assert.False(EndpointParser.ValidateCustomIconBytesDetailed(hugeDib).IsValid);

        // 2. Directory claims 16x16 but inner DIB claims 32x32 (biHeight=64)
        var mismatchDib = BuildDibIco(dirW: 16, dirH: 16, dibW: 32, dibH: 64, planes: 1, bpp: 32, compression: 0, includePixels: true);
        Assert.False(EndpointParser.ValidateCustomIconBytesDetailed(mismatchDib).IsValid);

        // 3. Odd DIB height (violates ICO XOR+AND double-height rule)
        var oddHeightDib = BuildDibIco(dirW: 16, dirH: 16, dibW: 16, dibH: 31, planes: 1, bpp: 32, compression: 0, includePixels: true);
        Assert.False(EndpointParser.ValidateCustomIconBytesDetailed(oddHeightDib).IsValid);

        // 4. Truncated pixel payload (header only, missing XOR bitmap)
        var truncatedDib = BuildDibIco(dirW: 16, dirH: 16, dibW: 16, dibH: 32, planes: 1, bpp: 32, compression: 0, includePixels: false);
        Assert.False(EndpointParser.ValidateCustomIconBytesDetailed(truncatedDib).IsValid);

        // 5. Valid 16x16 32bpp DIB ICO must be accepted!
        var validDib = BuildDibIco(dirW: 16, dirH: 16, dibW: 16, dibH: 32, planes: 1, bpp: 32, compression: 0, includePixels: true);
        var ok = EndpointParser.ValidateCustomIconBytesDetailed(validDib);
        Assert.True(ok.IsValid, ok.ErrorMessage);
        Assert.Equal("image/x-icon", ok.ContentType);
        Assert.Equal(16, ok.Width);
        Assert.Equal(16, ok.Height);
    }

    private static byte[] BuildDibIco(byte dirW, byte dirH, int dibW, int dibH, ushort planes, ushort bpp, uint compression, bool includePixels)
    {
        var frameH = Math.Max(1, Math.Abs(dibH) / 2);
        var xorStride = ((Math.Max(1, dibW) * bpp + 31) / 32) * 4;
        var andStride = ((Math.Max(1, dibW) + 31) / 32) * 4;
        var pixelBytes = includePixels ? (xorStride * frameH) + (andStride * frameH) : 0;
        var payloadSize = 40 + pixelBytes;
        var total = new byte[22 + payloadSize];

        // ICONDIR (6 bytes)
        total[2] = 1; // ICO type
        total[4] = 1; // 1 image

        // ICONDIRENTRY (16 bytes at offset 6)
        total[6] = dirW;
        total[7] = dirH;
        BinaryPrimitives.WriteUInt16LittleEndian(total.AsSpan(10), planes);
        BinaryPrimitives.WriteUInt16LittleEndian(total.AsSpan(12), bpp);
        BinaryPrimitives.WriteUInt32LittleEndian(total.AsSpan(14), (uint)payloadSize);
        BinaryPrimitives.WriteUInt32LittleEndian(total.AsSpan(18), 22);

        // BITMAPINFOHEADER (40 bytes at offset 22)
        BinaryPrimitives.WriteUInt32LittleEndian(total.AsSpan(22), 40);
        BinaryPrimitives.WriteInt32LittleEndian(total.AsSpan(26), dibW);
        BinaryPrimitives.WriteInt32LittleEndian(total.AsSpan(30), dibH);
        BinaryPrimitives.WriteUInt16LittleEndian(total.AsSpan(34), planes);
        BinaryPrimitives.WriteUInt16LittleEndian(total.AsSpan(36), bpp);
        BinaryPrimitives.WriteUInt32LittleEndian(total.AsSpan(38), compression);
        return total;
    }

    private static byte[] BuildPaddedValidPng(int totalSize)
    {
        var bytes = new byte[totalSize];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 13);
        Encoding.ASCII.GetBytes("IHDR").CopyTo(bytes, 12);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), 32);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), 32);
        return bytes;
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
