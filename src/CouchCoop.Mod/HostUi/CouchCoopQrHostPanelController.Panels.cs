using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using Godot;
using System;

namespace CouchCoop.Mod.HostUi;

public static partial class CouchCoopQrHostPanelController
{
    /// <summary>
    /// Whether a panel already found on a screen can be driven this tick.
    /// </summary>
    /// <remarks>
    /// <c>GetNodeOrNull</c> will happily hand back a node that has already been <c>QueueFree</c>d (the free
    /// lands at the end of the frame) or whose native half has gone, and touching one throws
    /// <see cref="ObjectDisposedException"/> out of the tick. Answering NO drops the stale reference and
    /// installs NOTHING this tick — adding a replacement while the dying node still holds the contracted
    /// node name would get the newcomer renamed by Godot, breaking the name contract that both the live
    /// probe and the mirror stream-skip stamp depend on. The next tick, 0.25s later, installs it cleanly.
    /// </remarks>
    private static bool IsUsablePanel(Node? panel)
        => panel is not null && GodotObject.IsInstanceValid(panel) && !panel.IsQueuedForDeletion();

    private static CouchCoopQrHostPanel? EnsurePanel(Node screen, CouchCoopHostUiSnapshot snapshot, bool refreshLayout, bool solo)
    {
        var kind = CheckpointKind(screen);
        var instanceId = screen.GetInstanceId();
        CouchCoopQrHostPanel? panel;
        try
        {
            panel = screen.GetNodeOrNull<CouchCoopQrHostPanel>(CouchCoopQrHostPanel.NodeName);
        }
        catch
        {
            if (kind is { } lookupKind && Checkpoints.BeginPanelInstall(instanceId, lookupKind))
            {
                Checkpoints.PanelInstallFailed(instanceId, lookupKind, QrPanelInstallFailureCategory.Lookup);
            }
            return null;
        }

        if (panel is not null && !IsUsablePanel(panel))
        {
            return null;
        }

        if (panel is null)
        {
            if (kind is { } installKind)
            {
                _ = Checkpoints.BeginPanelInstall(instanceId, installKind);
            }

            try
            {
                panel = new CouchCoopQrHostPanel(CheckpointKind(screen));
            }
            catch
            {
                PanelInstallFailed(instanceId, kind, QrPanelInstallFailureCategory.Create, null);
                return null;
            }

            // Stamp BEFORE AddChild: spirectl's scene watcher can observe the node the moment it enters
            // the tree, so a stamp applied afterwards races a keyframe and the button could reach a
            // phone — where tapping it would open this dialog on the host's TV.
            try
            {
                CouchCoopStreamSkip.Stamp(panel);
            }
            catch
            {
                PanelInstallFailed(instanceId, kind, QrPanelInstallFailureCategory.StreamSkip, panel);
                return null;
            }

            try
            {
                screen.AddChild(panel);
            }
            catch
            {
                PanelInstallFailed(instanceId, kind, QrPanelInstallFailureCategory.Attach, panel);
                return null;
            }

            try
            {
                panel.Install();
            }
            catch
            {
                PanelInstallFailed(instanceId, kind, QrPanelInstallFailureCategory.Initialize, panel);
                return null;
            }

            CouchCoopLog.Stderr($"qr host panel installed screen={screen.GetType().Name}");
        }
        else if (refreshLayout)
        {
            panel.ApplyLayout();
        }

        try
        {
            panel.Solo = solo;
            panel.Visible = true;
            panel.Apply(snapshot);
        }
        catch
        {
            PanelInstallFailed(instanceId, kind, QrPanelInstallFailureCategory.Activate, panel);
            return null;
        }

        if (kind is { } completeKind)
        {
            Checkpoints.PanelInstallComplete(instanceId, completeKind);
        }
        return panel;
    }

    private static void PanelInstallFailed(
        ulong instanceId,
        LobbyCheckpointScreenKind? kind,
        QrPanelInstallFailureCategory category,
        CouchCoopQrHostPanel? panel)
    {
        if (kind is { } checkpointKind)
        {
            Checkpoints.PanelInstallFailed(instanceId, checkpointKind, category);
        }

        if (panel is null)
        {
            return;
        }

        try
        {
            if (GodotObject.IsInstanceValid(panel))
            {
                panel.QueueFree();
            }
        }
        catch
        {
            // The panel is auxiliary. The bounded checkpoint above is the support record.
        }
    }

    private static LobbyCheckpointScreenKind? CheckpointKind(Node node)
        => node.GetType().Name switch
        {
            "NCharacterSelectScreen" => LobbyCheckpointScreenKind.CharacterSelect,
            "NMultiplayerLoadGameScreen" => LobbyCheckpointScreenKind.LoadGame,
            "NDailyRunScreen" => LobbyCheckpointScreenKind.DailyRun,
            "NCustomRunScreen" => LobbyCheckpointScreenKind.CustomRun,
#if STS2_API_V113
            "NBlitzScreen" => LobbyCheckpointScreenKind.Blitz,
            "NDreadScreen" => LobbyCheckpointScreenKind.Dread,
#endif
            _ => null,
        };

    /// <summary>
    /// Every lobby screen under <paramref name="root"/>, skipping nodes that have gone stale.
    /// </summary>
    /// <remarks>
    /// <para>
    /// TWO CALLERS, BOTH ONE-SHOT: the startup seed in <see cref="Initialize"/> and the shutdown sweep. This
    /// used to run on every 0.25s tick, which is the idle cost the mount patch removed — do not put it back
    /// on the timer. It is kept for the seed because a screen readied before the patch landed has no other
    /// way to be found, and that case is worth one walk per process.
    /// </para>
    /// An explicit stack rather than the recursive iterator this replaces, for one reason: a single freed
    /// node anywhere in the tree threw <see cref="ObjectDisposedException"/> out of the walk, which aborted
    /// the tick before any panel could be installed — and because every tick re-walks from the same root, it
    /// aborted every LATER tick too, so both panels stayed gone for the rest of the process. C# forbids
    /// <c>yield return</c> inside a <c>try</c>/<c>catch</c>, so the walk cannot be both lazy and defensive;
    /// it is now eager and swallows a bad node in favour of its siblings. Children are pushed in reverse so
    /// the pop order stays the original pre-order DFS (the FIRST screen found hosts the transport alert).
    /// </remarks>
    private static List<Node> FindLobbyScreens(Node root)
    {
        var found = new List<Node>();
        if (!GodotObject.IsInstanceValid(root))
        {
            return found;
        }

        var pending = new Stack<Node>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (!GodotObject.IsInstanceValid(node))
            {
                continue;
            }

            try
            {
                if (IsLobbyScreen(node))
                {
                    found.Add(node);
                }

                var children = node.GetChildren();
                for (var i = children.Count - 1; i >= 0; i--)
                {
                    pending.Push(children[i]);
                }
            }
            catch (Exception exception)
            {
                CouchCoopLog.Stderr(
                    $"qr host panel walk skipped a stale node: {exception.GetType().Name}: {exception.Message}");
            }
        }

        return found;
    }

    // Matched by name as well as full name because the mod must not hard-bind to a game type it only
    // reaches reflectively at runtime. Supported new-run and saved-run lobbies can host browser seats.
    private static bool IsLobbyScreen(Node node)
    {
        var type = node.GetType();
        return type.Name is "NCharacterSelectScreen" or "NMultiplayerLoadGameScreen" or "NDailyRunScreen" or "NCustomRunScreen"
#if STS2_API_V113
            || type.Name is "NBlitzScreen" or "NDreadScreen"
#endif
            || type.FullName is "MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect.NCharacterSelectScreen"
                or "MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect.NMultiplayerLoadGameScreen";
    }

    /// <summary>
    /// Whether the screen the player is on right now is one of the registered lobby screens. Every id in
    /// <see cref="Screens"/> already passed <see cref="IsLobbyScreen"/> at mount time, so this adds no new
    /// screen-type knowledge — it only asks which of the already-known screens is current.
    /// </summary>
    /// <remarks>
    /// CALLERS MUST BE AT A FRAME BOUNDARY, same rule as <see cref="Survey"/> and for the same reason — see
    /// <see cref="WakeEvaluation"/>'s remarks (lines 368-378). Do not call this synchronously from inside a game
    /// screen-transition callback.
    /// </remarks>
    internal static bool IsAnyLobbyScreenCurrent()
    {
        foreach (var id in Screens.Live())
        {
            if (GodotObject.InstanceFromId(id) is Node node
                && GodotObject.IsInstanceValid(node)
                && GameScreenContext.IsCurrent(node))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsVisibleInTree(Node node)
        => node is not CanvasItem canvasItem || canvasItem.IsVisibleInTree();
}
