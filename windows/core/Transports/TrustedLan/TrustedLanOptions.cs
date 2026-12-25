using System.Net;

namespace FT.Windows.Core.Transports.TrustedLan;

public sealed class TrustedLanOptions
{
    public const int DefaultDiscoveryPort = 49735;
    public const string DefaultMulticastAddress = "239.255.77.77";

    public int DiscoveryPort { get; init; } = DefaultDiscoveryPort;
    public string MulticastAddress { get; init; } = DefaultMulticastAddress;
    public IPAddress BindAddress { get; init; } = IPAddress.Any;
    public bool SkipFirewallCheck { get; init; }
    public bool SkipWifiTrustCheck { get; init; }
    public bool UseLoopbackDiscovery { get; init; }
    public IReadOnlyList<int> LoopbackDiscoveryPorts { get; init; } = [];
    public TimeSpan PairConfirmationTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan IgnoreDuration { get; init; } = TimeSpan.FromSeconds(30);
}
