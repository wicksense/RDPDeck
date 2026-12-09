using System.Text;
using System.Text.Json;
using RDPDeck.Core.Storage;
using RDPDeck.Core.Validation;

namespace RDPDeck.Core.History;

/// <summary>
/// Manages local JSON backups of deleted Windows RDC MRU entries under
/// %LOCALAPPDATA%\RDPDeck\Backups\RdcHistory\.
/// Kept strictly local and excluded from portable configuration exports.
/// </summary>
public sealed class RdcHistoryBackupStore : IRdcHistoryBackupStore
{
    public const int MaxBackupFileBytes = 512 * 1024; // 512 KiB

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

        if (document.Entries.Count == 0)
        {
            throw new InvalidOperationException("Cannot create an RDC history backup with zero entries.");
        }

        foreach (var entry in document.Entries)
        {
            if (!RdcMruMatcher.TryParseMruValueName(entry.ValueName, out _))
            {
                throw new InvalidOperationException($"Refused to back up non-MRU registry value name '{entry.ValueName}'.");
            }
        }

        Directory.CreateDirectory(BackupDirectory);

        document.SchemaVersion = RdcHistoryBackupDocument.CurrentSchemaVersion;
        if (string.IsNullOrWhiteSpace(document.BackupId))
        {
            document.BackupId = Guid.NewGuid().ToString("N");
        }

        var stamp = document.DeletedAtUtc.ToUniversalTime().ToString("yyyyMMdd-HHmmss");
        var shortId = document.BackupId.Length > 8 ? document.BackupId[..8] : document.BackupId;
        var fileName = $"rdc-mru-backup-{stamp}-{shortId}.json";
        var targetPath = Path.Combine(BackupDirectory, fileName);
        var tempPath = Path.Combine(BackupDirectory, $"{fileName}.tmp.{Guid.NewGuid():N}");

        var json = JsonSerializer.Serialize(document, ConfigStore.JsonOptions);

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
                var (isValid, doc, _) = LoadBackup(file);
                if (isValid && doc is not null)
                {
                    results.Add(new RdcHistoryBackupInfo(file, Path.GetFileName(file), doc));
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
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return (false, null, "Backup file does not exist.");
        }

        try
        {
            var info = new FileInfo(filePath);
            if (info.Length is 0 or > MaxBackupFileBytes)
            {
                return (false, null, "Backup file is empty or exceeds the maximum supported size.");
            }

            var json = File.ReadAllText(filePath, Encoding.UTF8);
            var doc = JsonSerializer.Deserialize<RdcHistoryBackupDocument>(json, ConfigStore.JsonOptions);
            if (doc is null)
            {
                return (false, null, "Backup file could not be deserialized.");
            }

            if (doc.SchemaVersion <= 0 || doc.SchemaVersion > RdcHistoryBackupDocument.CurrentSchemaVersion)
            {
                return (false, null, $"Unsupported backup schema version ({doc.SchemaVersion}).");
            }

            if (doc.Entries is null || doc.Entries.Count == 0)
            {
                return (false, null, "Backup file contains no MRU entries.");
            }

            foreach (var entry in doc.Entries)
            {
                if (!RdcMruMatcher.TryParseMruValueName(entry.ValueName, out _))
                {
                    return (false, null, "Backup contains an invalid registry value name.");
                }

                var parsed = EndpointParser.TryParse(entry.EndpointValue);
                if (!parsed.IsValid)
                {
                    return (false, null, $"Backup contains an invalid endpoint value: {parsed.ErrorMessage}");
                }
            }

            return (true, doc, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return (false, null, $"Could not read backup file: {ex.Message}");
        }
    }
}
