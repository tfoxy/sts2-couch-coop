using System.Diagnostics;
using CouchCoop.Mod;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Session;
using MegaCrit.Sts2.Core.Nodes;

internal static partial class HostSeatExitTests
{
    internal const string Verb = "host-seat-exit";

    internal static async Task RunAsync()
    {
        PatchTargetResolves();
        await SignalsBeforeKillsWithOneDeadline();
        await PendingJoinCannotLaunchAfterExit();
        await DeadSeatCannotRespawnAfterExit();
        await CooperativeAndEmptyHostsDoNotWaitForTheDeadline();
        await BindingCallbackCannotLaunchAfterExit();
        await QueuedReconnectExpiryCannotInterruptHostExit();
        await HostExitPostTests.RunInFreshProcessAsync("seat-teardown");
        await AsyncSeatStopReusesTheDisposeTask();
        await GameOverWaitsOffThreadWithoutSignalling(cancelWait: false);
        await GameOverWaitsOffThreadWithoutSignalling(cancelWait: true);
        await HostBindEndsOnlyFinishedSeats();
        Console.WriteLine("host seat exit: 12 passed.");
    }

    internal static void PatchTargetResolves()
    {
        var target = HostQuitPatch.ResolveTarget();
        Assert(target is not null && target.DeclaringType == typeof(NGame)
            && target.Name == nameof(NGame.Quit) && !target.IsStatic
            && target.ReturnType == typeof(void) && target.GetParameters().Length == 0,
            "the host quit prefix resolves the parameterless game quit entry point");
    }

    private static async Task SignalsBeforeKillsWithOneDeadline()
    {
        var children = new List<Child>();
        var signals = 0;
        var flaggedBeforeSignals = true;
        var allSignalledBeforeWait = true;
        var allSignalledBeforeKill = true;
        HeadlessClientManager? manager = null;
        manager = new HeadlessClientManager(slot =>
        {
            var child = new Child(slot) { ThrowOnSignal = slot == 2, IgnoreWaitCancellation = slot == 4 };
            child.OnSignal = () =>
            {
                signals++;
                flaggedBeforeSignals &= manager!.EnsureHeadlessAsync(Guid.NewGuid(), "late", default).GetAwaiter().GetResult() is null;
            };
            child.OnKill = () => allSignalledBeforeKill &= signals == 3;
            child.OnWait = () => allSignalledBeforeWait &= signals == 3;
            children.Add(child);
            return child;
        }, (_, _) => Task.FromResult(true), registerProcessExit: false);
        for (var n = 0; n < 3; n++)
            await manager.EnsureHeadlessAsync(Guid.NewGuid(), "seat" + n, default);
        var started = Stopwatch.StartNew();
        var dispose = Task.Run(manager.Dispose);
        // The ProcessExit handler calls the same Dispose entry point.
        var processExit = Task.Run(manager.Dispose);
        await Task.WhenAll(dispose, processExit).WaitAsync(TimeSpan.FromSeconds(5));
        manager.BeginHostExit();
        manager.Dispose();
        Assert(flaggedBeforeSignals && allSignalledBeforeWait && allSignalledBeforeKill,
            "flag precedes every signal; every signal precedes every wait and kill");
        Assert(started.Elapsed >= TimeSpan.FromSeconds(2.5) && started.Elapsed < TimeSpan.FromSeconds(3.5),
            "three unresponsive seats share a single three-second deadline");
        Assert(children.All(child => child.Signals == 1 && child.Kills == 1 && child.HostExitKills == 1 && child.Disposals == 1),
            "Dispose and ProcessExit signal, kill and dispose each seat exactly once");
        Assert(children.Select(child => child.WaitToken).Distinct().Count() == 1,
            "all process waits use one deadline token, even when signal delivery fails");
    }

    private static async Task PendingJoinCannotLaunchAfterExit()
    {
        var probe = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launches = 0;
        using var manager = new HeadlessClientManager(_ => { launches++; return new Child(2); },
            (_, _) => Task.FromResult(true), seatPortProbe: (_, _) => { entered.TrySetResult(); return probe.Task; },
            registerProcessExit: false);
        var pending = manager.EnsureHeadlessAsync(Guid.NewGuid(), "pending", default);
        await entered.Task;
        manager.BeginHostExit();
        probe.SetResult(null);
        Assert(await pending is null && launches == 0, "a pending allocation rechecks exit under the lock");
    }

    private static async Task DeadSeatCannotRespawnAfterExit()
    {
        var launches = 0;
        var child = new Child(2) { ExitOnSignal = true };
        using var manager = new HeadlessClientManager(_ => { launches++; return child; },
            (_, _) => Task.FromResult(true), registerProcessExit: false);
        var session = Guid.NewGuid();
        await manager.EnsureHeadlessAsync(session, "returning", default);
        manager.BeginHostExit();
        Assert(!manager.RetainForBrowserReconnect(session, _ => throw new Exception("expired")),
            "no reconnect grace accepted during exit");
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "returning", default) is null,
            "same-name dead-seat reconnect is refused");
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "bound", default, targetNetId: 1002) is null,
            "netId-bound respawn is refused");
        Assert(launches == 1, "none of the reconnect routes relaunches a seat");
    }

    private static async Task CooperativeAndEmptyHostsDoNotWaitForTheDeadline()
    {
        var children = new List<Child>();
        using var manager = new HeadlessClientManager(slot =>
        {
            var child = new Child(slot) { ExitOnSignal = true };
            children.Add(child);
            return child;
        }, (_, _) => Task.FromResult(true), registerProcessExit: false);
        await manager.EnsureHeadlessAsync(Guid.NewGuid(), "cooperative", default);
        var elapsed = Stopwatch.StartNew();
        manager.Dispose();
        Assert(elapsed.Elapsed < TimeSpan.FromSeconds(1) && children.All(c => c.Kills == 0 && c.Disposals == 1),
            "cooperative seats exit without a hard kill or waiting for the deadline");
        using var empty = new HeadlessClientManager(_ => throw new Exception("unexpected spawn"),
            registerProcessExit: false);
        elapsed.Restart();
        empty.Dispose();
        Assert(elapsed.Elapsed < TimeSpan.FromSeconds(1), "empty hosts do not wait for the deadline");
    }

    private static async Task BindingCallbackCannotLaunchAfterExit()
    {
        var launches = 0;
        using var manager = new HeadlessClientManager(_ => { launches++; return new Child(2); },
            (_, _) => Task.FromResult(true), registerProcessExit: false);
        var result = await manager.EnsureHeadlessAsync(Guid.NewGuid(), "binding", default,
            onSlotBound: (_, _) => manager.BeginHostExit());
        Assert(result is null && launches == 0, "a reentrant exit before launch cannot bypass the final gate");
    }

    private static async Task QueuedReconnectExpiryCannotInterruptHostExit()
    {
        var clock = new HeadlessClientManagerTests.ReconnectClock();
        var child = new Child(2) { ExitOnSignal = true };
        var expired = 0;
        using var manager = new HeadlessClientManager(_ => child, (_, _) => Task.FromResult(true),
            browserReconnectTime: clock, registerProcessExit: false);
        var session = Guid.NewGuid();
        await manager.EnsureHeadlessAsync(session, "refreshing", default);
        Assert(manager.RetainForBrowserReconnect(session, _ => expired++), "grace is armed before exit");
        var timer = clock.Timers.Single();
        manager.BeginHostExit();
        Assert(timer.Disposed && clock.ActiveCount == 0, "exit cancels the outstanding grace timer");
        timer.FireQueuedCallback();
        Assert(expired == 0 && child.Kills == 0, "a previously queued expiry cannot interrupt graceful exit");
        manager.Dispose();
        Assert(child.Signals == 1 && child.Disposals == 1, "the retained seat belongs to host shutdown");
    }

    internal static async Task BrowserAndHostingTeardownCannotInterruptHostExit()
    {
        var child = new Child(2);
        using var manager = new HeadlessClientManager(_ => child, (_, _) => Task.FromResult(true),
            registerProcessExit: false);
        var session = Guid.NewGuid();
        await manager.EnsureHeadlessAsync(session, "leaving", default);
        var elapsed = Stopwatch.StartNew();
        HostQuitPatch.Bind(manager);
        try
        {
            Assert(HostQuitPatch.BeforeQuit(null!), "without capture the original quit proceeds immediately");
            Assert(HostQuitPatch.BeforeQuit(null!), "repeated quit without capture proceeds immediately");
        }
        finally { HostQuitPatch.Bind(null); }
        manager.EndHosting();
        Assert(child.Signals == 1 && child.Kills == 0 && child.Disposals == 0,
            "the non-blocking quit prefix signals once before hosting teardown can kill the seat");
        Assert(await manager.EnsureHeadlessAsync(Guid.NewGuid(), "late", default) is null,
            "no seat can spawn after the quit prefix");
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        child.OnWait = () => waiting.TrySetResult();
        var stop = Task.Run(manager.Dispose);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert(manager.Release(session) is null, "browser release leaves the host-owned process alone");
        manager.EndHosting();
        Assert(child.Kills == 0 && child.Disposals == 0, "hosting teardown cannot bypass the common deadline");
        await stop.WaitAsync(TimeSpan.FromSeconds(3.5));
        Assert(elapsed.Elapsed >= TimeSpan.FromSeconds(2.5) && elapsed.Elapsed < TimeSpan.FromSeconds(3.5),
            "the survivor gets the original grace window even when hosting ends before Dispose");
        Assert(child.Signals == 1 && child.Kills == 1 && child.HostExitKills == 1 && child.Disposals == 1,
            "Dispose kills the survivor only after the shared deadline, without sending a second signal");
    }

    private static async Task AsyncSeatStopReusesTheDisposeTask()
    {
        var child = new Child(2);
        using var manager = new HeadlessClientManager(_ => child, (_, _) => Task.FromResult(true),
            registerProcessExit: false);
        await manager.EnsureHeadlessAsync(Guid.NewGuid(), "async-stop", default);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        child.OnWait = () => waiting.TrySetResult();
        var stop = manager.StopHostSeatsAsync();
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert(!stop.IsCompleted && child.Signals == 1, "async stop returns while the signalled seat is still alive");
        Assert(ReferenceEquals(stop, manager.StopHostSeatsAsync()), "all callers share the original bounded stop task");
        child.Exit();
        await stop.WaitAsync(TimeSpan.FromSeconds(1));
        manager.Dispose();
        Assert(child.Signals == 1 && child.Disposals == 1 && child.Kills == 0,
            "Dispose reuses the completed async stop without signalling or disposing seats again");
    }

    private static async Task GameOverWaitsOffThreadWithoutSignalling(bool cancelWait)
    {
        var grace = TimeSpan.FromSeconds(1);
        var cooperative = new Child(2);
        var survivor = new Child(3) { IgnoreWaitCancellation = true, CancelWaitImmediately = cancelWait };
        using var manager = new HeadlessClientManager(slot => slot == 2 ? cooperative : survivor,
            (_, _) => Task.FromResult(true), seatShutdownGrace: grace, registerProcessExit: false);
        using var tracker = new ConnectionHostingTracker(manager);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await manager.EnsureHeadlessAsync(first, "completed", default);
        await manager.EnsureHeadlessAsync(second, "still ending", default);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        survivor.OnWait = () => waiting.TrySetResult();
        var started = Stopwatch.StartNew();
        var killElapsed = TimeSpan.Zero;
        var deadlineElapsed = false;
        survivor.OnKill = () =>
        {
            killElapsed = started.Elapsed;
            deadlineElapsed = survivor.WaitToken.IsCancellationRequested;
        };
        CouchCoopHostTransport.ResetSession(runFinished: true);
        Assert(started.Elapsed < grace / 2, "the transport callback returns without waiting for the seats");
        Assert(!manager.HasNameClaim("completed") && !manager.HasNameClaim("still ending")
            && manager.Release(first) is null && manager.Release(second) is null,
            "game-over teardown retires the slot claims and browser bindings immediately");
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert(cooperative.Signals == 0 && survivor.Signals == 0 && survivor.Kills == 0,
            "neither SIGTERM nor a hard kill can overtake the run-ended disconnect");
        Assert(manager.DescribeSeats().Where(seat => seat.NetId is 1002 or 1003).All(seat => seat.RunFinished),
            "the seats are already marked as finished while they flush their final messages");
        manager.ReapDetachedSlots();
        manager.EndHosting(); // a later ordinary teardown also leaves the pending exit alone
        cooperative.Exit();
        await cooperative.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert(cooperative.Kills == 0 && cooperative.Signals == 0 && cooperative.Disposals == 1,
            "the cooperative seat exits and is disposed without a signal or kill");
        await survivor.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        // The timer and Stopwatch have different resolution. Check the actual deadline token at the kill as well
        // as the elapsed time (allow one system timer tick), including when the seat's own wait cancels immediately.
        Assert(deadlineElapsed && killElapsed >= grace - TimeSpan.FromMilliseconds(20)
            && survivor.Kills == 1 && survivor.Signals == 0 && survivor.Disposals == 1,
            $"a seat that ignores its exit-wait cancellation is killed only after the grace period "
            + $"(elapsed={killElapsed.TotalMilliseconds:F1}ms, deadline={deadlineElapsed}, "
            + $"kills={survivor.Kills}, signals={survivor.Signals}, disposals={survivor.Disposals})");
        Assert(manager.DescribeSeats().All(seat => !seat.RunFinished && !seat.ProcessLive),
            "the run-and-lobby cleanup clears the completion markers and the processes have gone");
    }

    private static async Task HostBindEndsOnlyFinishedSeats()
    {
        var closing = new Child(2);
        var stuck = new Child(3) { SurvivesKill = true, IgnoreWaitCancellation = true };
        var started = new Stopwatch();
        var portBusy = true;
        using var manager = new HeadlessClientManager(slot => slot == 2 ? closing : stuck,
            (_, _) => Task.FromResult(true), registerProcessExit: false)
        {
            EndsFinishedSeatsBeforeHostBind = true,
            HostPortBusy = () => portBusy && started.Elapsed < TimeSpan.FromSeconds(2),
        };
        using var tracker = new ConnectionHostingTracker(manager);
        await manager.EnsureHeadlessAsync(Guid.NewGuid(), "closing", default);
        await manager.EnsureHeadlessAsync(Guid.NewGuid(), "stuck", default);
        TimeSpan Bind()
        {
            started.Restart();
            CouchCoopHostTransport.NoteAboutToBind();
            return started.Elapsed;
        }
        // The 1 s limit, less timer grain below and with a scheduling allowance above.
        static bool AtTheLimit(TimeSpan waited) => waited.TotalMilliseconds is >= 950 and < 1300;

        var idle = Bind();
        Assert(closing.Kills == 0 && stuck.Kills == 0, "fault: a live seat of a current lobby is killed before a bind");
        Assert(idle < HeadlessClientManager.FinishedSeatBindWait / 2,
            "fault: the bind waits with no finished seat to end");
        portBusy = false;

        CouchCoopHostTransport.ResetSession(runFinished: true);
        var waited = Bind();
        Assert(closing.HostExitKills == 1 && closing.HasExited && stuck.HostExitKills == 1,
            "fault: a finished seat that is still alive is not ended before the bind");
        Assert(AtTheLimit(waited),
            $"fault: the bind's wait for a seat that never exits is not held to its limit ({waited.TotalMilliseconds:F0}ms)");

        // This time the seat exits halfway through, and the port stays busy past the limit.
        portBusy = true;
        stuck.OnKill = () => _ = Task.Delay(500).ContinueWith(_ => stuck.Exit());
        waited = Bind();
        Assert(stuck.HasExited && AtTheLimit(waited),
            "fault: the bind goes on while the port is still busy after the exit, or the port wait gets a limit "
            + $"of its own ({waited.TotalMilliseconds:F0}ms)");
        await stuck.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(1));
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("HostSeatExitTests: " + message);
    }
}
