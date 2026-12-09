using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using RDPDeck.Core.Models;

namespace RDPDeck.Core.Validation;

public enum EndpointKind
{
    IPv4,
    IPv6,
    Hostname
}

public sealed record ParsedEndpoint(
    string OriginalEndpoint,
    string Host,
    int? Port,
    EndpointKind Kind,
    string NormalizedKey,
    string MstscTarget)
{
    public int EffectivePort => Port ?? ConnectionProfile.DefaultRdpPort;
    public bool HasNonDefaultPort => Port.HasValue && Port.Value != ConnectionProfile.DefaultRdpPort;
    /// <summary>
    /// Single authoritative effective endpoint string matching the actual host and effective port.
    /// </summary>
    public string EffectiveEndpoint => MstscTarget;
}

public sealed record CustomIconValidationResult(
    bool IsValid,
    string? ContentType,
    int Width,
    int Height,
    string? ErrorMessage)
{
    public static CustomIconValidationResult Failure(string error) => new(false, null, 0, 0, error);
}

public sealed record EndpointValidationResult(
    bool IsValid,
    ParsedEndpoint? Endpoint,
    string? ErrorMessage)
{
    public static EndpointValidationResult Success(ParsedEndpoint endpoint) => new(true, endpoint, null);
    public static EndpointValidationResult Failure(string error) => new(false, null, error);
}

public static class EndpointParser
{
    public const int MaxEndpointLength = 265;
    public const int MaxHostnameLength = 253;
    public const int MaxLabelLength = 63;
    public const int MaxUsernameLength = 256;
    public const int MaxCustomIconBytes = 128 * 1024; // 128 KiB
    public const int MaxCustomIconDimension = 1024;
    public const long MaxCustomIconPixels = 1024L * 1024L;
    public const int MaxCustomIconAspectRatio = 8;
    public const int MaxIcoEntries = 32;

    private static readonly char[] ForbiddenChars =
    [
        ' ', '\t', '\r', '\n', '\0',
        '&', '|', ';', '<', '>', '`', '$', '"', '\'', '\\', '/', '?', '*', '=', '(', ')', '{', '}', '!', '~', '#', '@', ','
    ];

    public static EndpointValidationResult TryParse(string? rawEndpoint, int? explicitPortOverride = null)
    {
        if (string.IsNullOrWhiteSpace(rawEndpoint))
        {
            return EndpointValidationResult.Failure("Endpoint cannot be empty.");
        }

        var trimmed = rawEndpoint.Trim();
        if (trimmed.Length > MaxEndpointLength)
        {
            return EndpointValidationResult.Failure($"Endpoint exceeds maximum length of {MaxEndpointLength} characters.");
        }

        if (ContainsUnsafeOrControlCharacters(trimmed))
        {
            return EndpointValidationResult.Failure("Endpoint contains disallowed or control characters.");
        }

        if (trimmed.StartsWith('-') || trimmed.StartsWith('/'))
        {
            return EndpointValidationResult.Failure("Endpoint cannot begin with '-' or '/'.");
        }

        if (explicitPortOverride.HasValue && !IsValidPort(explicitPortOverride.Value))
        {
            return EndpointValidationResult.Failure("Port must be between 1 and 65535.");
        }

        string hostPart;
        int? parsedPort = null;

        // Case 1: Bracketed IPv6 literal, optionally with port: [2001:db8::1] or [2001:db8::1]:3390
        if (trimmed.StartsWith('['))
        {
            var closeBracket = trimmed.IndexOf(']');
            if (closeBracket <= 1)
            {
                return EndpointValidationResult.Failure("Invalid bracketed IPv6 address syntax.");
            }

            hostPart = trimmed[1..closeBracket];
            var remainder = trimmed[(closeBracket + 1)..];
            if (remainder.Length > 0)
            {
                if (!remainder.StartsWith(':') || remainder.Length == 1)
                {
                    return EndpointValidationResult.Failure("Invalid port specification after IPv6 address.");
                }

                if (!TryParseStrictPort(remainder[1..], out var port))
                {
                    return EndpointValidationResult.Failure("Port must be an integer between 1 and 65535.");
                }

                parsedPort = port;
            }

            if (!TryParseStrictIPv6(hostPart, out var ipv6))
            {
                return EndpointValidationResult.Failure("Bracketed host is not a valid IPv6 address.");
            }

            if (parsedPort.HasValue && explicitPortOverride.HasValue && parsedPort.Value != explicitPortOverride.Value)
            {
                return EndpointValidationResult.Failure(
                    $"Endpoint embeds port {parsedPort.Value}, which conflicts with specified port {explicitPortOverride.Value}.");
            }

            var finalPort = explicitPortOverride ?? parsedPort;
            var effectivePort = finalPort ?? ConnectionProfile.DefaultRdpPort;
            var canonicalHost = ipv6!.ToString().ToLowerInvariant();
            var normalizedKey = $"[{canonicalHost}]:{effectivePort}";
            var mstscTarget = finalPort.HasValue && finalPort.Value != ConnectionProfile.DefaultRdpPort
                ? $"[{hostPart}]:{finalPort.Value}"
                : $"[{hostPart}]";
            var originalEndpoint = explicitPortOverride.HasValue && !parsedPort.HasValue
                ? (explicitPortOverride.Value == ConnectionProfile.DefaultRdpPort ? $"[{hostPart}]" : $"[{hostPart}]:{explicitPortOverride.Value}")
                : trimmed;

            return EndpointValidationResult.Success(new ParsedEndpoint(
                OriginalEndpoint: originalEndpoint,
                Host: hostPart,
                Port: finalPort,
                Kind: EndpointKind.IPv6,
                NormalizedKey: normalizedKey,
                MstscTarget: mstscTarget));
        }

        // Case 2: Unbracketed IPv6 literal (contains at least two colons, no port suffix)
        var firstColon = trimmed.IndexOf(':');
        var lastColon = trimmed.LastIndexOf(':');
        if (firstColon >= 0 && firstColon != lastColon)
        {
            if (trimmed.Contains('[') || trimmed.Contains(']'))
            {
                return EndpointValidationResult.Failure("Malformed IPv6 bracket placement.");
            }

            if (!TryParseStrictIPv6(trimmed, out var ipv6))
            {
                return EndpointValidationResult.Failure("Invalid IPv6 address.");
            }

            var finalPort = explicitPortOverride;
            var effectivePort = finalPort ?? ConnectionProfile.DefaultRdpPort;
            var canonicalHost = ipv6!.ToString().ToLowerInvariant();
            var normalizedKey = $"[{canonicalHost}]:{effectivePort}";
            var mstscTarget = finalPort.HasValue && finalPort.Value != ConnectionProfile.DefaultRdpPort
                ? $"[{trimmed}]:{finalPort.Value}"
                : trimmed;
            var originalEndpoint = finalPort.HasValue && finalPort.Value != ConnectionProfile.DefaultRdpPort
                ? $"[{trimmed}]:{finalPort.Value}"
                : trimmed;

            return EndpointValidationResult.Success(new ParsedEndpoint(
                OriginalEndpoint: originalEndpoint,
                Host: trimmed,
                Port: finalPort,
                Kind: EndpointKind.IPv6,
                NormalizedKey: normalizedKey,
                MstscTarget: mstscTarget));
        }

        // Reject stray brackets on non-IPv6
        if (trimmed.Contains('[') || trimmed.Contains(']'))
        {
            return EndpointValidationResult.Failure("Square brackets are only valid around IPv6 addresses.");
        }

        // Case 3: Hostname or IPv4, optionally with :port
        if (firstColon >= 0)
        {
            hostPart = trimmed[..firstColon];
            var portText = trimmed[(firstColon + 1)..];
            if (string.IsNullOrEmpty(hostPart))
            {
                return EndpointValidationResult.Failure("Host cannot be empty before port separator.");
            }

            if (!TryParseStrictPort(portText, out var port))
            {
                return EndpointValidationResult.Failure("Port must be an integer between 1 and 65535.");
            }

            parsedPort = port;
        }
        else
        {
            hostPart = trimmed;
        }

        if (parsedPort.HasValue && explicitPortOverride.HasValue && parsedPort.Value != explicitPortOverride.Value)
        {
            return EndpointValidationResult.Failure(
                $"Endpoint embeds port {parsedPort.Value}, which conflicts with specified port {explicitPortOverride.Value}.");
        }

        var effectiveFinalPort = explicitPortOverride ?? parsedPort;

        // Check strict dotted-quad IPv4 first
        if (LooksNumericAddress(hostPart))
        {
            if (!TryParseStrictIPv4(hostPart, out var ipv4))
            {
                return EndpointValidationResult.Failure("Invalid IPv4 address.");
            }

            var canonicalIpv4 = ipv4!.ToString();
            var effectivePort = effectiveFinalPort ?? ConnectionProfile.DefaultRdpPort;
            var normalizedKey = $"{canonicalIpv4}:{effectivePort}";
            var mstscTarget = effectiveFinalPort.HasValue && effectiveFinalPort.Value != ConnectionProfile.DefaultRdpPort
                ? $"{hostPart}:{effectiveFinalPort.Value}"
                : hostPart;
            var originalEndpoint = explicitPortOverride.HasValue && !parsedPort.HasValue
                ? (explicitPortOverride.Value == ConnectionProfile.DefaultRdpPort ? hostPart : $"{hostPart}:{explicitPortOverride.Value}")
                : trimmed;

            return EndpointValidationResult.Success(new ParsedEndpoint(
                OriginalEndpoint: originalEndpoint,
                Host: hostPart,
                Port: effectiveFinalPort,
                Kind: EndpointKind.IPv4,
                NormalizedKey: normalizedKey,
                MstscTarget: mstscTarget));
        }

        // Otherwise validate as Hostname / FQDN
        if (!IsValidHostname(hostPart, out var hostError))
        {
            return EndpointValidationResult.Failure(hostError!);
        }

        var effPort = effectiveFinalPort ?? ConnectionProfile.DefaultRdpPort;
        var normalizedHostKey = $"{hostPart.ToLowerInvariant()}:{effPort}";
        var targetHost = effectiveFinalPort.HasValue && effectiveFinalPort.Value != ConnectionProfile.DefaultRdpPort
            ? $"{hostPart}:{effectiveFinalPort.Value}"
            : hostPart;
        var preservedOriginal = explicitPortOverride.HasValue && !parsedPort.HasValue
            ? (explicitPortOverride.Value == ConnectionProfile.DefaultRdpPort ? hostPart : $"{hostPart}:{explicitPortOverride.Value}")
            : trimmed;

        return EndpointValidationResult.Success(new ParsedEndpoint(
            OriginalEndpoint: preservedOriginal,
            Host: hostPart,
            Port: effectiveFinalPort,
            Kind: EndpointKind.Hostname,
            NormalizedKey: normalizedHostKey,
            MstscTarget: targetHost));
    }

    public static bool IsValidPort(int port) => port is >= 1 and <= 65535;

    public static bool TryParseStrictPort(string text, out int port)
    {
        port = 0;
        if (string.IsNullOrEmpty(text) || text.Length > 5)
        {
            return false;
        }

        foreach (var ch in text)
        {
            if (ch < '0' || ch > '9')
            {
                return false;
            }
        }

        if (text.Length > 1 && text[0] == '0')
        {
            return false;
        }

        return int.TryParse(text, out port) && IsValidPort(port);
    }

    public static (bool IsValid, string? ErrorMessage) ValidateGatewayHostname(string? gateway)
    {
        if (string.IsNullOrWhiteSpace(gateway))
        {
            return (true, null);
        }

        var parsed = TryParse(gateway.Trim());
        return parsed.IsValid
            ? (true, null)
            : (false, $"Invalid RD Gateway hostname: {parsed.ErrorMessage}");
    }

    public static (bool IsValid, string? ErrorMessage) ValidateUsernameHint(string? username)
    {
        if (string.IsNullOrEmpty(username))
        {
            return (true, null);
        }

        if (username.Length > MaxUsernameLength)
        {
            return (false, $"Username hint exceeds maximum length of {MaxUsernameLength} characters.");
        }

        foreach (var ch in username)
        {
            if (char.IsControl(ch))
            {
                return (false, "Username hint cannot contain control characters.");
            }
        }

        return (true, null);
    }

    public static (bool IsValid, string? ErrorMessage) ValidateAssociatedRdpFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (true, null);
        }

        var trimmed = path.Trim();
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
            {
                return (false, "RDP file path contains control characters.");
            }
        }

        if (!trimmed.EndsWith(".rdp", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Associated configuration file must have a .rdp extension.");
        }

        if (trimmed.StartsWith('-') || trimmed.StartsWith('/'))
        {
            return (false, "RDP file path cannot begin with '-' or '/'.");
        }

        // Check for path traversal segments
        var segments = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == ".."))
        {
            return (false, "RDP file path cannot contain '..' traversal segments.");
        }

        // Accept Windows rooted paths (C:\... or \\server\share\...) or Unix rooted paths in tests
        var isWindowsDriveRooted = trimmed.Length >= 3
            && char.IsAsciiLetter(trimmed[0])
            && trimmed[1] == ':'
            && (trimmed[2] == '\\' || trimmed[2] == '/');
        var isUncPath = trimmed.StartsWith(@"\\", StringComparison.Ordinal) && trimmed.Length > 4;

        if (!isWindowsDriveRooted && !isUncPath && !Path.IsPathRooted(trimmed))
        {
            return (false, "Associated .rdp file path must be an absolute path.");
        }

        return (true, null);
    }

    public static (bool IsValid, string? ErrorMessage) ValidateResolution(int? width, int? height)
    {
        if (!width.HasValue && !height.HasValue)
        {
            return (true, null);
        }

        if (!width.HasValue || !height.HasValue)
        {
            return (false, "Both custom width and height must be specified.");
        }

        if (width.Value is < 200 or > 16384 || height.Value is < 200 or > 16384)
        {
            return (false, "Custom resolution must be between 200 and 16384 pixels.");
        }

        return (true, null);
    }

    public static (bool IsValid, string? ContentType, string? ErrorMessage) ValidateCustomIconBytes(byte[] bytes)
    {
        var detailed = ValidateCustomIconBytesDetailed(bytes);
        return (detailed.IsValid, detailed.ContentType, detailed.ErrorMessage);
    }

    public static CustomIconValidationResult ValidateCustomIconBytesDetailed(byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return CustomIconValidationResult.Failure("Icon file is empty.");
        }

        if (bytes.Length > MaxCustomIconBytes)
        {
            return CustomIconValidationResult.Failure($"Custom icon exceeds maximum size of {MaxCustomIconBytes / 1024} KB.");
        }

        // PNG signature: 89 50 4E 47 0D 0A 1A 0A
        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return ValidatePngHeader(bytes);
        }

        // ICO signature: 00 00 01 00
        if (bytes.Length >= 6
            && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0x01 && bytes[3] == 0x00)
        {
            return ValidateIcoHeader(bytes);
        }

        // BMP signature: 42 4D
        if (bytes.Length >= 2 && bytes[0] == 0x42 && bytes[1] == 0x4D)
        {
            return ValidateBmpHeader(bytes);
        }

        return CustomIconValidationResult.Failure("Unsupported icon format. Please use a PNG, ICO, or BMP image.");
    }

    private static CustomIconValidationResult ValidatePngHeader(ReadOnlySpan<byte> bytes)
    {
        // 8-byte signature + 4-byte length + 4-byte 'IHDR' + 13-byte IHDR body + 4-byte CRC = 33 bytes minimum
        if (bytes.Length < 33)
        {
            return CustomIconValidationResult.Failure("PNG icon header is truncated or malformed.");
        }

        var ihdrLen = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(8, 4));
        if (ihdrLen != 13
            || bytes[12] != (byte)'I' || bytes[13] != (byte)'H'
            || bytes[14] != (byte)'D' || bytes[15] != (byte)'R')
        {
            return CustomIconValidationResult.Failure("PNG icon does not begin with a valid IHDR chunk.");
        }

        var width = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
        var height = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
        if (!AreIconDimensionsValid(width, height, out var dimError))
        {
            return CustomIconValidationResult.Failure(dimError!);
        }

        return new CustomIconValidationResult(true, "image/png", (int)width, (int)height, null);
    }

    private static CustomIconValidationResult ValidateIcoHeader(ReadOnlySpan<byte> bytes)
    {
        var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(4, 2));
        if (count == 0 || count > MaxIcoEntries)
        {
            return CustomIconValidationResult.Failure($"ICO icon must contain between 1 and {MaxIcoEntries} images.");
        }

        var directoryEnd = 6 + (count * 16);
        if (bytes.Length < directoryEnd)
        {
            return CustomIconValidationResult.Failure("ICO icon directory is truncated.");
        }

        var bestWidth = 0;
        var bestHeight = 0;

        for (var i = 0; i < count; i++)
        {
            var entryOffset = 6 + (i * 16);
            uint width = bytes[entryOffset] == 0 ? 256u : bytes[entryOffset];
            uint height = bytes[entryOffset + 1] == 0 ? 256u : bytes[entryOffset + 1];
            var imageSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(entryOffset + 8, 4));
            var imageOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(entryOffset + 12, 4));

            if (imageSize == 0 || imageOffset < (uint)directoryEnd || (ulong)imageOffset + imageSize > (ulong)bytes.Length)
            {
                return CustomIconValidationResult.Failure("ICO icon contains an out-of-bounds image entry.");
            }

            var payload = bytes.Slice((int)imageOffset, (int)imageSize);
            if (payload.Length >= 8
                && payload[0] == 0x89 && payload[1] == 0x50 && payload[2] == 0x4E && payload[3] == 0x47
                && payload[4] == 0x0D && payload[5] == 0x0A && payload[6] == 0x1A && payload[7] == 0x0A)
            {
                var embeddedPng = ValidatePngHeader(payload);
                if (!embeddedPng.IsValid)
                {
                    return CustomIconValidationResult.Failure($"ICO contains invalid PNG frame: {embeddedPng.ErrorMessage}");
                }

                if ((uint)embeddedPng.Width != width || (uint)embeddedPng.Height != height)
                {
                    return CustomIconValidationResult.Failure(
                        $"ICO directory dimensions ({width}x{height}) do not match embedded PNG frame dimensions ({embeddedPng.Width}x{embeddedPng.Height}).");
                }
            }
            else
            {
                var embeddedDib = ValidateIcoDibPayload(payload, width, height);
                if (!embeddedDib.IsValid)
                {
                    return CustomIconValidationResult.Failure($"ICO contains invalid DIB frame: {embeddedDib.ErrorMessage}");
                }
            }

            if (width >= (uint)bestWidth && height >= (uint)bestHeight)
            {
                bestWidth = (int)width;
                bestHeight = (int)height;
            }
        }

        return new CustomIconValidationResult(true, "image/x-icon", bestWidth, bestHeight, null);
    }

    private static CustomIconValidationResult ValidateIcoDibPayload(ReadOnlySpan<byte> payload, uint dirWidth, uint dirHeight)
    {
        if (payload.Length < 12)
        {
            return CustomIconValidationResult.Failure("DIB frame header is truncated.");
        }

        var dibHeaderSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
        uint dibWidth;
        uint dibTotalHeight;
        ushort planes;
        ushort bitCount;
        uint compression;

        if (dibHeaderSize == 12)
        {
            // BITMAPCOREHEADER
            dibWidth = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(4, 2));
            dibTotalHeight = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(6, 2));
            planes = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(8, 2));
            bitCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(10, 2));
            compression = 0;
        }
        else if (dibHeaderSize is 40 or 52 or 56 or 108 or 124)
        {
            // BITMAPINFOHEADER and standard Windows DIB extensions
            if (payload.Length < (int)dibHeaderSize)
            {
                return CustomIconValidationResult.Failure("DIB frame header exceeds payload length.");
            }

            var rawWidth = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
            var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(8, 4));
            if (rawWidth <= 0 || rawHeight <= 0 || rawHeight == int.MinValue)
            {
                return CustomIconValidationResult.Failure("DIB frame contains invalid image dimensions.");
            }

            dibWidth = (uint)rawWidth;
            dibTotalHeight = (uint)rawHeight;
            planes = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(12, 2));
            bitCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(14, 2));
            compression = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(16, 4));
        }
        else
        {
            return CustomIconValidationResult.Failure($"Unsupported DIB header size ({dibHeaderSize}).");
        }

        if (planes != 1)
        {
            return CustomIconValidationResult.Failure("DIB frame has invalid color plane count.");
        }

        if (bitCount is not (1 or 4 or 8 or 16 or 24 or 32))
        {
            return CustomIconValidationResult.Failure($"DIB frame has unsupported bit depth ({bitCount}).");
        }

        if (compression is not (0 or 3))
        {
            return CustomIconValidationResult.Failure($"DIB frame uses unsupported compression ({compression}).");
        }

        // In ICO DIB frames, biHeight stores double the icon height (XOR image + AND mask).
        if (dibTotalHeight == 0 || (dibTotalHeight % 2) != 0)
        {
            return CustomIconValidationResult.Failure("DIB frame height must be a positive even integer (XOR + AND mask).");
        }

        var frameHeight = dibTotalHeight / 2;

        if (!AreIconDimensionsValid(dibWidth, frameHeight, out var frameDimError))
        {
            return CustomIconValidationResult.Failure(frameDimError!);
        }

        if (!AreIconDimensionsValid(dibWidth, dibTotalHeight, out var totalDimError))
        {
            return CustomIconValidationResult.Failure(totalDimError!);
        }

        if (dibWidth != dirWidth || frameHeight != dirHeight)
        {
            return CustomIconValidationResult.Failure(
                $"ICO directory dimensions ({dirWidth}x{dirHeight}) do not match inner DIB dimensions ({dibWidth}x{frameHeight}).");
        }

        // Verify payload has at least enough bytes for the DIB header + XOR pixel bitmap
        var xorRowStride = (((ulong)dibWidth * bitCount + 31UL) / 32UL) * 4UL;
        var minRequiredBytes = (ulong)dibHeaderSize + (xorRowStride * frameHeight);
        if ((ulong)payload.Length < minRequiredBytes)
        {
            return CustomIconValidationResult.Failure("DIB frame payload is truncated relative to its declared dimensions.");
        }

        return new CustomIconValidationResult(true, "image/x-icon", (int)dibWidth, (int)frameHeight, null);
    }

    private static CustomIconValidationResult ValidateBmpHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 26)
        {
            return CustomIconValidationResult.Failure("BMP icon header is truncated.");
        }

        var dibHeaderSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(14, 4));
        uint width;
        uint height;

        if (dibHeaderSize == 12)
        {
            // BITMAPCOREHEADER
            width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(18, 2));
            height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(20, 2));
        }
        else if (dibHeaderSize is 40 or 52 or 56 or 108 or 124)
        {
            // BITMAPINFOHEADER and standard Windows extensions
            if (bytes.Length < 14 + 40)
            {
                return CustomIconValidationResult.Failure("BMP DIB header is truncated.");
            }

            var rawWidth = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(18, 4));
            var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(22, 4));
            if (rawWidth <= 0 || rawHeight == 0 || rawHeight == int.MinValue)
            {
                return CustomIconValidationResult.Failure("BMP icon contains invalid image dimensions.");
            }

            width = (uint)rawWidth;
            height = (uint)Math.Abs(rawHeight);
        }
        else
        {
            return CustomIconValidationResult.Failure("Unsupported BMP header format.");
        }

        if (!AreIconDimensionsValid(width, height, out var dimError))
        {
            return CustomIconValidationResult.Failure(dimError!);
        }

        return new CustomIconValidationResult(true, "image/bmp", (int)width, (int)height, null);
    }

    private static bool AreIconDimensionsValid(uint width, uint height, out string? error)
    {
        error = null;
        if (width == 0 || height == 0)
        {
            error = "Icon image dimensions must be positive.";
            return false;
        }

        if (width > MaxCustomIconDimension || height > MaxCustomIconDimension)
        {
            error = $"Icon dimensions ({width}x{height}) exceed maximum allowed size of {MaxCustomIconDimension}x{MaxCustomIconDimension} pixels.";
            return false;
        }

        if ((long)width * height > MaxCustomIconPixels)
        {
            error = "Icon pixel area exceeds maximum supported limit.";
            return false;
        }

        var maxSide = Math.Max(width, height);
        var minSide = Math.Min(width, height);
        if (maxSide > minSide * (uint)MaxCustomIconAspectRatio)
        {
            error = $"Icon aspect ratio ({width}x{height}) exceeds maximum supported ratio of {MaxCustomIconAspectRatio}:1.";
            return false;
        }

        return true;
    }

    private static bool ContainsUnsafeOrControlCharacters(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || Array.IndexOf(ForbiddenChars, ch) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksNumericAddress(string host)
    {
        // If all segments are digits (e.g., 192.0.2.1 or 999.1.2.3 or 127.1), treat as IPv4 candidate
        var labels = host.Split('.');
        if (labels.Length == 0)
        {
            return false;
        }

        return labels.All(l => l.Length > 0 && l.All(char.IsAsciiDigit));
    }

    private static bool TryParseStrictIPv4(string host, out IPAddress? address)
    {
        address = null;
        var octets = host.Split('.');
        if (octets.Length != 4)
        {
            return false;
        }

        var bytes = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            var part = octets[i];
            if (part.Length is 0 or > 3)
            {
                return false;
            }

            // Reject leading zeros (e.g. "010") to prevent octal ambiguity
            if (part.Length > 1 && part[0] == '0')
            {
                return false;
            }

            if (!int.TryParse(part, out var val) || val is < 0 or > 255)
            {
                return false;
            }

            bytes[i] = (byte)val;
        }

        address = new IPAddress(bytes);
        return true;
    }

    private static bool TryParseStrictIPv6(string host, out IPAddress? address)
    {
        address = null;
        if (string.IsNullOrEmpty(host) || host.Contains('%'))
        {
            return false;
        }

        if (!IPAddress.TryParse(host, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        address = parsed;
        return true;
    }

    private static bool IsValidHostname(string host, out string? error)
    {
        error = null;
        if (host.Length is 0 or > MaxHostnameLength)
        {
            error = $"Hostname must be between 1 and {MaxHostnameLength} characters.";
            return false;
        }

        if (host.StartsWith('.') || host.EndsWith('.'))
        {
            error = "Hostname cannot start or end with a dot.";
            return false;
        }

        var labels = host.Split('.');
        foreach (var label in labels)
        {
            if (label.Length is 0 or > MaxLabelLength)
            {
                error = $"Each hostname label must be between 1 and {MaxLabelLength} characters.";
                return false;
            }

            if (label.StartsWith('-') || label.EndsWith('-'))
            {
                error = "Hostname labels cannot start or end with a hyphen.";
                return false;
            }

            foreach (var ch in label)
            {
                var valid = char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_';
                if (!valid)
                {
                    error = $"Hostname contains unsupported character '{ch}'.";
                    return false;
                }
            }
        }

        return true;
    }
}
