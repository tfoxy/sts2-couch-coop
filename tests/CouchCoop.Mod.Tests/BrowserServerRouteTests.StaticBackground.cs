using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    // Static background route /bg/<id>?layers=<digest>&v=2 — 200 + image/jpeg + immutable + X-Cache
    // (miss → memory → disk hit), 400 on malformed paths/digests, 404 on unknown ids / stale digests / valve-off,
    // and the current-digest render carrying the tracker's published layer set as the CompositionSelector.
    /// <summary>
    /// The <c>-- static-bg</c> verb's entry into the /bg/ route assertions, over a throwaway SPA root. Exists so
    /// the route half is cheap to run: its only other caller is the big RunAsync sequence, which the Exe could
    /// not get to at all for six days (see the note above HeadlessAudioMuteTargetsTests in Program.cs).
    /// </summary>
    internal static async Task RunStaticBackgroundRoutesAsync()
    {
        using var root = new TempStaticRoot();
        await AssertStaticBackgroundRoutesAsync(root.Path);
        await AssertGatedStaticBgViewerKeepsHostPublishLiveAsync(root.Path);
        AssertStreamBackgroundTruthTable();
        AssertCharacterSelectBackgroundHide();
        await AssertStaticBackgroundEnvelopeAsync();
        await AssertStreamBackgroundDemandAsync(root.Path);
        Console.WriteLine("static background routes: ok");
    }

    private static void AssertCharacterSelectBackgroundHide()
    {
        static CouchCoopStaticBackgroundState State(string id, string root = "42")
        {
            var url = CouchCoopStaticBackgroundProvider.BuildImageUrl(StaticBackgroundFamily.CharacterSelect, id, null);
            return new(CouchCoop.MirrorProtocol.SceneModel.BackgroundSceneFamilies.BuildCharacterSelectBackgroundScenePath(id),
                [], null, url, Id: "generation:" + root + ":" + url);
        }
        var first = State("ironclad");
        var pick = State("silent");
        var previous = CouchCoopStaticBackgroundTracker.StreamHideIdentity(first);
        Expect(first.Id != pick.Id, "a character pick changes the descriptor identity");
        Expect(CouchCoopStaticBackgroundTracker.MatchesStreamBackground(previous,
            CouchCoopStaticBackgroundTracker.StreamHideIdentity(pick)), "a same-root pick stays hidden");
        Expect(!CouchCoopStaticBackgroundTracker.MatchesStreamBackground(previous,
            CouchCoopStaticBackgroundTracker.StreamHideIdentity(State("silent", "43"))), "a different root restores the old hide");
        Expect(!CouchCoopStaticBackgroundTracker.MatchesStreamBackground(null,
            CouchCoopStaticBackgroundTracker.StreamHideIdentity(pick)), "demand loss restores the root");
        Expect(CouchCoopStaticBackgroundTracker.StreamHideIdentity(null) is null, "no descriptor keeps the live background");
        (bool WantsStaticBg, string? Ready)[] pages = [(true, null)];
        Expect(!CouchCoopBrowserServer.ComputeStreamBgHideDesired(true, previous, 1, pages), "a mirror viewer restores char-select");
        Expect(!CouchCoopBrowserServer.ComputeStreamBgHideDesired(false, previous, 0, pages), "disarming restores char-select");
        Expect(!CouchCoopBrowserServer.ComputeStreamBgHideDesired(true, previous, 0, []), "last stream page leaving restores char-select");
        Expect(!CouchCoopBrowserServer.ComputeStreamBgHideDesired(true, previous, 0, [(false, null)]), "option off restores char-select");
        Expect(CouchCoopStaticBackgroundTracker.StreamHideIdentity(first with
            { ScenePath = "res://scenes/events/background_scenes/neow.tscn" }) == first.Id, "other families retain the full identity");
        Console.WriteLine("character-select background hide: ok (10 checks)");
    }

    private static void AssertStreamBackgroundTruthTable()
    {
        (bool Armed, string? Current, (bool WantsStaticBg, string? Ready)[] Pages, bool Hide)[] cases =
        [
            (true, "room-1", [(true, "room-1"), (true, "room-1")], true),
            (true, "room-1", [(true, "room-1"), (true, "")], true),
            (true, "room-1", [(true, "room-1"), (false, "room-1")], false),
            (true, "room-2", [(true, "room-1"), (true, "room-1")], true),
            (true, "room-2", [(true, "room-2"), (true, "room-1")], true),
            (true, "room-2", [(true, "room-2"), (true, "room-2")], true),
            (true, "room-1", [], false),
            (true, null, [(true, "room-1")], false),
            (true, "", [(true, "")], false),
            (true, "room-1", [(true, null)], true),
            (false, "room-1", [(true, "room-1")], false),
            (true, "room-1", [(true, "room-1")], true),
        ];
        foreach (var (armed, current, pages, hide) in cases)
        {
            Expect(CouchCoopBrowserServer.ComputeStreamBgHideDesired(armed, current, 0, pages) == hide,
                $"stream background unanimity: armed={armed}, current={current}, pages={pages.Length}, hide={hide}");
        }
        (bool WantsStaticBg, string? Ready)[] demandingPages = [(true, null), (true, null)];
        Expect(!CouchCoopBrowserServer.ComputeStreamBgHideDesired(true, "room-1", 1, demandingPages),
            "unanimous stream demand cannot hide the background a live mirror viewer needs");
        Expect(CouchCoopBrowserServer.ComputeStreamBgHideDesired(true, "room-1", 0, demandingPages),
            "unanimous stream demand can hide when no mirror viewer needs the live background");
        Expect(!CouchCoopStaticBackgroundTracker.MatchesStreamBackground("room-1", "room-2"),
            "a queued hide for the previous mounted room cannot hide the new root");
        Expect(CouchCoopStaticBackgroundTracker.MatchesStreamBackground("room-2", "room-2"),
            "the probe admits only its current mounted descriptor");
        var tracker = new CouchCoopStaticBackgroundTracker();
        tracker.SetDesiredStreamHide("room-1");
        Expect(tracker.DesiredStreamHideForTest == "room-1", "stream hide latches without engine calls");
        tracker.SetDesiredStreamHide(null);
        Expect(tracker.DesiredStreamHideForTest is null, "stream restore latches without engine calls");
        Console.WriteLine("stream background truth table: ok (14 scenarios, 4 tracker checks)");
    }

    private sealed class StaticBackgroundRendererHost : IHotRendererSwapHost, IHotSelfRenderStreamHost
    {
        private readonly HashSet<string> _pages = [];
        private event Action? Changed;
        private string _state = "armed";
        public bool SupportsSelfRenderStream => true;
        public (string State, string? Reason, (string Listen, string Token, string CertificateHash, string RootSize, int StreamVersion)? Snapshot) RendererStatus
            => (_state, null, ("127.0.0.1:1", "test", "", "1920x1080", StreamingSeatLaunch.StreamVersion));
        public bool WantsRenderStream(string pageId) { lock (_pages) return _pages.Contains(pageId); }
        public void RequestRenderer(string pageId, bool wantsStream, double? aspect)
        {
            lock (_pages) { if (wantsStream) _pages.Add(pageId); else _pages.Remove(pageId); }
            Changed?.Invoke();
        }
        public void ReleaseRenderer(string pageId) { lock (_pages) _pages.Remove(pageId); Changed?.Invoke(); }
        public IDisposable SubscribeRendererChanged(Action handler)
        {
            Changed += handler;
            return new CallbackDisposable(() => Changed -= handler);
        }
        public void SetArmed(bool armed) { _state = armed ? "armed" : "mirror"; Changed?.Invoke(); }
    }

    private static async Task AssertStreamBackgroundDemandAsync(string staticRoot)
    {
        CouchCoopStaticBackgroundTracker.ResetForTest();
        try
        {
            var hostRuntime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.MultiplayerRun };
            await using (var host = new CouchCoopBrowserServer(new StaticSpaFileProvider(staticRoot),
                new CapturingAssetAdapter(), hostRuntime.NewEnvelopeFactory(),
                isHeadlessClient: false, rendererSwapHost: new StaticBackgroundRendererHost(),
                hostBrowserAccess: new TestHostBrowserAccess(), subscribeScreenUpdated: _ => new CallbackDisposable(() => { }), log: _ => { }))
            {
                var hostUri = await host.StartAsync();
                using var coordination = new ClientWebSocket();
                await coordination.ConnectAsync(new UriBuilder(hostUri) { Scheme = "ws", Path = "/ws",
                    Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri, CancellationToken.None);
                _ = await ReadWsMessageAsync(coordination);
                await coordination.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "settings", streamStaticBg = true }),
                    WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
                Expect(await WaitForAsync(() => host.StaticBgViewerStateForTest().ScreenProbeArmed),
                    "gated stream preference starts the host probe before image readiness");
                Expect(host.StaticBgViewerStateForTest() is { GatedStaticBgViewers: 0, HasStaticBgViewer: true },
                    "stream demand opens the warm gate without entering the old static-bg population");
                Expect(!host.BgSkipStateForTest().BgSkipDesired, "gated stream demand has no old walk vote");
                await coordination.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "renderer", renderer = "mirror", rendererProtocol = 2 }),
                    WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
                await coordination.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "ping" }),
                    WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
                _ = await ReadNextWsMessageOfTypeAsync(coordination, "pong");
                Expect(host.StaticBgViewerStateForTest().ScreenProbeArmed,
                    "a gated coordination socket ignores renderer requests and keeps its stream demand");
                await coordination.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "settings", streamStaticBg = false }),
                    WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
                Expect(await WaitForAsync(() => !host.StaticBgViewerStateForTest().ScreenProbeArmed),
                    "the host releases its probe when stream demand turns off");
                Expect(!host.StaticBgViewerStateForTest().HasStaticBgViewer, "turning off demand closes the warm gate");
                await CloseWebSocketSilentlyAsync(coordination);
                using var direct = new ClientWebSocket();
                await direct.ConnectAsync(new UriBuilder(hostUri) { Scheme = "ws", Path = "/ws",
                    Query = "watch=1&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri, CancellationToken.None);
                _ = await ReadWsMessageAsync(direct);
                foreach (var mode in new[] { "stream", "mirror", "stream" })
                {
                    if (mode == "stream")
                        await direct.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "settings", streamStaticBg = true }),
                            WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
                    await direct.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "renderer", renderer = mode, rendererProtocol = 2 }),
                        WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
                    await direct.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "ping" }),
                        WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
                    _ = await ReadNextWsMessageOfTypeAsync(direct, "pong");
                    var wantsStill = mode == "stream";
                    Expect(host.StaticBgViewerStateForTest().HasStaticBgViewer == wantsStill,
                        $"direct host page {mode} updates still demand without an old-renderer static background");
                    Expect(host.StaticBgViewerStateForTest().ScreenProbeArmed == wantsStill,
                        $"direct host page {mode} updates the screen probe subscription");
                }
                await CloseWebSocketSilentlyAsync(direct);
            }
            Console.WriteLine("stream background host demand: ok (12 checks)");
            var renderer = new StaticBackgroundRendererHost();
            var runtime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.MultiplayerRun };
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(staticRoot),
                new CapturingAssetAdapter(), runtime.NewEnvelopeFactory(), isHeadlessClient: true,
                rendererSwapHost: renderer, subscribeScreenUpdated: _ => new CallbackDisposable(() => { }), log: _ => { });
            var baseUri = await server.StartAsync();
            async Task Send(ClientWebSocket socket, object message)
                => await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text,
                    WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
            async Task Connect(ClientWebSocket socket)
            {
                await socket.ConnectAsync(new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws",
                    Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri, CancellationToken.None);
                _ = await ReadWsMessageAsync(socket);
                await Send(socket, new { type = "renderer", renderer = "stream", rendererProtocol = 2 });
                await Send(socket, new { type = "ping" });
                _ = await ReadNextWsMessageOfTypeAsync(socket, "pong");
            }
            bool Hidden(string? id) => server.StaticBgTrackerForTest?.DesiredStreamHideForTest == id;
            using var first = new ClientWebSocket();
            await Connect(first);
            Expect(!server.StaticBgViewerStateForTest().ScreenProbeArmed,
                "a stream page with the static background off leaves the seat probe dormant");
            await Send(first, new { type = "settings", streamStaticBg = true });
            Expect(await WaitForAsync(() => server.StaticBgViewerStateForTest().HasStaticBgViewer),
                "stream preference starts host still demand before an image is ready");
            Expect(server.StaticBgViewerStateForTest().ScreenProbeArmed,
                "enabling the stream static background arms the seat probe");
            var tracker = server.StaticBgTrackerForTest!;
            Expect(Hidden(null), "stream demand keeps the live background when no root is known");
            var state = new CouchCoopStaticBackgroundState("res://scenes/backgrounds/underdocks/underdocks_background.tscn",
                [], null, "/bg/underdocks?v=2", Id: "room-1");
            tracker.PublishForTest(state);
            Expect(await WaitForAsync(() => Hidden("room-1")), "stream demand hides without any ready vote");
            Expect(!server.BgSkipStateForTest().BgSkipDesired, "stream demand never engages the old walk skip");
            var sourceChecks = 0;
            async Task Source(object message, string? expected, string reason, string? expectedFor = "room-1")
            {
                await Send(first, message);
                await Send(first, new { type = "ping" });
                _ = await ReadNextWsMessageOfTypeAsync(first, "pong");
                Expect(tracker.StreamStillSourceForTest == expected, reason);
                Expect(tracker.StreamStillSourceIdentityForTest == (expected is null ? null : expectedFor),
                    reason + " (descriptor identity)");
                sourceChecks += 2;
            }
            await Source(new { type = "settings", streamStaticBgSource = "/bg/host?frame=host&v=1", streamStaticBgSourceFor = "room-1" },
                "/bg/host?frame=host&v=1", "the admitted host source reaches the tracker without a ready field");
            await Source(new { type = "settings", streamStaticBgSource = "/bg/host?frame=new&v=2" },
                "/bg/host?frame=new&v=2", "source changes recompute even while demand stays on");
            await Source(new { type = "settings", tweenReplay = false },
                "/bg/host?frame=new&v=2", "absent source preserves the connection value");
            foreach (var invalid in new[] { "https://other/bg/a", "/other/a", "/bg/a\\b", "/bg/a#fragment", "/bg/" + new string('x', 1021) })
            {
                await Source(new { type = "settings", streamStaticBgSource = invalid }, null, "invalid sources fail closed");
                await Source(new { type = "settings", streamStaticBgSource = "/bg/valid" }, "/bg/valid", "a new source replaces an invalid one");
            }
            await Source(new { type = "settings", streamStaticBgSource = "" }, null, "empty retracts the source");
            await Source(new { type = "settings", streamStaticBgSource = "/bg/valid" }, "/bg/valid", "the source returns");
            await Source(new { type = "settings", streamStaticBg = false }, null, "turning demand off clears the source");
            await Source(new { type = "settings", streamStaticBg = true }, null, "turning demand back on cannot reuse a cleared source");
            await Source(new { type = "settings", streamStaticBgSource = "/bg/host?frame=host&v=1", streamStaticBgSourceFor = "room-1" },
                "/bg/host?frame=host&v=1", "an admitted source returns on existing demand");
            await Source(new { type = "settings", streamStaticBgSourceFor = "room-2" },
                "/bg/host?frame=host&v=1", "identity-only changes propagate atomically with the stored source", "room-2");
            await Source(new { type = "settings", tweenReplay = false },
                "/bg/host?frame=host&v=1", "absent identity preserves the pair", "room-2");
            foreach (var invalid in new[] { "", new string('x', 1025) })
            {
                await Source(new { type = "settings", streamStaticBgSourceFor = invalid },
                    "/bg/host?frame=host&v=1", "invalid identity fails closed", null);
            }
            await Source(new { type = "settings", streamStaticBgSourceFor = "room-1" },
                "/bg/host?frame=host&v=1", "matching identity returns without changing demand");
            await Source(new { type = "settings", streamStaticBg = false }, null,
                "demand loss forgets both fields");
            await Source(new { type = "settings", streamStaticBg = true, streamStaticBgSource = "/bg/host" },
                "/bg/host", "fresh demand cannot reuse an old descriptor identity", null);
            Expect(Hidden("room-1"), "source changes keep the same hide identity");
            sourceChecks++;
            Console.WriteLine($"stream still source socket updates: ok ({sourceChecks} checks)");
            using (var liveMirror = new ClientWebSocket())
            {
                await liveMirror.ConnectAsync(new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws",
                    Query = "watch=1&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri, CancellationToken.None);
                _ = await ReadWsMessageAsync(liveMirror);
                Expect(await WaitForAsync(() => Hidden(null)), "a live mirror viewer connecting restores the background");
                await Send(liveMirror, new { type = "settings", staticBg = true });
                Expect(await WaitForAsync(() => Hidden("room-1")), "the mirror viewer choosing its still permits hiding again");
                await Send(liveMirror, new { type = "settings", staticBg = false });
                Expect(await WaitForAsync(() => Hidden(null)), "the mirror viewer choosing live scenery restores again");
                await CloseWebSocketSilentlyAsync(liveMirror);
                Expect(await WaitForAsync(() => Hidden("room-1")), "the live mirror viewer disconnecting permits hiding again");
            }
            var characterUrl = CouchCoopStaticBackgroundProvider.BuildImageUrl(StaticBackgroundFamily.CharacterSelect, "silent", null);
            var characterState = new CouchCoopStaticBackgroundState(
                "res://scenes/screens/char_select/char_select_bg_silent.tscn", [], null, characterUrl,
                Id: "character:42:" + characterUrl);
            var characterIdentity = CouchCoopStaticBackgroundTracker.StreamHideIdentity(characterState);
            foreach (var connectAfterHide in new[] { false, true })
            {
                if (connectAfterHide)
                {
                    tracker.PublishForTest(characterState);
                    Expect(await WaitForAsync(() => Hidden(characterIdentity)), "char-select hides before a mirror viewer connects");
                }
                using var oldMirror = new ClientWebSocket();
                await oldMirror.ConnectAsync(new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws",
                    Query = "watch=1&staticBg=1&cardFlight=1&handTween=1&trailDrive=0" }.Uri, CancellationToken.None);
                _ = await ReadWsMessageAsync(oldMirror);
                await Send(oldMirror, new { type = "ping" });
                _ = await ReadNextWsMessageOfTypeAsync(oldMirror, "pong");
                if (!connectAfterHide)
                {
                    Expect(Hidden("room-1"), "a static mirror viewer still permits combat hiding");
                    tracker.PublishForTest(characterState);
                }
                Expect(await WaitForAsync(() => Hidden(null)),
                    "an old-renderer viewer needs live char-select scenery even with static backgrounds enabled");
                await Send(oldMirror, new { type = "settings", staticBg = true });
                await Send(oldMirror, new { type = "ping" });
                _ = await ReadNextWsMessageOfTypeAsync(oldMirror, "pong");
                Expect(Hidden(null), "reasserting old-renderer static backgrounds cannot hide char-select");
                await CloseWebSocketSilentlyAsync(oldMirror);
                Expect(await WaitForAsync(() => Hidden(characterIdentity)), "the last old-renderer viewer leaving permits char-select hiding");
            }
            tracker.PublishForTest(state);
            Expect(await WaitForAsync(() => Hidden("room-1")), "combat hiding resumes after char-select");
            Console.WriteLine("character-select mixed viewers: ok (9 checks)");
            using var second = new ClientWebSocket();
            await Connect(second);
            Expect(await WaitForAsync(() => Hidden(null)), "a newly connected non-demanding stream page restores");
            await Send(second, new { type = "settings", streamStaticBg = true });
            Expect(await WaitForAsync(() => Hidden("room-1")), "both pages demanding hides without readiness");
            tracker.PublishForTest(state with { Id = "room-2" });
            Expect(await WaitForAsync(() => Hidden("room-2")), "a new mounted room hides on existing demand");
            await Send(first, new { type = "settings", streamStaticBgReady = "room-1" });
            await Send(second, new { type = "settings", streamStaticBgReady = "" });
            await Send(second, new { type = "ping" });
            _ = await ReadNextWsMessageOfTypeAsync(second, "pong");
            Expect(Hidden("room-2"), "stale or failed image readiness cannot restore the live background");
            tracker.PublishForTest(null);
            Expect(await WaitForAsync(() => Hidden(null)), "a room without a still family keeps the live background");
            tracker.PublishForTest(state with { Id = "room-2" });
            Expect(await WaitForAsync(() => Hidden("room-2")), "a background root returning hides on demand");
            await Send(second, new { type = "settings", streamStaticBg = false });
            Expect(await WaitForAsync(() => Hidden(null)), "a page dropping demand restores");
            await CloseWebSocketSilentlyAsync(second);
            Expect(await WaitForAsync(() => Hidden("room-2")), "disconnect removes the non-demanding page");
            renderer.SetArmed(false);
            Expect(await WaitForAsync(() => Hidden(null)), "disarming restores while page demand remains");
            renderer.SetArmed(true);
            Expect(await WaitForAsync(() => Hidden("room-2")), "arming recomputes the live page demand");
            await Send(first, new { type = "settings", streamStaticBg = false });
            Expect(await WaitForAsync(() => Hidden(null)), "toggle-off restores");
            Expect(!server.StaticBgViewerStateForTest().ScreenProbeArmed,
                "disabling the last stream static background releases the seat probe");
            await Send(first, new { type = "settings", streamStaticBg = true });
            Expect(await WaitForAsync(() => server.StaticBgViewerStateForTest().HasStaticBgViewer), "demand returns");
            Expect(await WaitForAsync(() => Hidden("room-2")), "toggling back on hides without a fresh ready vote");
            await CloseWebSocketSilentlyAsync(first);
            Expect(await WaitForAsync(() => Hidden(null)), "the last stream page disconnect restores");
            Expect(tracker.StreamStillSourceForTest is null, "disconnect removes the last admitted source");
            Console.WriteLine("stream background socket lifecycle: ok (26 checks)");
        }
        finally { CouchCoopStaticBackgroundTracker.ResetForTest(); }
    }

    // HOST AUTHORITY over real sockets. A browser on a headless seat keeps its HOST socket open gated (`watch=0`)
    // and shows the host's published still, delivered on that socket's `session` re-sends — so the host must keep
    // that publish live and warm for a viewer that streams nothing. Observed through the server's seams: the gated
    // static-bg count, the warm verdict, and the screen-event subscription (the game event itself is injected; the
    // handler it is handed is the tracker's RequestProbe, inert in this Godot-less process). The skip aggregate
    // must not move: a gated viewer has no vote on what the walk streams.
    private static async Task AssertGatedStaticBgViewerKeepsHostPublishLiveAsync(string staticRoot)
    {
        var subscribes = 0;
        var disposes = 0;
        Action? handler = null;
        IDisposable? Subscribe(Action onUpdated)
        {
            subscribes++;
            handler = onUpdated;
            return new CallbackDisposable(() => disposes++);
        }

        using var cacheRoot = new TempResourceCacheRoot();
        var runtime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.MultiplayerRun };
        var envelopeFactory = runtime.NewEnvelopeFactory();
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(staticRoot),
            new CapturingAssetAdapter(),
            envelopeFactory,
            resourceCacheRoot: cacheRoot.Path,
            isHeadlessClient: false,
            log: _ => { },
            subscribeScreenUpdated: Subscribe, hostBrowserAccess: new TestHostBrowserAccess());
        var baseUri = await server.StartAsync();

        Expect(
            server.StaticBgViewerStateForTest() is { GatedStaticBgViewers: 0, HasStaticBgViewer: false, ScreenProbeArmed: false },
            "a host with no browser holds no screen subscription (the idle-host rule)");
        Expect(subscribes == 0, "…and never asked for one");

        // ---- 1. the seat viewer's host socket: gated, on the still ----------------------------------------
        using var seatViewer = new ClientWebSocket();
        await seatViewer.ConnectAsync(
            new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=0&staticBg=1&cardFlight=1&handTween=1&trailDrive=0" }.Uri,
            CancellationToken.None);
        using (var session = JsonDocument.Parse(await ReadWsMessageAsync(seatViewer)))
        {
            AssertAnonymousConnectSession(session.RootElement);
        }

        Expect(
            await WaitForAsync(() => server.StaticBgViewerStateForTest().GatedStaticBgViewers == 1),
            "a gated `?staticBg=1` connection is counted as a gated static-bg viewer");
        var armed = server.StaticBgViewerStateForTest();
        Expect(armed.HasStaticBgViewer, "…and admits the warm, although nobody streams");
        Expect(armed.ScreenProbeArmed && subscribes == 1, $"…and arms the host's screen-event probe once (subscribes={subscribes})");
        var skip = server.BgSkipStateForTest();
        Expect(
            skip is { StreamingMirrorConnections: 0, BgStreamNeeded: 0, BgSkipDesired: false },
            "the skip unanimity is untouched: a gated viewer does not engage the walk skip");
        Expect(server.StaticBgTrackerForTest is not null, "arming created the tracker the handler targets");

        // The game raising its screen event: the handler must be callable from anywhere and, Godot-less, inert.
        Expect(handler is not null, "the subscription was handed a handler");
        handler!();
        handler!();

        // ---- 2. a `settings` staticBg flip on the GATED socket re-evaluates the counts ------------------------
        await SendStaticBgSettingsAsync(seatViewer, false);
        Expect(
            await WaitForAsync(() => server.StaticBgViewerStateForTest().GatedStaticBgViewers == 0),
            "`settings staticBg:false` on a gated socket drops it from the gated static-bg count");
        Expect(
            server.StaticBgViewerStateForTest() is { HasStaticBgViewer: false, ScreenProbeArmed: false } && disposes == 1,
            $"…nobody shows a still any more, so the warm gate closes and the subscription is disposed (disposes={disposes})");

        await SendStaticBgSettingsAsync(seatViewer, true);
        Expect(
            await WaitForAsync(() => server.StaticBgViewerStateForTest().ScreenProbeArmed),
            "`settings staticBg:true` (the staticBg-only push a joined browser sends its host socket) re-arms it");
        Expect(subscribes == 2 && disposes == 1, $"…with exactly one fresh subscription (subscribes={subscribes}, disposes={disposes})");

        // ---- 3. a gated picker viewer WITHOUT the still changes nothing ------------------------------------
        using var picker = new ClientWebSocket();
        await picker.ConnectAsync(
            new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri,
            CancellationToken.None);
        _ = await ReadWsMessageAsync(picker);
        await Task.Delay(100);
        Expect(
            server.StaticBgViewerStateForTest() is { GatedStaticBgViewers: 1, ScreenProbeArmed: true } && subscribes == 2,
            "a gated viewer without the still is not counted and does not re-subscribe");

        // ---- 3b. a host stream stopping resets the tracker's screen baseline --------------------------------
        // Otherwise a stream restarted on the SAME screen would match the stale signature and never re-probe.
        using (var watcher = new ClientWebSocket())
        {
            await watcher.ConnectAsync(
                new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=1&staticBg=1&cardFlight=1&handTween=1&trailDrive=0" }.Uri,
                CancellationToken.None);
            _ = await ReadWsMessageAsync(watcher);
            Expect(await WaitForSceneSubscriptionAsync(runtime, active: true), "the host stream started");
            runtime.PushSceneDelta(BuildSampleSceneDelta());
            Expect(
                await WaitForAsync(() => server.StaticBgTrackerForTest?.LastScreenSignatureForTest == "run|instance-1"),
                "the streamed delta recorded the tracker's screen baseline");
            await CloseWebSocketSilentlyAsync(watcher);
            Expect(await WaitForSceneSubscriptionAsync(runtime, active: false), "the host stream stopped");
            Expect(
                await WaitForAsync(() => server.StaticBgTrackerForTest?.LastScreenSignatureForTest is null),
                "stopping the scene observer reset the tracker's screen baseline");
        }

        Expect(
            server.StaticBgViewerStateForTest() is { GatedStaticBgViewers: 1, ScreenProbeArmed: true } && subscribes == 2,
            "the streamer coming and going left the seat viewer's subscription alone");

        // ---- 4. the seat viewer leaving drops the subscription; a generation stop cannot leak it ---------
        await CloseWebSocketSilentlyAsync(seatViewer);
        Expect(
            await WaitForAsync(() => !server.StaticBgViewerStateForTest().ScreenProbeArmed),
            "the last still-viewer disconnecting disposes the subscription");
        Expect(disposes == 2, $"…exactly once more (disposes={disposes})");

        using var returning = new ClientWebSocket();
        await returning.ConnectAsync(
            new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=0&staticBg=1&cardFlight=1&handTween=1&trailDrive=0" }.Uri,
            CancellationToken.None);
        _ = await ReadWsMessageAsync(returning);
        Expect(
            await WaitForAsync(() => server.StaticBgViewerStateForTest().ScreenProbeArmed) && subscribes == 3,
            "a returning seat viewer re-arms it");

        var readReload = ReadNextWsMessageOfTypeAsync(returning, "server-reload");
        var stop = server.StopGenerationAsync("server-reload");
        _ = await readReload;
        await CloseWebSocketSilentlyAsync(returning);
        await CloseWebSocketSilentlyAsync(picker);
        await stop;
        Expect(
            server.StaticBgViewerStateForTest() is { GatedStaticBgViewers: 0, HasStaticBgViewer: false, ScreenProbeArmed: false },
            "a generation stop (hot reload) drops the subscription and the gated count");
        Expect(disposes == 3, $"…disposing the live subscription exactly once (disposes={disposes}, subscribes={subscribes})");
        await Task.Delay(200);
        Expect(
            subscribes == 3 && !server.StaticBgViewerStateForTest().ScreenProbeArmed,
            "…and the closing sockets' teardown cannot re-arm it behind the stop");

        // ---- 5. host-only: a SEAT process never subscribes, whoever connects to it ---------------------------
        var seatSubscribes = 0;
        await using var seatServer = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(staticRoot),
            new CapturingAssetAdapter(),
            envelopeFactory,
            resourceCacheRoot: cacheRoot.Path,
            isHeadlessClient: true,
            log: _ => { },
            subscribeScreenUpdated: _ =>
            {
                seatSubscribes++;
                return null;
            }, hostBrowserAccess: new TestHostBrowserAccess());
        var seatUri = await seatServer.StartAsync();
        using var seatSocket = new ClientWebSocket();
        await seatSocket.ConnectAsync(
            new UriBuilder(seatUri) { Scheme = "ws", Path = "/ws", Query = "watch=1&staticBg=1&cardFlight=1&handTween=1&trailDrive=0" }.Uri,
            CancellationToken.None);
        _ = await ReadWsMessageAsync(seatSocket);
        Expect(
            await WaitForAsync(() => seatServer.BgSkipStateForTest().StreamingMirrorConnections == 1),
            "the seat's own streaming viewer registered");
        Expect(
            seatSubscribes == 0 && !seatServer.StaticBgViewerStateForTest().ScreenProbeArmed,
            "a headless seat never subscribes to the screen event (the host's publish is the only source of truth)");
        await CloseWebSocketSilentlyAsync(seatSocket);

        Console.WriteLine("gated static-bg viewer (host authority): ok");
    }

    private sealed class CallbackDisposable(Action onDispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                onDispose();
            }
        }
    }

    private static async Task AssertStaticBackgroundRoutesAsync(string staticRoot)
    {
        CouchCoopStaticBackgroundTracker.ResetForTest();
        try
        {
            using var cacheRoot = new TempResourceCacheRoot();
            var runtime = new RecordingSpirectlRuntime();
            var envelopeFactory = runtime.NewEnvelopeFactory();
            await using var server = new CouchCoopBrowserServer(
                new StaticSpaFileProvider(staticRoot),
                new CapturingAssetAdapter(),
                envelopeFactory,
                resourceCacheRoot: cacheRoot.Path, hostBrowserAccess: new TestHostBrowserAccess());
            var baseUri = await server.StartAsync();

            int AssetCalls() => runtime.Calls.Count(call => call == "Assets.GetAsset");

            var badId = await GetAsync(baseUri, "/bg/Under-Docks.png");
            Expect(badId.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "an id outside the lowercase convention is malformed");
            Expect(badId.Body.Contains("invalid-bg-route", StringComparison.Ordinal), "/bg malformed rejection is structured");
            Expect(badId.Body.Contains("v=2 (combat)", StringComparison.Ordinal), "the route grammar advertises combat v=2");
            Expect(badId.Body.Contains("v=1 (event backdrops", StringComparison.Ordinal), "the route grammar keeps events at v=1");

            var badDigest = await GetAsync(baseUri, "/bg/underdocks?layers=XYZ");
            Expect(badDigest.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "a garbled layers digest is malformed");

            var unknown = await GetAsync(baseUri, "/bg/missing_bg");
            Expect(unknown.StatusLine.Contains("404 NotFound", StringComparison.Ordinal), "a background the renderer does not know is a 404");
            Expect(unknown.Body.Contains("missing-asset", StringComparison.Ordinal), "the unknown-background failure is structured");

            // Deterministic variant (no digest): the first request renders ONCE through the embeddable seam at
            // the pinned 2520x1080 policy with NO CompositionSelector.
            //
            // The canonical URL lost its file extension, because the encoder became a policy (jpg@0.9 today)
            // and Content-Type is what names it. `/bg/<id>` used to be a 400 — this is the assertion that flipped.
            var callsBefore = AssetCalls();
            var miss = await GetRawAsync(baseUri, "/bg/underdocks?v=2");
            Expect(miss.StatusLine.Contains("200 OK", StringComparison.Ordinal), "the deterministic bg request succeeds without a file extension");
            Expect(
                miss.Headers.TryGetValue("Content-Type", out var bgContentType) && bgContentType == "image/jpeg",
                $"the bg response announces the shipped codec's type (got {(miss.Headers.TryGetValue("Content-Type", out var seen) ? seen : "<none>")})");
            Expect(
                miss.Headers.TryGetValue("Cache-Control", out var bgCache) && bgCache == "public, max-age=31536000, immutable",
                "the bg response carries immutable caching (the digest in the URL is what keeps that safe)");
            Expect(miss.Headers.TryGetValue("X-Cache", out var missStatus) && missStatus == "miss", "the first bg request is a miss");
            Expect(runtime.LastAssetRequest is
            {
                Key: "composed://combat-background/underdocks/image",
                Format: "jpg",
                RenderWidth: 2520,
                RenderHeight: 1080,
                CompositionSelector: null,
            }, "the deterministic render addresses the composed key at the fixed policy with no selector");
            Expect(
                runtime.LastAssetRequest!.ImageQuality is { } bgQuality && Math.Abs(bgQuality - 0.9f) < 1e-6,
                "…and the shipped quality reaches the seam, not just the codec name");

            // Memory hit: the second request answers from RAM — ZERO further provider calls.
            var afterMiss = AssetCalls();
            Expect(afterMiss == callsBefore + 1, "the miss extracted exactly once");
            var memory = await GetRawAsync(baseUri, "/bg/underdocks?v=2");
            Expect(memory.Headers.TryGetValue("X-Cache", out var memoryStatus) && memoryStatus == "memory", "the second bg request serves from memory");
            Expect(memory.Body.SequenceEqual(miss.Body), "memory serves the identical bytes");
            Expect(AssetCalls() == afterMiss, "a memory hit makes zero provider calls");

            // Filename aliases are not part of the current namespace: Content-Type names the codec and a stale
            // filename must not mint a second cache address for the same rendered bytes.
            foreach (var legacy in new[] { "/bg/underdocks.png?v=1", "/bg/underdocks.jpg?v=1", "/bg/underdocks.webp?v=1" })
            {
                var alias = await GetRawAsync(baseUri, legacy);
                Expect(alias.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), $"the retired filename URL {legacy} is rejected");
            }

            // Disk hit: a COLD server over the same cache root (fresh provider, empty memory map) serves the
            // write-through without extracting.
            var coldRuntime = new RecordingSpirectlRuntime();
            await using (var coldServer = new CouchCoopBrowserServer(
                new StaticSpaFileProvider(staticRoot),
                new CapturingAssetAdapter(),
                coldRuntime.NewEnvelopeFactory(),
                resourceCacheRoot: cacheRoot.Path, hostBrowserAccess: new TestHostBrowserAccess()))
            {
                var coldBase = await coldServer.StartAsync();
                var hit = await GetRawAsync(coldBase, "/bg/underdocks?v=2");
                Expect(hit.StatusLine.Contains("200 OK", StringComparison.Ordinal), "the cold-server bg request succeeds");
                Expect(hit.Headers.TryGetValue("X-Cache", out var hitStatus) && hitStatus == "hit", "the cold server serves the disk cache");
                Expect(hit.Body.SequenceEqual(miss.Body), "disk serves the identical bytes");
                Expect(coldRuntime.Calls.Count(call => call == "Assets.GetAsset") == 0, "a disk hit makes zero provider calls");
            }

            // Digest resolution: the digest matching the tracker's CURRENT published variant renders WITH that
            // layer set (CompositionSelector); any other digest is cache-only and 404s cold.
            string[] layers =
            [
                "res://scenes/backgrounds/underdocks/layers/underdocks_bg_00_c.tscn",
                "res://scenes/backgrounds/underdocks/layers/underdocks_fg_a.tscn",
            ];
            var digest = CouchCoopStaticBackgroundProvider.ComputeLayersDigest(layers)!;
            new CouchCoopStaticBackgroundTracker().PublishForTest(new CouchCoopStaticBackgroundState(
                "res://scenes/backgrounds/underdocks/underdocks_background.tscn",
                layers,
                digest,
                CouchCoopStaticBackgroundProvider.BuildImageUrl("underdocks", digest)));

            var variant = await GetRawAsync(baseUri, $"/bg/underdocks?layers={digest}&v=2");
            Expect(variant.StatusLine.Contains("200 OK", StringComparison.Ordinal), "the current-digest bg request renders");
            Expect(variant.Headers.TryGetValue("X-Cache", out var variantStatus) && variantStatus == "miss", "the current-digest variant is its own cache entry");
            Expect(
                runtime.LastAssetRequest?.CompositionSelector == string.Join(',', layers),
                "the current-digest render carries the published layer set as the CompositionSelector");

            var stale = await GetAsync(baseUri, "/bg/underdocks?layers=0123456789abcdef&v=2");
            Expect(stale.StatusLine.Contains("404 NotFound", StringComparison.Ordinal), "a stale (non-current) digest that was NEVER rendered 404s instead of rendering");
            Expect(stale.Body.Contains("unknown-background-variant", StringComparison.Ordinal), "the stale-digest failure is structured");

            // …and the other half of that rule, which is what WARM-AT-PUBLISH exists to guarantee: a digest whose
            // bytes DO exist keeps serving after the tracker moves on. The currency rule gates RENDERING, never
            // SERVING — that distinction is the whole fix for the permanently-404ing qualified variant, because
            // the host keeps no digest→layers history and a URL that loses the publish race can otherwise never be
            // served from anything. Here the earlier request rendered it; in the shipped host the warm does, before
            // any client asks.
            new CouchCoopStaticBackgroundTracker().PublishForTest(new CouchCoopStaticBackgroundState(
                "res://scenes/backgrounds/spire/spire_background.tscn",
                ["res://scenes/backgrounds/spire/layers/spire_bg_00_c.tscn"],
                "fedcba9876543210",
                CouchCoopStaticBackgroundProvider.BuildImageUrl("spire", "fedcba9876543210")));
            var callsBeforeStaleServe = AssetCalls();
            var stillServed = await GetRawAsync(baseUri, $"/bg/underdocks?layers={digest}&v=2");
            Expect(stillServed.StatusLine.Contains("200 OK", StringComparison.Ordinal), "a no-longer-current digest whose bytes were rendered still SERVES");
            Expect(stillServed.Body.SequenceEqual(variant.Body), "…and serves the same bytes the URL has always named");
            Expect(AssetCalls() == callsBeforeStaleServe, "…from cache, with no render (the currency rule still forbids rendering it)");

            // EVENT family: /bg/events/<id>?v=1 renders the literal event backdrop scene at the same fixed
            // policy, always digest-less (event backdrops mount no layer variants).
            var eventCallsBefore = AssetCalls();
            var eventMiss = await GetRawAsync(baseUri, "/bg/events/neow?v=1");
            Expect(eventMiss.StatusLine.Contains("200 OK", StringComparison.Ordinal), "the event bg request succeeds");
            Expect(eventMiss.Headers.TryGetValue("X-Cache", out var eventMissStatus) && eventMissStatus == "miss", "the first event bg request is a miss");
            Expect(runtime.LastAssetRequest is
            {
                Key: "res://scenes/events/background_scenes/neow.tscn",
                Format: "jpg",
                RenderWidth: 2520,
                RenderHeight: 1080,
                CompositionSelector: null,
            }, "the event render addresses the literal backdrop scene at the fixed policy with no selector");
            Expect(AssetCalls() == eventCallsBefore + 1, "the event miss extracted exactly once");

            var eventMemory = await GetRawAsync(baseUri, "/bg/events/neow?v=1");
            Expect(
                eventMemory.Headers.TryGetValue("X-Cache", out var eventMemoryStatus) && eventMemoryStatus == "memory",
                "the second event bg request serves from memory");
            Expect(eventMemory.Body.SequenceEqual(eventMiss.Body), "event memory serves the identical bytes");
            Expect(AssetCalls() == eventCallsBefore + 1, "an event memory hit makes zero provider calls");

            var eventWithDigest = await GetAsync(baseUri, "/bg/events/neow?layers=0123abc&v=1");
            Expect(
                eventWithDigest.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal),
                "an event URL carrying layers= is malformed (no such URL is ever minted)");

            var eventMissing = await GetAsync(baseUri, "/bg/events/neow_missing?v=1");
            Expect(eventMissing.StatusLine.Contains("404 NotFound", StringComparison.Ordinal), "an unknown event backdrop is a 404");

            // Bare "/bg/events" (ONE segment) still parses as the combat id "events", exactly as it always did:
            // family disambiguation is by segment count, never by the id's spelling.
            _ = await GetRawAsync(baseUri, "/bg/events?v=1");
            Expect(
                runtime.LastAssetRequest?.Key == "composed://combat-background/events/image",
                "a bare /bg/events reaches the combat composed key (segment-count disambiguation)");

            // The FRAME rule, the digest rule's events twin: only the tracker's CURRENT frame renders; a stale
            // frame is cache-only (404 cold); combat URLs never carry one; a garbled spec is a 400.
            var frameSpec = CouchCoopStaticBackgroundProvider.FormatEventFrameSpec(105.6, 99.4, 0.89);
            new CouchCoopStaticBackgroundTracker().PublishForTest(new CouchCoopStaticBackgroundState(
                "res://scenes/events/background_scenes/neow.tscn",
                [],
                Digest: null,
                CouchCoopStaticBackgroundProvider.BuildImageUrl(StaticBackgroundFamily.Events, "neow", null, frameSpec),
                EventFrame: frameSpec));
            var framed = await GetRawAsync(baseUri, $"/bg/events/neow?frame={Uri.EscapeDataString(frameSpec)}&v=1");
            Expect(framed.StatusLine.Contains("200 OK", StringComparison.Ordinal), "the current-frame event request renders");
            Expect(
                runtime.LastAssetRequest?.EventBackgroundFrame == frameSpec,
                "the probed frame reaches the render seam");
            var staleFrame = await GetAsync(baseUri, "/bg/events/neow?frame=1.0,2.0,0.500&v=1");
            Expect(staleFrame.StatusLine.Contains("404 NotFound", StringComparison.Ordinal), "a stale (non-current) frame 404s instead of rendering");
            Expect(staleFrame.Body.Contains("unknown-background-variant", StringComparison.Ordinal), "the stale-frame failure is structured");
            var combatFrame = await GetAsync(baseUri, $"/bg/underdocks?frame={Uri.EscapeDataString(frameSpec)}&v=2");
            Expect(combatFrame.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "a combat URL carrying frame= is malformed");
            var garbledFrame = await GetAsync(baseUri, "/bg/events/neow?frame=nonsense&v=1");
            Expect(garbledFrame.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "a garbled frame spec is malformed");

            // ROOMS family: /bg/rooms/<id>?v=2 renders the committed subtree via a scene-subtree:// key.
            var room = await GetRawAsync(baseUri, "/bg/rooms/merchant_room?v=2");
            Expect(room.StatusLine.Contains("200 OK", StringComparison.Ordinal), "the room backdrop request renders");
            Expect(
                runtime.LastAssetRequest?.Key == "scene-subtree://res://scenes/rooms/merchant_room.tscn?node=SceneContainer%2FBgContainer",
                $"the room render addresses the subtree key (got {runtime.LastAssetRequest?.Key})");
            Expect(
                runtime.LastAssetRequest is { RenderWidth: 2520, RenderHeight: 1080 },
                "…at the fixed policy size");
            var roomDigest = await GetAsync(baseUri, "/bg/rooms/merchant_room?layers=abc&v=2");
            Expect(roomDigest.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "a room URL carrying layers= is malformed");
            // The host may render a different seat's pick, independent of its current published room.
            var character = await GetRawAsync(baseUri, "/bg/char-select/silent?v=1");
            Expect(character.StatusLine.Contains("200 OK", StringComparison.Ordinal), "a non-published character renders");
            Expect(runtime.LastAssetRequest is
                { Key: "res://scenes/screens/char_select/char_select_bg_silent.tscn", RenderWidth: 2520, RenderHeight: 1080,
                  EventBackgroundFrame: CouchCoopStaticBackgroundProvider.CharacterSelectFrame, CompositionSelector: null },
                "character still uses the literal scene, fixed size and fixed frame");
            var characterCalls = AssetCalls();
            var cachedCharacter = await GetRawAsync(baseUri, "/bg/char-select/silent?v=1");
            Expect(cachedCharacter.Body.SequenceEqual(character.Body) && AssetCalls() == characterCalls,
                "the character still is cached independently of the published descriptor");
            foreach (var invalid in new[] { "Silent", "silent2", "%2e%2e%2fsilent", "silent%2fextra", "silent.png" })
            {
                var junk = await GetAsync(baseUri, "/bg/char-select/" + invalid);
                Expect(junk.StatusLine.Contains("404 NotFound", StringComparison.Ordinal), "junk character id gets 404: " + invalid);
            }
            Expect(AssetCalls() == characterCalls, "junk character ids never reach extraction");
            var missingCharacter = await GetAsync(baseUri, "/bg/char-select/missing_character");
            Expect(missingCharacter.StatusLine.Contains("404 NotFound", StringComparison.Ordinal), "a valid but absent character scene gets 404");
            var framedCharacter = await GetAsync(baseUri, "/bg/char-select/silent?frame=1,2,1");
            Expect(framedCharacter.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "character frame cannot be varied by the caller");
            var layeredCharacter = await GetAsync(baseUri, "/bg/char-select/silent?layers=abcd");
            Expect(layeredCharacter.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "character URLs cannot carry layers");
            Console.WriteLine("character-select background route: ok (12 checks)");
        }
        finally
        {
            CouchCoopStaticBackgroundTracker.ResetForTest();
        }
    }

    // The session envelope's staticBackground descriptor: filled from the tracker's published volatile,
    // null-OMITTED from the wire when unknown.
    private static async Task AssertStaticBackgroundEnvelopeAsync()
    {
        CouchCoopStaticBackgroundTracker.ResetForTest();
        try
        {
            var factory = new RecordingSpirectlRuntime().NewEnvelopeFactory();
            var absent = await factory.CreateSessionEnvelope("Alice", "browser:req:bg-absent", session: null);
            Expect(absent.StaticBackground is null, "the descriptor is null while nothing is published");
            Expect(
                !BrowserJson.Serialize(absent).Contains("staticBackground", StringComparison.Ordinal),
                "a null descriptor is omitted from the wire entirely");

            const string scene = "res://scenes/backgrounds/underdocks/underdocks_background.tscn";
            string[] layers = ["res://scenes/backgrounds/underdocks/layers/underdocks_bg_00_c.tscn"];
            var digest = CouchCoopStaticBackgroundProvider.ComputeLayersDigest(layers)!;
            var url = CouchCoopStaticBackgroundProvider.BuildImageUrl("underdocks", digest);
            var publishes = 0;
            var tracker = new CouchCoopStaticBackgroundTracker(onPublishedChanged: () => publishes++);
            var state = new CouchCoopStaticBackgroundState(scene, layers, digest, url, CombatFrame: "983,540,1");
            tracker.PublishForTest(state);

            var present = await factory.CreateSessionEnvelope("Alice", "browser:req:bg-present", session: null);
            using var document = JsonDocument.Parse(BrowserJson.Serialize(present));
            var descriptor = document.RootElement.GetProperty("staticBackground");
            Expect(descriptor.GetProperty("scenePath").GetString() == scene, "the descriptor carries the live bg scene path");
            Expect(descriptor.GetProperty("url").GetString() == url, "the descriptor carries the ready-to-fetch digest-qualified /bg/ URL");
            Expect(descriptor.GetProperty("combatFrame").GetString() == "983,540,1",
                "the descriptor carries live placement independently of the capture URL");
            var roundTrip = JsonSerializer.Deserialize<BrowserStaticBackgroundDto>(descriptor.GetRawText(),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Expect(roundTrip?.CombatFrame == "983,540,1", "combat placement survives the descriptor wire round-trip");
            tracker.PublishForTest(state);
            Expect(publishes == 1, "an unchanged combat frame does not republish");
            tracker.PublishForTest(state with { CombatFrame = "983,540,0.9" });
            Expect(publishes == 2, "a changed live combat frame republishes even with the same image URL");
            var updated = await factory.CreateSessionEnvelope("Alice", "browser:req:bg-updated", session: null);
            Expect(updated.StaticBackground?.CombatFrame == "983,540,0.9", "the next session carries the changed frame");
            Expect(updated.StaticBackground?.Url == url, "live placement does not change the host image cache identity");
            var characterUrl = CouchCoopStaticBackgroundProvider.BuildImageUrl(StaticBackgroundFamily.CharacterSelect, "silent", null);
            tracker.PublishForTest(new("res://scenes/screens/char_select/char_select_bg_silent.tscn", [], null,
                characterUrl, Id: "seat:42:" + characterUrl));
            var characterEnvelope = await factory.CreateSessionEnvelope("Alice", "browser:req:character-bg", session: null);
            Expect(characterEnvelope.StaticBackground is { ScenePath: "res://scenes/screens/char_select/char_select_bg_silent.tscn" }
                && characterEnvelope.StaticBackground.Url == characterUrl
                && characterEnvelope.StaticBackground.Id == "seat:42:" + characterUrl,
                "the seat envelope carries its own character descriptor and mounted identity");
        }
        finally
        {
            CouchCoopStaticBackgroundTracker.ResetForTest();
        }
    }

    // Walk-skip unanimity end to end over real sockets — `?staticBg=1` parsed at accept,
    // the `settings` message's live flips, disconnect re-evaluation and the valve — observed through the server's
    // internal (streaming, needed, skipDesired) seam. The tracker side is deliberately Godot-less here: the
    // desired-skip verdict latches (WalkSkipUnanimityTests proves that separately) but nothing is stamped, so the
    // suite exercises exactly the couch aggregate; the stamp/walk semantics are spirectl's (Sts2StreamSkipMeta).
    private static async Task AssertStaticBgWalkSkipAggregateAsync(
        CouchCoopBrowserServer server,
        Uri baseUri,
        RecordingSpirectlRuntime runtime)
    {
        runtime.Mode = RuntimeStateMode.MultiplayerRun;

        // Start from a settled, viewer-less server (the previous suite's sockets close asynchronously).
        Expect(
            await WaitForBgSkipAsync(server, desired: false),
            "no streaming viewers ⇒ no skip (baseline)");
        Expect(
            await WaitForAsync(() => server.BgSkipStateForTest().StreamingMirrorConnections == 0),
            "the previous suite's viewers are gone before the aggregate is measured");

        // ---- 1. a SOLE streaming viewer declaring `?staticBg=1` engages the skip (accept-time parse) ---------
        using var staticViewer = new ClientWebSocket();
        await staticViewer.ConnectAsync(
            new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=1&staticBg=1&cardFlight=1&handTween=1&trailDrive=0" }.Uri,
            CancellationToken.None);
        using (var session = JsonDocument.Parse(await ReadWsMessageAsync(staticViewer)))
        {
            AssertAnonymousConnectSession(session.RootElement);
        }

        Expect(
            await WaitForBgSkipAsync(server, desired: true),
            "a sole streaming viewer with `?staticBg=1` reaches unanimity (the connect-query parse is live)");
        var engaged = server.BgSkipStateForTest();
        Expect(engaged.BgStreamNeeded == 0, "the declaring viewer is not counted as needing the subtree");
        Expect(engaged.StreamingMirrorConnections == 1, "exactly the one viewer streams");

        // ---- 2. a second viewer declaring staticBg=0 breaks unanimity ------------------
        using var liveViewer = new ClientWebSocket();
        await liveViewer.ConnectAsync(
            new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=1&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri,
            CancellationToken.None);
        using (var session = JsonDocument.Parse(await ReadWsMessageAsync(liveViewer)))
        {
            AssertAnonymousConnectSession(session.RootElement);
        }

        Expect(
            await WaitForBgSkipAsync(server, desired: false),
            "staticBg:false counts as needs-bg and disengages the skip");
        Expect(server.BgSkipStateForTest().BgStreamNeeded == 1, "exactly the live-bg viewer needs the subtree");

        // ---- 3. the live-bg viewer flips ON (`settings` message) ⇒ unanimous again ----------------------
        await SendStaticBgSettingsAsync(liveViewer, true);
        Expect(
            await WaitForBgSkipAsync(server, desired: true),
            "a live `settings staticBg:true` restores unanimity and re-engages the skip");

        // ---- 4. the fail-open push (`settings staticBg:false`) re-admits the subtree ------------------------
        await SendStaticBgSettingsAsync(liveViewer, false);
        Expect(
            await WaitForBgSkipAsync(server, desired: false),
            "a live `settings staticBg:false` (the client's fetch fail-open push) disengages the skip");

        // ---- 5. the needs-bg viewer disconnecting re-evaluates unanimity over the remainder -----------------
        await CloseWebSocketSilentlyAsync(liveViewer);
        Expect(
            await WaitForBgSkipAsync(server, desired: true),
            "the needs-bg viewer leaving restores unanimity for the remaining static viewer");

        // ---- 6. the LAST viewer disconnecting drops the skip (no streaming ⇒ no skip) -----------------------
        await CloseWebSocketSilentlyAsync(staticViewer);
        Expect(
            await WaitForBgSkipAsync(server, desired: false),
            "the last streaming viewer leaving disengages the skip (a fresh viewer never connects into a stamped tree)");
        Expect(
            await WaitForSceneSubscriptionAsync(runtime, active: false),
            "the scene observer also stops with the last viewer (the suite leaves the server settled)");
    }

    private static Task<bool> WaitForBgSkipAsync(CouchCoopBrowserServer server, bool desired, int timeoutMs = 5000)
        => WaitForAsync(() => server.BgSkipStateForTest().BgSkipDesired == desired, timeoutMs);

    private static async Task SendStaticBgSettingsAsync(ClientWebSocket socket, bool staticBg)
    {
        var bytes = Encoding.UTF8.GetBytes(
            $"{{\"type\":\"settings\",\"staticBg\":{(staticBg ? "true" : "false")}}}");
        await socket.SendAsync(bytes, WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
    }
}
