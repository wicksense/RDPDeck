using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using RDPDeck.Core.Models;
using RDPDeck.Windows.Launching;
using Xunit;

namespace RDPDeck.Windows.Tests;

public sealed class WindowsMstscLauncherIntegrationTests : IDisposable
{
    private readonly string _tempLaunchDir = Path.Combine(Path.GetTempPath(), $"rdpdeck-win-launch-{Guid.NewGuid():N}");

    private sealed class CapturingProcessStarter : IProcessStarter
    {
        public ProcessStartInfo? LastStartInfo { get; private set; }
        public ProcessStartOutcome NextOutcome { get; set; } = new(true, 4242, null);

        public ProcessStartOutcome Start(ProcessStartInfo startInfo)
        {
            LastStartInfo = startInfo;
            return NextOutcome;
        }
    }

    [Fact]
    public void LocateSystemMstsc_FindsLegitimateSystem32Executable()
    {
        var path = WindowsMstscLocator.LocateSystemMstsc();

        Assert.NotNull(path);
        var systemDir = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.System));
        Assert.StartsWith(systemDir, path!, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("mstsc.exe", path!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Launch_OrdinaryConnection_UsesSystem32MstscWithSafeArgumentListAndNoTempFile()
    {
        var starter = new CapturingProcessStarter();
        var launcher = new WindowsMstscLauncher(starter, _tempLaunchDir);

        var profile = new ConnectionProfile
        {
            FriendlyName = "Dev Box",
            OriginalEndpoint = "DevHost.example.internal",
            Host = "DevHost.example.internal",
            Source = ConnectionSource.Discovered,
            UsernameHint = @"CORP\alice",
            DiscoveredUsernameHint = @"CORP\alice"
        };

        var result = launcher.Launch(profile);

        Assert.True(result.Launched, result.ErrorDetail);
        Assert.NotNull(starter.LastStartInfo);
        Assert.False(starter.LastStartInfo!.UseShellExecute);
        Assert.EndsWith("mstsc.exe", starter.LastStartInfo.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["/v:DevHost.example.internal"], starter.LastStartInfo.ArgumentList);
        Assert.False(Directory.Exists(_tempLaunchDir)); // Zero .rdp files created for ordinary connections
        Assert.Contains("Launched", result.Message);
        Assert.DoesNotContain("Connected", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Launch_WithGatewayOverride_WritesSanitizedRdpFileAndPassesToMstsc()
    {
        var starter = new CapturingProcessStarter();
        var launcher = new WindowsMstscLauncher(starter, _tempLaunchDir);

        var profile = new ConnectionProfile
        {
            Id = "abc123",
            FriendlyName = "Gateway Target",
            OriginalEndpoint = "app.internal:3390",
            Host = "app.internal",
            Port = 3390,
            UsernameHint = @"CORP\ops",
            Source = ConnectionSource.Manual,
            RdpOptions = new RdpConnectionOptions
            {
                GatewayHostname = "rdg.example.com",
                AdminSession = true
            }
        };

        var result = launcher.Launch(profile);

        Assert.True(result.Launched, result.ErrorDetail);
        Assert.NotNull(starter.LastStartInfo);
        Assert.True(starter.LastStartInfo!.ArgumentList.Count >= 1);
        var generatedRdpPath = starter.LastStartInfo.ArgumentList[0];
        Assert.True(File.Exists(generatedRdpPath));
        Assert.EndsWith(".rdp", generatedRdpPath, StringComparison.OrdinalIgnoreCase);
        // H-002: Filename must be full random GUID and must not leak profile ID
        Assert.DoesNotContain("abc123", Path.GetFileName(generatedRdpPath), StringComparison.OrdinalIgnoreCase);

        var text = File.ReadAllText(generatedRdpPath);
        Assert.Contains("full address:s:app.internal:3390", text);
        Assert.Contains("gatewayhostname:s:rdg.example.com", text);
        Assert.Contains("username:s:CORP\\ops", text);
    }

    [Fact]
    public void H002_Launch_CleansUpGeneratedTempFileImmediatelyWhenProcessStartFails()
    {
        var starter = new CapturingProcessStarter
        {
            NextOutcome = new ProcessStartOutcome(false, null, "Simulated CreateProcess failure")
        };
        var launcher = new WindowsMstscLauncher(starter, _tempLaunchDir);

        var profile = new ConnectionProfile
        {
            Id = "fail-profile-id",
            FriendlyName = "Failing Gateway",
            OriginalEndpoint = "app.internal",
            Host = "app.internal",
            RdpOptions = new RdpConnectionOptions { GatewayHostname = "rdg.example.com" }
        };

        var result = launcher.Launch(profile);
        Assert.False(result.Launched);
        Assert.NotNull(starter.LastStartInfo);
        var generatedRdpPath = starter.LastStartInfo!.ArgumentList[0];
        Assert.False(File.Exists(generatedRdpPath), "Temporary .rdp file should be deleted immediately on launch failure.");
    }

    [Fact]
    public void Launch_ReportsLocalErrorsClearly_WhenMstscMissingOrProcessStartFails()
    {
        var starter = new CapturingProcessStarter
        {
            NextOutcome = new ProcessStartOutcome(false, null, "Simulated Win32 error")
        };
        var launcher = new WindowsMstscLauncher(starter, _tempLaunchDir);
        var profile = new ConnectionProfile { OriginalEndpoint = "203.0.113.10", Host = "203.0.113.10" };

        var failedStart = launcher.Launch(profile);
        Assert.False(failedStart.Launched);
        Assert.Contains("Simulated Win32 error", failedStart.ErrorDetail);

        var missingLauncher = new WindowsMstscLauncher(starter, _tempLaunchDir, () => null);
        var missingResult = missingLauncher.Launch(profile);
        Assert.False(missingResult.Launched);
        Assert.Contains("System32", missingResult.Message);
    }

    [Fact]
    public void Launch_WithClientCredentialPrompting_WritesSecureRandomUtf16RdpFileAndInvokesSystem32Mstsc()
    {
        var starter = new CapturingProcessStarter();
        var launcher = new WindowsMstscLauncher(starter, _tempLaunchDir);

        var profile = new ConnectionProfile
        {
            Id = "linux-xrdp-secret-id",
            FriendlyName = "Ubuntu xrdp VM",
            OriginalEndpoint = "ubuntu-xrdp.internal:3390",
            Host = "ubuntu-xrdp.internal",
            Port = 3390,
            Source = ConnectionSource.Manual,
            RdpOptions = new RdpConnectionOptions
            {
                PromptForCredentialsOnClient = true
            }
        };

        var result = launcher.Launch(profile);

        Assert.True(result.Launched, result.ErrorDetail);
        Assert.NotNull(starter.LastStartInfo);
        Assert.False(starter.LastStartInfo!.UseShellExecute);
        Assert.EndsWith("mstsc.exe", starter.LastStartInfo.FileName, StringComparison.OrdinalIgnoreCase);

        var generatedRdpPath = Assert.Single(starter.LastStartInfo.ArgumentList);
        Assert.True(File.Exists(generatedRdpPath));

        // H-002: Random GUID filename must not leak profile ID or endpoint
        var fileName = Path.GetFileName(generatedRdpPath);
        Assert.Matches(new Regex(@"^rdpdeck-[0-9a-f]{32}\.rdp$", RegexOptions.CultureInvariant), fileName);
        Assert.DoesNotContain("linux-xrdp-secret-id", fileName, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ubuntu-xrdp", fileName, StringComparison.OrdinalIgnoreCase);

        // Must be UTF-16LE with BOM as natively expected by mstsc.exe
        var rawBytes = File.ReadAllBytes(generatedRdpPath);
        Assert.True(rawBytes.Length >= 2 && rawBytes[0] == 0xFF && rawBytes[1] == 0xFE,
            "Generated .rdp file must start with a UTF-16LE BOM.");

        var text = File.ReadAllText(generatedRdpPath, Encoding.Unicode);
        Assert.Equal(
            "full address:s:ubuntu-xrdp.internal:3390\r\n"
            + "prompt for credentials:i:0\r\n"
            + "prompt for credentials on client:i:1\r\n",
            text);
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("authentication level", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("enablecredsspsupport", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Launch_WithClientCredentialPrompting_CleansUpOnStartFailureAndStaleCleanup()
    {
        var failingStarter = new CapturingProcessStarter
        {
            NextOutcome = new ProcessStartOutcome(false, null, "Simulated launch error")
        };
        var failingLauncher = new WindowsMstscLauncher(failingStarter, _tempLaunchDir);

        var profile = new ConnectionProfile
        {
            Id = "xrdp-cleanup-test",
            FriendlyName = "Ubuntu xrdp VM",
            OriginalEndpoint = "ubuntu-xrdp.internal",
            Host = "ubuntu-xrdp.internal",
            Source = ConnectionSource.Manual,
            RdpOptions = new RdpConnectionOptions { PromptForCredentialsOnClient = true }
        };

        var failedResult = failingLauncher.Launch(profile);
        Assert.False(failedResult.Launched);
        var failedTempPath = Assert.Single(failingStarter.LastStartInfo!.ArgumentList);
        Assert.False(File.Exists(failedTempPath), "Temporary .rdp file must be deleted immediately on launch failure.");

        // Successful launches create files that CleanupStaleLaunchFiles removes once stale while retaining recent files
        var okStarter = new CapturingProcessStarter();
        var okLauncher = new WindowsMstscLauncher(okStarter, _tempLaunchDir);

        Assert.True(okLauncher.Launch(profile).Launched);
        var stalePath = Assert.Single(okStarter.LastStartInfo!.ArgumentList);
        Assert.True(File.Exists(stalePath));
        File.SetLastWriteTimeUtc(stalePath, DateTime.UtcNow - TimeSpan.FromHours(2));

        Assert.True(okLauncher.Launch(profile).Launched);
        var freshPath = Assert.Single(okStarter.LastStartInfo!.ArgumentList);
        Assert.True(File.Exists(freshPath));
        Assert.NotEqual(stalePath, freshPath);

        okLauncher.CleanupStaleLaunchFiles(TimeSpan.FromHours(1));
        Assert.False(File.Exists(stalePath), "Stale temporary .rdp file should be removed by CleanupStaleLaunchFiles.");
        Assert.True(File.Exists(freshPath), "Recent temporary .rdp file should be retained for mstsc.exe startup.");
    }

    [Fact]
    public void Launch_DirectlyAssociatedRdpFile_PreservesOriginalFileUntouchedEvenIfPromptFlagSet()
    {
        Directory.CreateDirectory(_tempLaunchDir);
        var associatedFile = Path.Combine(_tempLaunchDir, "existing-user.rdp");
        var originalContent = "full address:s:custom-linux.internal\r\nprompt for credentials:i:1\r\n";
        File.WriteAllText(associatedFile, originalContent, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
        var originalBytes = File.ReadAllBytes(associatedFile);

        var separateLaunchTempDir = Path.Combine(_tempLaunchDir, "generated");
        var starter = new CapturingProcessStarter();
        var launcher = new WindowsMstscLauncher(starter, separateLaunchTempDir);

        var profile = new ConnectionProfile
        {
            FriendlyName = "Associated xrdp",
            OriginalEndpoint = "custom-linux.internal",
            Host = "custom-linux.internal",
            Source = ConnectionSource.Manual,
            RdpOptions = new RdpConnectionOptions
            {
                AssociatedRdpFilePath = associatedFile,
                PromptForCredentialsOnClient = true
            }
        };

        var result = launcher.Launch(profile);

        Assert.True(result.Launched, result.ErrorDetail);
        Assert.Equal([associatedFile], starter.LastStartInfo!.ArgumentList);
        Assert.False(Directory.Exists(separateLaunchTempDir), "No generated temporary .rdp file should be created for direct association.");
        Assert.Equal(originalBytes, File.ReadAllBytes(associatedFile));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempLaunchDir))
        {
            Directory.Delete(_tempLaunchDir, recursive: true);
        }
    }
}
