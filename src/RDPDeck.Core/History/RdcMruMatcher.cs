using RDPDeck.Core.Validation;

namespace RDPDeck.Core.History;

/// <summary>
/// Performs strict, complete endpoint matching against Windows RDC MRU registry values.
/// Never uses substring/wildcard matching and never performs DNS lookups.
/// </summary>
public static class RdcMruMatcher
{
    public static bool TryParseMruValueName(string? valueName, out int index)
    {
        index = -1;
        if (string.IsNullOrWhiteSpace(valueName)
            || !valueName.StartsWith("MRU", StringComparison.OrdinalIgnoreCase)
            || valueName.Length <= 3)
        {
            return false;
        }

        var suffix = valueName[3..];
        foreach (var ch in suffix)
        {
            if (ch < '0' || ch > '9')
            {
                return false;
            }
        }

        return int.TryParse(suffix, out index) && index >= 0;
    }

    public static bool IsExactEndpointMatch(ParsedEndpoint targetEndpoint, string? candidateRawValue)
    {
        ArgumentNullException.ThrowIfNull(targetEndpoint);

        if (string.IsNullOrWhiteSpace(candidateRawValue))
        {
            return false;
        }

        var candidate = EndpointParser.TryParse(candidateRawValue);
        if (!candidate.IsValid || candidate.Endpoint is null)
        {
            return false;
        }

        // Exact normalized endpoint match:
        // - Hostnames: case-insensitive exact match (no DNS, no substrings)
        // - IPv4: exact dotted-quad match
        // - IPv6: canonical IPv6 textual match (no DNS)
        // - Port: exact effective port match (default 3389 vs explicit custom port)
        return string.Equals(targetEndpoint.NormalizedKey, candidate.Endpoint.NormalizedKey, StringComparison.Ordinal);
    }

    public static IReadOnlyList<RdcMruRegistryValue> FindMatches(
        IEnumerable<RdcMruRegistryValue> mruValues,
        ParsedEndpoint targetEndpoint)
    {
        ArgumentNullException.ThrowIfNull(mruValues);
        ArgumentNullException.ThrowIfNull(targetEndpoint);

        var matches = new List<RdcMruRegistryValue>();
        foreach (var entry in mruValues.OrderBy(v => v.MruIndex).ThenBy(v => v.ValueName, StringComparer.OrdinalIgnoreCase))
        {
            if (!TryParseMruValueName(entry.ValueName, out _))
            {
                continue;
            }

            if (IsExactEndpointMatch(targetEndpoint, entry.RawValue))
            {
                matches.Add(entry);
            }
        }

        return matches;
    }
}
