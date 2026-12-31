using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Patches;
using Godot;

internal static class StreamStaticParticlesTests
{
    private static int _assertions;

    public static void Run()
    {
        _assertions = 0;
        (bool Armed, bool[] Pages, bool Expected)[] votes =
        [
            (true, [true, true], true),
            (true, [true, false], false),
            (true, [false, true], false),
            (true, [true], true),
            (true, [false], false),
            (true, [], false),
            (false, [true, true], false),
            (false, [], false),
        ];
        foreach (var (armed, pages, expected) in votes)
            Assert(CouchCoopBrowserServer.ComputeStreamParticleFreezeDesired(armed, pages) == expected,
                "only an armed capture with unanimous nonempty stream-page demand freezes particles");
        Assert(!CouchCoopBrowserServer.ComputeStreamParticleFreezeDesired(true, [true, true], sessionWatching: true),
            "a session viewer suppresses the unanimous legacy wish");
        foreach (var (seat, headless, expected) in new[] { (true, false, true), (false, true, true), (false, false, false) })
        {
            CouchCoopStreamStaticParticles.SetArmed(false);
            CouchCoopStreamStaticParticles.SetDesired(false);
            CouchCoopStreamStaticParticles.ConfigureInstance(seat, headless);
            Assert(CouchCoopStreamStaticParticles.StillParticles == expected && !CouchCoopStreamStaticParticles.FreezeRequested,
                "the default belongs to the process and stays dormant until capture arms");
            CouchCoopStreamStaticParticles.SetArmed(true);
            Assert(CouchCoopStreamStaticParticles.FreezeRequested == expected, "capture arming alone honors the process setting");
            CouchCoopStreamStaticParticles.SetStillParticles(true);
            Assert(CouchCoopStreamStaticParticles.FreezeRequested, "turn on while capture is armed without a legacy vote");
            CouchCoopStreamStaticParticles.SetStillParticles(false);
            Assert(!CouchCoopStreamStaticParticles.FreezeRequested, "turn off while capture is armed");
            CouchCoopStreamStaticParticles.SetDesired(true);
            Assert(CouchCoopStreamStaticParticles.FreezeRequested, "legacy vote can hold with the setting off");
            CouchCoopStreamStaticParticles.SetStillParticles(true);
            CouchCoopStreamStaticParticles.SetDesired(false);
            Assert(CouchCoopStreamStaticParticles.FreezeRequested, "the setting holds even after legacy demand disappears");
            CouchCoopStreamStaticParticles.SetArmed(false);
            Assert(!CouchCoopStreamStaticParticles.FreezeRequested && CouchCoopStreamStaticParticles.StillParticles,
                "disarming keeps the setting and releases the particles");
        }
        CouchCoopStreamStaticParticles.ConfigureInstance(false, false);
        ActivationPreservesRunningParticles();
        foreach (var armed in new[] { false, true })
        foreach (var desired in new[] { false, true })
            Assert(CouchCoopStreamStaticParticles.ShouldFreeze(armed, desired) == (armed && desired),
                "the session independently gates demand on capture arming");

        (bool OneShot, double Lifetime, double Explosiveness, double Expected)[] warmups =
        [
            (false, 3, 0, 3),
            (false, 3, 1, 3),
            (false, 20, 0, 20),
            (false, -1, 0, 0),
            (false, double.NaN, 0, 0),
            (true, 3, 0, 1.5),
            (true, 3, 1, 1.5),
            (true, 3, 0.5, 1.5),
            (true, 1, 0, 0.5),
            (true, 0, 0, 0),
            (true, -1, 0, 0),
            (true, 100, 0, 50),
            (true, double.PositiveInfinity, 0, 0),
            (true, 1, double.NaN, 0),
        ];
        foreach (var (oneShot, lifetime, explosiveness, expected) in warmups)
            Assert(CouchCoopStreamStaticParticles.WarmupSeconds(oneShot, lifetime, explosiveness) == expected,
                "loopers prewarm one lifetime; bursts stop at half a particle lifetime, within half their active time");
        Assert(Math.Abs(CouchCoopStreamStaticParticles.WarmupSeconds(true, 1, 0, 0.8) - 0.18) < 1e-9,
            "lifetime randomness shortens a burst's warmup so its shortest particle is still alive");
        Assert(Math.Abs(CouchCoopStreamStaticParticles.RemovalDelaySeconds(1, 0, 1, 0.8) - 1.82) < 1e-9,
            "the deadline covers the active window left after a shortened warmup");
        Assert(CouchCoopStreamStaticParticles.ActiveTimeSeconds(3, 0) == 6, "spread burst active time");
        Assert(CouchCoopStreamStaticParticles.ActiveTimeSeconds(3, 1) == 3, "explosive burst active time");
        RemovalDurationUsesSpeedAndClamps();
        StartTargetsResolveWithoutTheEngine();
        RestartReplacesTheDeadline();
        TreeExitCancelsQueuedRemoval();
        DeactivateCancelsEveryDeadline();
        RemovalRunsOnceOnTheNextFrame();
        FailedSchedulingDropsTheEntry();
        RestoringOneEmitterPreservesOtherSavedProcessing();
        ExitRestoresSurvivorsAndDropsFreedNodes();
        DeactivationBeforeExitCleanupRestoresOnce();
        FreezeRequiresNativeProcessing();
        HeldParentLeavesExistingBurstLive();
        NewBurstBelowHeldParentWarmsAndFinishes();
        FinishedDuringWarmupCancelsHoldAndDeadline();
        StopReleasesFrozenAndPendingEmitters();
        RestartInvalidatesADeferredStop();
        LoopStartsWarmAndHold();
        ReportNamesTheReasonParticlesAreMissing();
        ReportRunsOnlyWhileArmed();
        Console.WriteLine($"stream static particles: {_assertions} pure cases passed");
    }

    private static void ActivationPreservesRunningParticles()
    {
        CouchCoopStreamStaticParticles.SetArmed(true);
        for (var i = 0; i < 3; i++)
        {
            CouchCoopStreamStaticParticles.SetStillParticles(true);
            var warm = CouchCoopStreamStaticParticles.WarmExistingOnActivation;
            Assert(CouchCoopStreamStaticParticles.PlanFreeze(false, warm) == StreamParticleFreezePlan.HoldCurrent,
                "turning on during play holds the current looper without requesting any simulation time");
            Assert(CouchCoopStreamStaticParticles.PlanFreeze(true, warm) == StreamParticleFreezePlan.LeaveLive,
                "an in-flight burst stays live without a warmup or removal deadline");
            Assert(StreamParticleWork.TryStart(new StreamParticleWork(oneShot: true), restart: false)
                && CouchCoopStreamStaticParticles.PlanFreeze(true) == StreamParticleFreezePlan.WarmBurst,
                "a burst's next start still warms, holds and schedules its removal");
            CouchCoopStreamStaticParticles.SetStillParticles(false);
            Assert(!CouchCoopStreamStaticParticles.FreezeRequested, "off releases the held loopers before the next activation");
        }
        CouchCoopStreamStaticParticles.SetDesired(true);
        Assert(CouchCoopStreamStaticParticles.PlanFreeze(false, CouchCoopStreamStaticParticles.WarmExistingOnActivation)
            == StreamParticleFreezePlan.HoldCurrent,
            "legacy demand also preserves a running looper on an armed capture");
        CouchCoopStreamStaticParticles.SetDesired(false);
        CouchCoopStreamStaticParticles.SetArmed(false);
        CouchCoopStreamStaticParticles.SetStillParticles(true);
        CouchCoopStreamStaticParticles.SetArmed(true);
        Assert(CouchCoopStreamStaticParticles.PlanFreeze(false, CouchCoopStreamStaticParticles.WarmExistingOnActivation)
            == StreamParticleFreezePlan.WarmLoop,
            "arming with the setting on warms loopers so a previously suspended buffer is filled");
        Assert(CouchCoopStreamStaticParticles.PlanFreeze(true, CouchCoopStreamStaticParticles.WarmExistingOnActivation)
            == StreamParticleFreezePlan.WarmBurst,
            "arming keeps the original warmup and removal behavior for bursts");
        CouchCoopStreamStaticParticles.SetArmed(false);
        CouchCoopStreamStaticParticles.SetStillParticles(false);
    }

    private static void ReportNamesTheReasonParticlesAreMissing()
    {
        StreamParticleReport.Emitter[] emitters =
        [
            new("Glow", true, true, true, false), new("Fog", true, true, false, false),
            new("Sparks", true, true, true, true), new("Hidden", true, false, false, false),
            new("Idle", false, true, true, false),
        ];
        var line = StreamParticleReport.Format("room", new(false, 60, 58, true, "CombatRoom", 2, null), emitters);
        Assert(line == "[stream-particles] check after room: emitters=5 drawn=3 processing=2 faded=1 paused=no max-fps=60 "
            + "frames=58 pre-draw=yes materials-refused=2 shaders-refused=unknown room=CombatRoom stopped=Fog", line);
        line = StreamParticleReport.Format("arm", new(true, 8, 0, false, null, 0, 0), []);
        Assert(line.EndsWith("paused=yes max-fps=8 frames=0 pre-draw=no materials-refused=0 shaders-refused=0 room=none"), line);
    }

    private static void ReportRunsOnlyWhileArmed()
    {
        var timers = new List<(Action Fire, Probe Handle)>();
        Action? entered = null;
        Probe? rooms = null;
        var reports = new List<string>();
        var schedule = new StreamReportSchedule(
            fire => { var handle = new Probe(); timers.Add((fire, handle)); return handle; },
            callback => { entered = callback; return rooms = new Probe(); }, reports.Add);
        Assert(entered is null && timers.Count == 0, "nothing is subscribed or timed before the first arm");
        schedule.SetArmed(true);
        schedule.SetArmed(true);
        Assert(timers.Count == 1, "arming schedules one report");
        entered!();
        Assert(timers.Count == 2 && timers[0].Handle.Disposed, "a room replaces the pending report");
        timers[0].Fire();
        timers[1].Fire();
        Assert(reports is ["room"], "only the latest report is written");
        entered();
        schedule.SetArmed(false);
        Assert(rooms!.Disposed && timers[2].Handle.Disposed, "disarming drops the subscription and the timer");
        timers[2].Fire();
        entered();
        Assert(reports.Count == 1 && timers.Count == 3, "a late callback writes and schedules nothing");
    }

    private sealed class Probe : IDisposable
    {
        internal bool Disposed;
        public void Dispose() => Disposed = true;
    }

    private static void RemovalDurationUsesSpeedAndClamps()
    {
        (double Lifetime, double Explosiveness, double Speed, double Expected)[] durations =
        [
            (2, 0, 1, 3), (2, 1, 1, 1),
            (2, 0, 0.5, 6), (2, 1, 0.5, 2),
            (2, 0, 2, 1.5), (2, 1, 2, 0.5),
            (3, 0.5, 1.5, 2),
            (0.01, 1, 1, 0.5), (100, 0, 1, 10),
            (0, 0, 1, 0.5), (-1, 0, 1, 0.5),
            (1, 0, 0, 10), (1, 0, -1, 10),
            (0.001, 0, 0, 1.5),
            (double.NaN, 0, 1, 0.5), (double.PositiveInfinity, 0, 1, 0.5),
            (1, double.NaN, 1, 0.5), (1, 0, double.NaN, 0.5),
            (1, 0, double.PositiveInfinity, 0.5),
        ];
        foreach (var (lifetime, explosiveness, speed, expected) in durations)
            Assert(CouchCoopStreamStaticParticles.RemovalDelaySeconds(lifetime, explosiveness, speed) == expected,
                "the deadline uses the active window left after warmup divided by speed, clamped to 0.5–10 seconds");
    }

    internal static void StartTargetsResolveWithoutTheEngine()
    {
        var restart = StreamStaticParticleStartPatch.ResolveRestart();
        Assert(restart?.DeclaringType == typeof(CpuParticles2D) && !restart.IsStatic,
            "the typed CPU restart target resolves");
        var setter = StreamStaticParticleStartPatch.ResolveEmittingSetter();
        Assert(setter?.DeclaringType == typeof(CpuParticles2D) && !setter.IsStatic
            && setter.GetParameters() is [{ ParameterType: var parameter }] && parameter == typeof(bool),
            "the typed CPU emitting setter resolves with its boolean value");
        CouchCoopStreamStaticParticles.NotifyStarted(null!);
        CouchCoopStreamStaticParticles.NotifyStarted(null!, restart: true);
        Assert(true, "a disarmed start is a no-op without reading any native node");
        CouchCoopStreamStaticParticles.NotifyStopped(null!);
        Assert(true, "a disarmed stop is a no-op without reading any native node");
    }

    private static void RestartReplacesTheDeadline()
    {
        var rig = new DeadlineRig();
        rig.Start(42, 1);
        var old = rig.Timers[0];
        old.Fire();
        Assert(rig.Frames.Count == 1 && rig.Finished.Count == 0, "timeout defers emitter reads by one frame");
        rig.Start(42, 2);
        Assert(old.Cancelled && rig.Timers.Count == 2 && rig.Timers[1].Delay == 2,
            "restart replaces the old deadline using the new burst duration");
        old.Fire();
        rig.Frame();
        Assert(rig.Finished.Count == 0 && rig.Frames.Count == 0, "restart also invalidates an already queued removal");
        rig.Timers[1].Fire();
        rig.Frame();
        Assert(rig.Finished.SequenceEqual([42UL]), "only the replacement burst is drained");
    }

    private static void TreeExitCancelsQueuedRemoval()
    {
        var rig = new DeadlineRig();
        rig.Start(42, 1);
        rig.Timers[0].Fire();
        rig.Deadlines.Cancel(42); // TreeExiting cancels synchronously, before deferred native cleanup.
        rig.Timers[0].Fire();
        rig.Frame();
        Assert(rig.Timers[0].Cancelled && rig.Finished.Count == 0 && rig.Frames.Count == 0,
            "tree exit invalidates both the timer and any dispatched removal");
        rig.Deadlines.Cancel(42);
        Assert(rig.Timers.Count == 1, "repeated tree-exit cancellation is harmless");
    }

    private static void DeactivateCancelsEveryDeadline()
    {
        var rig = new DeadlineRig();
        rig.Start(42, 1);
        rig.Start(43, 2);
        rig.Timers[0].Fire();
        rig.Deadlines.Clear();
        foreach (var timer in rig.Timers) timer.Fire();
        rig.Frame();
        Assert(rig.Timers.All(timer => timer.Cancelled) && rig.Finished.Count == 0,
            "off, demand loss or disarm cancels all timer and frame callbacks");
        rig.Start(42, 3);
        rig.Timers[2].Fire();
        rig.Frame();
        Assert(rig.Finished.SequenceEqual([42UL]), "a later activation can schedule fresh work for the same emitter");
    }

    private static void RemovalRunsOnceOnTheNextFrame()
    {
        var rig = new DeadlineRig();
        rig.Start(42, 0.5);
        rig.Timers[0].Fire();
        rig.Timers[0].Fire();
        Assert(rig.Frames.Count == 1 && rig.Finished.Count == 0, "a timeout queues only one removal frame");
        rig.Frame();
        rig.Timers[0].Fire();
        Assert(rig.Finished.SequenceEqual([42UL]) && rig.Timers[0].Cancelled && rig.Frames.Count == 0,
            "removal disposes the timer and never repeats");
    }

    private static void FailedSchedulingDropsTheEntry()
    {
        Action? staleCallback = null;
        var frames = new Queue<Action>();
        var deadlines = new StreamParticleDeadlines((_, callback) =>
        {
            staleCallback = callback;
            throw new InvalidOperationException("scheduler failed");
        }, frames.Enqueue);
        try
        {
            deadlines.Replace(42, 1, () => throw new Exception("unexpected removal"));
            throw new Exception("expected scheduler failure");
        }
        catch (InvalidOperationException) { }
        staleCallback!();
        Assert(frames.Count == 0, "a failed scheduler cannot leave a callback eligible to remove the emitter");
        deadlines.Cancel(42);
        deadlines.Clear();
    }

    private static void RestoringOneEmitterPreservesOtherSavedProcessing()
    {
        var frozen = new FrozenNodeStates<bool>();
        var first = new ParticleProbe();
        var second = new ParticleProbe();
        Assert(first.Hold(frozen, 42) && second.Hold(frozen, 43), "hold remembers each emitter's own processing state");
        first.Restore(frozen, 42);
        Assert(first.ProcessingInternal && !second.ProcessingInternal && frozen.Count == 1,
            "restart or removal restores only that emitter's internal processing");
        first.Restore(frozen, 42);
        Assert(first.Writes == 2, "a completed burst cannot restore its processing twice");
        second.Restore(frozen, 43);
        Assert(second.ProcessingInternal && frozen.Count == 0,
            "deactivation consumes the remaining saved processing state");
    }

    private static void ExitRestoresSurvivorsAndDropsFreedNodes()
    {
        var survivor = new ExitRig();
        survivor.Exit();
        Assert(survivor.Frozen.Count == 1 && survivor.Writes == 0, "exit retains the saved processing state until deferred cleanup");
        survivor.Frame();
        Assert(survivor.ProcessingInternal && survivor.Writes == 1 && survivor.Frozen.Count == 0,
            "a surviving emitter restores its internal processing exactly once");
        survivor.Frozen.Remember(42, true); // A fresh tracker has frozen the re-entered node.
        survivor.Cleanup();
        Assert(survivor.Frozen.Count == 1 && survivor.Writes == 1,
            "an old exit callback cannot consume a re-entered emitter's newly saved processing state");

        var reentered = new ExitRig();
        reentered.Exit();
        reentered.Cleanup(); // Re-entry replaces the exited tracker before its queued cleanup runs.
        Assert(reentered.Writes == 1 && reentered.Frozen.Count == 0,
            "re-entry restores the old processing state before creating a fresh tracker");
        reentered.Frozen.Remember(42, true);
        reentered.Frame();
        Assert(reentered.Writes == 1 && reentered.Frozen.Count == 1,
            "deferred exit cleanup leaves the replacement tracker's saved processing state intact");

        var freed = new ExitRig();
        freed.Exit();
        freed.Valid = false;
        freed.Frame();
        Assert(freed.Writes == 0 && freed.Frozen.Count == 0, "a freed emitter drops its saved processing state without a native write");
    }

    private static void DeactivationBeforeExitCleanupRestoresOnce()
    {
        foreach (var valid in new[] { true, false })
        {
            var rig = new ExitRig { Valid = valid };
            rig.Exit();
            rig.Deactivate();
            rig.Frame(); // Exercise a dispatched callback even though production also disconnects it.
            Assert(rig.Writes == (valid ? 1 : 0) && rig.Frozen.Count == 0,
                "deactivation before exit cleanup restores a survivor once and skips a freed node");
        }
    }

    private static void FreezeRequiresNativeProcessing()
    {
        foreach (var warmed in new[] { false, true })
        foreach (var oneShot in new[] { false, true })
        {
            foreach (var mode in new[] { Node.ProcessModeEnum.Inherit, Node.ProcessModeEnum.Pausable,
                         Node.ProcessModeEnum.WhenPaused, Node.ProcessModeEnum.Always })
            {
                Assert(CouchCoopStreamStaticParticles.CanFreeze(true, true, true, mode, true, true, false, oneShot, warmed),
                    "each previously accepted live process mode still admits emitting loopers and bursts");
                Assert(!CouchCoopStreamStaticParticles.CanFreeze(true, true, true, mode, false, true, false, oneShot, warmed),
                    "both stages reject inherited disabling or tree pause even when the emitter's own mode is enabled");
            }
            Assert(!CouchCoopStreamStaticParticles.CanFreeze(true, true, true, Node.ProcessModeEnum.Inherit, true, false, false, oneShot, warmed),
                "an emitter whose internal processing is off cannot be held");
            Assert(!CouchCoopStreamStaticParticles.CanFreeze(true, false, true, Node.ProcessModeEnum.Inherit, true, false, false, oneShot, warmed),
                "a finished burst cannot be held even after warmup");
            Assert(!CouchCoopStreamStaticParticles.CanFreeze(false, true, true, Node.ProcessModeEnum.Inherit, true, true, false, oneShot, warmed),
                "an emitter outside the tree never freezes");
            Assert(!CouchCoopStreamStaticParticles.CanFreeze(true, true, false, Node.ProcessModeEnum.Inherit, true, true, false, oneShot, warmed),
                "an invisible emitter never freezes");
            Assert(!CouchCoopStreamStaticParticles.CanFreeze(true, true, true, Node.ProcessModeEnum.Disabled, true, true, false, oneShot, warmed),
                "an independently disabled emitter never freezes");
            Assert(!CouchCoopStreamStaticParticles.CanFreeze(true, true, true, Node.ProcessModeEnum.Inherit, true, true, true, oneShot, warmed),
                "an exempt emitter never freezes");
            Assert(CouchCoopStreamStaticParticles.CanFreeze(true, false, true, Node.ProcessModeEnum.Inherit, true, true, false, oneShot, warmed)
                == (oneShot && warmed), "only a warmed one-shot may freeze after native emission has stopped");
        }
    }

    private static void HeldParentLeavesExistingBurstLive()
    {
        var frozen = new FrozenNodeStates<bool>();
        var parent = new ParticleProbe();
        var child = new ParticleProbe(parent, finishAfterFrames: 2);
        child.Frame();
        Assert(CouchCoopStreamStaticParticles.PlanFreeze(false, warm: false) == StreamParticleFreezePlan.HoldCurrent
            && parent.Hold(frozen, 42), "a running looper holds its current simulation during play");
        Assert(CouchCoopStreamStaticParticles.PlanFreeze(true, warm: false) == StreamParticleFreezePlan.LeaveLive,
            "a running one-shot is left live");
        parent.Frame();
        child.Frame();
        Assert(parent.Mode == Node.ProcessModeEnum.Inherit && parent.CanProcess && parent.Frames == 0,
            "holding the parent stops only its internal process");
        Assert(child.CanProcess && child.Frames == 2 && child.Finished,
            "an inheriting burst below a held looper keeps processing until it finishes");
        parent.Restore(frozen, 42);
        parent.Frame();
        Assert(parent.Frames == 1 && child.Finished, "release resumes only the parent's simulation");
    }

    private static void NewBurstBelowHeldParentWarmsAndFinishes()
    {
        var rig = new DeadlineRig();
        var frozen = new FrozenNodeStates<bool>();
        var parent = new ParticleProbe();
        parent.Hold(frozen, 42);
        var child = new ParticleProbe(parent, finishAfterFrames: 2);
        Assert(CouchCoopStreamStaticParticles.CanFreeze(true, true, true, child.Mode, child.CanProcess,
            child.ProcessingInternal, false, true, false)
            && CouchCoopStreamStaticParticles.PlanFreeze(true) == StreamParticleFreezePlan.WarmBurst,
            "a new inheriting burst can warm below an already held looper");
        child.Frame();
        Assert(child.Frames == 1 && child.Hold(frozen, 43), "the new burst warms, then holds its own process");
        rig.Deadlines.Replace(43, 1, () =>
        {
            child.Restore(frozen, 43);
            child.Frame();
            rig.Finished.Add(43);
        });
        child.Frame();
        Assert(child.Frames == 1, "the child stays held until its deadline");
        rig.Timers[0].Fire();
        rig.Frame();
        Assert(child.Frames == 2 && child.Finished && rig.Finished.SequenceEqual([43UL])
            && !parent.ProcessingInternal && frozen.Count == 1,
            "the deadline restores the child so it can finish while the parent stays held");
    }

    private static void FinishedDuringWarmupCancelsHoldAndDeadline()
    {
        var rig = new DeadlineRig();
        var work = new StreamParticleWork(oneShot: true) { Pending = true };
        var frozen = new FrozenNodeStates<bool>();
        var burst = new ParticleProbe();
        var revision = work.Revision;
        rig.Start(42, 1);
        rig.Timers[0].Fire();
        rig.Frames.Enqueue(() =>
        {
            if (revision == work.Revision) burst.Hold(frozen, 42);
        });
        // The native finished signal can precede the frame that clears internal processing.
        work.CancelFreeze(() => rig.Deadlines.Cancel(42));
        rig.Frame();
        rig.Frame();
        Assert(!work.Pending && rig.Timers[0].Cancelled && rig.Finished.Count == 0 && frozen.Count == 0
            && burst.Writes == 0, "a burst that finished during warmup invalidates the hold and the deadline");
        burst.ProcessingInternal = false;
        Assert(!burst.Hold(frozen, 42) && burst.Writes == 0, "a finished emitter needs no hold or restore");
    }

    private static void StopReleasesFrozenAndPendingEmitters()
    {
        foreach (var alreadyFrozen in new[] { false, true })
        {
            var rig = new DeadlineRig();
            var work = new StreamParticleWork { Pending = !alreadyFrozen };
            var frozen = new FrozenNodeStates<bool>();
            var emitter = new ParticleProbe();
            if (alreadyFrozen) emitter.Hold(frozen, 42);
            var writesBeforeStop = emitter.Writes;
            rig.Start(42, 1);
            rig.Timers[0].Fire(); // Removal was already dispatched when the managed stop arrived.
            var freezeRevision = work.Revision;
            rig.Frames.Enqueue(() =>
            {
                if (freezeRevision == work.Revision) emitter.Hold(frozen, 42);
            });
            void Restore() => emitter.Restore(frozen, 42);
            work.Stop(() => rig.Deadlines.Cancel(42), Restore, rig.Frames.Enqueue);
            Assert(!work.Pending && rig.Timers[0].Cancelled && emitter.Writes == writesBeforeStop,
                "stop immediately invalidates pending work and the deadline while deferring native writes");
            rig.Timers[0].Fire();
            while (rig.Frames.Count > 0) rig.Frame();
            Assert(emitter.ProcessingInternal && emitter.Writes == writesBeforeStop + (alreadyFrozen ? 1 : 0)
                && frozen.Count == 0 && rig.Finished.Count == 0,
                "stop releases a frozen emitter once, leaves a pending emitter live and rejects stray work");
            work.Stop(() => rig.Deadlines.Cancel(42), Restore, rig.Frames.Enqueue);
            rig.Frame();
            Assert(emitter.Writes == writesBeforeStop + (alreadyFrozen ? 1 : 0), "a repeated stop cannot restore a saved processing state twice");
        }
    }

    private static void RestartInvalidatesADeferredStop()
    {
        var work = new StreamParticleWork(oneShot: true);
        Action? deferred = null;
        var restored = false;
        work.Stop(() => { }, () => restored = true, callback => deferred = callback);
        Assert(StreamParticleWork.TryStart(work, restart: true), "a burst restart accepts fresh freeze work");
        deferred!();
        Assert(!restored, "a deferred stop cannot overwrite the state owned by a newer burst");
    }

    private static void LoopStartsWarmAndHold()
    {
        Assert(StreamParticleWork.TryStart(null, restart: false)
            && CouchCoopStreamStaticParticles.PlanFreeze(false) == StreamParticleFreezePlan.WarmLoop,
            "a dormant, untracked looper starts with a warmup and hold, without a burst deadline");

        foreach (var sameFrame in new[] { false, true })
        {
            var work = new StreamParticleWork();
            var restores = 0;
            Action? deferred = null;
            work.Stop(() => { }, () => restores++, callback => deferred = callback);
            if (!sameFrame) deferred!();
            Assert(StreamParticleWork.TryStart(work, restart: false)
                && CouchCoopStreamStaticParticles.PlanFreeze(work.OneShot) == StreamParticleFreezePlan.WarmLoop,
                "a stopped looper's next start warms and holds without a deadline");
            if (sameFrame) deferred!();
            Assert(restores == (sameFrame ? 0 : 1),
                "a stop restores on its own frame but cannot release a newer start in the same frame");
            var revision = work.Revision;
            work.Pending = true;
            Assert(!StreamParticleWork.TryStart(work, restart: false) && work.Revision == revision && work.Pending,
                "a repeated emitting=true cannot invalidate a pending warmup");
            work.Pending = false;
            Assert(!StreamParticleWork.TryStart(work, restart: false) && work.Revision == revision,
                "a repeated emitting=true on a held looper cannot release or warm it again");
            var frozen = new FrozenNodeStates<bool>();
            var emitter = new ParticleProbe();
            emitter.Hold(frozen, 42);
            // Restart enables internal processing natively before the deferred start callback.
            emitter.ProcessingInternal = true;
            Assert(StreamParticleWork.TryStart(work, restart: true) && work.Revision != revision
                && CouchCoopStreamStaticParticles.PlanFreeze(work.OneShot) == StreamParticleFreezePlan.WarmLoop,
                "Restart on a held looper invalidates its old work and warms its cleared buffer without a deadline");
            emitter.Restore(frozen, 42);
            emitter.Frame();
            Assert(emitter.Frames == 1 && emitter.Hold(frozen, 42) && !emitter.ProcessingInternal,
                "a native restart can warm and hold again with a fresh saved processing state");
        }
    }

    private sealed class ParticleProbe(ParticleProbe? parent = null, int finishAfterFrames = int.MaxValue)
    {
        internal readonly Node.ProcessModeEnum Mode = Node.ProcessModeEnum.Inherit;
        internal bool ProcessingInternal = true;
        internal bool CanProcess => Mode != Node.ProcessModeEnum.Disabled && (parent?.CanProcess ?? true);
        internal int Frames;
        internal int Writes;
        internal bool Finished => Frames == finishAfterFrames;

        internal bool Hold(FrozenNodeStates<bool> frozen, ulong id)
            => CouchCoopStreamStaticParticles.TryHoldProcessing(frozen, id, ProcessingInternal, SetProcessing);

        internal void Restore(FrozenNodeStates<bool> frozen, ulong id)
            => CouchCoopStreamStaticParticles.RestoreSavedProcessing(frozen, id, () => true, SetProcessing);

        internal void Frame()
        {
            if (CanProcess && ProcessingInternal) Frames++;
        }

        private void SetProcessing(bool processing)
        {
            ProcessingInternal = processing;
            Writes++;
        }
    }

    private sealed class ExitRig
    {
        internal readonly FrozenNodeStates<bool> Frozen = new();
        private readonly StreamParticleWork _work = new();
        private readonly Queue<Action> _frames = [];
        internal bool Valid = true;
        internal bool ProcessingInternal;
        internal int Writes;

        internal ExitRig() => Frozen.Remember(42, true);
        internal void Exit()
        {
            _work.Invalidate();
            _frames.Enqueue(Cleanup);
        }
        internal void Frame() => _frames.Dequeue()();
        internal void Cleanup() => _work.Cleanup(() => CouchCoopStreamStaticParticles.RestoreSavedProcessing(
            Frozen, 42, () => Valid, Restore));
        internal void Deactivate() => CouchCoopStreamStaticParticles.RestoreSavedProcessing(Frozen, 42, () => Valid, Restore);
        private void Restore(bool processing)
        {
            ProcessingInternal = processing;
            Writes++;
        }
    }

    private sealed class DeadlineRig
    {
        internal readonly List<FakeDeadline> Timers = [];
        internal readonly Queue<Action> Frames = [];
        internal readonly List<ulong> Finished = [];
        internal readonly StreamParticleDeadlines Deadlines;

        internal DeadlineRig() => Deadlines = new((delay, callback) =>
        {
            var timer = new FakeDeadline(delay, callback);
            Timers.Add(timer);
            return timer;
        }, Frames.Enqueue);

        internal void Start(ulong id, double delay) => Deadlines.Replace(id, delay, () => Finished.Add(id));
        internal void Frame() => Frames.Dequeue()();
    }

    private sealed class FakeDeadline(double delay, Action callback) : IDisposable
    {
        internal double Delay { get; } = delay;
        internal bool Cancelled;
        internal void Fire() => callback(); // Exercise token guards even when disconnect races with dispatch.
        public void Dispose() => Cancelled = true;
    }

    private static void Assert(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
        _assertions++;
    }
}
