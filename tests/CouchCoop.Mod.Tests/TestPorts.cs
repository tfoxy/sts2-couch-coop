using System.Net;
using System.Net.Sockets;

// Ports for tests that must not depend on a fixed number another process (a running game, a parallel lane) may
// hold. The OS picks a free ephemeral port, the probe listener releases it, and the caller binds it next; the
// window between the two is the usual ephemeral-port race and far smaller than a fixed port's.
internal static class TestPorts
{
    /// <summary>
    /// A currently free TCP port on <paramref name="address"/> (loopback by default). Pass
    /// <see cref="IPAddress.Any"/> when the code under test checks the port on every interface.
    /// </summary>
    public static int ReserveEphemeralPort(IPAddress? address = null)
    {
        var listener = new TcpListener(address ?? IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}
