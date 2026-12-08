using System.Text.RegularExpressions;

namespace CouchCoop.MirrorProtocol.SceneModel;

/// <summary>Node facts the input scans and layer planners share. Per-frame paths: keep these static.</summary>
internal static class MirrorNodeFacts
{
    private static readonly Regex EchoContainer = new("Preview|HoverTip|Inspect", RegexOptions.CultureInvariant);

    /// <summary>The leaf (final dotted segment) of a Godot type name: "Godot.NCard" becomes "NCard".</summary>
    internal static string NodeTypeLeaf(string nodeType)
    {
        var dot = nodeType.LastIndexOf('.');
        return dot >= 0 ? nodeType[(dot + 1)..] : nodeType;
    }

    /// <summary>False when the node or any ancestor present in the state is hidden.</summary>
    internal static bool EffectivelyVisible(MirrorState state, MirrorNode node)
    {
        var cur = node;
        while (cur is not null)
        {
            if (!cur.Visible)
            {
                return false;
            }

            cur = cur.ParentId is { } pid && state.Nodes.TryGetValue(pid, out var parent) ? parent : null;
        }

        return true;
    }

    /// <summary>A preview, hover tip or inspect container: it echoes a real control rather than being one.</summary>
    internal static bool IsEchoContainer(MirrorNode node) => EchoContainer.IsMatch(NodeTypeLeaf(node.NodeType));
}
