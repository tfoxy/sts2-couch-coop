using CouchCoop.MirrorProtocol.SceneModel;
using CouchCoop.Mod.Server;
using Godot;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;

namespace CouchCoop.Mod.Session;

internal static class RenderStreamBackground
{
    // Opt-in capture group. The hosted page still identifies these roots by scene and path.
    internal const string RootGroup = "scenewire_background_root";
    private static StringName? _rootGroupName;

    internal static bool IsRoot(Node node, string name) =>
        node is CanvasItem && IsRoot(node, name, n => n.SceneFilePath, n => n.Name.ToString(),
            n => n.GetParent(), n => n.GetChildren(includeInternal: true), TakesInput);

    internal readonly record struct InputFacts(bool Button = false, bool Clickable = false, bool Pickable = false,
        bool Focusable = false, bool ProcessesInput = false, Control.MouseFilterEnum? Filter = null);

    // Plain controls and textures default to Stop and Pass. Neither filter implies an action,
    // so the live node adapter can skip reading MouseFilter altogether.
    internal static bool TakesInput(InputFacts facts) => facts.Button || facts.Clickable || facts.Pickable
        || facts.Focusable || facts.ProcessesInput;

    private static bool TakesInput(Node node) => TakesInput(new InputFacts(node is BaseButton, node is NClickableControl,
        node is CollisionObject2D { InputPickable: true }, node is Control { FocusMode: not Control.FocusModeEnum.None },
        node.IsProcessingInput() || node.IsProcessingShortcutInput() || node.IsProcessingUnhandledInput()
        || node.IsProcessingUnhandledKeyInput()));

    internal static void OnAdded(Node node) => OnAdded(node, TakesInput, n => n.GetParent(), ancestor =>
    {
        var group = _rootGroupName ??= new StringName(RootGroup);
        if (ancestor.IsInGroup(group)) ancestor.RemoveFromGroup(group);
    });

    // Each descendant gets its own entry signal, including those added after the root was tagged.
    internal static void OnAdded<T>(T node, Func<T, bool> takesInput, Func<T, T?> parent, Action<T> clear) where T : class
    {
        if (!takesInput(node)) return;
        for (var ancestor = parent(node); ancestor is not null; ancestor = parent(ancestor))
            clear(ancestor);
    }

    // Use the same mounted roots as the mirror. Only a candidate pays for checking the subtree,
    // once on entry, including hidden controls that could become active later.
    internal static bool IsRoot<T>(T node, string name, Func<T, string?> scene, Func<T, string> nameOf,
        Func<T, T?> parent, Func<T, IEnumerable<T>> children, Func<T, bool> takesInput) where T : class
    {
        var path = scene(node);
        if (BackgroundSceneFamilies.TryParseEventBackgroundId(path) is not null)
        {
            // Only the outer event backdrop owns the still.
            for (var p = parent(node); p is not null; p = parent(p))
                if (BackgroundSceneFamilies.TryParseEventBackgroundId(scene(p)) is not null) return false;
        }
        else if (CouchCoopStaticBackgroundProvider.TryParseBackgroundId(path) is not null)
        {
            if (parent(node) is not { } container || nameOf(container) != "BgContainer"
                || parent(container) is not { } combat || nameOf(combat) != "CombatSceneContainer") return false;
        }
        else
        {
            if (name != "BgContainer" || parent(node) is not { } container
                || parent(container) is not { } room || scene(room) is not { } roomPath
                || !BackgroundSceneFamilies.RoomBackgroundSubtrees.TryGetValue(roomPath, out var subtree)
                || subtree != $"{nameOf(container)}/{name}") return false;
        }

        return IsDecorative(node);

        bool IsDecorative(T current)
        {
            if (takesInput(current)) return false;
            foreach (var child in children(current))
                if (!IsDecorative(child)) return false;
            return true;
        }
    }
}
