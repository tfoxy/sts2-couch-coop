using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

// Unit checks for HeadlessClientManager's slot bookkeeping: allocation, same-name reuse (the dedup that
// stops a reconnect duplicating a lobby player), Release teardown (immediate SIGKILL for slot reuse,
// returning the freed netId so the host can evict the now-dead ENet peer, or null on a no-op /
// shared-seat departure), and reaping of orphaned/dead headless processes whose Release never ran. A fake
// IHeadlessProcess + instant readiness probe keep these pure (no real game process, no HTTP server).
internal static class HeadlessClientManagerTests
{
    public static async Task RunAsync()
    {
        await AllocatesDistinctSlotsAndPorts();
        await SameNameReusesSlotWithoutSpawning();
        await SameNameReuseIsTrimAndCaseInsensitive();
        await SharedSessionSeatsPreserveNameAndReturn(originalFirst: true);
        await SharedSessionSeatsPreserveNameAndReturn(originalFirst: false);
        await RemovedClaimFindsRemainingDevice(maxSeats: 3);
        await RemovedClaimFindsRemainingDevice(maxSeats: 2);
        await RemovedClaimFindsLowestRemainingSeat();
        await RemovedClaimWithoutRemainingDevice(moved: false);
        await RemovedClaimWithoutRemainingDevice(moved: true);
        await ClaimSurvivesGraceUntilReclaimed();
        await ReapedClaimFindsRemainingDevice();
        await FailedStartClaimFindsRemainingDevice();
        await SharedSessionSeatMoveTransfersNameWhenAlone();
        await SeatInGraceKeepsNameWhenAnotherSeatIsPicked();
        await LegacySeatMoveTransfersName(firstInGrace: false, firstIsSession: false);
        await LegacySeatMoveTransfersName(firstInGrace: true, firstIsSession: false);
        await LegacySeatMoveTransfersName(firstInGrace: true, firstIsSession: true);
        await SharedSeatDisconnectsRetireBindingsBeforeArmingGrace();
        await ReleaseHardKillsFreesSlotAndReturnsFreedNetId();
        await ReleaseReturnsNullWhenNoSession();
        foreach (var firstSession in new[] { false, true })
        foreach (var secondSession in new[] { false, true })
            await LobbySeatIsFreeDuringHold(firstSession, secondSession);
        await FullLobbyReusesOldestHeldGame();
        await RepeatedLobbyRefreshReusesDuringGrace();
        await LobbyGraceExpiresAndEvictsOnlyItsOwnSeat();
        await RunStartingDuringLobbyGraceKeepsItsSeat();
        await LeavingHostOrDisposingCancelsLobbyGrace();
        await ReconnectDuringGraceExpiryPreservesTheSeat(reuseSession: false);
        await ReconnectDuringGraceExpiryPreservesTheSeat(reuseSession: true);
        await FailedLobbyEvictionBlocksSpawnUntilRetrySucceeds();
        await InFlightLobbyEvictionBlocksAConcurrentRefresh();
        await SameNameLegacyDevicesRetainBothBindings(firstLeaves: true);
        await SameNameLegacyDevicesRetainBothBindings(firstLeaves: false);
        await DeadOrphanIsReapedAndNameFreedOnNextEnsure();
        await SlotsAreCappedAtThree();
        await DisposeHardKillsAllLiveProcesses();
        await MarkDetachedKeepsProcessAliveUntilReap();
        await OwnedSeatDemandSurvivesDetachAndStopsOnReap();
        await FailedLaunchNeverCreatesOwnedSeatDemand();
        await DetachedSlotIsReusedLiveOnReconnect();
        await SlotBindingIsReportedBeforeTheLauncherRuns();
        await ReconnectReportsSlotBindingOnBothReuseBranches();
        await NameClaimSurvivesReleaseAndIsDroppedByReap();
        NetIdToSlotOnlyMapsRealSeats();
        NetIdToSlotFollowsTheLobbyCap();
        await RaisingTheLobbyCapOpensMoreSeats();
        await NetIdBoundJoinTakesTheSeatsSlotNotTheAllocatorsChoice();
        await NetIdBoundJoinReportsTheBindingAndReusesALiveInstance();
        await NetIdBoundJoinIsRefusedForANonSeatNetId();
        await SavedSeatAboveCapKeepsItsPortAndLeavesNewNamesCapped();
        await NetIdBoundJoinOnAnUnclaimedSeatObeysAllowNewSlot();
        await DescribeSeatsReportsClaimsAndLiveness();
        await ReapSeatKillsTheInstanceAndDropsTheClaim();
        await DescribeSeatsGivenTheCapIsSizedByItAndAsksNoProbe();
        await DescribeSeatsGivenTheCapNeverWaitsOnTheSeatCapProbe();
        await ReapSeatAsksTheLobbyNothingAndIgnoresAShrunkenCap();
        await CountLiveSeatProcessesCountsProcessesAndAsksTheLobbyNothing();
        await DescribeSeatsDoesNotHoldTheLockAcrossTheSeatCapProbe();
        await EnsureHeadlessDoesNotHoldTheLockAcrossTheSeatCapProbe();
        await NetIdBoundEnsureDoesNotHoldTheLockAcrossTheSeatCapProbe();
        WindowsBridgeEndpointUsesNamedPipe();
        UnixBridgeEndpointUsesSocket();
        SeatLaunchIsCommandLineFree();
        SeatWithoutIsolationIsGivenItsOwnLogFile();
        OnlyHostsWriteAndClearTheBrowserPortFile();
        SeatBuildMismatchExplainsAnUnisolatedHost();
        HostWatchdogIdentityRule();
        HostGoneStartsTheExitSequenceInsteadOfKilling();
        HostGoneWithoutASequenceKillsAtOnce();
        HostGoneWhenRequestExitThrows();
        TheWatchdogHardKillOutlastsTheSeatBackstop();
        await BeginHostExitSignalsEverySeatOnceAndKillsNone();
        await NoSeatIsSpawnedOnceTheHostIsExiting();
        SeatEnvironmentCarriesTheJoinContract();
        SeatIsToldTheSteamHostsNetId();
        SeatMemoryTuningIsSeparateFromTheJoinContract();
        SeatMemoryTuningFillsOnlyUnsetKeys();

        // What survives the retired host connectivity log: this suite used to assert the ORDERED sentences a
        // host read on the lobby panel for every seat lifecycle step. The panel and the ring are gone, so the
        // sentences are not a contract any more — but one of those tests was reading a REAL behaviour through
        // them, and it keeps its own observable.
        await ARespawnAfterADeadHandleLaunchesAFreshProcess();

        // The mid-run launch gate, and the seat-identity lookup the join handler judges a free-text name with.
        await AClaimedButDeadSeatIsNotRelaunchedMidRun();
        await TheSameClaimStillSpawnsOnALoadSavedRunLobby();
        await ALiveSeatIsStillReusedMidRun();
        await ANetIdBoundRespawnIsAlsoRefusedMidRun();
        await AClaimedNameResolvesToItsSeatNetId();
    }

    // A controllable fake process. RequestGracefulStop optionally "exits" the process (simulating a clean
    // SIGTERM-driven shutdown) so the manager doesn't escalate to a hard Kill.
    private sealed class FakeProcess : IHeadlessProcess
    {
        private readonly bool _gracefulStopExits;

        public FakeProcess(int slot, bool gracefulStopExits)
        {
            Slot = slot;
            _gracefulStopExits = gracefulStopExits;
        }

        public int Slot { get; }
        public bool Exited { get; private set; }
        public bool GracefulStopRequested { get; private set; }
        public int GracefulStopRequests { get; private set; }
        public bool HardKilled { get; private set; }
        public bool Disposed { get; private set; }

        public int Id => 10000 + Slot;
        public bool HasExited => Exited;
        public int ExitCode => 0;

        public void ForceExit() => Exited = true; // simulate an external crash / kill

        public bool RequestGracefulStop()
        {
            GracefulStopRequested = true;
            GracefulStopRequests++;
            if (!_gracefulStopExits) return false; // e.g. non-Unix: no graceful signal
            Exited = true;
            return true;
        }

        public void Kill() { HardKilled = true; Exited = true; }
        public void Dispose() => Disposed = true;
    }

    private sealed class Harness
    {
        public readonly List<FakeProcess> Spawned = [];
        // Ordered trace of manager side effects ("bind:<netId>:<name>", "launch:<slot>"), so a test can assert that
        // the name→netId binding is reported BEFORE the headless process is launched — the ordering the host
        // nameplate fix depends on.
        public readonly List<string> Events = [];
        public bool GracefulStopExits = true;
        public readonly HeadlessClientManager Manager;
        // The seat capacity the manager probes, standing in for the live lobby's player cap minus the host seat.
        // Mutable so a test can raise it the way a multiplayer limit mod does mid-session. NULLABLE because the
        // real probe reports null when there is no lobby to ask, which is a different answer from any number.
        public int? MaxSeats = 3;
        // What the manager's run-in-progress probe answers. Mutable so one harness can play out the sequence
        // that produced the defect: a seat allocated in the lobby, then the host starts the run, then the
        // browser comes back. FALSE is both the default and what the load-saved-run lobby reports, which is why
        // the rejoin flow that genuinely works stays open under this gate.
        public bool RunInProgress;
        // How many times the manager asked the lobby for its cap through the probe. The session envelope reads the cap
        // itself, once, with the roster, and hands it to DescribeSeats(cap), so this must not move for it.
        private int _probeCalls;
        public int ProbeCalls => Volatile.Read(ref _probeCalls);

        public Harness(int? maxSeats = 3, Action<int, long>? ownedSeatCountChanged = null)
        {
            // The host connectivity log is a process-global ring, so every harness starts from empty. (A
            // test that builds TWO harnesses therefore clears the first one's narration — none of the
            // narration tests below do that.)
            MaxSeats = maxSeats;
            Manager = new HeadlessClientManager(
                launcher: slot =>
                {
                    Events.Add($"launch:{slot}");
                    var p = new FakeProcess(slot, GracefulStopExits);
                    Spawned.Add(p);
                    return p;
                },
                // Instant "ready" so EnsureHeadlessAsync returns the port without a real HTTP poll.
                readinessProbe: (_, _) => Task.FromResult(true),
                maxSeatsProbe: () =>
                {
                    Interlocked.Increment(ref _probeCalls);
                    return MaxSeats;
                },
                runInProgressProbe: () => RunInProgress,
                ownedSeatCountChanged: ownedSeatCountChanged, registerProcessExit: false);
        }

        // Records the slot-bound callback into the same ordered trace as the launcher.
        public Action<ulong, string?> RecordBinding
            => (netId, name) => Events.Add($"bind:{netId}:{name}");
    }

    private static async Task AllocatesDistinctSlotsAndPorts()
    {
        var h = new Harness();
        var p1 = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        var p2 = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Bob", default);
        Assert(p1 == HeadlessClientManager.SlotToPort(2), "first join takes slot 2's port");
        Assert(p2 == HeadlessClientManager.SlotToPort(3), "second distinct join takes slot 3's port");
        Assert(h.Spawned.Count == 2, "two distinct names spawn two processes");
    }

    private static async Task SameNameReusesSlotWithoutSpawning()
    {
        var h = new Harness();
        var first = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        var second = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        Assert(first == second, "same-name rejoin reuses the same port");
        Assert(h.Spawned.Count == 1, "same-name rejoin does NOT spawn a second process (no duplicate lobby player)");
    }

    private static async Task SameNameReuseIsTrimAndCaseInsensitive()
    {
        var h = new Harness();
        var first = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        var second = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "  aNN ", default);
        Assert(first == second, "name dedup ignores case and surrounding whitespace");
        Assert(h.Spawned.Count == 1, "case/whitespace variant of a name reuses the slot");
    }

    private static async Task ReleaseHardKillsFreesSlotAndReturnsFreedNetId()
    {
        var h = new Harness();
        var session = Guid.NewGuid();
        await h.Manager.EnsureHeadlessAsync(session, "Ann", default);
        var proc = h.Spawned[0];

        var freed = h.Manager.Release(session);
        // The game ignores SIGTERM, so Release SIGKILLs immediately (no graceful grace) and returns the freed
        // netId so the caller can evict that now-dead peer from the host's ENet server.
        Assert(freed == HeadlessClientManager.SlotToNetId(2), "Release returns the freed netId when it kills the slot's process");
        Assert(proc.HardKilled, "Release hard-kills immediately (SIGTERM is ignored by the game, so no graceful wait)");
        Assert(!proc.GracefulStopRequested, "Release no longer attempts a graceful stop");
        Assert(proc.Disposed, "the process handle is disposed after teardown");

        // Slot 2 KEEPS Ann's name claim (netId 1002 reserved for her mid-run reconnect), so a DIFFERENT name
        // does NOT steal it while another slot is free — it takes slot 3 instead.
        var caraPort = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Cara", default);
        Assert(caraPort == HeadlessClientManager.SlotToPort(3), "a different name takes a free slot, not the reserved one");

        // Ann's reconnect re-spawns on the SAME slot 2 (same netId 1002) so the host's run-in-progress rejoin
        // accepts her, and a fresh process is launched (the old one was hard-killed on Release).
        var spawnedBefore = h.Spawned.Count;
        var annPort = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        Assert(annPort == HeadlessClientManager.SlotToPort(2), "the same name reconnects to its reserved slot (same netId)");
        Assert(h.Spawned.Count == spawnedBefore + 1, "the reconnect re-spawns a fresh headless on the reserved slot");
    }

    private static async Task ReleaseReturnsNullWhenNoSession()
    {
        var h = new Harness();
        // No headless was ever spawned for this session → nothing to kill, no netId freed.
        var freed = h.Manager.Release(Guid.NewGuid());
        Assert(freed is null, "Release returns null (no eviction) when the session has no headless instance");
        Assert(h.Spawned.Count == 0, "a Release with no matching session spawns/kills nothing");
    }

    private static async Task LobbySeatIsFreeDuringHold(bool firstSession, bool secondSession)
    {
        var time = new ReconnectClock();
        var children = new List<FakeProcess>();
        using var manager = new HeadlessClientManager(
            slot => { var child = new FakeProcess(slot, false); children.Add(child); return child; },
            (_, _) => Task.FromResult(true), sharedRelay: true, registerProcessExit: false,
            browserReconnectTime: time);
        var port = HeadlessClientManager.SlotToPort(2);
        async Task<int?> Join(Guid id, string name, bool session, ulong? seat = 1002)
        {
            if (session) manager.BeginSessionClaim(id);
            return await manager.EnsureHeadlessAsync(id, name, default, targetNetId: seat);
        }
        async Task Share(string name, string owner, bool session)
        {
            var id = Guid.NewGuid();
            Assert(await Join(id, name, session) == port && manager.CanReturnToSessionSeat(1002, owner)
                && !manager.HasNameClaim(name) && manager.DescribeSeats()[0].Devices == 2,
                "an explicit pick shares the occupied place without changing its owner");
            Drop(id);
        }
        void Drop(Guid id)
        {
            manager.EndSessionClaim(id);
            BrowserDisconnectSeat.Apply(manager, id, () => false, _ => { }, _ => { });
        }

        var first = Guid.NewGuid();
        Assert(await Join(first, "Alex", firstSession) == port, "Alex joins 1002");
        await Share("Bea", "Alex", secondSession);
        Drop(first);
        var byName = Guid.NewGuid();
        Assert(await Join(byName, "Alex", secondSession, null) == port, "Alex returns by name");
        Drop(byName);
        var byId = Guid.NewGuid();
        Assert(await Join(byId, "Alex", firstSession) == port, "Alex returns by id");
        Drop(byId);
        Assert(manager.SessionSeatFree(1002) && time.ActiveCount == 1, "the held game is immediately available");
        Assert(await Join(Guid.NewGuid(), "Bea", secondSession) == port && manager.NetIdForClaimedName("Bea") == 1002
            && !manager.HasNameClaim("Alex") && time.ActiveCount == 0, "Bea takes the held game and cancels its timer");
        time.Advance(HeadlessClientManager.BrowserReconnectGrace);
        time.Timers.Last().FireQueuedCallback();
        Assert(manager.Release(byId) is null && !children.Single().Exited && !manager.SessionSeatFree(1002),
            "no departed binding or queued timer can release the new owner's game");
        await Share("Alex", "Bea", firstSession);
        Assert(await Join(Guid.NewGuid(), "Alex", firstSession, null) == HeadlessClientManager.SlotToPort(3),
            "a name join gives Alex another place after the takeover");
    }

    private static async Task FullLobbyReusesOldestHeldGame()
    {
        var time = new ReconnectClock();
        var children = new List<FakeProcess>();
        using var manager = new HeadlessClientManager(
            slot => { var child = new FakeProcess(slot, false); children.Add(child); return child; },
            (_, _) => Task.FromResult(true), maxSeatsProbe: () => 3,
            browserReconnectTime: time, registerProcessExit: false);
        var ann = Guid.NewGuid();
        var alex = Guid.NewGuid();
        var annPort = await manager.EnsureHeadlessAsync(ann, "Ann", default);
        var alexPort = await manager.EnsureHeadlessAsync(alex, "Alex", default);
        BrowserDisconnectSeat.Apply(manager, ann, () => false, _ => { }, _ => { });
        BrowserDisconnectSeat.Apply(manager, alex, () => false, _ => { }, _ => { });
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Bea", default) == HeadlessClientManager.SlotToPort(4)
            && time.ActiveCount == 2, "a free slot comes before a held game");
        // Renew the lower slot's hold so neither slot order nor dictionary order picks the oldest.
        ann = Guid.NewGuid();
        Assert(await manager.EnsureHeadlessAsync(ann, "Ann", default) == annPort, "Ann returns in the full lobby");
        BrowserDisconnectSeat.Apply(manager, ann, () => false, _ => { }, _ => { });
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Cal", default) == alexPort && time.ActiveCount == 1
            && !manager.HasNameClaim("Alex") && manager.NetIdForClaimedName("Cal") == 1003,
            "a full lobby reuses the oldest hold even when its slot number is higher");
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Dan", default) == annPort && time.ActiveCount == 0,
            "a new name takes the remaining held game");
        time.Advance(HeadlessClientManager.BrowserReconnectGrace);
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Eve", default) is null
            && children.Count == 3 && children.All(p => !p.Exited), "connected devices keep all three games");
    }

    private static async Task RepeatedLobbyRefreshReusesDuringGrace()
    {
        var time = new ReconnectClock();
        var spawned = new List<FakeProcess>();
        var evicted = new List<ulong>();
        using var manager = new HeadlessClientManager(
            slot => { var child = new FakeProcess(slot, gracefulStopExits: false); spawned.Add(child); return child; },
            (_, _) => Task.FromResult(true), evictStalePeer: evicted.Add, browserReconnectTime: time, registerProcessExit: false);
        for (var refresh = 0; refresh < 3; refresh++)
        {
            var session = Guid.NewGuid();
            Assert(await manager.EnsureHeadlessAsync(session, "Ann", default) == HeadlessClientManager.SlotToPort(2),
                "each saved-lobby refresh reclaims Ann's seat");
            BrowserDisconnectSeat.Apply(manager, session, () => false, evicted.Add, _ => { });
            Assert(time.ActiveCount == 1 && manager.DescribeSeats().Single(seat => seat.NetId == 1002).Detached,
                "the disconnected lobby browser owns one bounded reconnect grace");
            time.Advance(HeadlessClientManager.BrowserReconnectGrace - TimeSpan.FromSeconds(1));
        }
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default) == HeadlessClientManager.SlotToPort(2),
            "the phone unlocks onto the original seat");
        Assert(spawned.Count == 1 && !spawned[0].HardKilled && evicted.Count == 0 && time.ActiveCount == 0,
            "repeated refreshes reuse one game without eviction, cold launch, or remaining deadline");
    }

    private static async Task LobbyGraceExpiresAndEvictsOnlyItsOwnSeat()
    {
        var time = new ReconnectClock();
        var children = new List<FakeProcess>();
        var evicted = new List<ulong>();
        using var manager = new HeadlessClientManager(
            slot => { var child = new FakeProcess(slot, false); children.Add(child); return child; },
            (_, _) => Task.FromResult(true), browserReconnectTime: time, registerProcessExit: false);
        var first = Guid.NewGuid();
        await manager.EnsureHeadlessAsync(first, "Ann", default);
        await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Bob", default);
        BrowserDisconnectSeat.Apply(manager, first, () => false, evicted.Add, _ => { });
        var oldTimer = time.Timers.Single();
        time.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromMilliseconds(1));
        Assert(!children[0].Exited && evicted.Count == 0, "a brief phone lock keeps the lobby game and peer alive");
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert(children[0].HardKilled && children[0].Disposed && !children[1].Exited
            && evicted.SequenceEqual(new[] { 1002UL }) && time.ActiveCount == 0,
            "expiry removes only the absent player's process and peer, exactly once");
        Assert(manager.HasNameClaim("Ann"), "expiry keeps reconnect identity for the next lobby join");

        var replacement = Guid.NewGuid();
        await manager.EnsureHeadlessAsync(replacement, "Ann", default);
        BrowserDisconnectSeat.Apply(manager, replacement, () => false, evicted.Add, _ => { });
        oldTimer.FireQueuedCallback();
        Assert(!children[2].Exited && time.ActiveCount == 1 && evicted.Count == 1,
            "a stale deadline cannot kill a replacement game on the same slot");
        time.Advance(HeadlessClientManager.BrowserReconnectGrace);
        Assert(children[2].HardKilled && evicted.Count == 2, "the replacement keeps its own bounded deadline");
    }

    private static async Task RunStartingDuringLobbyGraceKeepsItsSeat()
    {
        var time = new ReconnectClock();
        var run = false;
        var child = new FakeProcess(2, false);
        using var manager = new HeadlessClientManager(_ => child, (_, _) => Task.FromResult(true),
            runInProgressProbe: () => run, browserReconnectTime: time, registerProcessExit: false);
        var first = Guid.NewGuid();
        await manager.EnsureHeadlessAsync(first, "Ann", default);
        BrowserDisconnectSeat.Apply(manager, first, () => run,
            _ => throw new Exception("starting a run must not evict a retained seat"), _ => { });
        run = true;
        time.Advance(HeadlessClientManager.BrowserReconnectGrace + TimeSpan.FromHours(1));
        Assert(!child.Exited && time.ActiveCount == 0 && manager.DescribeSeats().Single(s => s.NetId == 1002).Detached,
            "a run begun during the lobby grace retains the seat until run end");
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default) == HeadlessClientManager.SlotToPort(2),
            "unlocking rejoins the existing game even though new seats cannot launch mid-run");
        Assert(manager.ReapDetachedSlots().Count == 0 && !child.Exited,
            "the reconnected run seat is no longer eligible for detached cleanup");
    }

    private static async Task LeavingHostOrDisposingCancelsLobbyGrace()
    {
        foreach (var dispose in new[] { false, true })
        {
            var time = new ReconnectClock();
            var children = new List<FakeProcess>();
            using var manager = new HeadlessClientManager(
                slot => { var child = new FakeProcess(slot, false); children.Add(child); return child; },
                (_, _) => Task.FromResult(true), browserReconnectTime: time, registerProcessExit: false);
            var first = Guid.NewGuid();
            await manager.EnsureHeadlessAsync(first, "Ann", default);
            BrowserDisconnectSeat.Apply(manager, first, () => false,
                _ => throw new Exception("a cancelled deadline must not evict another peer"), _ => { });
            var timer = time.Timers.Single();
            if (dispose) manager.Dispose();
            else Assert(manager.ReapDetachedSlots().SequenceEqual(new[] { 1002UL }),
                "leaving both run and lobby immediately reaps its retained seat");
            Assert(children[0].HardKilled && time.ActiveCount == 0,
                "host teardown frees the process and cancels the pending timer");
            timer.FireQueuedCallback();
            if (!dispose)
            {
                await manager.EnsureHeadlessAsync(first, "Ann", default);
                Assert(children.Count == 2, "menu cleanup removes the old session binding as well as its process");
            }
        }
    }

    private static async Task ReconnectDuringGraceExpiryPreservesTheSeat(bool reuseSession)
    {
        var time = new ReconnectClock();
        var child = new FakeProcess(2, false);
        using var manager = new HeadlessClientManager(_ => child, (_, _) => Task.FromResult(true),
            browserReconnectTime: time, registerProcessExit: false);
        using var expiryEntered = new ManualResetEventSlim();
        using var resumeExpiry = new ManualResetEventSlim();
        var probingExpiry = false;
        bool RunProbe()
        {
            if (probingExpiry)
            {
                expiryEntered.Set();
                if (!resumeExpiry.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("expiry probe blocked");
            }
            return false;
        }
        var first = Guid.NewGuid();
        await manager.EnsureHeadlessAsync(first, "Ann", default);
        BrowserDisconnectSeat.Apply(manager, first, RunProbe,
            _ => throw new Exception("the old disconnect must not evict a reconnected player"), _ => { });
        probingExpiry = true;
        var expiry = Task.Run(() => time.Advance(HeadlessClientManager.BrowserReconnectGrace));
        try
        {
            Assert(expiryEntered.Wait(TimeSpan.FromSeconds(2)), "deadline reached its run-presence check");
            Assert(await manager.EnsureHeadlessAsync(reuseSession ? first : Guid.NewGuid(), "Ann", default) == HeadlessClientManager.SlotToPort(2),
                "reconnect does not block behind the deadline's game-state read");
        }
        finally { resumeExpiry.Set(); await expiry; }
        Assert(!child.Exited && !manager.DescribeSeats().Single(s => s.NetId == 1002).Detached,
            "a deadline already in flight cannot retire the transferred seat");
    }

    internal sealed class ReconnectClock : TimeProvider
    {
        private TimeSpan _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now.Ticks;
        internal List<ManualTimer> Timers { get; } = [];
        internal int ActiveCount => Timers.Count(timer => !timer.Disposed && timer.Due is not null);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            Timers.Add(timer);
            return timer;
        }
        internal void Advance(TimeSpan elapsed)
        {
            _now += elapsed;
            foreach (var timer in Timers.ToArray())
            {
                if (timer.Disposed || timer.Due is not { } due || due > _now) continue;
                timer.Due = null;
                timer.FireQueuedCallback();
            }
        }
        internal sealed class ManualTimer(ReconnectClock clock, TimerCallback callback, object? state) : ITimer
        {
            internal TimeSpan? Due;
            internal bool Disposed;
            internal void FireQueuedCallback() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert(period == Timeout.InfiniteTimeSpan, "reconnect cleanup uses one deadline, never polling");
                if (Disposed) return false;
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                return true;
            }
            public void Dispose() { Disposed = true; Due = null; }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private static async Task FailedLobbyEvictionBlocksSpawnUntilRetrySucceeds()
    {
        var spawned = new List<FakeProcess>();
        var allowEviction = false;
        var evictions = 0;
        void Evict(ulong netId)
        {
            Assert(netId == HeadlessClientManager.SlotToNetId(2), "retry targets the held peer");
            evictions++;
            if (!allowEviction) throw new InvalidOperationException("host service unavailable");
        }
        using var manager = new HeadlessClientManager(
            slot => { var child = new FakeProcess(slot, gracefulStopExits: false); spawned.Add(child); return child; },
            (_, _) => Task.FromResult(true), evictStalePeer: Evict, registerProcessExit: false);
        var first = Guid.NewGuid();
        Assert(await manager.EnsureHeadlessAsync(first, "Ann", default) == HeadlessClientManager.SlotToPort(2),
            "initial join starts Ann's seat");
        BrowserDisconnectSeat.ApplyAfterGrace(manager, first, () => false, Evict, _ => { });
        Assert(spawned[0].HardKilled, "browser disconnect terminates the old child even when eviction fails");

        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default) is null,
            "a failed peer cleanup refuses the same-seat retry");
        Assert(spawned.Count == 1 && manager.HasNameClaim("Ann"),
            "the refused retry launches no duplicate child and preserves Ann's seat claim");

        allowEviction = true;
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default) == HeadlessClientManager.SlotToPort(2),
            "the next join retries eviction and reopens Ann's seat");
        Assert(spawned.Count == 2 && evictions >= 3, "exactly one replacement child is launched after cleanup succeeds");
    }

    private static async Task InFlightLobbyEvictionBlocksAConcurrentRefresh()
    {
        var spawned = 0;
        var evictions = 0;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        void Evict(ulong _)
        {
            Interlocked.Increment(ref evictions);
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("eviction did not resume");
        }
        using var manager = new HeadlessClientManager(
            slot => { Interlocked.Increment(ref spawned); return new FakeProcess(slot, gracefulStopExits: false); },
            (_, _) => Task.FromResult(true), evictStalePeer: Evict, registerProcessExit: false);
        var first = Guid.NewGuid();
        Assert(await manager.EnsureHeadlessAsync(first, "Ann", default) is not null, "first child launched");
        var disconnect = Task.Run(() => BrowserDisconnectSeat.ApplyAfterGrace(manager, first, () => false, Evict, _ => { }));
        try
        {
            Assert(entered.Wait(TimeSpan.FromSeconds(2)), "browser cleanup reached the host callback");
            Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default) is null,
                "a concurrent refresh waits for the in-flight eviction instead of launching");
            Assert(Volatile.Read(ref spawned) == 1 && Volatile.Read(ref evictions) == 1,
                "the in-flight peer is not evicted twice");
        }
        finally
        {
            release.Set();
            await disconnect;
        }
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default) is not null,
            "the seat reopens after the first cleanup completes");
    }

    private static async Task SameNameLegacyDevicesRetainBothBindings(bool firstLeaves)
    {
        var h = new Harness();
        var oldSession = Guid.NewGuid();
        var newSession = Guid.NewGuid();
        await h.Manager.EnsureHeadlessAsync(oldSession, "Ann", default);
        await h.Manager.EnsureHeadlessAsync(newSession, "Ann", default);
        var proc = h.Spawned[0];

        var leaving = firstLeaves ? oldSession : newSession;
        var staying = firstLeaves ? newSession : oldSession;
        Assert(h.Manager.Release(leaving) is null, "either legacy device can leave without evicting the other");
        Assert(!proc.GracefulStopRequested && !proc.HardKilled && !proc.Exited,
            "the remaining legacy device still owns the shared process");
        var sharing = Guid.NewGuid();
        Assert(await h.Manager.EnsureHeadlessAsync(sharing, "Bea", default, targetNetId: 1002)
            == HeadlessClientManager.SlotToPort(2) && h.Manager.CanReturnToSessionSeat(1002, "Ann")
            && h.Manager.Release(sharing) is null, "a different name can share a legacy device's seat");
        Assert(h.Manager.Release(staying) == HeadlessClientManager.SlotToNetId(2),
            "the last legacy device releases the shared seat");
        Assert(proc.Exited, "the process stops only when the last device leaves");
    }

    private static async Task DeadOrphanIsReapedAndNameFreedOnNextEnsure()
    {
        var h = new Harness();
        var session = Guid.NewGuid();
        await h.Manager.EnsureHeadlessAsync(session, "Ann", default);
        var dead = h.Spawned[0];
        dead.ForceExit(); // headless crashed / was killed externally; Release never ran (orphaned)

        // A same-name rejoin must NOT reuse the dead instance: it is reaped and a fresh process spawned.
        var port = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        Assert(h.Spawned.Count == 2, "a same-name rejoin after the headless died spawns a fresh process (no stale reuse)");
        Assert(dead.Disposed, "the dead orphan's handle is reaped/disposed");
        Assert(port == HeadlessClientManager.SlotToPort(2), "reaping frees slot 2 for the fresh instance");
    }

    private static async Task SlotsAreCappedAtThree()
    {
        var h = new Harness();
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "A", default);
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "B", default);
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "C", default);
        var overflow = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "D", default);
        Assert(overflow is null, "a fourth distinct join is rejected (only slots 2-4 exist)");
        Assert(h.Spawned.Count == 3, "no process is spawned when all slots are occupied");
    }

    private static async Task DisposeHardKillsAllLiveProcesses()
    {
        var h = new Harness();
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "A", default);
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "B", default);
        h.Manager.Dispose();
        Assert(h.Spawned.TrueForAll(p => p.Exited && p.Disposed), "Dispose tears down every live headless");
        // After dispose, no further allocation.
        var after = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "C", default);
        Assert(after is null, "a disposed manager allocates nothing");
    }

    // Mid-run disconnect: MarkDetached keeps the headless ALIVE (so the browser can reconnect to the live run);
    // it's only killed when the run ends, via ReapDetachedSlots (which returns the freed netId for eviction).
    private static async Task MarkDetachedKeepsProcessAliveUntilReap()
    {
        var h = new Harness();
        var session = Guid.NewGuid();
        await h.Manager.EnsureHeadlessAsync(session, "Ann", default);
        var proc = h.Spawned[0];

        h.Manager.MarkDetached(session);
        Assert(!proc.Exited && !proc.HardKilled, "MarkDetached keeps the headless alive (not killed) mid-run");

        var freed = h.Manager.ReapDetachedSlots();
        Assert(freed.Count == 1 && freed[0] == HeadlessClientManager.SlotToNetId(2),
            "ReapDetachedSlots returns the freed netId for the kept-alive slot");
        Assert(proc.HardKilled && proc.Disposed, "ReapDetachedSlots kills + disposes the detached headless on run-end");

        // Reaping dropped the name claim → the slot is free for a brand-new player.
        var reused = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Cara", default);
        Assert(reused == HeadlessClientManager.SlotToPort(2), "the reaped slot is free for the next player");
    }

    private static async Task OwnedSeatDemandSurvivesDetachAndStopsOnReap()
    {
        var changes = new ConcurrentQueue<(int Count, long Generation)>();
        var h = new Harness(ownedSeatCountChanged: (count, generation) => changes.Enqueue((count, generation)));
        var session = Guid.NewGuid();

        await h.Manager.EnsureHeadlessAsync(session, "Ann", default);
        Assert(SpinWait.SpinUntil(() => changes.Any(change => change.Count == 1), TimeSpan.FromSeconds(2)),
            "a successfully owned process publishes one-seat hosting demand");

        h.Manager.MarkDetached(session);
        Assert(changes.Last().Count == 1,
            "detaching a browser leaves its live seat counted for hosting supervision");

        h.Manager.ReapDetachedSlots();
        Assert(SpinWait.SpinUntil(() => changes.Any(change => change.Count == 0), TimeSpan.FromSeconds(2)),
            "reaping the detached process releases owned-seat hosting demand");
        var ordered = changes.OrderBy(change => change.Generation).ToArray();
        Assert(ordered.Select(change => change.Count).SequenceEqual([1, 0]),
            "owned-seat demand publishes one monotonic live-to-zero transition");
    }

    private static async Task FailedLaunchNeverCreatesOwnedSeatDemand()
    {
        var changes = new ConcurrentQueue<(int Count, long Generation)>();
        using var manager = new HeadlessClientManager(
            launcher: _ => null,
            readinessProbe: (_, _) => Task.FromResult(true),
            ownedSeatCountChanged: (count, generation) => changes.Enqueue((count, generation)), registerProcessExit: false);

        var port = await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        Assert(port is null, "the failed launch is surfaced to the joiner");
        Assert(changes.IsEmpty, "a failed launch never creates owned-seat hosting demand");
    }

    // A browser that reconnects (same name) BEFORE the run ends re-claims the SAME live headless — no respawn,
    // and it's no longer detached, so a later reap won't touch it.
    private static async Task DetachedSlotIsReusedLiveOnReconnect()
    {
        var h = new Harness();
        var first = Guid.NewGuid();
        await h.Manager.EnsureHeadlessAsync(first, "Ann", default);
        var proc = h.Spawned[0];
        BrowserDisconnectSeat.Apply(h.Manager, first, () => true,
            _ => throw new Exception("an in-run browser refresh must not evict its peer"),
            _ => throw new Exception("an in-run browser refresh must not clear its name"));
        Assert(!proc.Exited, "the browser refresh keeps its live in-run process");

        // Reconnect: same name, new session → reuse the LIVE process (no new spawn).
        var port = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        Assert(port == HeadlessClientManager.SlotToPort(2), "reconnect re-claims the same live slot");
        Assert(h.Spawned.Count == 1, "reconnect to a kept-alive headless does NOT spawn a new process");

        // It's re-attached → a run-end reap must NOT kill it.
        var freed = h.Manager.ReapDetachedSlots();
        Assert(freed.Count == 0 && !proc.Exited, "a reconnected (re-attached) headless is not reaped on run-end");
    }

    // THE point of the slot-bound callback: the caller learns this player's netId → display name BEFORE the
    // headless process is launched, so it can register the SetClientName override while the instance is still
    // loading. The host writes NRemoteLobbyPlayer's label once, from PlatformUtil.GetPlayerNameRaw, the moment the
    // headless completes its ENet handshake; a name registered only after the readiness wait (20-60s) always lost
    // that race and the widget kept the mp_names.json fallback — a name from a PREVIOUS host session.
    private static async Task SlotBindingIsReportedBeforeTheLauncherRuns()
    {
        var h = new Harness();
        var port = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default, onSlotBound: h.RecordBinding);

        Assert(port == HeadlessClientManager.SlotToPort(2), "the join is served on slot 2's port");
        Assert(h.Events.Count == 2, "a new join reports exactly one binding and one launch");
        Assert(h.Events[0] == $"bind:{HeadlessClientManager.SlotToNetId(2)}:Ann",
            "the binding is reported with the slot's netId and the trimmed display name");
        Assert(h.Events[1] == "launch:2", "the binding is reported BEFORE the headless process is launched");
    }

    // Both branches that BIND a slot must report it: the reconnect that re-spawns on a claimed-but-dead slot, and
    // the reuse of a still-live instance (a returning browser whose netId may have lost its name override).
    private static async Task ReconnectReportsSlotBindingOnBothReuseBranches()
    {
        var h = new Harness();
        var session = Guid.NewGuid();
        await h.Manager.EnsureHeadlessAsync(session, "Ann", default, onSlotBound: h.RecordBinding);
        var netId = HeadlessClientManager.SlotToNetId(2);

        // Live instance, new session (second tab / immediate reconnect) → reuse, no spawn, but still reported.
        h.Events.Clear();
        var reusedPort = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default, onSlotBound: h.RecordBinding);
        Assert(reusedPort == HeadlessClientManager.SlotToPort(2), "the live instance is reused on the same port");
        Assert(h.Events.Count == 1 && h.Events[0] == $"bind:{netId}:Ann",
            "reusing a live instance reports the binding and launches nothing");

        // Now the headless dies and the same name returns → respawn on the SAME slot/netId, reported first.
        h.Spawned[^1].ForceExit();
        h.Events.Clear();
        var respawnPort = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default, onSlotBound: h.RecordBinding);
        Assert(respawnPort == HeadlessClientManager.SlotToPort(2), "the reconnect respawns on the reserved slot");
        Assert(h.Events.Count == 2 && h.Events[0] == $"bind:{netId}:Ann" && h.Events[1] == "launch:2",
            "the reconnect respawn reports the binding before re-launching");
    }

    // Gate for the disconnect-side ClearClientName rule: the name override may only be dropped once NOTHING claims
    // the netId. Release keeps the claim (the netId stays reserved for a reconnect), so clearing there would fall
    // the nameplate back to the stale mp_names.json snapshot; only a run-end reap genuinely frees the seat.
    private static async Task NameClaimSurvivesReleaseAndIsDroppedByReap()
    {
        var h = new Harness();
        var session = Guid.NewGuid();
        await h.Manager.EnsureHeadlessAsync(session, "Ann", default);
        var netId = HeadlessClientManager.SlotToNetId(2);
        Assert(h.Manager.HasClaimForNetId(netId), "a joined player claims their netId");
        Assert(!h.Manager.HasClaimForNetId(HeadlessClientManager.SlotToNetId(3)), "an unused slot's netId is unclaimed");

        h.Manager.Release(session);
        Assert(h.Manager.HasClaimForNetId(netId), "a lobby disconnect KEEPS the claim (netId reserved for reconnect)");

        // Mid-run detach also keeps it; only the run-end reap drops the claim.
        var second = Guid.NewGuid();
        await h.Manager.EnsureHeadlessAsync(second, "Ann", default);
        h.Manager.MarkDetached(second);
        Assert(h.Manager.HasClaimForNetId(netId), "a mid-run detach KEEPS the claim (process stays alive too)");

        h.Manager.ReapDetachedSlots();
        Assert(!h.Manager.HasClaimForNetId(netId), "the run-end reap drops the claim — the seat is genuinely gone");
    }

    // ---- netId-BOUND spawn (the rejoin path) -------------------------------------------------------------------
    //
    // The game gates a rejoin on netId: the load-run lobby disconnects any client whose netId is not in the loaded
    // save, and a running RunLobby rejects any peer not already in the run. A headless spawned on a NAME-chosen slot
    // therefore almost never carries the seat's netId and is bounced on arrival, however the picker labelled it.
    // These pin that the seat — not the allocator, and not the name — decides the slot.

    private static void NetIdToSlotOnlyMapsRealSeats()
    {
        var stock = new Harness().Manager;
        Assert(stock.TryNetIdToSlot(1002, out var slot2) && slot2 == 2, "1002 → slot 2");
        Assert(stock.TryNetIdToSlot(1004, out var slot4) && slot4 == 4, "1004 → slot 4");
        // Everything outside the manager's own slot range is refused rather than clamped: spawning a clamped
        // instance would impersonate somebody else's peer.
        Assert(!stock.TryNetIdToSlot(1001, out _), "1001 is below the first slot");
        Assert(!stock.TryNetIdToSlot(1005, out _), "1005 is past the stock lobby's last slot");
        Assert(!stock.TryNetIdToSlot(1, out _), "the HOST's netId is not a slot");
        Assert(!stock.TryNetIdToSlot(1000, out _), "a genuine remote player's netId is not a slot");
    }

    // The slot range is NOT a constant — it follows the live lobby's player cap, which the multiplayer limit mods
    // raise. A seat netId that is out of range under the stock four-player lobby must become a real seat once the
    // lobby says there is room for it, and the guard band must still be the outer wall.
    private static void NetIdToSlotFollowsTheLobbyCap()
    {
        var raised = new Harness(maxSeats: 15).Manager;
        Assert(raised.TryNetIdToSlot(1005, out var slot5) && slot5 == 5, "1005 is a seat once the lobby holds 16");
        Assert(raised.TryNetIdToSlot(1016, out var slot16) && slot16 == 16, "1016 → slot 16 (the last of 15 seats)");
        Assert(!raised.TryNetIdToSlot(1017, out _), "1017 is past the raised cap");
        Assert(HeadlessClientManager.SlotToPort(5) == 13387, "slot 5 serves its browser on 13387");

        // A cap wider than the couch-seat netId reservation (MirrorSeatNetIds 1001..1099) is clamped to it: past
        // 1099 a "seat" would be indistinguishable from a genuine remote player to every picker.
        var absurd = new Harness(maxSeats: 5000).Manager;
        Assert(absurd.TryNetIdToSlot(1099, out var slot99) && slot99 == 99, "1099 is the last seat in the guard band");
        Assert(!absurd.TryNetIdToSlot(1100, out _), "1100 is outside the guard band whatever the lobby claims");

        // A probe that reports NO cap is not the same as no probe at all. It means there IS a host but no lobby
        // to ask right now — mid-run, or on the main menu — and mid-run is exactly when the netId-BOUND respawn
        // path runs. Substituting the stock three there refused a rejoin by seat 1005 of an eight-player run as
        // "not a seat", so an unknown cap leaves the guard band as the only limit, which is the only one that is
        // really ours. (Nothing here widens the NEW-peer window: SpawnAllowed still shuts it whenever
        // there is no lobby.)
        var unknown = new Harness(maxSeats: null).Manager;
        Assert(unknown.TryNetIdToSlot(1005, out var unknown5) && unknown5 == 5,
            "1005 is still a seat while the lobby cap is unknown");
        Assert(unknown.TryNetIdToSlot(1099, out var unknown99) && unknown99 == 99,
            "…all the way to the last netId in the guard band");
        Assert(!unknown.TryNetIdToSlot(1100, out _), "…and never past it");
    }

    // A lobby that grows mid-session (Limit Break writes its raised cap from its own join/connect hooks, well
    // after the host mod is built) must be picked up, not cached from whatever was true at construction.
    private static async Task RaisingTheLobbyCapOpensMoreSeats()
    {
        var h = new Harness(maxSeats: 3);
        Assert(await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default) is not null, "seat 1 of 3");
        Assert(await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Bea", default) is not null, "seat 2 of 3");
        Assert(await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Cal", default) is not null, "seat 3 of 3");
        Assert(
            await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Dee", default) is null,
            "a fourth player is refused while the lobby only holds four");

        h.MaxSeats = 15;
        Assert(
            await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Dee", default) == HeadlessClientManager.SlotToPort(5),
            "the same player gets slot 5 once the lobby cap is raised");
    }

    private static async Task SharedSessionSeatsPreserveNameAndReturn(bool originalFirst)
    {
        var spawned = new List<FakeProcess>();
        using var manager = new HeadlessClientManager(slot =>
        {
            var child = new FakeProcess(slot, false);
            spawned.Add(child);
            return child;
        }, (_, _) => Task.FromResult(true), sharedRelay: true, registerProcessExit: false);
        var first = Guid.NewGuid();
        var moving = Guid.NewGuid();
        var originalPort = HeadlessClientManager.SlotToPort(2);
        var secondPort = HeadlessClientManager.SlotToPort(3);
        async Task<int?> Join(Guid id, ulong? seat = null)
        {
            manager.BeginSessionClaim(id);
            return await manager.EnsureHeadlessAsync(id, " Ann ", default, targetNetId: seat);
        }
        void Leave(Guid id)
        {
            manager.EndSessionClaim(id);
            BrowserDisconnectSeat.Apply(manager, id, () => false,
                _ => throw new Exception("a shared or grace seat must remain live"), _ => { });
        }
        MirrorSeatDescription Seat(ulong id) => manager.DescribeSeats().Single(seat => seat.NetId == id);

        Assert(await Join(first) == originalPort && await Join(moving) == originalPort,
            "two session devices with the same name share one seat");
        Assert(spawned.Count == 1 && !manager.SessionSeatFree(1002),
            "the shared seat launches once and stays out of the picker");
        Assert(await Join(moving, 1003) == secondPort, "one device can move alone");
        Assert(manager.NetIdForClaimedName("ann") == 1002 && Seat(1003).ClaimedName == "Ann",
            "the original seat keeps the name claim and the new seat remembers the name");
        Assert(!manager.SessionSeatFree(1002) && !manager.SessionSeatFree(1003),
            "both occupied seats stay out of the picker");
        var stranger = Guid.NewGuid();
        manager.BeginSessionClaim(stranger);
        Assert(await manager.EnsureHeadlessAsync(stranger, "Bea", default, targetNetId: 1003) == secondPort
            && Seat(1003).ClaimedName == "Ann" && !manager.HasNameClaim("Bea"),
            "a different name can share the moved device's seat without changing its name");
        Leave(stranger);

        var additional = Guid.NewGuid();
        Assert(await Join(additional) == originalPort, "a plain name join follows the claim");
        Leave(additional);
        Assert(!Seat(1002).Detached && !manager.SessionSeatFree(1002),
            "leaving a shared seat does not start grace");
        Leave(first);
        Leave(moving);
        Assert(Seat(1002).Detached && Seat(1003).Detached,
            "the last device on each seat starts its own grace");
        Assert(manager.SessionSeatFree(1002) && manager.SessionSeatFree(1003),
            "held seats are available in the picker");

        var returningFirst = Guid.NewGuid();
        var returningMoved = Guid.NewGuid();
        if (originalFirst)
            Assert(await Join(returningFirst, 1002) == originalPort, "the original device can return during grace");
        else
            Assert(await Join(returningMoved, 1003) == secondPort, "the moved device can return during grace");

        var plain = Guid.NewGuid();
        Assert(await Join(plain) == originalPort && manager.NetIdForClaimedName("ann") == 1002,
            "a name join between the two returns reaches the original seat");
        if (originalFirst)
            Assert(await Join(returningMoved, 1003) == secondPort, "the moved device returns to its remembered seat");
        else
            Assert(await Join(returningFirst, 1002) == originalPort, "the original device returns to its claimed seat");
        Assert(manager.NetIdForClaimedName("ann") == 1002 && !Seat(1002).Detached && !Seat(1003).Detached,
            "returning by seat id leaves the name claim intact and cancels both grace periods");
        Assert(manager.Release(first) is null && manager.Release(moving) is null,
            "late cleanup of the departed owners cannot release either returned seat");
        Leave(plain);
        Assert(!Seat(1002).Detached && spawned.Count == 2 && spawned.All(process => !process.Exited),
            "each seat has exactly one live process throughout both returns");
        Leave(returningFirst);
        Leave(returningMoved);
        Assert(Seat(1002).Detached && Seat(1003).Detached,
            "both returned devices start grace only when their seat empties");
    }

    private sealed class SplitNameSeats : IDisposable
    {
        public readonly ReconnectClock Time = new();
        public readonly List<FakeProcess> Children = [];
        public readonly HeadlessClientManager Manager;
        public readonly Guid Original = Guid.NewGuid();
        public readonly Guid Moved = Guid.NewGuid();

        public SplitNameSeats(int maxSeats = 3, Func<int, CancellationToken, Task<bool>>? readiness = null)
        {
            Manager = new HeadlessClientManager(slot =>
            {
                var child = new FakeProcess(slot, false);
                Children.Add(child);
                return child;
            }, readiness ?? ((_, _) => Task.FromResult(true)), sharedRelay: true, registerProcessExit: false,
                maxSeatsProbe: () => maxSeats, browserReconnectTime: Time);
        }

        public Task<int?> Join(Guid id, string name = "Alex", ulong? seat = null)
        {
            Manager.BeginSessionClaim(id);
            return Manager.EnsureHeadlessAsync(id, name, default, targetNetId: seat);
        }

        public async Task Move(ulong seat = 1003)
        {
            Assert(await Join(Moved) == HeadlessClientManager.SlotToPort(2), "Alex shares the original seat");
            Assert(await Join(Moved, "alex", seat) == HeadlessClientManager.SlotToPort((int)(seat - 1000)),
                "Alex moves one device to another place");
            Assert(Manager.NetIdForClaimedName("Alex") == 1002, "the original claim remains while it is held");
        }

        public void Leave(Guid id)
        {
            Manager.EndSessionClaim(id);
            BrowserDisconnectSeat.Apply(Manager, id, () => false, _ => { }, _ => { });
        }

        public async Task TakeOver()
        {
            Assert(await Join(Guid.NewGuid(), "Bea", 1002) == HeadlessClientManager.SlotToPort(2)
                && Manager.NetIdForClaimedName("Bea") == 1002, "Bea takes the original seat");
        }

        public async Task AssertReturn(long changes)
        {
            Assert(Manager.NetIdForClaimedName("Alex") == 1003, "the connected survivor takes the claim");
            var launched = Children.Count;
            Assert(await Join(Guid.NewGuid(), " ALEX ") == HeadlessClientManager.SlotToPort(3)
                && Children.Count == launched, "a name-only return shares the survivor without a launch");
            Assert(Manager.SessionOwnerChanges(1003) == changes, "the survivor keeps its player id");
        }

        public void Dispose() => Manager.Dispose();
    }

    private static async Task RemovedClaimFindsRemainingDevice(int maxSeats)
    {
        using var h = new SplitNameSeats(maxSeats);
        await h.Join(h.Original);
        await h.Move();
        var changes = h.Manager.SessionOwnerChanges(1003);
        h.Leave(h.Original);
        await h.TakeOver();
        await h.AssertReturn(changes);
        Assert(h.Children.Count == 2 && h.Children.All(child => !child.Exited), "both original games stay live");
    }

    private static async Task RemovedClaimFindsLowestRemainingSeat()
    {
        using var h = new SplitNameSeats();
        await h.Join(h.Original);
        await h.Move(1004);
        var other = Guid.NewGuid();
        Assert(await h.Join(other) == HeadlessClientManager.SlotToPort(2)
            && await h.Join(other, "Alex", 1003) == HeadlessClientManager.SlotToPort(3), "another device moves to the lower slot");
        var changes = h.Manager.SessionOwnerChanges(1003);
        var higherChanges = h.Manager.SessionOwnerChanges(1004);
        h.Leave(h.Original);
        await h.TakeOver();
        await h.AssertReturn(changes);
        Assert(h.Manager.SessionOwnerChanges(1004) == higherChanges && h.Manager.CanReturnToSessionSeat(1004, "Alex"),
            "the other survivor keeps its name and id too");
    }

    private static async Task RemovedClaimWithoutRemainingDevice(bool moved)
    {
        using var h = new SplitNameSeats();
        await h.Join(h.Original);
        if (moved)
        {
            await h.Move();
            h.Leave(h.Moved);
            Assert(h.Manager.SessionSeatFree(1003), "the moved seat is only retained for grace");
        }
        h.Leave(h.Original);
        await h.TakeOver();
        Assert(!h.Manager.HasNameClaim("Alex"), "an absent device cannot inherit the claim");
        Assert(await h.Join(Guid.NewGuid()) == HeadlessClientManager.SlotToPort(moved ? 4 : 3),
            "Alex gets a new free place when no device remains");
    }

    private static async Task ClaimSurvivesGraceUntilReclaimed()
    {
        using var h = new SplitNameSeats(maxSeats: 2);
        await h.Join(h.Original);
        await h.Move();
        var changes = h.Manager.SessionOwnerChanges(1003);
        h.Leave(h.Original);
        h.Time.Advance(HeadlessClientManager.BrowserReconnectGrace);
        Assert(h.Children[0].Exited && h.Manager.NetIdForClaimedName("Alex") == 1002,
            "ordinary grace expiry keeps Alex's original claim even with a connected survivor");
        Assert(await h.Join(Guid.NewGuid(), "Bea") == HeadlessClientManager.SlotToPort(2),
            "a full lobby reclaims the dead seat for Bea");
        await h.AssertReturn(changes);
    }

    private static async Task ReapedClaimFindsRemainingDevice()
    {
        using var h = new SplitNameSeats();
        await h.Join(h.Original);
        await h.Move();
        var changes = h.Manager.SessionOwnerChanges(1003);
        Assert(h.Manager.ReapSeat(1002) && h.Children[0].Exited, "the original stuck seat is reaped");
        await h.AssertReturn(changes);
    }

    private static async Task FailedStartClaimFindsRemainingDevice()
    {
        var readiness = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var h = new SplitNameSeats(readiness: (port, _) => port == HeadlessClientManager.SlotToPort(2)
            ? readiness.Task : Task.FromResult(true));
        var starting = h.Join(h.Original);
        await h.Move();
        var changes = h.Manager.SessionOwnerChanges(1003);
        h.Children[0].ForceExit();
        readiness.SetResult(false);
        Assert(await starting is null, "the original seat fails during startup");
        await h.AssertReturn(changes);
    }

    private static async Task SharedSessionSeatMoveTransfersNameWhenAlone()
    {
        using var manager = new HeadlessClientManager(slot => new FakeProcess(slot, false),
            (_, _) => Task.FromResult(true), sharedRelay: true, registerProcessExit: false);
        var device = Guid.NewGuid();
        manager.BeginSessionClaim(device);
        Assert(await manager.EnsureHeadlessAsync(device, "Ann", default) == HeadlessClientManager.SlotToPort(2),
            "one device claims the first seat");
        Assert(await manager.EnsureHeadlessAsync(device, "Ann", default, targetNetId: 1003)
            == HeadlessClientManager.SlotToPort(3), "the device can move to a free seat");
        Assert(manager.NetIdForClaimedName("Ann") == 1003 && manager.SessionSeatFree(1002),
            "the name moves when no device remains on the original seat");
    }

    private static async Task SeatInGraceKeepsNameWhenAnotherSeatIsPicked()
    {
        using var manager = new HeadlessClientManager(slot => new FakeProcess(slot, false),
            (_, _) => Task.FromResult(true), sharedRelay: true, registerProcessExit: false);
        var original = Guid.NewGuid();
        manager.BeginSessionClaim(original);
        Assert(await manager.EnsureHeadlessAsync(original, "Ann", default) == HeadlessClientManager.SlotToPort(2),
            "one device claims the original seat");
        manager.EndSessionClaim(original);
        BrowserDisconnectSeat.Apply(manager, original, () => false,
            _ => throw new Exception("the original seat must remain in grace"), _ => { });
        var device = Guid.NewGuid();
        manager.BeginSessionClaim(device);
        Assert(await manager.EnsureHeadlessAsync(device, "Ann", default, targetNetId: 1003)
            == HeadlessClientManager.SlotToPort(3), "a different device picks the free seat");
        Assert(manager.NetIdForClaimedName("Ann") == 1002
            && manager.DescribeSeats().Single(seat => seat.NetId == 1003).ClaimedName == "Ann",
            "the seat in grace holds the original name claim");
        var returning = Guid.NewGuid();
        manager.BeginSessionClaim(returning);
        Assert(await manager.EnsureHeadlessAsync(returning, "Ann", default)
            == HeadlessClientManager.SlotToPort(2), "the original device returns to the reserved name");
    }

    private static async Task LegacySeatMoveTransfersName(bool firstInGrace, bool firstIsSession)
    {
        using var manager = new HeadlessClientManager(slot => new FakeProcess(slot, false),
            (_, _) => Task.FromResult(true), sharedRelay: true, registerProcessExit: false);
        var first = Guid.NewGuid();
        if (firstIsSession) manager.BeginSessionClaim(first);
        Assert(await manager.EnsureHeadlessAsync(first, "Ann", default) == HeadlessClientManager.SlotToPort(2),
            "the first device claims the original seat");
        if (firstInGrace)
        {
            if (firstIsSession) manager.EndSessionClaim(first);
            BrowserDisconnectSeat.Apply(manager, first, () => false,
                _ => throw new Exception("the original seat must remain in grace"), _ => { });
        }
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default, targetNetId: 1003)
            == HeadlessClientManager.SlotToPort(3), "a legacy device picks another seat");
        var expectedSlot = firstIsSession ? 2 : 3;
        Assert(manager.NetIdForClaimedName("Ann") == HeadlessClientManager.SlotToNetId(expectedSlot),
            "the name stays on the original seat only when a session device is involved");
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default)
            == HeadlessClientManager.SlotToPort(expectedSlot), "a plain join follows the name claim");
        if (firstIsSession)
        {
            Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default, targetNetId: 1004)
                == HeadlessClientManager.SlotToPort(4) && manager.NetIdForClaimedName("Ann") == 1004,
                "replacing the grace binding with a legacy page retires the session device kind");
        }
    }

    private static async Task SharedSeatDisconnectsRetireBindingsBeforeArmingGrace()
    {
        using var manager = new HeadlessClientManager(slot => new FakeProcess(slot, false),
            (_, _) => Task.FromResult(true), sharedRelay: true, registerProcessExit: false);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        manager.BeginSessionClaim(first);
        manager.BeginSessionClaim(second);
        Assert(await manager.EnsureHeadlessAsync(first, "Ann", default)
            == await manager.EnsureHeadlessAsync(second, "Ann", default), "two devices share a live seat");
        manager.EndSessionClaim(first);
        manager.EndSessionClaim(second);
        // Both sockets can have reached grace admission before either fallback cleanup runs.
        Assert(manager.RetainForBrowserReconnect(first, _ => throw new Exception("first viewer has left"))
            && !manager.DescribeSeats().Single(seat => seat.NetId == 1002).Detached,
            "the first disconnect handles retirement without falling through to cleanup");
        Assert(manager.RetainForBrowserReconnect(second, _ => { })
            && manager.DescribeSeats().Single(seat => seat.NetId == 1002).Detached,
            "the second disconnect sees that it was the last owner and arms grace");
    }

    private static async Task NetIdBoundJoinTakesTheSeatsSlotNotTheAllocatorsChoice()
    {
        var h = new Harness();
        // The name-based allocator would hand out slot 2 (the first free one). The seat says 1004 → slot 4.
        var port = await h.Manager.EnsureHeadlessAsync(
            Guid.NewGuid(), "Bea", default, onSlotBound: h.RecordBinding, targetNetId: 1004);
        Assert(port == HeadlessClientManager.SlotToPort(4), "the seat's netId picks slot 4, not the free slot 2");
        Assert(h.Manager.HasClaimForNetId(1004), "the rejoining name claims the seat it landed on");
        Assert(!h.Manager.HasClaimForNetId(1002), "…and nothing is claimed on the slot the allocator would have used");
    }

    private static async Task NetIdBoundJoinReportsTheBindingAndReusesALiveInstance()
    {
        var h = new Harness();
        var port = await h.Manager.EnsureHeadlessAsync(
            Guid.NewGuid(), "Bea", default, onSlotBound: h.RecordBinding, targetNetId: 1003);
        Assert(port == HeadlessClientManager.SlotToPort(3), "the netId-bound join is served on slot 3's port");
        // The ordering contract holds on this path too: the display name is registered for the netId BEFORE the
        // process launches, so it beats the host building that peer's nameplate.
        Assert(h.Events.Count == 2 && h.Events[0] == "bind:1003:Bea" && h.Events[1] == "launch:3",
            "the binding is reported before the launcher runs");

        // A second device picking the SAME seat shares the live instance instead of respawning it.
        var reused = await h.Manager.EnsureHeadlessAsync(
            Guid.NewGuid(), "Bea", default, onSlotBound: h.RecordBinding, targetNetId: 1003);
        Assert(reused == HeadlessClientManager.SlotToPort(3), "a live instance on the seat is reused");
        Assert(h.Spawned.Count == 1, "…and no second process is launched");
    }

    private static async Task SavedSeatAboveCapKeepsItsPortAndLeavesNewNamesCapped()
    {
        var port = HeadlessClientManager.SlotToPort(3);
        var busy = true;
        using var manager = new HeadlessClientManager(slot => new FakeProcess(slot, gracefulStopExits: true),
            (_, _) => Task.FromResult(true), maxSeatsProbe: () => 1, registerProcessExit: false,
            seatPortProbe: (candidate, _) => Task.FromResult(candidate == port && busy ? "in use" : null));
        var seats = manager.DescribeSeats(1, new HashSet<ulong> { 1005, 1002, 1003, 1, 1100 });
        Assert(seats.Select(s => s.NetId).SequenceEqual(new ulong[] { 1002, 1003, 1005 }),
            "only valid roster seats extend the descriptions, once each in slot order");
        Assert(!manager.TryNetIdToSlot(1003, out _) && await manager.EnsureHeadlessAsync(
            Guid.NewGuid(), "New", default, targetNetId: 1003) is null, "a new target stays capped");
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Remote", default, targetNetId: 1100,
            isSeatRejoin: true) is null, "even a roster target must be inside the reserved range");
        Task<int?> Rejoin() => manager.EnsureHeadlessAsync(Guid.NewGuid(), "Alex", default, targetNetId: 1003,
            isSeatRejoin: true);
        Assert(await Rejoin() is null, "the saved seat's busy port blocks its launch");
        busy = false;
        Assert(await Rejoin() == port, "the saved seat can bind its own port above the cap");
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Bea", default) == HeadlessClientManager.SlotToPort(2)
            && await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Cal", default) is null,
            "new names can only fill slots up to the cap");
    }

    private static async Task NetIdBoundJoinIsRefusedForANonSeatNetId()
    {
        var h = new Harness();
        var host = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Hosty", default, targetNetId: 1);
        Assert(host is null, "the host's own netId is never spawned into");
        var remote = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Remote", default, targetNetId: 1000);
        Assert(remote is null, "a genuine remote player's netId is never spawned into");
        Assert(h.Spawned.Count == 0, "no process is launched for either");
    }

    private static async Task NetIdBoundJoinOnAnUnclaimedSeatObeysAllowNewSlot()
    {
        // allowNewSlot is the caller's spawn window. An UNCLAIMED seat is a fresh instance and respects it; the
        // caller widens the window itself for a netId that already has a seat in the run/save
        // (CouchCoopLobbyParticipation.MirrorJoinContext.MayRejoinNetId).
        var closed = new Harness();
        var refused = await closed.Manager.EnsureHeadlessAsync(
            Guid.NewGuid(), "Bea", default, allowNewSlot: false, targetNetId: 1003);
        Assert(refused is null, "an unclaimed seat is not spawned outside the window");
        Assert(closed.Spawned.Count == 0, "…and nothing is launched");

        // An ALREADY-CLAIMED seat whose process died is a reconnect, which is always allowed — the same rule the
        // name-reuse branch has always followed.
        var h = new Harness();
        var first = Guid.NewGuid();
        await h.Manager.EnsureHeadlessAsync(first, "Bea", default, targetNetId: 1003);
        h.Manager.Release(first); // keeps the claim, kills the process
        var respawn = await h.Manager.EnsureHeadlessAsync(
            Guid.NewGuid(), "Bea", default, allowNewSlot: false, targetNetId: 1003);
        Assert(respawn == HeadlessClientManager.SlotToPort(3), "a claimed seat respawns even with the window shut");
    }

    private static async Task DescribeSeatsReportsClaimsAndLiveness()
    {
        var h = new Harness();
        var seats = h.Manager.DescribeSeats();
        Assert(seats.Count == 3, "every slot is described, used or not — an unused seat is still joinable");
        Assert(seats[0].NetId == 1002 && seats[2].NetId == 1004, "seats are described in slot order");
        Assert(seats.All(seat => seat.ClaimedName is null && !seat.ProcessLive), "a fresh manager owns nothing");

        var session = Guid.NewGuid();
        await h.Manager.EnsureHeadlessAsync(session, "Ann", default);
        var live = h.Manager.DescribeSeats().First(seat => seat.NetId == 1002);
        Assert(live.ProcessLive && live.ClaimedName == "Ann", "a joined seat reports its live process and claim");

        // An EXITED process is not a live instance, even while the manager still holds the handle (an orphaned or
        // crashed headless whose Release never ran) — otherwise the seat would look like a zombie forever.
        h.Spawned[0].ForceExit();
        var dead = h.Manager.DescribeSeats().First(seat => seat.NetId == 1002);
        Assert(!dead.ProcessLive, "an exited process does not count as live");
        Assert(dead.ClaimedName == "Ann", "…but the reconnect claim survives it");
    }

    private static async Task ReapSeatKillsTheInstanceAndDropsTheClaim()
    {
        var h = new Harness();
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        Assert(h.Manager.ReapSeat(1002), "reaping a live seat reports that it killed something");
        Assert(h.Spawned[0].HardKilled, "the zombie is SIGKILLed (the game ignores SIGTERM)");
        // Unlike Release — which reserves the netId for a reconnect — the reap leaves NOTHING behind, so the next
        // netId-bound spawn on this seat starts clean instead of being short-circuited into sharing the zombie.
        Assert(!h.Manager.HasClaimForNetId(1002), "the reap drops the seat's name claim");
        Assert(!h.Manager.DescribeSeats().First(seat => seat.NetId == 1002).ProcessLive, "the seat reports no instance");

        Assert(!h.Manager.ReapSeat(1002), "reaping again is a no-op");
        Assert(!h.Manager.ReapSeat(1), "a netId outside the seat range is a no-op");

        var fresh = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default, targetNetId: 1002);
        Assert(fresh == HeadlessClientManager.SlotToPort(2), "a netId-bound spawn re-takes the reaped seat");
        Assert(h.Spawned.Count == 2, "…with a genuinely new process");
    }

    // The session envelope reads the lobby's cap once, WITH the roster, and hands it to the manager: describing the seats is
    // then a read of the manager's own bookkeeping and asks the game nothing. (The probe form cost a hop to the game's
    // main thread per call, and an envelope is built per connection on every roster, screen and background change.)
    private static Task DescribeSeatsGivenTheCapIsSizedByItAndAsksNoProbe()
    {
        var h = new Harness(maxSeats: 3);
        h.MaxSeats = 99; // the probe would say something else entirely, if it were asked
        Assert(h.Manager.DescribeSeats(3).Count == 3, "a stock lobby's three couch seats are described");
        var seven = h.Manager.DescribeSeats(7);
        Assert(seven.Count == 7 && seven[0].NetId == 1002 && seven[^1].NetId == 1008, "a raised cap describes the seats it opens");
        var unknown = h.Manager.DescribeSeats(null);
        Assert(unknown.Count == 98 && unknown[^1].NetId == 1099,
            "no known cap leaves the guard band as the only limit, exactly as a probe that reports no lobby did");
        Assert(h.Manager.DescribeSeats(5000).Count == 98, "a cap wider than the guard band is clamped to it");
        Assert(h.Manager.DescribeSeats(0).Count == 1, "a cap that leaves no seat still describes the first slot, as the probe form did");
        Assert(h.ProbeCalls == 0, "describing the seats from a cap the caller read asked the lobby nothing");

        // CONTROL: the parameterless form still asks, and the two agree for the same cap.
        h.MaxSeats = 7;
        var byProbe = h.Manager.DescribeSeats();
        Assert(h.ProbeCalls == 1, "control: the probe form asks the lobby once per call");
        Assert(byProbe.SequenceEqual(h.Manager.DescribeSeats(7)), "the two forms describe the same seats for the same cap");

        // A manager nobody gave a probe was never told there is a lobby, and keeps the stock three whatever it is handed.
        using var unprobed = new HeadlessClientManager(launcher: _ => null, registerProcessExit: false);
        Assert(unprobed.DescribeSeats(15).Count == 3 && unprobed.DescribeSeats(null).Count == 3,
            "an unprobed manager keeps the historical three seats");
        return Task.CompletedTask;
    }

    // The lock rule the room-load freeze taught: nothing under the manager's lock, or before it, may wait on the game's main
    // thread. A DescribeSeats that is handed the cap must not reach the probe at all, so a probe parked forever cannot park it.
    private static async Task DescribeSeatsGivenTheCapNeverWaitsOnTheSeatCapProbe()
    {
        using var probeEntered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var manager = BlockingProbeManager(probeEntered, release);
        var describe = Task.Run(() => manager.DescribeSeats(3).Count);
        Assert(await Task.WhenAny(describe, Task.Delay(TimeSpan.FromSeconds(2))) == describe && describe.Result == 3,
            "describing with a cap completes while the probe would be parked");
        Assert(!probeEntered.IsSet, "…because it never enters the probe");
        release.Set();
    }

    // A reap needs to know which slot a netId names and whether a process lives there; the lobby's current cap is neither. A
    // seat spawned under a raised cap is still a zombie to reap after the cap has fallen back.
    private static async Task ReapSeatAsksTheLobbyNothingAndIgnoresAShrunkenCap()
    {
        var h = new Harness(maxSeats: 15);
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Eve", default, targetNetId: 1005);
        h.MaxSeats = 3; // the lobby shrank below the seat's slot
        var asked = h.ProbeCalls;
        Assert(h.Manager.ReapSeat(1005), "a zombie is reaped even though the cap has since fallen below its slot");
        Assert(h.Spawned[0].HardKilled, "…and it is really killed");
        Assert(h.ProbeCalls == asked, "reaping asked the lobby nothing");
        Assert(!h.Manager.ReapSeat(1100) && !h.Manager.ReapSeat(1) && !h.Manager.ReapSeat(1001),
            "a netId outside the guard band is still a no-op");
        Assert(!h.Manager.TryNetIdToSlot(1005, out _), "control: the range-checked lookup still honours the cap (path 4 owns that one)");
    }

    // The spine bake budget only wants how many seat processes are running: a count of the bookkeeping, not a description of
    // every seat sized by the lobby's cap.
    private static async Task CountLiveSeatProcessesCountsProcessesAndAsksTheLobbyNothing()
    {
        var h = new Harness(maxSeats: 3);
        Assert(h.Manager.CountLiveSeatProcesses() == 0, "a fresh manager runs nothing");
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Bob", default);
        var asked = h.ProbeCalls;
        Assert(h.Manager.CountLiveSeatProcesses() == 2, "two live seats are two instances");
        h.Spawned[0].ForceExit();
        Assert(h.Manager.CountLiveSeatProcesses() == 1, "a claimed seat whose process is gone is not an instance: it costs the machine nothing");
        Assert(h.ProbeCalls == asked, "counting asked the lobby nothing");
    }

    // ---- seat-cap probe vs the manager lock --------------------------------------------------------------------
    //
    // The max-seats probe is CouchCoopLobbyParticipation.MaxCouchSeats: a lobby-cap read that BLOCKS on a marshal to
    // the game's main thread. The main thread itself takes this manager's lock (DescribeSeats via the screen-change
    // session resend, Dispose at shutdown), so any entry point that evaluates the probe while holding the lock is
    // an ABBA deadlock that freezes the whole game — which is exactly what happened on room loads with a mirror
    // viewer connected (the scene-watcher thread held the lock waiting for the main thread, while the main thread's
    // own resend waited for the lock). These pin the cure: while the probe is BLOCKED mid-call, another thread must
    // still be able to enter the manager, i.e. the probe runs before the lock, never under it.

    private static HeadlessClientManager BlockingProbeManager(ManualResetEventSlim probeEntered, ManualResetEventSlim release)
        => new(
            launcher: slot => new FakeProcess(slot, gracefulStopExits: true),
            readinessProbe: (_, _) => Task.FromResult(true),
            maxSeatsProbe: () =>
            {
                probeEntered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                return 3;
            }, registerProcessExit: false);

    // Asserts that `entry` reaches the seat-cap probe WITHOUT holding the manager's lock: while the probe is
    // parked, a lock-taking call (HasNameClaim) from another thread must complete promptly.
    private static async Task AssertLockFreeWhileProbeBlocked(
        Func<HeadlessClientManager, Task> entry, string label)
    {
        using var probeEntered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var manager = BlockingProbeManager(probeEntered, release);

        var call = Task.Run(() => entry(manager));
        Assert(probeEntered.Wait(TimeSpan.FromSeconds(10)), $"{label}: the call reaches the seat-cap probe");

        var lockUser = Task.Run(() => manager.HasNameClaim("ann"));
        Assert(await Task.WhenAny(lockUser, Task.Delay(TimeSpan.FromSeconds(2))) == lockUser,
            $"{label}: the manager lock is free while the seat-cap probe runs (held = the room-load freeze)");

        release.Set();
        await call;
    }

    private static Task DescribeSeatsDoesNotHoldTheLockAcrossTheSeatCapProbe()
        => AssertLockFreeWhileProbeBlocked(
            m => Task.Run(() => Assert(m.DescribeSeats().Count == 3, "describe completes once the probe returns")),
            "DescribeSeats");

    private static Task EnsureHeadlessDoesNotHoldTheLockAcrossTheSeatCapProbe()
        => AssertLockFreeWhileProbeBlocked(
            async m => Assert(
                await m.EnsureHeadlessAsync(Guid.NewGuid(), "Bea", default) == HeadlessClientManager.SlotToPort(2),
                "the plain-name join completes once the probe returns"),
            "EnsureHeadlessAsync (name-allocated)");

    private static Task NetIdBoundEnsureDoesNotHoldTheLockAcrossTheSeatCapProbe()
        => AssertLockFreeWhileProbeBlocked(
            async m => Assert(
                await m.EnsureHeadlessAsync(Guid.NewGuid(), "Bea", default, targetNetId: 1003)
                    == HeadlessClientManager.SlotToPort(3),
                "the netId-bound join completes once the probe returns"),
            "EnsureHeadlessAsync (netId-bound)");

    // A seat is launched with NO game CLI args — everything travels in the environment. The launch contract
    // is what makes a normally-hosted (non -fastmp) session possible, so it is asserted explicitly.
    private static void SeatLaunchIsCommandLineFree()
    {
        Assert(HeadlessClientManager.SeatGameArguments(null) == "--headless",
            "a seat is launched with --headless ONLY: no -fastmp (which would mark the session as the local-"
            + "multiplayer test path) and no --clientId (argv is unreliable in the embedded host)");
        Assert(HeadlessClientManager.SeatGameArguments("   ") == "--headless",
            "a blank log path adds nothing — the argument list stays what it was");

        // A host started off Steam keeps its seats off Steam: a seat alone on Steam, with an empty steam profile,
        // overwrote the account's remote store and loaded no mods.
        Assert(HeadlessClientManager.SeatGameArguments(null, "off") == "--headless --force-steam off",
            "the host's --force-steam value is handed on");
        Assert(HeadlessClientManager.SeatGameArguments("/tmp/s.log", "off") == "--headless --force-steam off --log-file \"/tmp/s.log\"",
            "before the log file");
        foreach (var bad in new[] { "", " ", "off --log-file x", "o\"ff", new string('a', 17) })
        {
            Assert(HeadlessClientManager.SeatGameArguments(null, bad) == "--headless",
                $"a value that is not one plain token ('{bad}') is not passed on");
        }
        var launcher = File.ReadAllText(Path.Combine(RepoRootForSeatArgs(), "src", "CouchCoop.Mod", "Session", "HeadlessClientManager.Launch.cs"));
        Assert(launcher.Contains("SeatGameArguments(preparedUserDir is null ? seatLogPath : null, _hostForceSteam.Value)", StringComparison.Ordinal),
            "LaunchReal hands the host's value to every seat");
    }

    private static string RepoRootForSeatArgs()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CouchCoop.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new Exception("repo root not found");
    }

    // A seat launched with no user-dir isolation is handed its OWN log file, because Godot truncates the log it
    // opens on every process start: without this, each macOS seat spawn erased the host's live godot.log, which
    // is why the bug report that started this work arrived with no log attached.
    private static void SeatWithoutIsolationIsGivenItsOwnLogFile()
    {
        var path = HeadlessClientManager.SeatLogPath(
            Path.Combine("/home", "p", ".local", "share", "SlayTheSpire2", "logs", "godot.log"), 3);
        Assert(path == Path.Combine("/home", "p", ".local", "share", "SlayTheSpire2", "couch-coop", "seat-logs", "slot-3.log"),
            "the seat's log lands under the mod's own couch-coop/ folder in the user dir it shares, named by slot");
        Assert(HeadlessClientManager.SeatLogPath(
                Path.Combine("/home", "p", ".local", "share", "SlayTheSpire2", "logs", "godot.log"), 2)
            != path, "two slots never resolve to one file");

        Assert(HeadlessClientManager.SeatGameArguments(path) == $"--headless --log-file \"{path}\"",
            "--log-file follows --headless and is quoted");

        // The macOS user dir contains a space (~/Library/Application Support/…). An unquoted path would split
        // into two arguments and the seat would refuse to start.
        var spaced = Path.Combine("/Users", "p", "Library", "Application Support", "SlayTheSpire2", "couch-coop", "seat-logs", "slot-2.log");
        Assert(HeadlessClientManager.SeatGameArguments(spaced).EndsWith($"\"{spaced}\"", StringComparison.Ordinal),
            "a path with a space stays one argument");

        // A path that cannot be quoted loses the flag rather than producing a command line that mis-splits:
        // a seat with no log file is what shipped; a seat that does not launch is not.
        Assert(HeadlessClientManager.SeatGameArguments("/tmp/we\"ird/godot.log") == "--headless",
            "a path containing a double quote is refused, not escaped");

        // A host that never resolved its own log path cannot derive one for a seat, and must not guess.
        Assert(HeadlessClientManager.SeatLogPath(null, 2) is null, "no host log path ⇒ no seat log path");
        Assert(HeadlessClientManager.SeatLogPath("   ", 2) is null, "a blank host log path ⇒ no seat log path");
        Assert(HeadlessClientManager.SeatLogPath("godot.log", 2) is null,
            "a host log path with no directory above it ⇒ no seat log path");
    }

    private static void OnlyHostsWriteAndClearTheBrowserPortFile()
    {
        const string slotVariable = "COUCHCOOP_HEADLESS_SLOT";
        const int hostPort = 13337;
        var priorSlot = Environment.GetEnvironmentVariable(slotVariable);
        var dir = Directory.CreateTempSubdirectory("couch-browser-port-");
        var path = Path.Combine(dir.FullName, BrowserPortFile.FileName);
        try
        {
            Assert(BrowserPortFile.FileName == "browser-port", "QA tools address the host record by its fixed name");
            foreach (var hostSlot in new[] { null, "", "  ", "nonsense", "0", "-1" })
            {
                Environment.SetEnvironmentVariable(slotVariable, hostSlot);
                BrowserPortFile.Publish(hostPort, path);
                using var record = JsonDocument.Parse(File.ReadAllBytes(path));
                Assert(record.RootElement.GetProperty("port").GetInt32() == hostPort
                        && record.RootElement.GetProperty("pid").GetInt32() == Environment.ProcessId,
                    $"slot value '{hostSlot ?? "<unset>"}' publishes the host's port and pid");
                BrowserPortFile.Clear(path);
                Assert(!File.Exists(path), $"slot value '{hostSlot ?? "<unset>"}' clears the host record");
            }

            Environment.SetEnvironmentVariable(slotVariable, null);
            BrowserPortFile.Publish(hostPort, path);
            var original = File.ReadAllBytes(path);
            Environment.SetEnvironmentVariable(slotVariable, "2");
            BrowserPortFile.Clear(path);
            Assert(File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(original),
                "a seat stopping on the shared profile keeps the host record");
            BrowserPortFile.Publish(13357, path);
            Assert(File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(original),
                "a seat starting on the shared profile keeps the host record");

            Environment.SetEnvironmentVariable(slotVariable, null);
            BrowserPortFile.Clear(path);
            Assert(!File.Exists(path), "the host's clean stop removes the record");
        }
        finally
        {
            Environment.SetEnvironmentVariable(slotVariable, priorSlot);
            dir.Delete(recursive: true);
        }
    }

    // A host that could not isolate its seats cannot pin which copy of the mod they load either, so the build
    // mismatch it can produce says why. Every other host reports exactly what it reported before.
    private static void SeatBuildMismatchExplainsAnUnisolatedHost()
    {
        const string reported = "Host CouchCoop build: 1.0.0+abc. This player's game loaded CouchCoop build: 0.9.0, from: /x.";
        Assert(HeadlessClientManager.SeatBuildMismatchDetail(reported, seatsShareTheHostProfile: false) == reported,
            "an isolating host's detail is untouched");
        Assert(HeadlessClientManager.SeatBuildMismatchDetail(null, seatsShareTheHostProfile: false)
            == "The client game did not report which build it loaded.",
            "a seat that said nothing still gets the existing sentence");

        var shared = HeadlessClientManager.SeatBuildMismatchDetail(reported, seatsShareTheHostProfile: true);
        Assert(shared.StartsWith(reported, StringComparison.Ordinal),
            "the seat's own report stays first — it is the line that names the file");
        Assert(shared.Contains("per-player game profile", StringComparison.Ordinal)
            && shared.Contains("picks one per process", StringComparison.Ordinal),
            "…followed by why a host with no per-seat profile can hit this at all");
    }

    private static void SeatEnvironmentCarriesTheJoinContract()
    {
        var env = HeadlessClientManager.SeatLaunchEnvironment(
            slot: 3, port: 13367, netId: 1003, hostNetId: 1, hostPid: 4242, hostModBuild: "1.0.0+abc123");

        Assert(env["COUCHCOOP_HEADLESS_CLIENT"] == "1", "the seat identifies itself as a headless couch client");
        Assert(env["COUCHCOOP_HEADLESS_SLOT"] == "3", "the seat carries its slot");
        Assert(env["COUCHCOOP_PREFERRED_PORT"] == "13367", "the seat carries its browser-server port");
        Assert(env["COUCHCOOP_HOST_PID"] == "4242", "the seat carries the host pid for its crash-proof self-reaper");
        // These three replace the old command line.
        Assert(env["COUCHCOOP_CLIENT_ID"] == "1003",
            "the seat's netId travels as COUCHCOOP_CLIENT_ID (re-materialized as --clientId inside the seat)");
        Assert(env["COUCHCOOP_HOST_NETID"] == "1", "the seat is told the host's netId");
        Assert(env["COUCHCOOP_JOIN_HOST"] == "127.0.0.1:33771",
            "the seat is told its join target explicitly (the game's own FastMpJoin hardcodes this address)");
        // A dev machine can have two copies of this mod installed and the game picks between them per
        // process, so the seat is told which build the host is and refuses to be a different one.
        Assert(env["COUCHCOOP_HOST_MOD_BUILD"] == "1.0.0+abc123",
            "the seat carries the host's own CouchCoop build for HeadlessSeatBuildGuard to compare against");
    }

    private static void SeatIsToldTheSteamHostsNetId()
    {
        // On a Steam-hosted session the host answers to its SteamID64, NOT 1. A seat that isn't told would echo
        // every heartbeat to netId 1 and NetClientGameService.SendMessage would throw ~5x a second.
        const ulong steamId = 76561198000000123UL;
        var env = HeadlessClientManager.SeatLaunchEnvironment(
            slot: 2, port: 13357, netId: 1002, hostNetId: steamId, hostPid: 7, hostModBuild: "1.0.0+abc123");
        Assert(env["COUCHCOOP_HOST_NETID"] == "76561198000000123",
            "a Steam-hosted session hands the seat the host's real (SteamID64) netId");
        Assert(env["COUCHCOOP_CLIENT_ID"] == "1002", "…while the seat keeps its own couch netId");
    }

    // The allocator/GC settings are TUNING, not contract, and the two must not bleed into each other: a seat
    // launched without the tuning still joins and plays, and a profiling run overrides any of it by exporting
    // its own value (LaunchReal only fills a key the launching environment left empty). Asserting the split
    // keeps a future edit from parking a join-critical variable in the overridable bucket.
    private static void SeatMemoryTuningIsSeparateFromTheJoinContract()
    {
        var tuning = HeadlessClientManager.SeatMemoryTuningEnvironment();

        Assert(tuning["MALLOC_ARENA_MAX"] == "2",
            "seats cap glibc thread arenas (a measured seat spread 283MB over 42 arenas, 62MB of it free slack)");
        Assert(tuning["MALLOC_MMAP_THRESHOLD_"] == "131072",
            "large native allocations can be released independently of thread arenas");
        Assert(tuning["DOTNET_GCConserveMemory"] == "5",
            "seats ask the CLR GC to favour a tighter heap over collection throughput");

        var contract = HeadlessClientManager.SeatLaunchEnvironment(
            slot: 3, port: 13367, netId: 1003, hostNetId: 1, hostPid: 4242, hostModBuild: "1.0.0+abc123");
        foreach (var key in tuning.Keys)
        {
            Assert(!contract.ContainsKey(key),
                $"{key} is tuning and must stay out of the join contract (the contract is applied unconditionally, "
                + "the tuning only where the launching environment is silent)");
        }
    }

    // Regression: the fill rule must run against a REAL ProcessStartInfo, not a Dictionary stand-in.
    // ProcessStartInfo.EnvironmentVariables is typed as StringDictionary (whose indexer returns null for an
    // absent key) but is actually a StringDictionaryWrapper forwarding to a Dictionary<string, string> — whose
    // indexer THROWS KeyNotFoundException. A read-and-test "don't clobber" check therefore threw out of
    // LaunchReal for the ordinary case where the variable is unset, killing seat spawning entirely; the browser
    // saw `invalid-action-message: The given key 'MALLOC_ARENA_MAX' was not present in the dictionary`.
    // A mock dictionary would have passed. This asserts against the real type on purpose.
    private static void SeatMemoryTuningFillsOnlyUnsetKeys()
    {
        var tuning = HeadlessClientManager.SeatMemoryTuningEnvironment();

        // 1. Every key absent — the case that used to throw.
        var fresh = new ProcessStartInfo();
        foreach (var key in tuning.Keys)
        {
            fresh.EnvironmentVariables.Remove(key);
        }

        HeadlessClientManager.ApplyMemoryTuning(fresh);
        foreach (var (key, value) in tuning)
        {
            Assert(fresh.EnvironmentVariables[key] == value,
                $"an unset {key} is filled with the seat default (and reading it must not throw)");
        }

        // 2. An inherited value wins — that export is how the tuning is A/B'd.
        var inherited = new ProcessStartInfo();
        foreach (var key in tuning.Keys) inherited.EnvironmentVariables[key] = "99";
        HeadlessClientManager.ApplyMemoryTuning(inherited);
        foreach (var key in tuning.Keys)
            Assert(inherited.EnvironmentVariables[key] == "99", $"an inherited {key} is never overwritten by the seat default");
    }

    private static async Task BeginHostExitSignalsEverySeatOnceAndKillsNone()
    {
        var h = new Harness { GracefulStopExits = false };
        using var manager = h.Manager;
        await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Bob", default);
        Assert(h.Spawned.Count == 2, "two live seats are owned");
        manager.BeginHostExit();
        manager.BeginHostExit();
        Assert(h.Spawned.All(p => p.GracefulStopRequested && p.GracefulStopRequests == 1),
            "host exit signals each live seat exactly once, even when signal delivery returns false");
        Assert(h.Spawned.All(p => !p.HardKilled && !p.Disposed), "host exit neither kills nor disposes seats");
    }

    private static async Task NoSeatIsSpawnedOnceTheHostIsExiting()
    {
        var h = new Harness();
        using var manager = h.Manager;
        manager.BeginHostExit();
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default) is null,
            "host exit refuses new allocations");
        Assert(h.Spawned.Count == 0, "host exit never invokes the launcher");
    }

    private static void HostGoneStartsTheExitSequenceInsteadOfKilling()
    {
        var reasons = new List<string>();
        var scheduled = new List<(TimeSpan Delay, Action Action)>();
        var kills = 0;
        HeadlessHostWatchdog.OnHostGone(123, reason => { reasons.Add(reason); return true; },
            (delay, action) => scheduled.Add((delay, action)), () => kills++, _ => { });
        Assert(reasons.SequenceEqual(new[] { "host-process-gone" }), "host gone requests the common sequence once");
        Assert(kills == 0, "host gone does not kill inline when a sequence exists");
        Assert(scheduled.Count == 1 && scheduled[0].Delay == HeadlessHostWatchdog.HardKillDelay,
            "host gone schedules exactly the secondary kill deadline");
        scheduled[0].Action();
        Assert(kills == 1, "the secondary fallback kills if still alive");
    }

    private static void HostGoneWithoutASequenceKillsAtOnce()
    {
        var kills = 0;
        HeadlessHostWatchdog.OnHostGone(123, _ => false,
            (_, _) => throw new Exception("no delay without a sequence"), () => kills++, _ => { });
        Assert(kills == 1, "no sequence retains immediate orphan termination");
    }

    private static void HostGoneWhenRequestExitThrows()
    {
        var kills = 0;
        HeadlessHostWatchdog.OnHostGone(123, _ => throw new Exception("no sequence"),
            (_, _) => throw new Exception("no delay without a sequence"), () => kills++, _ => { });
        Assert(kills == 1, "request failure retains immediate orphan termination");
    }

    private static void TheWatchdogHardKillOutlastsTheSeatBackstop()
    {
        Assert(HeadlessHostWatchdog.HardKillDelay == TimeSpan.FromSeconds(9.5), "watchdog fallback is 9.5 seconds");
        Assert(HeadlessHostWatchdog.HardKillDelay > HeadlessDisconnectExitSequence.ForceExitDelay,
            "watchdog secondary kill allows the seat's own backstop to finish first");
    }

    // Host identity probes are injected so every branch is reachable without another process. A false
    // host-gone verdict starts the exit of a healthy seat, so an unanswered identity read must mean alive.
    private static void HostWatchdogIdentityRule()
    {
        const string armed = "638600000000000000";

        Assert(!HeadlessHostWatchdog.HostAliveByIdentity(armed, () => false, () => armed),
            "no process with that pid → the host is gone");
        Assert(HeadlessHostWatchdog.HostAliveByIdentity(armed, () => true, () => armed),
            "the same pid with the same start time → the same host, still running");
        Assert(!HeadlessHostWatchdog.HostAliveByIdentity(armed, () => true, () => "638699999999999999"),
            "the pid was RECYCLED onto another process → the host is gone, which is the whole point of pinning it");

        // Two "can't tell" cases, both resolved toward NOT killing: a watchdog that guesses wrong here takes
        // down a seat whose host is fine, and the next poll is two seconds away.
        Assert(HeadlessHostWatchdog.HostAliveByIdentity(armed, () => true, () => null),
            "an unreadable start time on a live pid is not evidence of a dead host");
        Assert(HeadlessHostWatchdog.HostAliveByIdentity(null, () => true, () => "anything"),
            "no identity pinned at arm → fall back to bare existence");
        Assert(!HeadlessHostWatchdog.HostAliveByIdentity(null, () => false, () => "anything"),
            "…but bare existence still decides when the pid is gone");

        var identityReads = 0;
        Assert(!HeadlessHostWatchdog.HostAliveByIdentity(armed, () => false, () => { identityReads++; return armed; }),
            "a dead pid short-circuits");
        Assert(identityReads == 0, "the identity probe is not run for a pid that does not exist");
    }

    // Pinned in scripts/test-probe-five-player-run.mjs too: the QA scripts derive the same path from outside.
    private const string PinnedHostUserDir = "/data/xdg/SlayTheSpire2";
    private const string PinnedInstanceId = "810729f44747";

    private static void WindowsBridgeEndpointUsesNamedPipe()
    {
        var env = HeadlessClientManager.SpirectlBridgeEndpointEnvironment(2, isWindows: true, PinnedHostUserDir);
        Assert(env.TryGetValue("SPIRECTL_BRIDGE_PIPE_NAME", out var pipe) && pipe == $"spirectl-bridge-{PinnedInstanceId}-slot-2",
            $"windows headless bridge uses an instance-scoped per-slot named pipe (got {pipe})");
        Assert(env.TryGetValue("SPIRECTL_BRIDGE_SOCKET_PATH", out var socket) && socket is null,
            "windows headless bridge clears the Unix socket endpoint");
        Assert(env.TryGetValue("SPIRECTL_BRIDGE_TCP_ADDRESS", out var tcp) && tcp is null,
            "windows headless bridge clears the TCP endpoint");
        var overridden = HeadlessClientManager.SpirectlBridgeEndpointEnvironment(2, isWindows: true, PinnedHostUserDir, "/tmp");
        Assert(overridden["SPIRECTL_BRIDGE_PIPE_NAME"] == pipe, "the socket-dir override does not apply to a named pipe");
    }

    private static void UnixBridgeEndpointUsesSocket()
    {
        static string? SocketFor(int slot, string? hostUserDir, string? overrideDir = null)
            => HeadlessClientManager.SpirectlBridgeEndpointEnvironment(slot, isWindows: false, hostUserDir, overrideDir)["SPIRECTL_BRIDGE_SOCKET_PATH"];

        var env = HeadlessClientManager.SpirectlBridgeEndpointEnvironment(3, isWindows: false, PinnedHostUserDir);
        Assert(env.TryGetValue("SPIRECTL_BRIDGE_SOCKET_PATH", out var socket) && socket == $"/tmp/spirectl-bridge-{PinnedInstanceId}-slot-3.sock",
            $"unix headless bridge uses an instance-scoped per-slot Unix socket (got {socket})");
        Assert(env.TryGetValue("SPIRECTL_BRIDGE_PIPE_NAME", out var pipe) && pipe is null,
            "unix headless bridge clears the named pipe endpoint");
        Assert(env.TryGetValue("SPIRECTL_BRIDGE_TCP_ADDRESS", out var tcp) && tcp is null,
            "unix headless bridge clears the TCP endpoint");

        Assert(SocketFor(3, "/data/other/SlayTheSpire2") == "/tmp/spirectl-bridge-eb5067067bda-slot-3.sock",
            "a second host's slot-3 seat gets a different socket");
        Assert(SocketFor(3, "/data/./xdg/SlayTheSpire2/") == socket,
            "the same user dir spelt with ./ and a trailing slash is the same instance");
        Assert(SocketFor(4, PinnedHostUserDir) != socket, "slots stay distinct within one instance");
        Assert(SocketFor(3, null) == "/tmp/spirectl-bridge-slot-3.sock",
            "with no host user dir to scope by, the legacy name is kept");

        Assert(SocketFor(3, PinnedHostUserDir, "/tmp") == "/tmp/spirectl-bridge-slot-3.sock",
            "the override set to /tmp restores the legacy shared path exactly");
        Assert(SocketFor(3, PinnedHostUserDir, "/run/qa ") == "/run/qa/spirectl-bridge-slot-3.sock",
            "the override puts the socket in that directory");
        Assert(SocketFor(3, PinnedHostUserDir, "  ") == socket, "a blank override is no override");
        var deep = "/" + new string('d', 90);
        Assert(SocketFor(3, PinnedHostUserDir, deep) == socket,
            "an override too long for sun_path falls back to the scoped default instead of an unbindable socket");
        Assert(HeadlessClientManager.SeatBridgeSocketDirEnvironmentVariable == "COUCHCOOP_SEAT_BRIDGE_SOCKET_DIR",
            "the override's name is documented in qa-recipes.md");
    }

    // ---- host connectivity log: the seat channel ---------------------------------------------------------






    private static async Task ARespawnAfterADeadHandleLaunchesAFreshProcess()
    {
        // The reconnect path must not hand back a dead instance. This used to be read through the narration
        // ("…is no longer running." then a plain relaunch, never a "reconnected" line); with the log gone the
        // observable is the launcher itself — a SECOND process, not a reuse of the exited one.
        var h = new Harness();
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        Assert(h.Spawned.Count == 1, "the first join launches one instance");
        h.Spawned[0].ForceExit();

        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        Assert(h.Spawned.Count == 2, "a join whose instance has exited launches a fresh one rather than reusing the dead handle");
        Assert(!h.Spawned[1].HasExited, "…and the replacement is live");
    }





    // ---- the mid-run launch gate -----------------------------------------------------------------------------
    // One defect, four cells. A seat's process dies mid-run and its browser comes back: the allocator used to
    // re-spawn on the same slot regardless, believing the host's run would take the returning netId back. It does
    // not — the host refuses any client that is not already connected once the run begins, that seat's own netId
    // included — so the player spent ~30s starting a game that was disconnected on arrival. What must NOT change
    // is everything next to it: a live process is still shared, and the load-saved-run lobby (which reads "no run
    // in progress") still spawns.

    private static async Task AClaimedButDeadSeatIsNotRelaunchedMidRun()
    {
        var h = new Harness();
        // Allocated in the lobby, the way a real seat is.
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        Assert(h.Spawned.Count == 1, "the lobby join launches Ann's instance");
        h.Spawned[0].ForceExit(); // the seat's process died mid-run

        h.RunInProgress = true;
        // Exactly the shape the browser's automatic reconnect produces: the remembered NAME, no seat id, and no
        // spawn window (the host is in a run).
        var port = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default, allowNewSlot: false);
        Assert(port is null, "a dead seat's name-claim is refused while the run is in progress");
        Assert(h.Spawned.Count == 1, "…and NOTHING is launched — the host would refuse the instance on arrival");
        Assert(h.Manager.HasNameClaim("Ann"), "…while Ann keeps her seat for the rejoin once the host reloads the save");
    }

    private static async Task TheSameClaimStillSpawnsOnALoadSavedRunLobby()
    {
        var h = new Harness();
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        h.Spawned[0].ForceExit();

        // The load-saved-run lobby: the host is BETWEEN runs (no live run, a save waiting), which is what
        // IsRunInProgress reports there — and it is the one screen a departed seat can genuinely come back
        // through, so the gate must not close on it.
        h.RunInProgress = false;
        var port = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default, allowNewSlot: false);
        Assert(port == HeadlessClientManager.SlotToPort(2), "the same claim spawns again between runs, on the same slot");
        Assert(h.Spawned.Count == 2, "…launching a fresh instance for the rejoin");
    }

    private static async Task ALiveSeatIsStillReusedMidRun()
    {
        var h = new Harness();
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        h.RunInProgress = true;

        // THE LOAD-BEARING CASE. The browser went away and came back while the seat's process kept playing; that
        // process is still the run's connected peer, so re-attaching must work exactly as before.
        var port = await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default, allowNewSlot: false);
        Assert(port == HeadlessClientManager.SlotToPort(2), "a mid-run browser reconnect still gets its live seat's port");
        Assert(h.Spawned.Count == 1, "…by sharing the running process, not by launching a second one");
    }

    private static async Task ANetIdBoundRespawnIsAlsoRefusedMidRun()
    {
        var h = new Harness();
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        h.Spawned[0].ForceExit();
        h.RunInProgress = true;

        // The seat-targeted form of the same request (a roster tap). The rejoin window the caller opens for a
        // netId that is already in the run does not make the host accept it, so the launch is refused here too.
        var port = await h.Manager.EnsureHeadlessAsync(
            Guid.NewGuid(), "Ann", default, allowNewSlot: true, targetNetId: HeadlessClientManager.SlotToNetId(2));
        Assert(port is null, "a netId-bound respawn of a dead seat is refused mid-run as well");
        Assert(h.Spawned.Count == 1, "…and launches nothing");
    }

    private static async Task AClaimedNameResolvesToItsSeatNetId()
    {
        var h = new Harness();
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        // What lets the join handler judge a FREE-TEXT name against the same seat verdict a roster tap gets —
        // the browser's automatic reconnect carries a name and no seat id.
        Assert(h.Manager.NetIdForClaimedName(" aNN ") == HeadlessClientManager.SlotToNetId(2),
            "a claimed name resolves to its seat's netId, on the same trim/case rule as the dedup key");
        Assert(h.Manager.NetIdForClaimedName("Nobody") is null, "an unclaimed name resolves to no seat");
        Assert(h.Manager.NetIdForClaimedName("  ") is null, "a blank name resolves to no seat");
    }

    private static void Assert(bool condition, string label)
    {
        if (!condition)
        {
            throw new Exception($"HeadlessClientManagerTests failed: {label}.");
        }
    }
}
