using System.Collections.Concurrent;
using CouchCoop.Mod.HostUi;

namespace CouchCoop.Mod.Server.SessionUdp;

/// <summary>
/// The ports on which the host's browser-port UDP socket listens, and what forwards on them. The hot-reload
/// assembly does not compile this folder, so a replaced browser server still reads the host's own registrations.
/// </summary>
public static class BrowserPortUdpListeners
{
    private static readonly ConcurrentDictionary<int, Registration> Active = new();

    public static bool Listens(int port) => Active.ContainsKey(port);

    /// <summary>The forwarder of the socket listening on this port; null while it has none.</summary>
    public static SessionUdpForwarder? ForwarderFor(int port)
        => Active.TryGetValue(port, out var listening) ? listening.Socket.Forwarder : null;

    /// <summary>Publish a listening socket. Disposing removes this registration, never a later one.</summary>
    internal static IDisposable Publish(BrowserPortUdpSocket socket)
    {
        var registration = new Registration(socket.Port, socket);
        Active[socket.Port] = registration;
        return registration;
    }

    private sealed class Registration(int port, BrowserPortUdpSocket socket) : IDisposable
    {
        public BrowserPortUdpSocket Socket { get; } = socket;
        public void Dispose() => ((ICollection<KeyValuePair<int, Registration>>)Active).Remove(new(port, this));
    }
}
