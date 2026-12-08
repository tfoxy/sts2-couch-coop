using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    // A WebSocket upgrade asks the admission limiter for a place, and the limiter sizes its ceiling from the lobby's
    // player cap. That used to be a full game-state snapshot per upgrade, built on the game's main thread. This drives
    // the limiter exactly as the host wires it (the same object the listener's dispatch acquires from) with a state
    // source that counts snapshot reads, and asserts the upgrades cost none.
    private static void AssertUpgradeAdmissionReadsNoStateSnapshot(string rootPath)
    {
        var runtime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.Lobby, LobbyNetGameType = "host" };
        var facts = new CouchCoopGameFactsTests.FakeFacts { CapRead = () => 20 };
        var previous = CouchCoopGameFacts.Source;
        CouchCoopGameFacts.Source = facts;
        try
        {
            using var host = new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime));
            var hotHost = new HotReloadableBrowserServerHost(host, rootPath, IPAddress.Loopback, TestPorts.ReserveEphemeralPort());
            try
            {
                var leases = new List<NetworkAdmissionLimiter.Lease>();
                for (var upgrade = 0; upgrade < 80; upgrade++)
                {
                    var lease = hotHost.Admission.TryAcquireWebSocket();
                    Expect(lease is not null, $"upgrade {upgrade + 1} of a 20-player lobby's 80 is admitted");
                    leases.Add(lease!);
                }

                Expect(hotHost.Admission.TryAcquireWebSocket() is null, "the 81st upgrade is refused at four sockets per player");
                Expect(facts.CapReads == 81, $"each upgrade asks for the cap once (got {facts.CapReads})");
                foreach (var lease in leases) lease.Dispose();
            }
            finally
            {
                hotHost.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        finally
        {
            CouchCoopGameFacts.Source = previous;
        }
    }

    private static async Task AssertInboundWebSocketLimitsAsync(Uri baseUri, RecordingSpirectlRuntime runtime)
    {
        static Uri WsUri(Uri origin) => new UriBuilder(origin)
        {
            Scheme = "ws",
            Path = "/ws",
            Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0"
        }.Uri;
        static async Task<WebSocketReceiveResult> ReadCloseAsync(ClientWebSocket socket)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var buffer = new byte[4096];
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, deadline.Token);
                if (result.MessageType == WebSocketMessageType.Close) return result;
            }
        }

        using (var binary = new ClientWebSocket())
        {
            await binary.ConnectAsync(WsUri(baseUri), CancellationToken.None);
            _ = await DrainConnectAsync(binary);
            await binary.SendAsync(new byte[] { 1, 2, 3 }, WebSocketMessageType.Binary,
                WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
            var result = await ReadCloseAsync(binary);
            Expect(result.MessageType == WebSocketMessageType.Close
                && result.CloseStatus == WebSocketCloseStatus.InvalidMessageType,
                $"a binary message is rejected immediately with close 1003 (type={result.MessageType}, status={result.CloseStatus})");
        }

        using (var fragmentedUtf8 = new ClientWebSocket())
        {
            await fragmentedUtf8.ConnectAsync(WsUri(baseUri), CancellationToken.None);
            _ = await DrainConnectAsync(fragmentedUtf8);
            var payload = Encoding.UTF8.GetBytes("{\"type\":\"ping\",\"t0\":42,\"label\":\"Zoë\"}");
            var split = Array.IndexOf(payload, (byte)0xc3) + 1;
            Expect(split > 1 && payload[split] == 0xab, "the UTF-8 test split lands inside ë");
            await fragmentedUtf8.SendAsync(payload.AsMemory(0, split), WebSocketMessageType.Text,
                WebSocketMessageFlags.None, CancellationToken.None);
            await fragmentedUtf8.SendAsync(payload.AsMemory(split), WebSocketMessageType.Text,
                WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
            using var pong = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(fragmentedUtf8, "pong"));
            Expect(pong.RootElement.GetProperty("t0").GetDouble() == 42,
                "a multibyte UTF-8 code point split across WebSocket fragments parses from the pooled message");
            await CloseWebSocketSilentlyAsync(fragmentedUtf8);
        }

        using (var exactLimit = new ClientWebSocket())
        {
            await exactLimit.ConnectAsync(WsUri(baseUri), CancellationToken.None);
            _ = await DrainConnectAsync(exactLimit);
            var payload = new byte[CouchCoopWebSocketConnection.MaxInboundMessageBytes];
            Array.Fill(payload, (byte)' ');
            Encoding.UTF8.GetBytes("{\"type\":\"ping\",\"t0\":44}").CopyTo(payload, 0);
            await exactLimit.SendAsync(payload, WebSocketMessageType.Text,
                WebSocketMessageFlags.None, CancellationToken.None);
            await exactLimit.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text,
                WebSocketMessageFlags.None, CancellationToken.None);
            await exactLimit.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text,
                WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
            using var pong = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(exactLimit, "pong"));
            Expect(pong.RootElement.GetProperty("t0").GetDouble() == 44,
                "an exact-limit message accepts empty continuations without corrupting its JSON");

            await exactLimit.SendAsync(Encoding.UTF8.GetBytes("{\"type\":\"ping\",\"t0\":45}"),
                WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
            using var nextPong = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(exactLimit, "pong"));
            Expect(nextPong.RootElement.GetProperty("t0").GetDouble() == 45,
                "the receive buffer is reusable after an exact-limit fragmented message");
            await CloseWebSocketSilentlyAsync(exactLimit);
        }

        using (var invalidJson = new ClientWebSocket())
        {
            await invalidJson.ConnectAsync(WsUri(baseUri), CancellationToken.None);
            _ = await DrainConnectAsync(invalidJson);
            await invalidJson.SendAsync(Encoding.UTF8.GetBytes("{\"type\":\"ping\","), WebSocketMessageType.Text,
                WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
            using var refusal = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(invalidJson, "action-result"));
            Expect(refusal.RootElement.GetProperty("code").GetString() == BrowserActionErrorCodes.InvalidMessage,
                "malformed JSON is rejected as an invalid message");

            await invalidJson.SendAsync(Encoding.UTF8.GetBytes("{\"type\":\"ping\",\"t0\":43}"),
                WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
            using var recoveredPong = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(invalidJson, "pong"));
            Expect(recoveredPong.RootElement.GetProperty("t0").GetDouble() == 43,
                "the pooled receive buffer remains usable after malformed JSON");
            await CloseWebSocketSilentlyAsync(invalidJson);
        }

        using (var oversized = new ClientWebSocket())
        {
            await oversized.ConnectAsync(WsUri(baseUri), CancellationToken.None);
            _ = await DrainConnectAsync(oversized);
            var first = new byte[200 * 1024];
            var second = new byte[60 * 1024];
            await oversized.SendAsync(first, WebSocketMessageType.Text, WebSocketMessageFlags.None, CancellationToken.None);
            await oversized.SendAsync(second, WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
            var result = await ReadCloseAsync(oversized);
            Expect(result.MessageType == WebSocketMessageType.Close
                && result.CloseStatus == WebSocketCloseStatus.MessageTooBig,
                $"fragment accumulation over 256 KiB is rejected with close 1009 (type={result.MessageType}, status={result.CloseStatus})");
        }

        using (var oversizedInput = new ClientWebSocket())
        {
            await oversizedInput.ConnectAsync(WsUri(baseUri), CancellationToken.None);
            _ = await DrainConnectAsync(oversizedInput);
            var executeCount = runtime.Calls.Count(call => call == "ExecuteAction");
            var payload = JsonSerializer.Serialize(new
            {
                type = "input",
                requestId = "input:oversized",
                kind = "key",
                key = new string('x', CouchCoopWebSocketConnection.MaxInputMessageBytes)
            });
            await oversizedInput.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text,
                WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
            using var response = JsonDocument.Parse(await ReadCorrelatedReplyAsync(oversizedInput, "input:oversized"));
            Expect(response.RootElement.GetProperty("requestId").GetString() == "input:oversized"
                && response.RootElement.GetProperty("code").GetString() == CouchCoopWebSocketConnection.InvalidInputMessageCode,
                "an input envelope over 4 KiB is rejected with stable invalid-input-message");
            await Task.Delay(100);
            Expect(runtime.Calls.Count(call => call == "ExecuteAction") == executeCount,
                "an oversized input envelope never reaches runtime input injection");
            await CloseWebSocketSilentlyAsync(oversizedInput);
        }

        using var recovered = new ClientWebSocket();
        await recovered.ConnectAsync(WsUri(baseUri), CancellationToken.None);
        var session = await DrainConnectAsync(recovered);
        Expect(session.GetProperty("type").GetString() == "session",
            "a valid peer is admitted after rejected peers release their WebSocket slots");
        await CloseWebSocketSilentlyAsync(recovered);
    }

    internal static async Task RunInboundWebSocketLimitsAsync()
    {
        using var root = new TempStaticRoot();
        using var cacheRoot = new TempResourceCacheRoot();
        var runtime = new RecordingSpirectlRuntime();
        var envelopeFactory = runtime.NewEnvelopeFactory();
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(root.Path),
            new CapturingAssetAdapter(),
            envelopeFactory,
            resourceCacheRoot: cacheRoot.Path, hostBrowserAccess: new TestHostBrowserAccess());
        var baseUri = await server.StartAsync();
        await AssertInboundWebSocketLimitsAsync(baseUri, runtime);
        await server.StopAsync();
    }

    /// <summary>
    /// The socket-level census leg, on a server of its own — the <c>client-vitals</c> verb.
    /// </summary>
    /// <remarks>
    /// Registered as its own verb rather than only inside <see cref="RunAsync"/> because the long route sequence
    /// asserts a great many unrelated things before reaching this one, and a diagnostic channel that can only be
    /// exercised when every other route contract already passes is a channel nobody runs. Same reason
    /// <see cref="RunStaticBackgroundRoutesAsync"/> exists, and the setup is copied from it.
    /// </remarks>
    internal static async Task RunClientVitalsReceiptAsync()
    {
        using var root = new TempStaticRoot();
        using var cacheRoot = new TempResourceCacheRoot();
        var runtime = new RecordingSpirectlRuntime();
        var envelopeFactory = runtime.NewEnvelopeFactory();
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(root.Path),
            new CapturingAssetAdapter(),
            envelopeFactory,
            resourceCacheRoot: cacheRoot.Path, hostBrowserAccess: new TestHostBrowserAccess());
        var baseUri = await server.StartAsync();
        await AssertClientVitalsReceiptAsync(baseUri);
        await server.StopAsync();
        Console.WriteLine("client vitals receipt: ok");
    }

    /// <summary>
    /// The browser's resource census over a real socket: a well-formed one becomes a report fact, and a
    /// malformed one changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The census exists because a web view killed by the phone's OS sends nothing as it dies, so the report has
    /// to already carry what the page was holding. That makes the fact reaching the report the contract — not the
    /// message being accepted — which is why this asserts on <c>BuildReport</c> rather than on a reply (there is
    /// no reply; a census is told, not asked).
    /// </para>
    /// <para>
    /// Runs both inside <see cref="RunAsync"/> and under the standalone <c>client-vitals</c> verb. The verb was
    /// added when the sequence could not reach this far, and standing the leg up on a server of its own is what
    /// found the segfault now fixed at <c>CouchCoopHeadlessVisualSuspender.GetEffectiveBaselineMaxFpsAsync</c> —
    /// a bare server used to exit 139 on its first <c>/ws</c>, because the session envelope read
    /// <c>Engine.MaxFps</c> through an ungated native call on the accept path. Keep both: a fresh server with no
    /// prior traffic is a genuinely different starting state, and it is the one that broke.
    /// </para>
    /// </remarks>
    private static async Task AssertClientVitalsReceiptAsync(Uri baseUri)
    {
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new UriBuilder(baseUri)
        {
            Scheme = "ws",
            Path = "/ws",
            Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0"
        }.Uri, CancellationToken.None);
        _ = await DrainConnectAsync(socket);

        // The row this socket just created. Live rows are per-connection, and this connection is the newest.
        var id = ConnectionRegistry.Shared.Snapshot().Rows.Where(row => row.IsLive).Select(row => row.Id).LastOrDefault();
        Expect(id != Guid.Empty, "the websocket connection registered a live connection row");

        await SendTextAsync(socket, JsonSerializer.Serialize(new
        {
            type = "client-vitals",
            attemptId = "attempt-vitals",
            stageRequested = "canvas",
            stageActive = "dom",
            stageFit = "display",
            dpr = 3.49,
            vw = 390,
            vh = 844,
            els = 1204,
            canvases = 7,
            canvasPx = 41287680,
            decodedBytes = 214958080,
            decodedPages = 62,
            atlasCap = 100663296,
            texBytes = 0,
            fxBytes = 0,
            shaderMode = "static",
            particleMode = "off",
            jsHeapBytes = 0
        }));
        await WaitForReportAsync(id, "stageFit=display", true, "a well-formed census reports its effective layout arm");
        await WaitForReportAsync(id, "canvasPx=41287680", true, "a well-formed census reaches the connection report");

        // A census the host cannot trust must leave the last good one standing rather than replacing it with a
        // partial reading — the report is read by someone who does not own the device and cannot re-measure.
        await SendTextAsync(socket, JsonSerializer.Serialize(new
        {
            type = "client-vitals", attemptId = "attempt-vitals", stageRequested = "canvas", stageActive = "dom", stageFit = "zoom",
            dpr = 3.49, vw = 390, vh = 844, els = 1204, canvases = 7, canvasPx = 1,
            decodedBytes = 1, decodedPages = 1, atlasCap = 1, texBytes = 0, fxBytes = 0,
            shaderMode = "static", particleMode = "off", jsHeapBytes = 0
        }));
        await WaitForReportAsync(id, "canvasPx=1 ", false, "a refused census does not overwrite the last good one");

        await SendTextAsync(socket, JsonSerializer.Serialize(new
        {
            type = "client-vitals", attemptId = "attempt-vitals", stageRequested = "canvas", stageActive = "dom",
            dpr = 3.49, vw = 390, vh = 844, els = 1204, canvases = 7, canvasPx = 2,
            decodedBytes = 2, decodedPages = 1, atlasCap = 1, texBytes = 0, fxBytes = 0,
            shaderMode = "static", particleMode = "off", jsHeapBytes = 0
        }));
        await WaitForReportAsync(id, "canvasPx=2 ", false, "a census missing stage-fit does not overwrite the last good one");

        await CloseWebSocketSilentlyAsync(socket);

        static async Task SendTextAsync(ClientWebSocket socket, string payload) =>
            await socket.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text,
                WebSocketMessageFlags.EndOfMessage, CancellationToken.None);

        // The census draws no reply, so there is nothing to await but the effect. Poll rather than sleep a fixed
        // span: the pass is fast and the failure still gets its full budget before it is called one.
        static async Task WaitForReportAsync(Guid id, string fragment, bool expected, string because)
        {
            for (var attempt = 0; attempt < 100; attempt++)
            {
                var report = ConnectionRegistry.Shared.BuildReport(id) ?? "";
                if (report.Contains(fragment, StringComparison.Ordinal) == expected && attempt > 2) break;
                await Task.Delay(20);
            }

            var final = ConnectionRegistry.Shared.BuildReport(id) ?? "";
            Expect(final.Contains(fragment, StringComparison.Ordinal) == expected, $"{because} (report: {final})");
        }
    }
}
