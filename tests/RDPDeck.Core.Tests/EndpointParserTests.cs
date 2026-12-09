using RDPDeck.Core.Validation;
using Xunit;

namespace RDPDeck.Core.Tests;

public sealed class EndpointParserTests
{
    [Theory]
    [InlineData("192.0.2.42", "192.0.2.42", null, EndpointKind.IPv4, "192.0.2.42:3389", "192.0.2.42")]
    [InlineData("192.0.2.42:3390", "192.0.2.42", 3390, EndpointKind.IPv4, "192.0.2.42:3390", "192.0.2.42:3390")]
    [InlineData("192.0.2.42:3389", "192.0.2.42", 3389, EndpointKind.IPv4, "192.0.2.42:3389", "192.0.2.42")]
    [InlineData("DevHost.example.internal", "DevHost.example.internal", null, EndpointKind.Hostname, "devhost.example.internal:3389", "DevHost.example.internal")]
    [InlineData("DevHost.example.internal:3391", "DevHost.example.internal", 3391, EndpointKind.Hostname, "devhost.example.internal:3391", "DevHost.example.internal:3391")]
    [InlineData("server_01", "server_01", null, EndpointKind.Hostname, "server_01:3389", "server_01")]
    [InlineData("2001:db8::10", "2001:db8::10", null, EndpointKind.IPv6, "[2001:db8::10]:3389", "2001:db8::10")]
    [InlineData("[2001:db8::10]", "2001:db8::10", null, EndpointKind.IPv6, "[2001:db8::10]:3389", "[2001:db8::10]")]
    [InlineData("[2001:db8::10]:3390", "2001:db8::10", 3390, EndpointKind.IPv6, "[2001:db8::10]:3390", "[2001:db8::10]:3390")]
    [InlineData("[::1]:3399", "::1", 3399, EndpointKind.IPv6, "[::1]:3399", "[::1]:3399")]
    public void TryParse_AcceptsValidEndpoints_AndPreservesOriginalText(
        string raw,
        string expectedHost,
        int? expectedPort,
        EndpointKind expectedKind,
        string expectedKey,
        string expectedMstscTarget)
    {
        var result = EndpointParser.TryParse(raw);

        Assert.True(result.IsValid, result.ErrorMessage);
        Assert.NotNull(result.Endpoint);
        Assert.Equal(raw, result.Endpoint!.OriginalEndpoint);
        Assert.Equal(expectedHost, result.Endpoint.Host);
        Assert.Equal(expectedPort, result.Endpoint.Port);
        Assert.Equal(expectedKind, result.Endpoint.Kind);
        Assert.Equal(expectedKey, result.Endpoint.NormalizedKey);
        Assert.Equal(expectedMstscTarget, result.Endpoint.MstscTarget);
    }

    [Fact]
    public void TryParse_CanonicalizesEquivalentIPv6WithoutDns()
    {
        var a = EndpointParser.TryParse("2001:0DB8:0000:0000::0010");
        var b = EndpointParser.TryParse("[2001:db8::10]:3389");
        var c = EndpointParser.TryParse("[2001:db8::10]:3390");

        Assert.True(a.IsValid);
        Assert.True(b.IsValid);
        Assert.True(c.IsValid);
        Assert.Equal(a.Endpoint!.NormalizedKey, b.Endpoint!.NormalizedKey);
        Assert.NotEqual(a.Endpoint.NormalizedKey, c.Endpoint!.NormalizedKey);
    }

    [Fact]
    public void TryParse_IPv6WithExplicitPortOverride_AppliesBrackets()
    {
        var result = EndpointParser.TryParse("2001:db8::10", explicitPortOverride: 3395);

        Assert.True(result.IsValid);
        Assert.Equal("[2001:db8::10]:3395", result.Endpoint!.MstscTarget);
        Assert.Equal("[2001:db8::10]:3395", result.Endpoint.OriginalEndpoint);
        Assert.Equal(3395, result.Endpoint.Port);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("host & calc.exe")]
    [InlineData("host;whoami")]
    [InlineData("host|dir")]
    [InlineData("host`whoami`")]
    [InlineData("host$(id)")]
    [InlineData("host\r\n/admin")]
    [InlineData("host\0evil")]
    [InlineData("/v:evil.internal")]
    [InlineData("-f")]
    [InlineData("host /f")]
    [InlineData("host\" /admin")]
    [InlineData("999.1.2.3")]
    [InlineData("010.0.0.1")]
    [InlineData("127.1")]
    [InlineData("192.0.2.1:0")]
    [InlineData("192.0.2.1:65536")]
    [InlineData("192.0.2.1:03389")]
    [InlineData("192.0.2.1:abc")]
    [InlineData(".leadingdot.internal")]
    [InlineData("trailingdot.internal.")]
    [InlineData("-leadinghyphen.internal")]
    [InlineData("bad..dots.internal")]
    [InlineData("[2001:db8::1")]
    [InlineData("[2001:db8::1]:")]
    [InlineData("[2001:db8::1%eth0]")]
    [InlineData("[not-ipv6]")]
    [InlineData("host[1]")]
    public void TryParse_RejectsMalformedAndMaliciousInputs(string input)
    {
        var result = EndpointParser.TryParse(input);
        Assert.False(result.IsValid);
        Assert.Null(result.Endpoint);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Theory]
    [InlineData(@"C:\Users\Alice\Desktop\work.rdp", true)]
    [InlineData(@"\\fileserver\share\work.rdp", true)]
    [InlineData(@"relative\work.rdp", false)]
    [InlineData(@"C:\Users\Alice\..\evil.rdp", false)]
    [InlineData(@"C:\Windows\System32\calc.exe", false)]
    [InlineData(@"/v:evil.rdp", false)]
    [InlineData("-flag.rdp", false)]
    [InlineData("C:\\work.rdp\r\n/admin", false)]
    public void ValidateAssociatedRdpFilePath_EnforcesSecurityConstraints(string path, bool expectedValid)
    {
        var (isValid, _) = EndpointParser.ValidateAssociatedRdpFilePath(path);
        Assert.Equal(expectedValid, isValid);
    }

    [Fact]
    public void ValidateCustomIconBytes_AcceptsPngAndRejectsInvalidOrOversized()
    {
        byte[] validPngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00];
        var ok = EndpointParser.ValidateCustomIconBytes(validPngHeader);
        Assert.True(ok.IsValid);
        Assert.Equal("image/png", ok.ContentType);

        byte[] invalidScript = "<html><script>alert(1)</script></html>"u8.ToArray();
        var bad = EndpointParser.ValidateCustomIconBytes(invalidScript);
        Assert.False(bad.IsValid);

        var oversized = new byte[EndpointParser.MaxCustomIconBytes + 1];
        Array.Copy(validPngHeader, oversized, validPngHeader.Length);
        var tooLarge = EndpointParser.ValidateCustomIconBytes(oversized);
        Assert.False(tooLarge.IsValid);
    }
}
