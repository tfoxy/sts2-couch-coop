using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using Godot;
using System;

namespace CouchCoop.Mod.HostUi;

public static partial class CouchCoopQrHostPanelController
{
    /// <summary>
    /// Take the game's "the active screen may have changed" event, if it is there.
    /// </summary>
    /// <remarks>
    /// Runs once, from <see cref="Initialize"/>, which is latched — so the fallback line below is logged at most
    /// once per process. <c>SubscribeUpdated</c> is documented to return null rather than throw when the seam is
    /// unavailable; the catch is belt-and-braces, because a throw escaping here would cost the seed walk and
    /// every later arm.
    /// </remarks>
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
            // THE SAFETY VALVE, and the one line that tells you it opened. Without the event nothing would wake
            // an evaluation, so the current-screen gate is abandoned wholesale and the 0.25s chain reverts to
            // running unconditionally while a screen is registered — the pre-change behaviour, cost and all.
            CouchCoopLog.Stderr(
                "qr host panel screen context unavailable: falling back to the unconditional 0.25s scan");
        }
    }

    /// <summary>The game says the screen on top may have changed.</summary>
    /// <remarks>
    /// Raised from inside the game's own screen transition, so this must not ask the game anything — see
    /// <see cref="WakeEvaluation"/>. It schedules; the frame boundary is what makes the answer safe to read.
    /// </remarks>
    private static void OnScreenContextUpdated() => WakeEvaluation();

    /// <summary>A registered lobby screen was shown or hidden (Godot's <c>visibility_changed</c>).</summary>
    /// <remarks>
    /// Only the SHOWN direction needs this: while a lobby screen is current the tick chain is running, so every
    /// transition away from that state — hidden, freed, or no longer current — is already seen by its next tick.
    /// Handling both directions keeps the handler free of that reasoning and costs nothing, because a wake with
    /// a chain already running returns immediately.
    /// </remarks>
    private static void OnLobbyScreenVisibilityChanged() => WakeEvaluation();

    /// <summary>
    /// Connect a newly registered screen's visibility signal.
    /// </summary>
    /// <remarks>
    /// Connected exactly once per registration (<see cref="LobbyScreenRegistry.Add"/> reports whether the id was
    /// new), and never disconnected on the live path: freeing the node drops the connection with it, which is
    /// also why the registry's liveness probe is "not freed" rather than "in the tree". The handler is static, so
    /// the connection holds no reference back to anything that could keep a screen alive.
    /// </remarks>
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

    /// <summary>
    /// Forget every visibility connection this controller made, for the screens that still exist.
    /// </summary>
    /// <remarks>
    /// Paired exactly with <see cref="ConnectVisibility"/>: the registry is connected on <c>Add</c> and cleared
    /// only by <see cref="Shutdown"/>, so the ids surviving <see cref="LobbyScreenRegistry.Live"/> here are
    /// precisely the live screens that were connected.
    /// </remarks>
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

    /// <summary>
    /// A wake: schedule ONE evaluation on the next processed frame, unless a chain is already running.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A WAKE ASKS THE ENGINE NOTHING. It takes the two answers it already owns — is a chain running, is the
    /// registry occupied — and schedules the deferred evaluation. Whether a lobby is actually current is
    /// <see cref="Evaluate"/>'s question, answered one frame later, and a wake that turns out to have found
    /// nothing costs exactly one evaluation that parks itself.
    /// </para>
    /// <para>
    /// WHY THE CURRENT-SCREEN PRE-CHECK IS GONE, and it must not come back. Every wake source fires from
    /// inside the game: the mount postfix runs within the screen's own <c>_Ready</c>, and the game raises its
    /// active-screen event mid-transition. Resolving <c>Sts2ScreenContext.Current</c> there reaches into
    /// <c>ActiveScreenContext</c> while the game is still assigning the current screen — during main-menu load
    /// the character-select <c>_Ready</c> runs underneath <c>NSceneContainer.SetCurrentScene</c>, so the
    /// answer does not exist yet and the read is a null dereference. In this runtime that is NOT a catchable
    /// <see cref="NullReferenceException"/>: the signal-handler chain is broken, so it takes the process down
    /// with a bare kernel <c>segfault … in memfd:doublemapper</c> and no managed stack. The <c>try</c> below
    /// cannot save it and neither can the one in <see cref="Survey"/>. Deferring by a frame is the fix —
    /// <see cref="WakeSeconds"/> already existed for exactly this reason, and the pre-check defeated it.
    /// </para>
    /// <para>
    /// Nothing is skipped by scheduling unconditionally. The chain is running whenever a lobby screen is
    /// visible and current, so every transition OUT of that state is observed by its next tick; a wake only
    /// ever has to catch a transition INTO it, and <see cref="_scanScheduled"/> coalesces a burst of events
    /// into one evaluation.
    /// </para>
    /// </remarks>
    private static void WakeEvaluation()
    {
        // FIRST, and before the coalescing latch below can return: every wake is a push saying the gate facts may
        // have changed, and a wake dropped because a chain is already running must still make that chain's next
        // evaluation read them. Marking asks the engine nothing.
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

    /// <summary>Liveness probe for <see cref="Screens"/>: has this node been freed?</summary>
    /// <remarks>
    /// NOT "is it in the tree" — see <see cref="LobbyScreenRegistry"/> for why a hidden or detached screen
    /// must keep its entry.
    /// </remarks>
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

    /// <summary>
    /// Mark the chain stopped so the next mount can start a fresh one. Returns whether the chain had reached a
    /// current lobby, which is what makes this park worth a log line.
    /// </summary>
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

            // Default TRUE on a throw: a transient fault must not park the chain permanently, which would
            // cost the lobby its panels for the rest of the process. The occupancy answer that CAN park it
            // is taken inside Evaluate, before anything fallible runs.
            var keepTicking = true;
            try
            {
                keepTicking = Evaluate();
            }
            catch (Exception exception)
            {
                // A throw here would kill the timer chain and with it every future evaluation, so the panel
                // would never appear again this session. Log and keep the loop alive instead.
                CouchCoopLog.Stderr($"qr host panel scan tick failed: {exception.GetType().Name}: {exception.Message}");
            }

            // The first evaluation to find a current lobby announces the chain; the rest say nothing. A wake
            // arms unconditionally (see WakeEvaluation), so most chains are one evaluation that parks again
            // immediately — logging those would put a line pair on stderr for every map open, submenu push and
            // screen change in the game.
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
                // No lobby screen is current any more: stop ticking entirely. This is the idle state an
                // unmodded game is being compared against — a wake restarts the chain. Both reasons are
                // logged because they are different bugs when one of them is wrong: an empty registry means
                // the screens were freed, a non-current one means the player navigated away.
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
