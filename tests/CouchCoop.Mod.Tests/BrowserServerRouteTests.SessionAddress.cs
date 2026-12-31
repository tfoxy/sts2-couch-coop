using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;
using static TestAssert.InvalidOperation;

// Which addresses a session page over plain HTTP may use. The connection's local address is injected, so that no
// VPN and no public adapter is needed; one case goes through a real socket of the shipped host.
internal sealed partial class BrowserServerRouteTests
{
    private const string HomeAddress = "192.168.1.5";
    private const string HomePeer = "10.0.0.2";
    private const string VpnAddress = "100.64.1.2";
    private const string VpnPeer = "100.100.0.1";
    private const string PublicAddress = "203.0.113.20";
    private const string PublicPeer = "203.0.113.9";

    private static void SessionAddressRules(Action<bool, string> check)
    {
        var name = Environment.MachineName;
        var mdns = QrHostOptions.ToMdnsHostName(name)![..^".local".Length];
        void Rule(bool expected, string peer, string? local, string authority)
            => check(LocalSessionHttp.Allows(IPAddress.Parse(peer), authority,
                    local is null ? null : IPAddress.Parse(local)) == expected,
                $"{(expected ? "accept" : "refuse")} Host {authority} from {peer} at {local ?? "no local address"}");

        foreach (var authority in new[] { name, name + ":13337", name.ToUpperInvariant(), name.ToLowerInvariant(), mdns,
            mdns.ToUpperInvariant() + ":13337" })
            Rule(true, HomePeer, HomeAddress, authority);
        foreach (var authority in new[] { "localhost", "localhost:13337", "LocalHost" })
        {
            Rule(true, "127.0.0.1", "127.0.0.1", authority);
            Rule(true, "::ffff:127.0.0.1", "::ffff:127.0.0.1", authority);
            Rule(true, "::1", "::1", authority);
        }
        Rule(true, HomePeer, VpnAddress, VpnAddress);
        Rule(true, VpnPeer, VpnAddress, VpnAddress + ":13337");
        Rule(true, VpnPeer, VpnAddress, name);
        Rule(true, "::ffff:" + VpnPeer, "::ffff:" + VpnAddress, VpnAddress);
        foreach (var authority in new[] { PublicAddress, PublicAddress + ":13337", name, mdns })
            Rule(true, PublicPeer, PublicAddress, authority);
        // A home device keeps every form, wherever the connection arrived.
        foreach (var authority in new[] { PublicAddress, HomeAddress, "127.0.0.1", "game.local", name })
            Rule(true, HomePeer, PublicAddress, authority);
        foreach (var local in new[] { HomeAddress, null })
        foreach (var authority in new[] { HomeAddress, "game.local", name + ".local" })
            Rule(true, HomePeer, local, authority);

        foreach (var authority in new[] { "another-pc", name + "x", "x" + name, name + ".example", "x." + name,
            name + ".", name + ":0", name + ":", name + "/path", "user@" + name, "localhost", PublicAddress, VpnAddress })
            Rule(false, HomePeer, HomeAddress, authority);
        foreach (var authority in new[] { "100.64.1.3", "100.064.1.2", "0144.0100.1.2", "100.64.258", "0x64.64.1.2",
            "1681916162", VpnAddress + ":0", VpnAddress + ".", "localhost", "[::1]", "[::ffff:" + VpnAddress + "]" })
            Rule(false, HomePeer, VpnAddress, authority);
        Rule(false, "::1", "::1", "[::1]");
        Rule(false, "2001:db8::9", "2001:db8::1", "[2001:db8::1]");
        Rule(false, "2001:db8::9", "2001:db8::1", name);
        // Forwarded to a private address by a router: nothing the request says can admit a public device.
        foreach (var local in new[] { HomeAddress, "10.0.0.1", "172.16.0.1", "169.254.3.4", "127.0.0.1" })
        foreach (var authority in new[] { local, name, "localhost", "game.local", HomeAddress, PublicAddress })
            Rule(false, PublicPeer, local, authority);
        foreach (var authority in new[] { HomeAddress, "127.0.0.1", "10.0.0.1", "game.local", name + ".local",
            "localhost", "203.0.113.21", VpnAddress, "another-pc", name + "x" })
            Rule(false, PublicPeer, PublicAddress, authority);
        // Without a local address (a seat's pipe, the data channel) only the home forms from a home device remain.
        foreach (var authority in new[] { "localhost", name, mdns, VpnAddress, PublicAddress })
            Rule(false, "127.0.0.1", null, authority);
        foreach (var authority in new[] { HomeAddress, "game.local", name })
            Rule(false, PublicPeer, null, authority);

        check(LocalSessionHttp.IsMachineName("living-room", "Living_Room")
                && LocalSessionHttp.IsMachineName("living_room", "Living_Room")
                && !LocalSessionHttp.IsMachineName("living-room.local", "Living_Room")
                && !LocalSessionHttp.IsMachineName("living", "Living_Room"),
            "the PC's name, also as its .local name spells it");
    }

    // One request on a real loopback pair, served as if it had arrived at the given local address.
    private static async Task<string> RequestAtAsync(CouchCoopBrowserServer server, CancellationToken token,
        string peer, string? local, string authority, string path, string? origin = null, bool upgrade = false)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
        using var accepted = await listener.AcceptTcpClientAsync(token);
        var request = $"GET {path} HTTP/1.1\r\nHost: {authority}\r\nAuthorization: Bearer test-token\r\n"
            + (origin is null ? "" : $"Origin: {origin}\r\n")
            + (upgrade ? "Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n"
                : "Connection: close\r\n") + "\r\n";
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(request), token);
        await server.ServeAsync(accepted.GetStream(), false, IPAddress.Parse(peer), token, bodyEndsAtEof: false,
            local is null ? null : IPAddress.Parse(local));
        accepted.Close();
        using var output = new MemoryStream();
        await client.GetStream().CopyToAsync(output, token);
        return Encoding.Latin1.GetString(output.ToArray());
    }

    // As a browser spells them: it sends a host name in lower case.
    private static (string Peer, string Local, string Authority)[] NewSessionAddresses() =>
    [
        ("127.0.0.1", "127.0.0.1", "localhost:13337"),
        (HomePeer, HomeAddress, Environment.MachineName.ToLowerInvariant() + ":13337"),
        (VpnPeer, VpnAddress, VpnAddress + ":13337"),
        (PublicPeer, PublicAddress, PublicAddress + ":13337"),
        (PublicPeer, PublicAddress, Environment.MachineName.ToLowerInvariant() + ":13337"),
    ];

    private static async Task SessionAddressRoutesAsync(CancellationToken token, Action<bool, string> check)
    {
        var previous = Environment.GetEnvironmentVariable("COUCHCOOP_LEGACY_PAGE");
        var host = new SessionHost();
        try
        {
            await WithSessionServerAsync(host, async (server, _, _) =>
            {
                foreach (var (peer, local, authority) in NewSessionAddresses())
                {
                    var origin = "http://" + authority;
                    var where = $"{authority} from {peer} at {local}";
                    foreach (var path in new[] { "/client/session/offer.json", "/client/session/profile.json" })
                    {
                        var response = await RequestAtAsync(server, token, peer, local, authority, path, origin);
                        check(response.StartsWith("HTTP/1.1 200")
                            && response.Contains($"Access-Control-Allow-Origin: {origin}\r\n"), $"{path} at {where}");
                    }
                    // 410: admitted, then no such seat. 403 would be the address rule.
                    check((await RequestAtAsync(server, token, peer, local, authority, "/render-stream/unknown/ws", origin))
                        .StartsWith("HTTP/1.1 410"), $"stream route at {where}");

                    var link = await ConnectSessionAsync(server, token, secure: false, origin: origin,
                        from: IPAddress.Parse(peer), authority: authority, at: IPAddress.Parse(local));
                    using var socket = link.Socket;
                    await SendControlAsync(socket, ProfileJoinText);
                    using var stream = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "stream"));
                    check(stream.RootElement.GetProperty("descriptor").GetProperty("resourceBase").GetString()
                        == "/render-stream/" + host.RenderStreamSeatRoute, $"control socket joins at {where}");
                    await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
                    await link.Done.WaitAsync(token);
                }

                // Each refused address also sends the Origin a page there would have; without one the stream routes
                // take the request for a native viewer's. With the older page on, the stream keeps that page's rule.
                Environment.SetEnvironmentVariable("COUCHCOOP_LEGACY_PAGE", "0");
                var name = Environment.MachineName;
                foreach (var (peer, local, authority) in new (string, string?, string)[]
                {
                    (HomePeer, HomeAddress, "another-pc"), (HomePeer, HomeAddress, name + "x"),
                    (HomePeer, HomeAddress, "localhost"), (PublicPeer, HomeAddress, HomeAddress),
                    (PublicPeer, HomeAddress, name), (PublicPeer, PublicAddress, HomeAddress),
                    (PublicPeer, PublicAddress, "game.local"), (PublicPeer, PublicAddress, "localhost"),
                    (HomePeer, VpnAddress, "100.64.1.3"), (HomePeer, VpnAddress, "100.064.1.2"),
                    (HomePeer, VpnAddress, "1681916162"), (HomePeer, VpnAddress, VpnAddress + ":0"),
                    ("::1", "::1", "[::1]"), (PublicPeer, null, name),
                })
                    foreach (var (path, upgrade) in new[] { ("/client/session/offer.json", false),
                        (SessionWire.Control, true), ("/render-stream/unknown/ws", false) })
                        check((await RequestAtAsync(server, token, peer, local, authority, path,
                                "http://" + authority.ToLowerInvariant(), upgrade))
                            .StartsWith("HTTP/1.1 403"), $"{path} refuses Host {authority} from {peer} at {local ?? "none"}");
                foreach (var (peer, local, authority) in NewSessionAddresses())
                    foreach (var path in new[] { "/client/session/offer.json", "/render-stream/unknown/ws" })
                        check((await RequestAtAsync(server, token, peer, local, authority, path, "http://foreign.invalid"))
                            .StartsWith("HTTP/1.1 403"), $"{path} refuses a foreign Origin at {authority}");
            });
        }
        finally { Environment.SetEnvironmentVariable("COUCHCOOP_LEGACY_PAGE", previous); }
    }

    // A session client behind the public host: its control, its stream and the stream's files reach the seat.
    private static async Task SessionAddressRelayAsync(CancellationToken token, Action<bool, string> check)
    {
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RunRead = () => false,
            CapRead = () => 4,
            RosterRead = () => PlayerNameRosterTests.Lobby(new RosterLobbySeat("p:1002", "Alex", null, true)),
        };
        var previousOrigins = Environment.GetEnvironmentVariable("GRC_LIVE_ALLOWED_ORIGINS");
        var previousLegacy = Environment.GetEnvironmentVariable("COUCHCOOP_LEGACY_PAGE");
        Environment.SetEnvironmentVariable("GRC_LIVE_ALLOWED_ORIGINS", "http://127.0.0.1:13337");
        Environment.SetEnvironmentVariable("COUCHCOOP_LEGACY_PAGE", "0");
        using var hub = new TcpListener(IPAddress.Loopback, 0);
        hub.Start();
        using var stopHub = CancellationTokenSource.CreateLinkedTokenSource(token);
        var serving = ServeAddressHubAsync(hub, stopHub.Token);
        try
        {
            var launched = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var manager = new HeadlessClientManager(slot =>
            {
                launched.TrySetResult(slot);
                return new HeadlessConnectionLifecycleTests.FakeProcess(41000 + slot);
            }, readinessProbe: null, sharedRelay: true, registerProcessExit: false,
                streamingConfig: new("extension", "calibration"), captureLoadProbe: RenderCaptureLoadProbeTests.NoNativeProbe());
            manager.ConfigureConnectionMonitoring(_ => true, () => 12345);
            await WithSessionServerAsync(new SessionHost(), async (server, _, access) =>
            {
                using var root = new TempStaticRoot();
                var screen = new SessionHost { Port = ((IPEndPoint)hub.LocalEndpoint).Port };
                await using var seat = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                    new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
                    isHeadlessClient: true, rendererSwapHost: screen, hostBrowserAccess: access);
                await seat.StartAsync();

                const string authority = VpnAddress + ":13337";
                const string origin = "http://" + authority;
                var link = await ConnectSessionAsync(server, token, secure: false, origin: origin,
                    from: IPAddress.Parse(VpnPeer), authority: authority, at: IPAddress.Parse(VpnAddress));
                using var socket = link.Socket;
                await SendControlAsync(socket, ProfileJoinText);
                var started = await StartSessionPipeAsync(manager, await launched.Task.WaitAsync(token), screen, seat);
                await using var pipe = started.Pipe;
                using var message = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "stream"));
                var descriptor = message.RootElement.GetProperty("descriptor");
                var resourceBase = descriptor.GetProperty("resourceBase").GetString()!;
                check(resourceBase == "/render-stream/" + screen.RenderStreamSeatRoute,
                    "a session client at a VPN address gets its seat's descriptor");

                var resource = $"{resourceBase}/resources/sha256/{new string('a', 64)}";
                foreach (var (peer, local, host) in NewSessionAddresses())
                {
                    var same = "http://" + host;
                    var response = await RequestAtAsync(server, token, peer, local, host, resource, same);
                    check(response.StartsWith("HTTP/1.1 200") && response.EndsWith("abc", StringComparison.Ordinal),
                        $"a stream file through the relay to the seat at {host} from {peer}: {response}");
                    var viewer = await ConnectSessionAsync(server, token, secure: false, origin: same,
                        from: IPAddress.Parse(peer), path: descriptor.GetProperty("url").GetString()!, authority: host,
                        at: IPAddress.Parse(local));
                    using var stream = viewer.Socket;
                    var bytes = new byte[8];
                    var read = await stream.ReceiveAsync(bytes.AsMemory(), token);
                    check(read.MessageType == WebSocketMessageType.Binary && bytes.AsSpan(0, read.Count).SequenceEqual("abc"u8),
                        $"the stream through the relay to the seat at {host} from {peer}");
                    await stream.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
                    await viewer.Done.WaitAsync(token);
                }
                foreach (var (peer, local, host) in new[] { (PublicPeer, HomeAddress, HomeAddress),
                    (PublicPeer, PublicAddress, "game.local"), (HomePeer, HomeAddress, "another-pc") })
                    check((await RequestAtAsync(server, token, peer, local, host, resource, "http://" + host))
                        .StartsWith("HTTP/1.1 403"),
                        $"the relay refuses Host {host} from {peer} at {local}");
                await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
                await link.Done.WaitAsync(token);
            }, manager: manager, facts: facts);
        }
        finally
        {
            stopHub.Cancel();
            await serving;
            Environment.SetEnvironmentVariable("GRC_LIVE_ALLOWED_ORIGINS", previousOrigins);
            Environment.SetEnvironmentVariable("COUCHCOOP_LEGACY_PAGE", previousLegacy);
        }
    }

    // Stands in for the seat's private stream hub: "abc" as a file, or as the one message of a stream.
    private static async Task ServeAddressHubAsync(TcpListener hub, CancellationToken token)
    {
        var connections = new List<Task>();
        try
        {
            while (true)
            {
                var peer = await hub.AcceptTcpClientAsync(token);
                connections.Add(ServeAsync(peer));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        await Task.WhenAll(connections);

        async Task ServeAsync(TcpClient peer)
        {
            using (peer)
                try
                {
                    var stream = peer.GetStream();
                    if (await CouchCoopHttpRequest.TryReadAsync(stream, token) is not { } request) return;
                    if (!request.IsWebSocketUpgrade)
                    {
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\nabc"u8.ToArray(), token);
                        return;
                    }
                    var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(
                        request.Header("Sec-WebSocket-Key") + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\n"
                        + $"Upgrade: websocket\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), token);
                    using var socket = WebSocket.CreateFromStream(stream, true, null, TimeSpan.Zero);
                    await socket.SendAsync("abc"u8.ToArray(), WebSocketMessageType.Binary, true, token);
                    var buffer = new byte[64];
                    while ((await socket.ReceiveAsync(buffer.AsMemory(), token)).MessageType != WebSocketMessageType.Close) { }
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
                }
                catch (Exception error) when (error is IOException or WebSocketException or OperationCanceledException) { }
        }
    }

    // The shipped host owns its own accept loop: the connection's local address has to reach the rule from there.
    private static async Task SessionAddressSocketAsync(CancellationToken token, Action<bool, string> check)
    {
        HostReachabilityWatch.Shared.ResetForTests();
        try
        {
            using var root = new TempStaticRoot();
            await using var host = new HotReloadableBrowserServerHost(
                new RecordingSpirectlRuntime().NewEnvelopeFactory().RuntimeHost, root.Path, IPAddress.Loopback,
                preferredPort: TestPorts.ReserveEphemeralPort(), log: _ => { });
            var port = (await host.StartAsync()).Port;
            async Task<string> Get(string authority)
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port, token);
                await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                    $"GET /client/session/offer.json HTTP/1.1\r\nHost: {authority}:{port}\r\nConnection: close\r\n\r\n"), token);
                using var output = new MemoryStream();
                await client.GetStream().CopyToAsync(output, token);
                return Encoding.Latin1.GetString(output.ToArray());
            }

            var local = await Get("localhost");
            check(local.StartsWith("HTTP/1.1 200"), $"the shipped host answers localhost on loopback: {local}");
            check((await Get("another-pc")).StartsWith("HTTP/1.1 403"), "the shipped host refuses another name");
        }
        finally { HostReachabilityWatch.Shared.ResetForTests(); }
    }
}
