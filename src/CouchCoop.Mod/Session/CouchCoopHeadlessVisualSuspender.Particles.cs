using CouchCoop.Mod.Runtime;
using Godot;
using System;
using System.Collections.Generic;

namespace CouchCoop.Mod.Session;

public static partial class CouchCoopHeadlessVisualSuspender
{
    // Freeze particle simulation for browser replay, saving each node's process mode for thaw.
    // Skip exempt effects and off-screen extraction subtrees.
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

            // Let off-screen extraction finish with its own particles running.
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

                // Schedule both halves of completion at the natural burst end so the browser can draw its tail.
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

    /// <summary>Schedule completion for an emitting one-shot whose process is being frozen.</summary>
    public static bool ShouldNudgeOnFreeze(bool oneShot, bool emitting) => oneShot && emitting;

    /// <summary>Schedule completion when a one-shot starts on a node already held frozen.</summary>
    public static bool ShouldNudgeOnRestart(bool alreadyFrozen, bool oneShot) => alreadyFrozen && oneShot;

    // Gate before any native node access: disabled machinery cannot owe a synthesized finish.
    internal static bool ShouldObserveParticleRestart(bool enabled, bool hasFrozenParticles)
        => enabled && hasFrozenParticles;

    /// <summary>
    /// Use the engine's one-shot duration, <c>lifetime * (2 - explosiveness)</c>, plus a margin.
    /// Clamp the delay to give the mirror time to draw and bound how long work stays queued.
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
    /// Always deliver the owed <c>finished</c> signal. Clear <c>Emitting</c> only on a still-emitting
    /// one-shot so the game retains control of looping emitters.
    /// </summary>
    public static FinishNudgeActions ComputeDueNudgeActions(bool oneShot, bool emitting)
        => new(EmitFinished: true, ClearEmitting: oneShot && emitting);

    /// <summary>Compute the common due time for the signal and emitting-flag repair.</summary>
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
    /// Queue a finish nudge on the game main thread when a frozen one-shot starts or restarts.
    /// Keep completion bookkeeping failures out of the game's particle calls.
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

    // Clear Emitting before signaling finished because listeners can free the subtree.
    // Node setters and signals still work with processing disabled. The restart hook ignores the clear.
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

    /// <summary>Whether this script type roots a subtree whose particles must finish on their own.</summary>
    public static bool IsParticleFreezeExemptSubtreeRoot(string typeName)
        => ParticleFreezeExemptScriptTypes.Contains(typeName);

    /// <summary>
    /// Skip off-screen extraction subtrees so their rigs can update before capture.
    /// Match spirectl's marker prefix after an optional leading <c>@</c> to allow Godot's unique sibling names.
    /// </summary>
    public static bool IsOffscreenExtractionSubtreeRoot(string? nodeName)
    {
        if (string.IsNullOrEmpty(nodeName))
        {
            return false;
        }

        var name = nodeName[0] == '@' ? nodeName[1..] : nodeName;
        return name.StartsWith(OffscreenExtractionNodeName, StringComparison.Ordinal);
    }

    // Settings changes defer game-state writes to the main thread. While disabled, setters save
    // the configuration for the next enable.

    /// <summary>
    /// Toggle the particle freeze. On thaw, discard pending nudges because the nodes finish their own bursts.
    /// </summary>
    public static void SetFreezeParticles(bool on)
    {
        if ((_started && _freezeParticles) == on) return;
        if (on && !EnsureFreezeMachinery()) return;
        _freezeParticles = on;
        // An on-demand install starts with the particle freeze off, so apply the restart hook here too.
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

    // Return completion to the emitters when they thaw.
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
