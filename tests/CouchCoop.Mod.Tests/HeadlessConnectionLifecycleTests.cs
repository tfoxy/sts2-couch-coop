using System.Diagnostics;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Tests;

/// <summary>Serial lifecycle checks for the host-owned headless connection monitor.</summary>
/// <remarks>
/// EVERY HEARTBEAT BELOW SAYS <c>CloudSaveIsolated: true</c>, and that is not decoration. A seat declares on each
/// status that it has closed the paths by which it could write into the host account's Steam Cloud save storage,
/// and a heartbeat WITHOUT that declaration now fails the seat outright — so a healthy seat in a test has to
/// state it exactly as a healthy seat does in the field. The legs that omit it are the ones testing the refusal.
/// </remarks>
internal static class HeadlessConnectionLifecycleTests
{
    public static async Task RunAsync()
    {
        await RequiresHttpMembershipAndAuthenticatedStatus();
        await MonitorAsksThePeerProbeOnceJoined();
        await FailureDuringListenerProbeRefusesRedirect();
        await MembershipChangeDuringListenerProbeKeepsWaiting();
        await HealthyChildDoesNotCompleteBeforeBrowserAcknowledgement();
        await NativeFailureRetainsItsCauseWhenChildExits();
        await RunFinishedIsNotAConnectionFailure(sharedRelay: false);
        await RunFinishedIsNotAConnectionFailure(sharedRelay: true);
        await RunFinishedIsNotAConnectionFailure(sharedRelay: false, viaFile: true);
        await RunFinishedIsNotAConnectionFailure(sharedRelay: true, viaFile: true);
        await RunFinishedIsNotAConnectionFailure(sharedRelay: false, detached: true);
        await RunFinishedIsNotAConnectionFailure(sharedRelay: true, detached: true);
        await RunFinishedIsNotAConnectionFailure(sharedRelay: false, viaFile: true, detached: true);
        await RunFinishedIsNotAConnectionFailure(sharedRelay: true, viaFile: true, detached: true);
        await AVanishedSeatFolderLeavesNoRosterListener();
        await ALateRunInProgressReasonRefinesTheGenericRejection();
        await AHandshakeRefusalInTheGenericReportIsNamed();
        await ALateModMismatchReasonRefinesTheGenericRejection();
        await SeatBuildMismatchIsItsOwnIssueWithItsOwnRemedy();
        await CaptureRefusalRetriesWithTheClassicRenderer();
        await ASeatThatCannotIsolateCloudSavesIsItsOwnIssue();
        await AHeartbeatWithoutTheCloudDeclarationStopsTheSeat();
        await ASilentSeatIsStoppedAtTheContactDeadline();
        await ASilentSeatThatJoinedIsNotBlamedOnCloudSaves();
        await ASilentSeatThatIsStillServingBlamesTheControlChannel();
        await ASilentSeatOnTheSharedRelayOutsideTheLobbyCarriesItsEvidence();
        await ASilentSeatOnTheSharedRelayThatJoinedKeepsTheAfterJoinIssue();
        await ARelayReadySeatThatNeverJoinsReportsStartupTimeout();
        SharedReadyTimeoutUsesTheLastSeatStatus();
        await ASeatWhoseReportIsBlockedStillJoinsThroughItsStatusFile();
        await EarlyProcessExitFailsTheAttempt();
        DefaultSeatShutdownGraceOutlastsTheSeatBackstop();
        await StalledShutdownIsForcedBeforeEnsureReturns();
        await RetryFencesOldGenerationAndEvictsTheOldPeer();
        await CleanLiveReuseUsesShortPath();
        await FailedKillQuarantinesTheSeatAgainstReleaseAndRetry();
        await ConcurrentReuseKeepsPerAttemptStepTotals();
        await BrowserDropCapturesAnAlreadyExitedProcess();
        await RetiredCleanupDoesNotEvictAgain();
        await AnUnreachedSeatNamesItsCauseOnTheHostRow();
    }

    /// <summary>
    /// The monitor's verdict reaching the host's OWN row — the wiring, not the pieces.
    /// </summary>
    /// <remarks>
    /// The shape seen live: the join completes, the browser is redirected, and the device
    /// cannot open the seat's port. The host's loopback probe of that seat SUCCEEDS, so nothing host-side is
    /// wrong and the only cause left is the network path. The phone previously reported that cause while
    /// the panel showed <c>browser-transport-lost</c>. The settling delay is driven off an
    /// injected clock; twenty seconds of wall time in a unit suite is not a test.
    /// </remarks>
    private static async Task AnUnreachedSeatNamesItsCauseOnTheHostRow()
    {
        var id = BeginAttempt();
        var time = new AdvanceableTime();
        var process = new FakeProcess(37);
        var manager = new HeadlessClientManager(_ => process, (_, _) => Task.FromResult(true), seatNoticeTime: time, registerProcessExit: false);
        manager.ConfigureConnectionMonitoring(_ => true, () => 12345);
        using var _manager = manager;
        try
        {
            var pending = manager.EnsureHeadlessAsync(id, "unreached", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "unreached-token");
            var port = HeadlessClientManager.SlotToPort(control.Slot);
            // A seat that is up, bound where the host expects it, in the lobby — and that has seen nothing at all
            // arrive from off this machine. The affirmative zero is what the network-path cause rests on.
            void Heartbeat(long sequence, long arrivals) => HeadlessConnectionControl.Shared.Observe(
                "unreached-token", control.Generation,
                new HeadlessConnectionStatus(sequence, "Connecting", null, null, 0, port, arrivals, CloudSaveIsolated: true));
            Heartbeat(1, 0);
            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) == port, "the join completes and the browser is redirected");

            // Inside the settling window nothing is said, on either surface.
            Heartbeat(2, 0);
            await Task.Delay(400);
            Assert(ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id).Issue is null,
                "a seat that has only just become unreachable is not yet an accusation");

            time.Advance(SeatNoticeSpeaker.NetworkPathSettlingDelay + TimeSpan.FromSeconds(1));
            await WaitUntilAsync(
                () => ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id).Issue?.Code
                    == SeatReadinessVerdict.NetworkPathCode,
                "the host row to carry the seat's own verdict");
            var issue = ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id).Issue!;
            Assert(issue.IsWarning && issue.Outcome == ConnectionIssueOutcome.Degraded,
                "…as a warning: the seat is alive and the join completed, so the row must stay live");
            Assert(ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id).Stage
                != ConnectionStage.Failed, "…and the session is not moved to Failed underneath a running seat");

            // The device gets through: the accusation comes off the row rather than sitting there being wrong.
            Heartbeat(3, 4);
            await WaitUntilAsync(
                () => ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id).Issue is null,
                "the host row to withdraw a cause that stopped holding");
        }
        finally { CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    private static async Task RequiresHttpMembershipAndAuthenticatedStatus()
    {
        var id = BeginAttempt();
        var member = false;
        var httpReady = false;
        var process = new FakeProcess(31);
        using var manager = NewManager(_ => process, () => member, () => httpReady);
        try
        {
            var pending = manager.EnsureHeadlessAsync(id, "gating", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "gating-token");

            HeadlessConnectionControl.Shared.Observe("gating-token", control.Generation,
                new HeadlessConnectionStatus(1, "Connecting", null, null, 1, CloudSaveIsolated: true));
            await Task.Delay(100);
            Assert(!pending.IsCompleted, "HTTP false or host membership false must not redirect");

            member = true;
            await Task.Delay(100);
            Assert(!pending.IsCompleted, "host membership without the HTTP listener must not redirect");

            httpReady = true;
            HeadlessConnectionControl.Shared.Observe("gating-token", control.Generation,
                new HeadlessConnectionStatus(2, "Connecting", null, null, 1, CloudSaveIsolated: true));
            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) == HeadlessClientManager.SlotToPort(control.Slot),
                "a fresh authenticated report, membership, and HTTP listener make the child redirectable");
        }
        finally { CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    private static async Task HealthyChildDoesNotCompleteBeforeBrowserAcknowledgement()
    {
        var id = BeginAttempt();
        var process = new FakeProcess(32);
        using var manager = NewManager(_ => process, () => true, () => true);
        try
        {
            var pending = manager.EnsureHeadlessAsync(id, "ack", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "ack-token");
            HeadlessConnectionControl.Shared.Observe("ack-token", control.Generation,
                new HeadlessConnectionStatus(1, "Connecting", null, null, 1, CloudSaveIsolated: true));
            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) is not null, "healthy child becomes redirectable");

            var row = ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id);
            Assert(row.Stage != ConnectionStage.Complete,
                "host membership and child liveness never substitute for the source browser first-frame acknowledgement");
        }
        finally { CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    // The join wait proves LOBBY membership; the monitor that runs for the seat's whole life afterwards asks the
    // cheaper peer probe instead, and must stop asking the lobby-membership one (a roster read in the mod).
    private static async Task MonitorAsksThePeerProbeOnceJoined()
    {
        var id = BeginAttempt();
        var process = new FakeProcess(330);
        var lobbyChecks = 0;
        var peerChecks = 0;
        using var manager = new HeadlessClientManager(_ => process, (_, _) => Task.FromResult(true), registerProcessExit: false);
        manager.ConfigureConnectionMonitoring(
            _ => { Interlocked.Increment(ref lobbyChecks); return true; },
            () => 12345,
            _ => { Interlocked.Increment(ref peerChecks); return true; });
        try
        {
            var pending = manager.EnsureHeadlessAsync(id, "peer-probe", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "peer-probe-token");
            HeadlessConnectionControl.Shared.Observe("peer-probe-token", control.Generation,
                new HeadlessConnectionStatus(1, "Connecting", null, null, 0, CloudSaveIsolated: true));
            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) is not null, "the seat joins");
            var lobbyChecksAtJoin = Volatile.Read(ref lobbyChecks);
            Assert(lobbyChecksAtJoin > 0, "the join wait asks lobby membership");
            await Task.Delay(700);
            Assert(Volatile.Read(ref peerChecks) >= 2, "the monitor asks the peer probe on its ticks");
            Assert(Volatile.Read(ref lobbyChecks) == lobbyChecksAtJoin, "the monitor no longer asks lobby membership");
        }
        finally { CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    private static async Task FailureDuringListenerProbeRefusesRedirect()
    {
        var id = BeginAttempt();
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new FakeProcess(321);
        using var manager = new HeadlessClientManager(
            _ => process,
            async (_, _) => { probeEntered.TrySetResult(); await finishProbe.Task; return true; }, registerProcessExit: false);
        manager.ConfigureConnectionMonitoring(_ => true, () => 12345);
        try
        {
            var pending = manager.EnsureHeadlessAsync(id, "probe-race", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "probe-race-token");
            HeadlessConnectionControl.Shared.Observe("probe-race-token", control.Generation,
                new HeadlessConnectionStatus(1, "Connecting", null, null, 0, CloudSaveIsolated: true));
            await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            HeadlessConnectionControl.Shared.Observe("probe-race-token", control.Generation,
                new HeadlessConnectionStatus(2, "Failed", "late-native-failure", "failed while listener was probed", 0, CloudSaveIsolated: true));
            process.Exit();
            finishProbe.TrySetResult();

            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) is null,
                "a terminal status arriving inside the listener probe cannot redirect the browser");
        }
        finally { CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    private static async Task MembershipChangeDuringListenerProbeKeepsWaiting()
    {
        var id = BeginAttempt();
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new FakeProcess(322);
        var member = true;
        using var manager = new HeadlessClientManager(_ => process,
            async (_, _) => { probeEntered.TrySetResult(); await finishProbe.Task; return true; }, registerProcessExit: false);
        manager.ConfigureConnectionMonitoring(_ => member, () => 12345);
        try
        {
            var pending = manager.EnsureHeadlessAsync(id, "membership-race", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "membership-race-token");
            HeadlessConnectionControl.Shared.Observe("membership-race-token", control.Generation,
                new HeadlessConnectionStatus(1, "Connecting", null, null, 0, CloudSaveIsolated: true));
            await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            member = false;
            finishProbe.TrySetResult();
            await Task.Delay(300);
            Assert(!pending.IsCompleted && !process.HasExited, "lost readiness keeps waiting without a redirect or terminal cleanup");
            Assert(ConnectionRegistry.Shared.Snapshot().Rows.Single().Issue is null, "a transient membership observation is not invented as an error");
            member = true;
            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) is not null, "readiness may recover within the same attempt deadline");
        }
        finally { finishProbe.TrySetResult(); CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    private static async Task NativeFailureRetainsItsCauseWhenChildExits()
    {
        var id = BeginAttempt();
        var process = new FakeProcess(33);
        using var manager = NewManager(_ => process, () => false, () => true);
        try
        {
            var pending = manager.EnsureHeadlessAsync(id, "native-failure", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "native-token");
            HeadlessConnectionControl.Shared.Observe("native-token", control.Generation,
                new HeadlessConnectionStatus(1, "Failed", "native-network-error", "precise native cause", 0, CloudSaveIsolated: true));
            process.Exit(); // models the child's own graceful failure backstop.

            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) is null, "native failure refuses a redirect");
            Assert(!process.Killed, "an already-exited child is not force-killed during cleanup");
            var report = ConnectionRegistry.Shared.BuildReport(id) ?? "";
            Assert(report.Contains("precise native cause", StringComparison.Ordinal),
                "the native failure detail remains the primary diagnostic after cleanup");
        }
        finally { CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    // A seat's folder can be removed while its monitor starts. The monitor then ends, with its roster subscription.
    private static async Task AVanishedSeatFolderLeavesNoRosterListener()
    {
        var id = BeginAttempt();
        var dir = Path.Combine(Path.GetTempPath(), "couch-seat-vanished-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, HeadlessUserDirSeeder.CouchCoopDirName));
        var folder = Path.Combine(dir, HeadlessUserDirSeeder.CouchCoopDirName);
        var vanished = new TaskCompletionSource<CouchCoop.Mod.Runtime.CouchCoopRosterObserver>(TaskCreationOptions.RunContinuationsAsynchronously);
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RosterRead = () => new CouchCoop.Mod.Contracts.RosterFacts(
                CouchCoop.Mod.Contracts.RosterRootScenes.CharacterSelect,
                new CouchCoop.Mod.Contracts.RosterLobby("host", "p:1", false,
                    [new CouchCoop.Mod.Contracts.RosterLobbySeat("p:1002", "vanished", null, true)], []),
                null),
        };
        using var manager = new HeadlessClientManager(_ => new FakeProcess(46), (_, _) => Task.FromResult(true),
            sharedRelay: true, registerProcessExit: false);
        manager.ConfigureConnectionMonitoring(_ => true, () => 12345);
        try
        {
            HeadlessClientManager.BeforeSeatStatusWatchForTest = (watched, roster) =>
            {
                if (watched != folder) return;
                Directory.Delete(dir, recursive: true);
                vanished.TrySetResult((CouchCoop.Mod.Runtime.CouchCoopRosterObserver)roster);
            };
            await CouchCoopGameFactsTests.WithSourceAsync(facts, async () =>
            {
                var pending = manager.EnsureHeadlessAsync(id, "vanished", CancellationToken.None);
                var control = await WaitForControlAsync(id);
                var seat = manager.CaptureSeatStatusFile(control.Slot, dir)!.Value;
                HeadlessConnectionControl.Shared.Observe(seat.Token, control.Generation, new HeadlessConnectionStatus(1,
                    "Connecting", null, null, 1, HeadlessClientManager.SlotToPort(control.Slot),
                    CloudSaveIsolated: true, RelayReady: true));
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
                var listener = await vanished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                for (var waited = Stopwatch.StartNew(); waited.ElapsedMilliseconds < 5000 && !listener.Stopped;)
                    await Task.Delay(10);
                Assert(listener.Stopped, "a monitor that could not start keeps no roster listener");
            });
        }
        finally
        {
            HeadlessClientManager.BeforeSeatStatusWatchForTest = null;
            CleanupControl(id);
            ConnectionRegistry.Shared.Clear();
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task RunFinishedIsNotAConnectionFailure(bool sharedRelay, bool viaFile = false, bool detached = false)
    {
        var id = BeginAttempt();
        var registry = ConnectionRegistry.Shared;
        // The previous attempt had the same transport symptom, but belongs to a different attempt.
        registry.BindProcess(id, null, 99);
        registry.Fail(id, "browser-transport-lost", "Previous attempt failed", "Retry");
        registry.BeginAttempt(id);
        var previousIssue = registry.Snapshot().Rows.Single(row => row.Id != id).Id;
        var process = new HostSeatExitTests.Child(2, Environment.ProcessId);
        var dir = Path.Combine(Path.GetTempPath(), "couch-seat-finished-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, HeadlessUserDirSeeder.CouchCoopDirName));
        using var manager = new HeadlessClientManager(_ => process, (_, _) => Task.FromResult(true),
            sharedRelay: sharedRelay, registerProcessExit: false);
        manager.ConfigureConnectionMonitoring(_ => true, () => 12345);
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RosterRead = () => new CouchCoop.Mod.Contracts.RosterFacts(
                CouchCoop.Mod.Contracts.RosterRootScenes.CharacterSelect,
                new CouchCoop.Mod.Contracts.RosterLobby("host", "p:1", false,
                    [new CouchCoop.Mod.Contracts.RosterLobbySeat("p:1002", "completed", null, true)], []),
                null),
        };
        try
        {
            await CouchCoopGameFactsTests.WithSourceAsync(facts, async () =>
            {
                var pending = manager.EnsureHeadlessAsync(id, "completed", CancellationToken.None);
                var control = await WaitForControlAsync(id);
                var seat = manager.CaptureSeatStatusFile(control.Slot, dir)!.Value;
                SeatStatusFile.PathOverride = () => seat.StatusPath;
                var port = HeadlessClientManager.SlotToPort(control.Slot);
                var heartbeat = new HeadlessConnectionStatus(1, "Connecting", null, null, 1, port,
                    CloudSaveIsolated: true, RelayReady: true);
                HeadlessConnectionControl.Shared.Observe(seat.Token, control.Generation, heartbeat);
                Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) == port, "the seat joins the host");
                var attempt = registry.AttemptId(id);
                registry.Advance(id, ConnectionStage.LoadingView);
                registry.Presented(id, attempt);
                Assert(registry.Snapshot().Rows.Single(row => row.Id == id).Stage == ConnectionStage.Complete,
                    "the joined browser presented its view");
                Assert(registry.ClientViewError(id, attempt, "browser-transport-lost", "socket closed"),
                    "a browser that missed the reload envelope reports a drop before the terminal status arrives");
                Assert(registry.Snapshot().Rows.Single(row => row.Id == id).Issue?.Code == "browser-transport-lost",
                    "the provisional view error is recorded on the current attempt");

                if (detached)
                {
                    await manager.FinishReportedFailureAsync(id);
                    Assert(!process.HasExited && process.Signals == 0 && process.Kills == 0,
                        "the healthy seat survives browser failure cleanup");
                    registry.Disconnected(id);
                    manager.MarkDetached(id);
                    Assert(registry.Snapshot().Rows.Any(row => !row.IsLive && row.Attempt?.AttemptId == attempt
                        && row.Issue?.Code == "browser-transport-lost"), "the completed attempt's failure is archived");
                }

                var finished = heartbeat with { Sequence = 2, NativePhase = "Disconnected",
                    ErrorCode = HeadlessDisconnectReason.RunFinishedCode };
                if (viaFile)
                {
                    // The terminal POST alone failed. The previous HTTP report is still fresh when the
                    // process exits, so the final status must be recovered before declaring a failure.
                    Assert(SeatStatusFile.TryWrite(finished, seat.Token, control.Generation),
                        "the seat can leave its terminal status in the fallback file");
                    process.Exit();
                    await Task.WhenAll(manager.FinishReportedFailureAsync(id), process.Disposed.Task)
                        .WaitAsync(TimeSpan.FromSeconds(2));
                }
                else
                {
                    Assert(HeadlessConnectionControl.Shared.Observe(seat.Token, control.Generation, finished).Accepted,
                        "the terminal completion report is authenticated");
                    Assert(HeadlessConnectionControl.Shared.Observe(seat.Token, control.Generation,
                        finished with { Sequence = 3 }).Accepted, "the seat can still flush status during its exit");
                }
                Assert(manager.DescribeSeats().Single(seat => seat.NetId == 1002).RunFinished,
                    "the completion report immediately marks the seat");
                var rows = registry.Snapshot().Rows;
                Assert(rows.Count == (detached ? 1 : 2) && rows.All(row => row.Attempt?.AttemptId != attempt)
                    && registry.AttemptId(id) is null,
                    "the run completion retires the attempt and retracts its archived failure");
                Assert(rows.Single(row => row.Id != id).Id == previousIssue,
                    "the previous attempt's unrelated failure remains retained");
                Assert(!registry.ClientViewError(id, attempt, "browser-transport-lost", null),
                    "a delayed view error for the completed attempt is ignored");
                Assert(manager.Release(id) is null && process.Signals == 0 && process.Kills == 0,
                    "browser teardown cannot interrupt the seat's final messages");
                process.Exit();
                await process.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
                var seatAfterExit = manager.DescribeSeats().Single(seat => seat.NetId == 1002);
                Assert(seatAfterExit.RunFinished && !seatAfterExit.ProcessLive && process.Kills == 0 && process.Signals == 0,
                    "the finished marker survives process disposal without an early signal or kill");
                Assert(HeadlessConnectionControl.Shared.Snapshot(control.Slot, control.Generation) is null,
                    "the control registration is retired when the process exits");

                manager.ReapDetachedSlots();
                Assert(!manager.DescribeSeats().Single(seat => seat.NetId == 1002).RunFinished,
                    "leaving both run and lobby clears the finished marker");
                registry.Disconnected(id);
                registry.HostingEnded();
                Assert(registry.Snapshot().Rows.Single().Id == previousIssue,
                    "only the previous attempt's unrelated failure remains after hosting ends");
            });
        }
        finally
        {
            SeatStatusFile.PathOverride = null;
            CleanupControl(id);
            ConnectionRegistry.Shared.Clear();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    // A seat that loaded a different copy of CouchCoop than the host reports it and exits at mod init,
    // before it has a network connection to be rejected from. That is a DIFFERENT failure from a native
    // rejection and has a different remedy — remove one of the two installed copies of the mod — so the
    // host must not fold it into `native-join-rejected`, whose next action ("check that game and mod
    // versions match") is the exact advice the player has already followed.
    // The seat reports the drop TWICE and the two reports are not equally good: its transport publishes a
    // generic "the connection failed" first, and the game's own disconnect handler follows with the reason the
    // host actually gave. The host recorded the first and kept it (`??=`), so a seat the host turned away
    // because its run had already begun was shown as a generic native rejection — "check that game and mod
    // versions match", which is neither true nor actionable for a run the player is simply not in.
    private static async Task ALateRunInProgressReasonRefinesTheGenericRejection()
    {
        var id = BeginAttempt();
        var process = new FakeProcess(38);
        using var manager = NewManager(_ => process, () => false, () => true);
        try
        {
            var pending = manager.EnsureHeadlessAsync(id, "late-reason", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "late-reason-token");

            HeadlessConnectionControl.Shared.Observe("late-reason-token", control.Generation,
                new HeadlessConnectionStatus(1, "Failed", "native-network-error", "the socket went away", 0, CloudSaveIsolated: true));
            var generic = ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id).Issue;
            Assert(generic?.Code == "native-join-rejected", "the generic drop lands first, as it does in the field");

            HeadlessConnectionControl.Shared.Observe("late-reason-token", control.Generation,
                new HeadlessConnectionStatus(2, "Failed", HeadlessDisconnectReason.RunInProgressCode,
                    "The host's game refused the connection with RunInProgress.", 0, CloudSaveIsolated: true));
            process.Exit();

            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) is null, "the refused seat still refuses a redirect");
            var row = ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id);
            Assert(row.Issue?.Code == HeadlessDisconnectReason.RunInProgressCode,
                "the specific reason REPLACES the generic one the host had already written down");
            Assert(row.Issue!.Action.Contains("reload the saved run", StringComparison.OrdinalIgnoreCase),
                "…and carries the only remedy there is");
            Assert(!row.Issue.Action.Contains("versions match", StringComparison.Ordinal),
                "…not the version advice that fits a mismatch and nothing else");
        }
        finally { CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    // The Windows field shape (game v0.111): a mod failed to initialise in the seat, and the host's game refused
    // it at the join handshake. The seat never connected, so the only report is the GENERIC network error, with
    // the game's rendered reason as its detail. The host has to read the detail to name the cause, or the panel
    // says "the player game lost its connection" about a seat that never had one.
    private static async Task AHandshakeRefusalInTheGenericReportIsNamed()
    {
        var id = BeginAttempt();
        var process = new FakeProcess(39);
        using var manager = NewManager(_ => process, () => false, () => true);
        try
        {
            const string rendered = "ConnectionFailureReason VersionMismatch False";
            var pending = manager.EnsureHeadlessAsync(id, "content-mismatch", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "content-mismatch-token");
            HeadlessConnectionControl.Shared.Observe("content-mismatch-token", control.Generation,
                new HeadlessConnectionStatus(1, "Failed", HeadlessDisconnectReason.NativeNetworkErrorCode, rendered, 0,
                    CloudSaveIsolated: true));
            process.Exit();

            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) is null, "the refused seat refuses a redirect");
            var row = ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id);
            Assert(row.Issue?.Code == HeadlessDisconnectReason.GameContentMismatchCode,
                $"a generic report whose detail names the handshake refusal is that refusal (got {row.Issue?.Code})");
            Assert(row.Issue!.Detail == rendered, "…and keeps the seat's raw detail as its evidence");
            Assert(row.Issue.Action.Contains("own log", StringComparison.Ordinal)
                    && !row.Issue.Summary.Contains("lost its connection", StringComparison.Ordinal),
                "…and points at the player's log, not at a lost connection");
        }
        finally { CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    // The same refinement as the run-in-progress one above, for the handshake's mod refusal: the generic drop is
    // recorded first, and the specific reason must still be allowed to replace it.
    private static async Task ALateModMismatchReasonRefinesTheGenericRejection()
    {
        var id = BeginAttempt();
        var process = new FakeProcess(40);
        using var manager = NewManager(_ => process, () => false, () => true);
        try
        {
            var pending = manager.EnsureHeadlessAsync(id, "late-mod-mismatch", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "late-mod-token");

            HeadlessConnectionControl.Shared.Observe("late-mod-token", control.Generation,
                new HeadlessConnectionStatus(1, "Failed", "native-network-error", "the socket went away", 0, CloudSaveIsolated: true));
            var generic = ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id).Issue;
            Assert(generic?.Code == "native-join-rejected", "the generic drop lands first");

            HeadlessConnectionControl.Shared.Observe("late-mod-token", control.Generation,
                new HeadlessConnectionStatus(2, "Failed", HeadlessDisconnectReason.ModMismatchCode,
                    "ConnectionFailureReason ModMismatch False", 0, CloudSaveIsolated: true));
            process.Exit();

            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) is null, "the refused seat still refuses a redirect");
            var row = ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id);
            Assert(row.Issue?.Code == HeadlessDisconnectReason.ModMismatchCode,
                "the mod refusal REPLACES the generic one the host had already written down");
            Assert(!row.Issue!.Action.Contains("versions match", StringComparison.Ordinal),
                "…and does not carry the generic version advice");
        }
        finally { CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    private static async Task SeatBuildMismatchIsItsOwnIssueWithItsOwnRemedy()
    {
        var id = BeginAttempt();
        var process = new FakeProcess(37);
        using var manager = NewManager(_ => process, () => false, () => true);
        try
        {
            const string detail = "Host CouchCoop build: 1.0.0+aaa. This player's game loaded CouchCoop build: "
                + "0.1.1+snapshot.bbb, from: /steamapps/workshop/content/2868840/3800644054/CouchCoop.Mod.dll.";
            var pending = manager.EnsureHeadlessAsync(id, "build-mismatch", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "mismatch-token");
            HeadlessConnectionControl.Shared.Observe("mismatch-token", control.Generation,
                new HeadlessConnectionStatus(1, "Failed", HeadlessSeatBuildGuard.MismatchErrorCode, detail, 0, CloudSaveIsolated: true));
            process.Exit(); // the guard force-exits right after its report lands.

            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) is null, "a mismatched seat refuses a redirect");

            var row = ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id);
            Assert(row.Issue?.Code == HeadlessClientManager.SeatBuildMismatchCode,
                "the mismatch gets its own issue code rather than the generic native rejection");
            Assert(row.Issue!.Action.Contains("Workshop", StringComparison.Ordinal),
                "the next action names the real remedy (remove one of the two installed copies)");
            Assert(!row.Issue.Action.Contains("versions match", StringComparison.Ordinal),
                "…and not the generic version advice a player has already acted on");

            var report = ConnectionRegistry.Shared.BuildReport(id) ?? "";
            Assert(report.Contains("workshop/content/2868840", StringComparison.Ordinal),
                "the report carries the assembly path that names WHICH copy the seat loaded");
            Assert(report.Contains("modVersion:", StringComparison.Ordinal),
                "…beside the host's own build, so both sides are in one report");
        }
        finally { CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    private static async Task CaptureRefusalRetriesWithTheClassicRenderer()
    {
        var id = BeginAttempt();
        Guid retryId = Guid.Empty;
        var directory = Path.Combine(Path.GetTempPath(), "couch-capture-refusal-" + Guid.NewGuid().ToString("N"));
        var launches = new List<bool>();
        var processes = new List<FakeProcess>();
        var member = false;
        var probe = new RenderCaptureLoadProbe(false, _ => throw new Exception(), _ => throw new Exception());
        HeadlessClientManager? manager = null;
        manager = new HeadlessClientManager(slot =>
        {
            var psi = new System.Diagnostics.ProcessStartInfo();
            StreamingSeatLaunch.ClearInherited(psi);
            manager!.ApplyStreamingSeatLocked(slot, psi, directory);
            launches.Add(psi.Environment.ContainsKey(StreamingSeatRole.EnvironmentVariable));
            var process = new FakeProcess(38 + processes.Count);
            processes.Add(process);
            return process;
        }, (_, _) => Task.FromResult(true), streamingConfig: new("/capture/render_stream_capture.gdextension", "/capture/calibration"),
            captureLoadProbe: probe, registerProcessExit: false);
        // A free hub port, not the slot's fixed band port: a running game may hold that one.
        manager.StreamingHubPortForSlot = _ => TestPorts.ReserveEphemeralPort(System.Net.IPAddress.Any);
        manager.ConfigureConnectionMonitoring(_ => member, () => 12345);
        try
        {
            const string detail = "load status=Failed path=/capture/render_stream_capture.gdextension; Windows error 4551";
            var pending = manager.EnsureHeadlessAsync(id, "capture-refusal", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "capture-refusal-token");
            HeadlessConnectionControl.Shared.Observe("capture-refusal-token", control.Generation,
                new HeadlessConnectionStatus(1, "Failed", StreamingSeatRole.CaptureRefusedErrorCode, detail, 0));
            processes.Single().Exit();
            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) is null, "refused capture never redirects");
            var issue = ConnectionRegistry.Shared.Snapshot().Rows.Single(row => row.Id == id).Issue!;
            Assert(issue.Code == HeadlessClientManager.SeatCaptureRefusedCode && issue.Detail == detail,
                "capture refusal keeps its own issue and seat detail even before cloud isolation is declared");
            Assert(issue.Summary == "This player's game couldn't load the new renderer."
                && issue.Action == "Retry — the next attempt uses the classic renderer.", "capture refusal names the retry remedy");
            Assert(manager.RenderStreamLanOffer(null) is null && manager.RenderStreamUnavailableReason == "native-load-blocked",
                "seat refusal disables subsequent streaming offers");

            retryId = BeginAttempt();
            member = true;
            var retry = manager.EnsureHeadlessAsync(retryId, "capture-refusal", CancellationToken.None);
            var next = await WaitForControlAsync(retryId);
            RegisterKnown(next, retryId, "capture-retry-token");
            HeadlessConnectionControl.Shared.Observe("capture-retry-token", next.Generation,
                new HeadlessConnectionStatus(1, "Connecting", null, null, 1, CloudSaveIsolated: true));
            Assert(await retry.WaitAsync(TimeSpan.FromSeconds(2)) is not null, "classic retry becomes ready");
            Assert(launches.SequenceEqual([true, false]), "retry launches without the streaming seat flag");
        }
        finally
        {
            manager.Dispose();
            CleanupControl(id);
            if (retryId != Guid.Empty) CleanupControl(retryId);
            ConnectionRegistry.Shared.Clear();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    // The seat ran our guard, could not close every path into the host account's Steam Cloud save storage, said
    // so, and exited. That is not a native rejection and not a build mismatch: it is a refusal about the PLAYER'S
    // SAVES, and the report has to carry which paths were left open so a support answer is possible at all.
    private static async Task ASeatThatCannotIsolateCloudSavesIsItsOwnIssue()
    {
        var id = BeginAttempt();
        var process = new FakeProcess(39);
        using var manager = NewManager(_ => process, () => false, () => true);
        try
        {
            const string detail = "CouchCoop could not close 1 of 12 paths by which this player's game could "
                + "write into the Steam Cloud save storage of the Steam account running the host. Left open: "
                + "SteamRemoteSaveStore.ForgetFile(String) does not resolve against the installed STS2 assemblies.";
            var pending = manager.EnsureHeadlessAsync(id, "cloud-isolation", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "cloud-isolation-token");
            // Exactly what the guard sends: its own code, and the declaration NOT made — it is reporting that it
            // does not have the guarantee.
            HeadlessConnectionControl.Shared.Observe("cloud-isolation-token", control.Generation,
                new HeadlessConnectionStatus(1, "Failed", HeadlessSeatCloudIsolationGuard.FailureErrorCode, detail, 0));
            process.Exit(); // the guard force-exits right after its report lands.

            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) is null, "a seat that cannot isolate its saves refuses a redirect");
            var row = ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id);
            Assert(row.Issue?.Code == HeadlessClientManager.SeatCloudIsolationCode,
                "the refusal gets its own issue code rather than the generic native rejection");
            Assert(!row.Issue!.Action.Contains("versions match", StringComparison.Ordinal),
                "…and not the generic version advice, which has nothing to do with saves");
            var report = ConnectionRegistry.Shared.BuildReport(id) ?? "";
            Assert(report.Contains("ForgetFile", StringComparison.Ordinal),
                "the report keeps the seat's own list of the write paths it could not close");
        }
        finally { CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    // The other half, and the one that covers a seat OUR CODE IS NOT RUNNING IN: something authenticated is
    // heartbeating on that slot and it does not declare the isolation. The host must not spend the readiness
    // deadline on it — the process it is waiting for has the host account's cloud storage attached.
    private static async Task AHeartbeatWithoutTheCloudDeclarationStopsTheSeat()
    {
        var id = BeginAttempt();
        var process = new FakeProcess(41);
        using var manager = NewManager(_ => process, () => true, () => true);
        try
        {
            var started = Stopwatch.GetTimestamp();
            var pending = manager.EnsureHeadlessAsync(id, "undeclared", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "undeclared-token");
            // A perfectly ordinary healthy heartbeat — except that it says nothing about cloud saves.
            HeadlessConnectionControl.Shared.Observe("undeclared-token", control.Generation,
                new HeadlessConnectionStatus(1, "Connecting", null, null, 1,
                    HeadlessClientManager.SlotToPort(control.Slot)));
            process.Exit();

            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(9)) is null,
                "an undeclared seat is never redirected to, however healthy it otherwise looks");
            Assert(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30),
                "…and it is stopped on the heartbeat, not left to the 75-second readiness deadline");
            var row = ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id);
            Assert(row.Issue?.Code == HeadlessClientManager.SeatCloudIsolationCode,
                "a heartbeat with no declaration is the cloud-isolation issue, not a native rejection");
            Assert(row.Issue!.Detail == HeadlessClientManager.UndeclaredCloudIsolationDetail,
                "…whose detail says what was missing rather than describing a failure that did not happen");
        }
        finally { CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    // And the case where nothing is heartbeating at all, because CouchCoop never loaded in that process: a
    // deadline of its own, far short of the readiness one. NOTE what this does not prove — see
    // HeadlessClientManager.DefaultSeatContactTimeoutSeconds: an unmodded game runs its cloud sync inside this
    // window, so the deadline shrinks the exposure rather than removing it.
    //
    // THE MEMBERSHIP PROBE IS `false` ON PURPOSE, and this pair of tests is the reason the argument matters.
    // A silent seat outside the lobby gives the host no confirmation that its cloud saves are isolated.
    private static async Task ASilentSeatIsStoppedAtTheContactDeadline()
    {
        var row = await AssertSilentSeatAtContactDeadline(
            member: false,
            serving: true,
            expectedCode: HeadlessClientManager.SeatCloudIsolationCode,
            expectedDetailFragment: "cannot confirm CouchCoop is running",
            because: "a silent seat the lobby never listed is the cloud-isolation issue");
        Assert(row.Issue!.Detail!.Contains(
                "not made (this player's game is outside the host's lobby)", StringComparison.Ordinal),
            "the report explains why the host did not probe a seat outside the lobby");
    }

    // The mirror image, and the one that split exists for: the lobby HAS this seat, so CouchCoop demonstrably
    // ran in it (only our patch could have made it join) and the cloud isolation guard demonstrably passed
    // (it runs before that patch and exits the process on failure). Calling that a cloud-save risk was a false
    // alarm on the one subject where a false alarm costs the most.
    //
    // …AND THIS SEAT IS ALSO UNREACHABLE on its own port, which is what now earns the "stopped responding"
    // wording. The leg below is the same silence from a seat that is provably still serving.
    private static Task ASilentSeatThatJoinedIsNotBlamedOnCloudSaves()
        => AssertSilentSeatAtContactDeadline(
            member: true,
            serving: false,
            expectedCode: HeadlessClientManager.SeatSilentAfterJoinCode,
            expectedDetailFragment: "joined the host's lobby",
            because: "a silent seat the lobby lists and the host cannot reach is a seat that joined and stopped");

    /// <summary>
    /// The field shape: the seat joined, bound its port and was still answering — and the host
    /// called it a startup timeout for 75 seconds because the ONE fact it needed was on the channel that was
    /// broken. It must now be a cause of its own, and must not carry either of the two wrong stories: that the
    /// seat stopped, or that another mod is at fault.
    /// </summary>
    private static async Task ASilentSeatThatIsStillServingBlamesTheControlChannel()
    {
        var row = await AssertSilentSeatAtContactDeadline(
            member: true,
            serving: true,
            expectedCode: HeadlessClientManager.SeatControlBlockedCode,
            expectedDetailFragment: "could not report a single status",
            because: "a silent seat that is still serving is named as a blocked control channel");
        var issue = row.Issue!;
        Assert(!issue.Summary.Contains("stopped responding", StringComparison.OrdinalIgnoreCase)
                && !issue.Detail!.Contains("other mod", StringComparison.OrdinalIgnoreCase)
                && !issue.Detail.Contains("another installed mod", StringComparison.OrdinalIgnoreCase),
            "…and never tells the operator a running seat stopped, or sends them hunting another mod");
        Assert(issue.Detail!.Contains("127.0.0.1", StringComparison.Ordinal)
                && issue.Action.Contains("this computer", StringComparison.OrdinalIgnoreCase),
            "…and names the wire it is actually about: this computer, talking to itself");
        // The ban is on the PLACES that cannot be involved, not on the word "network": the remedy legitimately
        // names network-filtering software ON THIS COMPUTER. An `||` over both of these passed for the wrong
        // reason and would have gone on passing with "check your router" in the copy.
        foreach (var elsewhere in new[] { "router", "Wi-Fi", "internet" })
        {
            Assert(!issue.Action.Contains(elsewhere, StringComparison.OrdinalIgnoreCase),
                $"…and never sends anyone to their {elsewhere} for two processes on one machine");
        }
        Assert(issue.Detail.Contains("this host refused", StringComparison.Ordinal),
            "…and carries the refusal evidence that separates 'nothing arrived' from 'the host said no'");
        // BOTH channels, and this is what makes the cause honest now that there are two: this seat wrote no
        // status file either, so the automatic workaround was tried and found nothing.
        Assert(issue.Detail.Contains("status this player's game leaves in its own game folder", StringComparison.Ordinal)
                && issue.Detail.Contains("by either the direct report", StringComparison.Ordinal),
            "…and says the host also looked for the seat's own status record and had nothing from that either");
    }

    /// <summary>
    /// THE ONE THAT MATTERS: with the loopback report dead, the join still completes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Everything else about this failure — naming it, splitting it off the cloud-save accusation, telling the
    /// player's phone — leaves the player unable to play. A seat whose POST is filtered writes the same status
    /// into its own Godot user dir instead (<c>SeatStatusFile</c>), and the host reads it while it has nothing
    /// fresh. So this drives the real host loops with NOTHING ever observed over HTTP, and asserts the browser is
    /// redirected anyway.
    /// </para>
    /// <para>
    /// The real writer does the writing, keyed by the real token: <c>RegisterKnown</c> is deliberately NOT used
    /// here, because swapping the registered token for one the test knows would take the host's authentication
    /// out of exactly the path being tested. The seam is the manager's own, and the <c>FakeProcess</c> takes this
    /// process's pid so the record is genuinely "written by the process this host started".
    /// </para>
    /// </remarks>
    private static async Task ASeatWhoseReportIsBlockedStillJoinsThroughItsStatusFile()
    {
        var id = BeginAttempt();
        var process = new FakeProcess(Environment.ProcessId);
        var dir = Path.Combine(Path.GetTempPath(), "couch-seat-fallback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, HeadlessUserDirSeeder.CouchCoopDirName));
        using var manager = NewManager(_ => process, () => true, () => true);
        try
        {
            var pending = manager.EnsureHeadlessAsync(id, "blocked-report", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            var seat = manager.CaptureSeatStatusFile(control.Slot, dir)!.Value;
            SeatStatusFile.PathOverride = () => seat.StatusPath;
            var port = HeadlessClientManager.SlotToPort(control.Slot);

            // What HeadlessConnectionReporter does the moment its POST fails, at the cadence it does it.
            void Heartbeat(long sequence) => Assert(
                SeatStatusFile.TryWrite(
                    new HeadlessConnectionStatus(
                        sequence, "Connecting", null, null, 0, port, 1, CloudSaveIsolated: true),
                    seat.Token,
                    control.Generation),
                "the seat can leave its status where the host will look");

            Heartbeat(1);
            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(5)) == port,
                "a seat the host can only hear through its status file is still admitted and redirected to");
            Assert(HeadlessConnectionControl.Shared.Snapshot(control.Slot, control.Generation) is
                    { AcceptedCount: > 0, LastChannel: HeadlessStatusChannel.File },
                "…and the host records that the slow channel is what carried it");

            var report = ConnectionRegistry.Shared.BuildReport(id) ?? "";
            Assert(report.Contains("status file", StringComparison.Ordinal),
                "…so a support report from this machine says the direct report is being blocked on it");
            Assert(ConnectionRegistry.Shared.Snapshot().Rows.Single(row => row.Id == id).Issue?.Code
                    != HeadlessClientManager.SeatControlBlockedCode,
                "…and the seat is never failed for a channel the host worked around");

            // THE REPEATS. Past the join the monitor keeps looking, and a host that re-submitted a record it had
            // already taken would refuse itself — on the very counter the evidence tail reports. A seat this
            // host is carrying by file must also keep being HEARD, or the ten-second child-status-lost rule
            // would kill it moments after the fallback rescued it.
            var refusalsBefore = HeadlessConnectionControl.Shared.Refusals.Count;
            Heartbeat(2);
            await WaitUntilAsync(
                () => HeadlessConnectionControl.Shared.Snapshot(control.Slot, control.Generation)?.Status?.Sequence == 2,
                "the host to pick up the next record the seat writes", seconds: 6);
            Assert(HeadlessConnectionControl.Shared.Refusals.Count == refusalsBefore,
                "neither re-reading an unchanged record nor taking an advanced one costs the host a refusal");
            Assert(ConnectionRegistry.Shared.Snapshot().Rows.Single(row => row.Id == id).Issue?.Code
                    != "child-status-lost",
                "…and a seat the host can only hear by file is not then failed for going quiet");
        }
        finally
        {
            SeatStatusFile.PathOverride = null;
            CleanupControl(id);
            ConnectionRegistry.Shared.Clear();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    // THE SHARED RELAY IS THE PATH EVERY REAL SEAT TAKES (since the shared browser port), and it used to skip
    // the classifier above: a silent seat got a bare sentence with no evidence, so a field report could not say
    // whether CouchCoop had even run in it. Same two arms here — membership decides — with the control channel's
    // counts in the tail. The relay seat binds no port, so nothing is probed and the tail says why.
    private static async Task ASilentSeatOnTheSharedRelayOutsideTheLobbyCarriesItsEvidence()
    {
        var (row, probes) = await AssertSilentSharedSeatAtContactDeadline(member: false);
        Assert(row.Issue?.Code == HeadlessClientManager.SeatCloudIsolationCode,
            $"a silent relay seat the lobby never listed is the cloud-isolation issue (got {row.Issue?.Code})");
        var detail = row.Issue!.Detail!;
        Assert(detail.Contains("cannot confirm CouchCoop is running", StringComparison.Ordinal),
            "…with the classifier's wording, which says what the host cannot confirm rather than that it is absent");
        Assert(detail.Contains("Observed:", StringComparison.Ordinal)
                && detail.Contains("status reports this host refused from any process", StringComparison.Ordinal)
                && detail.Contains("by either the direct report", StringComparison.Ordinal),
            "…and the evidence tail with the control channel's counts and channels");
        Assert(detail.Contains("private relay", StringComparison.Ordinal), "…which says the seat is on the relay");
        Assert(probes == 0, "a seat outside the lobby is not probed");
    }

    private static async Task ASilentSeatOnTheSharedRelayThatJoinedKeepsTheAfterJoinIssue()
    {
        var (row, probes) = await AssertSilentSharedSeatAtContactDeadline(member: true);
        Assert(row.Issue?.Code == HeadlessClientManager.SeatSilentAfterJoinCode,
            $"a silent relay seat the lobby lists keeps the after-join issue (got {row.Issue?.Code})");
        var detail = row.Issue!.Detail!;
        Assert(detail.Contains("joined the host's lobby", StringComparison.Ordinal)
                && detail.Contains("Observed:", StringComparison.Ordinal)
                && detail.Contains("status reports this host refused from any process", StringComparison.Ordinal),
            "…with the classifier's detail and the evidence tail");
        Assert(!detail.Contains("could not reach its game view", StringComparison.Ordinal)
                && detail.Contains("no port of its own to ask", StringComparison.Ordinal),
            "…and it claims no probe of a port the relay seat never binds");
        Assert(probes == 0, "a relay seat's logical port is never probed");
        Assert(!row.Issue.Summary.Contains("Steam Cloud", StringComparison.Ordinal),
            "…and a seat that joined is never accused of touching the account's Steam Cloud saves");
    }

    private static async Task<(ConnectionStatusRow Row, int Probes)> AssertSilentSharedSeatAtContactDeadline(bool member)
    {
        var priorContact = Environment.GetEnvironmentVariable(HeadlessClientManager.SeatContactTimeoutEnvironmentVariable);
        var priorReady = Environment.GetEnvironmentVariable(HeadlessClientManager.SeatReadyTimeoutEnvironmentVariable);
        Environment.SetEnvironmentVariable(HeadlessClientManager.SeatContactTimeoutEnvironmentVariable, "1");
        Environment.SetEnvironmentVariable(HeadlessClientManager.SeatReadyTimeoutEnvironmentVariable, "60");
        // The relay path learns membership from the roster observer, not from the injected probe, so the roster
        // is what the test controls. Every slot is listed so the test does not depend on which one is allocated.
        var seats = member
            ? Enumerable.Range(2, 3).Select(slot => new CouchCoop.Mod.Contracts.RosterLobbySeat(
                CouchCoop.MirrorProtocol.Envelopes.MirrorSeatNetIds.ToPlayerId(HeadlessClientManager.SlotToNetId(slot)),
                "silent", null, true)).ToArray()
            : [];
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RosterRead = () => new CouchCoop.Mod.Contracts.RosterFacts(
                CouchCoop.Mod.Contracts.RosterRootScenes.CharacterSelect,
                new CouchCoop.Mod.Contracts.RosterLobby("host", "p:1", false, seats, []),
                null),
        };
        var id = BeginAttempt();
        var process = new FakeProcess(44);
        var probes = 0;
        using var manager = new HeadlessClientManager(
            _ => process,
            (_, _) => { Interlocked.Increment(ref probes); return Task.FromResult(true); },
            sharedRelay: true, registerProcessExit: false);
        manager.ConfigureConnectionMonitoring(_ => member, () => 12345);
        ConnectionStatusRow? row = null;
        try
        {
            await CouchCoopGameFactsTests.WithSourceAsync(facts, async () =>
            {
                var started = Stopwatch.GetTimestamp();
                var result = await manager.EnsureHeadlessAsync(id, "silent-relay", CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(20));
                Assert(result is null, "a relay seat that never says anything is not redirected to");
                Assert(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30),
                    "…and dies on the contact deadline rather than the readiness one");
            });
            row = ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id);
            var report = ConnectionRegistry.Shared.BuildReport(id) ?? "";
            var readiness = report.Split('\n').Single(line => line.StartsWith("join readiness: ", StringComparison.Ordinal));
            Assert(readiness.Contains("channel=none.", StringComparison.Ordinal),
                $"a silent relay seat has no delivering channel (got '{readiness.TrimEnd()}')");
            Assert(process.Killed, "the silent relay seat is actually terminated");
            return (row, Volatile.Read(ref probes));
        }
        finally
        {
            Environment.SetEnvironmentVariable(HeadlessClientManager.SeatContactTimeoutEnvironmentVariable, priorContact);
            Environment.SetEnvironmentVariable(HeadlessClientManager.SeatReadyTimeoutEnvironmentVariable, priorReady);
            CleanupControl(id);
            ConnectionRegistry.Shared.Clear();
        }
    }

    private static void SharedReadyTimeoutUsesTheLastSeatStatus()
    {
        var starting = new HeadlessConnectionStatus(1, "starting", null, null, 0,
            CloudSaveIsolated: true, RelayReady: true);
        var control = new HeadlessConnectionControlSnapshot(2, 1, Guid.Empty, starting, null, null, false);
        var noRelay = HeadlessClientManager.ClassifySharedReadyTimeout(
            control with { Status = starting with { RelayReady = false } }, fresh: true, member: false);
        Assert(noRelay.Code == "seat-relay-not-ready", "a seat that never confirms the relay reports a relay timeout");

        var stale = HeadlessClientManager.ClassifySharedReadyTimeout(control, fresh: false, member: false);
        Assert(stale.Code == "child-status-lost", "a ready relay with a stale heartbeat reports lost child status");

        var noIsolation = HeadlessClientManager.ClassifySharedReadyTimeout(
            control with { Status = starting with { CloudSaveIsolated = false } }, fresh: true, member: false);
        Assert(noIsolation.Code == SeatReadinessVerdict.StillStartingCode
                && noIsolation.Detail?.Contains("cloudIsolated=False", StringComparison.Ordinal) == true,
            "a fresh relay without cloud isolation reports a startup check timeout");

        var noJoin = HeadlessClientManager.ClassifySharedReadyTimeout(control, fresh: true, member: false);
        Assert(noJoin.Code == SeatReadinessVerdict.StillStartingCode
                && noJoin.Detail?.Contains("'starting'", StringComparison.Ordinal) == true,
            "a fresh relay outside the lobby names the starting phase in its startup timeout");

        var joining = HeadlessClientManager.ClassifySharedReadyTimeout(
            control with { Status = starting with { NativePhase = "connecting" } }, fresh: true, member: false);
        Assert(joining.Code == SeatReadinessVerdict.StillStartingCode
                && joining.Detail?.Contains("phase=Connecting", StringComparison.Ordinal) == true,
            "a fresh relay that started joining reports the Connecting phase in its startup timeout");

        var member = HeadlessClientManager.ClassifySharedReadyTimeout(
            control with { Status = starting with { NativePhase = "mod-init" } }, fresh: true, member: true);
        Assert(member.Code == SeatReadinessVerdict.StillStartingCode
                && member.Detail?.Contains("Host lobby membership was confirmed", StringComparison.Ordinal) == true,
            "a seat already in the lobby with an unready phase reports a startup check timeout");
    }

    private static async Task ARelayReadySeatThatNeverJoinsReportsStartupTimeout()
    {
        var priorContact = Environment.GetEnvironmentVariable(HeadlessClientManager.SeatContactTimeoutEnvironmentVariable);
        var priorReady = Environment.GetEnvironmentVariable(HeadlessClientManager.SeatReadyTimeoutEnvironmentVariable);
        var id = BeginAttempt();
        try
        {
            Environment.SetEnvironmentVariable(HeadlessClientManager.SeatContactTimeoutEnvironmentVariable, "1");
            Environment.SetEnvironmentVariable(HeadlessClientManager.SeatReadyTimeoutEnvironmentVariable, "2");
            var facts = new CouchCoopGameFactsTests.FakeFacts
            {
                RosterRead = () => new CouchCoop.Mod.Contracts.RosterFacts(
                    CouchCoop.Mod.Contracts.RosterRootScenes.CharacterSelect,
                    new CouchCoop.Mod.Contracts.RosterLobby("host", "p:1", false, [], []),
                    null),
            };
            var process = new FakeProcess(45);
            using var manager = new HeadlessClientManager(slot =>
            {
                const string Token = "starting-relay-token";
                var control = HeadlessConnectionControl.Shared.Snapshot().Single(entry => entry.Slot == slot);
                RegisterKnown(control, id, Token);
                var heartbeat = HeadlessConnectionControl.Shared.Observe(Token, control.Generation,
                    new HeadlessConnectionStatus(1, "starting", null, null, 0, CloudSaveIsolated: true, RelayReady: true));
                Assert(heartbeat.Accepted, "the fake seat's HTTP heartbeat is accepted");
                return process;
            }, readinessProbe: null, sharedRelay: true, registerProcessExit: false);
            manager.ConfigureConnectionMonitoring(_ => false, () => 12345);

            await CouchCoopGameFactsTests.WithSourceAsync(facts, async () =>
            {
                var result = await manager.EnsureHeadlessAsync(id, "starting-relay", CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(20));
                Assert(result is null, "a relay-ready seat that never joins is not redirected to");
            });
            var row = ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id);
            Assert(row.Issue?.Code == SeatReadinessVerdict.StillStartingCode,
                $"a relay-ready seat that never began joining reports a startup timeout (got {row.Issue?.Code})");

            var report = ConnectionRegistry.Shared.BuildReport(id) ?? "";
            var readiness = report.Split('\n').Single(line => line.StartsWith("join readiness: ", StringComparison.Ordinal));
            Assert(readiness.Contains("member=False; status=True; fresh=True; relay=True; cloudIsolated=True; phase=starting; channel=http.",
                StringComparison.Ordinal), $"join readiness records the heartbeat and membership facts (got '{readiness.TrimEnd()}')");
            Assert(process.Killed, "the seat is stopped at the readiness deadline");
        }
        finally
        {
            Environment.SetEnvironmentVariable(HeadlessClientManager.SeatContactTimeoutEnvironmentVariable, priorContact);
            Environment.SetEnvironmentVariable(HeadlessClientManager.SeatReadyTimeoutEnvironmentVariable, priorReady);
            CleanupControl(id);
            ConnectionRegistry.Shared.Clear();
        }
    }

    private static async Task<ConnectionStatusRow> AssertSilentSeatAtContactDeadline(
        bool member, bool serving, string expectedCode, string expectedDetailFragment, string because)
    {
        var priorContact = Environment.GetEnvironmentVariable(HeadlessClientManager.SeatContactTimeoutEnvironmentVariable);
        var priorReady = Environment.GetEnvironmentVariable(HeadlessClientManager.SeatReadyTimeoutEnvironmentVariable);
        Environment.SetEnvironmentVariable(HeadlessClientManager.SeatContactTimeoutEnvironmentVariable, "1");
        // Deliberately far above the contact deadline: what is being asserted is that the SHORT one fires.
        Environment.SetEnvironmentVariable(HeadlessClientManager.SeatReadyTimeoutEnvironmentVariable, "60");
        var id = BeginAttempt();
        var process = new FakeProcess(42);
        using var manager = NewManager(_ => process, () => member, () => serving);
        try
        {
            var started = Stopwatch.GetTimestamp();
            var pending = manager.EnsureHeadlessAsync(id, "silent", CancellationToken.None);
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(20));
            Assert(result is null, "a seat that never says anything is not redirected to");
            Assert(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30),
                "…and dies on the contact deadline rather than the readiness one");
            var row = ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id);
            Assert(row.Issue?.Code == expectedCode, because);
            Assert(row.Issue!.Detail!.Contains(expectedDetailFragment, StringComparison.Ordinal),
                $"…and its detail says so ({expectedDetailFragment})");
            // The false alarm the membership split removes, asserted as an absence so it cannot come back
            // quietly.
            if (member)
            {
                Assert(!row.Issue!.Summary.Contains("Steam Cloud", StringComparison.Ordinal)
                        && row.Issue.Code != HeadlessClientManager.SeatCloudIsolationCode,
                    "a seat that joined is never accused of touching the account's Steam Cloud saves");
            }
            // Every silent-seat verdict is an interpretation, the cloud one included, so each carries what it rests
            // on — the cloud one used to be the only one that did not.
            Assert(row.Issue!.Detail!.Contains("Observed:", StringComparison.Ordinal),
                "…and its detail carries the evidence it was decided on");
            Assert(process.Killed, "the silent seat is actually terminated");
            return row;
        }
        finally
        {
            Environment.SetEnvironmentVariable(HeadlessClientManager.SeatContactTimeoutEnvironmentVariable, priorContact);
            Environment.SetEnvironmentVariable(HeadlessClientManager.SeatReadyTimeoutEnvironmentVariable, priorReady);
            CleanupControl(id);
            ConnectionRegistry.Shared.Clear();
        }
    }

    private static async Task EarlyProcessExitFailsTheAttempt()
    {
        var id = BeginAttempt();
        var process = new FakeProcess(34, exitCode: 41);
        using var manager = NewManager(_ => process, () => false, () => true);
        try
        {
            var pending = manager.EnsureHeadlessAsync(id, "early-exit", CancellationToken.None);
            await WaitForControlAsync(id);
            process.Exit();
            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) is null, "an early process exit refuses redirect");
            var report = ConnectionRegistry.Shared.BuildReport(id) ?? "";
            Assert(report.Contains("Process exit code: 41", StringComparison.Ordinal),
                "the process exit code is retained for the failed attempt");
        }
        finally { CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    private static void DefaultSeatShutdownGraceOutlastsTheSeatBackstop()
    {
        Assert(HeadlessClientManager.DefaultSeatShutdownGrace == TimeSpan.FromSeconds(10), "host shutdown grace is ten seconds");
        Assert(HeadlessClientManager.DefaultSeatShutdownGrace > HeadlessDisconnectExitSequence.ForceExitDelay,
            "host grace lets the seat's backstop finish first");
    }

    private static async Task StalledShutdownIsForcedBeforeEnsureReturns()
    {
        var prior = Environment.GetEnvironmentVariable(HeadlessClientManager.SeatReadyTimeoutEnvironmentVariable);
        Environment.SetEnvironmentVariable(HeadlessClientManager.SeatReadyTimeoutEnvironmentVariable, "1");
        var id = BeginAttempt();
        var process = new FakeProcess(35);
        using var manager = NewManager(_ => process, () => true, () => false, seatShutdownGrace: TimeSpan.FromSeconds(1));
        try
        {
            var started = Stopwatch.GetTimestamp();
            var result = await manager.EnsureHeadlessAsync(id, "timeout", CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(9));
            var elapsed = Stopwatch.GetElapsedTime(started);
            Assert(result is null, "a seat that never joins times out");
            Assert(ConnectionRegistry.Shared.Snapshot().Rows.Single(row => row.Id == id).Issue?.Code == "startup-timeout",
                "pre-existing host membership without a child heartbeat still gets the startup deadline");
            var report = ConnectionRegistry.Shared.BuildReport(id)!;
            // The deadline now names WHICH of the four causes it observed. Nothing here is wrong — no heartbeat
            // ever arrived, so the honest verdict is "still starting", and it must not read as a firewall or a
            // port conflict just because the wait ran out.
            Assert(report.Contains("This player's game is still starting", StringComparison.Ordinal),
                "a seat that simply never reported is described as still starting, not as a failure of something");
            Assert(report.Contains("host lobby membership: True", StringComparison.Ordinal)
                   && report.Contains("child phase: not reported", StringComparison.Ordinal)
                   && report.Contains("port this player's game reports it bound: not reported", StringComparison.Ordinal)
                   && report.Contains("host loopback probe of the assigned port: not yet probed", StringComparison.Ordinal),
                "timeout distinguishes a missing authenticated heartbeat from the known membership and untested listener");
            Assert(process.Killed, "the parent force-kills a child that outlives its shutdown grace");
            Assert(process.GracefulStopRequested, "the shutdown request also signals the child");
            Assert(elapsed >= TimeSpan.FromSeconds(1), "Ensure waits through the shutdown grace fence");
            Assert(report.Contains("Forced exit after the 1-second graceful shutdown deadline.", StringComparison.Ordinal),
                "cleanup diagnostics use the configured shutdown grace");
        }
        finally
        {
            Environment.SetEnvironmentVariable(HeadlessClientManager.SeatReadyTimeoutEnvironmentVariable, prior);
            CleanupControl(id);
            ConnectionRegistry.Shared.Clear();
        }
    }

    private static async Task RetryFencesOldGenerationAndEvictsTheOldPeer()
    {
        var oldId = BeginAttempt();
        var launched = new List<FakeProcess>();
        var evicted = new List<ulong>();
        var member = false;
        using var manager = new HeadlessClientManager(
            _ => { var process = new FakeProcess(40 + launched.Count); launched.Add(process); return process; },
            (_, _) => Task.FromResult(true),
            evicted.Add, registerProcessExit: false);
        manager.ConfigureConnectionMonitoring(_ => member, () => 12345);
        try
        {
            var oldEnsure = manager.EnsureHeadlessAsync(oldId, "retry", CancellationToken.None);
            var oldControl = await WaitForControlAsync(oldId);
            RegisterKnown(oldControl, oldId, "old-token");
            HeadlessConnectionControl.Shared.Observe("old-token", oldControl.Generation,
                new HeadlessConnectionStatus(1, "Failed", "old-native", "old failure", 0, CloudSaveIsolated: true));
            launched.Single().Exit();
            Assert(await oldEnsure.WaitAsync(TimeSpan.FromSeconds(2)) is null, "failed generation is cleaned up before retry");
            await WaitUntilAsync(() => evicted.Count == 1, "failed generation evicts its stale host peer");
            Assert(evicted.Single() == HeadlessClientManager.SlotToNetId(oldControl.Slot), "cleanup evicts the failed slot's peer");

            var newId = BeginAttempt();
            member = true;
            var newEnsure = manager.EnsureHeadlessAsync(newId, "retry", CancellationToken.None);
            var newControl = await WaitForControlAsync(newId);
            Assert(newControl.Generation > oldControl.Generation, "retry owns a new process generation");
            Assert(!HeadlessConnectionControl.Shared.Observe("old-token", oldControl.Generation,
                    new HeadlessConnectionStatus(2, "Connecting", null, null, 1, CloudSaveIsolated: true)).Accepted,
                "a late report from the failed generation cannot update its replacement");
            RegisterKnown(newControl, newId, "new-token");
            HeadlessConnectionControl.Shared.Observe("new-token", newControl.Generation,
                new HeadlessConnectionStatus(1, "Connecting", null, null, 1, CloudSaveIsolated: true));
            Assert(await newEnsure.WaitAsync(TimeSpan.FromSeconds(2)) is not null, "replacement generation becomes ready independently");
            Assert(launched.Count == 2, "retry has one new child and no ghost peer process");
            CleanupControl(newId);
        }
        finally { CleanupControl(oldId); ConnectionRegistry.Shared.Clear(); }
    }

    private static async Task CleanLiveReuseUsesShortPath()
    {
        var firstId = BeginAttempt();
        var process = new FakeProcess(50);
        using var manager = NewManager(_ => process, () => true, () => true);
        try
        {
            var first = manager.EnsureHeadlessAsync(firstId, "reused", CancellationToken.None);
            var control = await WaitForControlAsync(firstId);
            RegisterKnown(control, firstId, "reuse-token");
            HeadlessConnectionControl.Shared.Observe("reuse-token", control.Generation,
                new HeadlessConnectionStatus(1, "Connecting", null, null, 1, CloudSaveIsolated: true));
            await first.WaitAsync(TimeSpan.FromSeconds(2));

            var secondId = BeginAttempt();
            Assert(await manager.EnsureHeadlessAsync(secondId, "reused", CancellationToken.None) is not null,
                "a clean live child is reused without a fresh launch");
            var row = ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == secondId);
            Assert(row.StepTotal == 4, "a clean reused child uses the short four-step path");
        }
        finally { CleanupControl(firstId); ConnectionRegistry.Shared.Clear(); }
    }

    private static async Task FailedKillQuarantinesTheSeatAgainstReleaseAndRetry()
    {
        var prior = Environment.GetEnvironmentVariable(HeadlessClientManager.SeatReadyTimeoutEnvironmentVariable);
        Environment.SetEnvironmentVariable(HeadlessClientManager.SeatReadyTimeoutEnvironmentVariable, "1");
        var id = BeginAttempt();
        var launches = 0;
        var process = new FakeProcess(61, throwOnKill: true);
        using var manager = new HeadlessClientManager(
            _ => { launches++; return process; },
            (_, _) => Task.FromResult(false), seatShutdownGrace: TimeSpan.FromSeconds(1), registerProcessExit: false);
        manager.ConfigureConnectionMonitoring(_ => false, () => 12345);
        try
        {
            var pending = manager.EnsureHeadlessAsync(id, "quarantine", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "quarantine-token");
            HeadlessConnectionControl.Shared.Observe("quarantine-token", control.Generation,
                new HeadlessConnectionStatus(1, "Failed", "native-failure", "kill must not free this slot", 0, CloudSaveIsolated: true));
            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(8)) is null, "failed child is not redirectable");
            Assert(process.KillAttempts > 0, "failed cleanup attempted forced termination");
            Assert(manager.Release(id) is null, "release cannot free a seat whose client still may be live");

            var retryId = BeginAdditionalAttempt();
            Assert(await manager.EnsureHeadlessAsync(retryId, "quarantine", CancellationToken.None) is null,
                "retry cannot reuse a quarantined seat");
            Assert(launches == 1, "quarantine prevents launching a second client on the same seat");
            CleanupControl(retryId);
        }
        finally
        {
            process.Exit();
            Environment.SetEnvironmentVariable(HeadlessClientManager.SeatReadyTimeoutEnvironmentVariable, prior);
            CleanupControl(id);
            ConnectionRegistry.Shared.Clear();
        }
    }

    private static async Task ConcurrentReuseKeepsPerAttemptStepTotals()
    {
        ConnectionRegistry.Shared.Clear();
        var firstId = BeginAdditionalAttempt();
        var secondId = BeginAdditionalAttempt();
        var process = new FakeProcess(62);
        using var manager = NewManager(_ => process, () => true, () => true);
        try
        {
            var first = manager.EnsureHeadlessAsync(firstId, "same-name", CancellationToken.None);
            var control = await WaitForControlAsync(firstId);
            RegisterKnown(control, firstId, "same-name-token");
            var second = manager.EnsureHeadlessAsync(secondId, "same-name", CancellationToken.None);
            HeadlessConnectionControl.Shared.Observe("same-name-token", control.Generation,
                new HeadlessConnectionStatus(1, "Connecting", null, null, 0, CloudSaveIsolated: true));
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));

            var rows = ConnectionRegistry.Shared.Snapshot().Rows;
            Assert(rows.Single(row => row.Id == firstId).StepTotal == 6, "the original launch retains six steps");
            Assert(rows.Single(row => row.Id == secondId).StepTotal == 4, "the concurrent live reuse uses four steps");
        }
        finally { CleanupControl(firstId); CleanupControl(secondId); ConnectionRegistry.Shared.Clear(); }
    }

    private static async Task BrowserDropCapturesAnAlreadyExitedProcess()
    {
        var id = BeginAttempt();
        var process = new FakeProcess(63, exitCode: 137);
        using var manager = NewManager(_ => process, () => true, () => true);
        try
        {
            var pending = manager.EnsureHeadlessAsync(id, "exited-view", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "exited-view-token");
            HeadlessConnectionControl.Shared.Observe("exited-view-token", control.Generation,
                new HeadlessConnectionStatus(1, "Connecting", null, null, 1, CloudSaveIsolated: true));
            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) is not null, "view was joined");
            ConnectionRegistry.Shared.Fail(id, "browser-transport-lost", "Socket closed", "Reconnect");
            process.Exit();
            await manager.FinishReportedFailureAsync(id).WaitAsync(TimeSpan.FromSeconds(2));
            var row = ConnectionRegistry.Shared.Snapshot().Rows.Single(entry => entry.Id == id);
            Assert(row.Issue?.Code == "process-exited" && row.Issue.Detail!.Contains("137"), "disconnect captures actual process exit before detaching the attempt");
        }
        finally { CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    private static async Task RetiredCleanupDoesNotEvictAgain()
    {
        var id = BeginAttempt();
        var process = new FakeProcess(64);
        var evictions = new List<ulong>();
        using var manager = new HeadlessClientManager(_ => process, (_, _) => Task.FromResult(false), evictions.Add, registerProcessExit: false);
        manager.ConfigureConnectionMonitoring(_ => false, () => 12345);
        try
        {
            var pending = manager.EnsureHeadlessAsync(id, "released-during-cleanup", CancellationToken.None);
            var control = await WaitForControlAsync(id);
            RegisterKnown(control, id, "released-during-cleanup-token");
            HeadlessConnectionControl.Shared.Observe("released-during-cleanup-token", control.Generation,
                new HeadlessConnectionStatus(1, "Failed", "rejected", "native reason", 0, CloudSaveIsolated: true));
            await WaitUntilAsync(() => HeadlessConnectionControl.Shared.Snapshot(control.Slot, control.Generation)?.ShutdownRequested == true,
                "failure cleanup starts");
            Assert(manager.Release(id) == HeadlessClientManager.SlotToNetId(control.Slot), "browser release takes ownership of peer eviction");
            Assert(await pending.WaitAsync(TimeSpan.FromSeconds(2)) is null, "the retired failed attempt finishes");
            Assert(evictions.Count == 0, "an old cleanup does not evict after the browser already retired its generation");
        }
        finally { CleanupControl(id); ConnectionRegistry.Shared.Clear(); }
    }

    // internal: JoinFactsTests drives the production membership probes through the same join wait and monitor.
    internal static Guid BeginAttempt()
    {
        var id = Guid.NewGuid();
        ConnectionRegistry.Shared.Clear();
        return BeginAdditionalAttempt(id);
    }

    private static Guid BeginAdditionalAttempt()
        => BeginAdditionalAttempt(Guid.NewGuid());

    private static Guid BeginAdditionalAttempt(Guid id)
    {
        ConnectionRegistry.Shared.Connected(id, null);
        ConnectionRegistry.Shared.BeginAttempt(id);
        return id;
    }

    private static HeadlessClientManager NewManager(Func<int, IHeadlessProcess?> launcher, Func<bool> member, Func<bool> httpReady, TimeSpan? seatShutdownGrace = null)
    {
        var manager = new HeadlessClientManager(launcher, (_, _) => Task.FromResult(httpReady()), seatShutdownGrace: seatShutdownGrace, registerProcessExit: false);
        manager.ConfigureConnectionMonitoring(_ => member(), () => 12345);
        return manager;
    }

    internal static void RegisterKnown(HeadlessConnectionControlSnapshot control, Guid id, string token)
        => HeadlessConnectionControl.Shared.Register(control.Slot, control.Generation, id, token);

    internal static async Task<HeadlessConnectionControlSnapshot> WaitForControlAsync(Guid id)
    {
        HeadlessConnectionControlSnapshot? control = null;
        await WaitUntilAsync(() => (control = HeadlessConnectionControl.Shared.Snapshot()
            .LastOrDefault(snapshot => snapshot.SourceSessionId == id)) is not null, "headless control registration");
        return control!;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description, double seconds = 2)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * seconds);
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() >= deadline) throw new Exception($"[HeadlessConnectionLifecycleTests] timed out waiting for {description}");
            await Task.Delay(20);
        }
    }

    /// <summary>A clock a test can push forward, for the seat notice's settling delay.</summary>
    private sealed class AdvanceableTime : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(Interlocked.Read(ref _timestamp));
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _timestamp, (long)duration.TotalMilliseconds);
    }

    internal static void CleanupControl(Guid id)
    {
        foreach (var entry in HeadlessConnectionControl.Shared.Snapshot().Where(entry => entry.SourceSessionId == id))
            HeadlessConnectionControl.Shared.Unregister(entry.Slot, entry.Generation);
    }

    internal sealed class FakeProcess(int id, int exitCode = 0, bool throwOnKill = false) : IHeadlessProcess
    {
        public int Id => id;
        public bool HasExited { get; private set; }
        public int ExitCode => exitCode;
        public bool GracefulStopRequested { get; private set; }
        public bool Killed { get; private set; }
        public int KillAttempts { get; private set; }
        public bool RequestGracefulStop() { GracefulStopRequested = true; return false; }
        public void Kill()
        {
            KillAttempts++;
            if (throwOnKill) throw new InvalidOperationException("kill refused");
            Killed = true;
            HasExited = true;
        }
        public void Dispose() { }
        public void Exit() => HasExited = true;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception($"[HeadlessConnectionLifecycleTests] FAILED: {message}");
    }
}
