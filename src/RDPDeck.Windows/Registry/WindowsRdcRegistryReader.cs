using System.Security;
using Microsoft.Win32;
using RDPDeck.Core.Discovery;

namespace RDPDeck.Windows.Registry;

/// <summary>
/// Strictly read-only reader for the current Windows user's Microsoft Remote Desktop Connection history.
/// Never creates, modifies, or deletes any Windows Registry keys or values.
/// </summary>
public sealed class WindowsRdcRegistryReader : IRdcRegistryReader
{
    public const string DefaultBaseRegistryPath = @"Software\Microsoft\Terminal Server Client";
    private const string DefaultSubKeyName = "Default";
    private const string ServersSubKeyName = "Servers";
    private const string UsernameHintValueName = "UsernameHint";

    private readonly string _baseRegistryPath;

    public WindowsRdcRegistryReader(string? baseRegistryPath = null)
    {
        _baseRegistryPath = string.IsNullOrWhiteSpace(baseRegistryPath)
            ? DefaultBaseRegistryPath
            : baseRegistryPath.Trim('\\');
    }

    public RawRdcHistorySnapshot ReadCurrentUserHistory()
    {
        var mruEntries = new List<RawMruEntry>();
        var serverEntries = new List<RawServerEntry>();

        try
        {
            ReadMruEntries(mruEntries);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // Gracefully tolerate missing permissions or unavailable registry hives.
        }

        try
        {
            ReadServerEntries(serverEntries);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // Gracefully tolerate missing permissions or unavailable registry hives.
        }

        return new RawRdcHistorySnapshot(mruEntries, serverEntries);
    }

    private void ReadMruEntries(List<RawMruEntry> output)
    {
        var defaultKeyPath = $@"{_baseRegistryPath}\{DefaultSubKeyName}";
        using var defaultKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(defaultKeyPath, writable: false);
        if (defaultKey is null)
        {
            return;
        }

        foreach (var valueName in defaultKey.GetValueNames())
        {
            if (!TryParseMruIndex(valueName, out var index))
            {
                continue;
            }

            var kind = defaultKey.GetValueKind(valueName);
            if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString))
            {
                continue;
            }

            var rawValue = defaultKey.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            if (!string.IsNullOrWhiteSpace(rawValue))
            {
                output.Add(new RawMruEntry(index, rawValue));
            }
        }
    }

    private void ReadServerEntries(List<RawServerEntry> output)
    {
        var serversKeyPath = $@"{_baseRegistryPath}\{ServersSubKeyName}";
        using var serversKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(serversKeyPath, writable: false);
        if (serversKey is null)
        {
            return;
        }

        foreach (var subKeyName in serversKey.GetSubKeyNames())
        {
            if (string.IsNullOrWhiteSpace(subKeyName))
            {
                continue;
            }

            string? usernameHint = null;
            try
            {
                using var serverSubKey = serversKey.OpenSubKey(subKeyName, writable: false);
                if (serverSubKey is not null)
                {
                    var names = serverSubKey.GetValueNames();
                    if (names.Any(n => string.Equals(n, UsernameHintValueName, StringComparison.OrdinalIgnoreCase)))
                    {
                        var kind = serverSubKey.GetValueKind(UsernameHintValueName);
                        if (kind is RegistryValueKind.String or RegistryValueKind.ExpandString)
                        {
                            usernameHint = serverSubKey.GetValue(
                                UsernameHintValueName,
                                null,
                                RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
            {
                // Keep discovered server name even if subkey metadata cannot be read.
            }

            output.Add(new RawServerEntry(subKeyName, usernameHint));
        }
    }

    internal static bool TryParseMruIndex(string? valueName, out int index)
    {
        index = -1;
        if (string.IsNullOrWhiteSpace(valueName)
            || !valueName.StartsWith("MRU", StringComparison.OrdinalIgnoreCase)
            || valueName.Length <= 3)
        {
            return false;
        }

        var suffix = valueName[3..];
        foreach (var ch in suffix)
        {
            if (ch < '0' || ch > '9')
            {
                return false;
            }
        }

        return int.TryParse(suffix, out index) && index >= 0;
    }
}
