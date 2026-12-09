using System.Net;
using System.Net.Sockets;
using RDPDeck.Core.Icons;
using RDPDeck.Core.Models;
using RDPDeck.Core.Validation;

namespace RDPDeck.Core.Storage;

public sealed record ConfigValidationResult(
    bool IsValid,
    string? ErrorMessage,
    IReadOnlyList<string> Warnings)
{
    public static ConfigValidationResult Failure(string error) => new(false, error, []);
}

/// <summary>
/// Authoritative object-graph validator for both local config.json loading and portable JSON imports.
/// Enforces unique identities (RDP-001), endpoint/port consistency (RDP-002), null-safety and structural
/// integrity (RDP-006), and collection/asset bounds (H-001).
/// </summary>
public static class ConfigValidator
{
    public const int MaxConfigBytes = 5 * 1024 * 1024; // 5 MiB
    public const int MaxConnections = 2000;
    public const int MaxGroups = 200;
    public const int MaxCustomIcons = 100;
    public const int MaxHiddenKeys = 2000;
    public const int MaxDeletedExclusions = 2000;
    public const int MaxUnsupportedSettingsPerConnection = 200;
    public const int MaxIdLength = 128;
    public const int MaxGroupNameLength = 80;
    public const int MaxFriendlyNameLength = 200;
    public const int MaxDescriptionLength = 1000;
    public const int MaxSettingLineLength = 512;

    public static ConfigValidationResult ValidateAndNormalize(RdpDeckConfig? config, bool isPortableImport)
    {
        if (config is null)
        {
            return ConfigValidationResult.Failure("Configuration contains no data.");
        }

        if (config.SchemaVersion <= 0 || config.SchemaVersion > RdpDeckConfig.CurrentSchemaVersion)
        {
            return ConfigValidationResult.Failure(
                $"Unsupported configuration schema version ({config.SchemaVersion}).");
        }

        var warnings = new List<string>();

        config.Preferences ??= AppPreferences.CreateDefaults();
        if (!Enum.IsDefined(config.Preferences.Theme)
            || !Enum.IsDefined(config.Preferences.ViewMode)
            || !Enum.IsDefined(config.Preferences.TileSize)
            || !Enum.IsDefined(config.Preferences.SortBy))
        {
            return ConfigValidationResult.Failure("Configuration contains an unsupported preference enum value.");
        }

        config.Groups ??= [];
        config.Connections ??= [];
        config.CustomIcons ??= [];
        config.HiddenDiscoveredKeys ??= [];
        config.DeletedDiscoveredExclusions ??= [];

        if (config.Groups.Count > MaxGroups)
        {
            return ConfigValidationResult.Failure($"Configuration exceeds maximum group count ({MaxGroups}).");
        }

        if (config.Connections.Count > MaxConnections)
        {
            return ConfigValidationResult.Failure($"Configuration exceeds maximum connection count ({MaxConnections}).");
        }

        if (config.CustomIcons.Count > MaxCustomIcons)
        {
            return ConfigValidationResult.Failure($"Configuration exceeds maximum custom icon count ({MaxCustomIcons}).");
        }

        if (config.HiddenDiscoveredKeys.Count > MaxHiddenKeys)
        {
            return ConfigValidationResult.Failure($"Configuration exceeds maximum hidden key count ({MaxHiddenKeys}).");
        }

        if (config.DeletedDiscoveredExclusions.Count > MaxDeletedExclusions)
        {
            return ConfigValidationResult.Failure($"Configuration exceeds maximum deleted exclusion count ({MaxDeletedExclusions}).");
        }

        // 1. Validate custom icons (reject null elements and duplicate IDs)
        var validIcons = new List<CustomIconAsset>();
        var validIconIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var icon in config.CustomIcons)
        {
            if (icon is null)
            {
                return ConfigValidationResult.Failure("Configuration contains a null custom icon entry.");
            }

            if (string.IsNullOrWhiteSpace(icon.Id))
            {
                if (isPortableImport)
                {
                    warnings.Add("Skipped an incomplete custom icon entry with missing ID.");
                    continue;
                }

                return ConfigValidationResult.Failure("Configuration contains a custom icon with an empty ID.");
            }

            if (!IsValidIdentifier(icon.Id))
            {
                return ConfigValidationResult.Failure("Configuration contains a custom icon with an invalid ID.");
            }

            if (!validIconIds.Add(icon.Id))
            {
                return ConfigValidationResult.Failure($"Configuration contains a duplicate custom icon ID '{icon.Id}'.");
            }

            if (string.IsNullOrWhiteSpace(icon.DataBase64))
            {
                if (isPortableImport)
                {
                    validIconIds.Remove(icon.Id);
                    warnings.Add("Skipped an incomplete custom icon entry with missing image data.");
                    continue;
                }

                return ConfigValidationResult.Failure($"Custom icon '{icon.Id}' has empty image data.");
            }

            // Fast upper bound check before Base64 allocation
            var maxBase64Chars = ((EndpointParser.MaxCustomIconBytes + 2) / 3) * 4 + 64;
            if (icon.DataBase64.Length > maxBase64Chars)
            {
                if (isPortableImport)
                {
                    validIconIds.Remove(icon.Id);
                    warnings.Add($"Skipped oversized custom icon '{icon.Name}'.");
                    continue;
                }

                return ConfigValidationResult.Failure($"Custom icon '{icon.Id}' exceeds maximum allowed size.");
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(icon.DataBase64);
            }
            catch (FormatException)
            {
                if (isPortableImport)
                {
                    validIconIds.Remove(icon.Id);
                    warnings.Add("Skipped a custom icon with invalid Base64 data.");
                    continue;
                }

                return ConfigValidationResult.Failure($"Custom icon '{icon.Id}' contains invalid Base64 data.");
            }

            var check = EndpointParser.ValidateCustomIconBytesDetailed(bytes);
            if (!check.IsValid)
            {
                if (isPortableImport)
                {
                    validIconIds.Remove(icon.Id);
                    warnings.Add($"Skipped invalid custom icon '{icon.Name}': {check.ErrorMessage}");
                    continue;
                }

                return ConfigValidationResult.Failure($"Custom icon '{icon.Id}' is invalid: {check.ErrorMessage}");
            }

            icon.Name = SanitizeText(icon.Name, MaxGroupNameLength, "Custom Icon");
            icon.ContentType = check.ContentType!;
            validIcons.Add(icon);
        }
        config.CustomIcons = validIcons;

        // 2. Validate groups (reject null elements and duplicate IDs)
        var validGroups = new List<ConnectionGroup>();
        var validGroupIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in config.Groups)
        {
            if (group is null)
            {
                return ConfigValidationResult.Failure("Configuration contains a null group entry.");
            }

            if (string.IsNullOrWhiteSpace(group.Id))
            {
                group.Id = GenerateUniqueId(validGroupIds);
            }
            else
            {
                if (!IsValidIdentifier(group.Id))
                {
                    return ConfigValidationResult.Failure("Configuration contains a group with an invalid ID.");
                }

                if (!validGroupIds.Add(group.Id))
                {
                    return ConfigValidationResult.Failure($"Configuration contains a duplicate group ID '{group.Id}'.");
                }
            }

            var trimmedName = group.Name?.Trim();
            if (string.IsNullOrWhiteSpace(trimmedName) || trimmedName.Length > MaxGroupNameLength || trimmedName.Any(char.IsControl))
            {
                return ConfigValidationResult.Failure("Configuration contains a group with an invalid name.");
            }

            group.Name = trimmedName;
            validGroups.Add(group);
        }
        config.Groups = validGroups;

        // 3. Validate connections (reject null elements, duplicate IDs, contradictory endpoints/ports)
        var validConnections = new List<ConnectionProfile>();
        var seenConnectionIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var conn in config.Connections)
        {
            if (conn is null)
            {
                return ConfigValidationResult.Failure("Configuration contains a null connection entry.");
            }

            if (string.IsNullOrWhiteSpace(conn.Id))
            {
                conn.Id = GenerateUniqueId(seenConnectionIds);
            }
            else
            {
                if (!IsValidIdentifier(conn.Id))
                {
                    return ConfigValidationResult.Failure("Configuration contains a connection with an invalid ID.");
                }

                if (!seenConnectionIds.Add(conn.Id))
                {
                    return ConfigValidationResult.Failure($"Configuration contains a duplicate connection ID '{conn.Id}'.");
                }
            }

            if (!Enum.IsDefined(conn.Source))
            {
                return ConfigValidationResult.Failure("Configuration contains an unsupported connection source value.");
            }

            var parsed = EndpointParser.TryParse(conn.OriginalEndpoint, conn.Port);
            if (!parsed.IsValid || parsed.Endpoint is null)
            {
                return ConfigValidationResult.Failure(
                    $"Configuration contains an invalid connection endpoint: {parsed.ErrorMessage}");
            }

            // Ensure stored Host does not contradict parsed OriginalEndpoint
            if (!string.IsNullOrWhiteSpace(conn.Host) && !HostsMatch(conn.Host.Trim(), parsed.Endpoint))
            {
                return ConfigValidationResult.Failure(
                    $"Connection '{conn.Id}' has a host field ('{conn.Host}') that conflicts with its endpoint ('{conn.OriginalEndpoint}').");
            }

            var userCheck = EndpointParser.ValidateUsernameHint(conn.UsernameHint);
            if (!userCheck.IsValid)
            {
                return ConfigValidationResult.Failure(
                    $"Configuration contains an invalid username hint: {userCheck.ErrorMessage}");
            }

            var discoveredUserCheck = EndpointParser.ValidateUsernameHint(conn.DiscoveredUsernameHint);
            if (!discoveredUserCheck.IsValid)
            {
                return ConfigValidationResult.Failure(
                    $"Configuration contains an invalid discovered username hint: {discoveredUserCheck.ErrorMessage}");
            }

            conn.RdpOptions ??= new RdpConnectionOptions();
            conn.RdpOptions.UnsupportedImportedSettings ??= [];

            if (conn.RdpOptions.UnsupportedImportedSettings.Count > MaxUnsupportedSettingsPerConnection)
            {
                return ConfigValidationResult.Failure(
                    $"Connection '{conn.Id}' exceeds maximum unsupported settings list count.");
            }

            foreach (var setting in conn.RdpOptions.UnsupportedImportedSettings)
            {
                if (setting is null || setting.Length > MaxSettingLineLength)
                {
                    return ConfigValidationResult.Failure(
                        $"Connection '{conn.Id}' contains a null or oversized unsupported setting entry.");
                }
            }

            var resCheck = EndpointParser.ValidateResolution(conn.RdpOptions.DesktopWidth, conn.RdpOptions.DesktopHeight);
            if (!resCheck.IsValid)
            {
                return ConfigValidationResult.Failure(
                    $"Configuration contains an invalid display resolution: {resCheck.ErrorMessage}");
            }

            var gwCheck = EndpointParser.ValidateGatewayHostname(conn.RdpOptions.GatewayHostname);
            if (!gwCheck.IsValid)
            {
                return ConfigValidationResult.Failure(gwCheck.ErrorMessage!);
            }

            if (conn.RdpOptions.GatewayUsageMethod.HasValue && conn.RdpOptions.GatewayUsageMethod.Value is < 0 or > 4)
            {
                return ConfigValidationResult.Failure("Configuration contains an invalid RD Gateway usage method.");
            }

            if (isPortableImport)
            {
                // Never accept machine-local .rdp file paths from an imported config
                if (!string.IsNullOrWhiteSpace(conn.RdpOptions.AssociatedRdpFilePath))
                {
                    conn.RdpOptions.AssociatedRdpFilePath = null;
                    conn.RdpOptions.AssociatedRdpFileSha256 = null;
                    warnings.Add("Cleared a machine-specific associated .rdp file path during import.");
                }
                else
                {
                    conn.RdpOptions.AssociatedRdpFileSha256 = null;
                }
            }
            else
            {
                var rdpPathCheck = EndpointParser.ValidateAssociatedRdpFilePath(conn.RdpOptions.AssociatedRdpFilePath);
                if (!rdpPathCheck.IsValid)
                {
                    return ConfigValidationResult.Failure(
                        $"Configuration contains an invalid associated .rdp file path: {rdpPathCheck.ErrorMessage}");
                }

                if (!string.IsNullOrWhiteSpace(conn.RdpOptions.AssociatedRdpFileSha256)
                    && !IsValidSha256Hex(conn.RdpOptions.AssociatedRdpFileSha256))
                {
                    conn.RdpOptions.AssociatedRdpFileSha256 = null;
                }
            }

            // Normalize authoritative endpoint fields
            conn.OriginalEndpoint = parsed.Endpoint.OriginalEndpoint;
            conn.Host = parsed.Endpoint.Host;
            conn.Port = parsed.Endpoint.Port;

            if (conn.FriendlyName is null)
            {
                conn.FriendlyName = parsed.Endpoint.Host;
            }
            else if (conn.FriendlyName.Length > MaxFriendlyNameLength)
            {
                conn.FriendlyName = conn.FriendlyName[..MaxFriendlyNameLength];
            }

            if (conn.Description is not null && conn.Description.Length > MaxDescriptionLength)
            {
                conn.Description = conn.Description[..MaxDescriptionLength];
            }

            // FU-005: Discovery identity consistency — reject any supplied DiscoveredKey that
            // contradicts the authoritative parsed endpoint, and always derive DiscoveredKey from it.
            if (!string.IsNullOrWhiteSpace(conn.DiscoveredKey))
            {
                var trimmedKey = conn.DiscoveredKey.Trim();
                if (!string.Equals(trimmedKey, parsed.Endpoint.NormalizedKey, StringComparison.Ordinal))
                {
                    return ConfigValidationResult.Failure(
                        $"Connection '{conn.Id}' has a discovery key ('{conn.DiscoveredKey}') that conflicts with its parsed endpoint ('{parsed.Endpoint.NormalizedKey}').");
                }
            }

            conn.DiscoveredKey = conn.Source == ConnectionSource.Discovered
                ? parsed.Endpoint.NormalizedKey
                : null;

            if (!string.IsNullOrWhiteSpace(conn.GroupId) && !validGroupIds.Contains(conn.GroupId))
            {
                conn.GroupId = null;
                warnings.Add($"Cleared dangling group reference on connection '{conn.DisplayTitle}'.");
            }

            if (string.IsNullOrWhiteSpace(conn.IconKey))
            {
                conn.IconKey = BuiltInIcons.DefaultIconKey;
            }
            else if (conn.IconKey.StartsWith(BuiltInIcons.CustomPrefix, StringComparison.Ordinal))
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
        config.Connections = validConnections;

        // 4. Validate hidden discovered keys (reject null elements)
        var validHiddenKeys = new List<string>();
        var seenHidden = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in config.HiddenDiscoveredKeys)
        {
            if (key is null)
            {
                return ConfigValidationResult.Failure("Configuration contains a null hidden connection key.");
            }

            var trimmedKey = key.Trim();
            if (trimmedKey.Length > 0 && trimmedKey.Length <= EndpointParser.MaxEndpointLength + 10
                && !trimmedKey.Any(char.IsControl)
                && seenHidden.Add(trimmedKey))
            {
                validHiddenKeys.Add(trimmedKey);
            }
        }
        config.HiddenDiscoveredKeys = validHiddenKeys;

        // 5. Validate deleted discovery exclusions (reject null elements)
        var validExclusions = new List<DeletedDiscoveredExclusion>();
        var seenExclusions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var exclusion in config.DeletedDiscoveredExclusions)
        {
            if (exclusion is null)
            {
                return ConfigValidationResult.Failure("Configuration contains a null deleted connection exclusion.");
            }

            if (string.IsNullOrWhiteSpace(exclusion.OriginalEndpoint))
            {
                return ConfigValidationResult.Failure("Configuration contains a deleted connection exclusion with an empty endpoint.");
            }

            var parsed = EndpointParser.TryParse(exclusion.OriginalEndpoint);
            if (!parsed.IsValid || parsed.Endpoint is null)
            {
                if (isPortableImport)
                {
                    warnings.Add("Skipped an invalid deleted connection exclusion during import.");
                    continue;
                }

                return ConfigValidationResult.Failure(
                    $"Configuration contains an invalid deleted connection exclusion endpoint: {parsed.ErrorMessage}");
            }

            // FU-005: Reject deletion exclusions whose supplied NormalizedKey contradicts OriginalEndpoint
            if (!string.IsNullOrWhiteSpace(exclusion.NormalizedKey)
                && !string.Equals(exclusion.NormalizedKey.Trim(), parsed.Endpoint.NormalizedKey, StringComparison.Ordinal))
            {
                return ConfigValidationResult.Failure(
                    $"Configuration contains a deleted connection exclusion whose normalized key ('{exclusion.NormalizedKey}') conflicts with its endpoint ('{parsed.Endpoint.NormalizedKey}').");
            }

            exclusion.NormalizedKey = parsed.Endpoint.NormalizedKey;
            exclusion.OriginalEndpoint = parsed.Endpoint.EffectiveEndpoint;
            if (exclusion.FriendlyName is not null && exclusion.FriendlyName.Length > MaxFriendlyNameLength)
            {
                exclusion.FriendlyName = exclusion.FriendlyName[..MaxFriendlyNameLength];
            }

            if (seenExclusions.Add(exclusion.NormalizedKey))
            {
                validExclusions.Add(exclusion);
            }
        }
        config.DeletedDiscoveredExclusions = validExclusions;

        if (isPortableImport)
        {
            // Always keep LaunchAtSignIn disabled when importing onto another computer
            config.Preferences.LaunchAtSignIn = false;
        }

        return new ConfigValidationResult(true, null, warnings);
    }

    internal static bool IsValidIdentifier(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > MaxIdLength)
        {
            return false;
        }

        foreach (var ch in id)
        {
            if (char.IsControl(ch))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsValidSha256Hex(string value)
    {
        if (value.Length != 64)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HostsMatch(string candidateHost, ParsedEndpoint parsed)
    {
        // Strip optional brackets around IPv6 literal if stored with brackets
        var stripped = candidateHost.StartsWith('[') && candidateHost.EndsWith(']') && candidateHost.Length > 2
            ? candidateHost[1..^1]
            : candidateHost;

        if (string.Equals(stripped, parsed.Host, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (parsed.Kind == EndpointKind.IPv6
            && IPAddress.TryParse(stripped, out var candIp) && candIp.AddressFamily == AddressFamily.InterNetworkV6
            && IPAddress.TryParse(parsed.Host, out var parsedIp) && parsedIp.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return candIp.Equals(parsedIp);
        }

        return false;
    }

    private static string GenerateUniqueId(HashSet<string> existing)
    {
        string candidate;
        do
        {
            candidate = Guid.NewGuid().ToString("N");
        }
        while (!existing.Add(candidate));

        return candidate;
    }

    private static string SanitizeText(string? value, int maxLen, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var trimmed = value.Trim();
        return trimmed.Length > maxLen ? trimmed[..maxLen] : trimmed;
    }
}
