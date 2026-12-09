using Microsoft.Win32;
using RDPDeck.Core.History;

namespace RDPDeck.Windows.Registry;

/// <summary>
/// Narrowly scoped Windows Registry adapter restricted exclusively to individual MRU* values
/// under HKEY_CURRENT_USER\Software\Microsoft\Terminal Server Client\Default (or an isolated
/// synthetic test path).
///
/// Security invariants:
/// - Never opens, modifies, or deletes the Servers branch.
/// - Never deletes registry keys — only individual validated MRU&lt;n&gt; values.
/// - Never renumbers remaining MRU values.
/// - Uses native .NET Registry APIs only (never invokes reg.exe, cmd.exe, or PowerShell).
/// </summary>
public sealed class WindowsRdcMruRegistryStore : IRdcMruRegistryStore
{
    private const string DefaultSubKeyName = "Default";

    private readonly string _defaultKeyPath;

    public string DefaultKeyDisplayPath => $@"HKEY_CURRENT_USER\{_defaultKeyPath}";

    public WindowsRdcMruRegistryStore(string? baseRegistryPath = null)
    {
        var basePath = string.IsNullOrWhiteSpace(baseRegistryPath)
            ? WindowsRdcRegistryReader.DefaultBaseRegistryPath
            : baseRegistryPath.Trim('\\');

        _defaultKeyPath = $@"{basePath}\{DefaultSubKeyName}";
    }

    public IReadOnlyList<RdcMruRegistryValue> ReadMruValues()
    {
        using var defaultKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_defaultKeyPath, writable: false);
        if (defaultKey is null)
        {
            return [];
        }

        var results = new List<RdcMruRegistryValue>();
        foreach (var valueName in defaultKey.GetValueNames())
        {
            if (!RdcMruMatcher.TryParseMruValueName(valueName, out var index))
            {
                continue;
            }

            if (TryReadMruEntry(defaultKey, valueName, index, out var entry) && entry is not null)
            {
                results.Add(entry);
            }
        }

        return results;
    }

    public RdcMruRegistryValue? ReadSingleMruValue(string valueName)
    {
        EnsureValidMruValueName(valueName, out var index);

        using var defaultKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_defaultKeyPath, writable: false);
        if (defaultKey is null)
        {
            return null;
        }

        var exactName = defaultKey.GetValueNames()
            .FirstOrDefault(n => string.Equals(n, valueName, StringComparison.OrdinalIgnoreCase));
        if (exactName is null)
        {
            return null;
        }

        return TryReadMruEntry(defaultKey, exactName, index, out var entry) ? entry : null;
    }

    public void DeleteMruValue(string valueName)
    {
        EnsureValidMruValueName(valueName, out _);

        using var defaultKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_defaultKeyPath, writable: true);
        if (defaultKey is null)
        {
            return;
        }

        var exactName = defaultKey.GetValueNames()
            .FirstOrDefault(n => string.Equals(n, valueName, StringComparison.OrdinalIgnoreCase));
        if (exactName is null)
        {
            return;
        }

        // Delete ONLY this single validated MRU value; never delete keys or renumber entries.
        defaultKey.DeleteValue(exactName, throwOnMissingValue: false);
    }

    public void WriteMruValue(string valueName, RdcMruValueKind valueKind, string value)
    {
        EnsureValidMruValueName(valueName, out _);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("MRU endpoint value cannot be empty.", nameof(value));
        }

        // Only creates the Default subkey if it was previously absent during restoration.
        using var defaultKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(_defaultKeyPath, writable: true)
            ?? throw new IOException($"Could not open registry key '{DefaultKeyDisplayPath}' for restoration.");

        var kind = valueKind == RdcMruValueKind.ExpandString
            ? RegistryValueKind.ExpandString
            : RegistryValueKind.String;

        defaultKey.SetValue(valueName, value, kind);
    }

    private static bool TryReadMruEntry(
        RegistryKey key,
        string valueName,
        int index,
        out RdcMruRegistryValue? entry)
    {
        entry = null;
        var kind = key.GetValueKind(valueName);
        if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString))
        {
            return false;
        }

        var rawValue = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return false;
        }

        var mappedKind = kind == RegistryValueKind.ExpandString
            ? RdcMruValueKind.ExpandString
            : RdcMruValueKind.String;

        entry = new RdcMruRegistryValue(valueName, mappedKind, rawValue, index);
        return true;
    }

    private static void EnsureValidMruValueName(string valueName, out int index)
    {
        if (!RdcMruMatcher.TryParseMruValueName(valueName, out index))
        {
            throw new InvalidOperationException(
                $"Registry modification denied: '{valueName}' is not a valid MRU value name.");
        }
    }
}
