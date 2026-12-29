using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace CouchCoop.Mod.HostUi;

public sealed record LanAddressCandidate(
    string InterfaceName,
    NetworkInterfaceType InterfaceType,
    OperationalStatus Status,
    bool IsLoopbackInterface,
    IPAddress Address,
    PrefixOrigin PrefixOrigin,
    bool HasIpv4Gateway,
    VirtualAdapterSignal Virtual = VirtualAdapterSignal.None,
    int? Score = null);

// Why an adapter counts as virtual (a VPN tunnel, a VM host-only network, a bridge), if it does. Windows reports
// most of these as NetworkInterfaceType.Ethernet, so without this a VPN outranks the wifi a phone is actually on.
public enum VirtualAdapterSignal
{
    None,
    // The OS says so: Windows interface flags (no hardware interface, no connector or no physical medium), or no
    // Linux device node.
    OsFlags,
    // The adapter's description names it ("ZeroTier Virtual Port", "Radmin VPN Ethernet Adapter").
    Description,
}

public static class LanAddressFacts
{
    // Keeps the pre-existing filters: interface must be Up and must not be loopback. Only IPv4 is advertised — the
    // join URL, the QR and the discovery reply are all IPv4-shaped today.
    public static bool IsEligible(LanAddressCandidate candidate)
        => candidate is not null
            && candidate.Status == OperationalStatus.Up
            && !candidate.IsLoopbackInterface
            && candidate.InterfaceType != NetworkInterfaceType.Loopback
            && candidate.Address is not null
            && candidate.Address.AddressFamily == AddressFamily.InterNetwork
            && !IPAddress.IsLoopback(candidate.Address)
            && !IPAddress.Any.Equals(candidate.Address);

    // A virtual adapter is shown as "other" whatever type it reports.
    public static int TierOf(LanAddressCandidate candidate)
        => candidate.Virtual == VirtualAdapterSignal.None ? TypeTier(candidate.InterfaceType) : 0;

    public static int TypeTier(NetworkInterfaceType type) => type switch
    {
        NetworkInterfaceType.Ethernet
            or NetworkInterfaceType.Ethernet3Megabit
            or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.FastEthernetFx
            or NetworkInterfaceType.GigabitEthernet => 2,
        NetworkInterfaceType.Wireless80211 => 1,
        _ => 0,
    };

    // Ranges marked penalised in the address selection log.
    //   100.64.0.0/10  CGNAT — the range mesh-VPN tunnels hand out.
    //   169.254.0.0/16 APIPA — a link-local self-assignment, i.e. DHCP failed.
    //   172.17.0.0/16  the default Docker bridge.
    private static bool IsPenalisedRange(IPAddress address)
    {
        Span<byte> octets = stackalloc byte[4];
        if (!address.TryWriteBytes(octets, out var written) || written != 4)
        {
            return true;
        }

        return (octets[0] == 100 && octets[1] >= 64 && octets[1] <= 127)
            || (octets[0] == 169 && octets[1] == 254)
            || (octets[0] == 172 && octets[1] == 17);
    }

    // RFC1918 private address space.
    internal static bool IsRfc1918(IPAddress address)
    {
        Span<byte> octets = stackalloc byte[4];
        if (!address.TryWriteBytes(octets, out var written) || written != 4)
        {
            return false;
        }

        return octets[0] == 10
            || (octets[0] == 172 && octets[1] >= 16 && octets[1] <= 31)
            || (octets[0] == 192 && octets[1] == 168);
    }

    // One-line description used for the address-selection log of the whole ranked list. When a user reports "it shows the
    // wrong IP", this log is the evidence: it names every candidate and why it lost.
    public static string Describe(LanAddressCandidate candidate)
        => $"{candidate.Address} if={candidate.InterfaceName} type={candidate.InterfaceType} "
            + $"score={candidate.Score ?? 0} gw={(candidate.HasIpv4Gateway ? 1 : 0)} tier={TierOf(candidate)} "
            + $"range={(IsPenalisedRange(candidate.Address) ? "penalised" : IsRfc1918(candidate.Address) ? "rfc1918" : "public")} "
            + $"origin={candidate.PrefixOrigin} "
            + $"virtual={candidate.Virtual switch { VirtualAdapterSignal.OsFlags => "os", VirtualAdapterSignal.Description => "desc", _ => "0" }}";
}
