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

    // Freeze decorators on the main thread so the browser can replay their motion locally.
    // Reapply ProcessOnly on each scan because Godot can re-enable callbacks when a node becomes ready.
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

    /// <summary>Determine whether a Spine node still needs its processing disabled on this scan.</summary>
    public static bool ShouldAssertSpineFreeze(bool alreadyDisabled, bool looksLikeSpine)
        => !alreadyDisabled && looksLikeSpine;

    // Reapply the spine freeze if processing resumes. Keep the first saved process mode for thaw.
    // Use base-node APIs so the freeze needs no Spine runtime calls.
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

            // Let off-screen extraction rigs update their pose before capture.
            if (IsOffscreenExtractionSubtreeRoot(node.Name.ToString()))
            {
                continue;
            }

            // Skip class probes for nodes with processing already disabled.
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

    // Match the native Spine class or managed type name through Godot's base-node APIs.
    private static bool LooksLikeSpine(Node node)
        => node.GetClass().Contains("Spine", StringComparison.OrdinalIgnoreCase)
            || node.GetType().Name.Contains("Spine", StringComparison.OrdinalIgnoreCase);

    /// <summary>Toggle the always-on spine freeze at runtime. OFF resumes frozen skeletons; ON re-freezes.</summary>
    public static void SetFreezeSpines(bool on)
    {
        if ((_started && _freezeSpine) == on) return;
        if (on && !EnsureFreezeMachinery()) return;
        _freezeSpine = on;
        // Cap the death delay because a frozen spine may never deliver the animation event it awaits.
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
