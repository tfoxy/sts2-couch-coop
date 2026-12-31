using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Audio.Seat;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;
using static TestAssert.InvalidOperation;

// Runtime renderer changes travel through the host relay and the seat's real WebSocket receive loop.
// Capture signals are injected at the process-lifetime host; no credential files or native engine are needed.
internal sealed partial class BrowserServerRouteTests
{
    public const string RenderStreamSeatChildVerb = "render-stream-seat-child";

    private const string AllowedPageOrigin = "http://127.0.0.1:13337";
    private const string RenderStreamSeatToken = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    internal static async Task RunRenderStreamDescriptorRoutesAsync()
    {
        // The public /ws is disabled, but a host can still relay /ws over the private seat pipe.
        using (new EnvScope("COUCHCOOP_LEGACY_PAGE", "0"))
        await using (var seat = await RelayedSeat.StartAsync())
        {
            using var session = await seat.SessionAsync(AllowedPageOrigin);
            ExpectRenderer(session.RootElement, "mirror");
        }

        await using (var seat = await RelayedSeat.StartAsync())
        {
            using var socket = await seat.ConnectAsync(AllowedPageOrigin);
            using (var session = await ReadSessionAsync(socket)) ExpectRenderer(session.RootElement, "mirror");
            await SendRendererAsync(socket, "stream");
            using (var session = await ReadSessionAsync(socket)) ExpectRenderer(session.RootElement, "failed", "no-capture");
            await SendRendererAsync(socket, "mirror");
            using (var session = await ReadSessionAsync(socket)) ExpectRenderer(session.RootElement, "mirror");
        }

        await AssertSessionRefreshFailureAsync(correlated: false);
        await AssertSessionRefreshFailureAsync(correlated: true);

        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(typeof(BrowserServerRouteTests).Assembly.Location);
        start.ArgumentList.Add(RenderStreamSeatChildVerb);
        start.Environment["COUCHCOOP_HEADLESS_CLIENT"] = "1";
        start.Environment["COUCHCOOP_STREAMING_SEAT"] = "1";
        start.Environment[SeatBrowserPipe.RouteEnvironmentVariable] = new string('a', 32);
        start.Environment["GRC_LIVE_ALLOWED_ORIGINS"] = $"{AllowedPageOrigin},http://localhost:13337";
        start.Environment["GRC_LIVE_LISTEN"] = "127.0.0.1:13366";
        start.Environment["GRC_STREAM_VERSION"] = StreamingSeatLaunch.StreamVersion.ToString();
        start.Environment["GRC_LIVE_AUTH"] = "token";
        start.Environment["GRC_LIVE_CARRIERS"] = "ws,wt";
        start.Environment["COUCHCOOP_RENDER_STREAM_DIRECT"] = "1";
        start.Environment["GRC_ROOT_SIZE"] = "presentation:1920x1080";
        // The browser server's own Origin-vs-Host check (CouchCoopWebOrigin) is not what is under test, and this
        // rig cannot be reached at a LAN or `localhost` Host for every Origin it sends; the descriptor gate is.
        start.Environment["COUCHCOOP_WS_ORIGIN_CHECK"] = "0";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("could not start the seat child");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new Exception("[render-stream route] the streaming seat child did not finish in 60 s");
        }

        var output = await stdout + await stderr;
        Expect(process.ExitCode == 0, $"the streaming seat child passed (exit {process.ExitCode}): {output}");
        Expect(!output.Contains(RenderStreamSeatToken, StringComparison.Ordinal), "the child printed no token");
        Console.WriteLine("render-stream descriptor routes: 7 passed.");
    }

    // This seat's capture states an audio credential. A page is given it only under the host's opt-in; without it
    // the page's descriptor is the one of a seat that has no audio at all.
    private static async Task AssertPageAudioCredentialAsync(RelayedSeat seat)
    {
        async Task<string> DescribedAsync()
        {
            using var session = await seat.SessionAsync(AllowedPageOrigin, wantsStream: true,
                aspect: "2.1666666666666665");
            return session.RootElement.GetProperty("renderStream").GetRawText();
        }
        var prior = Environment.GetEnvironmentVariable(GrcAudioCue.EnvironmentVariable);
        var silent = await DescribedAsync();
        try
        {
            using var armed = GrcAudioCueTests.ArmedSeat(RenderStreamSeatToken, SeatAudioToken);
            foreach (var value in new[] { "session", null, "gsw" })
            {
                Environment.SetEnvironmentVariable(GrcAudioCue.EnvironmentVariable, value);
                var described = await DescribedAsync();
                Expect(value == "gsw"
                        ? described.Contains($"\"audio\":{{\"token\":\"{SeatAudioToken}\"}}", StringComparison.Ordinal)
                        : described == silent,
                    $"a page's descriptor on a seat with {value ?? "no"} stream audio");
            }
        }
        finally { Environment.SetEnvironmentVariable(GrcAudioCue.EnvironmentVariable, prior); }
    }

    private static async Task AssertSessionRefreshFailureAsync(bool correlated)
    {
        var failNextRead = 0;
        var failedRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new RecordingSpirectlRuntime();
        await using var seat = await RelayedSeat.StartAsync(readSessionFacts: withLobbyCap =>
        {
            if (Interlocked.Exchange(ref failNextRead, 0) == 1)
            {
                failedRead.SetResult();
                throw new InvalidOperationException("injected session facts failure");
            }
            return runtime.SessionFactsFor(withLobbyCap);
        });
        using var socket = await seat.ConnectAsync(AllowedPageOrigin);
        using (var initial = await ReadSessionAsync(socket)) ExpectRenderer(initial.RootElement, "mirror");
        Volatile.Write(ref failNextRead, 1);
        await SendControlAsync(socket, correlated
            ? "{\"type\":\"session-refresh\",\"requestId\":\"stream-end:failed\"}"
            : "{\"type\":\"session-refresh\"}");
        await failedRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (!correlated)
        {
            await SendControlAsync(socket, "{\"type\":\"session-refresh\",\"requestId\":\"recovered\"}");
            using var recovered = await ReadSessionAsync(socket, "recovered");
            ExpectRenderer(recovered.RootElement, "mirror");
            Expect(socket.State == WebSocketState.Open, "an uncorrelated refresh failure keeps the socket open");
            await CloseWebSocketSilentlyAsync(socket);
            return;
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var closed = false;
        try
        {
            var buffer = new byte[4096];
            while (!closed)
            {
                var result = await socket.ReceiveAsync(buffer, deadline.Token);
                closed = result.MessageType == WebSocketMessageType.Close;
            }
        }
        catch (WebSocketException) { closed = true; }
        Expect(closed, "a failed correlated refresh invalidates the socket instead of leaving its reply pending");
    }

    /// <summary>The streaming seat's half, in a process launched with the seat's environment.</summary>
    internal static async Task<int> RunRenderStreamSeatChildAsync(string[] args)
    {
        _ = args;
        try
        {
            await using (var legacySeat = await RelayedSeat.StartAsync(withCapture: true))
            {
                var host = legacySeat.Host!;
                Expect(!host.SupportsSelfRenderStream, "a seat without a loaded capture does not advertise self streaming");
                host.ClaimPresentationPage("legacy-seat", "owner");
                Expect(host.IsPresentationPageOwner("legacy-seat", "owner"), "a seat without capture retains mirror input ownership");
                host.ReleasePresentationPage("legacy-seat", "owner");
                Expect(!host.IsPresentationPageOwner("legacy-seat", "owner"), "a seat without capture releases mirror input ownership");
            }
            // The injected capture replaces native startup in this isolated streaming-seat process.
            RenderStreamSelf.MarkLoaded();
            await AssertQuitDuringAspectChangeAsync();
            await AssertRevisionPublicationAndCancellationAsync();
            await AssertRenderRelaySurvivesPresentationAsync();
            await using var seat = await RelayedSeat.StartAsync(withCapture: true);
            using var socket = await seat.ConnectAsync(AllowedPageOrigin);
            using (var first = await ReadSessionAsync(socket)) ExpectRenderer(first.RootElement, "mirror");
            await SendRendererAsync(socket, "stream", "2.1666666666666665");
            using (var arming = await ReadRendererAsync(socket, "arming")) ExpectRenderer(arming.RootElement, "arming");
            GameMainThread.Invoke(() => true);
            Expect(seat.Capture!.ArmCalls == 1 && seat.Capture.Options!["GRC_ROOT_SIZE"] == "presentation:2340x1080",
                "the renderer message's aspect reaches the main-thread controller");
            seat.Armed(RenderStreamSeatToken);
            using (var armed = await ReadRendererAsync(socket, "armed")) ExpectDescriptor(armed.RootElement, "armed", 2340);
            Expect(seat.StreamingDemand == 0, "arming does not flip the page's watch gate");

            foreach (var origin in new[] { AllowedPageOrigin, "http://localhost:13337" })
            {
                using var session = await seat.SessionAsync(origin, wantsStream: true, aspect: "2.1666666666666665");
                ExpectDescriptor(session.RootElement, $"an armed seat's session for {origin}", 2340);
            }
            await AssertPageAudioCredentialAsync(seat);
            foreach (var origin in new string?[] { "http://192.168.1.20:13337", "https://127.0.0.1:13338", null })
            {
                using var session = await seat.SessionAsync(origin, wantsStream: true, aspect: "2.1666666666666665");
                Expect(!session.RootElement.TryGetProperty("renderStream", out _), "the hub's origin gate still hides credentials");
                Expect(session.RootElement.GetProperty("rendererState").GetProperty("state").GetString() == "armed",
                    "headless sessions still report renderer state without an allowed Origin");
            }
            await SendControlAsync(socket, "{\"type\":\"session-refresh\"}");
            using (var refreshed = await ReadSessionAsync(socket)) ExpectDescriptor(refreshed.RootElement, "session-refresh", 2340);
            await SendControlAsync(socket, "{\"type\":\"session-refresh\",\"requestId\":\"stream-end:1\"}");
            using (var refreshed = await ReadSessionAsync(socket, "stream-end:1"))
            {
                ExpectDescriptor(refreshed.RootElement, "correlated session-refresh", 2340);
                Expect(refreshed.RootElement.GetProperty("requestId").GetString() == "stream-end:1",
                    "a session refresh echoes its request id so queued renderer updates cannot settle a stream end");
            }

            // Credentials belong only to pages that explicitly ask, even while the seat is already armed.
            using var second = await seat.ConnectAsync(AllowedPageOrigin);
            using (var current = await ReadSessionAsync(second)) ExpectRenderer(current.RootElement, "armed");
            await SendRendererAsync(second, "stream", "2.1666666666666665");
            using (var current = await ReadRendererAsync(second, "armed")) ExpectDescriptor(current.RootElement, "shared arm", 2340);
            Expect(seat.Capture.ArmCalls == 1, "a second page shares this arm without rearming");
            await SendRendererAsync(second, "mirror");
            using (var current = await ReadRendererAsync(second, "armed")) ExpectRenderer(current.RootElement, "armed");
            Expect(seat.Capture.DisarmCalls == 0, "one page's mirror choice keeps the other page streaming");
            await SendControlAsync(socket, "{\"type\":\"session-refresh\"}");
            using (var current = await ReadSessionAsync(socket)) ExpectDescriptor(current.RootElement, "remaining wanting page", 2340);
            await SendRendererAsync(second, "stream", "2.1666666666666665");
            using (var current = await ReadRendererAsync(second, "armed")) ExpectDescriptor(current.RootElement, "asking again", 2340);
            seat.DemandHost!.Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await CloseWebSocketSilentlyAsync(socket);
            await seat.DemandHost.Released.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Expect(seat.Capture.DisarmCalls == 0, "closing a wanting page does not disarm");
            await SendRendererAsync(second, "mirror");
            using (var mirror = await ReadRendererAsync(second, "disarming")) ExpectRenderer(mirror.RootElement, "disarming");
            GameMainThread.Invoke(() => true);
            Expect(seat.Capture.DisarmCalls == 1, "socket close released the first page's demand");
            seat.Disarmed();
            // Malformed renderer/aspect values cannot turn into an accidental mirror request or fail the socket.
            foreach (var invalid in new[] { "null", "7", "{}", "\"STREAM\"", "\"other\"" })
                await SendControlAsync(second, "{\"type\":\"renderer\",\"renderer\":" + invalid + "}");
            await SendRendererAsync(second, "stream", "\"wide\"");
            using (var arming = await ReadRendererAsync(second, "arming")) ExpectRenderer(arming.RootElement, "arming");
            GameMainThread.Invoke(() => true);
            Expect(seat.Capture.ArmCalls == 2 && seat.Capture.Options!["GRC_ROOT_SIZE"] == "presentation:1920x1080",
                "an invalid aspect uses the base size");
            var nextToken = new string('8', 64);
            seat.Armed(nextToken, width: 1920, hash: new string('d', 64));
            using (var rearmed = await ReadRendererAsync(second, "armed"))
            {
                var descriptor = rearmed.RootElement.GetProperty("renderStream");
                Expect(descriptor.GetProperty("token").GetString() == nextToken, "the next arm publishes its new token");
                Expect(descriptor.GetProperty("webTransport").GetProperty("certificateHashes")[0].GetString() == new string('d', 64),
                    "the next arm publishes its new certificate");
            }
            seat.FailStream("capture-ended");
            using (var failed = await ReadRendererAsync(second, "failed")) ExpectRenderer(failed.RootElement, "failed", "capture-ended");
            seat.Disarmed();
            await CloseWebSocketSilentlyAsync(second);
            Expect(seat.Capture.Subscriptions == 1, "signals are subscribed once across arms");
            await seat.StopServerAsync();
            Expect(seat.DemandHost!.Subscribers == 0, "the stopped generation unsubscribes from renderer changes");

            await AssertMirrorReturnRestorationAsync();

            await using var hotSeat = await RelayedSeat.StartAsync(withCapture: true, hotGeneration: true);
            using var beforeReload = await hotSeat.ConnectAsync(AllowedPageOrigin);
            using (var initial = await ReadSessionAsync(beforeReload)) ExpectRenderer(initial.RootElement, "mirror");
            await SendRendererAsync(beforeReload, "stream");
            using (var arming = await ReadRendererAsync(beforeReload, "arming")) ExpectRenderer(arming.RootElement, "arming");
            GameMainThread.Invoke(() => true);
            hotSeat.Armed(RenderStreamSeatToken, width: 1920, sessionId: "hot-session");
            using (var armed = await ReadRendererAsync(beforeReload, "armed")) ExpectDescriptor(armed.RootElement, "hot generation");
            hotSeat.DemandHost!.Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var reload = hotSeat.ReloadAsync();
            using (var notice = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(
                       beforeReload, "server-reload", timeoutMs: 10_000)))
            {
                Expect(notice.RootElement.GetProperty("type").GetString() == "server-reload", "replacement closes the old socket");
            }
            await CloseWebSocketSilentlyAsync(beforeReload);
            await reload;
            await hotSeat.DemandHost.Released.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Expect(hotSeat.DemandHost.Subscribers == 0, "the old hot generation unsubscribes");
            using var afterReload = await hotSeat.ConnectAsync(AllowedPageOrigin);
            using (var current = await ReadSessionAsync(afterReload))
            {
                ExpectRenderer(current.RootElement, "armed");
                Expect(current.RootElement.GetProperty("rendererState").GetProperty("streamSessionId").GetString() == "hot-session",
                    "the replacement hot generation reads the existing capture session ID");
            }
            await SendRendererAsync(afterReload, "stream");
            using (var current = await ReadRendererAsync(afterReload, "armed")) ExpectDescriptor(current.RootElement, "replacement generation");
            Expect(hotSeat.DemandHost.Subscribers == 1, "the replacement hot generation subscribes once");
            await SendRendererAsync(afterReload, "mirror");
            using (var mirror = await ReadRendererAsync(afterReload, "disarming")) ExpectRenderer(mirror.RootElement, "disarming");
            GameMainThread.Invoke(() => true);
            Expect(hotSeat.Capture!.Subscriptions == 1 && hotSeat.Capture.ArmCalls == 1 && hotSeat.Capture.DisarmCalls == 1,
                "controller demand and subscriptions survive a real hot-generation replacement");
            hotSeat.Disarmed();
            await CloseWebSocketSilentlyAsync(afterReload);
            await using var leaseSeat = await RelayedSeat.StartAsync(withCapture: true);
            var persistent = leaseSeat.Host!;
            persistent.ClaimPresentationPage("page", "old");
            Expect(persistent.IsPresentationPageOwner("page", "old") && !persistent.IsPresentationPageOwner("missing", "old"),
                "only a claimed page has an input owner");
            persistent.UpdatePresentationPage("page", "old", true, true, 3);
            persistent.ClaimPresentationPage("page", "new");
            persistent.UpdatePresentationPage("page", "old", false, false, null);
            persistent.ReleasePresentationPage("page", "old");
            Expect(persistent.IsPresentationPageOwner("page", "new") && !persistent.IsPresentationPageOwner("page", "old"),
                "replacement retires the old input owner even when its release arrives late");
            Expect(persistent.WantsRenderStream("page") && leaseSeat.Capture!.DisarmCalls == 0,
                "retired generation callbacks and releases cannot overwrite a replacement lease");
            persistent.UpdatePresentationPage("page", "new", true, null, null);
            Expect(persistent.WantsRenderStream("page"), "replacement retains renderer preference without resending a choice");
            leaseSeat.Armed(RenderStreamSeatToken, width: 2520);
            persistent.ClaimPresentationPage("mirror", "watcher");
            persistent.UpdatePresentationPage("mirror", "watcher", true, null, null);
            Expect(persistent.PresentationStatus.Ready && leaseSeat.Capture!.PresentationSizes.Count == 0
                && leaseSeat.Capture.DisarmCalls == 0, "a pending watcher cannot change the shared presentation");
            persistent.UpdatePresentationPage("mirror", "watcher", true, false, null);
            Expect(!persistent.PresentationStatus.Ready && leaseSeat.Capture!.PresentationSizes.SequenceEqual([(1920, 1080)])
                && leaseSeat.Capture.DisarmCalls == 0, "persistent mirror watch intent closes admission during resize");
            GameMainThread.Invoke(() => { leaseSeat.Capture!.EmitPresentationChanged(1920); return true; });
            Expect(persistent.PresentationStatus is { Ready: true, Width: 1920 },
                "replacement and mirror demand share settled base presentation");
            persistent.ReleasePresentationPage("page", "new");
            Expect(!persistent.IsPresentationPageOwner("page", "new"), "release closes input ownership immediately");
            persistent.UpdatePresentationPage("page", "new", true, true, 3);
            Expect(!persistent.WantsRenderStream("page"), "released owner cannot resurrect its page without a new claim");
            for (var i = 0; i < RenderStreamSwap.MaxRetainedPages + 10; i++)
            {
                persistent.ClaimPresentationPage($"retired-{i}", "owner");
                persistent.ReleasePresentationPage($"retired-{i}", "owner");
            }
            var retained = (System.Collections.IDictionary)typeof(HotReloadableBrowserServerHost)
                .GetField("_presentationPages", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(persistent)!;
            Expect(retained.Count == RenderStreamSwap.MaxRetainedPages + 1 && retained.Contains("mirror")
                && !retained.Contains("retired-0"), "retention bounds disconnected page facts without evicting an active lease");
            await using var identitySeat = await RelayedSeat.StartAsync(withCapture: true);
            var identityHost = identitySeat.Host!;
            const string pageIdentity = "abcdef0123456789abcdef0123456789";
            using var oldPageSocket = await identitySeat.ConnectAsync(AllowedPageOrigin, pageIdentity.ToUpperInvariant());
            using (var initial = await ReadSessionAsync(oldPageSocket)) ExpectRenderer(initial.RootElement, "mirror");
            using var replacementSocket = await identitySeat.ConnectAsync(AllowedPageOrigin, pageIdentity);
            using (var initial = await ReadSessionAsync(replacementSocket)) ExpectRenderer(initial.RootElement, "mirror");
            identitySeat.DemandHost!.Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await CloseWebSocketSilentlyAsync(oldPageSocket);
            await identitySeat.DemandHost.Released.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await SendRendererAsync(replacementSocket, "stream");
            using (var arming = await ReadRendererAsync(replacementSocket, "arming")) ExpectRenderer(arming.RootElement, "arming");
            Expect(identityHost.WantsRenderStream(pageIdentity), "normalized rendererPage leases survive a stale connection's release");
            using var anonymous = await identitySeat.ConnectAsync(AllowedPageOrigin);
            using (var initial = await ReadSessionAsync(anonymous)) ExpectRenderer(initial.RootElement, "arming");
            using var malformed = await identitySeat.ConnectAsync(AllowedPageOrigin, "invalid");
            using (var initial = await ReadSessionAsync(malformed)) ExpectRenderer(initial.RootElement, "arming");
            var identityPages = (System.Collections.IDictionary)typeof(HotReloadableBrowserServerHost)
                .GetField("_presentationPages", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(identityHost)!;
            Expect(identityPages.Count == 3 && !identityPages.Contains("invalid"),
                "missing and malformed page identities fall back to separate connection leases");
            return 0;
        }
        catch (Exception error)
        {
            // The message names what failed; the assertions never put the token in it.
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task AssertRenderRelaySurvivesPresentationAsync()
    {
        await using var seat = await RelayedSeat.StartAsync(withCapture: true);
        using var hub = new TcpListener(IPAddress.Loopback, 0);
        hub.Start();
        var listen = $"127.0.0.1:{((IPEndPoint)hub.LocalEndpoint).Port}";
        var host = seat.Host!;
        host.RequestRenderer("relay", true, null);
        seat.Armed(RenderStreamSeatToken, width: 1920, listen: listen);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var viewer = new ClientWebSocket();
        var connect = viewer.ConnectAsync(seat.RenderRelayUri, token);
        using var capture = await hub.AcceptTcpClientAsync(token);
        var captureStream = capture.GetStream();
        var request = await CouchCoopHttpRequest.TryReadAsync(captureStream, token);
        Expect(request is { Path: "/render-stream", IsWebSocketUpgrade: true }, "the hub receives the relayed upgrade");

        // Let the resize settle between the hub receiving the upgrade request and answering it.
        host.RequestRenderer("relay", true, 21.0 / 9);
        GameMainThread.Invoke(() => { seat.Capture!.EmitPresentationChanged(2520, "wide-session"); return true; });
        Expect(host.RendererStatus.Snapshot is { RootSize: "2520x1080" } && seat.Capture!.ArmCalls == 1,
            "presentation changes the published root size on the same arm");
        await WriteCaptureUpgradeAsync(captureStream, request!, token);
        await connect;

        using var hubSocket = WebSocket.CreateFromStream(captureStream, true, null, Timeout.InfiniteTimeSpan);
        host.RequestRenderer("relay", true, null);
        GameMainThread.Invoke(() => { seat.Capture!.EmitPresentationChanged(1920, "base-session"); return true; });
        await hubSocket.SendAsync("frame"u8.ToArray(), WebSocketMessageType.Binary, true, token);
        var buffer = new byte[16];
        var frame = await viewer.ReceiveAsync(buffer.AsMemory(), token);
        Expect(frame.MessageType == WebSocketMessageType.Binary && buffer.AsSpan(0, frame.Count).SequenceEqual("frame"u8),
            "the open relay forwards frames after another resize");

        using var staleViewer = new ClientWebSocket();
        staleViewer.Options.CollectHttpResponseDetails = true;
        var staleConnect = staleViewer.ConnectAsync(seat.RenderRelayUri, token);
        using var staleCapture = await hub.AcceptTcpClientAsync(token);
        var staleStream = staleCapture.GetStream();
        var staleRequest = await CouchCoopHttpRequest.TryReadAsync(staleStream, token);
        host.RequestRenderer("relay", false, null);
        using var disarmedViewer = new ClientWebSocket();
        disarmedViewer.Options.CollectHttpResponseDetails = true;
        try { await disarmedViewer.ConnectAsync(seat.RenderRelayUri, token); }
        catch (WebSocketException) { }
        Expect(disarmedViewer.HttpStatusCode == HttpStatusCode.Gone, "disarming refuses new relays");
        await hubSocket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "stream-ended", token);
        var close = await viewer.ReceiveAsync(buffer.AsMemory(), token);
        Expect(close.MessageType == WebSocketMessageType.Close && viewer.CloseStatus == WebSocketCloseStatus.EndpointUnavailable,
            "the open relay forwards the capture's teardown close");

        seat.Disarmed();
        host.RequestRenderer("relay", true, null);
        seat.Armed(new string('e', 64), width: 1920, listen: listen);
        await WriteCaptureUpgradeAsync(staleStream, staleRequest!, token);
        try { await staleConnect; }
        catch (WebSocketException) { }
        Expect(staleViewer.HttpStatusCode == HttpStatusCode.BadGateway, "a new token rejects the old arm's pending upgrade");
        Console.WriteLine("render-stream presentation relay: 6 checks passed.");
    }

    private static Task WriteCaptureUpgradeAsync(Stream stream, CouchCoopHttpRequest request, CancellationToken token)
    {
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(
            request.Header("Sec-WebSocket-Key") + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        return HttpResponseWriter.WriteRawAsync(stream, 101, "Switching Protocols",
            new Dictionary<string, string> { ["Upgrade"] = "websocket", ["Connection"] = "Upgrade", ["Sec-WebSocket-Accept"] = accept },
            cancellationToken: token);
    }

    private static async Task AssertQuitDuringAspectChangeAsync()
    {
        await using var seat = await RelayedSeat.StartAsync(withCapture: true, deferRestore: true);
        var host = seat.Host!;
        var capture = seat.Capture!;
        host.RequestRenderer("quitting", true, 21.0 / 9);
        seat.Armed(RenderStreamSeatToken, 2520);
        var signals = capture.Signals!;
        host.RequestRenderer("quitting", true, 2);
        Expect(capture.CurrentState == "armed" && capture.ArmCalls == 1
            && capture.PresentationSizes.SequenceEqual([(2160, 1080)]) && !host.PresentationStatus.Ready,
            "aspect change leaves a resize pending on the same arm before quit");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disarmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action? postedQuit = null;
        var quits = 0;
        var sequence = new HostCaptureQuitSequence(() =>
        {
            GameMainThread.Invoke(() =>
            {
                new RenderStreamCaptureQuit(capture, () => disarmed.TrySetResult(), (_, _) => { }).Run();
                entered.SetResult();
                return true;
            });
            return disarmed.Task;
        }, action => postedQuit = action, stopRenderer: host.StopRenderer);
        GameMainThread.Invoke(() =>
        {
            Expect(!sequence.BeforeQuit(true, () => quits++), "quit waits for capture teardown with a resize pending");
            return true;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        GameMainThread.Invoke(() =>
        {
            // Deliver even a callback retained before the fence, as well as the quit's one-shot signal.
            signals.PresentationChanged("2160x1080", "late-session");
            signals.Disarmed();
            capture.EmitDisarmed();
            return true;
        });
        await sequence.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        GameMainThread.Invoke(() =>
        {
            Expect(seat.PendingRestore!.Count > 0 && postedQuit is not null && quits == 0,
                "the swap callback can run before the queued quit replay");
            while (seat.PendingRestore.TryDequeue(out var callback)) callback();
            Expect(capture.ArmCalls == 1 && capture.CurrentState == "standby",
                "quit fence prevents the aspect-change callback from rearming capture");
            host.ClaimPresentationPage("late", "owner");
            host.UpdatePresentationPage("late", "owner", true, true, 21.0 / 9);
            host.RequestRenderer("late", true, 21.0 / 9);
            Expect(!host.IsPresentationPageOwner("late", "owner") && capture.ArmCalls == 1,
                "renderer requests and presentation claims are refused after the quit fence");
            postedQuit!();
            Expect(quits == 1 && capture.ArmCalls == 1 && capture.DisarmCalls == 1,
                "quit replays once without a replacement arm or duplicate disarm");
            return true;
        });
        Console.WriteLine("windowed capture quit fence: 6 passed.");
    }

    private static async Task AssertRevisionPublicationAndCancellationAsync()
    {
        await using var seat = await RelayedSeat.StartAsync(withCapture: true);
        var runtime = seat.Runtime!;
        runtime.ActionSucceeds = true;
        using var socket = await seat.ConnectAsync(AllowedPageOrigin);
        using (var initial = await ReadSessionAsync(socket)) ExpectRenderer(initial.RootElement, "mirror");
        await SendRendererAsync(socket, "stream");
        using (var arming = await ReadRendererAsync(socket, "arming")) ExpectRenderer(arming.RootElement, "arming");
        seat.Armed(RenderStreamSeatToken, width: 1920, sessionId: "armed-session");
        using var armed = await ReadRendererAsync(socket, "armed");
        var state = armed.RootElement.GetProperty("rendererState");
        var epoch = state.GetProperty("presentationEpoch").GetInt64();
        var revision = state.GetProperty("presentationRevision").GetInt64();
        Expect(revision == seat.Host!.PresentationRevision && revision > 0, "renderer state publishes the persistent host revision");
        Expect(state.TryGetProperty("streamSessionId", out var sessionId) && sessionId.GetString() == "armed-session",
            "armed renderer state publishes the capture session ID");

        GameMainThread.Invoke(() =>
        {
            var executor = new BrowserInputExecutor(runtime.NewEnvelopeFactory().RuntimeHost, () => new RevisionPointerTarget());
            typeof(CouchCoopWebSocketConnection).GetField("_inputExecutor", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(seat.SingleConnection(), executor);
            return true;
        });
        async Task Click(string id, int x, long currentRevision, string extra = "")
        {
            await SendControlAsync(socket, $$"""{"type":"input","requestId":"{{id}}","kind":"click","coordX":{{x}},"coordY":100,"presentationEpoch":{{epoch}},"presentationRevision":{{currentRevision}}{{extra}}}""");
            using var result = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "input-result"));
            Expect(result.RootElement.GetProperty("success").GetBoolean(), $"{id} executes through the real input route");
        }

        await Click("press", 100, revision, ""","pressed":true,"targetInstance":"1","localX":0,"localY":0""");
        Expect(runtime.LastActionRequest is { MouseX: 300, MousePressed: true }, "the press binds an offset at the old width");
        var cancellations = runtime.InputCancellations;
        await SendRendererAsync(socket, "stream", "3");
        await SendControlAsync(socket, """{"type":"session-refresh","requestId":"resize-pending"}""");
        using (var pending = await ReadSessionAsync(socket, "resize-pending"))
        {
            state = pending.RootElement.GetProperty("rendererState");
            Expect(state.GetProperty("presentationEpoch").GetInt64() == epoch
                && state.GetProperty("presentationRevision").GetInt64() == revision + 1
                && !state.GetProperty("presentationReady").GetBoolean(), "resize publishes a new unready revision on the same epoch");
            Expect(state.GetProperty("streamSessionId").GetString() == "armed-session",
                "the pending resize retains the previous session ID");
        }
        Expect(runtime.InputCancellations == cancellations + 1, "resizing cancels already injected input");
        GameMainThread.Invoke(() => { seat.Capture!.EmitPresentationChanged(2520, "resized-session"); return true; });
        await SendControlAsync(socket, """{"type":"session-refresh","requestId":"resize-settled"}""");
        using (var settled = await ReadSessionAsync(socket, "resize-settled"))
        {
            state = settled.RootElement.GetProperty("rendererState");
            Expect(state.GetProperty("presentationEpoch").GetInt64() == epoch
                && state.GetProperty("presentationRevision").GetInt64() == revision + 1
                && state.GetProperty("presentationReady").GetBoolean(), "settled renderer state retains the resize revision");
            ExpectDescriptor(settled.RootElement, "resized stream", 2520);
            Expect(state.GetProperty("streamSessionId").GetString() == "resized-session",
                "settled renderer state publishes the replacement capture session ID");
            Expect(!settled.RootElement.GetProperty("renderStream").TryGetProperty("streamSessionId", out _),
                "the endpoint descriptor excludes the capture session ID");
        }
        Expect(runtime.InputCancellations == cancellations + 1, "settlement does not repeat cancellation");
        await Click("after-resize", 200, revision + 1);
        Expect(runtime.LastActionRequest is { MouseX: 200 }, "the next pointer input does not inherit the cancelled binding");
        Console.WriteLine("Renderer revision publication and cancellation: 13 checks plus renderer and descriptor assertions passed.");
    }

    private sealed class RevisionPointerTarget : IPointerTargetFinder, IPointerTargetNode
    {
        public bool IsAlive => true;
        public bool IsVisibleCanvasItem => true;
        public Godot.Transform2D CanvasTransform => new(0, new Godot.Vector2(300, 100));
        public Godot.Vector2? ControlSize => new Godot.Vector2(100, 100);
        public bool MatchesIdentity(string scene, string path) => true;
        public IReadOnlyList<IPointerTargetNode> Find(string scene, string path, bool fresh) => [];
        public IPointerTargetNode? FindInstance(ulong instanceId) => instanceId == 1 ? this : null;
    }

    private static async Task AssertMirrorReturnRestorationAsync()
    {
        await using var seat = await RelayedSeat.StartAsync(withCapture: true, deferRestore: true);
        using var socket = await seat.ConnectAsync(AllowedPageOrigin);
        using (var initial = await ReadSessionAsync(socket)) ExpectRenderer(initial.RootElement, "mirror");
        await SendRendererAsync(socket, "stream", "2.1666666666666665");
        using (var arming = await ReadRendererAsync(socket, "arming")) ExpectRenderer(arming.RootElement, "arming");
        seat.Armed(RenderStreamSeatToken);
        using (var armed = await ReadRendererAsync(socket, "armed")) ExpectDescriptor(armed.RootElement, "return test", 2340);
        await SendRendererAsync(socket, "mirror");
        using (var fallback = await ReadRendererAsync(socket, "disarming"))
            Expect(!fallback.RootElement.GetProperty("rendererState").GetProperty("restoreComplete").GetBoolean(),
                "early fallback explicitly has not restored the presentation");
        await SendControlAsync(socket, "{\"type\":\"watch\",\"on\":true}");
        await AssertNoSceneDeltaAsync(socket, "watch before restore cannot send a wide keyframe");
        Expect(!seat.Runtime!.SceneSubscriptionActive && seat.StreamingDemand == 0, "early watch cannot open the producer");
        seat.Disarmed();
        Expect(seat.PendingRestore!.Count == 1, "disarmed restoration is deferred");
        await AssertNoSceneDeltaAsync(socket, "disarmed signal alone cannot resume capture");
        Expect(!seat.Runtime.SceneSubscriptionActive, "producer stays closed until deferred restoration");
        GameMainThread.Invoke(() => { seat.PendingRestore.Dequeue()(); return true; });
        using (var restored = await ReadRendererAsync(socket, "mirror"))
            Expect(restored.RootElement.GetProperty("rendererState").GetProperty("restoreComplete").GetBoolean(),
                "completion session precedes the returning keyframe");
        Expect(await WaitForSceneSubscriptionAsync(seat.Runtime, true), "restoration automatically resumes early watch demand");
        seat.Runtime.PushSceneDelta(BuildSampleSceneDelta("native-return", 1920, true, ["native-return"]));
        using var first = JsonDocument.Parse(await ReadNextSceneDeltaMatchingAsync(socket,
            root => root.GetProperty("full").GetBoolean()));
        Expect(first.RootElement.GetProperty("orderedIds")[0].GetString() == "native-return",
            "the first returning full scene is produced after restoration");
        await CloseWebSocketSilentlyAsync(socket);
    }

    private static void ExpectDescriptor(JsonElement session, string where, int width = 1920)
    {
        Expect(session.TryGetProperty("renderStream", out var rs), $"{where}: carries renderStream");
        Expect(rs.GetProperty("url").GetString() == "ws://127.0.0.1:13366/render-stream", $"{where}: hub url");
        Expect(rs.GetProperty("resourceBase").GetString() == "http://127.0.0.1:13366", $"{where}: resource base");
        Expect(rs.GetProperty("token").GetString() == RenderStreamSeatToken, $"{where}: the capture's token");
        Expect(rs.GetProperty("protocol").GetInt32() == StreamingSeatLaunch.StreamVersion, $"{where}: seat wire version");
        Expect(rs.GetProperty("webTransport").GetProperty("certificateHashes")[0].GetString() == new string('c', 64),
            $"{where}: this arm's certificate");
        Expect(session.GetProperty("rendererState").GetProperty("state").GetString() == "armed", $"{where}: armed state");
        Expect(rs.GetProperty("presentation").EnumerateArray().Select(e => e.GetInt32()).SequenceEqual([width, 1080]),
            $"{where}: this arm's presentation");
        Expect(!rs.TryGetProperty("presentationRevision", out _), $"{where}: the endpoint omits the renderer revision");
    }

    private static void ExpectRenderer(JsonElement session, string state, string? reason = null)
    {
        var renderer = session.GetProperty("rendererState");
        Expect(renderer.GetProperty("state").GetString() == state, $"renderer state is {state}");
        if (reason is null) Expect(!renderer.TryGetProperty("reason", out _), "absent renderer reason is omitted");
        else Expect(renderer.GetProperty("reason").GetString() == reason, "renderer failure reason");
        Expect(!session.TryGetProperty("renderStream", out _), "no descriptor before armed or after disarm");
    }

    private static Task SendControlAsync(ClientWebSocket socket, string json)
        => socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    private static Task SendRendererAsync(ClientWebSocket socket, string renderer, string? aspect = null)
        => SendControlAsync(socket, "{\"type\":\"renderer\",\"rendererProtocol\":2,\"renderer\":\"" + renderer + "\""
            + (aspect is null ? "" : ",\"aspect\":" + aspect) + "}");

    private static async Task<JsonDocument> ReadRendererAsync(ClientWebSocket socket, string state)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var document = JsonDocument.Parse(await ReadWsMessageAsync(socket, deadline.Token));
            if (document.RootElement.TryGetProperty("rendererState", out var renderer)
                && renderer.GetProperty("state").GetString() == state) return document;
            document.Dispose();
        }
    }

    private static async Task<JsonDocument> ReadSessionAsync(ClientWebSocket socket, string? requestId = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var document = JsonDocument.Parse(await ReadWsMessageAsync(socket, deadline.Token));
            if (document.RootElement.TryGetProperty("type", out var type) && type.GetString() == "session"
                && (requestId is null || document.RootElement.GetProperty("requestId").GetString() == requestId)) return document;
            document.Dispose();
        }
    }

    // A seat's real browser server behind its private pipe, and a "host" listener that relays a browser's upgrade to
    // it the way CouchCoopBrowserServer.RelaySeatWebSocketAsync does: the raw header, Origin included, byte for byte.
    private sealed class RelayedSeat : IAsyncDisposable
    {
        private readonly TempStaticRoot _root;
        private readonly HopCountingMainThread _mainThread;
        private readonly IGameMainThread _previousThread;
        private readonly CouchCoopBrowserServer _server;
        private readonly SeatBrowserPipe _pipe;
        private readonly TcpListener _host;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _relay;
        internal HotReloadableBrowserServerHost? Host;
        internal TrackingRendererHost? DemandHost;
        internal RenderStreamSwapTests.FakeCapture? Capture;
        internal int StreamingDemand;
        internal RecordingSpirectlRuntime? Runtime;
        internal Queue<Action>? PendingRestore;
        private ICouchCoopHotGeneration? _hotGeneration;

        private ICouchCoopHotGeneration CreateHotGeneration()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "CouchCoop.Mod.HotReload.dll");
            var logic = Assembly.LoadFrom(path).GetType("CouchCoop.Mod.HotReload.CouchCoopHotLogic", throwOnError: true)!;
            Expect(logic.Assembly != typeof(CouchCoopBrowserServer).Assembly, "the route uses the separately compiled server generation");
            return (ICouchCoopHotGeneration)logic.GetMethod("CreateGeneration")!.Invoke(null,
                [DemandHost!, new HotReloadActivationContext(1, _root.Path, path)])!;
        }

        internal async Task ReloadAsync()
        {
            await _hotGeneration!.StopAsync(new("server-reload", 2), CancellationToken.None);
            await _hotGeneration.DisposeAsync();
            _hotGeneration = CreateHotGeneration();
        }

        private Task ServeSeatAsync(Stream stream, bool secure, IPAddress address, CancellationToken cancellation)
            => _hotGeneration is ICouchCoopAddressedStreamGeneration addressed
                ? addressed.ServeAsync(stream, secure, address, cancellation)
                : _server.ServeAsync(stream, secure, address, cancellation);

        internal Uri RenderRelayUri => new UriBuilder(_server.BaseUri!)
            { Scheme = "ws", Path = $"/render-stream/{Host!.RenderStreamSeatRoute}/ws" }.Uri;

        internal void Armed(string token, int width = 2340, string? hash = null, string? sessionId = null, string listen = "127.0.0.1:13366")
            => GameMainThread.Invoke(() => { Capture!.EmitArmed(new(listen, token, hash ?? new string('c', 64),
                $"{width}x1080", StreamingSeatLaunch.StreamVersion, sessionId)); return true; });
        internal void Disarmed() => GameMainThread.Invoke(() => { Capture!.EmitDisarmed(); return true; });
        internal void FailStream(string reason) => GameMainThread.Invoke(() => { Capture!.EmitStreamEnded(reason); return true; });
        internal Task StopServerAsync() => _server.StopGenerationAsync();
        internal CouchCoopWebSocketConnection SingleConnection()
            => ((ConcurrentDictionary<Guid, CouchCoopWebSocketConnection>)typeof(CouchCoopBrowserServer)
                .GetField("_connections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_server)!).Values.Single();

        private RelayedSeat(TempStaticRoot root, HopCountingMainThread mainThread, IGameMainThread previousThread,
            CouchCoopBrowserServer server, SeatBrowserPipe pipe, TcpListener host, string pipeName, string pipeToken)
        {
            _root = root;
            _mainThread = mainThread;
            _previousThread = previousThread;
            _server = server;
            _pipe = pipe;
            _host = host;
            _relay = RelayLoopAsync(pipeName, pipeToken);
        }

        public static async Task<RelayedSeat> StartAsync(bool withCapture = false, bool hotGeneration = false, bool deferRestore = false,
            Func<bool, SessionFacts>? readSessionFacts = null)
        {
            var root = new TempStaticRoot();
            var previous = GameMainThread.Source;
            var mainThread = new HopCountingMainThread();
            GameMainThread.Source = mainThread;
            HotReloadableBrowserServerHost? host = null;
            CouchCoopBrowserServer? server = null;
            SeatBrowserPipe? pipe = null;
            TcpListener? listener = null;
            RelayedSeat? seat = null;
            try
            {
                var runtime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.MultiplayerRun };
                var pendingRestore = new Queue<Action>();
                RenderStreamSwapTests.FakeCapture? capture = null;
                if (withCapture)
                {
                    capture = new([]);
                    capture.BeforeArm = () => Expect(Thread.CurrentThread.Name == "test-game-main", "Arm runs on the game main thread");
                    capture.BeforeDisarm = () => Expect(Thread.CurrentThread.Name == "test-game-main", "Disarm runs on the game main thread");
                    var injectedCapture = capture;
                    host = new(runtime.NewEnvelopeFactory().RuntimeHost, root.Path);
                    host.CreateRendererSwap = changed => new RenderStreamSwap(injectedCapture,
                        (_, _) => new NoopCancellation(), _ => { }, () => { }, changed, _ => { },
                        deferSignal: deferRestore ? pendingRestore.Enqueue : null);
                }
                var demandHost = host is null ? null : new TrackingRendererHost(host);
                var envelopeFactory = runtime.NewEnvelopeFactory();
                if (readSessionFacts is not null)
                    envelopeFactory = new BrowserStateEnvelopeFactory(envelopeFactory.RuntimeHost, readSessionFacts: readSessionFacts);
                server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path), new CapturingAssetAdapter(),
                    envelopeFactory, preferredPort: 0, isHeadlessClient: true,
                    hostBrowserAccess: new TestHostBrowserAccess(), rendererSwapHost: demandHost,
                    onSceneStreamingDemandChanged: (count, _) => { if (seat is not null) seat.StreamingDemand = count; });
                await server.StartAsync();
                var pipeName = SeatBrowserPipe.EndpointFor("CouchRsTest" + Guid.NewGuid().ToString("N"));
                var pipeToken = new string('c', 64);
                pipe = SeatBrowserPipe.Start(pipeName, pipeToken,
                    (stream, secure, address, cancellation) => seat!.ServeSeatAsync(stream, secure, address, cancellation));
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                seat = new RelayedSeat(root, mainThread, previous, server, pipe, listener, pipeName, pipeToken)
                { Host = host, Capture = capture, DemandHost = demandHost, Runtime = runtime, PendingRestore = pendingRestore };
                if (hotGeneration) seat._hotGeneration = seat.CreateHotGeneration();
                return seat;
            }
            catch
            {
                // A start that fails part-way must not leave its server, pipe or swapped main thread behind: the
                // full run carries on into suites that assert nothing is still listening. A built seat owns the
                // root and main thread (its DisposeAsync releases them), so they are released here only otherwise.
                var ownedBySeat = seat is not null;
                try
                {
                    if (seat is not null)
                    {
                        await seat.DisposeAsync();
                    }
                    else
                    {
                        listener?.Stop();
                        if (pipe is not null) await pipe.DisposeAsync();
                        if (server is not null) await server.DisposeAsync();
                        if (host is not null) await host.DisposeAsync();
                    }
                }
                catch
                {
                    // The start failure is the one to report.
                }
                finally
                {
                    GameMainThread.Source = previous;
                    if (!ownedBySeat)
                    {
                        try
                        {
                            mainThread.Dispose();
                            root.Dispose();
                        }
                        catch
                        {
                            // Never replace the start failure.
                        }
                    }
                }
                throw;
            }
        }

        public async Task<ClientWebSocket> ConnectAsync(string? origin, string? rendererPage = null)
        {
            var socket = new ClientWebSocket();
            if (origin is not null) socket.Options.SetRequestHeader("Origin", origin);
            var port = ((IPEndPoint)_host.LocalEndpoint).Port;
            var pageQuery = rendererPage is null ? "" : "&rendererPage=" + Uri.EscapeDataString(rendererPage);
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws?seat=rs&{GatedQuery}{pageQuery}"), CancellationToken.None);
            return socket;
        }

        public async Task<JsonDocument> SessionAsync(string? origin, bool wantsStream = false, string? aspect = null)
        {
            using var socket = await ConnectAsync(origin);
            var session = await ReadSessionAsync(socket);
            if (wantsStream)
            {
                session.Dispose();
                await SendRendererAsync(socket, "stream", aspect);
                session = await ReadRendererAsync(socket, "armed");
            }
            await CloseWebSocketSilentlyAsync(socket);
            return session;
        }

        private async Task RelayLoopAsync(string pipeName, string pipeToken)
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient browser;
                try
                {
                    browser = await _host.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception) when (_stop.IsCancellationRequested)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    using (browser)
                    {
                        var stream = browser.GetStream();
                        var header = await ReadUpgradeHeaderAsync(stream, _stop.Token);
                        try
                        {
                            await SeatBrowserPipe.RelayAsync(pipeName, pipeToken, stream, header, IPAddress.Loopback,
                                false, _stop.Token);
                        }
                        catch (Exception) when (_stop.IsCancellationRequested)
                        {
                        }
                    }
                });
            }
        }

        private static async Task<byte[]> ReadUpgradeHeaderAsync(Stream stream, CancellationToken cancellation)
        {
            using var header = new MemoryStream();
            var next = new byte[1];
            while (header.Length < 8192)
            {
                if (await stream.ReadAsync(next, cancellation) == 0) throw new EndOfStreamException("browser closed");
                header.WriteByte(next[0]);
                var bytes = header.GetBuffer();
                var length = (int)header.Length;
                if (length >= 4 && bytes[length - 4] == '\r' && bytes[length - 3] == '\n'
                    && bytes[length - 2] == '\r' && bytes[length - 1] == '\n')
                {
                    return header.ToArray();
                }
            }

            throw new InvalidDataException("upgrade header too long");
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _host.Stop();
            try { await _relay; } catch { }
            await _pipe.DisposeAsync();
            await _server.DisposeAsync();
            if (_hotGeneration is not null)
            {
                await _hotGeneration.StopAsync(new("test-dispose", 0), CancellationToken.None);
                await _hotGeneration.DisposeAsync();
            }
            if (Host is not null) await Host.DisposeAsync();
            GameMainThread.Source = _previousThread;
            _mainThread.Dispose();
            _root.Dispose();
            _stop.Dispose();
        }
    }

    private sealed class TrackingRendererHost(HotReloadableBrowserServerHost host) : IHotRendererSwapHost, IHotPresentationHost, IHotServerHost,
        IHotBrowserDemandHost, IHotRenderStreamRelayHost
    {
        public object RuntimeHost => host.RuntimeHost;
        public object? HeadlessManager => host.HeadlessManager;
        public string StaticRoot => host.StaticRoot;
        public string? ResourceCacheRoot => host.ResourceCacheRoot;
        public bool IsHeadlessClient => host.IsHeadlessClient;
        public void Log(string message) => host.Log(message);
        public Action<int, long> CreateBrowserDemandReporter() => host.CreateBrowserDemandReporter();
        internal int Subscribers;
        internal TaskCompletionSource Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public (string State, string? Reason,
            (string Listen, string Token, string CertificateHash, string RootSize, int StreamVersion)? Snapshot) RendererStatus
            => host.RendererStatus;
        public (long Epoch, bool Ready, int Width, int Height) PresentationStatus => host.PresentationStatus;
        public (long Epoch, bool Ready, int Width, int Height, long Revision) PresentationStatusWithRevision => host.PresentationStatusWithRevision;
        public long PresentationRevision => host.PresentationRevision;
        public string? StreamSessionId => host.StreamSessionId;
        public bool SupportsRenderStreamRelay => host.SupportsRenderStreamRelay;
        public string? RenderStreamSeatRoute => host.RenderStreamSeatRoute;
        public void ClaimPresentationPage(string pageId, string owner) => host.ClaimPresentationPage(pageId, owner);
        public bool IsPresentationPageOwner(string pageId, string owner) => host.IsPresentationPageOwner(pageId, owner);
        public void UpdatePresentationPage(string pageId, string owner, bool watch, bool? stream, double? aspect)
            => host.UpdatePresentationPage(pageId, owner, watch, stream, aspect);
        public void ReleasePresentationPage(string pageId, string owner)
        {
            host.ReleasePresentationPage(pageId, owner);
            Released.TrySetResult();
        }
        public bool MirrorRestoreComplete => host.MirrorRestoreComplete;
        public bool WantsRenderStream(string pageId) => host.WantsRenderStream(pageId);
        public void RequestRenderer(string pageId, bool wantsStream, double? aspect) => host.RequestRenderer(pageId, wantsStream, aspect);
        public void ReleaseRenderer(string pageId)
        {
            host.ReleaseRenderer(pageId);
            Released.TrySetResult();
        }
        public IDisposable SubscribeRendererChanged(Action handler)
        {
            Interlocked.Increment(ref Subscribers);
            var subscription = host.SubscribeRendererChanged(handler);
            return new CallbackCancellation(() => { subscription.Dispose(); Interlocked.Decrement(ref Subscribers); });
        }
    }

    private sealed class CallbackCancellation(Action callback) : IDisposable
    {
        public void Dispose() => callback();
    }

    private sealed class NoopCancellation : IDisposable
    {
        public void Dispose() { }
    }
}
