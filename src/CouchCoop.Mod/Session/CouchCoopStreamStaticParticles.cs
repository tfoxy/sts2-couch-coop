using CouchCoop.Mod.Runtime;
using Godot;

namespace CouchCoop.Mod.Session;

/// <summary>Event-driven CPU particle stills while a capture is armed.</summary>
public static class CouchCoopStreamStaticParticles
{
    // EngineAvailable guards method bodies; engine-typed statics must initialize only behind that guard.
    private static class EngineState
    {
        internal static readonly FrozenNodeStates<bool> Frozen = new();
        internal static readonly Dictionary<CpuParticles2D, Emitter> Emitters = new(ReferenceEqualityComparer.Instance);
        internal static readonly Dictionary<CpuParticles2D, object> PendingStarts = new(ReferenceEqualityComparer.Instance);
        internal static readonly HashSet<Callable> DeferredFrames = [];
        internal static readonly StreamParticleDeadlines Deadlines = new(ScheduleDeadline, NextFrame);
        internal static volatile SceneTree? Tree;
    }

    private const double FinishMarginSeconds = 0.25;
    [ThreadStatic] private static bool _updatingEmitter;
    private static readonly object RequestSync = new();
    private static volatile bool _armed;
    private static volatile bool _desired;
    private static volatile bool _stillParticles;
    private static volatile bool _active;
    private static bool _warmExisting;
    private static int _generation;

    // The screen's setting survives the last viewer and server reload. Capture arming alone gates its effect.
    public static bool StillParticles => _stillParticles;

    internal static void ConfigureInstance(bool headlessSeat, bool headlessDisplay)
        => SetStillParticles(headlessSeat || headlessDisplay);

    public static void SetStillParticles(bool still)
    {
        lock (RequestSync)
        {
            if (_stillParticles == still) return;
            var wasRequested = FreezeRequested;
            _stillParticles = still;
            RecordActivation(wasRequested);
        }
        Reconcile();
    }

    internal static bool FreezeRequested => ShouldFreeze(_armed, _desired || _stillParticles);

    // The legacy stream pages' unanimous demand. The screen's setting takes precedence.
    // Public because the reloadable server calls the process-wide session owner in the mod assembly.
    public static void SetDesired(bool desired)
    {
        lock (RequestSync)
        {
            if (_desired == desired) return;
            var wasRequested = FreezeRequested;
            _desired = desired;
            RecordActivation(wasRequested);
        }
        Reconcile();
    }

    internal static void SetArmed(bool armed)
    {
        lock (RequestSync)
        {
            var wasRequested = FreezeRequested;
            _armed = armed;
            RecordActivation(wasRequested, warmExisting: armed);
        }
        Reconcile();
    }

    internal static bool ShouldFreeze(bool armed, bool desired) => armed && desired;

    internal static double ActiveTimeSeconds(double lifetime, double explosiveness)
    {
        var active = lifetime * (2 - explosiveness);
        return double.IsFinite(active) ? Math.Max(0, active) : 0;
    }

    // A one-shot is caught at half a particle lifetime (shortened by lifetime randomness), never later than half
    // its active window. Half the active window alone can equal a whole particle lifetime for a spread burst, which
    // would freeze a single-particle burst after its only particle died.
    internal static double WarmupSeconds(bool oneShot, double lifetime, double explosiveness, double lifetimeRandomness = 0)
    {
        if (!double.IsFinite(lifetime) || lifetime <= 0) return 0;
        if (!oneShot) return lifetime;
        var randomness = double.IsFinite(lifetimeRandomness) ? Math.Clamp(lifetimeRandomness, 0, 1) : 0;
        var particleMid = lifetime * Math.Min(0.5, 0.9 * (1 - randomness));
        return Math.Max(0, Math.Min(ActiveTimeSeconds(lifetime, explosiveness) / 2, particleMid));
    }

    // Simulated seconds left in a one-shot's active window after its warmup.
    internal static double RemainingSeconds(double lifetime, double explosiveness, double lifetimeRandomness = 0)
        => Math.Max(0, ActiveTimeSeconds(lifetime, explosiveness)
            - WarmupSeconds(true, lifetime, explosiveness, lifetimeRandomness));

    internal static double RemovalDelaySeconds(double lifetime, double explosiveness, double speedScale,
        double lifetimeRandomness = 0)
    {
        var remaining = RemainingSeconds(lifetime, explosiveness, lifetimeRandomness) / Math.Max(speedScale, 0.001);
        return double.IsFinite(remaining) ? Math.Clamp(remaining, 0.5, 10) : 0.5;
    }

    internal static bool CanFreeze(bool insideTree, bool emitting, bool visible, Node.ProcessModeEnum ownMode,
        bool canProcess, bool processingInternal, bool exempt, bool oneShot, bool warmed)
        => insideTree && (emitting || (warmed && oneShot)) && visible
            && ownMode != Node.ProcessModeEnum.Disabled && canProcess && processingInternal && !exempt;

    private static bool CanFreeze(CpuParticles2D node, bool oneShot, bool warmed)
    {
        if (!node.IsInsideTree()) return false;
        return CanFreeze(true, node.Emitting, node.IsVisibleInTree(), node.ProcessMode, node.CanProcess(),
            node.IsProcessingInternal(), IsExempt(node), oneShot, warmed);
    }

    // Disable only the emitter's simulation. Descendants and the emitter's own script still process normally.
    internal static bool TryHoldProcessing(FrozenNodeStates<bool> frozen, ulong id, bool processingInternal,
        Action<bool> setProcessing)
    {
        if (!processingInternal || !frozen.Remember(id, processingInternal)) return false;
        setProcessing(false);
        return true;
    }

    internal static void RestoreSavedProcessing(FrozenNodeStates<bool> frozen, ulong id,
        Func<bool> isValid, Action<bool> restore)
    {
        if (frozen.TryRemove(id, out var processing) && isValid()) restore(processing);
    }

    // A newly armed capture may have empty buffers after visual suspension. During play, keep the
    // current loopers' buffers and let existing bursts finish at their original pace.
    internal static StreamParticleFreezePlan PlanFreeze(bool oneShot, bool warm = true)
    {
        if (!warm) return oneShot ? StreamParticleFreezePlan.LeaveLive : StreamParticleFreezePlan.HoldCurrent;
        return oneShot ? StreamParticleFreezePlan.WarmBurst : StreamParticleFreezePlan.WarmLoop;
    }

    private static void RecordActivation(bool wasRequested, bool warmExisting = false)
    {
        if (!wasRequested && FreezeRequested) _warmExisting = warmExisting;
    }

    internal static bool WarmExistingOnActivation
    {
        get { lock (RequestSync) return _warmExisting; }
    }

    private static void Reconcile()
    {
        if (CouchCoopMod.EngineAvailable) ReconcileWithEngine();
    }

    private static void ReconcileWithEngine()
    {
        if (!FreezeRequested && !_active && EngineState.Tree is null) return;
        // Arming can arrive in a capture signal; the initial walk always waits a full frame.
        GameDeferred.Post(() =>
        {
            if (!FreezeRequested) Deactivate();
            else if (!_active && Engine.GetMainLoop() is SceneTree tree)
            {
                EngineState.Tree = tree;
                NextFrame(Activate);
            }
        });
    }

    private static void Activate()
    {
        if (_active || !FreezeRequested || EngineState.Tree is null) return;
        if (!Patches.StreamStaticParticleStartPatch.Apply()) return;
        _active = true;
        EngineState.Tree.NodeAdded += OnNodeAdded;
        Walk(EngineState.Tree.Root, warm: WarmExistingOnActivation);
        // The walk's requests need an internal process before the buffers can be held.
        NextFrame(() => NextFrame(() => LogTransition("active")));
    }

    private static void Deactivate()
    {
        if (_active) LogTransition("inactive");
        _active = false;
        _generation++;
        if (EngineState.Tree is { } tree && GodotObject.IsInstanceValid(tree))
        {
            tree.NodeAdded -= OnNodeAdded;
            foreach (var callback in EngineState.DeferredFrames) tree.Disconnect(SceneTree.SignalName.ProcessFrame, callback);
        }
        EngineState.DeferredFrames.Clear();
        EngineState.Deadlines.Clear();
        EngineState.PendingStarts.Clear();
        foreach (var emitter in EngineState.Emitters.Values)
        {
            Restore(emitter);
            emitter.Disconnect();
        }
        EngineState.Emitters.Clear();
        EngineState.Tree = null;
    }

    private static void LogTransition(string transition)
        => CouchCoopLog.Info($"[stream-particles] {transition}: frozen loopers={EngineState.Emitters.Values.Count(e => e.Frozen && !e.OneShot)}, "
            + $"one-shots={EngineState.Emitters.Values.Count(e => e.Frozen && e.OneShot)}");

    // A settings request (including an unchanged value) can sample the actual drawing process in a dev build.
    // This also works for seats with no HTTP listener. There is no recurring scene walk.
    public static void LogMeasurement()
    {
#if COUCHCOOP_DEV_PATHS
        if (CouchCoopMod.EngineAvailable && System.Environment.GetEnvironmentVariable("COUCHCOOP_PARTICLE_DIAG") == "1")
            GameNextFrame.Schedule(LogMeasurementOnGameThread);
#endif
    }

#if COUCHCOOP_DEV_PATHS
    private static void LogMeasurementOnGameThread()
    {
        if (Engine.GetMainLoop() is not SceneTree tree) return;
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var cpuTicks = process.TotalProcessorTime.Ticks;
        var monotonicMs = System.Environment.TickCount64;
        var active = 0;
        var held = 0;
        Count(tree.Root);
        CouchCoopLog.Info($"[stream-particles] measurement pid={process.Id} still={(_stillParticles ? 1 : 0)} "
            + $"armed={(_armed ? 1 : 0)} active={active} held={held} cpuTicks={cpuTicks} monotonicMs={monotonicMs}");

        void Count(Node node)
        {
            if (CouchCoopHeadlessVisualSuspender.IsParticleFreezeExemptSubtreeRoot(node.GetType().Name)
                || CouchCoopHeadlessVisualSuspender.IsOffscreenExtractionSubtreeRoot(node.Name.ToString())) return;
            if (node is CpuParticles2D particles && particles.IsVisibleInTree())
            {
                // Include held bursts that have stopped emitting but still have a visible buffer.
                if (EngineState.Frozen.Contains(particles.GetInstanceId()))
                {
                    held++;
                    active++;
                }
                else if (CanFreeze(particles, particles.OneShot, warmed: false)) active++;
            }
            foreach (var child in node.GetChildren()) Count(child);
        }
    }
#endif

    private static void NextFrame(Action action)
    {
        if (EngineState.Tree is null) return;
        var generation = _generation;
        Callable callback = default;
        callback = Callable.From(() =>
        {
            EngineState.DeferredFrames.Remove(callback);
            if (generation == _generation) action();
        });
        EngineState.DeferredFrames.Add(callback);
        GameDeferred.Register(() => EngineState.Tree.Connect(SceneTree.SignalName.ProcessFrame, callback, (uint)GodotObject.ConnectFlags.OneShot));
    }

    private static void OnNodeAdded(Node node)
        => NextFrame(() =>
        {
            if (_active && GodotObject.IsInstanceValid(node) && node.IsInsideTree() && !IsExempt(node)) Walk(node);
        });

    internal static void NotifyStarted(CpuParticles2D node, bool restart = false)
    {
        if (!_active || !FreezeRequested || _updatingEmitter) return;
        // The hook only invalidates managed work; every emitter read waits until the next frame.
        EngineState.Emitters.TryGetValue(node, out var emitter);
        if (emitter?.Exited == true) emitter = null;
        if (!StreamParticleWork.TryStart(emitter, restart)) return;
        if (emitter is not null)
            EngineState.Deadlines.Cancel(emitter.Id);
        var token = new object();
        EngineState.PendingStarts[node] = token;
        var startedAt = System.Environment.TickCount64;
        NextFrame(() =>
        {
            if (!EngineState.PendingStarts.TryGetValue(node, out var pending) || pending != token) return;
            EngineState.PendingStarts.Remove(node);
            if (!_active || !GodotObject.IsInstanceValid(node) || !node.IsInsideTree() || IsExempt(node)) return;
            var current = Track(node);
            current.Invalidate();
            EngineState.Deadlines.Cancel(current.Id);
            Restore(current);
            current.Retired = false;
            current.StartedAtMsec = startedAt;
            QueueFreeze(current);
        });
    }

    internal static void NotifyStopped(CpuParticles2D node)
    {
        if (!_active || !FreezeRequested || _updatingEmitter) return;
        EngineState.PendingStarts.Remove(node);
        if (!EngineState.Emitters.TryGetValue(node, out var emitter)) return;
        emitter.Stop(() => EngineState.Deadlines.Cancel(emitter.Id), () =>
        {
            if (_active && !emitter.Exited) Restore(emitter);
        }, NextFrame);
    }

    private static bool IsExempt(Node node)
    {
        for (Node? ancestor = node; ancestor is not null; ancestor = ancestor.GetParent())
            if (CouchCoopHeadlessVisualSuspender.IsParticleFreezeExemptSubtreeRoot(ancestor.GetType().Name)
                || CouchCoopHeadlessVisualSuspender.IsOffscreenExtractionSubtreeRoot(ancestor.Name.ToString())) return true;
        return false;
    }

    private static void Walk(Node node, bool warm = true)
    {
        if (CouchCoopHeadlessVisualSuspender.IsParticleFreezeExemptSubtreeRoot(node.GetType().Name)
            || CouchCoopHeadlessVisualSuspender.IsOffscreenExtractionSubtreeRoot(node.Name.ToString())) return;
        if (node is CpuParticles2D { Emitting: true } particles)
        {
            if (!EngineState.PendingStarts.ContainsKey(particles)) QueueFreeze(Track(particles), warm);
        }
        foreach (var child in node.GetChildren()) Walk(child, warm);
    }

    private static Emitter Track(CpuParticles2D node)
    {
        if (EngineState.Emitters.TryGetValue(node, out var emitter))
        {
            if (!emitter.Exited) return emitter;
            emitter.CleanupExited();
        }
        emitter = new Emitter(node);
        EngineState.Emitters.Add(node, emitter);
        node.VisibilityChanged += emitter.VisibilityChanged;
        node.Finished += emitter.Finished;
        node.TreeExiting += emitter.TreeExiting;
        return emitter;
    }

    private static void QueueFreeze(Emitter emitter, bool warm = true)
    {
        var node = emitter.Node;
        if (!_active || !FreezeRequested || emitter.Exited || emitter.Pending || emitter.Frozen || emitter.Retired
            || EngineState.PendingStarts.ContainsKey(node) || !GodotObject.IsInstanceValid(node)
            || !CanFreeze(node, emitter.OneShot, warmed: false)) return;
        emitter.OneShot = node.OneShot;
        var plan = PlanFreeze(emitter.OneShot, warm);
        if (plan == StreamParticleFreezePlan.LeaveLive) return;
        if (plan == StreamParticleFreezePlan.HoldCurrent)
        {
            Hold(emitter, warmed: false);
            return;
        }
        emitter.Pending = true;
        var revision = emitter.Revision;
        var warmup = WarmupSeconds(node.OneShot, node.Lifetime, node.Explosiveness, node.LifetimeRandomness);
        _updatingEmitter = true;
        try { node.RequestParticlesProcess((float)warmup); }
        finally { _updatingEmitter = false; }
        if (plan == StreamParticleFreezePlan.WarmBurst)
        {
            var delay = RemovalDelaySeconds(node.Lifetime, node.Explosiveness, node.SpeedScale, node.LifetimeRandomness);
            var remaining = RemainingSeconds(node.Lifetime, node.Explosiveness, node.LifetimeRandomness);
            var elapsedSinceStart = emitter.StartedAtMsec is { } startedAt
                ? Math.Max(0, System.Environment.TickCount64 - startedAt) / 1000d : 0;
            EngineState.Deadlines.Replace(emitter.Id, Math.Max(0, delay - elapsedSinceStart), () => FinishBurst(emitter, remaining));
        }
        NextFrame(() => NextFrame(() =>
        {
            if (revision != emitter.Revision) return;
            emitter.Pending = false;
            Hold(emitter, warmed: true);
        }));
    }

    private static void Hold(Emitter emitter, bool warmed)
    {
        var node = emitter.Node;
        // A prepared burst can stop emitting during warmup while its particles are still alive.
        if (!_active || !FreezeRequested || emitter.Exited || !GodotObject.IsInstanceValid(node)
            || !CanFreeze(node, emitter.OneShot, warmed))
        {
            EngineState.Deadlines.Cancel(emitter.Id);
            return;
        }
        if (TryHoldProcessing(EngineState.Frozen, emitter.Id, node.IsProcessingInternal(), node.SetProcessInternal))
            emitter.Frozen = true;
    }

    private static void Restore(Emitter emitter)
    {
        var updating = _updatingEmitter;
        _updatingEmitter = true;
        try
        {
            RestoreSavedProcessing(EngineState.Frozen, emitter.Id, () => GodotObject.IsInstanceValid(emitter.Node),
                emitter.Node.SetProcessInternal);
            emitter.Frozen = false;
        }
        finally { _updatingEmitter = updating; }
    }

    private static void FinishBurst(Emitter emitter, double remaining)
    {
        emitter.Invalidate();
        emitter.Retired = true;
        var node = emitter.Node;
        if (!_active || !FreezeRequested || emitter.Exited || !GodotObject.IsInstanceValid(node)
            || !node.IsInsideTree()) return;
        _updatingEmitter = true;
        try
        {
            Restore(emitter);
            // Let Godot clear the buffer and deliver its own finished signal on the next internal process.
            node.RequestParticlesProcess((float)(remaining + FinishMarginSeconds));
        }
        finally { _updatingEmitter = false; }
    }

    private static IDisposable ScheduleDeadline(double delaySeconds, Action callback)
    {
        return GameDeferred.Delay(EngineState.Tree!, delaySeconds, callback);
    }



    private sealed class Emitter(CpuParticles2D node) : StreamParticleWork(node.OneShot)
    {
        internal ulong Id { get; } = node.GetInstanceId();
        internal CpuParticles2D Node { get; } = node;
        internal bool Frozen;
        internal bool Exited;
        internal bool Retired;
        internal long? StartedAtMsec;

        internal void VisibilityChanged() => NextFrame(() => QueueFreeze(this));

        // Godot can emit finished one internal frame before disabling its own processing.
        internal void Finished()
        {
            if (!OneShot || Frozen) return;
            Retired = true;
            CancelFreeze(() => EngineState.Deadlines.Cancel(Id));
        }

        internal void TreeExiting()
        {
            // Only bookkeeping in the signal. Native subscriptions are released outside it.
            Exited = true;
            Invalidate();
            EngineState.Deadlines.Cancel(Id);
            EngineState.PendingStarts.Remove(Node);
            NextFrame(CleanupExited);
        }

        internal void CleanupExited() => Cleanup(() =>
            {
                Restore(this);
                EngineState.Emitters.Remove(Node);
                Disconnect();
            });

        internal void Disconnect()
        {
            if (!GodotObject.IsInstanceValid(Node)) return;
            Node.VisibilityChanged -= VisibilityChanged;
            Node.Finished -= Finished;
            Node.TreeExiting -= TreeExiting;
        }
    }
}

internal enum StreamParticleFreezePlan { LeaveLive, HoldCurrent, WarmLoop, WarmBurst }

/// <summary>Invalidates deferred freeze work before stops or exits release the saved processing state.</summary>
internal class StreamParticleWork(bool oneShot = false)
{
    internal int Revision;
    internal bool Pending;
    internal bool OneShot = oneShot;
    private bool _running = true;
    private bool _cleanedUp;

    internal static bool TryStart(StreamParticleWork? work, bool restart)
    {
        if (work is null) return true;
        // Loopers keep emitting until stopped. Repeated emitting=true must preserve their current buffer.
        if (!restart && !work.OneShot && work._running) return false;
        work._running = true;
        work.Invalidate();
        return true;
    }

    internal void Invalidate()
    {
        Revision++;
        Pending = false;
    }

    internal void Stop(Action cancelDeadline, Action restore, Action<Action> nextFrame)
    {
        _running = false;
        CancelFreeze(cancelDeadline);
        var revision = Revision;
        nextFrame(() =>
        {
            if (revision == Revision) restore();
        });
    }

    internal void CancelFreeze(Action cancelDeadline)
    {
        Invalidate();
        cancelDeadline();
    }

    internal void Cleanup(Action cleanup)
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        cleanup();
    }
}

/// <summary>One removal deadline per burst, invalidated even after its timeout queued a frame callback.</summary>
internal sealed class StreamParticleDeadlines(Func<double, Action, IDisposable> schedule, Action<Action> nextFrame)
{
    private sealed class PendingDeadline
    {
        internal IDisposable? Timer;
        internal bool Queued;
    }

    private readonly Dictionary<ulong, PendingDeadline> _pending = [];

    internal void Replace(ulong id, double delaySeconds, Action finish)
    {
        Cancel(id);
        var pending = new PendingDeadline();
        _pending[id] = pending;
        try
        {
            pending.Timer = schedule(delaySeconds, () =>
            {
                if (_pending.GetValueOrDefault(id) != pending || pending.Queued) return;
                pending.Queued = true;
                nextFrame(() =>
                {
                    if (_pending.GetValueOrDefault(id) != pending) return;
                    Cancel(id);
                    finish();
                });
            });
        }
        catch
        {
            Cancel(id);
            throw;
        }
    }

    internal void Cancel(ulong id)
    {
        if (_pending.Remove(id, out var pending)) pending.Timer?.Dispose();
    }

    internal void Clear()
    {
        foreach (var id in _pending.Keys.ToArray()) Cancel(id);
    }
}
