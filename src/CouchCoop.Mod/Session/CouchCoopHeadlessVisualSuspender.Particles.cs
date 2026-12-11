using CouchCoop.Mod.Runtime;
using Godot;
using System;
using System.Collections.Generic;

namespace CouchCoop.Mod.Session;

public static partial class CouchCoopHeadlessVisualSuspender
{
    // Walk the tree and freeze every particle node (GpuParticles2D / CpuParticles2D) not already frozen. Runs
    // ALWAYS (not idle-gated) so the game-side particle sim never runs — the browser re-runs it from the streamed
    // particle spec. The original process mode is retained for runtime thaw. Alloc-free DFS. Base-Node APIs only.
    // Subtrees under a <see cref="ParticleFreezeExemptScriptTypes"/> root are skipped whole (self-freeing VFX).
    private static int FreezeAllParticles(Node root)
    {
        var froze = 0;
        var nudged = 0;
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();

            // SELF-FREEING one-shot particle VFX are exempt, subtree and all (see ParticleFreezeExemptScriptTypes).
            if (IsParticleFreezeExemptSubtreeRoot(node.GetType().Name))
            {
                continue;
            }

            // …as is an OFF-SCREEN EXTRACTION subtree (see IsOffscreenExtractionSubtreeRoot). It lives for
            // milliseconds and is freed, so its particles are nobody's idle-CPU problem.
            if (IsOffscreenExtractionSubtreeRoot(node.Name.ToString()))
            {
                continue;
            }

            if (node.ProcessMode != Node.ProcessModeEnum.Disabled
                && node is GpuParticles2D or CpuParticles2D
                && EngineState.ParticleFrozenIds.Remember(node.GetInstanceId(), node.ProcessMode))
            {
                node.ProcessMode = Node.ProcessModeEnum.Disabled;
                froze++;

                // A one-shot caught MID-BURST owes an end-of-cycle its disabled process can no longer deliver: the
                // `finished` its listeners await, and the `Emitting` clear that otherwise latches true forever
                // (and keeps the browser drawing the burst). Schedule both for the burst's natural end. Reading
                // the spec here — before anything else touches the node — is a plain property read on the main
                // thread.
                if (TryScheduleFinishNudge(node))
                {
                    nudged++;
                }
            }

            var childCount = node.GetChildCount();
            for (var i = 0; i < childCount; i++)
            {
                stack.Push(node.GetChild(i));
            }
        }

        if (froze > 0)
        {
            CouchCoopLog.Info(
                $"[suspend] froze {froze} particle node(s) (total held {EngineState.ParticleFrozenIds.Count}"
                + (nudged > 0 ? $", {nudged} mid-burst one-shot(s) scheduled for an end-of-burst nudge)" : ")"));
        }

        return froze;
    }

    // ---- One-shot end-of-burst nudge --------------------------------------------------------------------------

    /// <summary>
    /// Freeze-time decision: does this particle node owe a synthesized end-of-burst (the <c>finished</c> its
    /// listeners await, and the <c>Emitting</c> clear the mirror reads)? Only a ONE-SHOT that is currently
    /// EMITTING does — a looping emitter never reports finished and never self-clears <c>Emitting</c> (the game
    /// owns that flag; see <see cref="ComputeDueNudgeActions"/>), and an idle one-shot has either not started or
    /// already ended. Pure (no Godot node) so <c>HeadlessParticleFinishNudgeTests</c> can assert it without a live
    /// scene tree.
    /// </summary>
    public static bool ShouldNudgeOnFreeze(bool oneShot, bool emitting) => oneShot && emitting;

    /// <summary>
    /// Restart-hook decision (<c>HeadlessParticleRestartNudgePatch</c>): a <c>Restart()</c> / <c>Emitting = true</c>
    /// on a node the freeze walk ALREADY froze starts a burst whose process will never run, so a one-shot needs the
    /// same nudge. A not-yet-frozen node needs nothing — the next freeze walk sees it emitting and schedules then.
    /// Pure, for the same reason as <see cref="ShouldNudgeOnFreeze"/>.
    /// </summary>
    public static bool ShouldNudgeOnRestart(bool alreadyFrozen, bool oneShot) => alreadyFrozen && oneShot;

    // Gate before any native node access: disabled machinery cannot owe a synthesized finish.
    internal static bool ShouldObserveParticleRestart(bool enabled, bool hasFrozenParticles)
        => enabled && hasFrozenParticles;

    /// <summary>
    /// How long after the burst starts Godot itself would emit <c>finished</c>, plus a margin. Godot's one-shot
    /// cycle runs for <c>lifetime * (2 - explosiveness)</c> (particles.cpp <c>active_time</c>: with
    /// explosiveness 1 every particle is born at t=0 so the cycle is one lifetime; with explosiveness 0 births are
    /// spread over a full lifetime, so the last particle dies at 2× lifetime). Clamped to
    /// [<see cref="MinFinishNudgeSeconds"/>, <see cref="MaxFinishNudgeSeconds"/>] so a degenerate spec can neither
    /// fire before the client has drawn the burst nor pin a pending entry indefinitely. Pure/static for tests.
    /// </summary>
    public static double FinishNudgeDelaySeconds(double lifetime, double explosiveness)
    {
        var active = lifetime * (2.0 - explosiveness) + FinishNudgeMarginSeconds;
        if (!double.IsFinite(active))
        {
            return MinFinishNudgeSeconds;
        }

        return Math.Clamp(active, MinFinishNudgeSeconds, MaxFinishNudgeSeconds);
    }

    /// <summary>What a DUE nudge performs on one frozen node — the two halves of the end-of-cycle its own
    /// (disabled) process owes. Public for <c>HeadlessParticleFinishNudgeTests</c>.</summary>
    public readonly record struct FinishNudgeActions(bool EmitFinished, bool ClearEmitting);

    /// <summary>
    /// Due-time decision table for one pending nudge. Pure (no Godot node, no clock) so
    /// <c>HeadlessParticleFinishNudgeTests</c> can assert it without a live scene tree.
    ///
    /// <para>The <c>finished</c> emit is unconditional: it is the signal the listeners are already awaiting, and by
    /// the due time the burst is over however the flag ended up (the game may have called
    /// <c>SetEmitting(false)</c> on the frozen node in the meantime — the listener still never got its signal).</para>
    ///
    /// <para>The <c>Emitting</c> clear is NOT. It is only ever the write the node's own process would have made, so
    /// it is refused unless the node is still a LATCHED ONE-SHOT. Clearing a LOOPER would stop an emitter the game
    /// deliberately has running (the game owns that flag for a looping emitter — it turns it off through
    /// <c>NParticlesContainer</c> when it wants it off), and a one-shot that already reads not-emitting owes
    /// nothing: either the game stopped it, or the freeze was lifted at runtime and the node's own process ended
    /// the cycle itself. That second guard also makes a re-fire inert, so the clear can never ping-pong with
    /// <c>HeadlessParticleRestartNudgePatch</c> (which ignores <c>Emitting = false</c> writes for the same reason).</para>
    /// </summary>
    public static FinishNudgeActions ComputeDueNudgeActions(bool oneShot, bool emitting)
        => new(EmitFinished: true, ClearEmitting: oneShot && emitting);

    /// <summary>
    /// The tick a nudge scheduled at <paramref name="scheduledAtMs"/> comes due — the ONE clock rule both halves
    /// of <see cref="ComputeDueNudgeActions"/> ride, so neither can drift toward "act at freeze time". Pure, with
    /// <see cref="IsFinishNudgeDue"/>, so the whole burst timeline is replayable in a test.
    /// </summary>
    public static long FinishNudgeDueMs(long scheduledAtMs, double delaySeconds)
        => scheduledAtMs + (long)Math.Round(delaySeconds * 1000.0);

    /// <summary>Whether a pending nudge due at <paramref name="dueMs"/> has come due at <paramref name="nowMs"/>.</summary>
    public static bool IsFinishNudgeDue(long dueMs, long nowMs) => dueMs <= nowMs;

    // Read the node's one-shot spec and, if it is a mid-burst one-shot, queue its end-of-burst for the burst's
    // natural end. Main thread only (plain Godot property reads). Returns true when an entry was queued.
    private static bool TryScheduleFinishNudge(Node node)
        => node switch
        {
            GpuParticles2D gpu => TryScheduleFinishNudge(
                node, ShouldNudgeOnFreeze(gpu.OneShot, gpu.Emitting), gpu.Lifetime, gpu.Explosiveness),
            CpuParticles2D cpu => TryScheduleFinishNudge(
                node, ShouldNudgeOnFreeze(cpu.OneShot, cpu.Emitting), cpu.Lifetime, cpu.Explosiveness),
            _ => false,
        };

    private static bool TryScheduleFinishNudge(Node node, bool shouldNudge, double lifetime, double explosiveness)
    {
        if (!shouldNudge)
        {
            return false;
        }

        ScheduleFinishNudge(node.GetInstanceId(), FinishNudgeDelaySeconds(lifetime, explosiveness));
        return true;
    }

    // Queue (or re-arm — a later Restart wins) the pending end-of-burst for a node id.
    private static void ScheduleFinishNudge(ulong instanceId, double delaySeconds)
    {
        var dueMs = FinishNudgeDueMs(System.Environment.TickCount64, delaySeconds);
        lock (_nudgeGate)
        {
            _pendingFinishNudges[instanceId] = dueMs;
        }
        ReconcileTimerDemandOnMainThread();
    }

    /// <summary>
    /// Called by <c>HeadlessParticleRestartNudgePatch</c>'s Harmony postfixes when the game calls
    /// <c>Restart()</c> or sets <c>Emitting = true</c> on a particle node. Only nodes the freeze walk ALREADY froze
    /// need a nudge (see <see cref="ShouldNudgeOnRestart"/>); the rest are handled by the next freeze walk.
    /// Runs on the game main thread by construction — a Godot node API like <c>Restart()</c> is only legal there.
    /// Never throws: particle bookkeeping must not be able to disrupt the game.
    /// </summary>
    public static void NotifyParticleRestarted(GodotObject node)
    {
        if (!ShouldObserveParticleRestart(_enabled, EngineState.ParticleFrozenIds.Count > 0)) return;

        try
        {
            if (node is not (GpuParticles2D or CpuParticles2D) || !GodotObject.IsInstanceValid(node))
            {
                return;
            }

            var alreadyFrozen = EngineState.ParticleFrozenIds.Contains(node.GetInstanceId());
            switch (node)
            {
                case GpuParticles2D gpu when ShouldNudgeOnRestart(alreadyFrozen, gpu.OneShot):
                    ScheduleFinishNudge(gpu.GetInstanceId(), FinishNudgeDelaySeconds(gpu.Lifetime, gpu.Explosiveness));
                    break;
                case CpuParticles2D cpu when ShouldNudgeOnRestart(alreadyFrozen, cpu.OneShot):
                    ScheduleFinishNudge(cpu.GetInstanceId(), FinishNudgeDelaySeconds(cpu.Lifetime, cpu.Explosiveness));
                    break;
            }
        }
        catch
        {
            // Never let the nudge bookkeeping surface inside a game call.
        }
    }

    // Runs on the game main thread (Timer.Timeout). Fire the end-of-burst owed by every pending nudge whose
    // natural burst time has elapsed. Collect-under-lock then fire outside it: the emit runs arbitrary game
    // listeners (the VFX's own QueueFree chain), which must never re-enter the map while it's held.
    private static void FlushFinishNudges(long nowMs)
    {
        if (_pendingFinishNudges.Count == 0)
        {
            return;
        }

        List<ulong>? due = null;
        lock (_nudgeGate)
        {
            foreach (var pending in _pendingFinishNudges)
            {
                if (IsFinishNudgeDue(pending.Value, nowMs))
                {
                    (due ??= []).Add(pending.Key);
                }
            }

            if (due is null)
            {
                return;
            }

            foreach (var id in due)
            {
                _pendingFinishNudges.Remove(id);
            }
        }

        foreach (var id in due)
        {
            FireFinishNudge(id);
        }
    }

    // Deliver the end-of-burst a frozen one-shot's disabled process owes: the `Emitting` clear, then the
    // `finished` signal. Both are Object-layer calls — ProcessMode.Disabled gates the node's per-frame
    // NOTIFICATION_PROCESS, not its property setters or its signal dispatch — so a frozen node can still do both.
    // The node may have been freed since we queued (the scene changed, the creature died); InstanceFromId +
    // IsInstanceValid is the same validity guard Unfreeze uses.
    //
    // ORDER IS LOAD-BEARING: `finished` is what the self-freeing VFX await, so its listeners commonly QueueFree the
    // subtree this node lives in. Writing the flag AFTER that would be a write to a node on its way out (at best a
    // no-op, at worst a disposed-object throw), and the flag write is the half the browser mirror reads. Clear
    // first, emit second.
    //
    // The clear does not re-arm anything: HeadlessParticleRestartNudgePatch's set_Emitting postfix only nudges on a
    // write of TRUE, and ComputeDueNudgeActions refuses a clear on a node that already reads not-emitting — two
    // independent reasons the pair cannot self-perpetuate.
    private static void FireFinishNudge(ulong instanceId)
    {
        try
        {
            if (GodotObject.InstanceFromId(instanceId) is not { } target || !GodotObject.IsInstanceValid(target))
            {
                return;
            }

            var (oneShot, emitting) = target switch
            {
                GpuParticles2D gpu => (gpu.OneShot, gpu.Emitting),
                CpuParticles2D cpu => (cpu.OneShot, cpu.Emitting),
                _ => (false, false),
            };

            var actions = ComputeDueNudgeActions(oneShot, emitting);
            if (actions.ClearEmitting)
            {
                switch (target)
                {
                    case GpuParticles2D gpu:
                        gpu.Emitting = false;
                        break;
                    case CpuParticles2D cpu:
                        cpu.Emitting = false;
                        break;
                }
            }

            if (actions.EmitFinished)
            {
                target.EmitSignal(GpuParticles2D.SignalName.Finished);
            }
        }
        catch (Exception exception)
        {
            CouchCoopLog.Info(
                $"[suspend] finish-nudge fire failed for {instanceId}: "
                + $"{exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>
    /// The particle-freeze exemption DECISION, kept pure (a bare type name, no Godot node) so
    /// <c>HeadlessParticleFreezeExemptionTests</c> can assert it without a live scene tree. True ⇒ the freeze walk
    /// skips this node AND everything under it, so the VFX's own one-shot particles run to <c>finished</c> and it
    /// frees itself. See <see cref="ParticleFreezeExemptScriptTypes"/> for why the exemption exists.
    /// </summary>
    public static bool IsParticleFreezeExemptSubtreeRoot(string typeName)
        => ParticleFreezeExemptScriptTypes.Contains(typeName);

    /// <summary>
    /// Whether this node roots an off-screen EXTRACTION subtree, which all three freeze walks skip wholesale.
    /// </summary>
    /// <remarks>
    /// <para>
    /// THE BUG THIS FIXES IS REACHABLE IN THE SHIPPED PRODUCT, with no env var and no flag. The freezes are not
    /// headless-only (see the "NOT headless-ONLY any more" paragraph on this class): a viewer ticking "freeze
    /// spines" in the browser Settings panel calls <see cref="SetFreezeSpines"/> → <c>EnsureFreezeMachinery</c> →
    /// a rescan-only install → <see cref="FreezeAllSpine"/> on ANY instance, including a WINDOWED host that can
    /// really render. All three walks are an unconditional DFS from <c>SceneTree.Root</c> — not scoped to the main
    /// viewport or to <c>CurrentScene</c>, and a <c>SubViewport</c>'s children are ordinary children — so the walk
    /// reaches the detached rig inside an extraction viewport and sets <c>ProcessMode=Disabled</c>. spine-godot
    /// deforms in <c>NOTIFICATION_INTERNAL_PROCESS</c>, so a frozen rig never re-poses and the extraction captures
    /// a stale pose. In other words: a viewer flipping a panel checkbox can corrupt the host's subsequent spine
    /// still renders. The freeze re-asserts on every rescan, so it is not a race a short render reliably wins.
    /// </para>
    /// <para>
    /// This is NOT about making a <c>--headless</c> bake work. This was verified: a windowless bake is dead for
    /// an unrelated reason that no process mode can fix (the dummy renderer hands back each mesh surface's
    /// creation-time arrays forever, so the geometry never advances however the rig is posed). Anyone reading
    /// this later should not infer that the exemption enables headless extraction — it does not.
    /// </para>
    /// <para>
    /// SCOPE, guarded honestly. The match is on the NAME, not on the C# type: the node is a plain
    /// <c>SubViewport</c>, so a type match would exempt every off-screen viewport the GAME renders — handing back
    /// exactly the CPU this suspender exists to reclaim, silently. Keying on the name is also what makes ONE rule
    /// cover every extraction site (spirectl parents a viewport onto the root in six places, not just the geometry
    /// baker's) instead of an allow-list that has to chase them. An extraction subtree is nobody's idle-CPU
    /// problem either way: it exists for milliseconds and is freed, which is why all three walks (spine, particles,
    /// decorative) skip it rather than just the spine one.
    /// </para>
    /// <para>
    /// PREFIX-MATCHED, and this is load-bearing rather than lenient. Godot UNIQUIFIES duplicate sibling names, so
    /// a second extraction viewport alive under the root at the same time is not
    /// <c>Sts2OffscreenExtraction</c> — it is <c>Sts2OffscreenExtraction2</c>, or an engine-generated
    /// <c>@Sts2OffscreenExtraction@3</c>. An EXACT match therefore exempts the first and silently freezes the
    /// second, which is the original bug back again, now intermittent and load-dependent. The uniquifier only ever
    /// APPENDS (after at most one leading <c>@</c>), so trimming that one character makes this a plain
    /// <c>StartsWith</c>. This mirrors <c>Spirectl.Sts2.Sts2OffscreenExtraction.IsExtractionSubtreeRoot</c>
    /// EXACTLY — the two are one contract and must answer identically for every input.
    /// </para>
    /// <para>
    /// The scope guard survives the widening: a prefix match still cannot reach "every SubViewport", because the
    /// only names it admits are ones that START with a marker nothing but spirectl stamps.
    /// </para>
    /// </remarks>
    public static bool IsOffscreenExtractionSubtreeRoot(string? nodeName)
    {
        if (string.IsNullOrEmpty(nodeName))
        {
            return false;
        }

        var name = nodeName[0] == '@' ? nodeName[1..] : nodeName;
        return name.StartsWith(OffscreenExtractionNodeName, StringComparison.Ordinal);
    }

    // ---- Runtime control (browser Settings panel via the WS `settings` message) ---------------------------------
    // These flip the always-on freezes / frame-rate at runtime so a viewer can A/B the optimizations from the
    // mirror. Safe from any thread: every Godot touch (ProcessMode / SetProcess / Engine.MaxFps / tree walk) is
    // marshalled onto the game main thread via GameDeferred.Post(...), exactly like
    // Install/NotifyMainThreadActivity. Turning a freeze OFF restores the saved node state and clears the
    // bookkeeping; turning it ON re-freezes immediately (not just on the next scan) so the effect is instant.
    //
    // ANY instance, not just a headless one. An ON that finds no machinery installs it in rescan-only mode
    // first (EnsureFreezeMachinery). While disabled, setters update only the configuration for the next enable.
    // The same checkbox works on the host's own windowed game, including nodes that spawn afterwards.

    /// <summary>
    /// Toggle the always-on particle freeze at runtime. OFF resumes frozen particle sims; ON re-freezes.
    /// Turning it OFF also drops every pending end-of-burst nudge: those nodes are running their own process
    /// again, so they will end their own cycles (emit the real <c>finished</c>, clear their own <c>Emitting</c>)
    /// and a synthesized one would double-fire the signal.
    /// </summary>
    public static void SetFreezeParticles(bool on)
    {
        if ((_started && _freezeParticles) == on) return;
        if (on && !EnsureFreezeMachinery()) return;
        _freezeParticles = on;
        // Frozen one-shots owe their listeners a `finished` they can no longer emit; the freeze walk schedules one
        // for the nodes it catches mid-burst, and this hook covers bursts (re)started afterwards. Applied here
        // rather than only in Install because an on-demand install starts with the flag OFF. Idempotent +
        // best-effort.
        if (on) Patches.HeadlessParticleRestartNudgePatch.Apply();
        GameDeferred.Post(() =>
        {
            if (_enabled && _freezeParticles)
            {
                if (RootOrNull() is { } root) FreezeAllParticles(root);
            }
            else
            {
                Unfreeze(EngineState.ParticleFrozenIds);
                ClearPendingFinishNudges();
            }
        });
    }

    // Drop every queued `finished` emit (used when the particle freeze is turned off at runtime — the nodes own
    // their own `finished` again). Public-adjacent only through SetFreezeParticles; kept separate for clarity.
    private static void ClearPendingFinishNudges()
    {
        int dropped;
        lock (_nudgeGate)
        {
            dropped = _pendingFinishNudges.Count;
            _pendingFinishNudges.Clear();
        }

        if (dropped > 0)
        {
            CouchCoopLog.Info($"[suspend] runtime toggle — dropped {dropped} pending particle finish-nudge(s)");
        }
        ReconcileTimerDemandOnMainThread();
    }
}
