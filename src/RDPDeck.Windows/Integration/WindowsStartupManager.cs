using System.Security;
using Microsoft.Win32;

namespace RDPDeck.Windows.Integration;

/// <summary>
/// Optional per-user Windows sign-in startup registration using HKCU\...\Run.
/// Disabled by default; never requires administrator privileges.
/// </summary>
public sealed class WindowsStartupManager
{
    public const string DefaultRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string DefaultValueName = "RDPDeck";

    private readonly string _runKeyPath;
    private readonly string _valueName;

    public WindowsStartupManager(string? runKeyPath = null, string? valueName = null)
    {
        _runKeyPath = string.IsNullOrWhiteSpace(runKeyPath) ? DefaultRunKeyPath : runKeyPath.Trim('\\');
        _valueName = string.IsNullOrWhiteSpace(valueName) ? DefaultValueName : valueName;
    }

    public bool IsEnabled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_runKeyPath, writable: false);
            var value = key?.GetValue(_valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            return !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public (bool Success, string? ErrorMessage) SetEnabled(bool enabled, string? executablePath = null)
    {
        try
        {
            if (!enabled)
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_runKeyPath, writable: true);
                key?.DeleteValue(_valueName, throwOnMissingValue: false);
                return (true, null);
            }

            var resolvedExe = string.IsNullOrWhiteSpace(executablePath)
                ? Environment.ProcessPath
                : executablePath;

            if (string.IsNullOrWhiteSpace(resolvedExe)
                || !Path.IsPathRooted(resolvedExe)
                || !resolvedExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return (false, "Could not resolve a valid executable path for startup registration.");
            }

            var fullPath = Path.GetFullPath(resolvedExe);
            using var runKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(_runKeyPath, writable: true);
            if (runKey is null)
            {
                return (false, "Could not open the Windows user startup registry key.");
            }

            runKey.SetValue(_valueName, $"\"{fullPath}\"", RegistryValueKind.String);
            return (true, null);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return (false, $"Could not update Windows startup registration: {ex.Message}");
        }
    }
}
