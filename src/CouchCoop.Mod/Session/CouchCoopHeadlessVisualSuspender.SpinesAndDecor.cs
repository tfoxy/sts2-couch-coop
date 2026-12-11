using CouchCoop.Mod.Runtime;
using Godot;
using System;

namespace CouchCoop.Mod.Session;

public static partial class CouchCoopHeadlessVisualSuspender
{
    public static void SetStreamFreezeSpines(bool on)
    {
        if (_streamFreezeSpines == on) return;
        _streamFreezeSpines = on;
        CouchCoopStreamSpineStills.Reconcile();
    }

    // Walk the tree and freeze every decorative per-frame animator (by C# type name) not already frozen, using the
    // per-type mechanism from <see cref="DecorativeAnimatorTypes"/>. Runs ALWAYS (not idle-gated) so their transform
    // churn never reaches the mirror producer; the browser reproduces the motion on its own clock.
    // Alloc-free DFS, main thread only (SetProcess is thread-guarded).
    //
    // The ProcessOnly branch RE-ASSERTS on every scan (two cheap bool reads) instead of gating on the dedup set,
    // because Godot re-enables processing at NOTIFICATION_READY for any node whose script overrides `_Process`
    // (node.cpp NOTIFICATION_READY → set_process(true)). A node caught by a scan BEFORE its ready would otherwise
    // stay unfrozen forever; here the next scan picks it back up.
    private static void FreezeDecorativeAnimators(Node root)
    {
        var froze = 0;
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();

            // An OFF-SCREEN EXTRACTION subtree is exempt, subtree and all (see IsOffscreenExtractionSubtreeRoot).
            // All three walks share the shape because they share the hazard: the bake's own nodes must run.
            if (IsOffscreenExtractionSubtreeRoot(node.Name.ToString()))
            {
                continue;
            }

            if (node.ProcessMode != Node.ProcessModeEnum.Disabled
                && DecorativeAnimatorTypes.TryGetValue(node.GetType().Name, out var how))
            {
                if (how == DecorFreeze.WholeNode)
                {
                    if (EngineState.DecorativeFrozenIds.Remember(node.GetInstanceId(), node.ProcessMode))
                    {
                        node.ProcessMode = Node.ProcessModeEnum.Disabled;
                        froze++;
                    }
                }
                else if (node.IsProcessing() || node.IsPhysicsProcessing())
                {
                    if (EngineState.DecorativeProcessFrozenIds.Remember(node.GetInstanceId(),
                            new ProcessFlags(node.IsProcessing(), node.IsPhysicsProcessing())))
                    {
                        froze++;
                    }
                    node.SetProcess(false);
                    node.SetPhysicsProcess(false);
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
                $"[suspend] froze {froze} decorative animator node(s) "
                + $"(total held: process-only {EngineState.DecorativeProcessFrozenIds.Count}, whole-node {EngineState.DecorativeFrozenIds.Count})");
        }
    }

    /// <summary>
    /// Freeze-walk decision for ONE node in <see cref="FreezeAllSpine"/>: a spine node that is not already frozen
    /// gets frozen — every scan, unconditionally.
    ///
    /// <para>Note what this signature deliberately does NOT take: "have we frozen this id before". That was the
    /// bug. The walk used to read <c>… &amp;&amp; LooksLikeSpine(node) &amp;&amp; _spineFrozenIds.Add(id)</c>, so
    /// the dedup set doubled as the gate and any node whose <c>ProcessMode</c> came back — anything that writes it,
    /// or a Godot instance id recycled onto a fresh node after the original was freed (the set is never swept of
    /// dead ids) — was skipped forever while the log still counted it as held. The decorative walk's ProcessOnly
    /// branch has always re-asserted for the same class of reason; this brings the spine walk in line.</para>
    ///
    /// <para>Pure (no Godot node) so <c>HeadlessSpineFreezeTests</c> can assert it without a live scene tree, like
    /// <see cref="ShouldNudgeOnFreeze"/> and <see cref="ComputeEffectiveFreezes"/> above.</para>
    /// </summary>
    public static bool ShouldAssertSpineFreeze(bool alreadyDisabled, bool looksLikeSpine)
        => !alreadyDisabled && looksLikeSpine;

    // Walk the tree and freeze every spine node (SpineSprite / SpineMesh2D / SpineSlotNode / SpineBoneNode) not
    // already frozen. Runs ALWAYS (not idle-gated) so the game-side skeletal deformation never runs — the browser
    // plays a baked clip off its own wall-clock and the producer's CreatureAnimator hook keeps anim-type changes
    // flowing. The original process mode is retained for runtime thaw. Alloc-free DFS; base-Node APIs only
    // (identifies spine by native class string, never calls a spine-godot method). The cheap ProcessMode check
    // runs before LooksLikeSpine's GetClass() native read.
    //
    // RE-ASSERTS on every scan, like the decorative walk's ProcessOnly branch above and for the same reason: the
    // dedup set is a REPORTING set (how many nodes we hold), never the gate. It used to be the gate —
    // `… && LooksLikeSpine(node) && _spineFrozenIds.Add(id)` — which meant a spine node whose ProcessMode came BACK
    // (anything that writes ProcessMode on it, or an instance id recycled by Godot's ObjectDB onto a fresh node
    // after the original was freed; the set is never swept of dead ids) was skipped forever, silently un-freezing
    // one creature's skeleton for the rest of the run while the log still counted it as held. Re-asserting is free
    // in the steady state: an already-Disabled node short-circuits on the ProcessMode read and never reaches either
    // the GetClass probe or the write.
    private static int FreezeAllSpine(Node root) => FreezeAllSpine(root, EngineState.SpineFrozenIds);

    internal static int FreezeAllSpine(Node root, FrozenNodeStates<Node.ProcessModeEnum> frozenIds,
        Action<Node>? onFrozen = null)
    {
        var froze = 0;
        var refroze = 0;
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();

            // SELF-FREEING one-shot VFX overlays are exempt, subtree and all (see SpineFreezeExemptScriptTypes).
            if (SpineFreezeExemptScriptTypes.Contains(node.GetType().Name))
            {
                continue;
            }

            // An OFF-SCREEN EXTRACTION subtree is exempt, subtree and all — freezing the detached rig a render is
            // posing makes it capture a stale pose, which a viewer can trigger on a WINDOWED host just by ticking
            // "freeze spines" in the panel (see IsOffscreenExtractionSubtreeRoot). Reading Name costs a StringName
            // + a string per node per rescan; the walk already allocates a managed wrapper per GetChild, and the
            // marker is a NAME precisely because the type is too broad to key on.
            if (IsOffscreenExtractionSubtreeRoot(node.Name.ToString()))
            {
                continue;
            }

            // The cheap ProcessMode read still gates the native GetClass probe (unchanged), so an already-frozen
            // node costs one property read per scan and nothing else.
            var frozenAlready = node.ProcessMode == Node.ProcessModeEnum.Disabled;
            if (ShouldAssertSpineFreeze(frozenAlready, !frozenAlready && LooksLikeSpine(node)))
            {
                var firstFreeze = frozenIds.Remember(node.GetInstanceId(), node.ProcessMode);
                node.ProcessMode = Node.ProcessModeEnum.Disabled;
                if (firstFreeze)
                {
                    froze++;
                }
                else
                {
                    refroze++; // already held, but something had put it back — the bug this branch shape fixes
                }
                onFrozen?.Invoke(node);
            }

            var childCount = node.GetChildCount();
            for (var i = 0; i < childCount; i++)
            {
                stack.Push(node.GetChild(i));
            }
        }

        if (froze > 0 || refroze > 0)
        {
            CouchCoopLog.Info(
                $"[suspend] froze {froze} spine node(s) (total held {frozenIds.Count}"
                + (refroze > 0 ? $", re-froze {refroze} that had come back)" : ")"));
        }

        return froze;
    }

    // Match the whole spine-godot node family by native class string (SpineSprite / SpineMesh2D / SpineSlotNode /
    // SpineBoneNode) without referencing the spine-godot GDExtension type or calling any of its methods — the
    // per-frame skeletal deformation lives on these nodes. GetClass() returns the native class for a GDExtension
    // node (GetType().Name is just Godot.Node2D), so it is the reliable identifier.
    private static bool LooksLikeSpine(Node node)
        => node.GetClass().Contains("Spine", StringComparison.OrdinalIgnoreCase)
            || node.GetType().Name.Contains("Spine", StringComparison.OrdinalIgnoreCase);

    /// <summary>Toggle the always-on spine freeze at runtime. OFF resumes frozen skeletons; ON re-freezes.</summary>
    public static void SetFreezeSpines(bool on)
    {
        if ((_started && _freezeSpine) == on) return;
        if (on && !EnsureFreezeMachinery()) return;
        _freezeSpine = on;
        // A frozen spine never raises the `deathParticles` animation event the beast's death delay waits on, and
        // nothing bounds that wait — so freezing spine ANYWHERE arms the same boss-death deadlock the windowless
        // branch already caps at startup. Apply the cap alongside the
        // freeze that creates the hazard (idempotent; an explicit positive cap override is honoured).
        if (on) Patches.HeadlessDeathDelayCapPatch.Apply();
        GameDeferred.Post(() =>
        {
            if (_enabled && _freezeSpine)
            {
                if (RootOrNull() is { } root) FreezeAllSpine(root);
            }
            else Unfreeze(EngineState.SpineFrozenIds);
        });
    }

    /// <summary>
    /// Toggle the always-on decorative freeze (intent/counter/flame animators) at runtime. OFF resumes BOTH
    /// mechanisms, restoring the original process mode or callback flags; ON re-freezes immediately.
    /// </summary>
    public static void SetFreezeDecor(bool on)
    {
        if ((_started && _freezeDecor) == on) return;
        if (on && !EnsureFreezeMachinery()) return;
        _freezeDecor = on;
        GameDeferred.Post(() =>
        {
            if (_enabled && _freezeDecor)
            {
                if (RootOrNull() is { } root) FreezeDecorativeAnimators(root);
            }
            else
            {
                Unfreeze(EngineState.DecorativeFrozenIds);
                UnfreezeProcess(EngineState.DecorativeProcessFrozenIds);
            }
        });
    }

    // Restore exactly the state captured before the first freeze, then release the ids, including freed nodes.
    internal static void Unfreeze(FrozenNodeStates<Node.ProcessModeEnum> frozenIds)
    {
        var resumed = 0;
        frozenIds.Restore((id, mode) =>
        {
            if (GodotObject.InstanceFromId(id) is Node node && GodotObject.IsInstanceValid(node))
            {
                node.ProcessMode = mode;
                resumed++;
            }
        });
        if (resumed > 0)
        {
            CouchCoopLog.Info($"[suspend] runtime toggle — resumed {resumed} frozen node(s)");
        }
    }

    // Twin of Unfreeze for the ProcessOnly mechanism: restore the `_Process`/`_PhysicsProcess` callbacks the freeze
    // cleared (ProcessMode was never touched, so there is nothing to restore there) and clear the dedup set so a
    // later re-enable freezes them again. Runs on the main thread (called from the deferred setter).
    private static void UnfreezeProcess(FrozenNodeStates<ProcessFlags> frozenIds)
    {
        var resumed = 0;
        frozenIds.Restore((id, flags) =>
        {
            if (GodotObject.InstanceFromId(id) is Node node && GodotObject.IsInstanceValid(node))
            {
                node.SetProcess(flags.Process);
                node.SetPhysicsProcess(flags.PhysicsProcess);
                resumed++;
            }
        });
        if (resumed > 0)
        {
            CouchCoopLog.Info($"[suspend] runtime toggle — resumed _process on {resumed} decorative node(s)");
        }
    }

    internal static bool IsSpineFreezeExempt(string scriptType, string nodeName)
        => SpineFreezeExemptScriptTypes.Contains(scriptType) || IsOffscreenExtractionSubtreeRoot(nodeName);
}
