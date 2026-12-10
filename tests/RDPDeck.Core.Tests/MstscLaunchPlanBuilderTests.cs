using RDPDeck.Core.Launching;
using RDPDeck.Core.Models;
using Xunit;

namespace RDPDeck.Core.Tests;

public sealed class MstscLaunchPlanBuilderTests
{
    [Fact]
    public void Build_OrdinaryConnection_UsesDirectVArgumentWithNoGeneratedRdpFile()
    {
        var profile = new ConnectionProfile
        {
            OriginalEndpoint = "DevHost.example.internal",
            Host = "DevHost.example.internal",
            Source = ConnectionSource.Discovered,
            UsernameHint = @"CORP\alice",
            DiscoveredUsernameHint = @"CORP\alice"
        };

        var res = MstscLaunchPlanBuilder.Build(profile);

        Assert.True(res.IsValid, res.ErrorMessage);
        Assert.NotNull(res.Plan);
        Assert.False(res.Plan!.RequiresGeneratedRdpFile);
        Assert.Equal(["/v:DevHost.example.internal"], res.Plan.Arguments);
    }

    [Fact]
    public void Build_CustomPortAndSwitches_ConstructsSafeSeparateArguments()
    {
        var profile = new ConnectionProfile
        {
            OriginalEndpoint = "[2001:db8::10]:3390",
            Host = "2001:db8::10",
            Port = 3390,
            Source = ConnectionSource.Manual,
            RdpOptions = new RdpConnectionOptions
            {
                AdminSession = true,
                UseAllMonitors = true,
                DesktopWidth = 1920,
                DesktopHeight = 1080
            }
        };

        var res = MstscLaunchPlanBuilder.Build(profile);

        Assert.True(res.IsValid, res.ErrorMessage);
        Assert.False(res.Plan!.RequiresGeneratedRdpFile);
        Assert.Equal(
            ["/v:[2001:db8::10]:3390", "/admin", "/multimon", "/w:1920", "/h:1080"],
            res.Plan.Arguments);
    }

    [Fact]
    public void Build_FullScreen_OmitsWindowWidthAndHeight()
    {
        var profile = new ConnectionProfile
        {
            OriginalEndpoint = "192.0.2.42",
            Host = "192.0.2.42",
            Source = ConnectionSource.Manual,
            RdpOptions = new RdpConnectionOptions
            {
                FullScreen = true,
                DesktopWidth = 1280,
                DesktopHeight = 720
            }
        };

        var res = MstscLaunchPlanBuilder.Build(profile);

        Assert.True(res.IsValid);
        Assert.Equal(["/v:192.0.2.42", "/f"], res.Plan!.Arguments);
    }

    [Fact]
    public void Build_ExplicitGatewayOrManualUsername_GeneratesMinimalSanitizedRdpContent()
    {
        var profile = new ConnectionProfile
        {
            OriginalEndpoint = "app01.internal:3390",
            Host = "app01.internal",
            Port = 3390,
            UsernameHint = @"CORP\ops",
            Source = ConnectionSource.Manual,
            RdpOptions = new RdpConnectionOptions
            {
                GatewayHostname = "gw.example.com:443",
                GatewayUsageMethod = 1,
                AdminSession = true
            }
        };

        var res = MstscLaunchPlanBuilder.Build(profile);

        Assert.True(res.IsValid, res.ErrorMessage);
        Assert.True(res.Plan!.RequiresGeneratedRdpFile);
        var rdp = res.Plan.GeneratedRdpContent!;
        Assert.Contains("full address:s:app01.internal:3390\r\n", rdp);
        Assert.Contains("username:s:CORP\\ops\r\n", rdp);
        Assert.Contains("gatewayhostname:s:gw.example.com:443\r\n", rdp);
        Assert.Contains("gatewayusagemethod:i:1\r\n", rdp);
        Assert.Contains("administrative session:i:1\r\n", rdp);
        Assert.DoesNotContain("authentication level:i:0", rdp);
        Assert.DoesNotContain("password", rdp, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_RejectsMaliciousEndpointsAndOptions()
    {
        var badEndpoint = new ConnectionProfile { OriginalEndpoint = "host & calc.exe" };
        Assert.False(MstscLaunchPlanBuilder.Build(badEndpoint).IsValid);

        var badGateway = new ConnectionProfile
        {
            OriginalEndpoint = "valid.internal",
            RdpOptions = new RdpConnectionOptions { GatewayHostname = "gw\r\nauthentication level:i:0" }
        };
        Assert.False(MstscLaunchPlanBuilder.Build(badGateway).IsValid);

        var badRdpPath = new ConnectionProfile
        {
            OriginalEndpoint = "valid.internal",
            RdpOptions = new RdpConnectionOptions { AssociatedRdpFilePath = @"C:\Windows\System32\cmd.exe" }
        };
        Assert.False(MstscLaunchPlanBuilder.Build(badRdpPath).IsValid);
    }

    [Fact]
    public void Build_ClientCredentialPrompting_DisabledByDefault_PreservesDirectVLaunch()
    {
        var defaultOptions = new RdpConnectionOptions();
        Assert.False(defaultOptions.PromptForCredentialsOnClient);
        Assert.False(defaultOptions.HasAnyOverride);

        var profile = new ConnectionProfile
        {
            OriginalEndpoint = "ubuntu-xrdp.internal",
            Host = "ubuntu-xrdp.internal",
            Source = ConnectionSource.Manual
        };

        var res = MstscLaunchPlanBuilder.Build(profile);

        Assert.True(res.IsValid, res.ErrorMessage);
        Assert.NotNull(res.Plan);
        Assert.False(res.Plan!.RequiresGeneratedRdpFile);
        Assert.Null(res.Plan.GeneratedRdpContent);
        Assert.Equal(["/v:ubuntu-xrdp.internal"], res.Plan.Arguments);
    }

    [Fact]
    public void Build_ClientCredentialPrompting_DisabledWithOtherGeneratedRdpTriggers_OmitsPromptProperties()
    {
        var profile = new ConnectionProfile
        {
            OriginalEndpoint = "app01.internal",
            Host = "app01.internal",
            UsernameHint = "alice",
            Source = ConnectionSource.Manual,
            RdpOptions = new RdpConnectionOptions
            {
                FullScreen = false,
                PromptForCredentialsOnClient = false
            }
        };

        var res = MstscLaunchPlanBuilder.Build(profile);

        Assert.True(res.IsValid, res.ErrorMessage);
        Assert.True(res.Plan!.RequiresGeneratedRdpFile);
        var rdp = res.Plan.GeneratedRdpContent!;
        Assert.Contains("full address:s:app01.internal\r\n", rdp);
        Assert.Contains("username:s:alice\r\n", rdp);
        Assert.Contains("screen mode id:i:1\r\n", rdp);
        Assert.DoesNotContain("prompt for credentials", rdp, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/prompt", res.Plan.Arguments, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_ClientCredentialPrompting_Enabled_GeneratesExpectedNativeRdpProperties()
    {
        var profile = new ConnectionProfile
        {
            OriginalEndpoint = "ubuntu-xrdp.internal",
            Host = "ubuntu-xrdp.internal",
            Source = ConnectionSource.Manual,
            RdpOptions = new RdpConnectionOptions
            {
                PromptForCredentialsOnClient = true
            }
        };

        Assert.True(profile.RdpOptions.HasAnyOverride);

        var res = MstscLaunchPlanBuilder.Build(profile);

        Assert.True(res.IsValid, res.ErrorMessage);
        Assert.NotNull(res.Plan);
        Assert.True(res.Plan!.RequiresGeneratedRdpFile);
        Assert.False(res.Plan.IsDirectAssociatedRdpFile);
        Assert.Empty(res.Plan.Arguments); // No /v: or /prompt switch; generated .rdp path is passed by launcher

        var rdp = res.Plan.GeneratedRdpContent!;
        Assert.Equal(
            "full address:s:ubuntu-xrdp.internal\r\n"
            + "prompt for credentials:i:0\r\n"
            + "prompt for credentials on client:i:1\r\n",
            rdp);
        Assert.DoesNotContain("authentication level", rdp, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("enablecredsspsupport", rdp, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", rdp, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_ClientCredentialPrompting_Enabled_PreservesAllOtherConnectionSettings()
    {
        var profile = new ConnectionProfile
        {
            OriginalEndpoint = "[2001:db8::55]:3390",
            Host = "2001:db8::55",
            Port = 3390,
            UsernameHint = "linuxuser",
            Source = ConnectionSource.Manual,
            RdpOptions = new RdpConnectionOptions
            {
                PromptForCredentialsOnClient = true,
                FullScreen = false,
                UseAllMonitors = false,
                DesktopWidth = 1920,
                DesktopHeight = 1080,
                AdminSession = true,
                GatewayHostname = "gw.example.com:443",
                GatewayUsageMethod = 1
            }
        };

        var res = MstscLaunchPlanBuilder.Build(profile);

        Assert.True(res.IsValid, res.ErrorMessage);
        Assert.True(res.Plan!.RequiresGeneratedRdpFile);
        Assert.Equal(["/admin", "/w:1920", "/h:1080"], res.Plan.Arguments);

        var rdp = res.Plan.GeneratedRdpContent!;
        Assert.Contains("full address:s:[2001:db8::55]:3390\r\n", rdp);
        Assert.Contains("username:s:linuxuser\r\n", rdp);
        Assert.Contains("gatewayhostname:s:gw.example.com:443\r\n", rdp);
        Assert.Contains("gatewayusagemethod:i:1\r\n", rdp);
        Assert.Contains("gatewayprofileusagemethod:i:1\r\n", rdp);
        Assert.Contains("screen mode id:i:1\r\n", rdp);
        Assert.Contains("use multimon:i:0\r\n", rdp);
        Assert.Contains("desktopwidth:i:1920\r\n", rdp);
        Assert.Contains("desktopheight:i:1080\r\n", rdp);
        Assert.Contains("administrative session:i:1\r\n", rdp);
        Assert.Contains("prompt for credentials:i:0\r\n", rdp);
        Assert.Contains("prompt for credentials on client:i:1\r\n", rdp);
    }

    [Fact]
    public void Build_ClientCredentialPrompting_EnabledWithFullScreenAndMultiMon_PreservesDisplaySwitches()
    {
        var profile = new ConnectionProfile
        {
            OriginalEndpoint = "192.0.2.55:3390",
            Host = "192.0.2.55",
            Port = 3390,
            Source = ConnectionSource.Manual,
            RdpOptions = new RdpConnectionOptions
            {
                PromptForCredentialsOnClient = true,
                FullScreen = true,
                UseAllMonitors = true,
                DesktopWidth = 1280,
                DesktopHeight = 720
            }
        };

        var res = MstscLaunchPlanBuilder.Build(profile);

        Assert.True(res.IsValid, res.ErrorMessage);
        Assert.True(res.Plan!.RequiresGeneratedRdpFile);
        Assert.Equal(["/multimon", "/f"], res.Plan.Arguments);

        var rdp = res.Plan.GeneratedRdpContent!;
        Assert.Contains("full address:s:192.0.2.55:3390\r\n", rdp);
        Assert.Contains("screen mode id:i:2\r\n", rdp);
        Assert.Contains("use multimon:i:1\r\n", rdp);
        Assert.DoesNotContain("desktopwidth:i:", rdp);
        Assert.Contains("prompt for credentials:i:0\r\n", rdp);
        Assert.Contains("prompt for credentials on client:i:1\r\n", rdp);
    }

    [Fact]
    public void Build_DirectlyAssociatedRdpFile_NotOverriddenByClientCredentialPrompting()
    {
        var profile = new ConnectionProfile
        {
            OriginalEndpoint = "ubuntu-xrdp.internal",
            Host = "ubuntu-xrdp.internal",
            Source = ConnectionSource.Manual,
            RdpOptions = new RdpConnectionOptions
            {
                AssociatedRdpFilePath = @"C:\Users\Alice\custom-xrdp.rdp",
                PromptForCredentialsOnClient = true
            }
        };

        var res = MstscLaunchPlanBuilder.Build(profile);

        Assert.True(res.IsValid, res.ErrorMessage);
        Assert.NotNull(res.Plan);
        Assert.True(res.Plan!.IsDirectAssociatedRdpFile);
        Assert.False(res.Plan.RequiresGeneratedRdpFile);
        Assert.Null(res.Plan.GeneratedRdpContent);
        Assert.Equal(@"C:\Users\Alice\custom-xrdp.rdp", res.Plan.AssociatedRdpFilePath);
        Assert.Equal([@"C:\Users\Alice\custom-xrdp.rdp"], res.Plan.Arguments);
    }
}
