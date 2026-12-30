using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace CouchCoop.Mod.Server.SessionUdp;

/// <summary>
/// Forwards a session client's QUIC datagrams from the host's browser-port UDP socket to its seat's loopback port,
/// and the seat's datagrams back. An entry admits one client address to one seat port under a connection ID prefix;
/// each source port that client opens with is a flow, with its own loopback socket and return thread.
/// </summary>
/// <remarks>
/// The datagrams are encrypted end to end and pass unchanged. A known flow's datagram is carried on either path
/// without an await or an allocation.
/// </remarks>
public sealed class SessionUdpForwarder
{
    internal const int PrefixLength = 16;
    internal const int FlowsPerEntry = 4;
    internal static readonly TimeSpan DefaultFlowIdleLimit = TimeSpan.FromSeconds(60);
    // How long a removed entry's flows go on: the client's QUIC close can still be on its way when its control
    // connection ends, and a seat that never hears it keeps the connection until its own idle timeout.
    internal static readonly TimeSpan FlowLinger = TimeSpan.FromSeconds(2);
    private const int MinimumInitialLength = 1200;
    private const int ConnectionIdLength = 20;

    private static readonly IPEndPoint AnyClient = new(IPAddress.Any, 0);

    // Guards everything below, each entry's flows, and the sends to and disposal of the flow sockets.
    private readonly Lock _gate = new();
    private readonly Dictionary<UInt128, Entry> _entries = [];
    private readonly Dictionary<SocketAddress, Flow> _flows = [];
    private readonly HashSet<Thread> _flowThreads = [];
    private readonly Socket _shared;
    private readonly Action<string> _log;
    private readonly TimeSpan _flowIdleLimit;
    private bool _accepting;

    /// <param name="shared">The socket the clients send to, and get their answers from.</param>
    internal SessionUdpForwarder(Socket shared, Action<string> log, TimeSpan flowIdleLimit)
    {
        _shared = shared;
        _log = log;
        _flowIdleLimit = flowIdleLimit;
    }

    internal IReadOnlyList<Thread> FlowThreads
    {
        get { lock (_gate) return [.. _flowThreads]; }
    }

    /// <summary>
    /// Admit <paramref name="client"/> to the seat listening on loopback <paramref name="targetPort"/>, for first
    /// datagrams whose connection ID starts with <paramref name="prefix"/>. An entry with the same prefix is
    /// replaced, and its flows end at once. Dispose the result to remove this entry: it opens no further flow, and
    /// those it has end after <see cref="FlowLinger"/>. That never removes a newer one. Null while forwarding is
    /// stopped, and for a client that is not reachable over IPv4.
    /// </summary>
    public IDisposable? Add(ReadOnlySpan<byte> prefix, int targetPort, IPAddress client)
        => Admit(prefix, targetPort, client, replace: true);

    /// <summary>Like <see cref="Add"/>, but refuse a prefix still held by another viewer.</summary>
    public IDisposable? TryReserve(ReadOnlySpan<byte> prefix, int targetPort, IPAddress client)
        => Admit(prefix, targetPort, client, replace: false);

    private IDisposable? Admit(ReadOnlySpan<byte> prefix, int targetPort, IPAddress client, bool replace)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (prefix.Length != PrefixLength) throw new ArgumentException("A prefix is 16 bytes.", nameof(prefix));
        ArgumentOutOfRangeException.ThrowIfLessThan(targetPort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(targetPort, IPEndPoint.MaxPort);
        if (client.IsIPv4MappedToIPv6) client = client.MapToIPv4();
        if (client.AddressFamily != AddressFamily.InterNetwork) return null;

        var entry = new Entry(this, BinaryPrimitives.ReadUInt128BigEndian(prefix), targetPort, client);
        lock (_gate)
        {
            if (!_accepting) return null;
            if (_entries.TryGetValue(entry.Prefix, out var older))
            {
                // A released entry can still be here while its closing datagrams pass.
                if (!replace && !older.Removed) return null;
                EndFlowsLocked(older);
            }
            _entries[entry.Prefix] = entry;
        }
        return entry;
    }

    internal void Start()
    {
        lock (_gate) _accepting = true;
    }

    /// <summary>Refuse new entries. An entry that exists keeps all its rights until it is removed.</summary>
    internal void Stop()
    {
        lock (_gate) _accepting = false;
    }

    /// <summary>
    /// Remove every entry, end every flow at once, and wait, up to <paramref name="wait"/>, for the flow threads.
    /// </summary>
    internal void Close(TimeSpan wait)
    {
        Thread[] threads;
        lock (_gate)
        {
            _accepting = false;
            foreach (var entry in _entries.Values.ToArray()) EndFlowsLocked(entry);
            _entries.Clear();
            threads = [.. _flowThreads];
        }
        var started = Stopwatch.GetTimestamp();
        foreach (var thread in threads)
        {
            var left = wait - Stopwatch.GetElapsedTime(started);
            thread.Join(left > TimeSpan.Zero ? left : TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Send a datagram to its seat when <paramref name="source"/> is a known flow, or when the datagram opens one.
    /// False leaves it to the socket's other users.
    /// </summary>
    internal bool TryForward(SocketAddress source, ReadOnlySpan<byte> datagram)
    {
        lock (_gate)
        {
            if (_flows.TryGetValue(source, out var flow) && flow.Overdue)
            {
                EndFlowLocked(flow);
                flow = null;
            }

            if (flow is null)
            {
                if (!IsOpening(datagram)
                    || !_entries.TryGetValue(BinaryPrimitives.ReadUInt128BigEndian(datagram.Slice(6, PrefixLength)),
                        out var entry)
                    || entry.Removed
                    || (flow = OpenFlowLocked(entry, source)) is null)
                    return false;
            }

            flow.Touch();
            // Non-blocking: a datagram the seat cannot take now is lost, as on any UDP path.
            flow.Seat.Send(datagram, SocketFlags.None, out _);
            return true;
        }
    }

    // A QUIC version 1 Initial (long header) with a 20-byte destination connection ID, padded as a client's first
    // datagram must be.
    private static bool IsOpening(ReadOnlySpan<byte> datagram)
        => datagram.Length >= MinimumInitialLength
            && (datagram[0] & 0xF0) == 0xC0
            && BinaryPrimitives.ReadUInt32BigEndian(datagram[1..]) == 1
            && datagram[5] == ConnectionIdLength;

    private Flow? OpenFlowLocked(Entry entry, SocketAddress source)
    {
        if (!((IPEndPoint)AnyClient.Create(source)).Address.Equals(entry.Client)) return null;

        Socket? seat = null;
        UdpWake? wake = null;
        try
        {
            seat = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            SessionUdpSockets.Prepare(seat);
            seat.Connect(IPAddress.Loopback, entry.TargetPort);
            seat.Blocking = false;
            wake = new UdpWake();
        }
        catch (SocketException exception)
        {
            seat?.Dispose();
            wake?.Dispose();
            _log($"host-ui diagnostic code=session-udp-flow-failed detail={exception.SocketErrorCode}");
            return null;
        }

        var client = new SocketAddress(source.Family, source.Size);
        source.Buffer[..source.Size].CopyTo(client.Buffer);
        var flow = new Flow(entry, client, seat, wake);
        if (entry.Flows.Count >= FlowsPerEntry) EndFlowLocked(entry.Flows.MinBy(other => other.LastActivity)!);
        _flows.Add(client, flow);
        entry.Flows.Add(flow);
        var thread = new Thread(() => ReturnToClient(flow)) { IsBackground = true, Name = "couchcoop-udp-flow" };
        _flowThreads.Add(thread);
        thread.Start();
        return flow;
    }

    // One flow's way back. The thread owns the flow's sockets and disposes them once the flow has ended.
    private void ReturnToClient(Flow flow)
    {
        try
        {
            var buffer = new byte[65535];
            var waiting = new List<Socket>(2);
            while (!flow.Ended)
            {
                var left = _flowIdleLimit - Stopwatch.GetElapsedTime(flow.LastActivity);
                if (left <= TimeSpan.Zero && TryExpire(flow)) break;

                var endsAt = flow.EndsAt;
                if (endsAt != 0)
                {
                    var lingering = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), endsAt);
                    if (lingering <= TimeSpan.Zero) break;
                    if (lingering < left) left = lingering;
                }

                waiting.Clear();
                waiting.Add(flow.Seat);
                waiting.Add(flow.Wake.Socket);
                // Until a datagram, a change to the flow, or the moment it is due to end. The wait is rounded up
                // to a whole millisecond, the smallest a system waits.
                Socket.Select(waiting, null, null,
                    (int)Math.Clamp(left.TotalMicroseconds + 1000, 0, int.MaxValue));
                // Cleared before the flow is read again, so that no later signal is lost.
                if (waiting.Contains(flow.Wake.Socket)) flow.Wake.Clear();
                if (flow.Ended) break;

                // Everything that is queued, so that a burst costs one wait. Also after a timeout: a receive takes
                // a pending error, which would otherwise end every later wait.
                while (!flow.Ended && !flow.Overdue)
                {
                    var length = flow.Seat.Receive(buffer, SocketFlags.None, out var error);
                    if (error != SocketError.Success) break;
                    flow.Touch();
                    try
                    {
                        _shared.SendTo(buffer.AsSpan(0, length), SocketFlags.None, flow.Client);
                    }
                    catch (SocketException)
                    {
                        // One lost datagram; the client may be gone.
                    }
                }
            }
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            // An exception that leaves a thread ends the game's process.
            _log($"host-ui diagnostic code=session-udp-flow-failed detail={exception.GetType().Name}");
        }
        finally
        {
            lock (_gate)
            {
                EndFlowLocked(flow);
                flow.Seat.Dispose();
                flow.Wake.Dispose();
                _flowThreads.Remove(Thread.CurrentThread);
            }
        }
    }

    private bool TryExpire(Flow flow)
    {
        lock (_gate)
        {
            if (Stopwatch.GetElapsedTime(flow.LastActivity) < _flowIdleLimit) return false;
            EndFlowLocked(flow);
            return true;
        }
    }

    private void Remove(Entry entry)
    {
        lock (_gate)
        {
            if (entry.Removed || !IsCurrentLocked(entry)) return;
            entry.Removed = true;
            // With flows it stays listed, so that a newer entry with its prefix still finds them to end.
            if (entry.Flows.Count == 0) _entries.Remove(entry.Prefix);
            var endsAt = Stopwatch.GetTimestamp() + (long)(FlowLinger.TotalSeconds * Stopwatch.Frequency);
            foreach (var flow in entry.Flows) flow.EndAt(endsAt);
        }
    }

    private bool IsCurrentLocked(Entry entry)
        => _entries.TryGetValue(entry.Prefix, out var current) && current == entry;

    private void EndFlowsLocked(Entry entry)
    {
        while (entry.Flows.Count > 0) EndFlowLocked(entry.Flows[^1]);
    }

    private void EndFlowLocked(Flow flow)
    {
        if (flow.Ended) return;
        flow.Ended = true;
        _flows.Remove(flow.Client);
        flow.Entry.Flows.Remove(flow);
        if (flow.Entry is { Removed: true, Flows.Count: 0 } && IsCurrentLocked(flow.Entry))
            _entries.Remove(flow.Entry.Prefix);
        flow.Wake.Signal();
    }

    private sealed class Entry(SessionUdpForwarder owner, UInt128 prefix, int targetPort, IPAddress client)
        : IDisposable
    {
        public UInt128 Prefix { get; } = prefix;
        public int TargetPort { get; } = targetPort;
        public IPAddress Client { get; } = client;
        public List<Flow> Flows { get; } = new(FlowsPerEntry);
        public bool Removed { get; set; }

        public void Dispose() => owner.Remove(this);
    }

    private sealed class Flow(Entry entry, SocketAddress client, Socket seat, UdpWake wake)
    {
        private long _lastActivity = Stopwatch.GetTimestamp();
        private volatile bool _ended;
        private long _endsAt;

        public Entry Entry { get; } = entry;
        public SocketAddress Client { get; } = client;
        public Socket Seat { get; } = seat;
        public UdpWake Wake { get; } = wake;
        public bool Ended { get => _ended; set => _ended = value; }
        public long LastActivity => Volatile.Read(ref _lastActivity);
        public void Touch() => Volatile.Write(ref _lastActivity, Stopwatch.GetTimestamp());
        // The timestamp at which a removed entry's flow ends; zero while the entry is present.
        public long EndsAt => Volatile.Read(ref _endsAt);
        public bool Overdue => EndsAt is var end && end != 0 && Stopwatch.GetTimestamp() >= end;

        public void EndAt(long timestamp)
        {
            Volatile.Write(ref _endsAt, timestamp);
            Wake.Signal();
        }
    }
}
