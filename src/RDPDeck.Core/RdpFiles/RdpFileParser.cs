using System.Globalization;
using System.Text;
using RDPDeck.Core.Models;
using RDPDeck.Core.Validation;

namespace RDPDeck.Core.RdpFiles;

public sealed record RdpImportResult(
    bool IsValid,
    string? ErrorMessage,
    ConnectionProfile? Profile,
    IReadOnlyList<string> UnsupportedSettings,
    IReadOnlyList<string> BlockedSecuritySettings,
    IReadOnlyList<string> StrippedCredentialSettings)
{
    public static RdpImportResult Failure(string error) =>
        new(false, error, null, [], [], []);
}

public sealed class RdpFileParser
{
    public const int MaxFileBytes = 256 * 1024; // 256 KiB
    public const int MaxLines = 2000;

    private static readonly HashSet<string> CredentialKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "password 51",
        "password",
        "signature",
        "signscope",
        "gatewayaccesstoken",
        "rdgiskdcproxy",
        "kdcproxyname"
    };

    private static readonly HashSet<string> DangerousExecutionOrRedirectionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "alternate shell",
        "shell working directory",
        "remoteapplicationmode",
        "remoteapplicationprogram",
        "remoteapplicationcmdline",
        "remoteapplicationfile",
        "remoteapplicationname",
        "drivestoredirect",
        "devicestoredirect",
        "usbdevicestoredirect",
        "redirectcomports",
        "loadbalanceinfo",
        "pre-authentication server address"
    };

    public RdpImportResult ParseFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return RdpImportResult.Failure("File path cannot be empty.");
        }

        if (!File.Exists(filePath))
        {
            return RdpImportResult.Failure("The specified .rdp file does not exist.");
        }

        var info = new FileInfo(filePath);
        if (info.Length > MaxFileBytes)
        {
            return RdpImportResult.Failure($"RDP file exceeds the maximum supported size of {MaxFileBytes / 1024} KB.");
        }

        var bytes = File.ReadAllBytes(filePath);
        var content = DecodeRdpBytes(bytes);
        var suggestedName = Path.GetFileNameWithoutExtension(filePath);
        return ParseContent(content, suggestedName);
    }

    public RdpImportResult ParseContent(string content, string? suggestedFriendlyName = null)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return RdpImportResult.Failure("RDP file is empty.");
        }

        if (Encoding.UTF8.GetByteCount(content) > MaxFileBytes * 2)
        {
            return RdpImportResult.Failure("RDP file content exceeds maximum supported size.");
        }

        string? fullAddress = null;
        int? serverPort = null;
        string? username = null;
        bool? fullScreen = null;
        bool? useMultimon = null;
        int? desktopWidth = null;
        int? desktopHeight = null;
        bool? adminSession = null;
        string? gatewayHostname = null;
        int? gatewayUsageMethod = null;

        var unsupported = new List<string>();
        var blockedSecurity = new List<string>();
        var strippedCredentials = new List<string>();

        using var reader = new StringReader(content);
        string? line;
        var lineCount = 0;

        while ((line = reader.ReadLine()) is not null)
        {
            lineCount++;
            if (lineCount > MaxLines)
            {
                return RdpImportResult.Failure($"RDP file exceeds maximum supported line count ({MaxLines}).");
            }

            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#') || trimmed.StartsWith(';'))
            {
                continue;
            }

            if (!TryParseRdpLine(trimmed, out var key, out var valueType, out var value))
            {
                unsupported.Add($"Unrecognized line format (line {lineCount})");
                continue;
            }

            // 1. Strip credentials and binary blobs unconditionally
            if (CredentialKeys.Contains(key) || string.Equals(valueType, "b", StringComparison.OrdinalIgnoreCase))
            {
                strippedCredentials.Add(key);
                continue;
            }

            // 2. Block dangerous execution / redirection overrides
            if (DangerousExecutionOrRedirectionKeys.Contains(key))
            {
                if (!IsBenignEmptyOrZero(value))
                {
                    blockedSecurity.Add($"{key} (blocked for security)");
                }
                continue;
            }

            // 3. Reject security-weakening authentication settings
            if (key.Equals("authentication level", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseRdpInt(value, out var authLevel) && authLevel == 0)
                {
                    blockedSecurity.Add("authentication level:i:0 (certificate verification bypass blocked)");
                }
                else
                {
                    unsupported.Add($"{key}:{valueType}:{value}");
                }
                continue;
            }

            if (key.Equals("enablecredsspsupport", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseRdpInt(value, out var credSsp) && credSsp == 0)
                {
                    blockedSecurity.Add("enablecredsspsupport:i:0 (CredSSP/NLA downgrade blocked)");
                }
                continue;
            }

            if (key.Equals("negotiate security layer", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseRdpInt(value, out var negotiate) && negotiate == 0)
                {
                    blockedSecurity.Add("negotiate security layer:i:0 (security downgrade blocked)");
                }
                continue;
            }

            if (key.Equals("prompt for credentials", StringComparison.OrdinalIgnoreCase)
                || key.Equals("promptcredentialonce", StringComparison.OrdinalIgnoreCase))
            {
                unsupported.Add($"{key}:{valueType}:{value}");
                continue;
            }

            // 4. Parse supported settings
            switch (key.ToLowerInvariant())
            {
                case "full address":
                    fullAddress = value.Trim();
                    break;

                case "server port":
                    if (TryParseRdpInt(value, out var parsedPort) && EndpointParser.IsValidPort(parsedPort))
                    {
                        serverPort = parsedPort;
                    }
                    else
                    {
                        return RdpImportResult.Failure("RDP file contains an invalid 'server port' value.");
                    }
                    break;

                case "username":
                    var trimmedUser = value.Trim();
                    if (!string.IsNullOrEmpty(trimmedUser))
                    {
                        var userCheck = EndpointParser.ValidateUsernameHint(trimmedUser);
                        if (!userCheck.IsValid)
                        {
                            return RdpImportResult.Failure($"RDP file contains an invalid username: {userCheck.ErrorMessage}");
                        }
                        username = trimmedUser;
                    }
                    break;

                case "screen mode id":
                    if (TryParseRdpInt(value, out var screenMode))
                    {
                        fullScreen = screenMode switch
                        {
                            2 => true,
                            1 => false,
                            _ => null
                        };
                    }
                    break;

                case "use multimon":
                    if (TryParseRdpInt(value, out var multimon))
                    {
                        useMultimon = multimon != 0;
                    }
                    break;

                case "desktopwidth":
                    if (TryParseRdpInt(value, out var w) && w is >= 200 and <= 16384)
                    {
                        desktopWidth = w;
                    }
                    break;

                case "desktopheight":
                    if (TryParseRdpInt(value, out var h) && h is >= 200 and <= 16384)
                    {
                        desktopHeight = h;
                    }
                    break;

                case "administrative session":
                    if (TryParseRdpInt(value, out var admin))
                    {
                        adminSession = admin != 0;
                    }
                    break;

                case "gatewayhostname":
                    var trimmedGw = value.Trim();
                    if (!string.IsNullOrEmpty(trimmedGw))
                    {
                        var gwCheck = EndpointParser.ValidateGatewayHostname(trimmedGw);
                        if (!gwCheck.IsValid)
                        {
                            return RdpImportResult.Failure(gwCheck.ErrorMessage!);
                        }
                        gatewayHostname = trimmedGw;
                    }
                    break;

                case "gatewayusagemethod":
                    if (TryParseRdpInt(value, out var gwMethod) && gwMethod is >= 0 and <= 4)
                    {
                        gatewayUsageMethod = gwMethod;
                    }
                    break;

                default:
                    unsupported.Add($"{key}:{valueType}:{value}");
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(fullAddress))
        {
            return RdpImportResult.Failure("RDP file does not contain a valid 'full address' setting.");
        }

        // Parse endpoint; only apply serverPort if fullAddress did not already embed a port
        var initialParse = EndpointParser.TryParse(fullAddress);
        if (!initialParse.IsValid || initialParse.Endpoint is null)
        {
            return RdpImportResult.Failure($"RDP file contains an invalid target endpoint: {initialParse.ErrorMessage}");
        }

        var finalParse = initialParse.Endpoint.Port.HasValue || !serverPort.HasValue
            ? initialParse
            : EndpointParser.TryParse(fullAddress, serverPort);

        if (!finalParse.IsValid || finalParse.Endpoint is null)
        {
            return RdpImportResult.Failure($"RDP file contains an invalid target endpoint/port: {finalParse.ErrorMessage}");
        }

        // Only keep resolution if both width and height are valid
        if (!desktopWidth.HasValue || !desktopHeight.HasValue)
        {
            desktopWidth = null;
            desktopHeight = null;
        }

        var friendlyName = !string.IsNullOrWhiteSpace(suggestedFriendlyName)
            ? suggestedFriendlyName.Trim()
            : finalParse.Endpoint.Host;

        var profile = new ConnectionProfile
        {
            Id = Guid.NewGuid().ToString("N"),
            FriendlyName = friendlyName,
            OriginalEndpoint = finalParse.Endpoint.OriginalEndpoint,
            Host = finalParse.Endpoint.Host,
            Port = finalParse.Endpoint.Port,
            UsernameHint = username,
            Source = ConnectionSource.ImportedRdp,
            IconKey = "computer",
            RdpOptions = new RdpConnectionOptions
            {
                FullScreen = fullScreen,
                UseAllMonitors = useMultimon,
                DesktopWidth = desktopWidth,
                DesktopHeight = desktopHeight,
                AdminSession = adminSession,
                GatewayHostname = gatewayHostname,
                GatewayUsageMethod = gatewayUsageMethod,
                UnsupportedImportedSettings = unsupported
            }
        };

        return new RdpImportResult(
            IsValid: true,
            ErrorMessage: null,
            Profile: profile,
            UnsupportedSettings: unsupported,
            BlockedSecuritySettings: blockedSecurity,
            StrippedCredentialSettings: strippedCredentials);
    }

    private static string DecodeRdpBytes(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private static bool TryParseRdpLine(string line, out string key, out string type, out string value)
    {
        key = string.Empty;
        type = string.Empty;
        value = string.Empty;

        var firstColon = line.IndexOf(':');
        if (firstColon <= 0)
        {
            return false;
        }

        var secondColon = line.IndexOf(':', firstColon + 1);
        if (secondColon <= firstColon + 1)
        {
            return false;
        }

        key = line[..firstColon].Trim();
        type = line[(firstColon + 1)..secondColon].Trim();
        value = line[(secondColon + 1)..];

        return key.Length > 0 && type.Length == 1 && (type[0] is 's' or 'S' or 'i' or 'I' or 'b' or 'B');
    }

    private static bool TryParseRdpInt(string text, out int result)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return int.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out result);
        }

        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    }

    private static bool IsBenignEmptyOrZero(string value)
    {
        var trimmed = value.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed == "0";
    }
}
