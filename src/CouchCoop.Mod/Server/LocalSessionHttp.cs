using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using CouchCoop.Mod.HostUi;

namespace CouchCoop.Mod.Server;

internal static class LocalSessionHttp
{
    // local is the address the accepted TCP connection arrived at. It stands for "an address this PC has"
    // without an adapter list or a name lookup, so it stays right when a VPN starts or stops during the game.
    // Null (a seat's pipe, the data channel) admits only a home device using a home form.
    internal static bool Allows(IPAddress peer, string? authority, IPAddress? local)
    {
        if (peer.IsIPv4MappedToIPv6) peer = peer.MapToIPv4();
        var home = IPAddress.IsLoopback(peer) || IsPrivate(peer);
        if (local is null) return home && AllowsAuthority(authority, allowLocalName: true);
        if (local.IsIPv4MappedToIPv6) local = local.MapToIPv4();
        // Any other device must have arrived at a public or VPN address itself: a router's forwarding to a
        // private address stays refused, whatever the request says about itself.
        if (!home && (local.AddressFamily != AddressFamily.InterNetwork
            || IPAddress.IsLoopback(local) || IsPrivate(local))) return false;
        if (!TryReadHost(authority, out var host)) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return IPAddress.IsLoopback(local);
        // The text is compared as sent, and an IPv6 address never matches: its literal is refused above.
        return host == local.ToString() || IsMachineName(host, Environment.MachineName)
            || home && AllowsAuthority(authority, allowLocalName: true);
    }

    // The whole name, as the system gives it or as its .local name spells it.
    internal static bool IsMachineName(string host, string machineName)
        => host.Equals(machineName, StringComparison.OrdinalIgnoreCase)
            || QrHostOptions.ToMdnsHostName(machineName) is { } mdns
            && host.Equals(mdns[..^".local".Length], StringComparison.OrdinalIgnoreCase);

    // Check the original spelling before any URI normalization can turn a name or
    // a nonstandard IPv4 spelling into an apparently local address.
    internal static bool AllowsAuthority(string? authority, bool allowLocalName = false)
    {
        if (!TryReadHost(authority, out var host)) return false;
        if (!allowLocalName || !host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return IPAddress.TryParse(host, out var address) && address.ToString() == host
                && (address.Equals(IPAddress.Loopback) || IsPrivate(address));
        return host.Split('.').All(label => label.Length is > 0 and <= 63
            && char.IsAsciiLetterOrDigit(label[0]) && char.IsAsciiLetterOrDigit(label[^1])
            && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }

    // `host` or `host:port`. A second colon, as in an IPv6 literal, fails the port.
    private static bool TryReadHost(string? authority, [NotNullWhen(true)] out string? host)
    {
        host = null;
        if (string.IsNullOrEmpty(authority)) return false;
        var colon = authority.IndexOf(':');
        if (colon >= 0 && (!ushort.TryParse(authority.AsSpan(colon + 1), NumberStyles.None,
            CultureInfo.InvariantCulture, out var port) || port == 0)) return false;
        host = colon < 0 ? authority : authority[..colon];
        return true;
    }

    private static bool IsPrivate(IPAddress address) => address.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or [169, 254, _, _];
}
