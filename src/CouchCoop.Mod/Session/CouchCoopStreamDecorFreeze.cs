using CouchCoop.Mod.Runtime;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Nodes.Combat;
using Spirectl.Sts2.Embedding;
using System.Reflection;
using DecorFreeze = CouchCoop.Mod.Session.CouchCoopHeadlessVisualSuspender.DecorFreeze;

namespace CouchCoop.Mod.Session;

/// <summary>Event-driven decorative suspension for a unanimously opted-in render capture.</summary>
public static class CouchCoopStreamDecorFreeze
{
    private const string IntentRefreshHarmonyId = "com.couchcoop.stream-intent-refresh";

    // EngineAvailable guards method bodies; engine-typed statics must initialize only behind that guard.
    private static class EngineState
    {
        internal static readonly FrozenNodeStates<Node.ProcessModeEnum> Modes = new();
        internal static readonly FrozenNodeStates<bool> Processes = new();
        internal static readonly Dictionary<ulong, (Node Node, Action Exit, Control? IntentHolder)> Tracked = [];
        internal static readonly HashSet<Callable> DeferredFrames = [];
        internal static readonly HashSet<string> UnsupportedGlyphs = [];
        internal static readonly GodotRenderStreamCapture Capture = new();
        internal static readonly CouchCoopStreamIntentAnnouncer<Texture2D> Intents = new(
            SubscribeIntentRefresh, NextFrame, Capture.FlipbookBegin, Capture.FlipbookCancel);
        internal static Action? DirectIntentRefreshed;
        internal static SceneTree? Tree;
    }

    private static volatile bool _armed;
    private static volatile bool _desired;
    private static volatile bool _tweensDesired;
    private static volatile bool _intentsDesired;
    private static volatile bool _active;
    private static volatile bool _tweensActive;
    private static volatile bool _intentsActive;
    private static int _generation;

    public static bool Active => _active;
    public static bool IntentsActive => _intentsActive;
    // Any interested stream page enables schedule capture; playback is negotiated per client.
    public static bool ClientTweensActive => _tweensActive;
    public static event Action? Changed;

    public static void SetDesired(bool decor, bool tweens) => SetDesired(decor, tweens, intents: false);

    public static void SetDesired(bool decor, bool tweens, bool intents)
    {
        if (_desired == decor && _tweensDesired == tweens && _intentsDesired == intents) return;
        _desired = decor;
        _tweensDesired = tweens;
        _intentsDesired = intents;
        Reconcile();
    }

    internal static void SetArmed(bool armed)
    {
        _armed = armed;
        Reconcile();
    }

    internal static bool ShouldFreeze(bool armed, bool desired) => armed && desired;

    internal static DecorFreeze? PolicyFor(string type, bool intents) => type switch
    {
        "NEnergyCounter" => DecorFreeze.ProcessOnly,
        "NIntent" when intents => DecorFreeze.ProcessOnly,
        "NRestSiteFireVfx" => DecorFreeze.WholeNode,
        _ => null
    };

    private static void Reconcile()
    {
        if (CouchCoopMod.EngineAvailable) ReconcileWithEngine();
    }

    private static void ReconcileWithEngine()
    {
        GameDeferred.Post(() =>
        {
            if (!ShouldFreeze(_armed, _desired)) Deactivate();
            else if (_intentsActive && !_intentsDesired)
            {
                DeactivateIntents();
                Changed?.Invoke();
            }
            if (Engine.GetMainLoop() is not SceneTree tree) return;
            EngineState.Tree = tree;
            // All reads and the initial walk wait one frame, including calls from capture signals.
            NextFrame(() =>
            {
                var before = (_active, _tweensActive, _intentsActive);
                if (ShouldFreeze(_armed, _desired))
                {
                    var activateIntents = _intentsDesired && !_intentsActive && TryActivateIntents();
                    if (!_active) tree.NodeAdded += OnNodeAdded;
                    if (!_active || activateIntents) Walk(tree.Root, _intentsActive || activateIntents);
                    _active = true;
                    _intentsActive |= activateIntents;
                }
                _tweensActive = ShouldFreeze(_armed, _tweensDesired);
                if (before != (_active, _tweensActive, _intentsActive)) Changed?.Invoke();
            });
        });
    }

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

    internal static bool MayFreeze(string type) => PolicyFor(type, intents: true) is not null;

    // The tree reports every node of an added subtree on its own, thousands in a combat, and few can freeze.
    private static void OnNodeAdded(Node node)
    {
        if (MayFreeze(node.GetType().Name)) NextFrame(() => FreezeAdded(node));
    }

    private static void FreezeAdded(Node node)
    {
        if (!_active || !ShouldFreeze(_armed, _desired) || !GodotObject.IsInstanceValid(node) || !node.IsInsideTree()) return;
        for (Node? ancestor = node; ancestor is not null; ancestor = ancestor.GetParent())
            if (CouchCoopHeadlessVisualSuspender.IsOffscreenExtractionSubtreeRoot(ancestor.Name.ToString())) return;
        Freeze(node, _intentsActive && _intentsDesired);
    }

    private static void Walk(Node node, bool intents)
    {
        if (CouchCoopHeadlessVisualSuspender.IsOffscreenExtractionSubtreeRoot(node.Name.ToString())) return;
        Freeze(node, intents);
        foreach (var child in node.GetChildren()) Walk(child, intents);
    }

    private static void Freeze(Node node, bool intents)
    {
        var type = node.GetType().Name;
        var policy = PolicyFor(type, intents);
        var intent = type == "NIntent";
        var holder = intent && policy is not null
            ? node.GetNodeOrNull<Control>(EmbeddableIntentFrames.HolderRelativePath) : null;
        if (policy is not null && (!intent || holder is not null))
        {
            var id = node.GetInstanceId();
            if (!EngineState.Tracked.ContainsKey(id))
            {
                Action exit = () => NextFrame(() => Restore(id));
                EngineState.Tracked.Add(id, (node, exit, holder));
                node.TreeExiting += exit;
                if (holder is not null)
                {
                    holder.VisibilityChanged += EngineState.Intents.ScheduleRefresh;
                    EngineState.Intents.Track(id, () => ReadIntent(node), () =>
                    {
                        FreezeProcess(id, node);
                        holder.Position = EmbeddableIntentFrames.HolderRestPosition;
                    }, () => RestoreProcess(id, node));
                }
                else if (policy == DecorFreeze.ProcessOnly)
                {
                    FreezeProcess(id, node);
                }
                else
                {
                    EngineState.Modes.Remember(id, node.ProcessMode);
                    node.ProcessMode = Node.ProcessModeEnum.Disabled;
                }
            }
        }
    }

    private static StreamIntentFrames<Texture2D>? ReadIntent(Node node)
    {
        if (!GodotObject.IsInstanceValid(node) || !node.IsInsideTree()
            || !EmbeddableIntentFrames.TryReadFrames(node, out var glyph, out var animation, out var textures))
            return null;

        // A hidden glyph draws nothing until the badge is shown.
        if (!glyph.IsVisibleInTree()) return null;

        var glyphType = glyph.GetType();
        if (!SupportsIntentGlyph(glyphType))
        {
            WarnUnsupportedGlyph($"glyph type {glyphType.Name}");
            return null;
        }
        var sprite = (Sprite2D)glyph;
        if (sprite is { RegionEnabled: true } or { Hframes: > 1 } or { Vframes: > 1 } or { FlipH: true } or { FlipV: true })
        {
            WarnUnsupportedGlyph("Sprite2D glyph uses a region, sprite sheet, or flip");
            return null;
        }

        var offset = sprite.Offset;
        var centered = sprite.Centered;
        var frames = textures.Select(texture => new RenderStreamFlipbookFrame<Texture2D>(
            texture, IntentFrameRect(texture.GetSize(), offset, centered))).ToArray();
        return new(sprite.GetInstanceId(), animation, frames, texture => sprite.Texture = texture);
    }

    internal static bool SupportsIntentGlyph(Type glyphType) => typeof(Sprite2D).IsAssignableFrom(glyphType);

    // Capture applies AtlasTexture margins after receiving this node-local rectangle.
    internal static Rect2 IntentFrameRect(Vector2 size, Vector2 offset, bool centered)
        => new(centered ? offset - size / 2 : offset, size);

    private static void WarnUnsupportedGlyph(string reason)
    {
        if (EngineState.UnsupportedGlyphs.Add(reason))
            CouchCoopLog.Warn($"[stream-decor] leaving intent live: {reason}");
    }

    private static bool TryActivateIntents()
    {
        try
        {
            if (!EngineState.Capture.HasFlipbooks) return false;
            EngineState.Intents.Activate();
            return true;
        }
        catch (Exception exception)
        {
            CouchCoopLog.Warn($"[stream-decor] intent refresh unavailable: {exception.Message}");
            return false;
        }
    }

    internal static MethodInfo ResolveDirectIntentRefresh()
        => SymbolExtensions.GetMethodInfo<NCreature, Task>(creature => creature.UpdateIntent(Array.Empty<Creature>()));

    private static Action SubscribeIntentRefresh(Action refresh)
    {
        var tracker = CombatManager.Instance.StateTracker;
        void CombatStateChanged(CombatState _) => refresh();

        // A direct intent replacement can change the icon independently of the combat-state event.
        var target = ResolveDirectIntentRefresh();
        var harmony = new Harmony(IntentRefreshHarmonyId);
        harmony.Patch(target, postfix: new HarmonyMethod(typeof(CouchCoopStreamDecorFreeze), nameof(AfterDirectIntentRefresh)));
        EngineState.DirectIntentRefreshed = refresh;
        tracker.CombatStateChanged += CombatStateChanged;
        return () =>
        {
            tracker.CombatStateChanged -= CombatStateChanged;
            EngineState.DirectIntentRefreshed = null;
            try
            {
                harmony.Unpatch(target, HarmonyPatchType.Postfix, IntentRefreshHarmonyId);
            }
            catch (Exception exception)
            {
                CouchCoopLog.Warn($"[stream-decor] intent refresh patch cleanup failed: {exception.Message}");
            }
        };
    }

    private static void AfterDirectIntentRefresh() => EngineState.DirectIntentRefreshed?.Invoke();

    private static void FreezeProcess(ulong id, Node node)
    {
        EngineState.Processes.Remember(id, node.IsProcessing());
        node.SetProcess(false);
    }

    private static void RestoreProcess(ulong id, Node node)
    {
        if (EngineState.Processes.TryRemove(id, out var process) && GodotObject.IsInstanceValid(node))
            node.SetProcess(process);
    }

    private static void Restore(ulong id)
    {
        if (!EngineState.Tracked.Remove(id, out var tracked)) return;
        if (tracked.IntentHolder is { } holder)
        {
            if (GodotObject.IsInstanceValid(holder))
                holder.VisibilityChanged -= EngineState.Intents.ScheduleRefresh;
            EngineState.Intents.Remove(id);
        }
        else RestoreProcess(id, tracked.Node);
        var valid = GodotObject.IsInstanceValid(tracked.Node);
        if (EngineState.Modes.TryRemove(id, out var mode) && valid) tracked.Node.ProcessMode = mode;
        if (valid) tracked.Node.TreeExiting -= tracked.Exit;
    }

    private static void DeactivateIntents()
    {
        _intentsActive = false;
        EngineState.Intents.Deactivate();
        foreach (var (id, tracked) in EngineState.Tracked.ToArray())
            if (tracked.IntentHolder is not null) Restore(id);
    }

    private static void Deactivate()
    {
        var changed = _active || _tweensActive;
        if (EngineState.Tree is { } tree && GodotObject.IsInstanceValid(tree))
        {
            tree.NodeAdded -= OnNodeAdded;
            foreach (var callback in EngineState.DeferredFrames) tree.Disconnect(SceneTree.SignalName.ProcessFrame, callback);
        }
        EngineState.DeferredFrames.Clear();
        _generation++;
        if (_intentsActive) DeactivateIntents();
        foreach (var id in EngineState.Tracked.Keys.ToArray()) Restore(id);
        _active = false;
        _tweensActive = false;
        EngineState.Tree = null;
        if (changed) Changed?.Invoke();
    }
}
