using System.Security;
using System.Security.Cryptography;
using System.Text;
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
/// - Distinguishes absent values from existing supported, unsupported-kind, blank, and unreadable values (RDP-004).
/// - Provides cross-process named Mutex serialization scoped to the target key (RDP-003).
/// - Uses native .NET / Win32 Registry APIs only (never invokes reg.exe, cmd.exe, or PowerShell).
/// </summary>
public sealed class WindowsRdcMruRegistryStore : IRdcMruRegistryStore
{
    private const string DefaultSubKeyName = "Default";

    private readonly string _defaultKeyPath;
    private readonly string _mutexName;

    public string DefaultKeyDisplayPath => $@"HKEY_CURRENT_USER\{_defaultKeyPath}";
    public string DefaultSubKeyPath => _defaultKeyPath;

    public WindowsRdcMruRegistryStore(string? baseRegistryPath = null)
    {
        var basePath = string.IsNullOrWhiteSpace(baseRegistryPath)
            ? WindowsRdcRegistryReader.DefaultBaseRegistryPath
            : baseRegistryPath.Trim('\\');

        _defaultKeyPath = $@"{basePath}\{DefaultSubKeyName}";

        // Per-session named mutex scoped strictly to this registry key path (never requires admin)
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_defaultKeyPath.ToUpperInvariant())))[..16];
        _mutexName = $@"Local\RDPDeck.RdcHistoryMutation.{hash}";
    }

    public IDisposable AcquireCrossProcessLock(TimeSpan? timeout = null)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(5);
        var mutex = new Mutex(initiallyOwned: false, name: _mutexName);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(wait);
            }
            catch (AbandonedMutexException)
            {
                // Previous instance exited abruptly while holding the mutex; we now own it safely.
                acquired = true;
            }

            if (!acquired)
            {
                mutex.Dispose();
                throw new TimeoutException("Timed out waiting for another RDPDeck instance to finish modifying Windows RDC history.");
            }

            return new MutexLease(mutex);
        }
        catch
        {
            if (!acquired)
            {
                mutex.Dispose();
            }
            throw;
        }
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

            var probe = ProbeKeyValue(defaultKey, valueName, index);
            if (probe.State == RdcMruSlotState.SupportedValue && probe.Value is not null)
            {
                results.Add(probe.Value);
            }
        }

        return results;
    }

    public RdcMruRegistryValue? ReadSingleMruValue(string valueName)
    {
        var probe = ProbeMruSlot(valueName);
        return probe.State == RdcMruSlotState.SupportedValue ? probe.Value : null;
    }

    public RdcMruSlotProbeResult ProbeMruSlot(string valueName)
    {
        EnsureValidMruValueName(valueName, out var index);

        using var defaultKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_defaultKeyPath, writable: false);
        if (defaultKey is null)
        {
            return new RdcMruSlotProbeResult(valueName, RdcMruSlotState.Absent);
        }

        var exactName = defaultKey.GetValueNames()
            .FirstOrDefault(n => string.Equals(n, valueName, StringComparison.OrdinalIgnoreCase));
        if (exactName is null)
        {
            return new RdcMruSlotProbeResult(valueName, RdcMruSlotState.Absent);
        }

        return ProbeKeyValue(defaultKey, exactName, index);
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
        if (!Enum.IsDefined(valueKind))
        {
            throw new ArgumentOutOfRangeException(nameof(valueKind), "Unsupported MRU registry value kind.");
        }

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

    public static RdcMruSlotProbeResult ProbeKeyValue(RegistryKey key, string exactName, int index)
    {
        RegistryValueKind kind;
        try
        {
            kind = key.GetValueKind(exactName);
        }
        catch (IOException)
        {
            // Value may have disappeared between GetValueNames() and GetValueKind()
            var stillPresent = key.GetValueNames()
                .Any(n => string.Equals(n, exactName, StringComparison.OrdinalIgnoreCase));
            return stillPresent
                ? new RdcMruSlotProbeResult(exactName, RdcMruSlotState.Unreadable, Detail: "Registry value could not be queried.")
                : new RdcMruSlotProbeResult(exactName, RdcMruSlotState.Absent);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            return new RdcMruSlotProbeResult(exactName, RdcMruSlotState.Unreadable, Detail: ex.Message);
        }

        if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString))
        {
            return new RdcMruSlotProbeResult(
                ValueName: exactName,
                State: RdcMruSlotState.UnsupportedValueKind,
                RawKindDescription: kind.ToString(),
                Detail: $"[Existing {kind} registry value]");
        }

        object? rawObj;
        try
        {
            rawObj = key.GetValue(exactName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            return new RdcMruSlotProbeResult(exactName, RdcMruSlotState.Unreadable, RawKindDescription: kind.ToString(), Detail: ex.Message);
        }

        if (rawObj is not string rawValue)
        {
            return new RdcMruSlotProbeResult(
                ValueName: exactName,
                State: RdcMruSlotState.BlankOrMalformedValue,
                RawKindDescription: kind.ToString(),
                Detail: "[Existing non-string registry value]");
        }

        if (rawValue.Length == 0)
        {
            return new RdcMruSlotProbeResult(
                ValueName: exactName,
                State: RdcMruSlotState.BlankOrMalformedValue,
                RawKindDescription: kind.ToString(),
                Detail: "[Existing empty string value]");
        }

        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return new RdcMruSlotProbeResult(
                ValueName: exactName,
                State: RdcMruSlotState.BlankOrMalformedValue,
                RawKindDescription: kind.ToString(),
                Detail: "[Existing whitespace-only string value]");
        }

        var mappedKind = kind == RegistryValueKind.ExpandString
            ? RdcMruValueKind.ExpandString
            : RdcMruValueKind.String;

        var entry = new RdcMruRegistryValue(exactName, mappedKind, rawValue, index);
        return new RdcMruSlotProbeResult(exactName, RdcMruSlotState.SupportedValue, entry, kind.ToString());
    }

    private static void EnsureValidMruValueName(string valueName, out int index)
    {
        if (!RdcMruMatcher.TryParseMruValueName(valueName, out index))
        {
            throw new InvalidOperationException(
                $"Registry modification denied: '{valueName}' is not a valid MRU value name.");
        }
    }

    private sealed class MutexLease(Mutex mutex) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try { mutex.ReleaseMutex(); } catch { /* ignore */ }
            mutex.Dispose();
        }
    }
}
