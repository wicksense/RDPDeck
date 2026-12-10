using System.Text;
using RDPDeck.Core.Models;
using RDPDeck.Core.Validation;

namespace RDPDeck.Core.Launching;

public sealed record MstscLaunchPlan(
    IReadOnlyList<string> Arguments,
    string? GeneratedRdpContent,
    string? AssociatedRdpFilePath,
    string TargetDisplay,
    bool IsDirectAssociatedRdpFile = false)
{
    public bool RequiresGeneratedRdpFile => !string.IsNullOrEmpty(GeneratedRdpContent);
}

public sealed record MstscLaunchPlanResult(
    bool IsValid,
    MstscLaunchPlan? Plan,
    string? ErrorMessage)
{
    public static MstscLaunchPlanResult Success(MstscLaunchPlan plan) => new(true, plan, null);
    public static MstscLaunchPlanResult Failure(string error) => new(false, null, error);
}

public sealed record LaunchResult(
    bool Launched,
    string Message,
    string? ErrorDetail = null,
    int? ProcessId = null);

public interface IRdpLauncher
{
    LaunchResult Launch(ConnectionProfile profile);
}

public static class MstscLaunchPlanBuilder
{
    public static MstscLaunchPlanResult Build(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var options = profile.RdpOptions ?? new RdpConnectionOptions();

        // Validate endpoint first (even if associated .rdp file is set, unless endpoint is explicitly present)
        var parsedEndpoint = EndpointParser.TryParse(profile.OriginalEndpoint, profile.Port);
        if (!parsedEndpoint.IsValid || parsedEndpoint.Endpoint is null)
        {
            return MstscLaunchPlanResult.Failure($"Invalid connection endpoint: {parsedEndpoint.ErrorMessage}");
        }

        var resCheck = EndpointParser.ValidateResolution(options.DesktopWidth, options.DesktopHeight);
        if (!resCheck.IsValid)
        {
            return MstscLaunchPlanResult.Failure(resCheck.ErrorMessage!);
        }

        var gwCheck = EndpointParser.ValidateGatewayHostname(options.GatewayHostname);
        if (!gwCheck.IsValid)
        {
            return MstscLaunchPlanResult.Failure(gwCheck.ErrorMessage!);
        }

        var userCheck = EndpointParser.ValidateUsernameHint(profile.UsernameHint);
        if (!userCheck.IsValid)
        {
            return MstscLaunchPlanResult.Failure(userCheck.ErrorMessage!);
        }

        var rdpPathCheck = EndpointParser.ValidateAssociatedRdpFilePath(options.AssociatedRdpFilePath);
        if (!rdpPathCheck.IsValid)
        {
            return MstscLaunchPlanResult.Failure(rdpPathCheck.ErrorMessage!);
        }

        var endpoint = parsedEndpoint.Endpoint;

        // Case 1: User explicitly associated an existing .rdp file (full-trust delegation to native mstsc.exe)
        if (options.HasAssociatedRdpFile)
        {
            var associatedPath = options.AssociatedRdpFilePath!.Trim();
            var args = new List<string> { associatedPath };
            AppendStandardSwitches(args, options);

            var displayName = Path.GetFileName(associatedPath);
            return MstscLaunchPlanResult.Success(new MstscLaunchPlan(
                Arguments: args,
                GeneratedRdpContent: null,
                AssociatedRdpFilePath: associatedPath,
                TargetDisplay: $"{displayName} (associated .rdp file)",
                IsDirectAssociatedRdpFile: true));
        }

        // Case 2: Determine if a minimal generated .rdp file is strictly necessary.
        // Ordinary connections (and discovered connections relying on Windows' own Servers\UsernameHint)
        // launch directly via mstsc.exe /v:<target> with zero temporary files.
        // Explicitly disabled FullScreen (false) or UseAllMonitors (false) require a minimal generated .rdp
        // file because mstsc.exe has no CLI switch to override Default.rdp back to windowed or single-monitor (RDP-010).
        // Client-side credential prompting also requires a generated .rdp file because mstsc.exe CLI switches
        // (including /prompt) do not trigger the native Windows credential dialog for non-NLA servers such as xrdp.
        var needsRdpFile = options.HasGateway
            || profile.HasExplicitUsernameOverride
            || options.FullScreen == false
            || options.UseAllMonitors == false
            || options.PromptForCredentialsOnClient;

        if (!needsRdpFile)
        {
            var args = new List<string> { $"/v:{endpoint.MstscTarget}" };
            AppendStandardSwitches(args, options);

            return MstscLaunchPlanResult.Success(new MstscLaunchPlan(
                Arguments: args,
                GeneratedRdpContent: null,
                AssociatedRdpFilePath: null,
                TargetDisplay: endpoint.EffectiveEndpoint));
        }

        // Generate minimal, strictly sanitized .rdp file containing ONLY validated supported settings.
        // Never weakens security settings or writes credentials.
        var sb = new StringBuilder();
        sb.Append("full address:s:").Append(endpoint.MstscTarget).Append("\r\n");

        if (profile.HasExplicitUsernameOverride)
        {
            sb.Append("username:s:").Append(profile.UsernameHint!.Trim()).Append("\r\n");
        }

        if (options.HasGateway)
        {
            var gwParsed = EndpointParser.TryParse(options.GatewayHostname!.Trim());
            if (!gwParsed.IsValid || gwParsed.Endpoint is null)
            {
                return MstscLaunchPlanResult.Failure($"Invalid RD Gateway: {gwParsed.ErrorMessage}");
            }

            sb.Append("gatewayhostname:s:").Append(gwParsed.Endpoint.MstscTarget).Append("\r\n");
            var usageMethod = options.GatewayUsageMethod is >= 0 and <= 4 ? options.GatewayUsageMethod.Value : 2;
            sb.Append("gatewayusagemethod:i:").Append(usageMethod).Append("\r\n");
            sb.Append("gatewayprofileusagemethod:i:1\r\n");
        }

        if (options.FullScreen.HasValue)
        {
            sb.Append("screen mode id:i:").Append(options.FullScreen.Value ? "2" : "1").Append("\r\n");
        }

        if (options.UseAllMonitors.HasValue)
        {
            sb.Append("use multimon:i:").Append(options.UseAllMonitors.Value ? "1" : "0").Append("\r\n");
        }

        if (options.HasCustomResolution && options.FullScreen != true)
        {
            sb.Append("desktopwidth:i:").Append(options.DesktopWidth!.Value).Append("\r\n");
            sb.Append("desktopheight:i:").Append(options.DesktopHeight!.Value).Append("\r\n");
        }

        if (options.AdminSession == true)
        {
            sb.Append("administrative session:i:1\r\n");
        }

        if (options.PromptForCredentialsOnClient)
        {
            sb.Append("prompt for credentials:i:0\r\n");
            sb.Append("prompt for credentials on client:i:1\r\n");
        }

        // Note: The launcher passes the generated .rdp path as Argument 0, followed by switches if needed.
        var switchArgs = new List<string>();
        AppendStandardSwitches(switchArgs, options);

        return MstscLaunchPlanResult.Success(new MstscLaunchPlan(
            Arguments: switchArgs,
            GeneratedRdpContent: sb.ToString(),
            AssociatedRdpFilePath: null,
            TargetDisplay: endpoint.EffectiveEndpoint));
    }

    private static void AppendStandardSwitches(List<string> args, RdpConnectionOptions options)
    {
        if (options.AdminSession == true)
        {
            args.Add("/admin");
        }

        if (options.UseAllMonitors == true)
        {
            args.Add("/multimon");
        }

        if (options.FullScreen == true)
        {
            args.Add("/f");
        }
        else if (options.HasCustomResolution)
        {
            args.Add($"/w:{options.DesktopWidth!.Value}");
            args.Add($"/h:{options.DesktopHeight!.Value}");
        }
    }
}
