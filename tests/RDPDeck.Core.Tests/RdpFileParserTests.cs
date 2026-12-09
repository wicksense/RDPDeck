using System.Text;
using RDPDeck.Core.RdpFiles;
using Xunit;

namespace RDPDeck.Core.Tests;

public sealed class RdpFileParserTests
{
    private readonly RdpFileParser _parser = new();

    [Fact]
    public void ParseContent_ParsesSupportedSettings_AndHexPort()
    {
        const string content = """
            full address:s:prod-db.internal
            server port:i:0x0D3E
            username:s:CORP\dbadmin
            screen mode id:i:2
            use multimon:i:1
            desktopwidth:i:1920
            desktopheight:i:1080
            administrative session:i:1
            gatewayhostname:s:rdg.example.com
            gatewayusagemethod:i:2
            audiomode:i:0
            """;

        var result = _parser.ParseContent(content, "Prod DB");

        Assert.True(result.IsValid, result.ErrorMessage);
        var profile = result.Profile!;
        Assert.Equal("Prod DB", profile.FriendlyName);
        Assert.Equal("prod-db.internal", profile.Host);
        Assert.Equal(3390, profile.Port); // 0x0D3E = 3390
        Assert.Equal(@"CORP\dbadmin", profile.UsernameHint);
        Assert.True(profile.RdpOptions.FullScreen);
        Assert.True(profile.RdpOptions.UseAllMonitors);
        Assert.Equal(1920, profile.RdpOptions.DesktopWidth);
        Assert.Equal(1080, profile.RdpOptions.DesktopHeight);
        Assert.True(profile.RdpOptions.AdminSession);
        Assert.Equal("rdg.example.com", profile.RdpOptions.GatewayHostname);
        Assert.Equal(2, profile.RdpOptions.GatewayUsageMethod);
        Assert.Contains("audiomode:i:0", result.UnsupportedSettings);
        Assert.Empty(result.BlockedSecuritySettings);
        Assert.Empty(result.StrippedCredentialSettings);
    }

    [Fact]
    public void ParseContent_StripsCredentialsAndBlocksSecurityWeakeningSettings()
    {
        const string content = """
            full address:s:jump.internal
            password 51:b:01000000D08C9DDF0115D1118C7A00C04FC297EB
            signature:s:AQABAAEAAAD
            authentication level:i:0
            enablecredsspsupport:i:0
            alternate shell:s:C:\Windows\System32\cmd.exe
            drivestoredirect:s:*
            """;

        var result = _parser.ParseContent(content);

        Assert.True(result.IsValid, result.ErrorMessage);
        Assert.Contains("password 51", result.StrippedCredentialSettings);
        Assert.Contains("signature", result.StrippedCredentialSettings);
        Assert.Contains(result.BlockedSecuritySettings, s => s.Contains("authentication level:i:0"));
        Assert.Contains(result.BlockedSecuritySettings, s => s.Contains("enablecredsspsupport:i:0"));
        Assert.Contains(result.BlockedSecuritySettings, s => s.Contains("alternate shell"));
        Assert.Contains(result.BlockedSecuritySettings, s => s.Contains("drivestoredirect"));
    }

    [Fact]
    public void ParseFile_SupportsUtf16LeWithBom()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"rdpdeck-test-{Guid.NewGuid():N}.rdp");
        try
        {
            const string rdpText = "full address:s:198.51.100.10:3395\r\nusername:s:alice\r\n";
            File.WriteAllText(tempFile, rdpText, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));

            var result = _parser.ParseFile(tempFile);

            Assert.True(result.IsValid, result.ErrorMessage);
            Assert.Equal("198.51.100.10", result.Profile!.Host);
            Assert.Equal(3395, result.Profile.Port);
            Assert.Equal("alice", result.Profile.UsernameHint);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void ParseContent_RejectsMissingOrMaliciousFullAddress()
    {
        Assert.False(_parser.ParseContent("username:s:alice\r\n").IsValid);
        Assert.False(_parser.ParseContent("full address:s:host & calc.exe\r\n").IsValid);
        Assert.False(_parser.ParseContent("full address:s:valid.local\r\nserver port:i:99999\r\n").IsValid);
    }
}
