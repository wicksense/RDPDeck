using System.Text.Json.Serialization;
using RDPDeck.Core.Models;
using RDPDeck.Core.Validation;

namespace RDPDeck.Core.History;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RdcMruValueKind
{
    String,
    ExpandString
}

public enum RdcMruSlotState
{
    Absent,
    SupportedValue,
    UnsupportedValueKind,
    BlankOrMalformedValue,
    Unreadable
}

public sealed record RdcMruRegistryValue(
    string ValueName,
    RdcMruValueKind ValueKind,
    string RawValue,
    int MruIndex);

public sealed record RdcMruSlotProbeResult(
    string ValueName,
    RdcMruSlotState State,
    RdcMruRegistryValue? Value = null,
    string? RawKindDescription = null,
    string? Detail = null)
{
    public bool IsAbsent => State == RdcMruSlotState.Absent;
    public bool IsOccupied => State != RdcMruSlotState.Absent;
}

/// <summary>
/// Immutable binding created when the user confirms a Windows RDC history removal (RDP-001/RDP-002).
/// Prevents post-confirmation resolution against an ambiguous ID or contradictory endpoint.
/// </summary>
public sealed record ConfirmedHistoryRemovalTarget(
    ConnectionProfile Profile,
    string ProfileId,
    string FriendlyName,
    string EffectiveEndpoint,
    string NormalizedKey);

public sealed class RdcHistoryBackupEntry
{
    public string ValueName { get; set; } = string.Empty;
    public RdcMruValueKind ValueKind { get; set; } = RdcMruValueKind.String;
    public string EndpointValue { get; set; } = string.Empty;
}

public sealed class RdcHistoryBackupDocument
{
    public const int CurrentSchemaVersion = 1;
    public const string FixedDefaultKeyDisplayPath = @"HKEY_CURRENT_USER\Software\Microsoft\Terminal Server Client\Default";

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string BackupId { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset DeletedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string TargetEndpoint { get; set; } = string.Empty;
    public string? FriendlyName { get; set; }
    public string RegistryPath { get; set; } = FixedDefaultKeyDisplayPath;
    public List<RdcHistoryBackupEntry> Entries { get; set; } = [];
}

public sealed record RdcHistoryBackupInfo(
    string FilePath,
    string FileName,
    RdcHistoryBackupDocument Document);

public enum RdcHistoryDeleteOutcome
{
    Succeeded,
    NothingToDelete,
    BackupFailed,
    PermissionDenied,
    PartialFailure,
    VerificationFailed,
    RdcProcessRunning,
    ConcurrencyConflict,
    TransactionalUnavailable,
    RegistryRemovedLocalSaveFailed,
    Failed
}

public sealed record RdcHistoryValueFailure(string ValueName, string Error);

public sealed record RdcHistoryDeleteResult(
    RdcHistoryDeleteOutcome Outcome,
    IReadOnlyList<RdcMruRegistryValue> DeletedEntries,
    IReadOnlyList<RdcHistoryValueFailure> FailedEntries,
    string? BackupFilePath,
    bool VerificationPassed,
    string Message,
    string? ErrorDetail = null,
    bool LocalConfigPersisted = true,
    string? LocalPersistenceError = null,
    bool PendingRecoveryRecorded = false)
{
    public bool Succeeded => Outcome == RdcHistoryDeleteOutcome.Succeeded && LocalConfigPersisted;
}

public sealed record RdcHistoryRestoreConflict(
    string ValueName,
    string BackupEndpointValue,
    string ExistingEndpointValue);

public sealed record RdcHistoryRestoreResult(
    int RestoredCount,
    int SkippedIdenticalCount,
    IReadOnlyList<RdcHistoryRestoreConflict> Conflicts,
    IReadOnlyList<string> Errors,
    string SummaryMessage)
{
    public bool HasErrors => Errors.Count > 0;
    public bool HasConflicts => Conflicts.Count > 0;
    public bool SucceededWithoutErrors => Errors.Count == 0;
}

/// <summary>
/// Narrowly scoped interface restricted exclusively to individual MRU values under
/// HKEY_CURRENT_USER\Software\Microsoft\Terminal Server Client\Default.
/// Implementations must never modify the Servers subkey or delete registry keys.
/// </summary>
public interface IRdcMruRegistryStore
{
    string DefaultKeyDisplayPath { get; }
    IReadOnlyList<RdcMruRegistryValue> ReadMruValues();
    RdcMruRegistryValue? ReadSingleMruValue(string valueName);
    RdcMruSlotProbeResult ProbeMruSlot(string valueName);
    void DeleteMruValue(string valueName);
    void WriteMruValue(string valueName, RdcMruValueKind valueKind, string value);
}

public enum AtomicMruMutationStatus
{
    Committed,
    NothingToDelete,
    AlreadyIdentical,
    ConflictDetected,
    PermissionDenied,
    TransactionalUnavailable,
    Failed
}

public sealed record AtomicMruDeleteResult(
    AtomicMruMutationStatus Status,
    IReadOnlyList<RdcMruRegistryValue> DeletedEntries,
    string? ErrorDetail = null);

public sealed record AtomicMruRestoreResult(
    AtomicMruMutationStatus Status,
    RdcHistoryRestoreConflict? Conflict = null,
    string? ErrorDetail = null);

/// <summary>
/// Optional atomic transactional mutation capability for Windows Registry stores using
/// Enlist-First KTM/TxR transactions (RegOpenKeyTransactedW / RegCreateKeyTransactedW / CommitTransaction).
/// Callers must fail closed if TransactionalUnavailable is returned and never fall back silently
/// to non-transactional writes.
/// </summary>
public interface ITransactionalRdcMruRegistryStore
{
    AtomicMruDeleteResult TryDeleteMatchingEntriesAtomically(
        ParsedEndpoint target,
        IReadOnlyList<RdcMruRegistryValue> candidates);

    AtomicMruRestoreResult TryRestoreEntryIfAbsentAtomically(
        RdcHistoryBackupEntry entry,
        ParsedEndpoint parsedEntryEndpoint);
}

public interface IRdcProcessInspector
{
    bool IsMstscRunning();
}

public interface IRdcHistoryBackupStore
{
    string BackupDirectory { get; }
    string CreateBackup(RdcHistoryBackupDocument document);
    IReadOnlyList<RdcHistoryBackupInfo> ListBackups();
    (bool IsValid, RdcHistoryBackupDocument? Document, string? ErrorMessage) LoadBackup(string filePath);
}
