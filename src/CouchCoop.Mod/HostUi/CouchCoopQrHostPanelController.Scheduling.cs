using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using Godot;
using System;

namespace CouchCoop.Mod.HostUi;

public static partial class CouchCoopQrHostPanelController
{
    /// <summary>Subscribe once at initialization, preserving the fallback if the event is unavailable.</summary>
    private static void SubscribeScreenContext()
    {
        IDisposable? subscription = null;
        try
        {
            // The panel is the join affordance, so its subscription is excused at zero demand (named allowance).
            using var permit = ZeroClientGuard.Permit(ZeroClientAllowances.QrHostPanel);
            subscription = GameScreenContext.SubscribeUpdated(OnScreenContextUpdated);
        }
        catch (Exception exception)
        {
            CouchCoopLog.Stderr(
                $"qr host panel screen context subscribe failed: {exception.GetType().Name}: {exception.Message}");
        }

        lock (Gate)
        {
            _screenContextSubscription = subscription;
        }

        _screenContextSubscribed = subscription is not null;
        if (subscription is null)
        {
            // Keep evaluating registered screens when the event needed to wake a parked scan is unavailable.
            CouchCoopLog.Stderr(
                "qr host panel screen context unavailable: falling back to the unconditional 0.25s scan");
        }
    }

    /// <summary>Defer evaluation until the screen transition completes.</summary>
    private static void OnScreenContextUpdated() => WakeEvaluation();

    /// <summary>Wake on visibility changes so a lobby becoming visible can restart a parked scan.</summary>
    private static void OnLobbyScreenVisibilityChanged() => WakeEvaluation();

    /// <summary>Connect visibility once per registration. Freeing the screen drops the connection.</summary>
    private static void ConnectVisibility(Node screen)
    {
        if (screen is not CanvasItem canvasItem)
        {
            return;
        }

        try
        {
            canvasItem.VisibilityChanged += OnLobbyScreenVisibilityChanged;
        }
        catch (Exception exception)
        {
            // Not fatal: the game's own screen event covers the same transitions, and the fallback covers the
            // case where neither is there.
            CouchCoopLog.Stderr(
                $"qr host panel visibility connect failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>Disconnect live registered screens before shutdown clears the registry.</summary>
    private static void DisconnectVisibility()
    {
        foreach (var id in Screens.Live())
        {
            try
            {
                if (GodotObject.InstanceFromId(id) is CanvasItem canvasItem
                    && GodotObject.IsInstanceValid(canvasItem))
                {
                    canvasItem.VisibilityChanged -= OnLobbyScreenVisibilityChanged;
                }
            }
            catch (Exception exception)
            {
                CouchCoopLog.Stderr(
                    $"qr host panel visibility disconnect failed: {exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    /// <summary>Schedule one evaluation on the next processed frame if no scan is running.</summary>
    /// <remarks>
    /// Leave screen and gate reads to the evaluation. Reading screen context mid-transition can crash the game.
    /// </remarks>
    private static void WakeEvaluation()
    {
        // Mark facts dirty even if a scheduled scan will handle this wake.
        GateFactsCache.MarkDirty();

        try
        {
            lock (Gate)
            {
                if (_scanScheduled)
                {
                    return; // a chain is already running; its next evaluation sees the mark and re-reads
                }
            }

            if (!Screens.IsOccupied)
            {
                return;
            }

            if (Engine.GetMainLoop() is not SceneTree { Root: { } root } || !GodotObject.IsInstanceValid(root))
            {
                return;
            }

            EnsureScanScheduled(root);
        }
        catch (Exception exception)
        {
            CouchCoopLog.Stderr(
                $"qr host panel wake failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>Keep valid registered screens even while they are hidden or detached.</summary>
    private static bool IsAliveNode(ulong id)
    {
        try
        {
            return GodotObject.InstanceFromId(id) is Node node && GodotObject.IsInstanceValid(node);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Start the tick chain unless one is already running. First evaluation lands next frame.</summary>
    private static void EnsureScanScheduled(Node root)
    {
        lock (Gate)
        {
            if (_scanScheduled)
            {
                return;
            }

            _scanScheduled = true;
        }

        ScheduleScan(root, WakeSeconds);
    }

    /// <summary>Stop the chain so a later wake can restart it. Return whether to log the stop.</summary>
    private static bool ParkScan()
    {
        lock (Gate)
        {
            var wasProductive = _chainProductive;
            _scanScheduled = false;
            _scanTimer = null;
            _chainProductive = false;
            return wasProductive;
        }
    }

    private static void ScheduleScan(Node root, double delaySeconds)
    {
        if (!GodotObject.IsInstanceValid(root))
        {
            ParkScan();
            return;
        }

        GameDeferred.Register(() => ScheduleScanOnMainThread(root, delaySeconds));
    }

    private static void ScheduleScanOnMainThread(Node root, double delaySeconds)
    {
        var timer = root.GetTree().CreateTimer(delaySeconds,
            processAlways: true,
            ignoreTimeScale: true);
        lock (Gate)
        {
            _scanTimer = timer;
        }
        timer.Timeout += () =>
        {
            lock (Gate)
            {
                if (!ReferenceEquals(_scanTimer, timer))
                {
                    return;
                }
                _scanTimer = null;
            }
            if (CouchCoopMod.HostExiting) return;
            if (!GodotObject.IsInstanceValid(root))
            {
                ParkScan();
                return;
            }

            // Keep the chain alive by default so a transient fault cannot strand the panel.
            var keepTicking = true;
            try
            {
                keepTicking = Evaluate();
            }
            catch (Exception exception)
            {
                CouchCoopLog.Stderr($"qr host panel scan tick failed: {exception.GetType().Name}: {exception.Message}");
            }

            // Log the first continuing tick so one-off wakes stay quiet.
            if (keepTicking)
            {
                bool announce;
                lock (Gate)
                {
                    announce = !_chainProductive;
                    _chainProductive = true;
                }

                if (announce)
                {
                    CouchCoopLog.Stderr("qr host panel scan running (lobby screen current)");
                }
            }
            else
            {
                // A wake restarts the scan. Log whether the registry emptied or the lobby stopped being current.
                if (ParkScan())
                {
                    CouchCoopLog.Stderr(Screens.IsOccupied
                        ? "qr host panel scan parked (lobby screen not current)"
                        : "qr host panel scan parked (no lobby screen)");
                }

                return;
            }

            ScheduleScan(root, TickSeconds);
        };
    }
}
