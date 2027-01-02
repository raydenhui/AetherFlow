using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace AetherFlow.Core.Web;

/// <summary>
/// Describes an active private IPv4 network interface eligible for the opt-in LAN remote server.
/// </summary>
public sealed record PrivateNetworkInterface(
    string Name,
    string Description,
    string Address,
    string Kind,
    bool IsPreferred);

/// <summary>
/// Discovers and validates RFC 1918 LAN and RFC 6598 VPN IPv4 addresses so the remote listener
/// never binds to wildcard, loopback, link-local, or public interfaces.
/// </summary>
public static class LanNetworkDiscovery
{
    private static readonly string[] VirtualSubstrings =
    [
        "vethernet",
        "docker",
        "virtualbox",
        "vbox",
        "hyper-v",
        "hyperv",
        "vmware",
        "vmnet",
        "veth",
        "virbr",
        "teredo",
        "isatap",
        "wintun",
        "tailscale",
        "zerotier",
        "wireguard"
    ];

    private static readonly string[] VirtualTokens =
    [
        "wsl",
        "tap",
        "tun",
        "br"
    ];

    /// <summary>
    /// Returns true only for IPv4 addresses in RFC 1918 (10/8, 172.16/12, 192.168/16)
    /// or RFC 6598 carrier-grade/VPN space (100.64/10).
    /// </summary>
    public static bool IsAllowedPrivateIpv4(IPAddress? ip)
        => TryClassifyPrivateIpv4(ip, out _);

    /// <summary>
    /// Returns active, non-loopback private IPv4 interfaces ranked with physical LAN adapters first.
    /// Fails open with an empty list if interface enumeration throws.
    /// </summary>
    public static IReadOnlyList<PrivateNetworkInterface> DiscoverPrivateInterfaces()
    {
        NetworkInterface[] adapters;
        try
        {
            adapters = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch
        {
            return [];
        }

        var candidates = new List<(string Name, string Description, NetworkInterfaceType Type, IPAddress Address)>();
        foreach (var adapter in adapters)
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            try
            {
                var props = adapter.GetIPProperties();
                foreach (var unicast in props.UnicastAddresses)
                {
                    if (IsAllowedPrivateIpv4(unicast.Address))
                    {
                        candidates.Add((
                            adapter.Name ?? string.Empty,
                            adapter.Description ?? string.Empty,
                            adapter.NetworkInterfaceType,
                            unicast.Address));
                    }
                }
            }
            catch
            {
                // Skip unreadable adapters without hiding healthy interfaces.
            }
        }

        return RankAndMarkPreferred(candidates);
    }

    /// <summary>
    /// Resolves either an explicit configured private IPv4 address or the preferred discovered interface.
    /// </summary>
    public static bool TryResolveBindAddress(
        string? configuredAddress,
        IReadOnlyList<PrivateNetworkInterface> available,
        out IPAddress? address,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(available);

        var trimmed = configuredAddress?.Trim() ?? string.Empty;
        if (trimmed.Length > 0)
        {
            if (!IPAddress.TryParse(trimmed, out var parsed))
            {
                address = null;
                error = $"Invalid bind address '{trimmed}'.";
                return false;
            }

            if (!IsAllowedPrivateIpv4(parsed))
            {
                address = null;
                error = $"Bind address '{parsed}' is not an allowed private LAN or VPN IPv4 address.";
                return false;
            }

            var canonical = parsed.ToString();
            var isAssigned = available.Any(item =>
                string.Equals(item.Address, canonical, StringComparison.OrdinalIgnoreCase) ||
                (IPAddress.TryParse(item.Address, out var candidate) && candidate.Equals(parsed)));
            if (!isAssigned)
            {
                address = null;
                error = $"Configured bind address '{canonical}' is not assigned to any active private interface.";
                return false;
            }

            address = parsed;
            error = null;
            return true;
        }

        var selected = available.FirstOrDefault(item => item.IsPreferred)
            ?? (available.Count > 0 ? available[0] : null);
        if (selected is null)
        {
            address = null;
            error = "No active private LAN or VPN IPv4 interface was found.";
            return false;
        }

        if (!IPAddress.TryParse(selected.Address, out var selectedIp) || !IsAllowedPrivateIpv4(selectedIp))
        {
            address = null;
            error = $"Discovered interface address '{selected.Address}' is not an allowed private IPv4 address.";
            return false;
        }

        address = selectedIp;
        error = null;
        return true;
    }

    internal static IReadOnlyList<PrivateNetworkInterface> RankAndMarkPreferred(
        IEnumerable<(string Name, string Description, NetworkInterfaceType Type, IPAddress Address)> candidates)
    {
        var ranked = new List<(PrivateNetworkInterface Entry, int Score)>();
        foreach (var (name, description, type, address) in candidates)
        {
            if (!TryClassifyPrivateIpv4(address, out var kind))
                continue;

            var score = ComputeRankScore(name, description, type, address, kind);
            ranked.Add((new PrivateNetworkInterface(name, description, address.ToString(), kind, IsPreferred: false), score));
        }

        if (ranked.Count == 0)
            return [];

        var deduplicated = ranked
            .GroupBy(item => item.Entry.Address, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderBy(item => item.Score)
                .ThenBy(item => item.Entry.Name, StringComparer.OrdinalIgnoreCase)
                .First())
            .OrderBy(item => item.Score)
            .ThenBy(item => item.Entry.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Entry.Address, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new List<PrivateNetworkInterface>(deduplicated.Count);
        for (var i = 0; i < deduplicated.Count; i++)
        {
            result.Add(i == 0
                ? deduplicated[i].Entry with { IsPreferred = true }
                : deduplicated[i].Entry);
        }

        return result;
    }

    private static bool TryClassifyPrivateIpv4(IPAddress? ip, out string kind)
    {
        kind = string.Empty;
        if (ip is null || ip.AddressFamily != AddressFamily.InterNetwork)
            return false;

        Span<byte> b = stackalloc byte[4];
        if (!ip.TryWriteBytes(b, out var written) || written != 4)
            return false;

        // Check raw octets so wildcard, loopback, link-local, multicast, broadcast, and public ranges all fail closed.
        if (b[0] == 10 ||
            (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
            (b[0] == 192 && b[1] == 168))
        {
            kind = "lan";
            return true;
        }

        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
        {
            kind = "vpn";
            return true;
        }

        return false;
    }

    private static int ComputeRankScore(
        string name,
        string description,
        NetworkInterfaceType type,
        IPAddress address,
        string kind)
    {
        var score = kind == "lan" ? 0 : 20;

        if (IsVirtualAdapter(name, description))
            score += 10;
        else if (!IsPrimaryPhysicalType(type))
            score += 5;

        if (kind == "lan")
        {
            Span<byte> b = stackalloc byte[4];
            if (address.TryWriteBytes(b, out var written) && written == 4)
            {
                if (b[0] == 10)
                    score += 1;
                else if (b[0] == 172)
                    score += 2;
            }
        }

        return score;
    }

    private static bool IsPrimaryPhysicalType(NetworkInterfaceType type)
        => type is NetworkInterfaceType.Wireless80211
            or NetworkInterfaceType.Ethernet
            or NetworkInterfaceType.GigabitEthernet
            or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.FastEthernetFx
            or NetworkInterfaceType.Ethernet3Megabit;

    private static bool IsVirtualAdapter(string name, string description)
        => ContainsVirtualMarker(name) || ContainsVirtualMarker(description);

    private static bool ContainsVirtualMarker(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        foreach (var marker in VirtualSubstrings)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // Tokenize short prefixes like tap/tun/wsl/br so ordinary words do not trigger false positives.
        var start = 0;
        while (start < text.Length)
        {
            while (start < text.Length && !char.IsAsciiLetter(text[start]))
                start++;
            var end = start;
            while (end < text.Length && char.IsAsciiLetter(text[end]))
                end++;

            if (end > start)
            {
                var token = text.AsSpan(start, end - start);
                foreach (var marker in VirtualTokens)
                {
                    if (token.Equals(marker, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            start = end;
        }

        return false;
    }
}
