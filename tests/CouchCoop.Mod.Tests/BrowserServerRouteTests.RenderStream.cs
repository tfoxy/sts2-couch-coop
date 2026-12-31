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
            using var socket = await seat.ConnectAsync(AllowedPageOrigin);
            using (var session = await ReadSessionAsync(socket)) ExpectRenderer(session.RootElement, "mirror");
            await CloseWebSocketSilentlyAsync(socket);
        }

        await using (var seat = await RelayedSeat.StartAsync())
        {
            using var socket = await seat.ConnectAsync(AllowedPageOrigin);
            using (var session = await ReadSessionAsync(socket)) ExpectRenderer(session.RootElement, "mirror");
            await SendRendererAsync(socket, "stream");
            using (var session = await ReadSessionAsync(socket)) ExpectRenderer(session.RootElement, "failed", "no-capture");
            await SendRendererAsync(socket, "mirror");
            using (var session = await ReadSessionAsync(socket)) ExpectRenderer(session.RootElement, "failed", "no-capture");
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
        Console.WriteLine("render-stream seat routes passed.");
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
            await AssertMirrorReturnRestorationAsync();

            await using var hotSeat = await RelayedSeat.StartAsync(withCapture: true, hotGeneration: true);
            using var beforeReload = await hotSeat.ConnectAsync(AllowedPageOrigin);
            using (var initial = await ReadSessionAsync(beforeReload)) ExpectRenderer(initial.RootElement, "mirror");
            hotSeat.Request("other", wantsStream: true);
            using (var arming = await ReadRendererAsync(beforeReload, "mirror")) ExpectRenderer(arming.RootElement, "mirror");
            hotSeat.Armed(RenderStreamSeatToken, width: 1920, sessionId: "hot-session");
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
            using (var current = await ReadSessionAsync(afterReload)) ExpectRenderer(current.RootElement, "mirror");
            Expect(hotSeat.Host!.SessionPublication.SessionId == "hot-session",
                "the replacement hot generation reads the existing capture session ID");
            Expect(hotSeat.DemandHost.Subscribers == 1, "the replacement hot generation subscribes once");
            hotSeat.Request("other", wantsStream: false);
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
            persistent.UpdatePresentationPage("mirror", "watcher", false, false, null);
            persistent.UpdatePresentationPage("mirror", "watcher", true, false, null);
            Expect(persistent.PresentationStatus.Ready && leaseSeat.Capture!.DisarmCalls == 0,
                "a page of the old renderer that starts or stops watching keeps the capture of a reconnecting client");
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
            var leases = (System.Collections.IDictionary)typeof(HotReloadableBrowserServerHost)
                .GetField("_presentationPages", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(identityHost)!;
            var lease = leases[pageIdentity]!;
            Expect(leases.Count == 1 && lease.GetType().GetProperty("Owner")!.GetValue(lease) is string,
                "normalized rendererPage leases survive a stale connection's release");
            using var anonymous = await identitySeat.ConnectAsync(AllowedPageOrigin);
            using (var initial = await ReadSessionAsync(anonymous)) ExpectRenderer(initial.RootElement, "mirror");
            using var malformed = await identitySeat.ConnectAsync(AllowedPageOrigin, "invalid");
            using (var initial = await ReadSessionAsync(malformed)) ExpectRenderer(initial.RootElement, "mirror");
            var identityPages = (System.Collections.IDictionary)typeof(HotReloadableBrowserServerHost)
                .GetField("_presentationPages", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(identityHost)!;
            Expect(identityPages.Count == 3 && !identityPages.Contains("invalid"),
                "missing and malformed page identities fall back to separate connection leases");
            await identitySeat.StopServerAsync();
            Expect(identitySeat.DemandHost!.Subscribers == 0, "the stopped generation unsubscribes from renderer changes");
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
        runtime.ReplayFullSceneOnSubscribe = true;
        using var socket = await seat.ConnectAsync(AllowedPageOrigin);
        using (var initial = await ReadSessionAsync(socket)) ExpectRenderer(initial.RootElement, "mirror");
        await SendControlAsync(socket, "{\"type\":\"watch\",\"on\":true}");
        Expect(await WaitForSceneSubscriptionAsync(runtime, true), "the old page watches the scene");
        runtime.PushSceneDelta(BuildSampleSceneDelta());
        await ReadFullSceneAsync(socket, CancellationToken.None);

        async Task Click(string id, int x, string extra = "")
        {
            var (epoch, revision) = (seat.Host!.PresentationStatus.Epoch, seat.Host.PresentationRevision);
            await SendControlAsync(socket, $$"""{"type":"input","requestId":"{{id}}","kind":"click","coordX":{{x}},"coordY":100,"presentationEpoch":{{epoch}},"presentationRevision":{{revision}}{{extra}}}""");
            using var result = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "input-result"));
            Expect(result.RootElement.GetProperty("success").GetBoolean(), $"{id} executes through the real input route");
        }

        await Click("press", 100, ""","pressed":true""");
        Expect(runtime.LastActionRequest is { MouseX: 100, MousePressed: true }, "the press is held in the game");
        var cancellations = runtime.InputCancellations;
        var before = seat.Host!.PresentationRevision;
        seat.Request("other", wantsStream: true);
        var armed = seat.Host.PresentationRevision;
        Expect(armed > before && runtime.InputCancellations == cancellations + 1,
            "the arm moves the revision and cancels already injected input");
        seat.Armed(RenderStreamSeatToken, width: 1920, sessionId: "armed-session");
        await ReadFullSceneAsync(socket, CancellationToken.None);
        using (var settled = await ReadSessionRefreshedAsync(socket, "arm-settled"))
        {
            var state = settled.RootElement.GetProperty("rendererState");
            Expect(state.GetProperty("presentationRevision").GetInt64() == armed
                && state.GetProperty("presentationReady").GetBoolean(), "renderer state publishes the persistent host revision");
            Expect(!settled.RootElement.TryGetProperty("renderStream", out _), "the old page is told no endpoint");
        }
        Expect(runtime.InputCancellations == cancellations + 1, "settlement does not repeat cancellation");
        await Click("after-arm", 200);
        Expect(runtime.LastActionRequest is { MouseX: 200 }, "the next pointer input lands after the cancellation");
    }

    private static async Task<JsonDocument> ReadSessionRefreshedAsync(ClientWebSocket socket, string requestId)
    {
        await SendControlAsync(socket, "{\"type\":\"session-refresh\",\"requestId\":\"" + requestId + "\"}");
        return await ReadSessionAsync(socket, requestId);
    }

    // A seat whose screen is still coming back from a session client's width sends the old page no scene.
    private static async Task AssertMirrorReturnRestorationAsync()
    {
        await using var seat = await RelayedSeat.StartAsync(withCapture: true, deferRestore: true);
        seat.Request("other", wantsStream: true, 21.0 / 9);
        seat.Armed(RenderStreamSeatToken);
        seat.Request("other", wantsStream: false);
        using var socket = await seat.ConnectAsync(AllowedPageOrigin);
        using (var initial = await ReadSessionAsync(socket))
            Expect(!initial.RootElement.GetProperty("rendererState").GetProperty("restoreComplete").GetBoolean(),
                "the screen is explicitly not restored yet");
        await SendControlAsync(socket, "{\"type\":\"watch\",\"on\":true}");
        await AssertNoSceneDeltaAsync(socket, "watch before restore cannot send a wide keyframe");
        Expect(!seat.Runtime!.SceneSubscriptionActive && seat.StreamingDemand == 0, "early watch cannot open the producer");
        seat.Disarmed();
        Expect(seat.PendingRestore!.Count == 1, "disarmed restoration is deferred");
        await AssertNoSceneDeltaAsync(socket, "disarmed signal alone cannot resume capture");
        Expect(!seat.Runtime.SceneSubscriptionActive, "producer stays closed until deferred restoration");
        GameMainThread.Invoke(() => { seat.PendingRestore.Dequeue()(); return true; });
        for (var complete = false; !complete;)
        {
            using var session = await ReadRendererAsync(socket, "mirror");
            complete = session.RootElement.GetProperty("rendererState").GetProperty("restoreComplete").GetBoolean();
        }
        Expect(await WaitForSceneSubscriptionAsync(seat.Runtime, true), "restoration automatically resumes early watch demand");
        seat.Runtime.PushSceneDelta(BuildSampleSceneDelta("native-return", 1920, true, ["native-return"]));
        using var first = JsonDocument.Parse(await ReadNextSceneDeltaMatchingAsync(socket,
            root => root.GetProperty("full").GetBoolean()));
        Expect(first.RootElement.GetProperty("orderedIds")[0].GetString() == "native-return",
            "the first returning full scene is produced after restoration");
        await CloseWebSocketSilentlyAsync(socket);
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
        // A session client's renderer choice, as far as the capture sees it.
        internal void Request(string page, bool wantsStream, double? aspect = null) => Host!.RequestRenderer(page, wantsStream, aspect);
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
