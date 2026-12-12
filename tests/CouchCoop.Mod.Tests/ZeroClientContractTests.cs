using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Core.Artifacts;
using Spirectl.Sts2.Core.Models;
using Spirectl.Sts2.Core.Protocol;
using Spirectl.Sts2.Core.SceneInspection;
using Spirectl.Sts2.Embedding;

// THE ZERO-CLIENT CONTRACT. The standing rule is that a host nobody is connected to does no recurring work:
// no state capture, no scene or state subscription, no main-thread wake-up, no timer. It was broken once with no
// test noticing: an earlier hosting tracker built an always-on state subscription at mod init, and every suite
// checked NAMED components (IdleHostCostTests, ConnectionHostingDemandTests) rather than the host as a whole, so
// nothing failed while a preview-clone leak of ~450 MB/hour shipped for two releases.
//
// This suite is the whole-host version. It composes the REAL host services the mod builds at init
// (CouchCoopHostUiServices -> HotReloadableBrowserServerHost -> the hosting tracker, the seat manager, the browser
// server generation and its observers) over COUNTING doubles for the only ways they can reach the game: the nine
// runtime ports (CouchCoopRuntimeDependencies) and the two CouchCoop-owned fronts for spirectl's statics
// (GameScreenContext, GameMainThread). It drives the phases a player's machine spends its life in and asserts, for
// each, that nothing ran that nobody asked for.
//
// It is only as good as its ability to fail. Three things keep it honest, all in this file:
//   * every phase also proves the doubles are LIVE (a viewer makes them count), so "zero" cannot be vacuous;
//   * every registered entry point has a rogue driver, and the SAME checker that guards the phases must reject it;
//   * the runtime tripwire (ZeroClientGuard) must name the rogue's caller, and stay silent in every clean phase.
//
// NOT COMPOSABLE HERE: anything constructing Godot nodes (the QR host panel, the pause-menu row, the lobby mount
// patch). Their state/screen use is covered by the tripwire's named allowances instead, which the hygiene leg pins.
internal static class ZeroClientContractTests
{
    internal const string Verb = "zero-client";

    private static readonly TimeSpan QuietWindow = TimeSpan.FromMilliseconds(1500);

    // Above what teardown leaves behind, far below any loop: a 50 ms poll makes 30 items in a quiet window.
    private const long HotLoopItems = 20;

    public static async Task RunAsync()
    {
        GrcAudioCueTests.NoDemandDoesNoWork();
        GrcAudioHostTests.NoDemandDoesNoWork();
        Expect(!CouchCoop.Mod.CouchCoopMod.HostExiting, "zero-client tests start before process exit");
        var oldSecure = Environment.GetEnvironmentVariable("COUCHCOOP_SECURE_ORIGIN");
        var oldMdns = Environment.GetEnvironmentVariable("COUCHCOOP_MDNS_RESPONDER");
        var root = Path.Combine(Path.GetTempPath(), "couchcoop-zero-client-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // No WAN certificate fetch and no multicast socket: this suite is about game work, not the network.
            Environment.SetEnvironmentVariable("COUCHCOOP_SECURE_ORIGIN", "0");
            Environment.SetEnvironmentVariable("COUCHCOOP_MDNS_RESPONDER", "0");

            GuardContract();
            AllowListHygiene();
            HotReloadAssemblyDoesNotDuplicateTheGuard();
            await WholeHostStaysQuietWithoutClientsAsync(root);
            await EveryEntryPointHasARogueThatFailsTheContractAsync(root);
            await RogueAlwaysOnSubscriberFailsTheWholeHostContractAsync(root);
            await RogueTimerFailsTheWholeHostContractAsync(root);
            Console.WriteLine("ZeroClientContractTests: ok");
        }
        finally
        {
            Environment.SetEnvironmentVariable("COUCHCOOP_SECURE_ORIGIN", oldSecure);
            Environment.SetEnvironmentVariable("COUCHCOOP_MDNS_RESPONDER", oldMdns);
            ZeroClientGuard.ResetForTests();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    // ---- the tripwire on its own -------------------------------------------------------------------------

    private static void GuardContract()
    {
        var clock = new FakeClock();
        var lines = new List<string>();

        void Fresh(bool? armed = true)
        {
            ZeroClientGuard.ResetForTests(armed);
            lines.Clear();
            ZeroClientGuard.Clock = () => clock.Now;
            ZeroClientGuard.LogSink = lines.Add;
        }

        // A client or an owned seat means the work is asked for: one integer read, nothing recorded.
        Fresh();
        ZeroClientGuard.ClientOpened();
        ZeroClientGuard.Enter(ZeroClientEntries.HostFactsRead);
        ZeroClientGuard.EnterPort(ZeroClientEntries.SceneSubscribe);
        Expect(ZeroClientGuard.Violations == 0 && lines.Count == 0, "work while a client is served is silent");
        ZeroClientGuard.ClientClosed();

        // Zero demand: counted, and named. The line carries the caller from the compiler and the entry name.
        Fresh();
        ZeroClientGuard.Enter(ZeroClientEntries.HostFactsRead);
        Expect(ZeroClientGuard.Violations == 1 && ZeroClientEntries.HostFactsRead.Hits == 1, "a zero-demand use is counted once");
        Expect(lines.Count == 1
            && lines[0].StartsWith("[idle-work] ZeroClientContractTests.GuardContract host-facts.read", StringComparison.Ordinal),
            $"the line names the caller and the entry point (got: {string.Join(" | ", lines)})");
        Expect(CouchCoopLog.Line(lines[0]).StartsWith("[couchcoop][idle-work] ", StringComparison.Ordinal),
            "through the log seam the line reads [couchcoop][idle-work] <caller> <entry point>");

        // Rate limit: a poller costs one line a minute per caller and entry, not one per call.
        for (var i = 0; i < 200; i++) ZeroClientGuard.Enter(ZeroClientEntries.HostFactsRead);
        Expect(lines.Count == 1 && ZeroClientGuard.Violations == 201, "the counter keeps counting; the log line does not repeat");
        clock.Advance(TimeSpan.FromSeconds(61));
        ZeroClientGuard.Enter(ZeroClientEntries.HostFactsRead);
        Expect(lines.Count == 2, "the same caller is reported again after the interval");
        ZeroClientGuard.Enter(ZeroClientEntries.ScreenRead);
        Expect(lines.Count == 3, "another entry point is its own line");

        // A caller resolved from the stack (the port path) names the code that called through the interface.
        Fresh();
        ClassifyPortCaller(ZeroClientEntries.SceneSubscribe);
        Expect(lines.Count == 1 && lines[0].Contains("ZeroClientContractTests.ClassifyPortCaller scene.subscribe", StringComparison.Ordinal),
            $"a port entry is attributed to its caller by stack (got: {string.Join(" | ", lines)})");

        // Grace: the tail of in-flight work after the last client leaves is teardown, not a leak.
        Fresh();
        ZeroClientGuard.ClientOpened();
        ZeroClientGuard.ClientClosed();
        ZeroClientGuard.Enter(ZeroClientEntries.HostFactsRead);
        Expect(ZeroClientGuard.Violations == 0, "work inside the release grace is excused");
        clock.Advance(ZeroClientGuard.ReleaseGrace + TimeSpan.FromSeconds(1));
        ZeroClientGuard.Enter(ZeroClientEntries.HostFactsRead);
        Expect(ZeroClientGuard.Violations == 1, "the same work after the grace is idle work");

        // Allowances: only the named entries, only inside the scope, and the scope restores what was there.
        Fresh();
        using (ZeroClientGuard.Permit(ZeroClientAllowances.QrHostPanel))
        {
            ZeroClientGuard.Enter(ZeroClientEntries.ScreenRead);
            Expect(ZeroClientGuard.Violations == 0 && ZeroClientAllowances.QrHostPanel.Hits == 1, "a covered entry inside its scope is excused and counted");
            ZeroClientGuard.Enter(ZeroClientEntries.HostFactsRead);
            Expect(ZeroClientGuard.Violations == 1, "an entry the allowance does not cover is still idle work");
            using (ZeroClientGuard.Permit(ZeroClientAllowances.LobbyGateFacts))
            {
                ZeroClientGuard.Enter(ZeroClientEntries.HostFactsRead);
                Expect(ZeroClientGuard.Violations == 1 && ZeroClientAllowances.LobbyGateFacts.Hits == 1,
                    "the lobby gate's facts read is excused inside its own allowance, and counted");
            }

            ZeroClientGuard.Enter(ZeroClientEntries.ScreenRead);
            Expect(ZeroClientGuard.Violations == 1 && ZeroClientAllowances.QrHostPanel.Hits == 2, "leaving a nested scope restores the outer allowance");
        }

        ZeroClientGuard.Enter(ZeroClientEntries.ScreenRead);
        Expect(ZeroClientGuard.Violations == 2, "outside the scope the same entry is idle work again");
        ZeroClientGuard.Enter(ZeroClientEntries.HostFactsRead);
        Expect(ZeroClientGuard.Violations == 3, "a host-facts read outside its allowance is idle work");

        Fresh();
        var previousMainThread = GameMainThread.Source;
        var mainThread = new FakeMainThread();
        GameMainThread.Source = mainThread;
        try
        {
            var notified = false;
            HeadlessClientManager.DispatchPhoneTextureNotification(() => notified = true);
            Expect(notified && mainThread.Dispatches == 1, "phone texture preparation delivers the main-thread notification");
            Expect(!ZeroClientGuard.HasDemand && ZeroClientGuard.Violations == 0 && ZeroClientAllowances.PhoneTexturePrepare.Hits == 1,
                "a phone texture preparation notification at zero demand uses its allowance once without a violation");
        }
        finally
        {
            GameMainThread.Source = previousMainThread;
        }

        // Disarmed (a spawned seat) is silent, and owned seats are demand with the ledger's generation rules.
        Fresh(armed: false);
        ZeroClientGuard.Enter(ZeroClientEntries.HostFactsRead);
        Expect(ZeroClientGuard.Violations == 0, "a disarmed guard (a spawned seat) never reports");

        Fresh();
        var seatOwner = ZeroClientGuard.CreateOwnedSeatReporter();
        seatOwner(1, 5);
        ZeroClientGuard.Enter(ZeroClientEntries.HostFactsRead);
        Expect(ZeroClientGuard.Violations == 0 && ZeroClientGuard.HasDemand, "an owned seat is demand");
        seatOwner(0, 4);
        Expect(ZeroClientGuard.HasDemand, "an older zero cannot remove a newer seat count");
        seatOwner(0, long.MaxValue);
        Expect(!ZeroClientGuard.HasDemand, "retiring the owner releases its seats");

        // Client counting clamps: an unbalanced close must not make the next client invisible.
        Fresh();
        ZeroClientGuard.ClientClosed();
        ZeroClientGuard.ClientOpened();
        Expect(ZeroClientGuard.HasDemand, "an unbalanced close never drives demand negative");
        ZeroClientGuard.ClientClosed();

        ZeroClientGuard.ResetForTests();
        Console.WriteLine("  guard contract: ok");
    }

    // Stands in for a component reaching the runtime through the interface: the frame that matters is this one.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ClassifyPortCaller(ZeroClientEntry entry) => ZeroClientGuard.EnterPort(entry);

    // ---- the allow-list is the review point ---------------------------------------------------------------

    private static void AllowListHygiene()
    {
        var names = new HashSet<string>();
        foreach (var allowance in ZeroClientAllowances.All)
        {
            Expect(names.Add(allowance.Name), $"allowance '{allowance.Name}' is unique");
            Expect(allowance.Entries.Count > 0, $"allowance '{allowance.Name}' covers at least one entry point");
            Expect(allowance.Reason.Length >= 120,
                $"allowance '{allowance.Name}' says why the work is demand-free (a real sentence, not a label)");
            Expect(allowance.Reason.Contains(' ') && allowance.Reason.TrimEnd().EndsWith('.'),
                $"allowance '{allowance.Name}' reads as a sentence");
        }

        Expect(ZeroClientAllowances.All.Count == 5,
            "the allow-list is exactly the reviewed set; a new entry needs this count, its reason and a reviewer");
        Expect(ZeroClientEntries.All.Select(entry => entry.Name).Distinct().Count() == ZeroClientEntries.All.Count,
            "entry point names are unique");
        Console.WriteLine("  allow-list hygiene: ok");
    }

    // The tripwire is only one set of counters because it lives where the hot-reload assembly does not link it.
    // (CouchCoopMod.EngineAvailable is the precedent; Server/ is compiled into both assemblies, Runtime/ is not.)
    private static void HotReloadAssemblyDoesNotDuplicateTheGuard()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CouchCoop.sln")))
        {
            dir = dir.Parent;
        }

        Expect(dir is not null, "found the repo root");
        var csproj = File.ReadAllText(Path.Combine(dir!.FullName, "src", "CouchCoop.Mod.HotReload", "CouchCoop.Mod.HotReload.csproj"));
        Expect(!csproj.Contains("CouchCoop.Mod/Runtime", StringComparison.Ordinal),
            "the hot-reload assembly must not link Runtime/: the guard's statics would exist twice, and the hot generation's calls would count into a copy nothing reads");
        Console.WriteLine("  single-instance guard: ok");
    }

    // ---- the whole host, phase by phase ------------------------------------------------------------------

    private static async Task WholeHostStaysQuietWithoutClientsAsync(string root)
    {
        await using var rig = await Rig.StartAsync(root);

        // 1. STARTUP / MENU. Immediately after init, before any window: nothing subscribed and nothing read. This
        //    is that failure exactly (a subscription built at mod init), so it is asserted with no settle time.
        rig.AssertQuiet("startup", baseline: default, window: null);
        rig.AssertQuiet("menu, observed", baseline: rig.Snapshot(), window: QuietWindow);

        // 2. A HOSTING LOBBY OPENED, THEN CLOSED. The host UI arms discovery when a host lobby is on screen and
        //    disarms it when hosting ends; neither touches the game. Ending it also disarms the reachability watch.
        var beforeLobby = rig.Snapshot();
        rig.Services.StartDiscoveryServices();
        await rig.Services.DiscoveryServicesReady.WaitAsync(TimeSpan.FromSeconds(10));
        Expect(rig.Services.DiscoveryServicesRunning, "the lobby armed discovery");
        // The one timer a hosting lobby is allowed: the reachability watch's single 90 s delay ("nobody has connected
        // yet"), armed when hosting starts, cancelled by the first inbound connection or by hosting ending. It fires
        // once at most; it is not a poll.
        rig.AssertQuiet("hosting lobby open", beforeLobby, QuietWindow, allowedTimers: 1);
        await rig.Services.StopDiscoveryServicesAsync();
        Expect(!rig.Services.DiscoveryServicesRunning, "hosting ended: discovery stopped");
        rig.AssertQuiet("hosting lobby closed", beforeLobby, QuietWindow);

        // 3. AN ACTIVE RUN WITH NO VIEWERS. The game changes screens and state constantly; a host nobody is watching
        //    must not notice. (The fake game raises its screen event to whoever is subscribed: nobody should be.)
        rig.Runtime.Mode = "run";
        var beforeRun = rig.Snapshot();
        for (var i = 0; i < 25; i++) rig.Screens.Fire();
        rig.AssertQuiet("active run, no viewers", beforeRun, QuietWindow);

        // 4. A 0 -> 1 -> 0 VIEWER CYCLE. While the viewers are connected the doubles MUST count (a contract that
        //    cannot see work is vacuous); once they are gone the host returns to exactly nothing.
        await using (var coordination = await rig.ConnectViewerAsync(watch: false, staticBackground: true))
        {
            Expect(rig.AccessSubscriptions == 0 && rig.AccessReads == 0 && rig.AccessSchedules == 0,
                "coordination-only connection never starts access monitoring");
            for (var i = 0; i < 10; i++) rig.Screens.Fire();
            Expect(rig.AccessSubscriptions == 0 && rig.AccessReads == 0 && rig.AccessSchedules == 0,
                "coordination-only screen events schedule no access work");
        }
        await using (var picker = await rig.ConnectViewerAsync(watch: false, staticBackground: true))
        await using (var streaming = await rig.ConnectViewerAsync(watch: true, staticBackground: false))
        {
            Expect(await rig.WaitAsync(() => CouchCoopRosterObserver.LiveCount >= 1 && CouchCoopRosterSignals.ListenerCount >= 1),
                "a picker-parked viewer keeps the roster observer alive (it is demand, so the tripwire allows it)");
            Expect(await rig.WaitAsync(() => rig.Runtime.SceneLive >= 1 && rig.Runtime.HintLive >= 1),
                "a streaming viewer starts the scene producer and the hint collector");
            Expect(await rig.WaitAsync(() => rig.Screens.Live >= 2),
                "the hosting tracker and the static-background probe both subscribe to the screen event while a viewer is served");
            Expect(await rig.WaitAsync(() => rig.MainThread.Dispatches >= 1), "the tracker's first evaluation is a main-thread dispatch");
            Expect(ZeroClientGuard.Violations == 0, "all of that work was demanded, so the tripwire says nothing");
            Expect(rig.Server.IsHostingSupervisionActive, "hosting supervision runs while a viewer is served");
            rig.Screens.AccessAllowed = false;
            rig.Screens.Fire();
            Expect(await rig.WaitAsync(() => rig.Runtime.SceneLive == 0 && rig.Runtime.HintLive == 0),
                "revoking host access parks scene and hint producers while browsers remain connected");
            Expect(rig.Screens.Live >= 1 && rig.AccessLive == 1, "the access observer stays subscribed while the host menu is blocked");
            Expect(rig.Runtime.InputCancellations >= 1, "revocation reaches the runtime input cancellation port");
            rig.Screens.AccessAllowed = true;
            rig.Screens.Fire();
            Expect(await rig.WaitAsync(() => rig.Runtime.SceneLive >= 1 && rig.Runtime.HintLive >= 1),
                "a permitted game signal resumes scene and hint producers without reconnecting");
        }

        Expect(await rig.WaitAsync(rig.IsFullyParked, timeoutMs: 15_000),
            $"every subscription is released after the last viewer leaves ({rig.Describe()})");
        rig.Clock.Advance(ZeroClientGuard.ReleaseGrace + TimeSpan.FromSeconds(1));
        Expect(await rig.QuiesceAsync(),
            "every timer the viewers caused is gone within seconds of the last viewer leaving");
        rig.AssertQuiet("after a 0-1-0 viewer cycle", rig.Snapshot(), QuietWindow);
        Expect(!rig.Server.IsHostingSupervisionActive, "hosting supervision stops with the last viewer");
        Expect(rig.AccessLive == 0 && rig.AccessSubscriptions == rig.AccessDisposals,
            "last watcher releases every access subscription");
        var accessReadsAfterWatchers = rig.AccessReads;
        var accessSchedulesAfterWatchers = rig.AccessSchedules;

        // 5. A SEAT DETACHES MID-RUN. Its process stays owned, and supervising it is the one thing the dormancy rule
        //    lets a client-less host keep doing: the tracker listens to the screen event and ticks once a second.
        //    Still no game state, no scene, no hints, and the tripwire agrees it is demanded.
        var beforeSeat = rig.Snapshot();
        rig.Server.ReportOwnedSeatDemand(1, generation: 1);
        Expect(rig.Server.IsHostingSupervisionActive, "an owned seat keeps hosting supervision alive with no viewer");
        rig.AssertQuiet(
            "seat detached mid-run",
            beforeSeat,
            TimeSpan.FromMilliseconds(2500),
            allowedScreenSubscribes: 1,
            allowedDispatches: 3,
            allowedTimers: 1);
        Expect(rig.Screens.Live == 1, "exactly one screen subscription, the tracker's, supervises the detached seat");
        Expect(rig.AccessLive == 0 && rig.AccessReads == accessReadsAfterWatchers && rig.AccessSchedules == accessSchedulesAfterWatchers,
            "owned seat supervision does not retain host access monitoring");
        rig.Server.ReportOwnedSeatDemand(0, generation: 2);
        Expect(await rig.WaitAsync(rig.IsFullyParked), "reaping the seat releases supervision");
        rig.Clock.Advance(ZeroClientGuard.ReleaseGrace + TimeSpan.FromSeconds(1));
        Expect(await rig.QuiesceAsync(), "supervision leaves no timer behind once its last seat is reaped");
        rig.AssertQuiet("seat reaped", rig.Snapshot(), QuietWindow);

        Expect(rig.TripwireLines.Count == 0,
            $"the tripwire stayed silent through every phase (got: {string.Join(" | ", rig.TripwireLines)})");
        Console.WriteLine("  whole-host phases: ok");
    }

    // ---- the test must bite ------------------------------------------------------------------------------

    // One rogue per registered entry point. A new entry with no driver fails here, which is the point: the contract
    // must be able to see it before anyone relies on it.
    private static async Task EveryEntryPointHasARogueThatFailsTheContractAsync(string root)
    {
        // The caller the tripwire must name: the rogue's class for a runtime port (read from the stack), the rogue's
        // method for a CouchCoop front (taken from the compiler along with the file name).
        var drivers = new Dictionary<ZeroClientEntry, (Func<Rig, IDisposable> Drive, string Caller)>
        {
            [ZeroClientEntries.SceneSubscribe] = (rig => new RogueSceneSubscriber(rig.Host), "RogueSceneSubscriber.ctor"),
            [ZeroClientEntries.AnimationHintSubscribe] = (rig => new RogueHintSubscriber(rig.Host), "RogueHintSubscriber.ctor"),
            [ZeroClientEntries.MultiplayerConnectionRead] = (rig => new RogueConnectionReader(rig.Host), "RogueConnectionReader.ctor"),
            [ZeroClientEntries.MultiplayerConnectionSubscribe] = (rig => new RogueConnectionSubscriber(rig.Host), "RogueConnectionSubscriber.ctor"),
            [ZeroClientEntries.ScreenSubscribe] = (_ => new RogueScreenWatcher(), "ZeroClientContractTests.Start"),
            [ZeroClientEntries.ScreenRead] = (_ => new RogueScreenPoller(), "ZeroClientContractTests.Poll"),
            [ZeroClientEntries.MainThreadDispatch] = (_ => new RogueMainThreadWaker(), "ZeroClientContractTests.Wake"),
            [ZeroClientEntries.HostFactsRead] = (_ => new RogueHostFactsReader(), "ZeroClientContractTests.Read"),
            [ZeroClientEntries.RosterSubscribe] = (_ => new RogueRosterSubscriber(), "ZeroClientContractTests.SubscribeRoster"),
            [ZeroClientEntries.GrcAudioModuleLoad] = (_ => new RogueGrcModule(), "ZeroClientContractTests.LoadGrcAudio"),
            [ZeroClientEntries.GrcAudioObserve] = (_ => new RogueGrcObserve(), "ZeroClientContractTests.ObserveGrcAudio"),
            [ZeroClientEntries.AudioTakeRendererStart] = (_ => new RogueAudioTakeRenderer(), "ZeroClientContractTests.StartAudioTake"),
            [ZeroClientEntries.AudioStreamRendererStart] = (_ => new RogueAudioStreamRenderer(), "ZeroClientContractTests.StartAudioStream"),
            [ZeroClientEntries.AudioLaneSubscribe] = (_ => new RogueAudioSubscriber(), "ZeroClientContractTests.SubscribeAudio"),
        };

        foreach (var entry in ZeroClientEntries.All)
        {
            Expect(drivers.ContainsKey(entry),
                $"entry point '{entry.Name}' has a rogue driver, so the contract test can see it");
        }

        foreach (var (entry, (drive, caller)) in drivers)
        {
            await using var rig = await Rig.StartAsync(root, compose: drive);
            var failure = Record(() => rig.AssertQuiet("rogue " + entry.Name, baseline: default, window: null));
            Expect(failure is ZeroClientContractViolation,
                $"the whole-host contract rejects a rogue '{entry.Name}' (got: {failure?.GetType().Name ?? "no failure"})");
            Expect(entry.Hits >= 1, $"the tripwire counted the rogue '{entry.Name}' (hits={entry.Hits})");
            Expect(rig.TripwireLines.Any(line => line.StartsWith($"[idle-work] {caller} {entry.Name}", StringComparison.Ordinal)),
                $"the tripwire names the rogue's caller for '{entry.Name}' (lines: {string.Join(" | ", rig.TripwireLines)})");
        }

        // The roster read shares the host-facts entry with the gate read, so the table above (one driver per entry) cannot
        // hold a second rogue for it. It gets its own: a poller of the roster through the front must fail the contract too.
        await using (var rig = await Rig.StartAsync(root, compose: _ => new RogueRosterReader()))
        {
            var failure = Record(() => rig.AssertQuiet("rogue roster read", baseline: default, window: null));
            Expect(failure is ZeroClientContractViolation,
                $"the whole-host contract rejects a rogue roster read (got: {failure?.GetType().Name ?? "no failure"})");
            Expect(ZeroClientEntries.HostFactsRead.Hits >= 1, "the tripwire counted the rogue roster read as a host-facts read");
            Expect(rig.TripwireLines.Any(line => line.StartsWith("[idle-work] ZeroClientContractTests.Read host-facts.read", StringComparison.Ordinal)),
                $"the tripwire names the rogue roster reader (lines: {string.Join(" | ", rig.TripwireLines)})");
        }

        Console.WriteLine("  every entry point has a rogue that fails the contract: ok");
    }

    // The exact regression that shipped: a component built at init that subscribes to state and stays subscribed.
    private static async Task RogueAlwaysOnSubscriberFailsTheWholeHostContractAsync(string root)
    {
        await using var rig = await Rig.StartAsync(root, compose: r => new RogueSceneSubscriber(r.Host));
        var failure = Record(() => rig.AssertQuiet("startup", baseline: default, window: null));
        Expect(failure is ZeroClientContractViolation violation
                && violation.Message.Contains("scene subscriptions", StringComparison.Ordinal),
            $"an always-on scene subscriber built at init fails the startup phase (got: {failure?.Message})");
        Expect(rig.TripwireLines.Any(line => line.StartsWith("[idle-work] RogueSceneSubscriber.ctor scene.subscribe", StringComparison.Ordinal)),
            $"the tripwire names it: {string.Join(" | ", rig.TripwireLines)}");
        Console.WriteLine("  always-on subscriber is rejected: ok");
    }

    // A polling timer is invisible to a subscription counter; the worker-thread census is what catches it.
    private static async Task RogueTimerFailsTheWholeHostContractAsync(string root)
    {
        await using var rig = await Rig.StartAsync(root, compose: r => new RogueHostFactsPoller());
        var failure = Record(() => rig.AssertQuiet("menu, observed", baseline: rig.Snapshot(), window: QuietWindow));
        Expect(failure is ZeroClientContractViolation,
            $"a recurring poll fails the observed window (got: {failure?.Message ?? "no failure"})");
        Expect(failure!.Message.Contains("tripwire violations", StringComparison.Ordinal),
            $"the failure says what leaked: {failure.Message}");
        Expect(failure.Message.Contains("active timers", StringComparison.Ordinal),
            $"a polling timer is caught by the exact timer census, not only by what it read: {failure.Message}");
        Console.WriteLine("  recurring poll is rejected: ok");
    }

    private static Exception? Record(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    // ---- rogue components: each one is "somebody added this without demand" -------------------------------

    private sealed class RogueHostFactsPoller : IDisposable
    {
        private readonly Timer _timer;
        public RogueHostFactsPoller()
            => _timer = new Timer(_ => CouchCoopGameFacts.ReadRoster(), null, TimeSpan.Zero, TimeSpan.FromMilliseconds(100));
        public void Dispose() => _timer.Dispose();
    }

    private sealed class RogueSceneSubscriber : IDisposable
    {
        private readonly IDisposable _subscription;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public RogueSceneSubscriber(CouchCoopRuntimeHost runtime)
            => _subscription = runtime.SubscribeRuntimeSceneDelta(new RuntimeSceneSubscriptionRequest(), _ => { });

        public void Dispose() => _subscription.Dispose();
    }

    private sealed class RogueHintSubscriber : IDisposable
    {
        private readonly IDisposable _subscription;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public RogueHintSubscriber(CouchCoopRuntimeHost runtime)
            => _subscription = runtime.SubscribeAnimationHints(new AnimationHintSubscriptionRequest(BufferCapacity: 8), _ => { });

        public void Dispose() => _subscription.Dispose();
    }

    private sealed class RogueConnectionReader : IDisposable
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public RogueConnectionReader(CouchCoopRuntimeHost runtime) => _ = runtime.GetCurrentMultiplayerConnection();

        public void Dispose() { }
    }

    private sealed class RogueConnectionSubscriber : IDisposable
    {
        private readonly IDisposable _subscription;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public RogueConnectionSubscriber(CouchCoopRuntimeHost runtime)
            => _subscription = runtime.SubscribeMultiplayerConnection(_ => { });

        public void Dispose() => _subscription.Dispose();
    }

    // The next tracker: subscribes to the game's screen event through the CouchCoop front, from its own method.
    private sealed class RogueScreenWatcher : IDisposable
    {
        private readonly IDisposable? _subscription;

        public RogueScreenWatcher() => _subscription = Start();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IDisposable? Start() => GameScreenContext.SubscribeUpdated(() => { });

        public void Dispose() => _subscription?.Dispose();
    }

    private sealed class RogueScreenPoller : IDisposable
    {
        public RogueScreenPoller() => Poll();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Poll() => GameScreenContext.GetCurrent();

        public void Dispose() { }
    }

    // The next poller of the game's run and lobby facts: reads them through the CouchCoop front from its own method.
    private sealed class RogueHostFactsReader : IDisposable
    {
        public RogueHostFactsReader() => Read();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Read() => CouchCoopGameFacts.ReadGates(currentScreen: null);

        public void Dispose() { }
    }

    // The next roster listener: subscribes to the roster signals through the observer's factory, from its own method.
    private sealed class RogueRosterSubscriber : IDisposable
    {
        private readonly IDisposable _subscription;

        public RogueRosterSubscriber() => _subscription = SubscribeRoster();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IDisposable SubscribeRoster() => CouchCoopRosterObserver.Subscribe(_ => { });

        public void Dispose() => _subscription.Dispose();
    }

    private static void LoadGrcAudio() => ZeroClientGuard.Enter(ZeroClientEntries.GrcAudioModuleLoad);
    private static void ObserveGrcAudio() => ZeroClientGuard.Enter(ZeroClientEntries.GrcAudioObserve);
    private sealed class RogueGrcModule : IDisposable
    {
        internal RogueGrcModule() => LoadGrcAudio();
        public void Dispose() { }
    }
    private sealed class RogueGrcObserve : IDisposable
    {
        internal RogueGrcObserve() => ObserveGrcAudio();
        public void Dispose() { }
    }

    private sealed class RogueAudioTakeRenderer : IDisposable
    {
        public RogueAudioTakeRenderer() => StartAudioTake();
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void StartAudioTake() => ZeroClientGuard.Enter(ZeroClientEntries.AudioTakeRendererStart);
        public void Dispose() { }
    }

    private sealed class RogueAudioStreamRenderer : IDisposable
    {
        public RogueAudioStreamRenderer() => StartAudioStream();
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void StartAudioStream() => ZeroClientGuard.Enter(ZeroClientEntries.AudioStreamRendererStart);
        public void Dispose() { }
    }

    private sealed class RogueAudioSubscriber : IDisposable
    {
        public RogueAudioSubscriber() => SubscribeAudio();
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SubscribeAudio() => ZeroClientGuard.Enter(ZeroClientEntries.AudioLaneSubscribe);
        public void Dispose() { }
    }

    // The next poller of the lobby and run roster: reads it through the CouchCoop front from its own method.
    private sealed class RogueRosterReader : IDisposable
    {
        public RogueRosterReader() => Read();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Read() => CouchCoopGameFacts.ReadRoster();

        public void Dispose() { }
    }

    private sealed class RogueMainThreadWaker : IDisposable
    {
        public RogueMainThreadWaker() => Wake();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Wake() => GameMainThread.Invoke(() => true);

        public void Dispose() { }
    }

    // ---- the composed host --------------------------------------------------------------------------------

    /// <summary>What a phase is allowed to have done, and the readings it is compared against.</summary>
    private readonly record struct Counters(
        long SceneSubscribes,
        long HintSubscribes,
        long ConnectionUses,
        long ScreenSubscribes,
        long ScreenReads,
        long Dispatches,
        long Violations,
        long Timers,
        long PoolItems,
        long RosterObservers);

    private sealed class ZeroClientContractViolation(string message) : Exception(message);

    private sealed class FakeClock
    {
        private long _now = 1_000_000;

        public long Now => Interlocked.Read(ref _now);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _now, (long)by.TotalMilliseconds);
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly List<string> _tripwire = [];
        private IDisposable? _rogue;

        private Rig(
            CountingRuntime runtime, FakeScreens screens, FakeMainThread mainThread, FakeClock clock,
            CouchCoopRuntimeHost host, CouchCoopHostUiServices services)
        {
            Runtime = runtime;
            Screens = screens;
            MainThread = mainThread;
            Clock = clock;
            Host = host;
            Services = services;
        }

        public int AccessSubscriptions;
        public int AccessDisposals;
        public int AccessReads;
        public int AccessSchedules;
        public int AccessLive => AccessSubscriptions - AccessDisposals;
        public CountingRuntime Runtime { get; }
        public FakeScreens Screens { get; }
        public FakeMainThread MainThread { get; }
        public FakeClock Clock { get; }
        public CouchCoopRuntimeHost Host { get; }
        public CouchCoopHostUiServices Services { get; }
        public Uri BaseUri { get; private set; } = new("http://127.0.0.1/");

        /// <summary>Managed timers alive before the composed host existed: other suites' leftovers are not the host's.</summary>
        public long BaselineTimers { get; private set; }

        /// <summary>Roster observers ever started before the composed host existed: other suites' leftovers are not the host's.</summary>
        public long BaselineRosterStarted { get; private set; }
        public IReadOnlyList<string> TripwireLines => _tripwire;

        public HotReloadableBrowserServerHost Server
            => (HotReloadableBrowserServerHost)(Services.HotServerHost
                ?? throw new InvalidOperationException("The composed host has no browser server."));

        /// <param name="compose">A component "built at mod init", constructed after the services exist and before they start.</param>
        public static async Task<Rig> StartAsync(string root, Func<Rig, IDisposable>? compose = null)
        {
            var clock = new FakeClock();
            var runtime = new CountingRuntime();
            var screens = new FakeScreens();
            var mainThread = new FakeMainThread();
            var host = new CouchCoopRuntimeHost(
                new CouchCoopRuntimeDependencies(
                    runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime,
                    Lifetime: null, MultiplayerConnection: runtime),
                _ => { });
            var services = new CouchCoopHostUiServices(
                host, root, IPAddress.Loopback, TestPorts.ReserveEphemeralPort(), _ => { }, deferDiscoveryServices: true);

            var rig = new Rig(runtime, screens, mainThread, clock, host, services)
            {
                BaselineTimers = Timer.ActiveCount,
                BaselineRosterStarted = CouchCoopRosterObserver.StartedCount,
            };
            ZeroClientGuard.ResetForTests(armed: true);
            ZeroClientGuard.Clock = () => clock.Now;
            ZeroClientGuard.LogSink = line => { lock (rig._tripwire) rig._tripwire.Add(line); };
            GameScreenContext.Source = screens;
            GameMainThread.Source = mainThread;
            HostBrowserAccessMonitor.SourceFactoryOverride = () => new HostBrowserAccessMonitor.Source(
                Subscribe: callback =>
                {
                    Interlocked.Increment(ref rig.AccessSubscriptions);
                    var subscription = GameScreenContext.SubscribeUpdated(callback);
                    return new Release(() =>
                    {
                        subscription?.Dispose();
                        Interlocked.Increment(ref rig.AccessDisposals);
                    });
                },
                ReadFacts: () =>
                {
                    Interlocked.Increment(ref rig.AccessReads);
                    _ = GameScreenContext.GetCurrent();
                    return new HostBrowserAccessFacts(new GateFacts(true, null, NetTypeNames.Host),
                        true, false, !(runtime.Mode == "run" && screens.AccessAllowed));
                },
                Schedule: (callback, onDropped) =>
                {
                    Interlocked.Increment(ref rig.AccessSchedules);
                    GameNextFrame.Schedule(callback, onDropped);
                },
                ReadMode: () => CouchPlayMode.Off);

            try
            {
                if (compose is not null)
                {
                    rig._rogue = compose(rig);
                }

                var snapshot = await services.StartAsync();
                rig.BaseUri = snapshot.ListenerBaseUri
                    ?? throw new InvalidOperationException("The composed host did not bind a listener.");
                return rig;
            }
            catch
            {
                // The process-wide seams are already swapped; a failed start puts them back and stops the services.
                try { await rig.DisposeAsync(); } catch { /* the start failure is the one to report */ }
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            _rogue?.Dispose();
            await Services.DisposeAsync();
            HostBrowserAccessMonitor.SourceFactoryOverride = null;
            GameScreenContext.Source = SpirectlGameScreenSource.Instance;
            GameMainThread.Source = SpirectlGameMainThread.Instance;
            ZeroClientGuard.ResetForTests();
        }

        public Counters Snapshot() => new(
            Runtime.SceneSubscribes,
            Runtime.HintSubscribes,
            Runtime.ConnectionUses,
            Screens.Subscribes,
            Screens.Reads,
            MainThread.Dispatches,
            ZeroClientGuard.Violations,
            Timer.ActiveCount,
            ThreadPool.CompletedWorkItemCount,
            CouchCoopRosterObserver.StartedCount);

        public bool IsFullyParked()
            => Runtime.SceneLive == 0 && Runtime.HintLive == 0
               && Screens.Live == 0 && !Server.IsHostingSupervisionActive
               && CouchCoopRosterObserver.LiveCount == 0 && CouchCoopRosterSignals.ListenerCount == 0;

        public string Describe()
            => $"sceneLive={Runtime.SceneLive} hintLive={Runtime.HintLive} "
               + $"screenLive={Screens.Live} supervision={Server.IsHostingSupervisionActive} "
               + $"rosterObservers={CouchCoopRosterObserver.LiveCount} rosterListeners={CouchCoopRosterSignals.ListenerCount}";

        /// <summary>
        /// THE CONTRACT. Everything since <paramref name="baseline"/> (or since construction, for the default) must be
        /// nothing, apart from what the caller names. With a <paramref name="window"/> it also sits quietly for that long
        /// and counts worker-pool work: a timer or a polling loop of any kind shows up there even when it is not
        /// behind one of the seams.
        /// </summary>
        public void AssertQuiet(
            string phase,
            Counters baseline,
            TimeSpan? window,
            long allowedScreenSubscribes = 0,
            long allowedDispatches = 0,
            long allowedTimers = 0,
            long allowedRosterListeners = 0)
        {
            if (window is { } observe)
            {
                Settle();
                baseline = baseline == default ? Snapshot() : baseline with { PoolItems = ThreadPool.CompletedWorkItemCount };
                Thread.Sleep(observe);
            }
            else if (baseline == default)
            {
                baseline = new Counters(0, 0, 0, 0, 0, 0, 0, BaselineTimers, ThreadPool.CompletedWorkItemCount, BaselineRosterStarted);
            }

            var now = Snapshot();
            var problems = new List<string>();
            void Check(string what, long delta, long allowed = 0)
            {
                if (delta > allowed) problems.Add($"{delta} {what}" + (allowed > 0 ? $" (allowed {allowed})" : string.Empty));
            }

            Check("scene subscriptions", now.SceneSubscribes - baseline.SceneSubscribes);
            Check("animation-hint subscriptions", now.HintSubscribes - baseline.HintSubscribes);
            Check("multiplayer-connection uses", now.ConnectionUses - baseline.ConnectionUses);
            Check("screen-event subscriptions", now.ScreenSubscribes - baseline.ScreenSubscribes, allowedScreenSubscribes);
            Check("screen reads", now.ScreenReads - baseline.ScreenReads);
            Check("roster observers", now.RosterObservers - baseline.RosterObservers);
            Check("roster signal listeners", CouchCoopRosterSignals.ListenerCount, allowedRosterListeners);
            Check("main-thread dispatches", now.Dispatches - baseline.Dispatches, allowedDispatches);
            Check("tripwire violations", now.Violations - baseline.Violations);
            // EXACT for every managed timer (System.Threading.Timer, Task.Delay, CancelAfter, PeriodicTimer all sit on
            // the same queue): a recurring timer is one that is still there when nothing is asked of the host.
            // It is a LEVEL, not a delta: measured against what was alive before the host existed, so a timer created
            // before this phase began still counts against it.
            Check("active timers", now.Timers - BaselineTimers, allowedTimers);
            if (window is not null)
            {
                // The worker-pool census is deliberately coarse. Teardown and the runtime itself leave a few stray
                // items behind (measured: up to 3, decaying), so this only catches what timers cannot: a hot loop.
                Check("worker-pool work items (a hot loop is running)", now.PoolItems - baseline.PoolItems, HotLoopItems);
            }

            if (problems.Count > 0)
            {
                throw new ZeroClientContractViolation($"[{phase}] the host did work nobody asked for: {string.Join("; ", problems)}");
            }
        }

        // Let queued completions from the previous step drain, so the census measures steady state.
        private static void Settle()
        {
            var deadline = Environment.TickCount64 + 3000;
            while (ThreadPool.PendingWorkItemCount > 0 && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(20);
            }

            Thread.Sleep(400);
        }

        /// <summary>
        /// Waits for the host to give back every timer it took. Teardown (a socket's close handshake, a registry row's
        /// bookkeeping) needs a moment after the last subscription is released, so the observed window that follows
        /// a release starts here.
        /// </summary>
        public async Task<bool> QuiesceAsync(long allowedTimers = 0, int timeoutMs = 15_000)
        {
            var settled = await WaitAsync(() => Timer.ActiveCount - BaselineTimers <= allowedTimers, timeoutMs);
            await Task.Delay(300);
            return settled;
        }

        public async Task<bool> WaitAsync(Func<bool> condition, int timeoutMs = 10_000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                if (condition()) return true;
                await Task.Delay(25);
            }

            return condition();
        }

        public async Task<Viewer> ConnectViewerAsync(bool watch, bool staticBackground)
        {
            var viewer = await Viewer.ConnectAsync(
                BaseUri.Port,
                $"watch={(watch ? 1 : 0)}&staticBg={(staticBackground ? 1 : 0)}&cardFlight=1&handTween=1&trailDrive=0");
            Expect(viewer.FirstMessage.Contains("\"session\"", StringComparison.Ordinal),
                "a viewer's first frame is its session envelope");
            return viewer;
        }
    }

    /// <summary>
    /// A browser, as far as the host can tell: a raw TCP socket speaking just enough of RFC 6455 to open /ws, read
    /// the session envelope and close. Not <c>ClientWebSocket</c> on purpose: its connection pool keeps timers of its
    /// own in THIS process, which the worker-pool census would then blame on the host.
    /// </summary>
    private sealed class Viewer : IAsyncDisposable
    {
        private readonly TcpClient _tcp;
        private readonly NetworkStream _stream;

        private Viewer(TcpClient tcp, string firstMessage)
        {
            _tcp = tcp;
            _stream = tcp.GetStream();
            FirstMessage = firstMessage;
        }

        public string FirstMessage { get; }

        public static async Task<Viewer> ConnectAsync(int port, string query)
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            var stream = tcp.GetStream();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var key = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            var request = $"GET /ws?{query} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nUpgrade: websocket\r\n"
                + $"Connection: Upgrade\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request), timeout.Token);

            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one, timeout.Token) == 0) throw new IOException("the host closed the upgrade");
                head.Append((char)one[0]);
            }

            Expect(head.ToString().StartsWith("HTTP/1.1 101", StringComparison.Ordinal),
                $"the host upgraded /ws to a WebSocket (got: {head.ToString().Split('\n')[0].Trim()})");

            // Server frames are unmasked. Read one whole message, following continuation frames.
            var message = new MemoryStream();
            while (true)
            {
                var header = new byte[2];
                await ReadExactAsync(stream, header, timeout.Token);
                var fin = (header[0] & 0x80) != 0;
                long length = header[1] & 0x7F;
                if (length == 126)
                {
                    var ext = new byte[2];
                    await ReadExactAsync(stream, ext, timeout.Token);
                    length = (ext[0] << 8) | ext[1];
                }
                else if (length == 127)
                {
                    var ext = new byte[8];
                    await ReadExactAsync(stream, ext, timeout.Token);
                    length = 0;
                    foreach (var part in ext) length = (length << 8) | part;
                }

                var payload = new byte[length];
                await ReadExactAsync(stream, payload, timeout.Token);
                message.Write(payload);
                if (fin) break;
            }

            return new Viewer(tcp, Encoding.UTF8.GetString(message.ToArray()));
        }

        private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read), token);
                if (n == 0) throw new IOException("the host closed the socket mid-frame");
                read += n;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                // A masked close frame, status 1000: what a browser sends when its tab closes.
                var mask = System.Security.Cryptography.RandomNumberGenerator.GetBytes(4);
                var frame = new byte[] { 0x88, 0x82, mask[0], mask[1], mask[2], mask[3], (byte)(0x03 ^ mask[0]), (byte)(0xE8 ^ mask[1]) };
                await _stream.WriteAsync(frame);
            }
            catch (IOException)
            {
            }

            _tcp.Dispose();
        }
    }

    // ---- counting doubles ---------------------------------------------------------------------------------

    private sealed class FakeScreens : IGameScreenSource
    {
        private readonly object _gate = new();
        private readonly List<Action> _handlers = [];
        private long _subscribes;
        private long _reads;

        public bool AccessAllowed { get; set; } = true;
        public long Subscribes => Interlocked.Read(ref _subscribes);
        public long Reads => Interlocked.Read(ref _reads);
        public int Live { get { lock (_gate) return _handlers.Count; } }

        public IDisposable? SubscribeUpdated(Action handler)
        {
            Interlocked.Increment(ref _subscribes);
            lock (_gate) _handlers.Add(handler);
            return new Release(() => { lock (_gate) _handlers.Remove(handler); });
        }

        public object? Current
        {
            get
            {
                Interlocked.Increment(ref _reads);
                return null;
            }
        }

        public bool IsCurrent(object? node)
        {
            Interlocked.Increment(ref _reads);
            return false;
        }

        // The game raising "the screen on top may have changed" to whoever listens.
        public void Fire()
        {
            Action[] handlers;
            lock (_gate) handlers = [.. _handlers];
            foreach (var handler in handlers) handler();
        }
    }

    // Count every marshal and run managed runtime cleanup too. Engine reads remain behind their game-free seams.
    private sealed class FakeMainThread : IGameMainThread
    {
        private long _dispatches;

        public long Dispatches => Interlocked.Read(ref _dispatches);

        public T Invoke<T>(Func<T> action)
        {
            Interlocked.Increment(ref _dispatches);
            return action();
        }

        public Task<T> InvokeAsync<T>(Func<Task<T>> action)
        {
            Interlocked.Increment(ref _dispatches);
            return action();
        }
    }

    private sealed class Release(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    /// <summary>
    /// Every port of the runtime host, all supported, counting each use of a state or scene entry. Live counts fall
    /// when the subscription is disposed, which is how "released" is observed.
    /// </summary>
    private sealed class CountingRuntime : IRuntimeCapabilitySource, IRuntimeAssetSource,
        IAnimationHintSource, IRuntimeSceneDeltaSource, IGameModelSource, ISpineCatalogSource, ISpineGeoClipBaker,
        ISemanticActionSource, IInjectedInputControlSource, IRuntimeSceneWatchControlSource, IRuntimeMultiplayerConnectionSource
    {
        private long _sceneSubscribes;
        private long _hintSubscribes;
        private long _connectionUses;
        private int _sceneLive;
        private int _hintLive;

        private int _inputCancellations;
        public int InputCancellations => Volatile.Read(ref _inputCancellations);
        public void CancelInjectedInput() => Interlocked.Increment(ref _inputCancellations);

        public string Mode { get; set; } = "main-menu";
        public long SceneSubscribes => Interlocked.Read(ref _sceneSubscribes);
        public long HintSubscribes => Interlocked.Read(ref _hintSubscribes);
        public long ConnectionUses => Interlocked.Read(ref _connectionUses);
        public int SceneLive => Volatile.Read(ref _sceneLive);
        public int HintLive => Volatile.Read(ref _hintLive);

        public IRuntimeSceneWatchControls SceneWatchControls => Spirectl.Sts2.Live.Sts2RuntimeSceneWatchControls.Instance;
        public ISpirectlAssetProvider Assets { get; } = new EmptyAssets();

        public EmbeddableRuntimeCapabilities GetCapabilities()
            => new(
                "spirectl/v1", "test-game", "test-bridge", "embedded", RuntimeAttachmentState.Attached,
                DataSourceKind.Stub, Provisional: false,
                [
                    Supported(CouchCoopRuntimeHost.StateCapability),
                    Supported(CouchCoopRuntimeHost.GameModelsCapability),
                    Supported(CouchCoopRuntimeHost.SemanticActionsCapability),
                    Supported(CouchCoopRuntimeHost.AssetExtractionCapability),
                    Supported(CouchCoopRuntimeHost.LiveSts2HostCapability),
                    Supported(CouchCoopRuntimeHost.AnimationHintsCapability),
                    Supported(CouchCoopRuntimeHost.SpineCatalogCapability),
                    Supported(CouchCoopRuntimeHost.SceneCapability),
                ],
                []);

        private static EmbeddableRuntimeCapability Supported(string id)
            => new(id, id, Supported: true, Provisional: false, UnsupportedReason: null);

        public IDisposable SubscribeAnimationHints(
            AnimationHintSubscriptionRequest request, Action<TweenAnimationHint> onHint, Action<EmbeddableRuntimeError>? onError = null)
        {
            Interlocked.Increment(ref _hintSubscribes);
            Interlocked.Increment(ref _hintLive);
            return new Release(() => Interlocked.Decrement(ref _hintLive));
        }

        public async IAsyncEnumerable<TweenAnimationHint> WatchAnimationHintsAsync(
            AnimationHintSubscriptionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _hintSubscribes);
            await Task.CompletedTask;
            yield break;
        }

        public IDisposable SubscribeRuntimeSceneDelta(
            RuntimeSceneSubscriptionRequest request, Action<RuntimeSceneDelta> onDelta, Action<EmbeddableRuntimeError>? onError = null)
        {
            Interlocked.Increment(ref _sceneSubscribes);
            Interlocked.Increment(ref _sceneLive);
            return new Release(() => Interlocked.Decrement(ref _sceneLive));
        }

        public MultiplayerConnectionSnapshot? GetCurrentMultiplayerConnection()
        {
            Interlocked.Increment(ref _connectionUses);
            return null;
        }

        public IDisposable SubscribeMultiplayerConnection(Action<MultiplayerConnectionSnapshot> onEvent)
        {
            Interlocked.Increment(ref _connectionUses);
            return new Release(() => { });
        }

        public ModelCatalogOperationResult GetModels(ModelCatalogRequestSnapshot request) => throw new NotSupportedException();

        public SpineCatalogOperationResult GetSpineCatalog(SpineCatalogRequestSnapshot request) => throw new NotSupportedException();

        public SpineGeoClipBakeResultSnapshot BakeSpineGeoClip(SpineGeoClipBakeRequestSnapshot request) => throw new NotSupportedException();

        public EmbeddableAssetBatchResult GetPresentationAssets(PresentationAssetBatchRequest request) => new("ok", []);

        public EmbeddableActionResult ExecuteAction(EmbeddableActionRequest request) => throw new NotSupportedException();

        private sealed class EmptyAssets : ISpirectlAssetProvider
        {
            public EmbeddableAssetResult GetAsset(EmbeddableAssetRequest request)
                => new(false, null, new EmbeddableAssetError("missing-asset", "test"));

            public EmbeddableAssetBatchResult GetAssets(EmbeddableAssetBatchRequest request) => new("ok", []);
        }
    }

    private static void Expect(bool condition, string label)
    {
        if (!condition)
        {
            throw new Exception($"ZeroClientContractTests assertion failed: {label}");
        }
    }
}
