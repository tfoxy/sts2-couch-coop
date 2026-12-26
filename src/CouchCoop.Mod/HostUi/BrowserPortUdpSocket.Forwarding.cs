using CouchCoop.Mod.Server.SessionUdp;

namespace CouchCoop.Mod.HostUi;

// Forwarding session clients to their seats. The receive thread offers each datagram to the forwarder before
// discovery and RTC, and a known flow's datagram costs no allocation.
public sealed partial class BrowserPortUdpSocket
{
    // Guards the forwarder's creation against disposal.
    private readonly Lock _forwardingGate = new();
    private SessionUdpForwarder? _forwarder;

    internal TimeSpan FlowIdleLimit { get; init; } = SessionUdpForwarder.DefaultFlowIdleLimit;

    /// <summary>Where entries are added; null until forwarding has been started.</summary>
    public SessionUdpForwarder? Forwarder => Volatile.Read(ref _forwarder);

    /// <summary>Let <see cref="Forwarder"/> take entries.</summary>
    public void StartForwarding()
    {
        lock (_forwardingGate)
        {
            if (_socket is null || Volatile.Read(ref _disposed) != 0) return;
            if (_forwarder is null)
            {
                SessionUdpSockets.Prepare(_socket);
                Volatile.Write(ref _forwarder, new SessionUdpForwarder(_socket, _log, FlowIdleLimit));
            }

            _forwarder.Start();
        }
    }

    /// <summary>
    /// Refuse new entries at once. Entries that exist keep forwarding, first datagrams included, until they are
    /// removed.
    /// </summary>
    public void StopForwarding() => Forwarder?.Stop();

    private void CloseForwarding(TimeSpan wait)
    {
        SessionUdpForwarder? forwarder;
        lock (_forwardingGate) forwarder = _forwarder;
        forwarder?.Close(wait);
    }
}
