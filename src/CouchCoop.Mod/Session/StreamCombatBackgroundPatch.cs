using CouchCoop.Mod.Runtime;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using CouchCoop.Mod.Patches;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace CouchCoop.Mod.Session;

/// <summary>Grow a fight's background until it covers the whole width while a wide stream owns the seat.</summary>
internal static class StreamCombatBackgroundPatch
{
    // Width of the art in %BgContainer's own units, centred on the node's origin. Where that origin lands on screen
    // (its place in the scene, the encounter camera) comes from the node's real transform.
    internal const float ArtWidth = 2765;
    private const string BackgroundPath = "%BgContainer";

    private static bool _applied;
    private static readonly Placement<Control> Backdrop = new(
        Valid, node => node.Scale, (node, scale) => node.Scale = scale,
        (node, game, width) => Cover(game,
            node.GetParent() is CanvasItem parent ? parent.GetGlobalTransformWithCanvas() : Transform2D.Identity,
            node.Position, node.PivotOffset, width));
    private static readonly StreamCreaturePlacementPatch.DeferredResize<Control> Resize = new(
        action =>
        {
            if (Engine.GetMainLoop() is SceneTree tree)
                GameDeferred.Register(() => tree.Connect(SceneTree.SignalName.ProcessFrame, Callable.From(action),
                    (uint)GodotObject.ConnectFlags.OneShot));
        },
        node => Backdrop.Register(node));

    internal static MethodInfo? ResolveWindowChange()
        => typeof(NCombatSceneContainer).GetMethod("OnWindowChange",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, Type.EmptyTypes);

    internal static MethodInfo? ResolveReady()
        => typeof(NCombatRoom).GetMethod(nameof(NCombatRoom._Ready),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly, Type.EmptyTypes);

    internal static void Apply()
    {
        if (_applied) return;
        _applied = true;
        var harmony = new Harmony("com.couchcoop.stream-combat-background");
        Patch(harmony, ResolveWindowChange, "OnWindowChange", nameof(AfterWindowChange));
        Patch(harmony, ResolveReady, nameof(NCombatRoom._Ready), nameof(AfterReady));
    }

    private static void Patch(Harmony harmony, Func<MethodInfo?> resolve, string method, string postfix)
    {
        try
        {
            var target = resolve() ?? throw new MissingMethodException(method);
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(StreamCombatBackgroundPatch), postfix));
        }
        catch (Exception exception)
        {
            CouchCoopPatchDiagnostics.PatchFailed(nameof(StreamCombatBackgroundPatch),
                $"{method}: {exception.GetType().Name}: {exception.Message}", costsCoop: false);
        }
    }

    // Ownership transitions run on the main thread, before capture or mirror work resumes.
    internal static void SetWidth(int width)
    {
        Backdrop.SetWidth(width);
        if (!Backdrop.Wide) { Resize.Cancel(); return; }
        Queue(NCombatRoom.Instance);
    }

    // The game has just written its own scale over ours: drop what was remembered and size again next frame.
    private static void AfterWindowChange(NCombatSceneContainer __instance)
    {
        if (!Backdrop.Wide) return;
        var background = __instance.GetNodeOrNull<Control>(BackgroundPath);
        if (!Valid(background)) return;
        Backdrop.Forget(background);
        Resize.Queue(background);
    }

    private static void AfterReady(NCombatRoom __instance)
    {
        if (Backdrop.Wide) Queue(__instance);
    }

    private static void Queue(NCombatRoom? room)
    {
        if (!Valid(room)) return;
        var background = room.GetNodeOrNull<Control>(BackgroundPath);
        if (Valid(background)) Resize.Queue(background);
    }

    private static bool Valid([NotNullWhen(true)] GodotObject? node)
        => node is Node n && GodotObject.IsInstanceValid(n) && !n.IsQueuedForDeletion();

    // Canvas x runs from 0 to width. The pivot stays put while the node scales, so each edge asks for its own
    // distance from the pivot divided by the art's reach on that side at scale one.
    internal static float Cover(float game, Transform2D parent, Vector2 position, Vector2 pivot, int width)
    {
        if (width <= 1920) return game;
        var anchor = (parent * (position + pivot)).X;
        var unit = parent.X.X;
        var left = (pivot.X + ArtWidth / 2) * unit;
        var right = (ArtWidth / 2 - pivot.X) * unit;
        if (left <= 0 || right <= 0) return game;
        return Math.Max(game, Math.Max(anchor / left, (width - anchor) / right));
    }

    internal sealed class Placement<T>(Func<T, bool> valid, Func<T, Vector2> read, Action<T, Vector2> write,
        Func<T, float, int, float> cover) where T : class
    {
        // The game's own scale of every node written since the game last set it.
        private readonly Dictionary<T, Vector2> _game = new();
        private int _width = 1920;
        internal bool Wide => _width > 1920;

        internal void SetWidth(int width)
        {
            _width = Math.Max(1920, width);
            if (Wide) return;
            foreach (var (node, scale) in _game)
                if (valid(node)) write(node, scale);
            _game.Clear();
        }

        internal void Register(T node)
        {
            if (!Wide || !valid(node)) return;
            foreach (var stale in _game.Keys.Where(node => !valid(node)).ToArray()) _game.Remove(stale);
            if (!_game.TryGetValue(node, out var game)) _game.Add(node, game = read(node));
            write(node, Vector2.One * cover(node, game.X, _width));
        }

        internal void Forget(T node) => _game.Remove(node);
    }
}
