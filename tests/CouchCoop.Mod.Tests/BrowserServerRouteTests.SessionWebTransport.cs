using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CouchCoop.MirrorProtocol.Discovery;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Localization;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private static readonly string WebTransportJoinText = SessionJoinText[..^1] + ",\"minor\":1,\"webTransport\":true}";
    private static readonly string WebTransportHash = new('c', 64);
    private static readonly string[] WebTransportCaptureVariables
        = ["GRC_LIVE_CARRIERS", "GRC_LIVE_WT_LISTEN", "GRC_LIVE_EXPOSE"];

    // Runs with COUCHCOOP_CLIENT_ORIGIN set to the viewer's origin, on a game main thread.
    private static async Task SessionWebTransportRoutesAsync(CancellationToken token, Action<bool, string> check)
    {
        // Direct mode launches a browser viewer's seat on every interface, so the cases here start without it.
        var variables = WebTransportCaptureVariables.Append(SessionWebTransport.EnvironmentVariable)
            .Append(StreamingSeatDescriptor.DirectEnvironmentVariable).ToArray();
        var prior = variables.Select(Environment.GetEnvironmentVariable).ToArray();
        void Reset()
        {
            foreach (var name in variables) Environment.SetEnvironmentVariable(name, null);
        }
        using var store = new SessionWebTransportStoreTests.TestStore();
        try
        {
            Reset();
            SessionWebTransportJoin(check);
            SessionWebTransportMember(check);
            SessionWebTransportLaunch(check);
            await SessionWebTransportOfferAsync(token, check);
            await SessionWebTransportSeatAsync(token, check);
            await SessionWebTransportSeatPortsAsync(token, check);
            Reset();
            await SessionWebTransportHostViewAsync(token, check);
            Reset();
            await SessionWebTransportRelayAsync(token, check);
            Reset();
            await SessionWebTransportForwardingAsync(token, check);
            Reset();
            await SessionWebTransportSharingAsync(token, check);
            Reset();
            await SessionWebTransportDiscoveryAsync(token, check);
            Reset();
            await SessionWebTransportHotReloadAsync(token, check);
            Reset();
            await SessionWebTransportLiveChangeAsync(token, check);
        }
        finally
        {
            for (var index = 0; index < variables.Length; index++)
                Environment.SetEnvironmentVariable(variables[index], prior[index]);
        }
    }

    private static void SessionWebTransportJoin(Action<bool, string> check)
    {
        bool Accepted(string join)
        {
            try { return SessionWire.Join(SessionWire.Parse(Encoding.UTF8.GetBytes(join))) == "Alex"; }
            catch (JsonException) { return false; }
        }
        check(Accepted(WebTransportJoinText), "a join asks for WebTransport beside minor 1");
        check(!Accepted(SessionJoinText[..^1] + ",\"webTransport\":true}"), "it is refused without minor");
        foreach (var value in new[] { "false", "1", "\"true\"", "null", "{}", "[true]" })
            check(!Accepted(WebTransportJoinText.Replace("\"webTransport\":true", "\"webTransport\":" + value)),
                $"webTransport {value} is refused");
    }

    private static void SessionWebTransportMember(Action<bool, string> check)
    {
        check(Convert.ToHexStringLower(SessionWebTransport.Prefix("00112233445566778899aabbccddeeff"))
            == "027b45f13d8f0271ca76ac8d98eca554", "the route's connection ID prefix is the shared vector");
        (string, string, string, string, int)? Armed(string hash) => ("127.0.0.1:13346", "token", hash, "1920x1080", 24);
        string? Member(string hash, params (string Name, string Value)[] environment)
            => StreamingSeatDescriptor.SessionWebTransportFor(Armed(hash),
                name => environment.FirstOrDefault(entry => entry.Name == name).Value) is { } member
                ? JsonSerializer.Serialize(member, BrowserJson.Options) : null;
        var carriers = ("GRC_LIVE_CARRIERS", "ws,wt");
        var expected = $$"""{"port":13346,"certificateHashes":["{{WebTransportHash}}"]}""";
        check(Member(WebTransportHash, carriers) == expected, "the member names the listener's port and no host");
        check(Member(WebTransportHash, carriers, ("GRC_LIVE_WT_LISTEN", "0.0.0.0:13347"), ("GRC_LIVE_EXPOSE", "lan"))
            == expected.Replace("13346", "13347"), "the UDP listener's own port");
        check(Member(WebTransportHash, carriers, ("GRC_LIVE_WT_LISTEN", "0.0.0.0:13347")) is null,
            "an exposed listener without exposure is not this launch");
        check(Member(WebTransportHash, ("GRC_LIVE_CARRIERS", "ws")) is null, "no wt carrier, no member");
        check(Member("", carriers) is null && Member(new string('C', 64), carriers) is null,
            "no known certificate hash, no member");
    }

    private static void SessionWebTransportLaunch(Action<bool, string> check)
    {
        var config = new StreamingSeatLaunch.Config("extension", "calibration", NetModule: "net");
        IReadOnlyDictionary<string, string> Launch(StreamingSeatLaunch.Config capture, bool exposed)
            => StreamingSeatLaunch.Environment(capture, 13346, "evidence", ["http://127.0.0.1:13337"],
                webTransportOnLan: exposed);
        var usual = Launch(config, exposed: false);
        var exposed = Launch(config, exposed: true);
        check(exposed["GRC_LIVE_LISTEN"] == "127.0.0.1:13346" && exposed["GRC_LIVE_WT_LISTEN"] == "0.0.0.0:13346"
            && exposed["GRC_LIVE_EXPOSE"] == "lan", "only WebTransport listens on every interface");
        check(usual["GRC_LIVE_WT_LISTEN"] == "127.0.0.1:13346" && !usual.ContainsKey("GRC_LIVE_EXPOSE")
            && exposed.Keys.Except(usual.Keys).SequenceEqual(["GRC_LIVE_EXPOSE"])
            && usual.All(pair => pair.Key == "GRC_LIVE_WT_LISTEN" || exposed[pair.Key] == pair.Value),
            "nothing else changes");
        check(usual["GRC_LIVE_WT_CONGESTION"] == "bbr" && exposed["GRC_LIVE_WT_CONGESTION"] == "bbr"
            && StreamingSeatLaunch.Environment(config, 13346, "evidence", ["http://127.0.0.1:13337"],
                lan: new(null, null))["GRC_LIVE_WT_CONGESTION"] == "bbr",
            "every seat with the net module sends with BBR");
        var withoutModule = config with { NetModule = null };
        check(!Launch(withoutModule, exposed: false).ContainsKey("GRC_LIVE_WT_CONGESTION"),
            "a seat without the net module names no congestion control");
        check(Launch(withoutModule, exposed: true).OrderBy(pair => pair.Key)
            .SequenceEqual(Launch(withoutModule, exposed: false).OrderBy(pair => pair.Key)),
            "without the net module nothing is exposed");
    }

    private static async Task SessionWebTransportSeatPortsAsync(CancellationToken token, Action<bool, string> check)
    {
        HeadlessClientManager Manager(Func<int?> cap, bool netModule = true)
            => new(slot => new HeadlessConnectionLifecycleTests.FakeProcess(42000 + slot),
                readinessProbe: (_, _) => Task.FromResult(true), maxSeatsProbe: cap, registerProcessExit: false,
                streamingConfig: new("extension", "calibration", NetModule: netModule ? "net" : null),
                captureLoadProbe: RenderCaptureLoadProbeTests.NoNativeProbe());
        (int, int)? Ports(string? mode, int? cap, bool netModule = true)
        {
            Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, mode);
            using var manager = Manager(() => cap, netModule);
            return manager.SeatUdpPorts();
        }

        check(Ports("seat", 3) == (13366, 13386), "a stock lobby's three seats");
        check(Ports("seat", 7) == (13366, 13426), "a larger lobby widens the range");
        check(Ports("seat", null) == (13366, 13386), "with no lobby to ask, the stock seats");
        check(Ports(null, 3) is null && Ports("shared", 3) is null && Ports("seat", 3, netModule: false) is null,
            "no range unless seats listen for other machines");

        // The row describes the extra-ports choice before the host has made it.
        foreach (var mode in new[] { "shared", "off", "seat" })
        {
            Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, mode);
            using var manager = Manager(() => 7);
            check(manager.SeatUdpPortRange() == (13366, 13426), $"the row can name the range in {mode} mode");
        }
        check(HeadlessClientManager.StockSeatUdpPorts == (13366, 13386), "without a manager, the stock seats");

        // Four players of a larger lobby, then no lobby to ask, as during a run.
        int? live = 6;
        Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, "seat");
        using (var manager = Manager(() => live))
        {
            foreach (var name in new[] { "Alex", "Bea", "Cy", "Dee" })
                await manager.EnsureHeadlessAsync(Guid.NewGuid(), name, token);
            live = null;
            check(manager.SeatUdpPorts() == (13366, 13396), "a seat beyond the stock ones stays in the range");
        }

        string? Line(string? transport, (int, int)? ports, bool anyDevice)
            => QrNoticeLine.Choose(transport is null ? (CouchCoopText?)null : CouchCoopText.FromLiteral(transport),
                ports, anyDevice)?.ResolveForLanguage("eng");
        var udp = "Players' connections also use UDP ports 13366–13386 on this computer.";
        check(Line(null, (13366, 13386), anyDevice: false) == udp && Line(null, (13366, 13386), anyDevice: true) == udp,
            "the ports take the line, with or without devices");
        check(Line("Steam is offline", (13366, 13386), anyDevice: false) == "Steam is offline",
            "a transport note keeps the line");
        check(Line(null, null, anyDevice: true) is null
            && Line(null, null, anyDevice: false)!.StartsWith("Devices appear here", StringComparison.Ordinal),
            "without seat ports the line is as before");
    }

    // A port free for TCP and UDP, since a browser port is bound for both. It lies below the ranges from which systems
    // hand out ports, so that no other program is given it between this check and the test's own use of it.
    private static int FreePort()
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var port = Random.Shared.Next(20000, 30000);
            using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                tcp.Bind(new IPEndPoint(IPAddress.Any, port));
                udp.Bind(new IPEndPoint(IPAddress.Any, port));
                return port;
            }
            catch (SocketException) { }
        }
        throw new InvalidOperationException("No port is free for TCP and UDP.");
    }

    // The seat's UDP listener. The launch checks that the same port is free for TCP.
    private static SessionUdpForwarderTests.Peer SeatPeer() => new(port: FreePort());

    private static readonly HashSet<int> ClientPorts = [];

    // A client on a port that no earlier client here had. An ended flow lingers under its client's address, and a new
    // client on that address would still reach the seat through it.
    private static SessionUdpForwarderTests.Peer ClientPeer()
    {
        while (true)
        {
            var client = new SessionUdpForwarderTests.Peer();
            if (ClientPorts.Add(client.Local.Port)) return client;
            client.Dispose();
        }
    }

    private static async Task SessionWebTransportOfferAsync(CancellationToken token, Action<bool, string> check)
    {
        foreach (var netModule in new[] { true, false })
        {
            using var root = new TempStaticRoot();
            using var manager = new HeadlessClientManager(_ => null, readinessProbe: null, sharedRelay: true,
                registerProcessExit: false,
                streamingConfig: new("extension", "calibration", NetModule: netModule ? "net" : null),
                captureLoadProbe: RenderCaptureLoadProbeTests.NoNativeProbe());
            using var access = new TestHostBrowserAccess();
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: FreePort(),
                isHeadlessClient: false, headlessManager: manager, hostBrowserAccess: access,
                rendererSwapHost: new SessionHost());
            await server.StartAsync();
            async Task<string> Offer(string? mode, bool minor1)
            {
                Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, mode);
                return Encoding.UTF8.GetString(await SessionArtifactAsync(server,
                    "/client/session/offer.json" + (minor1 ? "?minor=1" : ""), secure: true, token));
            }
            string usual = await Offer(null, false), usualMinor = await Offer(null, true);
            var offered = usualMinor.Replace("\"languages\":", "\"webTransport\":true,\"languages\":");
            check(offered != usualMinor && !usualMinor.Contains("webTransport", StringComparison.Ordinal),
                "the default offers nothing without the UDP socket");
            foreach (var mode in new[] { "shared", "seat", "off", "tunnel" })
                check(await Offer(mode, false) == usual, $"{mode} never offers without minor 1");
            check(await Offer("off", true) == usualMinor && await Offer("tunnel", true) == usualMinor,
                "an unknown mode offers nothing");
            check(await Offer("seat", true) == (netModule ? offered : usualMinor),
                $"seat offers only with the net module ({netModule})");
            check(await Offer("shared", true) == usualMinor, "shared offers nothing without the UDP socket");
            var udp = new BrowserPortUdpSocket(server.BaseUri!.Port, _ => null, _ => { }, IPAddress.Loopback);
            try
            {
                check(udp.IsListening, "the browser port's UDP socket listens");
                check(await Offer("shared", true) == (netModule ? offered : usualMinor),
                    $"shared offers with the socket and the net module ({netModule})");
                check(await Offer(null, true) == (netModule ? offered : usualMinor) && await Offer(null, false) == usual,
                    "nothing saved and no variable offers as shared does, to minor 1 alone");
                foreach (var (saved, served) in new[]
                {
                    (SessionWebTransportMode.Off, usualMinor),
                    (SessionWebTransportMode.Seat, netModule ? offered : usualMinor),
                    (SessionWebTransportMode.Shared, netModule ? offered : usualMinor),
                })
                {
                    check(SessionWebTransportStore.TrySet(saved) && await Offer(null, true) == served,
                        $"a saved {saved} is followed");
                    check(await Offer("off", true) == usualMinor, $"the variable's off wins over a saved {saved}");
                }
            }
            finally { await udp.DisposeAsync(); }
            check(await Offer("shared", true) == usualMinor, "shared stops offering when the socket closes");
        }
        Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, null);
    }

    // The seat's own answer, on the private pipe the allocating host uses.
    private static async Task SessionWebTransportSeatAsync(CancellationToken token, Action<bool, string> check)
    {
        using var root = new TempStaticRoot();
        var renderer = new SessionHost { Hash = WebTransportHash };
        await using var seat = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
            new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
            isHeadlessClient: true, rendererSwapHost: renderer);
        await seat.StartAsync();
        var endpoint = SeatBrowserPipe.EndpointFor(Guid.NewGuid().ToString("N"));
        var credential = new string('b', 64);
        await using var pipe = SeatBrowserPipe.Start(endpoint, credential, seat.ServeAsync);
        Environment.SetEnvironmentVariable("GRC_LIVE_CARRIERS", "ws,wt");
        var released = 0;
        async Task<JsonElement> Descriptor(string? mode, string join)
        {
            Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, mode);
            using var link = await SeatBrowserPipe.ConnectSessionAsync(endpoint, credential, true, token);
            Task Send(string text) => link.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(),
                WebSocketMessageType.Text, true, token).AsTask();
            await Send(join);
            JsonElement? message;
            do { message = await SessionWire.ReadAsync(link, token); }
            while (message is { } update && update.GetProperty("type").GetString() != "stream");
            await Send("""{"type":"leave","viewGeneration":1}""");
            while (await SessionWire.ReadAsync(link, token) is not null) { }
            Expect(renderer.Releases == ++released, "the seat is free for the next viewer");
            return message!.Value.GetProperty("descriptor");
        }
        var plain = (await Descriptor(null, SessionJoinText)).GetRawText();
        // The host decides what its client is told, so no choice in the seat's process changes its answer.
        foreach (var mode in new[] { null, "off", "shared", "seat" })
        {
            check((await Descriptor(mode, SessionJoinText)).GetRawText() == plain, $"{mode}: nothing unasked");
            var asked = await Descriptor(mode, WebTransportJoinText);
            check(asked.GetProperty("webTransport").GetRawText()
                    == $$"""{"port":13366,"certificateHashes":["{{WebTransportHash}}"]}"""
                && asked.GetRawText().Replace("," + "\"webTransport\":" + asked.GetProperty("webTransport").GetRawText(), "")
                    == plain, $"{mode}: the seat adds its own UDP port and certificate hash, and nothing else");
        }
        renderer.Hash = "";
        check((await Descriptor("seat", WebTransportJoinText)).GetRawText() == plain, "no hash, no member");
        Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, null);
        Environment.SetEnvironmentVariable("GRC_LIVE_CARRIERS", null);
    }

    // The main host's own view. The product names no listener there: nothing forwards to its capture, and nothing
    // says who can reach it. A fixture that stands in for the manager takes the same path as a seat's stream.
    private static async Task SessionWebTransportHostViewAsync(CancellationToken token, Action<bool, string> check)
    {
        Environment.SetEnvironmentVariable("GRC_LIVE_CARRIERS", "ws,wt");
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RunRead = () => false,
            CapRead = () => 4,
            RosterRead = () => PlayerNameRosterTests.Lobby(new CouchCoop.Mod.Contracts.RosterLobbySeat("p:1", "Host", null, true)),
        };
        await CouchCoopGameFactsTests.WithSourceAsync(facts, async () =>
        {
            using var root = new TempStaticRoot();
            using var manager = new HeadlessClientManager(_ => null, readinessProbe: null, sharedRelay: true,
                registerProcessExit: false, streamingConfig: new("extension", "calibration", NetModule: "net"),
                captureLoadProbe: RenderCaptureLoadProbeTests.NoNativeProbe());
            using var access = new TestHostBrowserAccess();
            using var seat = SeatPeer();
            foreach (var (mode, fixture, closed) in new[]
            {
                ("seat", false, false), ("shared", false, false),
                ("seat", true, false), ("shared", true, false), ("shared", true, true), ("off", true, false),
            })
            {
                Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, mode);
                var label = $"{mode}, {(fixture ? "fixture" : "product")}{(closed ? " without a UDP socket" : "")}";
                var renderer = new SessionHost
                {
                    Hash = WebTransportHash, Port = seat.Local.Port,
                    HubPort = fixture ? seat.Local.Port : null, UdpClosed = closed,
                };
                await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                    new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: FreePort(),
                    isHeadlessClient: false, headlessManager: fixture ? null : manager, hostBrowserAccess: access,
                    rendererSwapHost: renderer);
                await server.StartAsync();
                var port = server.BaseUri!.Port;
                await using var udp = mode == "shared" && !closed ? ForwardingSocket(port) : null;
                var served = fixture && mode != "off";
                check(await OffersWebTransportAsync(server, token) == (mode != "off"), label + ": offered");
                var viewer = await ConnectSessionAsync(server, token);
                using var socket = viewer.Socket;
                await SendControlAsync(socket, WebTransportJoinText.Replace("\"Alex\"", "\"Host\""));
                var descriptor = await StreamDescriptorAsync(socket);
                var expected = !served ? null : Member(mode == "shared" ? port : seat.Local.Port);
                check(MemberOf(descriptor) == expected, label + ": the descriptor's member");
                using var client = ClientPeer();
                var route = renderer.RenderStreamSeatRoute;
                if (udp is not null)
                    check(Reaches(client, udp.Port, seat, route) == served, label + ": the entry");
                await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
                await viewer.Done.WaitAsync(token);
                await renderer.Released.Task.WaitAsync(token);
                if (udp is not null && fixture) check(!Reaches(udp.Port, seat, route), label + ": gone after leave");
            }
        });
        Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, null);
        Environment.SetEnvironmentVariable("GRC_LIVE_CARRIERS", null);
    }

    private static string Member(int port) => $$"""{"port":{{port}},"certificateHashes":["{{WebTransportHash}}"]}""";

    private static string? MemberOf(JsonElement descriptor)
        => descriptor.TryGetProperty("webTransport", out var member) ? member.GetRawText() : null;

    private static async Task<JsonElement> StreamDescriptorAsync(ClientWebSocket socket)
    {
        using var stream = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "stream"));
        return stream.RootElement.GetProperty("descriptor").Clone();
    }

    private static async Task<bool> OffersWebTransportAsync(CouchCoopBrowserServer server, CancellationToken token)
        => Encoding.UTF8.GetString(await SessionArtifactAsync(server, "/client/session/offer.json?minor=1",
            secure: true, token)).Contains("\"webTransport\":true", StringComparison.Ordinal);

    private static BrowserPortUdpSocket ForwardingSocket(int? port = null)
    {
        var socket = new BrowserPortUdpSocket(port ?? FreePort(),
            datagram => HostDiscovery.TryDecodeProbe(datagram.Span) ? [1] : null, _ => { }, IPAddress.Loopback);
        socket.StartForwarding();
        Expect(socket.Forwarder is not null, "a forwarding socket");
        return socket;
    }

    // Whether this client's datagram, the first of a flow or a later one, gets to the seat. The probe's answer
    // shows that the host has dealt with everything sent before it.
    private static bool Delivered(SessionUdpForwarderTests.Peer client, int port, SessionUdpForwarderTests.Peer seat,
        byte[] datagram)
    {
        client.Send(datagram, new IPEndPoint(IPAddress.Loopback, port));
        using var prober = new SessionUdpForwarderTests.Peer();
        prober.Send(HostDiscovery.EncodeProbe(), new IPEndPoint(IPAddress.Loopback, port));
        _ = prober.Receive();
        var arrived = false;
        while (!seat.Silent) arrived |= seat.Receive().Data.SequenceEqual(datagram);
        return arrived;
    }

    // A client opens a flow to the seat of this route.
    private static bool Reaches(SessionUdpForwarderTests.Peer client, int port, SessionUdpForwarderTests.Peer seat,
        string route)
        => Delivered(client, port, seat, SessionUdpForwarderTests.Initial(SessionWebTransport.Prefix(route)));

    private static bool Reaches(int port, SessionUdpForwarderTests.Peer seat, string route)
    {
        using var client = ClientPeer();
        return Reaches(client, port, seat, route);
    }

    // The public host, its manager's real launch environment, and one seat that runs under that environment.
    private sealed class WebTransportRig
    {
        public required CouchCoopBrowserServer Server { get; init; }
        public required CouchCoopBrowserServer Seat { get; init; }
        public required SessionHost Renderer { get; init; }
        public required HeadlessClientManager Manager { get; init; }
        public required Channel<int> Launched { get; init; }
        public required List<IReadOnlyDictionary<string, string?>> Launches { get; init; }
        public SeatBrowserPipe? Pipe { get; private set; }
        // The seat's end of each relayed connection, in the order they came.
        private readonly Channel<Task> _seatEnds = Channel.CreateUnbounded<Task>();
        public async Task StartPipeAsync(CancellationToken token)
        {
            var slot = await Launched.Reader.ReadAsync(token);
            var seatPort = HeadlessClientManager.SlotToPort(slot);
            var route = Manager.SharedMirrorPathForPort(seatPort)!.Split('=').Last();
            Expect(Manager.TryResolveSeatRelay(route, out var endpoint, out var credential), "a seat relay");
            Renderer.RenderStreamSeatRoute = route;
            var control = HeadlessConnectionControl.Shared.Snapshot().Single(entry => entry.Slot == slot);
            Pipe = SeatBrowserPipe.Start(endpoint, credential, async (stream, secure, address, stop) =>
            {
                var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _seatEnds.Writer.TryWrite(ended.Task);
                try { await Seat.ServeAsync(stream, secure, address, stop); }
                finally { ended.TrySetResult(); }
            });
            Expect(HeadlessConnectionControl.Shared.Observe(credential, control.Generation,
                new HeadlessConnectionStatus(1, "Connecting", null, null, 1, seatPort,
                    CloudSaveIsolated: true, RelayReady: true)).Accepted, "the seat's heartbeat is accepted");
        }

        public async Task<(ClientWebSocket Socket, Task Done, JsonElement Descriptor)> JoinAsync(string join,
            CancellationToken token, IPAddress? from = null, Func<ClientWebSocket, Task<JsonElement>>? readDescriptor = null)
        {
            Renderer.Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var viewer = await ConnectSessionAsync(Server, token, from: from);
            await SendControlAsync(viewer.Socket, join);
            if (Pipe is null) await StartPipeAsync(token);
            var descriptor = await (readDescriptor ?? StreamDescriptorAsync)(viewer.Socket);
            Expect(descriptor.GetProperty("resourceBase").GetString() == "/render-stream/" + Renderer.RenderStreamSeatRoute
                && Launches.Count == 1, "the one launched seat's stream");
            // The seat gives its renderer back after it has released the page, so a view is over, and the seat free
            // for the next one, only when the seat's own call has returned.
            return (viewer.Socket, Task.WhenAll(viewer.Done, await _seatEnds.Reader.ReadAsync(token)), descriptor);
        }

        // Both ends of the view are over: the host's connection and the seat's.
        public async Task EndedAsync(Task done, CancellationToken token)
        {
            await done.WaitAsync(token);
            await Renderer.Released.Task.WaitAsync(token);
        }

        public async Task LeaveAsync(ClientWebSocket socket, Task done, CancellationToken token)
        {
            await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
            await EndedAsync(done, token);
        }
    }

    // generation: the public host serves as a generation of the browser host does, with no listener of its own.
    private static async Task WithWebTransportRigAsync(string? mode, CancellationToken token,
        Func<WebTransportRig, Task> body, int hubPort, int hostPort, bool netModule = true, string? hash = null,
        bool generation = false)
    {
        Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, mode);
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RunRead = () => false,
            CapRead = () => 4,
            RosterRead = () => PlayerNameRosterTests.Lobby(
                new("p:1002", "Alex", null, true), new("p:1003", "Bea", null, true)),
        };
        await CouchCoopGameFactsTests.WithSourceAsync(facts, async () =>
        {
            using var root = new TempStaticRoot();
            var launched = Channel.CreateUnbounded<int>();
            var launches = new List<IReadOnlyDictionary<string, string?>>();
            HeadlessClientManager? launching = null;
            using var manager = launching = new HeadlessClientManager(slot =>
            {
                var psi = new ProcessStartInfo();
                StreamingSeatLaunch.ClearInherited(psi);
                launching!.ApplyStreamingSeatLocked(slot, psi, root.Path);
                var launch = new Dictionary<string, string?>(psi.Environment);
                launches.Add(launch);
                // The seat below runs in this process, so it reads its capture's variables from here.
                foreach (var name in WebTransportCaptureVariables)
                    Environment.SetEnvironmentVariable(name, launch.GetValueOrDefault(name));
                launched.Writer.TryWrite(slot);
                return new HeadlessConnectionLifecycleTests.FakeProcess(41000 + slot);
            }, readinessProbe: null, sharedRelay: true, registerProcessExit: false,
                streamingConfig: new("extension", "calibration", NetModule: netModule ? "net" : null),
                captureLoadProbe: RenderCaptureLoadProbeTests.NoNativeProbe());
            manager.StreamingHubPortForSlot = _ => hubPort;
            manager.StreamingSeatLanContext = () => new([], null, null, null);
            manager.ConfigureConnectionMonitoring(_ => true, () => hostPort);
            using var access = new TestHostBrowserAccess();
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
                isHeadlessClient: false, headlessManager: manager, hostBrowserAccess: access,
                rendererSwapHost: new SessionHost());
            if (!generation) await server.StartAsync();
            var renderer = new SessionHost { Hash = hash ?? WebTransportHash };
            await using var seat = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
                isHeadlessClient: true, rendererSwapHost: renderer);
            await seat.StartAsync();
            var rig = new WebTransportRig
            {
                Server = server, Seat = seat, Renderer = renderer, Manager = manager, Launched = launched,
                Launches = launches,
            };
            try { await body(rig); }
            finally
            {
                if (rig.Pipe is { } pipe) await pipe.DisposeAsync();
            }
        });
    }

    private sealed record RelayedWebTransport(string? Member, int HubPort, IReadOnlyDictionary<string, string?> Launch);

    private static async Task<RelayedWebTransport> RelayWebTransportAsync(string? mode, string join,
        CancellationToken token, bool netModule = true, string? hash = null, bool launchedBefore = false,
        int? hubPort = null)
    {
        var port = hubPort ?? FreePort();
        RelayedWebTransport? answer = null;
        await WithWebTransportRigAsync(mode, token, async rig =>
        {
            if (launchedBefore)
            {
                // A browser viewer's seat, kept running after that viewer left in a run.
                var earlier = Guid.NewGuid();
                var launching = rig.Manager.EnsureHeadlessAsync(earlier, "Alex", token);
                await rig.StartPipeAsync(token);
                Expect(await launching is not null, "the earlier viewer's seat is ready");
                rig.Manager.MarkDetached(earlier);
            }
            var viewer = await rig.JoinAsync(join, token);
            using var socket = viewer.Socket;
            answer = new(MemberOf(viewer.Descriptor), port, rig.Launches[0]);
            await rig.LeaveAsync(socket, viewer.Done, token);
        }, port, hostPort: 12345, netModule, hash);
        return answer!;
    }

    private static async Task SessionWebTransportRelayAsync(CancellationToken token, Action<bool, string> check)
    {
        var port = FreePort();
        var usual = await RelayWebTransportAsync(null, SessionJoinText, token, hubPort: port);
        var off = await RelayWebTransportAsync("off", WebTransportJoinText, token, hubPort: port);
        string Launch(RelayedWebTransport relayed)
            => string.Join('\n', relayed.Launch.Where(pair => pair.Key.StartsWith("GRC_LIVE_", StringComparison.Ordinal))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));
        bool OriginsAsUsual(RelayedWebTransport relayed)
            => relayed.Launch["GRC_LIVE_ALLOWED_ORIGINS"] == usual.Launch["GRC_LIVE_ALLOWED_ORIGINS"];
        check(off.Member is null && Launch(off) == Launch(usual)
            && off.Launch["GRC_LIVE_WT_LISTEN"] == $"127.0.0.1:{port}" && !off.Launch.ContainsKey("GRC_LIVE_EXPOSE"),
            "with the mode off the seat is launched and described as before");

        var exposed = await RelayWebTransportAsync("seat", WebTransportJoinText, token);
        check(exposed.Member == $$"""{"port":{{exposed.HubPort}},"certificateHashes":["{{WebTransportHash}}"]}""",
            "seat: the client gets the seat's own UDP port");
        check(exposed.Launch["GRC_LIVE_LISTEN"] == $"127.0.0.1:{exposed.HubPort}"
            && exposed.Launch["GRC_LIVE_WT_LISTEN"] == $"0.0.0.0:{exposed.HubPort}"
            && exposed.Launch["GRC_LIVE_EXPOSE"] == "lan" && OriginsAsUsual(exposed),
            "seat: a session's seat exposes WebTransport alone and accepts no further origin");

        check((await RelayWebTransportAsync("seat", SessionJoinText, token)).Member is null, "seat: nothing unasked");
        check((await RelayWebTransportAsync("seat", WebTransportJoinText, token, hash: "")).Member is null,
            "seat: no certificate hash, no member");
        var withoutModule = await RelayWebTransportAsync("seat", WebTransportJoinText, token, netModule: false);
        check(withoutModule.Member is null && !withoutModule.Launch.ContainsKey("GRC_LIVE_EXPOSE")
            && !withoutModule.Launch.ContainsKey("GRC_LIVE_WT_LISTEN"),
            "seat: no net module, no member and nothing exposed");

        var reused = await RelayWebTransportAsync("seat", WebTransportJoinText, token, launchedBefore: true);
        check(reused.Member is null && reused.Launch["GRC_LIVE_WT_LISTEN"] == $"127.0.0.1:{reused.HubPort}",
            "seat: a taken-over seat that listens on loopback is not offered");
        // The same takeover of a direct-mode seat, which already listens on every interface.
        Environment.SetEnvironmentVariable(StreamingSeatDescriptor.DirectEnvironmentVariable, "1");
        var direct = await RelayWebTransportAsync("seat", WebTransportJoinText, token, launchedBefore: true);
        check(direct.Member == $$"""{"port":{{direct.HubPort}},"certificateHashes":["{{WebTransportHash}}"]}""",
            "seat: a taken-over seat that listens on every interface is offered");
        Environment.SetEnvironmentVariable(StreamingSeatDescriptor.DirectEnvironmentVariable, null);

        // With no UDP socket on the browser port nothing forwards, so a shared-mode seat's port is not named.
        var shared = await RelayWebTransportAsync("shared", WebTransportJoinText, token);
        check(shared.Member is null && shared.Launch["GRC_LIVE_WT_LISTEN"] == $"127.0.0.1:{shared.HubPort}"
            && !shared.Launch.ContainsKey("GRC_LIVE_EXPOSE") && OriginsAsUsual(shared),
            "shared: the seat stays on loopback and accepts no further origin");

        // The saved choice does what the variable does: seat mode needs no UDP socket on the browser port.
        Expect(SessionWebTransportStore.TrySet(SessionWebTransportMode.Seat), "seat is saved");
        var saved = await RelayWebTransportAsync(null, WebTransportJoinText, token);
        check(saved.Member == Member(saved.HubPort)
            && saved.Launch["GRC_LIVE_WT_LISTEN"] == $"0.0.0.0:{saved.HubPort}",
            "a saved seat launches and describes as the variable's seat does");
        Expect(SessionWebTransportStore.TrySet(SessionWebTransportMode.Shared), "shared is saved again");
    }

    private static async Task SessionWebTransportSharingAsync(CancellationToken token, Action<bool, string> check)
    {
        using var seat = SeatPeer();
        await using var udp = ForwardingSocket();
        foreach (var mode in new[] { "seat", "shared" })
        {
            await WithWebTransportRigAsync(mode, token, async rig =>
            {
                var a = await ConnectSessionAsync(rig.Server, token);
                using var first = a.Socket;
                var b = await ConnectSessionAsync(rig.Server, token);
                using var second = b.Socket;
                await Task.WhenAll(SendControlAsync(first, WebTransportJoinText),
                    SendControlAsync(second, WebTransportJoinText));
                await rig.StartPipeAsync(token);
                var streams = await Task.WhenAll(StreamDescriptorAsync(first), StreamDescriptorAsync(second));
                var route = rig.Renderer.RenderStreamSeatRoute;
                check(rig.Launches.Count == 1 && streams.All(stream =>
                    stream.GetProperty("resourceBase").GetString() == "/render-stream/" + route),
                    $"both joins stream the same seat ({mode})");
                if (mode == "seat")
                {
                    check(streams.All(stream => MemberOf(stream) == Member(seat.Local.Port)),
                        "both viewers get the seat's own WebTransport port");
                    await rig.LeaveAsync(first, a.Done, token);
                    await rig.LeaveAsync(second, b.Done, token);
                    return;
                }

                check(streams.Count(stream => MemberOf(stream) == Member(udp.Port)) == 1
                    && streams.Count(stream => MemberOf(stream) is null) == 1,
                    "only one simultaneous join gets shared forwarding");
                var (holder, other) = MemberOf(streams[0]) is null ? (b, a) : (a, b);
                using var client = ClientPeer();
                check(Reaches(client, udp.Port, seat, route), "the holder reaches the seat");
                await rig.LeaveAsync(holder.Socket, holder.Done, token);
                check(!Reaches(udp.Port, seat, route), "the remaining viewer stays on WebSocket");
                var next = await ConnectSessionAsync(rig.Server, token);
                using var socket = next.Socket;
                await SendControlAsync(socket, WebTransportJoinText);
                check(MemberOf(await StreamDescriptorAsync(socket)) == Member(udp.Port)
                    && Reaches(udp.Port, seat, route), "a new join takes the released forwarding");
                await rig.LeaveAsync(other.Socket, other.Done, token);
                check(Reaches(udp.Port, seat, route), "the WebSocket viewer's leave keeps the new entry");
                await rig.LeaveAsync(socket, next.Done, token);
            }, seat.Local.Port, hostPort: udp.Port, generation: true);
        }
    }

    // Shared mode through the host's session code, with plain UDP sockets as the client and the seat's listener.
    private static async Task SessionWebTransportForwardingAsync(CancellationToken token, Action<bool, string> check)
    {
        using var seat = SeatPeer();
        await using var udp = ForwardingSocket();
        Task Rig(Func<WebTransportRig, Task> body)
            => WithWebTransportRigAsync("shared", token, body, seat.Local.Port, hostPort: udp.Port, generation: true);

        await Rig(async rig =>
        {
            check(await OffersWebTransportAsync(rig.Server, token),
                "shared is offered by a server with no listener of its own");

            // The entry is there for a client that has the stream record, and ends with each way a view ends.
            var viewer = await rig.JoinAsync(WebTransportJoinText, token);
            var route = rig.Renderer.RenderStreamSeatRoute;
            check(MemberOf(viewer.Descriptor) == Member(udp.Port), "shared: the client gets the browser port's number");
            check(rig.Launches[0]["GRC_LIVE_WT_LISTEN"] == $"127.0.0.1:{seat.Local.Port}",
                "shared: the seat stays on loopback");
            using var client = ClientPeer();
            check(Reaches(client, udp.Port, seat, route), "shared: the client reaches its seat");

            // A second device shares the game over WebSocket while the first keeps shared forwarding.
            var rival = await rig.JoinAsync(WebTransportJoinText, token);
            check(MemberOf(rival.Descriptor) is null && rig.Launches.Count == 1,
                "the second device shares the original seat over WebSocket");
            using (rival.Socket) await rig.LeaveAsync(rival.Socket, rival.Done, token);
            check(Delivered(client, udp.Port, seat, [0x40, 1]) && Reaches(udp.Port, seat, route),
                "a sharing device leaves the original entry and its flows intact");

            var flowThreads = udp.Threads.Skip(1).ToArray();
            using (viewer.Socket) await rig.LeaveAsync(viewer.Socket, viewer.Done, token);
            check(!Reaches(udp.Port, seat, route), "leave ends the entry");
            check(Delivered(client, udp.Port, seat, [0x40, 2]), "its flows go on, for the client's close");
            Expect(flowThreads.Length > 0 && flowThreads.All(thread => thread.Join(TimeSpan.FromSeconds(5))),
                "the flows of a view that has ended end too");
            check(!Delivered(client, udp.Port, seat, [0x40, 4]), "and then nothing passes");

            var dropped = await rig.JoinAsync(WebTransportJoinText, token);
            check(Reaches(udp.Port, seat, route), "the next connection gets its own entry");
            dropped.Socket.Abort();
            await rig.EndedAsync(dropped.Done, token);
            check(!Reaches(udp.Port, seat, route), "a dropped control connection ends the entry");

            // Both devices stay connected. Exercise the older relay after the second join.
            var older = await rig.JoinAsync(WebTransportJoinText, token);
            var newer = await rig.JoinAsync(WebTransportJoinText, token);
            await SendControlAsync(older.Socket, ListeningInput);
            await UninterruptedResultAsync(older.Socket, "result", token);
            using var again = ClientPeer();
            check(MemberOf(older.Descriptor) == Member(udp.Port) && MemberOf(newer.Descriptor) is null
                && Reaches(again, udp.Port, seat, route), "the first device keeps forwarding beside the second");
            older.Socket.Abort();
            await older.Done.WaitAsync(token);
            check(!Reaches(udp.Port, seat, route), "the original reservation ends with its control connection");
            var next = await rig.JoinAsync(WebTransportJoinText, token);
            using var nextClient = ClientPeer();
            check(MemberOf(next.Descriptor) == Member(udp.Port) && Reaches(nextClient, udp.Port, seat, route),
                "a following device gets the released entry");
            using (newer.Socket) await rig.LeaveAsync(newer.Socket, newer.Done, token);
            check(Delivered(nextClient, udp.Port, seat, [0x40, 3]) && Reaches(udp.Port, seat, route),
                "the reservation keeps working when the WebSocket viewer leaves");
            using (next.Socket) await rig.LeaveAsync(next.Socket, next.Done, token);
            check(!Reaches(udp.Port, seat, route), "its own end removes it");

            // Stopping the server ends the entry.
            var stopped = await rig.JoinAsync(WebTransportJoinText, token);
            using var socket = stopped.Socket;
            check(Reaches(udp.Port, seat, route), "admitted before the server stops");
            var stopping = rig.Server.StopGenerationAsync("test-stop", token);
            while (await SessionWire.ReadAsync(socket, token) is not null) { }
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
            await stopping;
            await rig.EndedAsync(stopped.Done, token);
            check(!Reaches(udp.Port, seat, route), "stopping the server ends the entry");
        });

        // A seat change: the viewer picks another seat, which ends this connection.
        await Rig(async rig =>
        {
            var viewer = await rig.JoinAsync(ProfileJoinText[..^1] + ",\"minor\":1,\"webTransport\":true}", token);
            using var socket = viewer.Socket;
            var route = rig.Renderer.RenderStreamSeatRoute;
            check(Reaches(udp.Port, seat, route), "admitted before the seat change");
            using var choices = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "choices"));
            await SendControlAsync(socket, JsonSerializer.Serialize(new { type = "input", viewGeneration = 1,
                sequence = 1, requestId = 1, displayedRevision = 5, action = new { kind = "seat", id = "seat-4",
                    revision = choices.RootElement.GetProperty("revision").GetUInt32() } }));
            using var picked = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "result"));
            Expect(picked.RootElement.GetProperty("outcome").GetString() == "ok", "the seat pick is taken");
            await rig.EndedAsync(viewer.Done, token);
            check(!Reaches(udp.Port, seat, route), "a seat change ends the entry");
        });

        // Who is admitted, and to which port.
        foreach (var (peer, member, admitted, label) in new[]
        {
            (IPAddress.Loopback.MapToIPv6(), true, true, "an IPv4-mapped peer counts as IPv4"),
            (IPAddress.Parse("10.0.0.2"), true, false, "a datagram from another address is refused"),
            (IPAddress.Parse("fe80::2"), false, false, "another IPv6 peer gets no entry and no member"),
        })
        {
            await Rig(async rig =>
            {
                var viewer = await rig.JoinAsync(WebTransportJoinText, token, from: peer);
                using var socket = viewer.Socket;
                check((MemberOf(viewer.Descriptor) is not null) == member
                    && Reaches(udp.Port, seat, rig.Renderer.RenderStreamSeatRoute) == admitted, label);
                await rig.LeaveAsync(socket, viewer.Done, token);
            });
        }

        // The seat states another port than the one the host gave it.
        await Rig(async rig =>
        {
            var launching = Guid.NewGuid();
            var launched = rig.Manager.EnsureHeadlessAsync(launching, "Alex", token);
            await rig.StartPipeAsync(token);
            Expect(await launched is not null, "the seat is ready");
            rig.Manager.MarkDetached(launching);
            using var elsewhere = SeatPeer();
            Environment.SetEnvironmentVariable("GRC_LIVE_WT_LISTEN", $"127.0.0.1:{elsewhere.Local.Port}");
            var viewer = await rig.JoinAsync(WebTransportJoinText, token);
            using var socket = viewer.Socket;
            var route = rig.Renderer.RenderStreamSeatRoute;
            check(MemberOf(viewer.Descriptor) is null && !Reaches(udp.Port, seat, route)
                && !Reaches(udp.Port, elsewhere, route), "a port the host did not give gets no entry and no member");
            await rig.LeaveAsync(socket, viewer.Done, token);
        });

        // The socket listens but takes no new entry: the offer stands, and the stream is served without.
        udp.StopForwarding();
        await Rig(async rig =>
        {
            var viewer = await rig.JoinAsync(WebTransportJoinText, token);
            using var socket = viewer.Socket;
            check(MemberOf(viewer.Descriptor) is null, "a refused entry leaves no member");
            await rig.LeaveAsync(socket, viewer.Done, token);
        });
    }

    // The choice has one owner: a separately compiled server generation reads it and follows its changes.
    private static async Task SessionWebTransportHotReloadAsync(CancellationToken token, Action<bool, string> check)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "CouchCoop.Mod.HotReload.dll");
        var assembly = Assembly.LoadFrom(path);
        check(assembly.GetType(typeof(SessionWebTransportStore).FullName!) is null
            && assembly.GetType(typeof(SessionWebTransportMode).FullName!) is null,
            "the hot-reload assembly compiles no copy of the choice");
        var logic = assembly.GetType("CouchCoop.Mod.HotReload.CouchCoopHotLogic", throwOnError: true)!;
        using var root = new TempStaticRoot();
        using var manager = new HeadlessClientManager(_ => null, readinessProbe: null, sharedRelay: true,
            registerProcessExit: false, streamingConfig: new("extension", "calibration", NetModule: "net"),
            captureLoadProbe: RenderCaptureLoadProbeTests.NoNativeProbe());
        await using var udp = ForwardingSocket();
        manager.ConfigureConnectionMonitoring(_ => true, () => udp.Port);
        var host = new GenerationHost(new RecordingSpirectlRuntime().NewEnvelopeFactory().RuntimeHost, manager,
            root.Path);
        ICouchCoopHotGeneration Generation(int number)
            => (ICouchCoopHotGeneration)logic.GetMethod("CreateGeneration")!.Invoke(null,
                [host, new HotReloadActivationContext(number, root.Path, path)])!;
        async Task<bool> Offers(ICouchCoopHotGeneration generation)
        {
            var request = "GET /client/session/offer.json?minor=1 HTTP/1.1\r\nHost: 192.168.1.5:13337\r\n\r\n";
            using var stream = new MemoryStream();
            stream.Write(Encoding.ASCII.GetBytes(request));
            stream.Position = 0;
            await ((ICouchCoopAddressedStreamGeneration)generation).ServeAsync(stream, true,
                IPAddress.Parse("10.0.0.2"), token);
            var response = Encoding.UTF8.GetString(stream.ToArray().AsSpan(request.Length));
            Expect(response.StartsWith("HTTP/1.1 200", StringComparison.Ordinal), "the generation serves the offer");
            return response.Contains("\"webTransport\":true", StringComparison.Ordinal);
        }

        var first = Generation(1);
        check(await Offers(first), "a generation reads the default");
        check(SessionWebTransportStore.TrySet(SessionWebTransportMode.Off) && !await Offers(first),
            "a running generation follows a change");
        await first.DisposeAsync();
        var second = Generation(2);
        check(!await Offers(second), "a replaced server reads the same value");
        check(SessionWebTransportStore.TrySet(SessionWebTransportMode.Seat) && await Offers(second),
            "and follows its changes");
        await second.DisposeAsync();
        Expect(SessionWebTransportStore.TrySet(SessionWebTransportMode.Shared), "shared is saved again");
    }

    private sealed record GenerationHost(object RuntimeHost, object? HeadlessManager, string StaticRoot) : IHotServerHost
    {
        public string? ResourceCacheRoot => null;
        public bool IsHeadlessClient => false;
        public void Log(string message) { }
    }

    // A change of the saved choice with the host running: its socket, its server and its seats.
    private static async Task SessionWebTransportLiveChangeAsync(CancellationToken token, Action<bool, string> check)
    {
        using var root = new TempStaticRoot();
        var source = new RecordingSpirectlRuntime();
        var runtime = new CouchCoop.Mod.Runtime.CouchCoopRuntimeHost(new CouchCoop.Mod.Runtime.CouchCoopRuntimeDependencies(
            source, source, source, source, source, source, source, source, source), _ => { });
        var lines = new ConcurrentQueue<string>();
        CouchCoopHostUiServices Services(int port)
            => new(runtime, root.Path, IPAddress.Loopback, port, lines.Enqueue, deferDiscoveryServices: true);
        static async Task<BrowserPortUdpSocket> DiscoverAsync(CouchCoopHostUiServices services)
        {
            services.StartDiscoveryServices();
            await services.DiscoveryServicesReady;
            return services.BrowserPortUdpSocket!;
        }
        static void Save(SessionWebTransportMode mode)
            => Expect(SessionWebTransportStore.TrySet(mode), $"{mode} is saved");

        using var seat = SeatPeer();
        static bool Admits(BrowserPortUdpSocket udp, SessionUdpForwarderTests.Peer seat)
        {
            using var entry = udp.Forwarder?.Add(SessionWebTransport.Prefix(new string('d', 32)), seat.Local.Port,
                IPAddress.Loopback);
            return entry is not null;
        }

        Save(SessionWebTransportMode.Off);
        await using (var services = Services(FreePort()))
        {
            await services.StartAsync(token);
            var udp = await DiscoverAsync(services);
            var port = udp.Port;
            check(!Admits(udp, seat), "off: the host's socket takes no entry");
            foreach (var (mode, admits) in new[]
            {
                (SessionWebTransportMode.Shared, true), (SessionWebTransportMode.Seat, false),
                (SessionWebTransportMode.Shared, true), (SessionWebTransportMode.Off, false),
            })
            {
                Save(mode);
                check(Admits(udp, seat) == admits && ReferenceEquals(services.BrowserPortUdpSocket, udp)
                    && udp.IsListening && udp.Port == port, $"{mode}: followed on the same socket");
            }

            await services.StopDiscoveryServicesAsync();
            udp = await DiscoverAsync(services);
            check(!Admits(udp, seat), "a restarted discovery reads the choice");
            Save(SessionWebTransportMode.Shared);
            check(Admits(udp, seat), "and follows it");

            // A session through the running host: seat, the client's datagrams and the choice changing under it.
            Task Rig(Func<WebTransportRig, Task> body)
                => WithWebTransportRigAsync(null, token, body, seat.Local.Port, hostPort: udp.Port, generation: true);
            await Rig(async rig =>
            {
                var viewer = await rig.JoinAsync(WebTransportJoinText, token);
                var route = rig.Renderer.RenderStreamSeatRoute;
                check(MemberOf(viewer.Descriptor) == Member(udp.Port), "shared: admitted");
                Save(SessionWebTransportMode.Off);
                using var client = ClientPeer();
                check(Reaches(client, udp.Port, seat, route),
                    "off between the descriptor and the first datagram: it connects");
                check(Delivered(client, udp.Port, seat, [0x40, 1]) && Reaches(udp.Port, seat, route),
                    "a connected session stays, further flows included");
                check(!await OffersWebTransportAsync(rig.Server, token), "off is no longer offered");
                using (viewer.Socket) await rig.LeaveAsync(viewer.Socket, viewer.Done, token);

                var next = await rig.JoinAsync(WebTransportJoinText, token);
                check(MemberOf(next.Descriptor) is null && !Reaches(udp.Port, seat, route),
                    "the next join follows off");
                using (next.Socket) await rig.LeaveAsync(next.Socket, next.Done, token);

                Save(SessionWebTransportMode.Shared);
                var again = await rig.JoinAsync(WebTransportJoinText, token);
                check(MemberOf(again.Descriptor) == Member(udp.Port) && Reaches(udp.Port, seat, route),
                    "and then shared again");
                Save(SessionWebTransportMode.Seat);
                check(Reaches(udp.Port, seat, route), "seat: a connected session keeps its entry");
                using (again.Socket) await rig.LeaveAsync(again.Socket, again.Done, token);
                check(!Reaches(udp.Port, seat, route), "which ends with it");
                var reused = await rig.JoinAsync(WebTransportJoinText, token);
                check(MemberOf(reused.Descriptor) is null, "seat: a seat launched under shared stays on loopback");
                using (reused.Socket) await rig.LeaveAsync(reused.Socket, reused.Done, token);
            });

            Save(SessionWebTransportMode.Off);
            await Rig(async rig =>
            {
                var first = await rig.JoinAsync(WebTransportJoinText, token);
                var route = rig.Renderer.RenderStreamSeatRoute;
                check(MemberOf(first.Descriptor) is null && rig.Launches[0]["GRC_LIVE_WT_CONGESTION"] == "bbr",
                    "off: a seat launched without WebTransport, sending with BBR all the same");
                using (first.Socket) await rig.LeaveAsync(first.Socket, first.Done, token);
                Save(SessionWebTransportMode.Shared);
                var shared = await rig.JoinAsync(WebTransportJoinText, token);
                check(MemberOf(shared.Descriptor) == Member(udp.Port) && Reaches(udp.Port, seat, route),
                    "that seat serves a shared join");
                using (shared.Socket) await rig.LeaveAsync(shared.Socket, shared.Done, token);
                Save(SessionWebTransportMode.Seat);
                var exposed = await rig.JoinAsync(WebTransportJoinText, token);
                check(MemberOf(exposed.Descriptor) is null, "and is not offered for seat, listening on loopback");
                using (exposed.Socket) await rig.LeaveAsync(exposed.Socket, exposed.Done, token);
            });
        }

        // A browser port whose UDP side is taken: the host offers nothing over it and says so once.
        Save(SessionWebTransportMode.Shared);
        var taken = FreePort();
        using var occupant = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            { ExclusiveAddressUse = true };
        occupant.Bind(new IPEndPoint(IPAddress.Any, taken));
        lines.Clear();
        await using (var services = Services(taken))
        {
            await services.StartAsync(token);
            var udp = await DiscoverAsync(services);
            Save(SessionWebTransportMode.Off);
            Save(SessionWebTransportMode.Shared);
            check(!udp.IsListening && udp.Forwarder is null
                && lines.Count(line => line.Contains("session-webtransport-unavailable", StringComparison.Ordinal)) == 1,
                "an unbound socket forwards nothing and is logged once");
        }
    }

    // The host's services put the forwarder on the discovery socket only for shared, which nothing chosen means.
    private static async Task SessionWebTransportDiscoveryAsync(CancellationToken token, Action<bool, string> check)
    {
        using var root = new TempStaticRoot();
        var source = new RecordingSpirectlRuntime();
        var runtime = new CouchCoop.Mod.Runtime.CouchCoopRuntimeHost(new CouchCoop.Mod.Runtime.CouchCoopRuntimeDependencies(
            source, source, source, source, source, source, source, source, source), _ => { });
        foreach (var mode in new[] { null, "seat", "shared", "off" })
        {
            Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, mode);
            await using var services = new CouchCoopHostUiServices(runtime, root.Path, IPAddress.Loopback,
                FreePort(), _ => { }, deferDiscoveryServices: true);
            await services.StartAsync(token);
            services.StartDiscoveryServices();
            await services.DiscoveryServicesReady;
            var udp = services.BrowserPortUdpSocket!;
            check(udp.IsListening && (udp.Forwarder is not null) == (mode is null or "shared") && udp.Threads.Count == 1,
                $"the discovery socket forwards only for shared ({mode ?? "unset"})");
        }
        Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, null);
    }
}
