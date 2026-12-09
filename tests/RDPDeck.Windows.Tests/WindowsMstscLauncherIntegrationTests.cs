using System.Diagnostics;
using System.IO;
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

    public void Dispose()
    {
        if (Directory.Exists(_tempLaunchDir))
        {
            Directory.Delete(_tempLaunchDir, recursive: true);
        }
    }
}
