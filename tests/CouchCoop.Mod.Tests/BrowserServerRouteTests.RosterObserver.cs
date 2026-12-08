using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    /// <summary>
    /// PREREQUISITE — `screen.mirrorMode` must stay LIVE on a MIRROR-ONLY host.
    /// <para>
    /// The gate is client-driven off the session's `screen.mirrorMode`, so if that value can never change the gate
    /// latches shut: a viewer that arrived while the host was on a multiplayer screen would sit on the picker
    /// forever, even after the host quit to the main menu. Session re-sends are driven from the roster observer
    /// (CouchCoopRosterReaction), which runs for a viewer parked on the picker — so on a host whose only clients are
    /// mirrors, an already-open picker stays current (a returning client never noticed staleness, because it opens a
    /// fresh socket and gets fresh data on connect).
    /// </para>
    /// <para>
    /// Asserted on a DEDICATED server so there is provably no stateful connection propping the observer up.
    /// </para>
    /// </summary>
    private static async Task AssertMirrorOnlyHostKeepsSessionsLiveAsync(string rootPath)
    {
        var runtime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.MultiplayerRun };
        var roster = new CouchCoopRosterObserverTests.FakeRosterFeed();
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(rootPath),
            new CapturingAssetAdapter(),
            runtime.NewEnvelopeFactory(),
            preferredPort: TestPorts.ReserveEphemeralPort(),
            subscribeRoster: roster.Subscribe, hostBrowserAccess: new TestHostBrowserAccess());
        var baseUri = await server.StartAsync();

        Expect(!roster.Active, "no clients → no roster observer");

        // ONE mirror client, GATED (the join-picker case). No stateful client exists on this server at all.
        using var gated = new ClientWebSocket();
        await gated.ConnectAsync(
            new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri,
            CancellationToken.None);
        using (var session = JsonDocument.Parse(await ReadWsMessageAsync(gated)))
        {
            Expect(session.RootElement.GetProperty("screen").GetProperty("kind").GetString() == "run", "the connect session reports the host's current screen");
        }

        Expect(
            await WaitForAsync(() => roster.Active),
            "a GATED mirror connection keeps the roster observer alive (the only source of session re-sends on a mirror-only host)");
        Expect(!runtime.SceneSubscriptionActive, "...while the expensive SCENE observer stays stopped");

        // The host leaves the run: the gated viewer must be TOLD, or its gate can never re-open.
        runtime.Mode = RuntimeStateMode.Lobby;
        roster.Push(CouchCoopRosterObserverTests.Roster(2));
        using (var resent = JsonDocument.Parse(await ReadNextSessionWithScreenKindAsync(gated, "lobby")))
        {
            Expect(
                resent.RootElement.GetProperty("screen").GetProperty("kind").GetString() == "lobby",
                "the host's screen change is pushed to the gated viewer as a fresh `session` (this is what un-latches the gate)");
        }

        await CloseWebSocketSilentlyAsync(gated);
        Expect(
            await WaitForAsync(() => !roster.Active),
            "the roster observer stops again once the last (gated) mirror client leaves");

        // The GATE IS THE WHOLE RULE. `GatedMirrorConnectionsLocked > 0` is the observer's ONLY start condition, so a
        // viewer that is WATCHING must not start it: a streaming viewer learns about a screen change from the scene
        // stream itself (ResendSessionsIfSceneScreenChanged), and paying for a second observer on top of the producer
        // walk is exactly what the gate exists to avoid.
        using (var streaming = new ClientWebSocket())
        {
            await streaming.ConnectAsync(
                new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=1&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri,
                CancellationToken.None);
            _ = await ReadWsMessageAsync(streaming); // the anonymous connect session
            Expect(
                await WaitForAsync(() => runtime.SceneSubscriptionActive),
                "a WATCHING mirror connection starts the scene observer");
            await Task.Delay(200);
            Expect(
                !roster.Active,
                "…and does NOT keep the roster observer — only a GATED viewer does (it may exist for the instant between the connection registering and its stream gate opening)");
            await CloseWebSocketSilentlyAsync(streaming);
        }

        await server.StopAsync();
    }

    /// <summary>
    /// The roster observer's route half, on servers of their own (the `seats` verb).
    /// </summary>
    internal static async Task RunRosterObserverRoutesAsync()
    {
        using var root = new TempStaticRoot();
        await AssertMirrorOnlyHostKeepsSessionsLiveAsync(root.Path);
        await AssertRosterObserverDrivesTheServerAsync(root.Path);
        Console.WriteLine("roster observer routes: ok");
    }

    // The server acts on the observer's rosters, through the real listener, a real seat manager and a fake seat process:
    //   * the first roster and every CHANGED one re-send the gated viewer's session, once; a repeat sends nothing;
    //   * a roster the observer could not read (null) does nothing at all, and nothing retries it;
    //   * detached seats are reaped only once the game has left BOTH the run and any lobby;
    //   * a roster read by an observer that has since stopped is dropped.
    private static async Task AssertRosterObserverDrivesTheServerAsync(string rootPath)
    {
        var runtime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.Lobby };
        var roster = new CouchCoopRosterObserverTests.FakeRosterFeed();
        var seat = new SeatProcessStub();
        var peerEvictions = 0;
        using var manager = new HeadlessClientManager(
            launcher: _ => seat,
            readinessProbe: (_, _) => Task.FromResult(true),
            maxSeatsProbe: () => 3, registerProcessExit: false);
        var browser = Guid.NewGuid();
        Expect(await manager.EnsureHeadlessAsync(browser, "Ann", default) is not null, "a seat is launched for the browser");
        manager.MarkDetached(browser); // the browser dropped mid-run and never came back
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(rootPath),
            new CapturingAssetAdapter(),
            runtime.NewEnvelopeFactory(disconnectSeatPeer: _ => Interlocked.Increment(ref peerEvictions)),
            headlessManager: manager,
            isHeadlessClient: false,
            preferredPort: TestPorts.ReserveEphemeralPort(),
            subscribeRoster: roster.Subscribe, hostBrowserAccess: new TestHostBrowserAccess());
        var baseUri = await server.StartAsync();

        using var gated = new ClientWebSocket();
        await gated.ConnectAsync(
            new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri,
            CancellationToken.None);
        _ = await ReadWsMessageAsync(gated); // the anonymous connect session
        Expect(await WaitForAsync(() => roster.Active), "the gated viewer starts the roster observer");

        // 1. A roster change re-sends the session once. A repeat, and an unreadable roster, send nothing.
        roster.Push(CouchCoopRosterObserverTests.Roster(1));
        _ = await ReadNextWsMessageOfTypeAsync(gated, "session");
        roster.Push(CouchCoopRosterObserverTests.Roster(1));
        roster.Push(null);
        Expect(await SessionsUntilPongAsync(gated, settleMs: 400) == 0, "an unchanged roster, and an unreadable one, re-send nothing");
        roster.Push(CouchCoopRosterObserverTests.Roster(2));
        _ = await ReadNextWsMessageOfTypeAsync(gated, "session");
        Expect(await SessionsUntilPongAsync(gated, settleMs: 300) == 0, "a changed roster re-sends exactly once");

        // 2. No reap while the game is in a lobby, in the run (including its end-of-run summary), or could not be read.
        roster.Push(CouchCoopRosterObserverTests.InRun());
        _ = await ReadNextWsMessageOfTypeAsync(gated, "session");
        roster.Push(CouchCoopRosterObserverTests.Roster(2));
        _ = await ReadNextWsMessageOfTypeAsync(gated, "session");
        roster.Push(null);
        await Task.Delay(300);
        Expect(!seat.Killed, "a lobby, a run and an unreadable roster all leave the detached seat alone");

        // 3. A roster read by an observer that has since stopped is dropped: the viewer leaves, and only then does the
        //    stale menu roster arrive.
        await CloseWebSocketSilentlyAsync(gated);
        Expect(await WaitForAsync(() => !roster.Active), "the roster observer stops with the last gated viewer");
        roster.PushToSubscription(0, CouchCoopRosterObserverTests.Menu());
        await Task.Delay(300);
        Expect(!seat.Killed, "a roster from a stopped observer is dropped: it reaps nothing");

        // 4. The next viewer starts a fresh observer, and leaving to the menu reaps the detached seat.
        using var second = new ClientWebSocket();
        await second.ConnectAsync(
            new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri,
            CancellationToken.None);
        _ = await ReadWsMessageAsync(second);
        Expect(await WaitForAsync(() => roster.Active && roster.Subscribes == 2), "a new viewer starts a new observer");
        var actionsBefore = runtime.Calls.Count(call => call == "ExecuteAction");
        roster.Push(CouchCoopRosterObserverTests.Menu());
        Expect(await WaitForAsync(() => seat.Killed), "leaving to the menu reaps the detached seat");
        Expect(await WaitForAsync(() => Volatile.Read(ref peerEvictions) == 1
            && runtime.Calls.Count(call => call == "ExecuteAction") >= actionsBefore + 1),
            "…evicts its peer through the host runtime and clears its name override");
        await CloseWebSocketSilentlyAsync(second);
        await server.StopAsync();
    }

    // Send a fence `ping` after letting the host settle, then count the `session` frames that arrive before its `pong`.
    private static async Task<int> SessionsUntilPongAsync(ClientWebSocket socket, int settleMs)
    {
        await Task.Delay(settleMs);
        var ping = Encoding.UTF8.GetBytes($"{{\"type\":\"ping\",\"t0\":{Environment.TickCount64 % 1_000_000}}}");
        await socket.SendAsync(ping, WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
        var sessions = 0;
        using var cancellationSource = new CancellationTokenSource(5000);
        while (true)
        {
            using var document = JsonDocument.Parse(await ReadWsMessageAsync(socket, cancellationSource.Token));
            var type = document.RootElement.GetProperty("type").GetString();
            if (type == "pong")
            {
                return sessions;
            }

            if (type == "session")
            {
                sessions++;
            }
        }
    }

    // Read until a `session` frame reporting the given screen kind (skipping any earlier re-send).
    private static async Task<string> ReadNextSessionWithScreenKindAsync(ClientWebSocket socket, string kind, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                throw new TimeoutException($"Timed out waiting for a session with screen kind '{kind}'.");
            }

            var message = await ReadNextWsMessageOfTypeAsync(socket, "session", (int)Math.Min(remaining, int.MaxValue)).ConfigureAwait(false);
            using var document = JsonDocument.Parse(message);
            if (document.RootElement.GetProperty("screen").GetProperty("kind").GetString() == kind)
            {
                return message;
            }
        }
    }
}
