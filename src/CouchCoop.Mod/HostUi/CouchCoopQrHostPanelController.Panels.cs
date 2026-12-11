using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using Godot;
using System;

namespace CouchCoop.Mod.HostUi;

public static partial class CouchCoopQrHostPanelController
{
    /// <summary>Whether the existing panel can be used on this tick.</summary>
    /// <remarks>Wait for a queued panel to be freed before reusing its contracted node name.</remarks>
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

            // Stamp before attachment so the scene watcher always excludes the host-only panel.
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

    /// <summary>Find lobby screens in pre-order for startup seeding or shutdown cleanup.</summary>
    /// <remarks>
    /// Skip stale nodes so they cannot block discovery. Preserve traversal order because the first panel hosts the alert.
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

    /// <summary>Whether a registered lobby screen is current.</summary>
    /// <remarks>Call at a frame boundary because reading screen context mid-transition can crash the game.</remarks>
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
