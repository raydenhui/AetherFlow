using System.Net;
using System.Net.NetworkInformation;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Web;

namespace AetherFlow.Tests;

public sealed class LanNetworkDiscoveryTests
{
    [Theory]
    [InlineData(10, 0, 0, 1)]
    [InlineData(10, 255, 255, 254)]
    [InlineData(172, 16, 0, 1)]
    [InlineData(172, 24, 12, 34)]
    [InlineData(172, 31, 255, 254)]
    [InlineData(192, 168, 0, 1)]
    [InlineData(192, 168, 255, 254)]
    [InlineData(100, 64, 0, 1)]
    [InlineData(100, 100, 50, 25)]
    [InlineData(100, 127, 255, 254)]
    public void IsAllowedPrivateIpv4_AcceptsRfc1918AndRfc6598Addresses(byte a, byte b, byte c, byte d)
    {
        var ip = new IPAddress([a, b, c, d]);
        Assert.True(LanNetworkDiscovery.IsAllowedPrivateIpv4(ip));
    }

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(127, 0, 0, 1)]
    [InlineData(127, 255, 255, 254)]
    [InlineData(169, 254, 0, 1)]
    [InlineData(169, 254, 255, 254)]
    [InlineData(172, 15, 255, 255)]
    [InlineData(172, 32, 0, 1)]
    [InlineData(100, 63, 255, 255)]
    [InlineData(100, 128, 0, 1)]
    [InlineData(192, 167, 1, 1)]
    [InlineData(192, 169, 1, 1)]
    [InlineData(224, 0, 0, 1)]
    [InlineData(239, 255, 255, 255)]
    [InlineData(255, 255, 255, 255)]
    [InlineData(1, 1, 1, 1)]
    [InlineData(8, 8, 8, 8)]
    public void IsAllowedPrivateIpv4_RejectsWildcardLoopbackApipaMulticastBroadcastAndPublic(byte a, byte b, byte c, byte d)
    {
        var ip = new IPAddress([a, b, c, d]);
        Assert.False(LanNetworkDiscovery.IsAllowedPrivateIpv4(ip));
    }

    [Fact]
    public void IsAllowedPrivateIpv4_RejectsNullAndIpv6()
    {
        Assert.False(LanNetworkDiscovery.IsAllowedPrivateIpv4(null));
        Assert.False(LanNetworkDiscovery.IsAllowedPrivateIpv4(IPAddress.IPv6Loopback));
        Assert.False(LanNetworkDiscovery.IsAllowedPrivateIpv4(IPAddress.IPv6Any));
        Assert.False(LanNetworkDiscovery.IsAllowedPrivateIpv4(IPAddress.Parse("fe80::1")));
        Assert.False(LanNetworkDiscovery.IsAllowedPrivateIpv4(IPAddress.Parse("fd00::1")));
        Assert.False(LanNetworkDiscovery.IsAllowedPrivateIpv4(new IPAddress([192, 168, 1, 5]).MapToIPv6()));
    }

    [Fact]
    public void RankAndMarkPreferred_PrefersPhysicalLanOverVirtualAdaptersAndVpn()
    {
        var candidates = new (string Name, string Description, NetworkInterfaceType Type, IPAddress Address)[]
        {
            ("tailscale0", "Tailscale Tunnel", NetworkInterfaceType.Tunnel, new IPAddress([100, 64, 1, 2])),
            ("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", NetworkInterfaceType.Ethernet, new IPAddress([172, 24, 80, 1])),
            ("docker0", "Docker Bridge", NetworkInterfaceType.Ethernet, new IPAddress([172, 17, 0, 1])),
            ("vboxnet0", "VirtualBox Host-Only Ethernet Adapter", NetworkInterfaceType.Ethernet, new IPAddress([192, 168, 56, 1])),
            ("vmnet8", "VMware Network Adapter VMnet8", NetworkInterfaceType.Ethernet, new IPAddress([192, 168, 159, 1])),
            ("tap0", "TAP-Windows Adapter V9", NetworkInterfaceType.Ethernet, new IPAddress([10, 8, 0, 2])),
            ("tun0", "OpenVPN TUN", NetworkInterfaceType.Tunnel, new IPAddress([10, 9, 0, 2])),
            ("veth9abc", "Container veth", NetworkInterfaceType.Ethernet, new IPAddress([172, 18, 0, 2])),
            ("Wi-Fi", "Intel Wi-Fi 6E AX211", NetworkInterfaceType.Wireless80211, new IPAddress([192, 168, 1, 42])),
            ("eth-pub", "Public NIC", NetworkInterfaceType.Ethernet, new IPAddress([8, 8, 4, 4])),
            ("lo", "Loopback", NetworkInterfaceType.Loopback, new IPAddress([127, 0, 0, 1]))
        };

        var ranked = LanNetworkDiscovery.RankAndMarkPreferred(candidates);

        Assert.Equal(9, ranked.Count);
        Assert.Equal("Wi-Fi", ranked[0].Name);
        Assert.Equal("192.168.1.42", ranked[0].Address);
        Assert.Equal("lan", ranked[0].Kind);
        Assert.True(ranked[0].IsPreferred);
        Assert.Equal(1, ranked.Count(r => r.IsPreferred));

        var vpn = Assert.Single(ranked, r => r.Name == "tailscale0");
        Assert.Equal("vpn", vpn.Kind);
        Assert.False(vpn.IsPreferred);
        Assert.Equal("tailscale0", ranked[^1].Name);
    }

    [Fact]
    public void RankAndMarkPreferred_MarksSinglePreferredWhenOnlyVpnExists()
    {
        var candidates = new (string Name, string Description, NetworkInterfaceType Type, IPAddress Address)[]
        {
            ("tailscale0", "Tailscale", NetworkInterfaceType.Tunnel, new IPAddress([100, 100, 1, 5]))
        };

        var ranked = LanNetworkDiscovery.RankAndMarkPreferred(candidates);
        var single = Assert.Single(ranked);
        Assert.Equal("vpn", single.Kind);
        Assert.True(single.IsPreferred);
    }

    [Fact]
    public void TryResolveBindAddress_SelectsPreferredOrValidatesExplicitAddress()
    {
        var available = new List<PrivateNetworkInterface>
        {
            new("Wi-Fi", "Intel Wi-Fi", "192.168.1.42", "lan", IsPreferred: true),
            new("tailscale0", "Tailscale", "100.64.5.6", "vpn", IsPreferred: false)
        };

        Assert.True(LanNetworkDiscovery.TryResolveBindAddress("", available, out var autoIp, out var autoErr));
        Assert.Equal(new IPAddress([192, 168, 1, 42]), autoIp);
        Assert.Null(autoErr);

        Assert.True(LanNetworkDiscovery.TryResolveBindAddress(" 100.64.5.6 ", available, out var vpnIp, out var vpnErr));
        Assert.Equal(new IPAddress([100, 64, 5, 6]), vpnIp);
        Assert.Null(vpnErr);

        Assert.False(LanNetworkDiscovery.TryResolveBindAddress("192.168.1.99", available, out var missingIp, out var missingErr));
        Assert.Null(missingIp);
        Assert.False(string.IsNullOrWhiteSpace(missingErr));

        Assert.False(LanNetworkDiscovery.TryResolveBindAddress("8.8.8.8", available, out var pubIp, out var pubErr));
        Assert.Null(pubIp);
        Assert.False(string.IsNullOrWhiteSpace(pubErr));

        Assert.False(LanNetworkDiscovery.TryResolveBindAddress(new IPAddress([0, 0, 0, 0]).ToString(), available, out var anyIp, out var anyErr));
        Assert.Null(anyIp);
        Assert.False(string.IsNullOrWhiteSpace(anyErr));

        Assert.False(LanNetworkDiscovery.TryResolveBindAddress("not-an-ip", available, out var badIp, out var badErr));
        Assert.Null(badIp);
        Assert.False(string.IsNullOrWhiteSpace(badErr));

        Assert.False(LanNetworkDiscovery.TryResolveBindAddress(null, [], out var emptyIp, out var emptyErr));
        Assert.Null(emptyIp);
        Assert.False(string.IsNullOrWhiteSpace(emptyErr));
    }

    [Fact]
    public void DiscoverPrivateInterfaces_ReturnsOnlyAllowedPrivateIpv4()
    {
        var interfaces = LanNetworkDiscovery.DiscoverPrivateInterfaces();

        Assert.True(interfaces.Count(i => i.IsPreferred) <= 1);
        foreach (var item in interfaces)
        {
            Assert.True(IPAddress.TryParse(item.Address, out var ip));
            Assert.True(LanNetworkDiscovery.IsAllowedPrivateIpv4(ip));
            Assert.True(item.Kind is "lan" or "vpn");
        }
    }

    [Fact]
    public void PluginSettingsNormalize_HandlesLanRemoteSettingsAndPortCollision()
    {
        var defaults = PluginSettingsSnapshot.Default;
        Assert.False(defaults.LanRemoteEnabled);
        Assert.Equal(string.Empty, defaults.LanRemoteBindAddress);
        Assert.Equal(PluginSettingsSnapshot.DefaultLanRemotePort, defaults.LanRemotePort);
        Assert.True(defaults.LanRemoteAllowTriggerArming);
        Assert.True(defaults.LanRemoteAllowDebugStep);
        Assert.True(defaults.LanRemotePersistPairedDevices);

        var trimmed = PluginSettingsSnapshot.Normalize(defaults with
        {
            LanRemoteBindAddress = " 192.168.1.25 ",
            LanRemotePort = 0
        });
        Assert.Equal("192.168.1.25", trimmed.LanRemoteBindAddress);
        Assert.Equal(PluginSettingsSnapshot.DefaultLanRemotePort, trimmed.LanRemotePort);

        var rejectedBind = PluginSettingsSnapshot.Normalize(defaults with
        {
            LanRemoteBindAddress = "8.8.8.8"
        });
        Assert.Equal(string.Empty, rejectedBind.LanRemoteBindAddress);

        var rejectedWildcard = PluginSettingsSnapshot.Normalize(defaults with
        {
            LanRemoteBindAddress = new IPAddress([0, 0, 0, 0]).ToString()
        });
        Assert.Equal(string.Empty, rejectedWildcard.LanRemoteBindAddress);

        var collided = PluginSettingsSnapshot.Normalize(defaults with
        {
            WebServerPort = 40000,
            LanRemotePort = 40000
        });
        Assert.Equal(40001, collided.LanRemotePort);

        var collidedMax = PluginSettingsSnapshot.Normalize(defaults with
        {
            WebServerPort = PluginSettingsSnapshot.MaxWebServerPort,
            LanRemotePort = PluginSettingsSnapshot.MaxWebServerPort
        });
        Assert.Equal(PluginSettingsSnapshot.MaxWebServerPort - 1, collidedMax.LanRemotePort);

        var updated = new PluginSettingsUpdate
        {
            LanRemoteEnabled = true,
            LanRemoteBindAddress = "10.0.0.5",
            LanRemotePort = 39000,
            LanRemoteAllowTriggerArming = false,
            LanRemoteAllowDebugStep = false,
            LanRemotePersistPairedDevices = false
        }.ApplyTo(defaults);

        Assert.True(updated.LanRemoteEnabled);
        Assert.Equal("10.0.0.5", updated.LanRemoteBindAddress);
        Assert.Equal(39000, updated.LanRemotePort);
        Assert.False(updated.LanRemoteAllowTriggerArming);
        Assert.False(updated.LanRemoteAllowDebugStep);
        Assert.False(updated.LanRemotePersistPairedDevices);
    }
}
