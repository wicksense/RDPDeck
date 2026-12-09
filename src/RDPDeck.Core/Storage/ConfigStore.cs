using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RDPDeck.Core.Models;

namespace RDPDeck.Core.Storage;

public sealed record ConfigLoadResult(
    RdpDeckConfig Config,
    bool WasMissing,
    bool WasCorrupted,
    string? CorruptedBackupPath,
    string? WarningMessage);

public sealed class ConfigStore
{
    public const string DefaultConfigFileName = "config.json";

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public string ConfigDirectory { get; }
    public string ConfigFilePath { get; }

    public ConfigStore(string? configDirectory = null)
    {
        ConfigDirectory = string.IsNullOrWhiteSpace(configDirectory)
            ? GetDefaultConfigDirectory()
            : configDirectory;
        ConfigFilePath = Path.Combine(ConfigDirectory, DefaultConfigFileName);
    }

    public static string GetDefaultConfigDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = AppContext.BaseDirectory;
        }

        return Path.Combine(localAppData, "RDPDeck");
    }

    public ConfigLoadResult Load()
    {
        var readResult = BoundedFileReader.ReadAllUtf8Text(ConfigFilePath, ConfigValidator.MaxConfigBytes);
        if (readResult.FileNotFound)
        {
            return new ConfigLoadResult(
                Config: new RdpDeckConfig(),
                WasMissing: true,
                WasCorrupted: false,
                CorruptedBackupPath: null,
                WarningMessage: null);
        }

        if (!readResult.Success || readResult.Text is null)
        {
            return HandleCorruption(readResult.ErrorMessage ?? "Configuration file could not be read.");
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<RdpDeckConfig>(readResult.Text, JsonOptions);
            if (parsed is null)
            {
                return HandleCorruption("Configuration file deserialized to null.");
            }

            var validation = ConfigValidator.ValidateAndNormalize(parsed, isPortableImport: false);
            if (!validation.IsValid)
            {
                return HandleCorruption(validation.ErrorMessage ?? "Configuration file failed structural validation.");
            }

            return new ConfigLoadResult(
                Config: parsed,
                WasMissing: false,
                WasCorrupted: false,
                CorruptedBackupPath: null,
                WarningMessage: null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return HandleCorruption("Configuration file could not be read or contained invalid JSON.");
        }
    }

    /// <summary>
    /// Validates the full configuration object graph and serialized UTF-8 byte size before
    /// persisting or accepting a merge/mutation (FU-003). Guarantees that every successfully
    /// saved configuration remains readable through ConfigStore.Load().
    /// </summary>
    public static (bool IsValid, string? SerializedJson, string? ErrorMessage) ValidateAndSerializeForSave(RdpDeckConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var candidate = config.Clone();
        candidate.SchemaVersion = RdpDeckConfig.CurrentSchemaVersion;
        candidate.ExportedAtUtc = null;

        var validation = ConfigValidator.ValidateAndNormalize(candidate, isPortableImport: false);
        if (!validation.IsValid)
        {
            return (false, null, validation.ErrorMessage ?? "Configuration failed validation.");
        }

        var json = JsonSerializer.Serialize(candidate, JsonOptions);
        if (Encoding.UTF8.GetByteCount(json) > ConfigValidator.MaxConfigBytes)
        {
            return (false, null, $"Configuration exceeds maximum allowed file size ({ConfigValidator.MaxConfigBytes / (1024 * 1024)} MB).");
        }

        return (true, json, null);
    }

    public void Save(RdpDeckConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        // FU-003: Validate complete configuration and serialized byte limit BEFORE touching disk.
        var (isValid, json, validationError) = ValidateAndSerializeForSave(config);
        if (!isValid || json is null)
        {
            throw new InvalidOperationException(validationError ?? "Configuration failed validation before saving.");
        }

        Directory.CreateDirectory(ConfigDirectory);

        config.SchemaVersion = RdpDeckConfig.CurrentSchemaVersion;
        config.ExportedAtUtc = null;

        var tempFile = Path.Combine(ConfigDirectory, $"{DefaultConfigFileName}.tmp.{Guid.NewGuid():N}");
        var backupFile = Path.Combine(ConfigDirectory, $"{DefaultConfigFileName}.bak");

        try
        {
            using (var fs = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(ConfigFilePath))
            {
                try
                {
                    File.Copy(ConfigFilePath, backupFile, overwrite: true);
                }
                catch
                {
                    // Backup copy is best-effort; do not fail atomic replacement.
                }
            }

            File.Move(tempFile, ConfigFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                try { File.Delete(tempFile); } catch { /* ignore cleanup failure */ }
            }
        }
    }

    public (bool Success, string? ErrorMessage) TrySave(RdpDeckConfig config)
    {
        try
        {
            Save(config);
            return (true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return (false, ex.Message);
        }
    }

    private ConfigLoadResult HandleCorruption(string reason)
    {
        string? backupPath = null;
        try
        {
            if (File.Exists(ConfigFilePath))
            {
                var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss");
                var suffix = Guid.NewGuid().ToString("N")[..8];
                backupPath = Path.Combine(ConfigDirectory, $"config.corrupt.{stamp}-{suffix}.json");
                File.Copy(ConfigFilePath, backupPath, overwrite: false);
            }
        }
        catch
        {
            backupPath = null;
        }

        var warning = backupPath is not null
            ? $"{reason} Your previous file was preserved at '{Path.GetFileName(backupPath)}' and default settings were loaded."
            : $"{reason} Default settings were loaded without deleting the existing file.";

        return new ConfigLoadResult(
            Config: new RdpDeckConfig(),
            WasMissing: false,
            WasCorrupted: true,
            CorruptedBackupPath: backupPath,
            WarningMessage: warning);
    }

    internal static void NormalizeLoadedConfig(RdpDeckConfig config)
    {
        config.Preferences ??= AppPreferences.CreateDefaults();
        config.Groups ??= [];
        config.Connections ??= [];
        config.CustomIcons ??= [];
        config.HiddenDiscoveredKeys ??= [];
        config.DeletedDiscoveredExclusions ??= [];

        foreach (var conn in config.Connections)
        {
            if (string.IsNullOrWhiteSpace(conn.Id))
            {
                conn.Id = Guid.NewGuid().ToString("N");
            }

            conn.RdpOptions ??= new RdpConnectionOptions();
            conn.RdpOptions.UnsupportedImportedSettings ??= [];

            if (string.IsNullOrWhiteSpace(conn.IconKey))
            {
                conn.IconKey = "computer";
            }
        }

        foreach (var grp in config.Groups)
        {
            if (string.IsNullOrWhiteSpace(grp.Id))
            {
                grp.Id = Guid.NewGuid().ToString("N");
            }
        }
    }
}
