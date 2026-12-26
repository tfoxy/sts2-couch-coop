using System.Globalization;
using CouchCoop.Mod.Localization;

namespace CouchCoop.Mod.HostUi;

/// <summary>Which sentence the QR dialog's one notice line carries.</summary>
internal static class QrNoticeLine
{
    /// <summary>
    /// A transport problem first, then the extra ports players need to reach, then the hint for an empty device
    /// list. Null leaves the line empty.
    /// </summary>
    internal static CouchCoopText? Choose(CouchCoopText? transport, (int First, int Last)? seatUdpPorts, bool anyDevice)
    {
        if (!string.IsNullOrWhiteSpace(transport?.Resolve())) return transport;
        if (seatUdpPorts is { } ports)
            return CouchCoopText.Create("couchcoop_qr_seat_udp_ports",
                ("first", CouchCoopTextArgument.Value(ports.First.ToString(CultureInfo.InvariantCulture))),
                ("last", CouchCoopTextArgument.Value(ports.Last.ToString(CultureInfo.InvariantCulture))));
        if (anyDevice) return null;
        return CouchCoopText.Create("couchcoop_connection_empty");
    }
}
