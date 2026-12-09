using System.Text;
using System.Text.Json;
using RDPDeck.Core.Storage;
using RDPDeck.Core.Validation;

namespace RDPDeck.Core.History;

/// <summary>
/// Authoritative validator for RDC history backup documents (RDP-006, RDP-007, H-003).
/// Enforces consistent limits, defined enum values, unique MRU value names, and
/// target-to-entry endpoint consistency at creation, load, and restore boundaries.
/// </summary>
public static class RdcHistoryBackupValidator
{
    public const int MaxBackupFileBytes = 512 * 1024; // 512 KiB
    public const int MaxBackupEntries = 256;

    public static (bool IsValid, string? ErrorMessage) Validate(RdcHistoryBackupDocument? doc)
    {
        if (doc is null)
        {
            return (false, "Backup document is null.");
        }

        if (doc.SchemaVersion <= 0 || doc.SchemaVersion > RdcHistoryBackupDocument.CurrentSchemaVersion)
        {
            return (false, $"Unsupported backup schema version ({doc.SchemaVersion}).");
        }

        if (string.IsNullOrWhiteSpace(doc.BackupId)
            || doc.BackupId.Length > ConfigValidator.MaxIdLength
            || doc.BackupId.Any(char.IsControl))
        {
            return (false, "Backup contains an invalid backup identifier.");
        }

        if (string.IsNullOrWhiteSpace(doc.TargetEndpoint))
        {
            return (false, "Backup target endpoint cannot be empty.");
        }

        var targetParsed = EndpointParser.TryParse(doc.TargetEndpoint);
        if (!targetParsed.IsValid || targetParsed.Endpoint is null)
        {
            return (false, $"Backup contains an invalid target endpoint: {targetParsed.ErrorMessage}");
        }

        if (doc.Entries is null || doc.Entries.Count == 0)
        {
            return (false, "Backup file contains no MRU entries.");
        }

        if (doc.Entries.Count > MaxBackupEntries)
        {
            return (false, $"Backup entry count ({doc.Entries.Count}) exceeds maximum supported limit ({MaxBackupEntries}).");
        }

        var seenValueNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in doc.Entries)
        {
            if (entry is null)
            {
                return (false, "Backup contains a null MRU entry.");
            }

            if (!RdcMruMatcher.TryParseMruValueName(entry.ValueName, out _))
            {
                return (false, "Backup contains an invalid registry value name.");
            }

            if (!seenValueNames.Add(entry.ValueName))
            {
                return (false, $"Backup contains duplicate registry value name '{entry.ValueName}'.");
            }

            if (!Enum.IsDefined(entry.ValueKind))
            {
                return (false, $"Backup entry '{entry.ValueName}' contains an unsupported registry value kind.");
            }

            var entryParsed = EndpointParser.TryParse(entry.EndpointValue);
            if (!entryParsed.IsValid || entryParsed.Endpoint is null)
            {
                return (false, $"Backup contains an invalid endpoint value: {entryParsed.ErrorMessage}");
            }

            // H-003: every backed-up MRU entry must match the backup's declared target endpoint
            if (!string.Equals(entryParsed.Endpoint.NormalizedKey, targetParsed.Endpoint.NormalizedKey, StringComparison.Ordinal))
            {
                return (false, $"Backup entry '{entry.ValueName}' does not match backup target endpoint '{doc.TargetEndpoint}'.");
            }
        }

        return (true, null);
    }
}

/// <summary>
/// Manages local JSON backups of deleted Windows RDC MRU entries under
/// %LOCALAPPDATA%\RDPDeck\Backups\RdcHistory\.
/// Kept strictly local and excluded from portable configuration exports.
/// </summary>
public sealed class RdcHistoryBackupStore : IRdcHistoryBackupStore
{
    public const int MaxBackupFileBytes = RdcHistoryBackupValidator.MaxBackupFileBytes;
    public const int MaxBackupEntries = RdcHistoryBackupValidator.MaxBackupEntries;

    public string BackupDirectory { get; }

    public RdcHistoryBackupStore(string? backupDirectory = null)
    {
        BackupDirectory = string.IsNullOrWhiteSpace(backupDirectory)
            ? GetDefaultBackupDirectory()
            : backupDirectory;
    }

    public static string GetDefaultBackupDirectory() =>
        Path.Combine(ConfigStore.GetDefaultConfigDirectory(), "Backups", "RdcHistory");

    public string CreateBackup(RdcHistoryBackupDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        document.SchemaVersion = RdcHistoryBackupDocument.CurrentSchemaVersion;
        if (string.IsNullOrWhiteSpace(document.BackupId))
        {
            document.BackupId = Guid.NewGuid().ToString("N");
        }

        if (string.IsNullOrWhiteSpace(document.RegistryPath))
        {
            document.RegistryPath = RdcHistoryBackupDocument.FixedDefaultKeyDisplayPath;
        }

        var (isValid, validationError) = RdcHistoryBackupValidator.Validate(document);
        if (!isValid)
        {
            throw new InvalidOperationException(validationError ?? "Backup document failed validation.");
        }

        var json = JsonSerializer.Serialize(document, ConfigStore.JsonOptions);
        var utf8ByteCount = Encoding.UTF8.GetByteCount(json);
        if (utf8ByteCount == 0 || utf8ByteCount > MaxBackupFileBytes)
        {
            throw new InvalidOperationException(
                $"Serialized RDC history backup ({utf8ByteCount} bytes) exceeds maximum restorable size ({MaxBackupFileBytes} bytes).");
        }

        Directory.CreateDirectory(BackupDirectory);

        var stamp = document.DeletedAtUtc.ToUniversalTime().ToString("yyyyMMdd-HHmmss");
        var safeIdChars = new string(document.BackupId.Where(char.IsAsciiLetterOrDigit).Take(8).ToArray());
        var shortId = safeIdChars.Length > 0 ? safeIdChars : Guid.NewGuid().ToString("N")[..8];
        var fileName = $"rdc-mru-backup-{stamp}-{shortId}.json";
        var targetPath = Path.Combine(BackupDirectory, fileName);
        var tempPath = Path.Combine(BackupDirectory, $"{fileName}.tmp.{Guid.NewGuid():N}");

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);

            // RDP-007: Verify the written backup is readable and valid through normal recovery before allowing deletion
            var (reloadedValid, reloadedDoc, reloadError) = LoadBackup(targetPath);
            if (!reloadedValid || reloadedDoc is null || reloadedDoc.Entries.Count != document.Entries.Count)
            {
                try { File.Delete(targetPath); } catch { /* ignore cleanup failure */ }
                throw new InvalidOperationException(
                    $"Created backup failed post-write recovery verification: {reloadError ?? "unknown error"}");
            }

            return targetPath;
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignore cleanup failure */ }
            }
        }
    }

    public IReadOnlyList<RdcHistoryBackupInfo> ListBackups()
    {
        if (!Directory.Exists(BackupDirectory))
        {
            return [];
        }

        var results = new List<RdcHistoryBackupInfo>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(BackupDirectory, "rdc-mru-backup-*.json"))
            {
                try
                {
                    var (isValid, doc, _) = LoadBackup(file);
                    if (isValid && doc is not null)
                    {
                        results.Add(new RdcHistoryBackupInfo(file, Path.GetFileName(file), doc));
                    }
                }
                catch
                {
                    // Isolate any unexpected file failure so other valid backups remain recoverable (RDP-006).
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return results;
        }

        return results
            .OrderByDescending(b => b.Document.DeletedAtUtc)
            .ThenByDescending(b => b.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public (bool IsValid, RdcHistoryBackupDocument? Document, string? ErrorMessage) LoadBackup(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return (false, null, "Backup file path cannot be empty.");
        }

        var read = BoundedFileReader.ReadAllUtf8Text(filePath, MaxBackupFileBytes);
        if (read.FileNotFound)
        {
            return (false, null, "Backup file does not exist.");
        }

        if (read.ExceededLimit)
        {
            return (false, null, "Backup file exceeds the maximum supported size.");
        }

        if (!read.Success || string.IsNullOrWhiteSpace(read.Text))
        {
            return (false, null, read.ErrorMessage ?? "Backup file is empty or unreadable.");
        }

        try
        {
            var doc = JsonSerializer.Deserialize<RdcHistoryBackupDocument>(read.Text, ConfigStore.JsonOptions);
            var (isValid, validationError) = RdcHistoryBackupValidator.Validate(doc);
            if (!isValid || doc is null)
            {
                return (false, null, validationError ?? "Backup file failed structural validation.");
            }

            // Always ignore any arbitrary serialized RegistryPath on load; restoration targets fixed HKCU Default key only.
            doc.RegistryPath = RdcHistoryBackupDocument.FixedDefaultKeyDisplayPath;

            return (true, doc, null);
        }
        catch (JsonException ex)
        {
            return (false, null, $"Backup file contains invalid JSON: {ex.Message}");
        }
    }
}
