using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using CouchCoop.MirrorProtocol.Discovery;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Server.LanRtc;
using CouchCoop.Mod.Server.SessionUdp;

// The session forwarder on the browser-port UDP socket, with plain UDP sockets as the client and the seat.
internal static class SessionUdpForwarderTests
{
    private static readonly HostDiscoveryReply Reply = new("127.0.0.1", 13337, null, "forwarder", HostDiscovery.ProtocolVersion);
    private static readonly byte[] Prefix = [.. Enumerable.Range(1, 16).Select(value => (byte)value)];
    private static readonly byte[] OtherPrefix = [.. Enumerable.Range(101, 16).Select(value => (byte)value)];
    private static readonly TimeSpan ThreadEnd = TimeSpan.FromSeconds(5);

    public static async Task RunAsync()
    {
        var lan = NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(entry => entry.Address)
            .FirstOrDefault(BrowserPortUdpSocket.IsRtcSource);

        await CarriesBothWays(lan);
        await RefusesOtherFirstDatagrams();
        await AdmitsOnlyIPv4ClientsWhileStarted();
        await LimitsFlowsPerEntry();
        await EndsIdleFlows();
        await RemovesAndReplacesEntries();
        await LetsFlowsOfARemovedEntryFinish();
        await KeepsEntriesAfterStop();
        await AnswersAcrossStartAndStop(lan);
        await SurvivesAnUnreachablePort();
        await CarriesKnownFlowsWithoutAllocating();
        await DisposeEndsBlockedThreads();
        // Only Linux says whether a descriptor has been used for an async operation in a way a test can read.
        if (OperatingSystem.IsLinux()) await NeedsNoAsyncOperation();
        Console.WriteLine((OperatingSystem.IsLinux()
                ? "SessionUdpForwarderTests: 13 passed, 0 skipped"
                : "SessionUdpForwarderTests: 12 passed, 1 skipped (the async operation check needs Linux)")
            + (lan is null ? " (RTC datagrams not sent: no non-loopback IPv4 address)" : ""));
    }

    private static async Task CarriesBothWays(IPAddress? lan)
    {
        await using var owner = Owner(IPAddress.Any);
        using var client = new Peer();
        using var seat = new Peer();
        using var prober = new Peer();
        var sink = new Sink();
        owner.StartForwarding();
        using var entry = Add(owner, Prefix, seat);
        var opening = Initial(Prefix);
        var flow = Open(owner, client, seat, opening);
        Expect(flow.Port != owner.Port, "the seat hears a flow socket");
        Reaches(seat, flow, client, owner, [0x40, 9, 8, 7]);

        // Without a sink and then with one: an encrypted datagram may start with any byte.
        foreach (var registered in new[] { false, true })
        {
            if (registered) owner.RegisterSink(sink);
            foreach (var first in new byte[] { 0x7B, 0, 22 })
            {
                byte[] data = [first, 1, 2, 3, (byte)(registered ? 1 : 0)];
                client.Send(data, Host(owner));
                var arrived = seat.Receive();
                Expect(arrived.Data.SequenceEqual(data) && arrived.From.Equals(flow),
                    $"a known flow's datagram starting with {first} reaches its seat unchanged");
                Reaches(seat, flow, client, owner, data);
            }

            client.Send(HostDiscovery.EncodeProbe(), Host(owner));
            Expect(seat.Receive().Data.SequenceEqual(HostDiscovery.EncodeProbe()),
                "a discovery probe on a known flow is the seat's");
            Probe(prober, owner);
            Expect(client.Silent && seat.Silent, "and is not answered, nor delivered twice");
        }

        if (lan is null) return;
        using var rtc = new Peer(lan);
        byte[] stun = [0, 1, 0, 0];
        rtc.Send(stun, new IPEndPoint(lan, owner.Port));
        var received = await sink.Receive();
        Expect(received.Remote.Equals(rtc.Local) && received.Destination.Equals(lan)
            && received.Data.SequenceEqual(stun), "RTC is still routed beside a flow, with its destination");
    }

    private static async Task RefusesOtherFirstDatagrams()
    {
        await using var owner = Owner();
        using var client = new Peer();
        using var seat = new Peer();
        using var prober = new Peer();
        owner.StartForwarding();
        using var entry = Add(owner, Prefix, seat);
        using var elsewhere = owner.Forwarder!.Add(OtherPrefix, seat.Local.Port, IPAddress.Parse("10.255.255.1"));
        byte[] unknown = [.. Prefix];
        unknown[^1] ^= 1;

        (string Reason, byte[] Data)[] refused =
        [
            ("is short of 1,200 bytes", Initial(Prefix, length: 1199)),
            ("has a short header", Initial(Prefix, first: 0x43)),
            ("lacks the fixed bit", Initial(Prefix, first: 0x83)),
            ("is a 0-RTT packet", Initial(Prefix, first: 0xD3)),
            ("is a handshake packet", Initial(Prefix, first: 0xE3)),
            ("is a retry packet", Initial(Prefix, first: 0xF3)),
            ("is version negotiation", Initial(Prefix, version: 0)),
            ("is QUIC version 2", Initial(Prefix, version: 0x6B3343CF)),
            ("has a 19-byte connection ID", Initial(Prefix, connectionIdLength: 19)),
            ("has an 8-byte connection ID", Initial(Prefix, connectionIdLength: 8)),
            ("names no registered prefix", Initial(unknown)),
            ("comes from another address than the entry's", Initial(OtherPrefix)),
        ];
        foreach (var (reason, data) in refused)
        {
            client.Send(data, Host(owner));
            Probe(prober, owner);
            Expect(seat.Silent && client.Silent && owner.Threads.Count == 1,
                $"a first datagram that {reason} opens no flow and gets no answer");
        }

        Open(owner, client, seat, Initial(Prefix));
    }

    private static async Task AdmitsOnlyIPv4ClientsWhileStarted()
    {
        await using var owner = Owner();
        using var client = new Peer();
        using var seat = new Peer();
        Expect(owner.Forwarder is null && owner.Threads.Count == 1, "no forwarder before forwarding starts");
        owner.StartForwarding();
        var forwarder = owner.Forwarder!;
        Expect(forwarder.Add(Prefix, seat.Local.Port, IPAddress.IPv6Loopback) is null, "an IPv6 client gets no entry");
        using (var mapped = forwarder.Add(Prefix, seat.Local.Port, IPAddress.Loopback.MapToIPv6()))
        {
            Expect(mapped is not null, "an IPv4-mapped address counts as IPv4");
            Open(owner, client, seat, Initial(Prefix));
        }

        owner.StopForwarding();
        Expect(forwarder.Add(Prefix, seat.Local.Port, IPAddress.Loopback) is null, "no entry once stopped");
    }

    private static async Task LimitsFlowsPerEntry()
    {
        await using var owner = Owner();
        using var seat = new Peer();
        using var otherSeat = new Peer();
        using var prober = new Peer();
        using var other = new Peer();
        var clients = Enumerable.Range(0, 5).Select(_ => new Peer()).ToArray();
        try
        {
            owner.StartForwarding();
            using var entry = Add(owner, Prefix, seat);
            using var second = Add(owner, OtherPrefix, otherSeat);
            var otherFlow = Open(owner, other, otherSeat, Initial(OtherPrefix));
            var flows = clients.Take(4).Select(client => Open(owner, client, seat, Initial(Prefix))).ToArray();
            // The second client is now the longest idle.
            Delivers(owner, clients[0], seat, flows[0]);
            var fifth = Open(owner, clients[4], seat, Initial(Prefix));

            clients[1].Send([0x40, 1], Host(owner));
            Probe(prober, owner);
            Expect(seat.Silent, "a fifth flow takes the place of the longest idle");
            Delivers(owner, clients[0], seat, flows[0]);
            Delivers(owner, clients[2], seat, flows[2]);
            Delivers(owner, clients[3], seat, flows[3]);
            Delivers(owner, clients[4], seat, fifth);
            Delivers(owner, other, otherSeat, otherFlow);
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
        }
    }

    private static async Task EndsIdleFlows()
    {
        await using var owner = new BrowserPortUdpSocket(0, _ => null, Console.WriteLine, IPAddress.Loopback)
        {
            FlowIdleLimit = TimeSpan.FromSeconds(1),
        };
        using var client = new Peer();
        using var seat = new Peer();
        owner.StartForwarding();
        using var entry = Add(owner, Prefix, seat);
        var flow = Open(owner, client, seat, Initial(Prefix));
        var thread = owner.Threads[1];
        for (var index = 0; index < 10; index++)
        {
            Thread.Sleep(200);
            Delivers(owner, client, seat, flow);
        }

        for (var index = 0; index < 10; index++)
        {
            Thread.Sleep(200);
            Reaches(seat, flow, client, owner, [0x40, (byte)index]);
        }

        Delivers(owner, client, seat, flow);
        Expect(thread.IsAlive, "a datagram in either direction keeps a flow");
        var silent = Stopwatch.StartNew();
        Expect(thread.Join(ThreadEnd), "a silent flow ends, and its thread with it");
        Expect(silent.Elapsed > TimeSpan.FromMilliseconds(900), "not before the limit");
        client.Send([0x40, 1], Host(owner));
        Open(owner, client, seat, Initial(Prefix));
    }

    private static async Task RemovesAndReplacesEntries()
    {
        await using var owner = Owner();
        using var client = new Peer();
        using var first = new Peer();
        using var second = new Peer();
        using var prober = new Peer();
        owner.StartForwarding();
        var older = Add(owner, Prefix, first);
        Open(owner, client, first, Initial(Prefix));
        var olderThread = owner.Threads[1];

        var newer = Add(owner, Prefix, second);
        Expect(olderThread.Join(ThreadEnd), "a replaced entry's flows end");
        client.Send([0x40, 1], Host(owner));
        Probe(prober, owner);
        Expect(first.Silent && second.Silent, "its client's datagrams go nowhere");
        older.Dispose();
        var flow = Open(owner, client, second, Initial(Prefix));
        Expect(first.Silent, "removing the older entry leaves the newer");
        var newerThread = owner.Threads[1];

        newer.Dispose();
        newer.Dispose();
        Expect(newerThread.Join(ThreadEnd), "a removed entry's flows end");
        // With no flow to finish, too.
        Add(owner, Prefix, second).Dispose();
        client.Send([0x40, 1], Host(owner));
        client.Send(Initial(Prefix), Host(owner));
        second.Send([0x40, 2], flow);
        Probe(prober, owner);
        Expect(second.Silent && client.Silent, "nothing passes either way once removed");
    }

    private static async Task LetsFlowsOfARemovedEntryFinish()
    {
        await using var owner = Owner();
        using var client = new Peer();
        using var further = new Peer();
        using var first = new Peer();
        using var second = new Peer();
        using var prober = new Peer();
        owner.StartForwarding();
        var entry = Add(owner, Prefix, first);
        var flow = Open(owner, client, first, Initial(Prefix));
        var thread = owner.Threads[1];

        var removed = Stopwatch.StartNew();
        entry.Dispose();
        Delivers(owner, client, first, flow);
        Reaches(first, flow, client, owner, [0x40, 1]);
        further.Send(Initial(Prefix), Host(owner));
        Probe(prober, owner);
        Expect(first.Silent && owner.Threads.Count == 2, "a removed entry opens no further flow");

        // Traffic each way, and a second removal, do not put the end off.
        Thread.Sleep(500);
        entry.Dispose();
        while (removed.Elapsed < TimeSpan.FromMilliseconds(1500))
        {
            Delivers(owner, client, first, flow);
            Reaches(first, flow, client, owner, [0x40, 2]);
            Thread.Sleep(100);
        }

        Expect(thread.Join(ThreadEnd), "the flow ends, and its thread with it");
        Expect(removed.Elapsed > TimeSpan.FromMilliseconds(1900) && removed.Elapsed < TimeSpan.FromMilliseconds(3500),
            $"two seconds after the removal ({removed.Elapsed.TotalMilliseconds:F0} ms)");
        client.Send([0x40, 3], Host(owner));
        first.Send([0x40, 4], flow);
        Probe(prober, owner);
        Expect(first.Silent && client.Silent, "nothing passes either way after that");

        // A newer entry with the prefix does not wait for the removed one's flows.
        var leaving = Add(owner, Prefix, first);
        Open(owner, client, first, Initial(Prefix));
        var leavingThread = owner.Threads[1];
        leaving.Dispose();
        using var newer = Add(owner, Prefix, second);
        var replaced = Stopwatch.StartNew();
        Expect(leavingThread.Join(ThreadEnd) && replaced.Elapsed < TimeSpan.FromSeconds(1),
            "a newer entry ends the flows at once");
        var again = Open(owner, client, second, Initial(Prefix));
        leaving.Dispose();
        Delivers(owner, client, second, again);
        Reaches(second, again, client, owner, [0x40, 5]);
        Delivers(owner, further, second, Open(owner, further, second, Initial(Prefix)));
        Expect(first.Silent, "and serves the client that had the removed one's flow");
    }

    private static async Task KeepsEntriesAfterStop()
    {
        await using var owner = Owner();
        using var client = new Peer();
        using var further = new Peer();
        using var seat = new Peer();
        using var prober = new Peer();
        var receiver = owner.Threads.Single();
        owner.StartForwarding();
        var entry = Add(owner, Prefix, seat);
        owner.StopForwarding();
        Expect(owner.Forwarder!.Add(OtherPrefix, seat.Local.Port, IPAddress.Loopback) is null,
            "stop refuses new entries at once");
        Probe(prober, owner);
        var flow = Open(owner, client, seat, Initial(Prefix));
        var furtherFlow = Open(owner, further, seat, Initial(Prefix));
        Reaches(seat, flow, client, owner, [0x40, 1]);
        Reaches(seat, furtherFlow, further, owner, [0x40, 2]);
        Delivers(owner, client, seat, flow);

        var flowThreads = owner.Threads.Where(thread => thread != receiver).ToArray();
        entry.Dispose();
        Expect(flowThreads.Length == 2 && flowThreads.All(thread => thread.Join(ThreadEnd)),
            "after the last entry every flow thread ends");
        client.Send([0x40, 1], Host(owner));
        Probe(prober, owner);
        Expect(seat.Silent, "nothing is forwarded after that");

        owner.StartForwarding();
        using (Add(owner, Prefix, seat))
        {
            var again = Open(owner, client, seat, Initial(Prefix));
            Reaches(seat, again, client, owner, [0x40, 3]);
        }

        owner.StopForwarding();
        Probe(prober, owner);
        Expect(receiver.IsAlive && owner.Threads[0] == receiver, "one thread receives throughout");
    }

    private static async Task AnswersAcrossStartAndStop(IPAddress? lan)
    {
        await using var owner = Owner(IPAddress.Any);
        using var prober = new Peer();
        using var rtc = lan is null ? null : new Peer(lan);
        var sink = new Sink();
        owner.RegisterSink(sink);
        var receiver = owner.Threads.Single();
        using var done = new CancellationTokenSource();
        var toggles = 0;
        var toggling = Task.Run(() =>
        {
            while (!done.IsCancellationRequested)
            {
                owner.StartForwarding();
                if (toggles % 3 == 0) Thread.Sleep(1);
                owner.StopForwarding();
                if (toggles % 5 == 0) Thread.Sleep(1);
                Interlocked.Increment(ref toggles);
            }
        });
        try
        {
            // A system may sleep 15 ms for each of the pauses above, so 300 datagrams can pass before four changes.
            for (var index = 0; index < 300 || Volatile.Read(ref toggles) <= 3; index++)
            {
                Probe(prober, owner);
                if (rtc is null) continue;
                rtc.Send([0, 1, (byte)index, (byte)(index >> 8)], new IPEndPoint(lan!, owner.Port));
                var received = await sink.Receive();
                Expect(received.Data[2] == (byte)index && received.Data[3] == (byte)(index >> 8)
                    && received.Destination.Equals(lan), "each RTC datagram arrives once, in order");
            }
        }
        finally
        {
            done.Cancel();
            await toggling;
        }

        Expect(toggles > 3, "forwarding started and stopped while datagrams arrived");
        Expect(owner.Threads.Count == 1 && owner.Threads[0] == receiver, "with the same thread receiving throughout");
        Probe(prober, owner);
        Expect(prober.Silent, "no probe was answered twice");
    }

    private static async Task SurvivesAnUnreachablePort()
    {
        await using var owner = Owner();
        using var client = new Peer();
        using var prober = new Peer();
        int closedPort;
        using (var free = new Peer()) closedPort = free.Local.Port;
        owner.StartForwarding();
        using var entry = owner.Forwarder!.Add(Prefix, closedPort, IPAddress.Loopback);

        // Nothing listens for the seat yet, so the first datagram is answered with "port unreachable".
        client.Send(Initial(Prefix), Host(owner));
        Probe(prober, owner);
        // A spinning thread would keep every window busy, whatever else the process does in one of them.
        var quietest = TimeSpan.MaxValue;
        for (var window = 0; window < 10 && quietest >= TimeSpan.FromMilliseconds(100); window++)
        {
            var busy = Process.GetCurrentProcess().TotalProcessorTime;
            Thread.Sleep(200);
            var used = Process.GetCurrentProcess().TotalProcessorTime - busy;
            if (used < quietest) quietest = used;
        }

        Expect(quietest < TimeSpan.FromMilliseconds(100), "a refusal does not leave the flow thread spinning");

        using var seat = new Peer(port: closedPort);
        client.Send([0x40, 1], Host(owner));
        var arrived = seat.Receive();
        Reaches(seat, arrived.From, client, owner, [0x40, 2]);

        // The same towards a client that has gone: the shared socket goes on receiving.
        using (var gone = new Peer())
        {
            var flow = Open(owner, gone, seat, Initial(Prefix));
            gone.Dispose();
            seat.Send([0x40, 3], flow);
        }

        Thread.Sleep(100);
        Probe(prober, owner);
        Delivers(owner, client, seat, arrived.From);
    }

    private static async Task CarriesKnownFlowsWithoutAllocating()
    {
        await using var owner = Owner();
        using var client = new Peer();
        using var seat = new Peer();
        owner.StartForwarding();
        using var entry = Add(owner, Prefix, seat);
        var flow = Open(owner, client, seat, Initial(Prefix));
        var host = Host(owner).Serialize();
        var seatSees = flow.Serialize();
        var from = new SocketAddress(AddressFamily.InterNetwork);
        var datagram = new byte[1200];
        datagram[0] = 0x40;
        var buffer = new byte[2048];

        void RoundTrips(int count)
        {
            for (var index = 0; index < count; index++)
            {
                client.Socket.SendTo(datagram, SocketFlags.None, host);
                seat.Socket.ReceiveFrom(buffer, SocketFlags.None, from);
                seat.Socket.SendTo(datagram, SocketFlags.None, seatSees);
                client.Socket.Receive(buffer);
            }
        }

        foreach (var sink in new ILanRtcDatagramSink?[] { null, new Sink() })
        {
            if (sink is not null) owner.RegisterSink(sink);
            // The runtime allocates until it has optimised this code, so the quietest of several windows counts.
            // One object per datagram would be at least 96,000 bytes in every window.
            var quietest = long.MaxValue;
            for (var window = 0; window < 20 && quietest >= 20_000; window++)
            {
                Thread.Sleep(50);
                var before = GC.GetTotalAllocatedBytes(precise: true);
                RoundTrips(2000);
                quietest = Math.Min(quietest, GC.GetTotalAllocatedBytes(precise: true) - before);
            }

            Expect(quietest < 20_000, $"a known flow does not allocate per datagram ({quietest} bytes in 2,000 "
                + $"round trips, sink {(sink is null ? "absent" : "registered")})");
        }
    }

    private static async Task DisposeEndsBlockedThreads()
    {
        using var client = new Peer();
        using var other = new Peer();
        using var seat = new Peer();
        var owner = Owner();
        owner.StartForwarding();
        var entry = Add(owner, Prefix, seat);
        using var leaving = Add(owner, OtherPrefix, seat);
        Open(owner, client, seat, Initial(Prefix));
        Open(owner, other, seat, Initial(OtherPrefix));
        leaving.Dispose();
        var threads = owner.Threads;
        var forwarder = owner.Forwarder!;
        var watch = Stopwatch.StartNew();
        await owner.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Expect(watch.Elapsed < TimeSpan.FromSeconds(1), "dispose does not wait for a removed entry's flows");
        Expect(threads.Count == 3 && threads.All(thread => !thread.IsAlive) && owner.Threads.Count == 0,
            "and leaves no thread behind");
        Expect(forwarder.Add(Prefix, seat.Local.Port, IPAddress.Loopback) is null, "no entry after disposal");
        entry.Dispose();
        owner.StartForwarding();
        owner.StopForwarding();
        await owner.DisposeAsync();
        Expect(owner.Threads.Count == 0, "a disposed socket starts nothing");

        // Disposal straight after a start, while the thread may not be waiting yet.
        for (var index = 0; index < 50; index++)
        {
            var started = Owner();
            started.StartForwarding();
            var receiver = started.Threads;
            await started.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Expect(receiver.Count == 1 && !receiver[0].IsAlive, "a receiver that had just started ends too");
        }
    }

    // One async operation on the shared socket would leave it with the runtime's socket engine for good, which then
    // wakes for every datagram. .NET makes a descriptor non-blocking for the first one and never turns it back.
    private static async Task NeedsNoAsyncOperation()
    {
        static bool NonBlocking(SafeHandle handle)
        {
            const int ONonBlock = 0x800;
            var flags = File.ReadLines($"/proc/self/fdinfo/{handle.DangerousGetHandle()}")
                .Single(line => line.StartsWith("flags:", StringComparison.Ordinal));
            return (Convert.ToInt32(flags["flags:".Length..].Trim(), 8) & ONonBlock) != 0;
        }

        // A socket that has done one, so that the check is known to see it.
        using var control = new Peer();
        using var cancel = new CancellationTokenSource();
        var pending = control.Socket.ReceiveAsync(new byte[1], SocketFlags.None, cancel.Token).AsTask();
        cancel.Cancel();
        try { await pending; } catch (OperationCanceledException) { }
        Expect(NonBlocking(control.Socket.SafeHandle), "the check sees an async operation");

        await using var owner = Owner(IPAddress.Any);
        using var client = new Peer();
        using var seat = new Peer();
        using var prober = new Peer();
        owner.RegisterSink(new Sink());
        Probe(prober, owner);
        owner.StartForwarding();
        using var entry = Add(owner, Prefix, seat);
        var flow = Open(owner, client, seat, Initial(Prefix));
        Delivers(owner, client, seat, flow);
        Reaches(seat, flow, client, owner, [0x40, 1]);
        owner.StopForwarding();
        Probe(prober, owner);
        Expect(!NonBlocking(owner.SocketHandle!), "the shared socket has done no async operation");
    }

    private static BrowserPortUdpSocket Owner(IPAddress? bind = null)
        => new(0, datagram => HostDiscovery.TryDecodeProbe(datagram.Span) ? """{"t":"couchcoop-host","v":1,"host":"127.0.0.1","port":13337,"url":null,"name":"forwarder"}"""u8.ToArray() : null,
            Console.WriteLine, bind ?? IPAddress.Loopback);

    private static IPEndPoint Host(BrowserPortUdpSocket owner) => new(IPAddress.Loopback, owner.Port);

    private static IDisposable Add(BrowserPortUdpSocket owner, byte[] prefix, Peer seat)
        => owner.Forwarder!.Add(prefix, seat.Local.Port, IPAddress.Loopback)
            ?? throw new Exception("SessionUdpForwarderTests: the entry was refused");

    internal static byte[] Initial(byte[] prefix, int length = 1200, byte first = 0xC3, uint version = 1,
        byte connectionIdLength = 20)
    {
        var datagram = new byte[length];
        Random.Shared.NextBytes(datagram);
        datagram[0] = first;
        BinaryPrimitives.WriteUInt32BigEndian(datagram.AsSpan(1), version);
        datagram[5] = connectionIdLength;
        prefix.CopyTo(datagram, 6);
        return datagram;
    }

    // Open a flow with a first datagram, and give the address the seat hears it from.
    private static IPEndPoint Open(BrowserPortUdpSocket owner, Peer client, Peer seat, byte[] opening)
    {
        client.Send(opening, Host(owner));
        var arrived = seat.Receive();
        Expect(arrived.Data.SequenceEqual(opening), "the first datagram reaches the seat unchanged");
        return arrived.From;
    }

    private static void Delivers(BrowserPortUdpSocket owner, Peer client, Peer seat, IPEndPoint flow)
    {
        byte[] data = [0x40, .. BitConverter.GetBytes(Random.Shared.Next())];
        client.Send(data, Host(owner));
        var arrived = seat.Receive();
        Expect(arrived.Data.SequenceEqual(data) && arrived.From.Equals(flow), "the flow still reaches its seat");
    }

    private static void Reaches(Peer seat, IPEndPoint flow, Peer client, BrowserPortUdpSocket owner, byte[] data)
    {
        seat.Send(data, flow);
        var arrived = client.Receive();
        Expect(arrived.Data.SequenceEqual(data) && arrived.From.Equals(Host(owner)),
            "the seat's datagram reaches its client unchanged, from the shared port");
    }

    // A valid reply also shows that the receiver has handled every datagram sent before the probe.
    private static void Probe(Peer prober, BrowserPortUdpSocket owner)
    {
        prober.Send(HostDiscovery.EncodeProbe(), Host(owner));
        Expect(DiscoveryTestReply.Read(prober.Receive().Data) == Reply, "discovery is answered");
    }

    private static void Expect(bool condition, string label)
    {
        if (!condition) throw new Exception($"SessionUdpForwarderTests assertion failed: {label}");
    }

    // A plain blocking socket, standing in for a client or a seat.
    internal sealed class Peer : IDisposable
    {
        public Peer(IPAddress? address = null, int port = 0)
        {
            Socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = 3000 };
            // As the product's sockets are: otherwise Windows counts a "port unreachable" answering this peer's own
            // send as something available, which would spoil Silent.
            SessionUdpSockets.Prepare(Socket);
            Socket.Bind(new IPEndPoint(address ?? IPAddress.Loopback, port));
            Local = (IPEndPoint)Socket.LocalEndPoint!;
        }

        public Socket Socket { get; }
        public IPEndPoint Local { get; }
        public bool Silent => Socket.Available == 0;

        public void Send(byte[] data, IPEndPoint to) => Socket.SendTo(data, to);

        public (byte[] Data, IPEndPoint From) Receive()
        {
            var buffer = new byte[65535];
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            var length = Socket.ReceiveFrom(buffer, ref from);
            return (buffer[..length], (IPEndPoint)from);
        }

        public void Dispose() => Socket.Dispose();
    }

    private sealed class Sink : ILanRtcDatagramSink
    {
        private readonly Channel<(IPEndPoint Remote, IPAddress Destination, byte[] Data)> _received
            = Channel.CreateUnbounded<(IPEndPoint, IPAddress, byte[])>();

        public void ReceiveDatagram(IPEndPoint remote, IPAddress localDestination, ReadOnlySpan<byte> datagram)
            => _received.Writer.TryWrite((remote, localDestination, datagram.ToArray()));

        public async Task<(IPEndPoint Remote, IPAddress Destination, byte[] Data)> Receive()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            return await _received.Reader.ReadAsync(timeout.Token);
        }
    }
}
