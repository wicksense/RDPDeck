using System.Text.Json;
using RDPDeck.Core.Icons;
using RDPDeck.Core.Models;
using RDPDeck.Core.Validation;

namespace RDPDeck.Core.Storage;

public sealed record ConfigImportValidationResult(
    bool IsValid,
    RdpDeckConfig? Config,
    string? ErrorMessage,
    IReadOnlyList<string> Warnings)
{
    public static ConfigImportValidationResult Failure(string error) => new(false, null, error, []);
}

public sealed record ConfigMergeSummary(
    int GroupsAdded,
    int ConnectionsAdded,
    int ConnectionsUpdated,
    int CustomIconsAdded,
    int HiddenKeysAdded);

public sealed class ConfigPortabilityService
{
    public const int MaxImportJsonBytes = 5 * 1024 * 1024; // 5 MiB

    public string ExportToJson(RdpDeckConfig source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var portable = source.Clone();
        portable.SchemaVersion = RdpDeckConfig.CurrentSchemaVersion;
        portable.ExportedAtUtc = DateTimeOffset.UtcNow;

        // Strip machine-specific window geometry & machine-local startup preference / file paths
        portable.Preferences.WindowLeft = null;
        portable.Preferences.WindowTop = null;
        portable.Preferences.WindowWidth = null;
        portable.Preferences.WindowHeight = null;
        portable.Preferences.WindowMaximized = false;
        portable.Preferences.LaunchAtSignIn = false;

        foreach (var conn in portable.Connections)
        {
            // Machine-specific absolute .rdp file paths are not portable across machines
            if (conn.RdpOptions is not null)
            {
                conn.RdpOptions.AssociatedRdpFilePath = null;
            }
        }

        return JsonSerializer.Serialize(portable, ConfigStore.JsonOptions);
    }

    public ConfigImportValidationResult ParseAndValidateImport(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return ConfigImportValidationResult.Failure("Import file is empty.");
        }

        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxImportJsonBytes)
        {
            return ConfigImportValidationResult.Failure("Import file exceeds maximum allowed size (5 MB).");
        }

        RdpDeckConfig? imported;
        try
        {
            imported = JsonSerializer.Deserialize<RdpDeckConfig>(json, ConfigStore.JsonOptions);
        }
        catch (JsonException)
        {
            return ConfigImportValidationResult.Failure("Import file is not valid JSON.");
        }

        if (imported is null)
        {
            return ConfigImportValidationResult.Failure("Import file contains no configuration data.");
        }

        if (imported.SchemaVersion <= 0 || imported.SchemaVersion > RdpDeckConfig.CurrentSchemaVersion)
        {
            return ConfigImportValidationResult.Failure(
                $"Unsupported configuration schema version ({imported.SchemaVersion}).");
        }

        ConfigStore.NormalizeLoadedConfig(imported);
        var warnings = new List<string>();

        // Validate custom icons first (Base64 + magic bytes + size cap)
        var validIcons = new List<CustomIconAsset>();
        var validIconIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var icon in imported.CustomIcons)
        {
            if (string.IsNullOrWhiteSpace(icon.Id) || string.IsNullOrWhiteSpace(icon.DataBase64))
            {
                warnings.Add("Skipped an incomplete custom icon entry.");
                continue;
            }

            try
            {
                var bytes = Convert.FromBase64String(icon.DataBase64);
                var check = EndpointParser.ValidateCustomIconBytes(bytes);
                if (!check.IsValid)
                {
                    warnings.Add($"Skipped invalid custom icon '{icon.Name}': {check.ErrorMessage}");
                    continue;
                }

                icon.ContentType = check.ContentType!;
                if (validIconIds.Add(icon.Id))
                {
                    validIcons.Add(icon);
                }
            }
            catch (FormatException)
            {
                warnings.Add("Skipped a custom icon with invalid Base64 data.");
            }
        }
        imported.CustomIcons = validIcons;

        // Validate groups
        var validGroups = new List<ConnectionGroup>();
        var validGroupIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in imported.Groups)
        {
            var trimmedName = group.Name?.Trim();
            if (string.IsNullOrWhiteSpace(trimmedName) || trimmedName.Any(char.IsControl))
            {
                warnings.Add("Skipped a group with an invalid name.");
                continue;
            }

            group.Name = trimmedName;
            if (validGroupIds.Add(group.Id))
            {
                validGroups.Add(group);
            }
        }
        imported.Groups = validGroups;

        // Validate connections strictly as untrusted data
        var validConnections = new List<ConnectionProfile>();
        foreach (var conn in imported.Connections)
        {
            var parsed = EndpointParser.TryParse(conn.OriginalEndpoint, conn.Port);
            if (!parsed.IsValid || parsed.Endpoint is null)
            {
                return ConfigImportValidationResult.Failure(
                    $"Import contains an invalid connection endpoint: {parsed.ErrorMessage}");
            }

            var userCheck = EndpointParser.ValidateUsernameHint(conn.UsernameHint);
            if (!userCheck.IsValid)
            {
                return ConfigImportValidationResult.Failure(
                    $"Import contains an invalid username hint: {userCheck.ErrorMessage}");
            }

            var resCheck = EndpointParser.ValidateResolution(conn.RdpOptions.DesktopWidth, conn.RdpOptions.DesktopHeight);
            if (!resCheck.IsValid)
            {
                return ConfigImportValidationResult.Failure(
                    $"Import contains an invalid display resolution: {resCheck.ErrorMessage}");
            }

            var gwCheck = EndpointParser.ValidateGatewayHostname(conn.RdpOptions.GatewayHostname);
            if (!gwCheck.IsValid)
            {
                return ConfigImportValidationResult.Failure(gwCheck.ErrorMessage!);
            }

            // Never accept arbitrary local .rdp file paths blindly from an untrusted imported config
            if (!string.IsNullOrWhiteSpace(conn.RdpOptions.AssociatedRdpFilePath))
            {
                conn.RdpOptions.AssociatedRdpFilePath = null;
                warnings.Add("Cleared a machine-specific associated .rdp file path during import.");
            }

            // Normalize parsed endpoint fields while preserving original representation
            conn.OriginalEndpoint = parsed.Endpoint.OriginalEndpoint;
            conn.Host = parsed.Endpoint.Host;
            conn.Port = parsed.Endpoint.Port;

            if (conn.Source == ConnectionSource.Discovered && string.IsNullOrWhiteSpace(conn.DiscoveredKey))
            {
                conn.DiscoveredKey = parsed.Endpoint.NormalizedKey;
            }

            if (!string.IsNullOrWhiteSpace(conn.GroupId) && !validGroupIds.Contains(conn.GroupId))
            {
                conn.GroupId = null;
            }

            // Validate icon key
            if (conn.IconKey.StartsWith(BuiltInIcons.CustomPrefix, StringComparison.Ordinal))
            {
                var customId = conn.IconKey[BuiltInIcons.CustomPrefix.Length..];
                if (!validIconIds.Contains(customId))
                {
                    conn.IconKey = BuiltInIcons.DefaultIconKey;
                }
            }
            else if (!BuiltInIcons.IsBuiltIn(conn.IconKey))
            {
                conn.IconKey = BuiltInIcons.DefaultIconKey;
            }

            validConnections.Add(conn);
        }
        imported.Connections = validConnections;

        // Validate deleted discovery exclusions
        var validExclusions = new List<DeletedDiscoveredExclusion>();
        var seenExclusions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var exclusion in imported.DeletedDiscoveredExclusions)
        {
            if (string.IsNullOrWhiteSpace(exclusion.OriginalEndpoint))
            {
                continue;
            }

            var parsed = EndpointParser.TryParse(exclusion.OriginalEndpoint);
            if (!parsed.IsValid || parsed.Endpoint is null)
            {
                warnings.Add("Skipped an invalid deleted connection exclusion during import.");
                continue;
            }

            exclusion.NormalizedKey = parsed.Endpoint.NormalizedKey;
            exclusion.OriginalEndpoint = parsed.Endpoint.OriginalEndpoint;
            if (seenExclusions.Add(exclusion.NormalizedKey))
            {
                validExclusions.Add(exclusion);
            }
        }
        imported.DeletedDiscoveredExclusions = validExclusions;

        // Always keep LaunchAtSignIn disabled when importing onto another computer
        imported.Preferences.LaunchAtSignIn = false;

        return new ConfigImportValidationResult(true, imported, null, warnings);
    }

    public ConfigMergeSummary MergeInto(RdpDeckConfig target, RdpDeckConfig imported)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(imported);

        var groupsAdded = 0;
        var connectionsAdded = 0;
        var connectionsUpdated = 0;
        var iconsAdded = 0;
        var hiddenAdded = 0;

        // 1. Merge custom icons by ID
        var targetIconIds = new HashSet<string>(target.CustomIcons.Select(i => i.Id), StringComparer.Ordinal);
        foreach (var icon in imported.CustomIcons)
        {
            if (targetIconIds.Add(icon.Id))
            {
                target.CustomIcons.Add(icon.Clone());
                iconsAdded++;
            }
        }

        // 2. Merge groups by ID or case-insensitive name, maintaining an ID remapping table
        var groupIdMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var nextGroupOrder = target.Groups.Count == 0 ? 0 : target.Groups.Max(g => g.SortOrder) + 1;

        foreach (var impGroup in imported.Groups)
        {
            var matchById = target.Groups.FirstOrDefault(g => string.Equals(g.Id, impGroup.Id, StringComparison.Ordinal));
            if (matchById is not null)
            {
                groupIdMap[impGroup.Id] = matchById.Id;
                continue;
            }

            var matchByName = target.Groups.FirstOrDefault(g =>
                string.Equals(g.Name, impGroup.Name, StringComparison.OrdinalIgnoreCase));
            if (matchByName is not null)
            {
                groupIdMap[impGroup.Id] = matchByName.Id;
                continue;
            }

            var clone = impGroup.Clone();
            clone.SortOrder = nextGroupOrder++;
            target.Groups.Add(clone);
            groupIdMap[impGroup.Id] = clone.Id;
            groupsAdded++;
        }

        // 3. Merge hidden discovered keys and deleted exclusions
        var hiddenSet = new HashSet<string>(target.HiddenDiscoveredKeys, StringComparer.Ordinal);
        foreach (var hiddenKey in imported.HiddenDiscoveredKeys)
        {
            if (!string.IsNullOrWhiteSpace(hiddenKey) && hiddenSet.Add(hiddenKey))
            {
                target.HiddenDiscoveredKeys.Add(hiddenKey);
                hiddenAdded++;
            }
        }

        var exclusionSet = new HashSet<string>(
            target.DeletedDiscoveredExclusions.Select(e => e.NormalizedKey),
            StringComparer.Ordinal);
        foreach (var exclusion in imported.DeletedDiscoveredExclusions)
        {
            if (!string.IsNullOrWhiteSpace(exclusion.NormalizedKey) && exclusionSet.Add(exclusion.NormalizedKey))
            {
                target.DeletedDiscoveredExclusions.Add(exclusion.Clone());
            }
        }

        // 4. Merge connections
        var nextConnOrder = target.Connections.Count == 0 ? 0 : target.Connections.Max(c => c.SortOrder) + 1;
        foreach (var impConn in imported.Connections)
        {
            var remappedGroupId = impConn.GroupId is not null && groupIdMap.TryGetValue(impConn.GroupId, out var mapped)
                ? mapped
                : null;

            // Match by exact ID first
            var existingById = target.Connections.FirstOrDefault(c =>
                string.Equals(c.Id, impConn.Id, StringComparison.Ordinal));

            if (existingById is not null)
            {
                ApplyMergedFields(existingById, impConn, remappedGroupId);
                connectionsUpdated++;
                continue;
            }

            // If both are discovered entries for the same DiscoveredKey, merge metadata rather than duplicating
            if (impConn.Source == ConnectionSource.Discovered && !string.IsNullOrWhiteSpace(impConn.DiscoveredKey))
            {
                var existingDiscovered = target.Connections.FirstOrDefault(c =>
                    c.Source == ConnectionSource.Discovered
                    && string.Equals(c.DiscoveredKey, impConn.DiscoveredKey, StringComparison.Ordinal));

                if (existingDiscovered is not null)
                {
                    ApplyMergedFields(existingDiscovered, impConn, remappedGroupId);
                    connectionsUpdated++;
                    continue;
                }
            }

            // Add new connection (distinct manual profiles with same endpoint are intentionally preserved!)
            var clone = impConn.Clone();
            clone.GroupId = remappedGroupId;
            clone.SortOrder = nextConnOrder++;
            target.Connections.Add(clone);
            connectionsAdded++;
        }

        return new ConfigMergeSummary(groupsAdded, connectionsAdded, connectionsUpdated, iconsAdded, hiddenAdded);
    }

    public RdpDeckConfig PrepareReplacement(RdpDeckConfig validatedImport)
    {
        ArgumentNullException.ThrowIfNull(validatedImport);
        var copy = validatedImport.Clone();
        copy.ExportedAtUtc = null;
        copy.Preferences.LaunchAtSignIn = false;
        return copy;
    }

    public void RestoreDefaultPreferences(RdpDeckConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Preferences = AppPreferences.CreateDefaults();
    }

    private static void ApplyMergedFields(ConnectionProfile target, ConnectionProfile imported, string? remappedGroupId)
    {
        if (!string.IsNullOrWhiteSpace(imported.FriendlyName))
        {
            target.FriendlyName = imported.FriendlyName;
        }

        if (!string.IsNullOrWhiteSpace(imported.Description))
        {
            target.Description = imported.Description;
        }

        if (!string.IsNullOrWhiteSpace(imported.UsernameHint))
        {
            target.UsernameHint = imported.UsernameHint;
        }

        if (remappedGroupId is not null)
        {
            target.GroupId = remappedGroupId;
        }

        target.IsFavorite = target.IsFavorite || imported.IsFavorite;
        target.IsHidden = target.IsHidden || imported.IsHidden;

        if (!string.IsNullOrWhiteSpace(imported.IconKey) && imported.IconKey != BuiltInIcons.DefaultIconKey)
        {
            target.IconKey = imported.IconKey;
        }

        if (imported.LastLaunchedUtc.HasValue && (!target.LastLaunchedUtc.HasValue || imported.LastLaunchedUtc > target.LastLaunchedUtc))
        {
            target.LastLaunchedUtc = imported.LastLaunchedUtc;
        }

        if (imported.RdpOptions.HasAnyOverride)
        {
            target.RdpOptions = imported.RdpOptions.Clone();
        }
    }
}
