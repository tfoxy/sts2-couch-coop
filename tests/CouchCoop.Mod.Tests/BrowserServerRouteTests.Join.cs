using System.Net.WebSockets;
using System.Text.Json;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    internal const string JoinFaultVerb = "join-fault-harness";

    /// <summary>
    /// Serve the real browser server with a launcher that THROWS, so a real browser can be driven through the
    /// join-failure path against real server code. The automated twin is
    /// <c>AssertJoinFaultReachesTheViewerAsync</c>, which asserts the wire; this exists to put actual pixels
    /// behind the claim that the picker renders the failure.
    /// </summary>
    internal static async Task<int> ServeJoinFaultAsync(string[] args)
    {
        var staticRoot = args.Length > 1 ? args[1] : throw new ArgumentException("usage: join-fault-harness <staticRoot> [port]");
        var port = args.Length > 2 ? int.Parse(args[2]) : 13400;
        // This runs ALONE in a fresh process, unlike the suite, so a first-touch static initializer failure on a
        // connection thread would otherwise take the process down with nothing printed at all.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Console.Error.WriteLine($"[join-fault-harness] UNHANDLED: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
            Console.Error.WriteLine($"[join-fault-harness] UNOBSERVED: {e.Exception}");

        // Arm the visual suspender's CAPTURED-BASELINE fast path, exactly as HostPerformanceEnvelopeTests does.
        // Without it every `session` build hops to the Godot main thread for the real MaxFps, which in a runner
        // with no native Godot is a SIGSEGV — the process dies on the first WebSocket with nothing printed. The
        // suite only survives because HostPerformanceEnvelopeTests runs first and leaves these set.
        var suspender = typeof(CouchCoopHeadlessVisualSuspender);
        const System.Reflection.BindingFlags Statics =
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        suspender.GetField("_baselineMaxFps", Statics)!.SetValue(null, 60);
        suspender.GetField("_baselineCaptured", Statics)!.SetValue(null, true);
        const string faultText = "The given key 'MALLOC_ARENA_MAX' was not present in the dictionary.";

        // "host" is what makes DescribeMirrorJoinContext report SpawnAllowed — without it the join is refused
        // earlier (not-a-session-player) and never reaches the launcher we want to blow up.
        var runtime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.Lobby, LobbyNetGameType = "host" };
        // The join reads the game through the typed facts now, so the harness's game is described to them as well.
        using var facts = runtime.InstallGameFacts();
        using var manager = new HeadlessClientManager(launcher: _ => throw new KeyNotFoundException(faultText), registerProcessExit: false);
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(staticRoot),
            new CapturingAssetAdapter(),
            runtime.NewEnvelopeFactory(),
            preferredPort: port,
            headlessManager: manager,
            isHeadlessClient: false, hostBrowserAccess: new TestHostBrowserAccess());

        var baseUri = await server.StartAsync();
        Console.WriteLine($"join-fault-harness listening on {baseUri} (every join throws: {faultText})");
        Console.Out.Flush();
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 0;
    }

    private static void AssertAssignmentDtos()
    {
        var runtime = new RecordingSpirectlRuntime();
        var factory = runtime.NewEnvelopeFactory();

        var trimmed = factory.CreateSessionEnvelope("  Alice  ", "session", null).GetAwaiter().GetResult();
        using var trimmedJson = JsonDocument.Parse(BrowserJson.Serialize(trimmed));
        Expect(trimmedJson.RootElement.GetProperty("session").GetProperty("name").GetString() == "Alice", "assignment trims names exactly");
        Expect(trimmedJson.RootElement.GetProperty("players").EnumerateArray().Count(player => player.GetProperty("name").GetString() == "Alice") == 1, "duplicate name rejoins existing identity");

        runtime.Mode = RuntimeStateMode.Unsupported;
        var unsupported = factory.CreateSessionEnvelope("Alice", "session", null).GetAwaiter().GetResult();
        using var unsupportedJson = JsonDocument.Parse(BrowserJson.Serialize(unsupported));
        Expect(unsupportedJson.RootElement.GetProperty("screen").GetProperty("kind").GetString() == "unsupported", "unsupported screens are classified");
        Expect(unsupportedJson.RootElement.GetProperty("screen").GetProperty("title").GetString() == "Main Menu", "unsupported screen title is exposed");
        Expect(unsupportedJson.RootElement.GetProperty("assignmentNotices")[0].GetProperty("code").GetString() == "unsupported-screen", "unsupported screen notice is structured");
        Expect(!unsupportedJson.RootElement.TryGetProperty("renderSnapshot", out _), "unsupported screens do not expose render controls");

        // A singleplayer-netGameType run is now browser-controllable too (the local bridge drives the
        // local player), so BrowserAssignmentState.Classify treats it as a normal, joinable "run" — it is
        // no longer a distinct "singleplayerUnsupported" screen. (See BrowserAssignmentState.Classify.)
        runtime.Mode = RuntimeStateMode.SingleplayerAmbiguous;
        var singleplayer = factory.CreateSessionEnvelope("Alice", "session", null).GetAwaiter().GetResult();
        using var singleplayerJson = JsonDocument.Parse(BrowserJson.Serialize(singleplayer));
        Expect(singleplayerJson.RootElement.GetProperty("screen").GetProperty("kind").GetString() == "run", "singleplayer runs are browser-controllable and classified as run");
        Expect(singleplayerJson.RootElement.GetProperty("session").GetProperty("joined").GetBoolean(), "singleplayer run can be assigned to the browser");
        Expect(!singleplayerJson.RootElement.TryGetProperty("renderSnapshot", out _), "run sessions do not expose render controls");

        runtime.Mode = RuntimeStateMode.Lobby;
        var lobby = factory.CreateSessionEnvelope("", "session", null).GetAwaiter().GetResult();
        using var lobbyJson = JsonDocument.Parse(BrowserJson.Serialize(lobby));
        Expect(lobbyJson.RootElement.GetProperty("screen").GetProperty("kind").GetString() == "lobby", "lobby screens are classified");
        Expect(lobbyJson.RootElement.GetProperty("players").GetArrayLength() >= 2, "lobby session exposes shared lobby players");
        Expect(!lobbyJson.RootElement.TryGetProperty("lobbyState", out _), "session message omits the redundant lobbyState re-encoding");

        runtime.Mode = RuntimeStateMode.SingleplayerSafe;
        var safeSingleplayer = factory.CreateSessionEnvelope("Alice", "session", null).GetAwaiter().GetResult();
        using var safeJson = JsonDocument.Parse(BrowserJson.Serialize(safeSingleplayer));
        Expect(safeJson.RootElement.GetProperty("screen").GetProperty("kind").GetString() == "run", "safe singleplayer is classified as run");
        Expect(safeJson.RootElement.GetProperty("session").GetProperty("joined").GetBoolean(), "safe singleplayer can be assigned");
    }

    // A server-side fault inside the join handler is converted into `joinRejection: "join-failed"` + the exception
    // text, because the `action-result` the receive loop would otherwise answer with is a message type the mirror
    // client ignores — which is how a shipped KeyNotFoundException reached a viewer as a "Joining…" spinner that
    // never ended. This asserts the ENVELOPE half of that contract (the throw→rejection conversion itself lives
    // inside ReceiveLoopAsync and is covered by the live check, not by a socket harness).
    private static void AssertJoinRejectionDetailPlumbing()
    {
        var factory = new RecordingSpirectlRuntime().NewEnvelopeFactory();

        var failed = factory
            .CreateSessionEnvelope("Alice", "session", null, null, null, "join-failed", "boom: the host threw")
            .GetAwaiter().GetResult();
        using var failedJson = JsonDocument.Parse(BrowserJson.Serialize(failed));
        Expect(failedJson.RootElement.GetProperty("joinRejection").GetString() == "join-failed", "join-failed rides the rejection channel");
        Expect(failedJson.RootElement.GetProperty("joinRejectionDetail").GetString() == "boom: the host threw", "the host's fault text reaches the viewer");
        // The existing refusal guard must cover the new code too, or the client's terminal handling is skipped.
        Expect(!failedJson.RootElement.GetProperty("session").GetProperty("joined").GetBoolean(), "a failed join never also reports itself joined");

        // A rejection with no detail (every self-describing code) omits the field entirely — no wire change for
        // any path that worked before this existed.
        var plain = factory
            .CreateSessionEnvelope("Alice", "session", null, null, null, "no-free-instance")
            .GetAwaiter().GetResult();
        using var plainJson = JsonDocument.Parse(BrowserJson.Serialize(plain));
        Expect(!plainJson.RootElement.TryGetProperty("joinRejectionDetail", out _), "a detail-free rejection sends no detail field");

        // And a detail with no rejection to explain is dropped rather than emitted on its own.
        var orphan = factory
            .CreateSessionEnvelope("Alice", "session", null, null, null, null, "orphaned detail")
            .GetAwaiter().GetResult();
        using var orphanJson = JsonDocument.Parse(BrowserJson.Serialize(orphan));
        Expect(!orphanJson.RootElement.TryGetProperty("joinRejectionDetail", out _), "detail without a rejection is dropped");
    }

    // THE LIVE SHAPE OF THE DEFECT, driven through the real receive loop over a real socket. The envelope test
    // above proves the wire fields; this proves the CONVERSION — that a throw from inside the join decision comes
    // back to the browser as a rejection it can act on, instead of the `action-result` the mirror client ignores.
    //
    // The fault is injected exactly where the shipped one lived: HeadlessClientManager's launcher, which is what
    // once threw KeyNotFoundException (an unguarded `psi.EnvironmentVariables[key]` read). Nothing here
    // is contrived — the launcher delegate is the manager's only seam and a launch really can fail.
    private static async Task AssertJoinFaultReachesTheViewerAsync(string staticRoot)
    {
        const string faultText = "The given key 'MALLOC_ARENA_MAX' was not present in the dictionary.";
        // A HOSTING lobby: the one state in which the join handler really reaches the spawn path, which is what
        // makes the injected launcher fault reproduce the shipped defect instead of a rejection taken earlier.
        var runtime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.Lobby, LobbyNetGameType = "host" };
        using var gameFacts = runtime.InstallGameFacts();
        var envelopeFactory = runtime.NewEnvelopeFactory();
        using var manager = new HeadlessClientManager(launcher: _ => throw new KeyNotFoundException(faultText), registerProcessExit: false);
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(staticRoot),
            new CapturingAssetAdapter(),
            envelopeFactory,
            headlessManager: manager,
            isHeadlessClient: false, hostBrowserAccess: new TestHostBrowserAccess());
        var baseUri = await server.StartAsync();

        using var mirror = new ClientWebSocket();
        await mirror.ConnectAsync(
            new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=1&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri,
            CancellationToken.None);
        _ = await ReadWsMessageAsync(mirror); // the anonymous connect session

        var reply = await SendJoinAsync(mirror, "browser:req:join-boom", "Zed");
        Expect(reply.GetProperty("type").GetString() == "session", "a faulted join still answers on the session channel");
        Expect(reply.GetProperty("joinRejection").GetString() == "join-failed", "the throw is converted into a rejection the client handles terminally");
        Expect(reply.GetProperty("joinRejectionDetail").GetString() == "The game could not complete the join. Try again.",
            "the viewer receives a retryable explanation without internal exception details");
        Expect(!reply.GetRawText().Contains(faultText, StringComparison.Ordinal), "join exception details stay in local logs");
        Expect(!reply.TryGetProperty("headlessMirrorPort", out _), "a faulted join hands out no port");
        Expect(!reply.TryGetProperty("directView", out _), "…and does not silently downgrade to watching the host");
        Expect(!reply.GetProperty("session").GetProperty("joined").GetBoolean(), "…and never reports itself joined");

        // The socket SURVIVES, and the RETRY fails the same way. Both halves matter:
        //   * the connection must outlive the fault — the viewer is sent back to a picker rendered from this very
        //     session stream, and is about to tap again;
        //   * the retry must not be handed a port. A faulted launch used to leave the session BOUND to the slot it
        //     had just failed to start (the binding is made before the launch, and only the null-return path undid
        //     it), so the second attempt short-circuited to "you are already on port N" — a port with nothing
        //     listening, i.e. a dead redirect that is strictly worse than the honest failure it retried.
        var retry = await SendJoinAsync(mirror, "browser:req:join-boom-2", "Zed");
        Expect(retry.GetProperty("joinRejection").GetString() == "join-failed", "a retry after a fault fails again, honestly");
        Expect(!retry.TryGetProperty("headlessMirrorPort", out _), "…and is never redirected to the slot the failed launch had bound");

        await CloseWebSocketSilentlyAsync(mirror);
    }

    private static async Task AssertJoinDoesNotWaitForDeviceLabelAsync(string staticRoot)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parses = 0;
        var labels = new ConnectionDeviceLabelLookup(parse: _ =>
        {
            Interlocked.Increment(ref parses);
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return "Held phone";
        });
        var arrivals = new ConnectionArrivalLog(null, _ => { }, null, labels);
        var runtime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.Lobby, LobbyNetGameType = "host", LobbyCap = 4 };
        using var facts = runtime.InstallGameFacts();
        using var manager = new HeadlessClientManager(launcher: _ => new SeatProcessStub(),
            readinessProbe: (_, _) => Task.FromResult(true), maxSeatsProbe: () => 3,
            runInProgressProbe: () => false, registerProcessExit: false);
        var rosterFeed = new CouchCoopRosterObserverTests.FakeRosterFeed();
        await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(staticRoot),
            new CapturingAssetAdapter(), runtime.NewEnvelopeFactory(), headlessManager: manager,
            preferredPort: TestPorts.ReserveEphemeralPort(), isHeadlessClient: false,
            hostBrowserAccess: new TestHostBrowserAccess(), arrivals: arrivals, subscribeRoster: rosterFeed.Subscribe);
        var baseUri = await server.StartAsync();
        var registry = ConnectionRegistry.Shared;
        var beforeIds = registry.Snapshot().Rows.Select(row => row.Id).ToHashSet();
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("User-Agent", "held-agent");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await socket.ConnectAsync(new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws",
                Query = "watch=1&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri, timeout.Token);
            await entered.Task.WaitAsync(timeout.Token);
            _ = await ReadWsMessageAsync(socket, timeout.Token);
            var row = registry.Snapshot().Rows.Single(row => row.IsLive && !beforeIds.Contains(row.Id));
            Expect(row.DeviceLabel is null, "the real WebSocket opens with no device label while parsing is held");
            var joined = await SendJoinAsync(socket, "browser:req:join-held-label", "Zed").WaitAsync(timeout.Token);
            Expect(joined.TryGetProperty("headlessMirrorPort", out _), "the join reaches the seat while parsing is held");
            var revision = registry.Snapshot().Revision;
            release.TrySetResult();
            await labels.WhenIdle().WaitAsync(timeout.Token);
            var after = registry.Snapshot();
            Expect(after.Revision > revision && after.Rows.Single(current => current.Id == row.Id).DeviceLabel == "Held phone",
                "the real socket row receives the late label and a new revision");
            Expect(parses == 1 && arrivals.Snapshot().Single(entry => entry.Outcome == ConnectionArrivalOutcome.WebSocket).DeviceLabel == "Held phone",
                "arrival and WebSocket row share one parse");
            await CloseWebSocketSilentlyAsync(socket);
        }
        finally { release.TrySetResult(); }
    }

    /// <summary>
    /// The join's route half, on a server of its own (the `seats` verb): what a browser join asks of the game.
    /// </summary>
    internal static async Task RunJoinRoutesAsync()
    {
        using var root = new TempStaticRoot();
        await AssertJoinDoesNotWaitForDeviceLabelAsync(root.Path);
        await AssertJoinReadsTheGameOnceAndBuildsNoStateSnapshotAsync(root.Path);
        Console.WriteLine("join routes: ok");
    }

    // A browser join reads the roster and lobby cap in one hop, with run presence beside them, and hands those facts
    // to the seat manager. The reply envelope reads separately. This route checks the resulting read counts and
    // confirms the seat manager adds no cap or run probe of its own.
    private static async Task AssertJoinReadsTheGameOnceAndBuildsNoStateSnapshotAsync(string rootPath)
    {
        var runtime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.Lobby, LobbyNetGameType = "host", LobbyCap = 4 };
        var facts = runtime.GameFacts();
        using var installed = runtime.InstallGameFacts(facts);
        var seat = new SeatProcessStub();
        var capProbes = 0;
        var runProbes = 0;
        using var manager = new HeadlessClientManager(
            launcher: _ => seat,
            readinessProbe: (_, _) => Task.FromResult(true),
            maxSeatsProbe: () => { Interlocked.Increment(ref capProbes); return 3; },
            runInProgressProbe: () => { Interlocked.Increment(ref runProbes); return false; }, registerProcessExit: false);
        var envelopeFactory = new BrowserStateEnvelopeFactory(new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime)));
        // The roster observer is a reader of the same roster (it reads on signals, and the join's own name change is one):
        // a feed of our own keeps it out of the join's count, which is what is being measured here.
        var rosterFeed = new CouchCoopRosterObserverTests.FakeRosterFeed();
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(rootPath),
            new CapturingAssetAdapter(),
            envelopeFactory,
            headlessManager: manager,
            isHeadlessClient: false,
            preferredPort: TestPorts.ReserveEphemeralPort(),
            subscribeRoster: rosterFeed.Subscribe, hostBrowserAccess: new TestHostBrowserAccess());
        var baseUri = await server.StartAsync();

        // Measure the reply envelope with the same seat directory so the manager's own probes can be attributed
        // separately from the join decision.
        var controlFactory = new BrowserStateEnvelopeFactory(envelopeFactory.RuntimeHost, mirrorSeats: server.MirrorSeats());
        async Task<(int CapProbes, int RunProbes)> EnvelopeCostAsync(string name, int? port, string? rejection)
        {
            var cap = Volatile.Read(ref capProbes);
            var run = Volatile.Read(ref runProbes);
            _ = await controlFactory.CreateSessionEnvelope(name, "control", null, port, null, rejection);
            return (Volatile.Read(ref capProbes) - cap, Volatile.Read(ref runProbes) - run);
        }

        // One socket per join: a session already bound to a seat is answered with that seat's port, not judged again.
        async Task<ClientWebSocket> ConnectMirrorAsync()
        {
            var socket = new ClientWebSocket();
            await socket.ConnectAsync(
                new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=1&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri,
                CancellationToken.None);
            _ = await ReadWsMessageAsync(socket); // the anonymous connect session
            return socket;
        }

        using var mirror = await ConnectMirrorAsync();

        // A join that LAUNCHES a seat.
        var rosterBefore = facts.RosterReads;
        var capBefore = facts.CapReads;
        var runBefore = facts.RunReads;
        var capProbesBefore = Volatile.Read(ref capProbes);
        var runProbesBefore = Volatile.Read(ref runProbes);
        var spawned = await SendJoinAsync(mirror, "browser:req:join-zed", "Zed");
        var joinCapProbes = Volatile.Read(ref capProbes) - capProbesBefore;
        var joinRunProbes = Volatile.Read(ref runProbes) - runProbesBefore;
        var joinRoster = facts.RosterReads - rosterBefore;
        var joinCap = facts.CapReads - capBefore;
        var joinRun = facts.RunReads - runBefore;
        Expect(spawned.TryGetProperty("headlessMirrorPort", out var port) && port.GetInt32() == HeadlessClientManager.SlotToPort(2),
            "a join in a hosting lobby launches a seat and hands back its port");
        var envelope = await EnvelopeCostAsync("Zed", port.GetInt32(), null);
        Expect(joinRoster == 2, $"join and reply each read the roster once (got {joinRoster})");
        Expect(joinCap == 2, $"…and each read the lobby cap once (got {joinCap})");
        Expect(joinRun == 1, $"…and run presence once (got {joinRun})");
        Expect(joinCapProbes == envelope.CapProbes && joinRunProbes == envelope.RunProbes,
            "the seat manager asked its own probes nothing for the launch: the join handed it what it had read "
            + $"(cap probes {joinCapProbes}, run probes {joinRunProbes}; the envelope alone asks {envelope.CapProbes}/{envelope.RunProbes})");

        // A lobby this host does not own refuses a new seat; the join and reply still read typed facts.
        runtime.LobbyNetGameType = "client";
        using var refusedSocket = await ConnectMirrorAsync();
        rosterBefore = facts.RosterReads;
        capBefore = facts.CapReads;
        capProbesBefore = Volatile.Read(ref capProbes);
        runProbesBefore = Volatile.Read(ref runProbes);
        var refused = await SendJoinAsync(refusedSocket, "browser:req:join-yan", "Yan");
        joinCapProbes = Volatile.Read(ref capProbes) - capProbesBefore;
        joinRunProbes = Volatile.Read(ref runProbes) - runProbesBefore;
        Expect(refused.TryGetProperty("joinRejection", out var refusal) && refusal.GetString() == "not-a-session-player",
            "a lobby the host does not run refuses the newcomer: "
            + string.Join(",", refused.EnumerateObject().Where(p => p.Name is not ("capabilities" or "notices" or "players")).Select(p => p.Name + "=" + p.Value.GetRawText()[..Math.Min(80, p.Value.GetRawText().Length)])));
        var refusedEnvelope = await EnvelopeCostAsync("Yan", null, "not-a-session-player");
        Expect(facts.RosterReads - rosterBefore is >= 2 and <= 3 && facts.CapReads - capBefore == facts.RosterReads - rosterBefore,
            $"…and read once for join, once for reply, plus at most one overlapping resend (roster {facts.RosterReads - rosterBefore}, cap {facts.CapReads - capBefore})");
        Expect(joinCapProbes == refusedEnvelope.CapProbes && joinRunProbes == refusedEnvelope.RunProbes,
            "…and asked the manager's probes nothing beyond the envelope's own");

        // An unreadable game gives an empty context and refuses a stranger while keeping the socket alive.
        facts.RosterRead = () => null;
        facts.CapRead = () => null;
        using var unreadableSocket = await ConnectMirrorAsync();
        var unreadable = await SendJoinAsync(unreadableSocket, "browser:req:join-xan", "Xan");
        Expect(unreadable.GetProperty("joinRejection").GetString() == "not-a-session-player",
            "an unreadable game refuses a stranger like a failed snapshot did (no spawn window, no host name)");

        await CloseWebSocketSilentlyAsync(mirror);
        await CloseWebSocketSilentlyAsync(refusedSocket);
        await CloseWebSocketSilentlyAsync(unreadableSocket);
    }
}
