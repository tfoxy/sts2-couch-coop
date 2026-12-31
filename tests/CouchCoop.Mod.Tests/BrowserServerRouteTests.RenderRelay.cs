using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private static int _relayAssertions;

    private static void RelayExpect(bool condition, string label)
    {
        Expect(condition, label);
        _relayAssertions++;
    }

    internal static async Task RunRenderRelayRoutesAsync()
    {
        _relayAssertions = 0;
        const string client = "https://client.example";
        var previousClient = Environment.GetEnvironmentVariable("COUCHCOOP_CLIENT_ORIGIN");
        Environment.SetEnvironmentVariable("COUCHCOOP_CLIENT_ORIGIN", client);
        var oldOrigins = Environment.GetEnvironmentVariable("GRC_LIVE_ALLOWED_ORIGINS");
        var oldCheck = Environment.GetEnvironmentVariable(CouchCoopWebOrigin.OriginCheckEnvironmentVariable);
        Environment.SetEnvironmentVariable("GRC_LIVE_ALLOWED_ORIGINS", "http://127.0.0.1:13337");
        Environment.SetEnvironmentVariable(CouchCoopWebOrigin.OriginCheckEnvironmentVariable, null);
        try
        {
            await CouchCoopGameFactsTests.WithSourceAsync(new CouchCoopGameFactsTests.FakeFacts(), async () =>
            {
                await AssertEveryScreenRelayContinuityAsync();
                await using var fixture = await RenderRelayFixture.StartAsync();
                var route = fixture.Host.RenderStreamSeatRoute;
                var resource = $"/render-stream/{route}/resources/sha256/{new string('a', 64)}";
                var body = new byte[] { 0x28, 0xb5, 0x2f, 0xfd, 0, 255, 128, 1 };
                fixture.Response = "HTTP/1.1 200 OK\r\nContent-Length: 8\r\nContent-Type: application/octet-stream\r\nContent-Encoding: zstd\r\nETag: \"abc\"\r\nCache-Control: public, max-age=86400\r\nVary: Accept-Encoding\r\nAccess-Control-Allow-Origin: http://127.0.0.1:13337\r\nAccess-Control-Allow-Credentials: true\r\n\r\n";
                fixture.Body = body;
                RelayExpect(CouchCoopWebOrigin.AllowsClient(null) && CouchCoopWebOrigin.AllowsClient(client)
                    && !CouchCoopWebOrigin.AllowsClient(client + "/path")
                    && !CouchCoopWebOrigin.AllowsClient(CouchCoopWebOrigin.DefaultOrigin)
                    && !CouchCoopWebOrigin.AllowsClient("https://client.example.invalid"),
                    "layered entry accepts native and the dedicated browser origin only");
                RelayExpect(!CouchCoopWebOrigin.IsAllowedWebSocketOrigin(client, "relay.test:13337"),
                    "the dedicated client origin does not authorize the legacy socket");
                var local = await fixture.GetAsync(resource, origin: client, host: "192.168.1.5:13337");
                var localText = Encoding.ASCII.GetString(local);
                RelayExpect(localText.StartsWith("HTTP/1.1 200") && local.AsSpan(local.Length - body.Length).SequenceEqual(body)
                    && localText.Contains("Access-Control-Allow-Origin: " + client + "\r\n"), "HTTP client resource through the seat pipe");
                RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource, origin: client))
                    .StartsWith("HTTP/1.1 403"), "HTTP client relay requires a local literal Host");
                RelayExpect(Encoding.ASCII.GetString(await fixture.SecureGetAsync(resource, client))
                    .Contains("Access-Control-Allow-Origin: " + client + "\r\n"), "dedicated origin gets resource CORS");
                RelayExpect(Encoding.ASCII.GetString(await fixture.SecureGetAsync("/client/session/control", "https://foreign.invalid", upgrade: true))
                    .StartsWith("HTTP/1.1 403"), "foreign control upgrade is refused");
                RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync("/client/session/offer.json", origin: client))
                    .StartsWith("HTTP/1.1 403"), "HTTP session routes reject a hostname");
                RelayExpect(Encoding.ASCII.GetString(await fixture.SecureGetAsync("/client/session/control", null,
                    upgrade: true, directSeat: true)).StartsWith("HTTP/1.1 403"), "direct native seat control requires the host pipe");
                RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(SessionWire.Control, origin: client,
                    host: "127.0.0.1", upgrade: true, directSeat: true)).StartsWith("HTTP/1.1 403"),
                    "HTTP clients cannot enter a seat directly");
                var offer = Encoding.ASCII.GetString(await fixture.SecureGetAsync("/client/session/offer.json", client));
                RelayExpect(offer.StartsWith("HTTP/1.1 200") && offer.Contains("Access-Control-Allow-Origin: " + client)
                    && offer.Contains("application/json") && offer.Contains("\"sessionVersion\":1"), "session offer is readable JSON");
                var missing = Encoding.ASCII.GetString(await fixture.SecureGetAsync("/client/session/missing.json", client));
                RelayExpect(missing.StartsWith("HTTP/1.1 404") && !missing.Contains("spa-index"), "missing session JSON never returns HTML");
                var preflight = Encoding.ASCII.GetString(await fixture.SecureGetAsync("/client/session/offer.json", client, "OPTIONS"));
                RelayExpect(preflight.StartsWith("HTTP/1.1 204") && preflight.Contains("Access-Control-Allow-Origin: " + client + "\r\n"),
                    "preflight reflects the dedicated client origin");
                var response = await fixture.GetAsync(resource);
                var text = Encoding.Latin1.GetString(response);
                RelayExpect(response.AsSpan(response.Length - body.Length).SequenceEqual(body), "compressed bytes stream unchanged through the pipe");
                RelayExpect(text.Contains("Content-Encoding: zstd") && text.Contains("ETag: \"abc\"") && text.Contains("Cache-Control: public"), "encoding and cache validators survive");
                RelayExpect(text.Contains("Access-Control-Allow-Origin: " + CouchCoopWebOrigin.DefaultOrigin + "\r\n")
                    && !text.Contains("Access-Control-Allow-Credentials") && text.Contains("Vary: Accept-Encoding, Origin"), "CORS reflects the original validated public origin once");
                RelayExpect(fixture.LastRequest!.Path == "/resources/sha256/" + new string('a', 64)
                    && fixture.LastRequest.Header("Origin") == "http://127.0.0.1:13337"
                    && fixture.LastRequest.Header("Connection") == "close"
                    && fixture.LastRequest.Header("Authorization") == "Bearer test-token", "private forwarding fixes target, origin and connection while preserving authorization");

                fixture.Response = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Encoding: gzip\r\n\r\n";
                fixture.Body = "3\r\nabc\r\n2\r\nde\r\n0\r\n\r\n"u8.ToArray();
                response = await fixture.GetAsync(resource);
                RelayExpect(Encoding.ASCII.GetString(response).EndsWith("3\r\nabc\r\n2\r\nde\r\n0\r\n\r\n"), "chunked resource streams without decompression");
                fixture.Response = "HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nAccess-Control-Allow-Headers: authorization\r\n\r\n";
                fixture.Body = [];
                text = Encoding.ASCII.GetString(await fixture.GetAsync(resource, "OPTIONS"));
                RelayExpect(text.StartsWith("HTTP/1.1 204") && text.Contains("Access-Control-Allow-Headers: authorization,")
                    && fixture.LastRequest!.Method == "OPTIONS", "authorization preflight traverses the authenticated pipe");
                RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource, "HEAD")).StartsWith("HTTP/1.1 405"), "HEAD is refused before the hub");
                RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource, origin: "https://foreign.invalid")).StartsWith("HTTP/1.1 403"), "foreign origin is refused before rewriting");
                RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource.Replace(route!, new string('b', 32)))).StartsWith("HTTP/1.1 410"), "the host refuses an unknown seat route");
                RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource.Replace(route!, new string('b', 32)), directSeat: true)).StartsWith("HTTP/1.1 410"), "the seat independently validates its own launched route");
                RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource + "?upstream=http://elsewhere")).StartsWith("HTTP/1.1 410"), "query selectors cannot choose an upstream");
                fixture.Host.ListenOverride = "192.0.2.1:80";
                RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource)).StartsWith("HTTP/1.1 502"), "a non-loopback upstream is refused before connecting");
                fixture.Host.ListenOverride = null;
                fixture.Host.State = "arming";
                RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource)).StartsWith("HTTP/1.1 410"), "unarmed resources are refused");
                fixture.Host.State = "armed";
                fixture.Response = "HTTP/1.1 401 Unauthorized\r\nContent-Length: 3\r\nCache-Control: public, max-age=999\r\nWWW-Authenticate: Bearer\r\n\r\n";
                fixture.Body = "bad"u8.ToArray();
                text = Encoding.ASCII.GetString(await fixture.GetAsync($"/render-stream/{route}/ws", upgrade: true));
                RelayExpect(text.StartsWith("HTTP/1.1 401") && text.Contains("Cache-Control: no-store") && text.EndsWith("bad")
                    && text.Contains("WWW-Authenticate: Bearer"), "valid WebSocket refusal preserves status and body without caching");
                fixture.Response = "not-http\r\n\r\n";
                fixture.Body = [];
                RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource)).StartsWith("HTTP/1.1 502"), "malformed upstream response becomes 502");
                fixture.Response = "HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: invalid\r\n\r\n";
                RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync($"/render-stream/{route}/ws", upgrade: true)).StartsWith("HTTP/1.1 502"), "malformed upgrade becomes 502");
                fixture.Response = "HTTP/1.1 302 Found\r\nLocation: http://elsewhere.invalid/\r\nContent-Length: 0\r\n\r\n";
                RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource)).StartsWith("HTTP/1.1 302"), "redirect is forwarded without following it");
                fixture.OnRequest = () => fixture.Host.Token = new string('e', 64);
                fixture.Response = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n";
                RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource)).StartsWith("HTTP/1.1 502"), "arm replacement fences a pending response");
                fixture.OnRequest = null;
                RelayExpect(fixture.SeatAlive, "render refusals and upstream failures never retire the managed seat");
                await fixture.AssertWebSocketAsync(CouchCoopWebOrigin.DefaultOrigin);
                await fixture.AssertWebSocketAsync(client);
                using (new EnvScope("COUCHCOOP_LEGACY_PAGE", "0"))
                {
                    await fixture.AssertWebSocketAsync($"http://127.0.0.1:{fixture.PublicUri.Port}");
                    fixture.Response = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n";
                    RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource, origin: "http://game.local:13337",
                        host: "game.local:13337")).StartsWith("HTTP/1.1 200"), "hosted stream resources reach the private seat");
                }
                await AssertRenderRelayDeadlineAndEofAsync();
                await AssertRelayFramingAsync();
                await AssertRelayWaitsForUpstreamReadAsync();
                await AssertRelayDeadlineCoversBufferedBytesAsync();
                await AssertRendererNegotiationAsync(fixture);
                await AssertHostSelfRelayAsync(fixture);
                await AssertHostSelfRelayAccessAsync(fixture);
                await AssertHostSelfRendererAsync(fixture);
                await AssertHostRelayOfferAsync(fixture.Host);
                await AssertUpstreamNoDelayAsync();
                await AssertSeatRenderAdmissionAsync(fixture);
                await AssertSeatStreamDirectAsync(fixture);
                fixture.ExitSeat();
                RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource)).StartsWith("HTTP/1.1 410"), "an exited seat's public route is unavailable");
                await AssertExitedSeatStreamAsync(fixture);
                Console.WriteLine($"render-stream relay: {_relayAssertions} assertions passed.");
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("COUCHCOOP_CLIENT_ORIGIN", previousClient);
            Environment.SetEnvironmentVariable("GRC_LIVE_ALLOWED_ORIGINS", oldOrigins);
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.OriginCheckEnvironmentVariable, oldCheck);
        }
    }

    // Nagle on the hub socket held every viewer ack until the hub's next frame: one host frame per credit round trip.
    private static async Task AssertUpstreamNoDelayAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var accept = listener.AcceptTcpClientAsync();
            using var upstream = await RenderStreamRelay.ConnectUpstreamAsync(IPAddress.Loopback, port, CancellationToken.None);
            using var accepted = await accept;
            RelayExpect(upstream.Connected, "the relay's hub socket connects");
            RelayExpect(upstream.NoDelay, "the relay's hub socket sends without Nagle delay");
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task AssertHostRelayOfferAsync(RelayRendererHost relay)
    {
        using var root = new TempStaticRoot();
        var runtime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.MultiplayerRun };
        using var manager = new HeadlessClientManager(_ => null, registerProcessExit: false,
            streamingConfig: new StreamingSeatLaunch.Config("/capture/renderer.gdextension", "/capture/calibration.json"));
        manager.StreamingSeatLanContext = () => new StreamingSeatLan.Context([], null, null, null);
        await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path), new CapturingAssetAdapter(),
            runtime.NewEnvelopeFactory(), preferredPort: 0, isHeadlessClient: false, headlessManager: manager, rendererSwapHost: relay);
        await server.StartAsync();
        foreach (var self in new[] { false, true })
        foreach (var supported in new[] { true, false })
        {
            relay.Self = self;
            relay.SupportsRelay = supported;
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Origin", CouchCoopWebOrigin.DefaultOrigin);
            await socket.ConnectAsync(new UriBuilder(new Uri(server.BaseUri!, "/ws?" + GatedQuery)) { Scheme = "ws" }.Uri, CancellationToken.None);
            using var session = await ReadSessionAsync(socket);
            var offer = session.RootElement.GetProperty("renderStreamLan");
            RelayExpect(supported ? offer.GetProperty("relay").GetBoolean() : !offer.TryGetProperty("relay", out _),
                "host offer reflects the installed optional relay capability");
            RelayExpect(!session.RootElement.TryGetProperty("renderStream", out _), "host offers never include seat credentials");
            RelayExpect(!session.RootElement.TryGetProperty("rendererState", out _), "a picker never receives self-renderer state");
            await CloseWebSocketSilentlyAsync(socket);
        }
        relay.SupportsRelay = true;
        relay.Self = false;
    }

    private static async Task AssertHostSelfRelayAsync(RenderRelayFixture fixture)
    {
        var resource = $"/render-stream/{fixture.SelfHost.RenderStreamSeatRoute}/resources/sha256/{new string('a', 64)}";
        fixture.Response = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\n";
        fixture.Body = "host"u8.ToArray();
        RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource)).EndsWith("host"),
            "the host's own route reaches its local capture hub");
        RelayExpect(fixture.LastRequest!.Path == "/resources/sha256/" + new string('a', 64)
            && fixture.LastRequest.Header("Origin") == "http://127.0.0.1:13337", "host relay uses the shared private-hub translation");
        fixture.SelfHost.State = "arming";
        RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource)).StartsWith("HTTP/1.1 410"),
            "host self route requires a current arm");
        fixture.SelfHost.State = "armed";
        fixture.SelfHost.Self = false;
        RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(resource)).StartsWith("HTTP/1.1 410"),
            "a host without self capture cannot use a local route");
        fixture.SelfHost.Self = true;
        fixture.Response = "websocket";
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Origin", CouchCoopWebOrigin.DefaultOrigin);
        socket.Options.AddSubProtocol("render-stream.24");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{fixture.PublicUri.Port}/render-stream/{fixture.SelfHost.RenderStreamSeatRoute}/ws"), deadline.Token);
        await socket.SendAsync("host"u8.ToArray(), WebSocketMessageType.Binary, true, deadline.Token);
        var bytes = new byte[16];
        var received = await socket.ReceiveAsync(bytes, deadline.Token);
        RelayExpect(received.Count == 4 && Encoding.ASCII.GetString(bytes, 0, 4) == "host", "host self route relays WebSocket frames");
        await CloseWebSocketSilentlyAsync(socket);
    }

    private static async Task AssertHostSelfRelayAccessAsync(RenderRelayFixture fixture)
    {
        var route = $"/render-stream/{fixture.SelfHost.RenderStreamSeatRoute}";
        fixture.Access.Set(false);
        var lastRequest = fixture.LastRequest;
        RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(route + "/ws", upgrade: true)).StartsWith("HTTP/1.1 410"),
            "denied host access refuses an own-route WebSocket");
        RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync(route + "/resources/sha256/" + new string('a', 64))).StartsWith("HTTP/1.1 410"),
            "denied host access refuses an own-route resource");
        RelayExpect(ReferenceEquals(lastRequest, fixture.LastRequest), "denied host requests never reach the capture hub");

        fixture.Access.Set(true);
        fixture.Response = "websocket";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var regrantBeforeEof in new[] { false, true })
        {
            var eof = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.HubEof = eof;
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Origin", CouchCoopWebOrigin.DefaultOrigin);
            socket.Options.AddSubProtocol("render-stream.24");
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{fixture.PublicUri.Port}{route}/ws"), deadline.Token);
            await socket.SendAsync("host"u8.ToArray(), WebSocketMessageType.Binary, true, deadline.Token);
            var bytes = new byte[16];
            var received = await socket.ReceiveAsync(bytes.AsMemory(), deadline.Token);
            RelayExpect(received.Count == 4 && Encoding.ASCII.GetString(bytes, 0, 4) == "host",
                "a fresh host relay is admitted under the current access generation");
            RelayExpect(!eof.Task.IsCompleted, "the upgraded hub stays connected until access is revoked");
            fixture.Access.Set(false);
            if (regrantBeforeEof) fixture.Access.Set(true);
            RelayExpect(await eof.Task.WaitAsync(deadline.Token), "access revocation closes the upgraded hub with EOF");
            if (!regrantBeforeEof) fixture.Access.Set(true);
            var closed = false;
            try
            {
                received = await socket.ReceiveAsync(bytes.AsMemory(), deadline.Token);
                closed = received.MessageType == WebSocketMessageType.Close;
            }
            catch (WebSocketException) { closed = true; }
            RelayExpect(closed, "regrant cannot revive a relay admitted under an older generation");
        }
        fixture.HubEof = null;
    }

    private static async Task AssertEveryScreenRelayContinuityAsync()
    {
        using var access = new TestHostBrowserAccessEveryScreen(() => { });
        await using var fixture = await RenderRelayFixture.StartAsync(access.Monitor);
        fixture.Runtime.Mode = RuntimeStateMode.Unsupported;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var controlUrl = new UriBuilder(fixture.PublicUri) { Scheme = "ws", Path = "/ws", Query = StreamingQuery }.Uri;
        using var stream = new ClientWebSocket();
        await stream.ConnectAsync(controlUrl, deadline.Token);
        using (await ReadSessionAsync(stream)) { }
        access.Flush();
        await ReadAccessStatusAsync(stream, true);
        await SendRendererAsync(stream, "stream");
        string endpoint;
        while (true)
        {
            using var armed = await ReadRendererAsync(stream, "armed");
            if (!armed.RootElement.TryGetProperty("renderStream", out var descriptor)) continue;
            endpoint = descriptor.GetProperty("url").GetString()!;
            RelayExpect(armed.RootElement.GetProperty("screen").GetProperty("mirrorMode").GetString() == "main-menu",
                "the published relay starts at the main menu");
            break;
        }
        await ReadThroughAccessPongAsync(stream);

        using var mirror = new ClientWebSocket();
        await mirror.ConnectAsync(controlUrl, deadline.Token);
        using (await ReadSessionAsync(mirror)) { }
        await ReadAccessStatusAsync(mirror, true);
        await ReadThroughAccessPongAsync(mirror);
        RelayExpect(await WaitForSceneSubscriptionAsync(fixture.Runtime, true), "the mirror watcher shares the active grant");
        fixture.Runtime.PushSceneDelta(BuildSampleSceneDelta() with { ScreenType = "main-menu", ScreenInstanceId = "menu" });
        using (var keyframe = JsonDocument.Parse(await ReadNextSceneDeltaMatchingAsync(mirror, node => TryReadFirstUpsertOriginX(node) == 100)))
            RelayExpect(keyframe.RootElement.GetProperty("full").GetBoolean(), "the mirror watcher begins with a full scene");
        await SendSceneAckAsync(mirror);
        await ReadThroughAccessPongAsync(mirror);
        var baseline = access.Monitor.State;
        var subscriptions = fixture.Runtime.SceneSubscribeCount;
        var requests = fixture.SelfHost.Requests;

        fixture.Response = "websocket";
        fixture.WebSocketEchoes = 4;
        var eof = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.HubEof = eof;
        using var relay = new ClientWebSocket();
        relay.Options.AddSubProtocol("render-stream.24");
        await relay.ConnectAsync(new Uri(controlUrl, endpoint), deadline.Token);

        async Task Echo(string marker)
        {
            var sent = Encoding.UTF8.GetBytes(marker);
            var received = new byte[32];
            await relay.SendAsync(sent.AsMemory(), WebSocketMessageType.Binary, true, deadline.Token);
            var result = await relay.ReceiveAsync(received.AsMemory(), deadline.Token);
            RelayExpect(result.MessageType == WebSocketMessageType.Binary && received.AsSpan(0, result.Count).SequenceEqual(sent),
                $"the same relay round-trips {marker}");
        }

        await Echo("main-menu");
        foreach (var (signal, facts, marker) in new[]
        {
            (HostBrowserAccessSignal.Transition, TestHostBrowserAccessEveryScreen.Fade, "fade"),
            (HostBrowserAccessHooks.ClassifyScene(true, true, true, false), default(HostBrowserAccessFacts), "unreadable root swap"),
        })
        {
            access.Signal(signal, facts);
            RelayExpect(ReferenceEquals(baseline, access.Monitor.State), $"{marker} keeps the published grant");
            await Echo(marker);
            void Inspect(JsonElement frame) => RelayExpect(frame.GetProperty("type").GetString() is not ("host-access" or "session" or "scene-delta"),
                $"{marker} sends no access status, session resend or keyframe");
            await ReadThroughAccessPongAsync(stream, Inspect);
            await ReadThroughAccessPongAsync(mirror, Inspect);
        }

        fixture.Runtime.Mode = RuntimeStateMode.SingleplayerAmbiguous;
        access.Signal(HostBrowserAccessSignal.Refresh, TestHostBrowserAccessEveryScreen.Run);
        fixture.Runtime.PushSceneDelta(BuildSampleSceneDelta("1001", 200, false, ["1001"]));
        await AssertRunFrames(stream, expectDelta: false);
        await AssertRunFrames(mirror, expectDelta: true);
        await Echo("singleplayer-run");
        RelayExpect(ReferenceEquals(baseline, access.Monitor.State) && relay.State == WebSocketState.Open && !eof.Task.IsCompleted,
            "the grant and upgraded hub survive the complete transition");
        RelayExpect(fixture.Runtime.SceneSubscribeCount == subscriptions && fixture.SelfHost.Requests == requests,
            "the screen change neither restarts the scene observer nor requests a new capture");

        async Task AssertRunFrames(ClientWebSocket socket, bool expectDelta)
        {
            var sessionSeen = false;
            var deltaSeen = false;
            while (!sessionSeen || (expectDelta && !deltaSeen))
            {
                using var frame = JsonDocument.Parse(await ReadWsMessageAsync(socket, deadline.Token));
                Inspect(frame.RootElement);
            }
            await ReadThroughAccessPongAsync(socket, Inspect);

            void Inspect(JsonElement frame)
            {
                switch (frame.GetProperty("type").GetString())
                {
                    case "host-access":
                        RelayExpect(false, "a screen change must not send an access status");
                        break;
                    case "session":
                        RelayExpect(!sessionSeen && frame.GetProperty("screen").GetProperty("mirrorMode").GetString() == "singleplayer-run"
                            && frame.GetProperty("hostAccess").Deserialize<HostBrowserAccessState>(BrowserJson.Options) == baseline,
                            "only the screen update resends a session and access stays identical");
                        if (!expectDelta)
                            RelayExpect(frame.GetProperty("renderStream").GetProperty("url").GetString() == endpoint,
                                "the screen session preserves the relay descriptor");
                        sessionSeen = true;
                        break;
                    case "scene-delta":
                        RelayExpect(expectDelta && !deltaSeen && !frame.GetProperty("full").GetBoolean()
                            && TryReadFirstUpsertOriginX(frame) == 200, "the mirror delivers the run as a delta without a reset keyframe");
                        deltaSeen = true;
                        break;
                }
            }
        }
    }

    private static async Task AssertHostSelfRendererAsync(RenderRelayFixture fixture)
    {
        foreach (var self in new[] { false, true })
        {
            fixture.SelfHost.Self = self;
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Origin", CouchCoopWebOrigin.DefaultOrigin);
            await socket.ConnectAsync(new UriBuilder(new Uri(fixture.PublicUri, "/ws?" + GatedQuery)) { Scheme = "ws" }.Uri, CancellationToken.None);
            using (var picker = await ReadSessionAsync(socket))
                RelayExpect(!picker.RootElement.TryGetProperty("rendererState", out _) && !picker.RootElement.TryGetProperty("renderStream", out _),
                    "coordination pages receive neither self state nor credentials");
            var requests = fixture.SelfHost.Requests;
            await SendRendererAsync(socket, "stream");
            await SendControlAsync(socket, "{\"type\":\"session-refresh\"}");
            using (var picker = await ReadSessionAsync(socket))
                RelayExpect(fixture.SelfHost.Requests == requests && !picker.RootElement.TryGetProperty("renderStream", out _),
                    "a picker cannot request the host capture");
            await SendWatchAsync(socket, true);
            using (var watching = await ReadSessionAsync(socket))
            {
                RelayExpect(watching.RootElement.GetProperty("directView").GetBoolean(), "watch selects the allowed host view");
                RelayExpect(watching.RootElement.TryGetProperty("rendererState", out _) == self
                    && !watching.RootElement.TryGetProperty("renderStream", out _), "only a self-streaming host publishes direct-view renderer state before opt-in");
                RelayExpect(watching.RootElement.TryGetProperty("renderStreamUnavailableReason", out _),
                    "the host keeps the existing seat-capture availability field");
            }
            await SendRendererAsync(socket, "stream");
            if (self)
            {
                using var streaming = await ReadRendererAsync(socket, "armed");
                var descriptor = streaming.RootElement.GetProperty("renderStream");
                RelayExpect(descriptor.GetProperty("url").GetString() == $"/render-stream/{fixture.SelfHost.RenderStreamSeatRoute}/ws"
                    && !descriptor.TryGetProperty("webTransport", out _), "direct-view stream request receives the host's relayed descriptor");
                RelayExpect(fixture.SelfHost.Requests == requests + 1, "renderer-change subscription runs on the host");
                fixture.Access.Set(false);
                await ReadAccessStatusAsync(socket, false);
                await SendControlAsync(socket, "{\"type\":\"session-refresh\"}");
                using var denied = await ReadSessionAsync(socket);
                RelayExpect(!denied.RootElement.TryGetProperty("renderStream", out _) && !denied.RootElement.TryGetProperty("rendererState", out _),
                    "revoked host access removes self-renderer state and credentials");
            }
            else
            {
                await SendControlAsync(socket, "{\"type\":\"session-refresh\"}");
                using var ignored = await ReadSessionAsync(socket);
                RelayExpect(fixture.SelfHost.Requests == requests && !ignored.RootElement.TryGetProperty("rendererState", out _)
                    && !ignored.RootElement.TryGetProperty("renderStream", out _), "a host without loaded capture ignores renderer requests and keeps its existing envelope");
            }
            await CloseWebSocketSilentlyAsync(socket);
            fixture.Access.Set(true);
        }
        fixture.SelfHost.Self = true;
    }

    private static async Task AssertRendererNegotiationAsync(RenderRelayFixture fixture)
    {
        async Task<ClientWebSocket> OpenAsync()
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Origin", CouchCoopWebOrigin.DefaultOrigin);
            await socket.ConnectAsync(new UriBuilder(new Uri(fixture.Server.BaseUri!, "/ws?" + GatedQuery)) { Scheme = "ws" }.Uri, CancellationToken.None);
            using (var initial = await ReadSessionAsync(socket)) RelayExpect(!initial.RootElement.TryGetProperty("renderStream", out _), "coordination has no credentials");
            return socket;
        }

        // A tab older than renderer protocol 2 asks for a renderer without declaring it: it is told why, given no
        // stream and no capture demand, then reloaded and closed.
        foreach (var renderer in new[] { "stream", "mirror" })
        {
            using var legacy = await OpenAsync();
            await SendControlAsync(legacy, "{\"type\":\"renderer\",\"renderer\":\"" + renderer + "\"}");
            using (var failed = await ReadSessionAsync(legacy)) ExpectRenderer(failed.RootElement, "failed", "renderer-update-required");
            RelayExpect(!fixture.Host.Wants, $"an old-protocol {renderer} request never adds capture demand");
            await ExpectRendererUpdateReloadAsync(legacy, $"old-protocol {renderer} request");
        }

        // The same tab with a saved mirror never sends a renderer request; its first epoch-less input or gameplay
        // action reloads it, and reaches no executor.
        foreach (var (kind, json) in new[]
        {
            ("input", "{\"type\":\"input\",\"requestId\":\"old-input\",\"kind\":\"key\",\"key\":\"KeyA\"}"),
            ("action", "{\"type\":\"action\",\"requestId\":\"old-action\",\"semanticActionId\":\"select-map-node\",\"args\":{\"elementId\":\"42\"}}"),
        })
        {
            using var old = await OpenAsync();
            var executed = fixture.Runtime.LastActionRequest;
            await SendControlAsync(old, json);
            await ExpectRendererUpdateReloadAsync(old, $"epoch-less {kind} from an undeclared socket");
            RelayExpect(ReferenceEquals(fixture.Runtime.LastActionRequest, executed), $"an old tab's epoch-less {kind} reaches no executor");
        }

        // A current page: protocol 2 arms the stream, and an epoch-less input is only refused.
        using var socket = await OpenAsync();
        var requests = fixture.Host.Requests;
        await SendRendererAsync(socket, "stream");
        using var session = await ReadRendererAsync(socket, "armed");
        RelayExpect(fixture.Host.Requests > requests, "a protocol-2 request reaches the renderer host");
        var descriptor = session.RootElement.GetProperty("renderStream");
        RelayExpect(descriptor.GetProperty("url").GetString() == $"/render-stream/{fixture.Host.RenderStreamSeatRoute}/ws"
            && descriptor.GetProperty("resourceBase").GetString() == $"/render-stream/{fixture.Host.RenderStreamSeatRoute}"
            && !descriptor.TryGetProperty("webTransport", out _), "negotiated seat descriptor is relative and WebSocket only");
        await SendControlAsync(socket, "{\"type\":\"input\",\"requestId\":\"current-input\",\"kind\":\"key\",\"key\":\"KeyA\"}");
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            while (true)
            {
                using var reply = JsonDocument.Parse(await ReadWsMessageAsync(socket, deadline.Token));
                var type = reply.RootElement.TryGetProperty("type", out var value) ? value.GetString() : null;
                RelayExpect(type != "server-reload", "a protocol-2 page is never reloaded for an epoch-less input");
                if (type != "input-result" || reply.RootElement.GetProperty("requestId").GetString() != "current-input") continue;
                RelayExpect(reply.RootElement.GetProperty("code").GetString() == "host-access-denied", "a protocol-2 epoch-less input is refused");
                break;
            }
        }
        RelayExpect(socket.State == WebSocketState.Open, "the protocol-2 socket stays open after the refusal");
        await CloseWebSocketSilentlyAsync(socket);
    }

    /// <summary>The next frames are a `server-reload` for renderer-update-required, then the server's close.</summary>
    private static async Task ExpectRendererUpdateReloadAsync(ClientWebSocket socket, string label)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[64 * 1024];
        string? reloadReason = null;
        while (true)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, deadline.Token);
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);
            if (result.MessageType == WebSocketMessageType.Close) break;
            if (result.MessageType != WebSocketMessageType.Text) continue;
            using var document = JsonDocument.Parse(message.ToArray());
            var type = document.RootElement.TryGetProperty("type", out var value) ? value.GetString() : null;
            RelayExpect(type != "input-result" && type != "action-result", label + ": answered by a reload, not a result");
            if (type == "server-reload") reloadReason = document.RootElement.GetProperty("reason").GetString();
        }
        RelayExpect(reloadReason == "renderer-update-required", label + ": server-reload with the update reason precedes the close");
        try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); } catch (WebSocketException) { }
    }

    // The upstream read writes into a pooled buffer, so the relay may not end before that read has.
    private static async Task AssertRelayWaitsForUpstreamReadAsync()
    {
        var raw = "GET /render-stream HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray();
        using var input = new MemoryStream(raw);
        var request = (await CouchCoopHttpRequest.TryReadAsync(input))!;
        var upstreamRead = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var relay = RenderStreamRelay.ForwardAsync(new ReadStream(upstreamRead.Task),
            new ReadStream(Task.FromException<int>(new TimeoutException("viewer"))), request, raw, CancellationToken.None);
        await Task.Delay(100);
        RelayExpect(!relay.IsCompleted, "the relay waits for its pending upstream read");
        upstreamRead.SetException(new IOException("closed"));
        var failure = "none";
        try { await relay.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (Exception error) { failure = error.Message; }
        RelayExpect(failure == "viewer", $"the viewer's own failure is reported: {failure}");
    }

    // A whole answer that arrives together with the deadline is late: the deadline counts for buffered bytes too.
    private static async Task AssertRelayDeadlineCoversBufferedBytesAsync()
    {
        var raw = "GET /render-stream HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray();
        using var input = new MemoryStream(raw);
        var request = (await CouchCoopHttpRequest.TryReadAsync(input))!;
        var sent = new MemoryStream();
        using var browser = new ReadStream(PendingAsync, sent);
        using var upstream = new ReadStream(LateAsync);
        await RenderStreamRelay.ForwardAsync(upstream, browser, request, raw, CancellationToken.None,
            responseTimeout: TimeSpan.FromMilliseconds(50)).WaitAsync(TimeSpan.FromSeconds(3));
        var got = Encoding.ASCII.GetString(sent.ToArray());
        RelayExpect(got.StartsWith("HTTP/1.1 504"), $"an answer after the deadline is a 504: {got}");

        static async Task<int> PendingAsync(Memory<byte> _, CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }

        static async Task<int> LateAsync(Memory<byte> buffer, CancellationToken token)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { }
            var answer = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray();
            answer.CopyTo(buffer);
            return answer.Length;
        }
    }

    private sealed class ReadStream(Func<Memory<byte>, CancellationToken, Task<int>> read, Stream? written = null) : Stream
    {
        internal ReadStream(Task<int> read) : this((_, _) => read) { }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(read(buffer, cancellationToken));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            written?.Write(buffer.Span);
            return default;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // The response reader buffers: whatever arrives together with the header, a chunk line or the next chunk must
    // still leave complete and in order, for every way the upstream splits its writes.
    private static async Task AssertRelayFramingAsync()
    {
        var body = new byte[200_000];
        new Random(7).NextBytes(body);
        var raw = "GET /render-stream HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray();
        var chunked = new MemoryStream();
        foreach (var part in new[] { body[..3], body[3..150_000], body[150_000..] })
        {
            chunked.Write(Encoding.ASCII.GetBytes($"{part.Length:x}\r\n"));
            chunked.Write(part);
            chunked.Write("\r\n"u8);
        }
        chunked.Write("0\r\n\r\n"u8);
        foreach (var (header, sent) in new[]
        {
            ($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n\r\n", body),
            ("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n", chunked.ToArray()),
            ("HTTP/1.1 200 OK\r\n\r\n", body),
        })
        foreach (var split in new[] { int.MaxValue, 65_536, 1_000 })
        {
            using var upstreamListener = new TcpListener(IPAddress.Loopback, 0);
            using var browserListener = new TcpListener(IPAddress.Loopback, 0);
            upstreamListener.Start(); browserListener.Start();
            using var upstreamPeer = new TcpClient();
            using var browserPeer = new TcpClient();
            await upstreamPeer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)upstreamListener.LocalEndpoint).Port);
            await browserPeer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)browserListener.LocalEndpoint).Port);
            using var upstream = await upstreamListener.AcceptTcpClientAsync();
            using var browser = await browserListener.AcceptTcpClientAsync();
            using var input = new MemoryStream(raw);
            var request = (await CouchCoopHttpRequest.TryReadAsync(input))!;
            var received = new MemoryStream();
            var reading = browserPeer.GetStream().CopyToAsync(received);
            var response = Encoding.ASCII.GetBytes(header).Concat(sent).ToArray();
            var writing = Task.Run(async () =>
            {
                for (var at = 0; at < response.Length; at += Math.Min(split, response.Length - at))
                    await upstreamPeer.GetStream().WriteAsync(response.AsMemory(at, Math.Min(split, response.Length - at)));
                upstreamPeer.Client.Shutdown(SocketShutdown.Send);
            });
            await RenderStreamRelay.ForwardAsync(upstream.GetStream(), browser.GetStream(), request, raw, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));
            browser.Close();
            await Task.WhenAll(writing, reading).WaitAsync(TimeSpan.FromSeconds(10));
            var got = received.ToArray();
            var end = got.AsSpan().IndexOf("\r\n\r\n"u8) + 4;
            RelayExpect(end > 4 && got.AsSpan(end).SequenceEqual(sent), $"relay keeps every body byte in order, split {split}: {header}");
        }
    }

    private static async Task AssertRenderRelayDeadlineAndEofAsync()
    {
        using var upstreamListener = new TcpListener(IPAddress.Loopback, 0);
        using var browserListener = new TcpListener(IPAddress.Loopback, 0);
        upstreamListener.Start(); browserListener.Start();
        using var upstreamPeer = new TcpClient();
        using var browserPeer = new TcpClient();
        await upstreamPeer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)upstreamListener.LocalEndpoint).Port);
        await browserPeer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)browserListener.LocalEndpoint).Port);
        using var upstream = await upstreamListener.AcceptTcpClientAsync();
        using var browser = await browserListener.AcceptTcpClientAsync();
        var raw = Encoding.ASCII.GetBytes("GET /render-stream HTTP/1.1\r\nHost: localhost\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n\r\n");
        using var input = new MemoryStream(raw);
        var request = (await CouchCoopHttpRequest.TryReadAsync(input))!;
        var relay = RenderStreamRelay.ForwardAsync(upstream.GetStream(), browser.GetStream(), request, raw, CancellationToken.None,
            responseTimeout: TimeSpan.FromMilliseconds(80));
        var buffer = new byte[1024];
        var read = await browserPeer.GetStream().ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        RelayExpect(Encoding.ASCII.GetString(buffer, 0, read).StartsWith("HTTP/1.1 504"), "upstream handshake timeout is bounded 504");
        await relay.WaitAsync(TimeSpan.FromSeconds(3));
        relay = RenderStreamRelay.ForwardAsync(upstream.GetStream(), browser.GetStream(), request, raw, CancellationToken.None);
        browserPeer.Dispose();
        await relay.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private sealed class RelayRendererHost : IHotRendererSwapHost, IHotRenderStreamRelayHost, IHotSelfRenderStreamHost,
        ISessionFixture
    {
        // The paths of the requests a server on this host has read.
        internal readonly ConcurrentQueue<string> Arrivals = new();
        // Runs after the status is taken, so what it changes shows from the next read on.
        internal Action<int>? OnStatusRead;
        internal int StatusReads;
        public bool DelayAttempt => false;
        public Task WaitForAttemptAsync(CancellationToken token) => Task.CompletedTask;
        public Task BeforeExecutionAsync(CancellationToken token) => Task.CompletedTask;
        public void Presented() { }
        public void QueueFull() { }
        public void PackRequested() { }
        public void RequestArrived(string path) => Arrivals.Enqueue(path);
        internal int Port;
        internal string? ListenOverride;
        internal string Token = new('d', 64);
        internal string State = "armed";
        private readonly ConcurrentDictionary<string, byte> _streamPages = new();
        internal bool Wants => !_streamPages.IsEmpty;
        internal int Requests;
        private event Action? Changed;
        internal bool SupportsRelay = true;
        internal bool Self;
        public bool SupportsSelfRenderStream => Self;
        public bool SupportsRenderStreamRelay => SupportsRelay;
        public string? RenderStreamSeatRoute { get; internal set; } = new string('c', 32);
        public (string State, string? Reason, (string Listen, string Token, string CertificateHash, string RootSize, int StreamVersion)? Snapshot) RendererStatus
        {
            get
            {
                (string, string?, (string, string, string, string, int)?) status =
                    (State, null, (ListenOverride ?? $"127.0.0.1:{Port}", Token, "", "1920x1080", StreamingSeatLaunch.StreamVersion));
                OnStatusRead?.Invoke(Interlocked.Increment(ref StatusReads));
                return status;
            }
        }
        public bool WantsRenderStream(string pageId) => _streamPages.ContainsKey(pageId);
        public void RequestRenderer(string pageId, bool wantsStream, double? aspect)
        {
            Requests++;
            if (wantsStream) _streamPages.TryAdd(pageId, 0);
            else ReleaseRenderer(pageId);
            Changed?.Invoke();
        }
        public void ReleaseRenderer(string pageId) => _streamPages.TryRemove(pageId, out _);
        public IDisposable SubscribeRendererChanged(Action handler) { Changed += handler; return new CallbackCancellation(() => Changed -= handler); }
    }

    // The connections one of the fixture's servers has taken on, and when it let each go.
    private sealed class SessionLog
    {
        private readonly ConcurrentQueue<Task> _sessions = new();
        internal int Count => _sessions.Count;
        private readonly SemaphoreSlim _started = new(0);
        private readonly SemaphoreSlim _left = new(0);

        internal async Task TrackAsync(Func<Task> serve)
        {
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _sessions.Enqueue(ended.Task);
            _started.Release();
            try { await serve(); }
            finally
            {
                ended.SetResult();
                _left.Release();
            }
        }

        /// <summary>Completes once <paramref name="count"/> connections have ended, whatever else is still open.</summary>
        internal async Task LeftAsync(int count, CancellationToken token)
        {
            for (var index = 0; index < count; index++) await _left.WaitAsync(token);
        }

        /// <summary>Completes once <paramref name="count"/> connections have come and every one has ended.</summary>
        internal async Task EndedAsync(int count, CancellationToken token)
        {
            for (var index = 0; index < count; index++) await _started.WaitAsync(token);
            await Task.WhenAll(_sessions).WaitAsync(token);
        }
    }

    private sealed class RenderRelayFixture : IAsyncDisposable
    {
        // A connection belongs to the log that was here when it came.
        internal SessionLog SeatSessions = new();
        internal SessionLog HubSessions = new();
        internal readonly RelayRendererHost Host = new();
        internal readonly RelayRendererHost SelfHost = new() { Self = true };
        internal readonly TestHostBrowserAccess Access = new();
        internal RecordingSpirectlRuntime Runtime = null!;
        internal CouchCoopBrowserServer Server = null!;
        internal CouchCoopHttpRequest? LastRequest;
        internal string Response = "";
        internal byte[] Body = [];
        internal Action? OnRequest;
        // Takes the hub's next connections instead of its usual answer.
        internal Func<TcpClient, Task>? HubOverride;
        internal int HubConnections;
        internal int HubRequests;
        internal TaskCompletionSource<bool>? HubEof;
        internal int WebSocketEchoes = 1;
        internal bool SeatAlive => !_process.HasExited;
        internal void ExitSeat() => _process.Exit();
        private readonly TempStaticRoot _root = new();
        private readonly TcpListener _hub = new(IPAddress.Loopback, 0);
        private CouchCoopBrowserServer _public = null!;
        internal Uri PublicUri => _public.BaseUri!;
        internal CouchCoopBrowserServer PublicServer => _public;
        internal HeadlessClientManager Manager => _manager;
        internal readonly NetworkAdmissionLimiter SeatAdmission = new();
        private HeadlessClientManager _manager = null!;
        private readonly HeadlessConnectionLifecycleTests.FakeProcess _process = new(40002);
        private Task _joining = null!;
        private readonly Guid _sessionId = Guid.NewGuid();
        private Guid? _secondSessionId;
        private readonly TaskCompletionSource<string> _secondRoute = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private SeatBrowserPipe _pipe = null!;
        internal string PipeName = "";
        internal string PipeToken = "";
        private readonly string? _previousPipeToken = Environment.GetEnvironmentVariable(SeatBrowserPipe.TokenEnvironmentVariable);
        private readonly CancellationTokenSource _stop = new();
        private Task _acceptHub = Task.CompletedTask;

        internal static async Task<RenderRelayFixture> StartAsync(IHostBrowserAccess? hostAccess = null)
        {
            var f = new RenderRelayFixture();
            try
            {
                await f.StartCoreAsync(hostAccess ?? f.Access);
                return f;
            }
            catch
            {
                // A start that fails part-way must not leave its servers, hub listener, pipe or seat control behind:
                // the full run carries on into suites that assert nothing is still listening.
                try { await f.DisposeAsync(); } catch { /* the start failure is the one to report */ }
                throw;
            }
        }

        private async Task StartCoreAsync(IHostBrowserAccess hostAccess)
        {
            var f = this;
            f._hub.Start();
            f.Host.Port = ((IPEndPoint)f._hub.LocalEndpoint).Port;
            f.SelfHost.Port = f.Host.Port;
            var runtime = f.Runtime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.MultiplayerRun };
            f.Server = new(new StaticSpaFileProvider(f._root.Path), new CapturingAssetAdapter(), runtime.NewEnvelopeFactory(),
                preferredPort: 0, isHeadlessClient: true, rendererSwapHost: f.Host, admission: f.SeatAdmission);
            await f.Server.StartAsync();
            Dictionary<string, string?>? environment = null;
            f._manager = new HeadlessClientManager(slot =>
            {
                var start = new ProcessStartInfo();
                typeof(HeadlessClientManager).GetMethod("ApplyConnectionEnvironmentLocked", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(f._manager, [slot, start]);
                if (environment is not null)
                {
                    f._secondRoute.SetResult(start.Environment[SeatBrowserPipe.RouteEnvironmentVariable]!);
                    return new HeadlessConnectionLifecycleTests.FakeProcess(40003);
                }
                environment = new(start.Environment);
                return f._process;
            }, (_, _) => Task.FromResult(true), sharedRelay: true, registerProcessExit: false);
            f._manager.ConfigureConnectionMonitoring(_ => false, () => 12345);
            f._joining = f._manager.EnsureHeadlessAsync(f._sessionId, "relay", f._stop.Token);
            await HeadlessConnectionLifecycleTests.WaitForControlAsync(f._sessionId);
            f.Host.RenderStreamSeatRoute = environment![SeatBrowserPipe.RouteEnvironmentVariable];
            RelayExpect(StreamingSeatDescriptor.IsSeatRoute(f.Host.RenderStreamSeatRoute), "launch carries its owned route identity");
            RelayExpect(f._manager.TryResolveSeatRelay(f.Host.RenderStreamSeatRoute!, out var name, out var credential)
                && name == environment[SeatBrowserPipe.NameEnvironmentVariable]
                && credential == environment[SeatBrowserPipe.TokenEnvironmentVariable], "host resolves only its launch's authenticated pipe");
            (f.PipeName, f.PipeToken) = (name, credential);
            // A launched seat finds its pipe token here; this process is that seat.
            Environment.SetEnvironmentVariable(SeatBrowserPipe.TokenEnvironmentVariable, credential);
            f._pipe = SeatBrowserPipe.Start(name, credential, f.ServeSeatAsync);
            f._public = new(new StaticSpaFileProvider(f._root.Path), new CapturingAssetAdapter(), runtime.NewEnvelopeFactory(),
                preferredPort: 0, isHeadlessClient: false, headlessManager: f._manager,
                hostBrowserAccess: hostAccess, rendererSwapHost: f.SelfHost);
            await f._public.StartAsync();
            f._acceptHub = f.AcceptHubAsync();
        }

        internal async Task<SeatBrowserPipe> StartSecondSeatAsync(RelayRendererHost renderer,
            CouchCoopBrowserServer server, CancellationToken token)
        {
            _secondSessionId = Guid.NewGuid();
            _joining = Task.WhenAll(_joining, _manager.EnsureHeadlessAsync(_secondSessionId.Value, "relay2", _stop.Token));
            renderer.RenderStreamSeatRoute = await _secondRoute.Task.WaitAsync(token);
            RelayExpect(_manager.TryResolveSeatRelay(renderer.RenderStreamSeatRoute, out var name, out var credential),
                "the second seat owns a live route");
            return SeatBrowserPipe.Start(name, credential, server.ServeAsync);
        }

        private async Task AcceptHubAsync()
        {
            try
            {
                while (true)
                {
                    var peer = await _hub.AcceptTcpClientAsync(_stop.Token);
                    _ = HubSessions.TrackAsync(() => ServeHubAsync(peer));
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested) { }
        }

        private async Task ServeHubAsync(TcpClient peer)
        {
            using (peer)
            {
                Interlocked.Increment(ref HubConnections);
                if (HubOverride is { } serve)
                {
                    await serve(peer);
                    return;
                }
                var stream = peer.GetStream();
                if (await CouchCoopHttpRequest.TryReadAsync(stream, _stop.Token) is not { } received) return;
                LastRequest = received;
                Interlocked.Increment(ref HubRequests);
                OnRequest?.Invoke();
                if (LastRequest!.IsWebSocketUpgrade && Response == "websocket")
                {
                    var eof = HubEof;
                    var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(LastRequest.Header("Sec-WebSocket-Key") + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                    var protocol = LastRequest.Header("Sec-WebSocket-Protocol");
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: {accept}\r\nSec-WebSocket-Protocol: {protocol}\r\n\r\n"));
                    using var ws = WebSocket.CreateFromStream(stream, true, protocol, TimeSpan.FromSeconds(30));
                    var bytes = new byte[1024];
                    for (var i = 0; i < WebSocketEchoes; ++i)
                    {
                        var read = await ws.ReceiveAsync(bytes.AsMemory(), _stop.Token);
                        if (read.MessageType == WebSocketMessageType.Close) return;
                        await ws.SendAsync(bytes.AsMemory(0, read.Count), WebSocketMessageType.Binary, true, _stop.Token);
                    }
                    if (eof is not null)
                    {
                        try { eof.TrySetResult(await stream.ReadAsync(bytes, _stop.Token) == 0); }
                        catch (Exception error) { eof.TrySetException(error); }
                    }
                }
                else
                {
                    foreach (var part in Response.Chunk(7)) await stream.WriteAsync(Encoding.ASCII.GetBytes(new string(part)), _stop.Token);
                    await stream.WriteAsync(Body, _stop.Token);
                }
            }
        }

        private Task ServeSeatAsync(Stream stream, bool secure, IPAddress address, CancellationToken token)
            => SeatSessions.TrackAsync(() => Server.ServeAsync(stream, secure, address, token));

        // Puts another server on the seat's own pipe, or the seat back.
        internal async Task ReplaceSeatPipeAsync(Func<Stream, bool, IPAddress, CancellationToken, Task>? serve = null)
        {
            await _pipe.DisposeAsync();
            _pipe = SeatBrowserPipe.Start(PipeName, PipeToken, serve ?? ServeSeatAsync);
        }

        internal async Task<byte[]> SecureGetAsync(string path, string? origin, string method = "GET", bool upgrade = false, bool directSeat = false)
        {
            var request = $"{method} {path} HTTP/1.1\r\nHost: relay.test:13337\r\nAuthorization: Bearer test-token\r\n"
                + (origin is null ? "" : $"Origin: {origin}\r\n")
                + (upgrade ? "Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n" : "Connection: close\r\n") + "\r\n";
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var peer = new TcpClient();
            await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
            using var accepted = await listener.AcceptTcpClientAsync(deadline.Token);
            await peer.GetStream().WriteAsync(Encoding.ASCII.GetBytes(request), deadline.Token);
            await (directSeat ? Server : _public).ServeAsync(accepted.GetStream(), true, IPAddress.Loopback, deadline.Token);
            accepted.Close();
            using var output = new MemoryStream();
            await peer.GetStream().CopyToAsync(output, deadline.Token);
            return output.ToArray();
        }

        internal async Task<byte[]> GetAsync(string path, string method = "GET", string? origin = null, bool upgrade = false,
            bool directSeat = false, string host = "relay.test:13337")
        {
            using var peer = new TcpClient();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await peer.ConnectAsync(IPAddress.Loopback, (directSeat ? Server : _public).BaseUri!.Port, deadline.Token);
            var request = $"{method} {path} HTTP/1.1\r\nHost: {host}\r\nOrigin: {origin ?? CouchCoopWebOrigin.DefaultOrigin}\r\nAuthorization: Bearer test-token\r\n"
                + (upgrade ? "Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n" : "Connection: close\r\n") + "\r\n";
            await peer.GetStream().WriteAsync(Encoding.ASCII.GetBytes(request), deadline.Token);
            using var output = new MemoryStream();
            await peer.GetStream().CopyToAsync(output, deadline.Token);
            return output.ToArray();
        }

        internal async Task AssertWebSocketAsync(string origin)
        {
            Response = "websocket";
            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Origin", origin);
            const string protocol = "render-stream.24";
            ws.Options.AddSubProtocol(protocol);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{_public.BaseUri!.Port}/render-stream/{Host.RenderStreamSeatRoute}/ws"), deadline.Token);
            RelayExpect(ws.SubProtocol == protocol, $"{protocol} subprotocol survives both hops");
            await ws.SendAsync(new byte[] { 1, 255, 2 }, WebSocketMessageType.Binary, true, deadline.Token);
            var buffer = new byte[16];
            var read = await ws.ReceiveAsync(buffer.AsMemory(), deadline.Token);
            RelayExpect(buffer.AsSpan(0, read.Count).SequenceEqual(new byte[] { 1, 255, 2 }), "WebSocket bytes survive both hops");
        }

        public async ValueTask DisposeAsync()
        {
            // Null-tolerant: a start that failed part-way disposes what it got to. A join that faulted (not just
            // cancelled) still surfaces, but only after everything below is released.
            _stop.Cancel(); _hub.Stop();
            try
            {
                if (_joining is not null) try { await _joining; } catch (OperationCanceledException) { }
            }
            finally
            {
                await _acceptHub;
                if (_public is not null) await _public.DisposeAsync();
                _manager?.Dispose();
                HeadlessConnectionLifecycleTests.CleanupControl(_sessionId);
                if (_secondSessionId is { } id) HeadlessConnectionLifecycleTests.CleanupControl(id);
                if (_pipe is not null) await _pipe.DisposeAsync();
                if (Server is not null) await Server.DisposeAsync();
                Environment.SetEnvironmentVariable(SeatBrowserPipe.TokenEnvironmentVariable, _previousPipeToken);
                _root.Dispose(); _stop.Dispose();
            }
        }
    }
}
