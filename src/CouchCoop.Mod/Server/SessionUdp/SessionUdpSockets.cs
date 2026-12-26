using System.Net;
using System.Net.Sockets;

namespace CouchCoop.Mod.Server.SessionUdp;

internal static class SessionUdpSockets
{
    private const int BufferBytes = 4 * 1024 * 1024;
    private const int SioUdpConnReset = unchecked((int)0x9800000C);

    /// <summary>Ask for large buffers, and <see cref="IgnoreUnreachable"/>.</summary>
    internal static void Prepare(Socket socket)
    {
        // A system may refuse either; its default then stands.
        try { socket.ReceiveBufferSize = BufferBytes; } catch (SocketException) { }
        try { socket.SendBufferSize = BufferBytes; } catch (SocketException) { }
        IgnoreUnreachable(socket);
    }

    /// <summary>
    /// On Windows, keep a "port unreachable" that answers an earlier send from failing a later receive; that is the
    /// one platform-specific setting a UDP socket here needs.
    /// </summary>
    internal static void IgnoreUnreachable(Socket socket)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null); } catch (SocketException) { }
    }
}

/// <summary>
/// A loopback socket connected to itself. A thread that waits on it beside another socket can be woken without
/// closing that socket, which not every system allows under a blocked receive.
/// </summary>
internal sealed class UdpWake : IDisposable
{
    private static readonly byte[] Datagram = [1];
    private readonly byte[] _received = new byte[1];

    public UdpWake()
    {
        Socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            Socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            Socket.Connect(Socket.LocalEndPoint!);
            Socket.Blocking = false;
        }
        catch
        {
            Socket.Dispose();
            throw;
        }
    }

    public Socket Socket { get; }

    /// <summary>Make <see cref="Socket"/> readable until <see cref="Clear"/>. Does nothing once disposed.</summary>
    public void Signal()
    {
        try { Socket.Send(Datagram, SocketFlags.None, out _); }
        catch (ObjectDisposedException) { }
    }

    public void Clear()
    {
        SocketError error;
        do Socket.Receive(_received, SocketFlags.None, out error);
        while (error == SocketError.Success);
    }

    public void Dispose() => Socket.Dispose();
}
