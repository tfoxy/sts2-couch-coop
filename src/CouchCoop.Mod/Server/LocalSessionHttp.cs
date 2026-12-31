using System.Globalization;
using System.Net;

namespace CouchCoop.Mod.Server;

internal static class LocalSessionHttp
{
    internal static bool Allows(IPAddress peer, string? authority)
    {
        if (peer.IsIPv4MappedToIPv6) peer = peer.MapToIPv4();
        return (IPAddress.IsLoopback(peer) || IsPrivate(peer)) && AllowsAuthority(authority, allowLocalName: true);
    }

    // Check the original spelling before any URI normalization can turn a name or
    // a nonstandard IPv4 spelling into an apparently local address.
    internal static bool AllowsAuthority(string? authority, bool allowLocalName = false)
    {
        if (string.IsNullOrEmpty(authority)) return false;
        var colon = authority.IndexOf(':');
        if (colon >= 0 && (!ushort.TryParse(authority.AsSpan(colon + 1), NumberStyles.None,
            CultureInfo.InvariantCulture, out var port) || port == 0)) return false;
        var host = colon < 0 ? authority : authority[..colon];
        if (!allowLocalName || !host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return IPAddress.TryParse(host, out var address) && address.ToString() == host
                && (address.Equals(IPAddress.Loopback) || IsPrivate(address));
        return host.Split('.').All(label => label.Length is > 0 and <= 63
            && char.IsAsciiLetterOrDigit(label[0]) && char.IsAsciiLetterOrDigit(label[^1])
            && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }

    private static bool IsPrivate(IPAddress address) => address.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or [169, 254, _, _];
}
