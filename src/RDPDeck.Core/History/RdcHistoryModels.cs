using System.Text.Json.Serialization;

namespace RDPDeck.Core.History;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RdcMruValueKind
{
    String,
    ExpandString
}

public sealed record RdcMruRegistryValue(
    string ValueName,
    RdcMruValueKind ValueKind,
    string RawValue,
    int MruIndex);

public sealed class RdcHistoryBackupEntry
{
    public string ValueName { get; set; } = string.Empty;
    public RdcMruValueKind ValueKind { get; set; } = RdcMruValueKind.String;
    public string EndpointValue { get; set; } = string.Empty;
}

public sealed class RdcHistoryBackupDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string BackupId { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset DeletedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string TargetEndpoint { get; set; } = string.Empty;
    public string? FriendlyName { get; set; }
    public string RegistryPath { get; set; } = @"HKEY_CURRENT_USER\Software\Microsoft\Terminal Server Client\Default";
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
    string? ErrorDetail = null)
{
    public bool Succeeded => Outcome == RdcHistoryDeleteOutcome.Succeeded;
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
    void DeleteMruValue(string valueName);
    void WriteMruValue(string valueName, RdcMruValueKind valueKind, string value);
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
