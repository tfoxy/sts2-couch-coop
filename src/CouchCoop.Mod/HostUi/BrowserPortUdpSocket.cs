using System.Net;
using System.Net.Sockets;
using Microsoft.Win32.SafeHandles;
using CouchCoop.Mod.Server.LanRtc;
using CouchCoop.Mod.Server.SessionUdp;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.HostUi;

// Shares the TCP browser listener's numeric port. Discovery, STUN/DTLS and the session forwarder use the same UDP
// bind; a missing RTC sink simply drops RTC traffic. One blocking thread receives for the socket's whole life and
// sends need no receive lock.
//
// No async operation may ever be started on this socket. On Unix, .NET then keeps it registered with its socket
// engine for good, and every datagram sent or received, blocking calls included, also wakes the engine and a pool
// thread.
public sealed partial class BrowserPortUdpSocket : IAsyncDisposable
{
    // Failed receives in a row after which each further one waits, so that an error that stays does not spin.
    private const int FailuresBeforeDelay = 16;
    private static readonly TimeSpan FailureDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan ThreadEndWait = TimeSpan.FromSeconds(1);

    private readonly Func<ReadOnlyMemory<byte>, byte[]?> _discoveryReply;
    private readonly Action<string> _log;
    private readonly Socket? _socket;
    // Signalled to end the receive thread without closing the socket under its wait.
    private readonly UdpWake? _wake;
    private readonly Thread? _receiver;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IDisposable? _listening;
    private ILanRtcDatagramSink? _sink;
    private int _disposed;

    public BrowserPortUdpSocket(int listenPort, Func<ReadOnlyMemory<byte>, byte[]?> discoveryReply,
        Action<string>? log = null, IPAddress? listenAddress = null)
    {
        _discoveryReply = discoveryReply ?? throw new ArgumentNullException(nameof(discoveryReply));
        _log = log ?? CouchCoopLog.Stderr;
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            // Set BOTH reuse options BEFORE bind: BSD requires SO_REUSEPORT for a duplicate wildcard bind.
            // Reuse permits fast restarts and UDP/TCP occupancy disagreements; it delivers to one socket,
            // not every socket. Co-located hosts still rely on UDP following TCP's port-walk choice.
            socket.ExclusiveAddressUse = false;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            SocketReusePort.TryEnable(socket, "host-discovery", _log);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            socket.Bind(new IPEndPoint(listenAddress ?? IPAddress.Any, listenPort));
            SessionUdpSockets.IgnoreUnreachable(socket);
            _wake = new UdpWake();
            _socket = socket;
            Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        }
        catch (SocketException exception)
        {
            socket.Dispose();
            _log($"host-ui diagnostic code={HostDiscoveryResponder.UnavailableCode} detail={exception.SocketErrorCode}");
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        if (_socket is null) return;
        _receiver = new Thread(Receive) { IsBackground = true, Name = "couchcoop-udp-receive" };
        _receiver.Start();
        _listening = BrowserPortUdpListeners.Publish(this);
    }

    public int Port { get; }
    public bool IsListening => _socket is not null && Volatile.Read(ref _disposed) == 0;

    internal SafeSocketHandle? SocketHandle => _socket?.SafeHandle;

    /// <summary>The receive thread and the forwarder's flow threads, those still running.</summary>
    internal IReadOnlyList<Thread> Threads
    {
        get
        {
            IReadOnlyList<Thread> flows = Forwarder?.FlowThreads ?? [];
            return _receiver is { IsAlive: true } ? [_receiver, .. flows] : flows;
        }
    }

    // Replacing a sink is atomic. Unregister only removes that registration, never a newer replacement.
    // A callback already in progress may finish after unregister returns.
    public void RegisterSink(ILanRtcDatagramSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        Interlocked.Exchange(ref _sink, sink);
    }

    public void UnregisterSink(ILanRtcDatagramSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        Interlocked.CompareExchange(ref _sink, null, sink);
    }

    // Safe to call from the RTC thread, including concurrently with receive. Socket errors are the caller's
    // to handle; no lock or queued send on the receive thread can delay the next incoming datagram.
    public void SendTo(IPEndPoint destination, ReadOnlySpan<byte> datagram)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_socket is null) throw new InvalidOperationException("The browser-port UDP socket is unavailable.");
        _socket.SendTo(datagram, SocketFlags.None, destination);
    }

    private void Receive()
    {
        var socket = _socket!;
        var wake = _wake!.Socket;
        var buffer = new byte[65535];
        var source = new SocketAddress(AddressFamily.InterNetwork);
        var waiting = new List<Socket>(2);
        var failures = 0;
        while (Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                waiting.Clear();
                waiting.Add(socket);
                waiting.Add(wake);
                Socket.Select(waiting, null, null, -1);
                // Only disposal signals it.
                if (waiting.Contains(wake)) break;
                ReceiveOne(socket, buffer, source);
                failures = 0;
            }
            // An exception that leaves a thread ends the game's process.
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                if (Volatile.Read(ref _disposed) != 0) break;
                if (failures < FailuresBeforeDelay)
                {
                    failures++;
                    // A single socket error is usually transient, and not worth a line.
                    if (failures == 1 && exception is not SocketException)
                        Diagnose("browser-port-udp-datagram-failed", exception);
                    if (failures == FailuresBeforeDelay) Diagnose("browser-port-udp-receive-failing", exception);
                }

                if (failures == FailuresBeforeDelay) Thread.Sleep(FailureDelay);
            }
        }
    }

    private void ReceiveOne(Socket socket, byte[] buffer, SocketAddress source)
    {
        var sink = Volatile.Read(ref _sink);
        var forwarder = Forwarder;
        var length = 0;
        // Only the RTC sink needs the datagram's destination address. Reading that allocates, so while there is a
        // forwarder the datagram is left in the socket until it is known to belong to no flow.
        if (sink is null || forwarder is not null)
        {
            length = socket.ReceiveFrom(buffer, sink is null ? SocketFlags.None : SocketFlags.Peek, source);
            if (forwarder is not null)
            {
                // A datagram that fails to forward is taken from the socket too, or it would come back for ever.
                var forwarded = true;
                try
                {
                    forwarded = forwarder.TryForward(source, buffer.AsSpan(0, length));
                }
                finally
                {
                    if (forwarded && sink is not null) socket.ReceiveFrom(buffer, SocketFlags.None, source);
                }

                if (forwarded) return;
            }
        }

        IPEndPoint remote;
        var localDestination = IPAddress.Any;
        if (sink is null)
        {
            remote = (IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(source);
        }
        else
        {
            var flags = SocketFlags.None;
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            length = socket.ReceiveMessageFrom(buffer, 0, buffer.Length, ref flags, ref from, out var packet);
            remote = (IPEndPoint)from;
            localDestination = packet.Address;
        }

        if (length == 0) return;
        if (Dispatch(buffer.AsMemory(0, length), remote, localDestination, sink) is not { } reply) return;
        try
        {
            socket.SendTo(reply, SocketFlags.None, remote);
        }
        catch (SocketException)
        {
            // Best-effort unicast reply; a failed send to one prober never affects the others.
        }
    }

    // Discovery and RTC. Returns the discovery reply to send, if any.
    private byte[]? Dispatch(ReadOnlyMemory<byte> datagram, IPEndPoint remote, IPAddress localDestination,
        ILanRtcDatagramSink? sink)
    {
        var first = datagram.Span[0];
        if (first == 0x7B)
        {
            try
            {
                return _discoveryReply(datagram);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                Diagnose("browser-port-udp-reply-failed", exception);
                return null;
            }
        }

        if ((first <= 3 || first is >= 20 and <= 63) && IsRtcSource(remote.Address))
        {
            try
            {
                sink?.ReceiveDatagram(remote, localDestination, datagram.Span);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                // A pluggable sink must not take down discovery or the rest of the receive thread.
                Diagnose("browser-port-udp-sink-failed", exception);
            }
        }

        return null;
    }

    // For the receive thread, which no exception may leave, a log's included.
    private void Diagnose(string code, Exception exception)
    {
        try
        {
            _log($"host-ui diagnostic code={code} detail={exception.GetType().Name}");
        }
        catch (Exception failure) when (failure is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
        }
    }

    internal static bool IsRtcSource(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address)
            || address.Equals(IPAddress.Any)) return false;
        var first = address.GetAddressBytes()[0];
        return first is < 224 or > 239;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            await _closed.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            _listening?.Dispose();
            // The flow threads and the receive thread end before the socket they use is closed.
            CloseForwarding(ThreadEndWait);
            _wake?.Signal();
            var ended = _receiver?.Join(ThreadEndWait) ?? true;
            // Closing the socket also ends a receive or send that the thread is blocked in.
            _socket?.Dispose();
            if (!ended) _receiver!.Join(ThreadEndWait);
            _wake?.Dispose();
        }
        finally
        {
            _closed.SetResult();
        }
    }
}
