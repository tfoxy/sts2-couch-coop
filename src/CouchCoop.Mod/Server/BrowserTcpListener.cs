using System.Net;
using System.Net.Sockets;

namespace CouchCoop.Mod.Server;

/// <summary>Shared browser listener policy for the host, standalone server and direct seats.</summary>
internal static class BrowserTcpListener
{
    public static TcpListener Create(IPAddress bindAddress, int port)
    {
        var wildcard = bindAddress.Equals(IPAddress.Any) || bindAddress.Equals(IPAddress.IPv6Any);
        var address = bindAddress.Equals(IPAddress.Any) && Socket.OSSupportsIPv6
            ? IPAddress.IPv6Any : bindAddress;
        var listener = new TcpListener(address, port);
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            listener.Server.DualMode = wildcard;
        return listener;
    }
}
