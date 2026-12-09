using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using RDPDeck.Core.Launching;
using RDPDeck.Core.Models;
using RDPDeck.Core.Storage;

namespace RDPDeck.Windows.Launching;

public sealed record ProcessStartOutcome(bool Started, int? ProcessId, string? ErrorMessage);

public interface IProcessStarter
{
    ProcessStartOutcome Start(ProcessStartInfo startInfo);
}

public sealed class WindowsProcessStarter : IProcessStarter
{
    public ProcessStartOutcome Start(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return new ProcessStartOutcome(false, null, "Windows did not return a process handle for mstsc.exe.");
            }

            int? pid = null;
            try { pid = process.Id; } catch { /* ignore if already exited */ }

            return new ProcessStartOutcome(true, pid, null);
        }
        catch (Win32Exception ex)
        {
            return new ProcessStartOutcome(false, null, $"Windows could not launch mstsc.exe (error code 0x{ex.NativeErrorCode:X8}).");
        }
        catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new ProcessStartOutcome(false, null, $"Failed to start mstsc.exe: {ex.Message}");
        }
    }
}

public static class WindowsMstscLocator
{
    public const string MstscFileName = "mstsc.exe";

    /// <summary>
    /// Locates the legitimate Windows system-provided mstsc.exe strictly inside System32.
    /// Never searches PATH or arbitrary user directories.
    /// </summary>
    public static string? LocateSystemMstsc(string? systemDirectoryOverride = null)
    {
        var systemDir = string.IsNullOrWhiteSpace(systemDirectoryOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.System)
            : systemDirectoryOverride;

        if (string.IsNullOrWhiteSpace(systemDir) || !Path.IsPathRooted(systemDir))
        {
            return null;
        }

        var fullSystemDir = Path.GetFullPath(systemDir);
        var candidate = Path.GetFullPath(Path.Combine(fullSystemDir, MstscFileName));

        // Verify candidate stays strictly within System32
        var normalizedDir = fullSystemDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(normalizedDir, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!string.Equals(Path.GetFileName(candidate), MstscFileName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return File.Exists(candidate) ? candidate : null;
    }
}

public sealed class WindowsMstscLauncher : IRdpLauncher
{
    private readonly IProcessStarter _processStarter;
    private readonly string _launchWorkingDir;
    private readonly Func<string?> _mstscPathResolver;

    public WindowsMstscLauncher(
        IProcessStarter? processStarter = null,
        string? launchFilesDirectory = null,
        Func<string?>? mstscPathResolver = null)
    {
        _processStarter = processStarter ?? new WindowsProcessStarter();
        _launchWorkingDir = string.IsNullOrWhiteSpace(launchFilesDirectory)
            ? Path.Combine(ConfigStore.GetDefaultConfigDirectory(), "launch")
            : launchFilesDirectory;
        _mstscPathResolver = mstscPathResolver ?? (() => WindowsMstscLocator.LocateSystemMstsc());
    }

    public LaunchResult Launch(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var planResult = MstscLaunchPlanBuilder.Build(profile);
        if (!planResult.IsValid || planResult.Plan is null)
        {
            return new LaunchResult(
                Launched: false,
                Message: "Could not launch Remote Desktop Connection.",
                ErrorDetail: planResult.ErrorMessage);
        }

        var mstscPath = _mstscPathResolver();
        if (string.IsNullOrWhiteSpace(mstscPath))
        {
            return new LaunchResult(
                Launched: false,
                Message: "Windows Remote Desktop Connection (mstsc.exe) was not found in System32.",
                ErrorDetail: "Verify that the built-in Windows Remote Desktop Connection client is installed.");
        }

        var plan = planResult.Plan;

        if (!string.IsNullOrWhiteSpace(plan.AssociatedRdpFilePath) && !File.Exists(plan.AssociatedRdpFilePath))
        {
            return new LaunchResult(
                Launched: false,
                Message: "The associated .rdp configuration file could not be found.",
                ErrorDetail: "Update or clear the associated .rdp file path in the connection settings.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = mstscPath,
            UseShellExecute = false,
            CreateNoWindow = false,
            WorkingDirectory = Path.GetDirectoryName(mstscPath) ?? Environment.SystemDirectory
        };

        string? generatedPath = null;
        if (plan.RequiresGeneratedRdpFile)
        {
            try
            {
                generatedPath = WriteLaunchRdpFile(plan.GeneratedRdpContent!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new LaunchResult(
                    Launched: false,
                    Message: "Could not prepare temporary .rdp launch configuration.",
                    ErrorDetail: ex.Message);
            }

            startInfo.ArgumentList.Add(generatedPath);
            foreach (var arg in plan.Arguments)
            {
                startInfo.ArgumentList.Add(arg);
            }
        }
        else
        {
            foreach (var arg in plan.Arguments)
            {
                startInfo.ArgumentList.Add(arg);
            }
        }

        var outcome = _processStarter.Start(startInfo);
        if (!outcome.Started)
        {
            // H-002: Clean up temporary launch file immediately if mstsc.exe failed to start
            if (!string.IsNullOrEmpty(generatedPath))
            {
                try { File.Delete(generatedPath); } catch { /* best-effort cleanup */ }
            }

            return new LaunchResult(
                Launched: false,
                Message: "Failed to launch Windows Remote Desktop Connection.",
                ErrorDetail: outcome.ErrorMessage);
        }

        // Explicitly describe this as launching mstsc.exe — never claim remote connection success.
        var launchSummary = plan.IsDirectAssociatedRdpFile
            ? $"Launched Remote Desktop Connection using associated file '{plan.TargetDisplay}' for {profile.DisplayTitle}."
            : $"Launched Remote Desktop Connection for {profile.DisplayTitle}.";

        return new LaunchResult(
            Launched: true,
            Message: launchSummary,
            ErrorDetail: null,
            ProcessId: outcome.ProcessId);
    }

    public void CleanupStaleLaunchFiles(TimeSpan? maxAge = null)
    {
        if (!Directory.Exists(_launchWorkingDir))
        {
            return;
        }

        try
        {
            var cutoff = DateTime.UtcNow - (maxAge ?? TimeSpan.FromHours(1));
            foreach (var file in Directory.EnumerateFiles(_launchWorkingDir, "rdpdeck-*.rdp"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // Ignore in-use or locked files.
                }
            }
        }
        catch
        {
            // Cleanup is strictly best-effort.
        }
    }

    private string WriteLaunchRdpFile(string content)
    {
        Directory.CreateDirectory(_launchWorkingDir);
        CleanupStaleLaunchFiles(TimeSpan.FromHours(24));

        // H-002: Exclusive FileMode.CreateNew with full random filename (no profile ID or endpoint text)
        var fileName = $"rdpdeck-{Guid.NewGuid():N}.rdp";
        var fullPath = Path.Combine(_launchWorkingDir, fileName);

        // mstsc.exe natively prefers UTF-16LE with BOM
        using var fs = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        using var writer = new StreamWriter(fs, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
        writer.Write(content);
        writer.Flush();
        return fullPath;
    }
}
