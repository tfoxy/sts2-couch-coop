using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using Godot;
using System;

namespace CouchCoop.Mod.HostUi;

/// <summary>Manages one QR panel per eligible lobby screen.</summary>
/// <remarks>
/// Mount, visibility, assignment, and screen events mark the typed gate facts for rereading.
/// The timer refreshes the panel while a lobby is visible and current. A visible lobby under a modal keeps its panel.
/// When screen context is unavailable, the timer runs while screens are registered and reads facts for visible lobbies.
/// </remarks>
public static partial class CouchCoopQrHostPanelController
{
    /// <summary>The interval for refreshing a mounted panel.</summary>
    private const double TickSeconds = 0.25;

    /// <summary>Defer the first evaluation to the next processed frame, after screen transitions settle.</summary>
    private const double WakeSeconds = 0.0;

    private static readonly object Gate = new();
    private static bool _initialized;
    private static bool _scanScheduled;

    /// <summary>Tracks whether a chain found work, so a wake that parks immediately stays quiet.</summary>
    private static bool _chainProductive;
    private static bool _refreshRequested;
    // Keep the pending timer wrapper with the controller until its callback has run; the scan chain owns this
    // callback and must not rely on a temporary local surviving until the next tick.
    private static SceneTreeTimer? _scanTimer;

    /// <summary>
    /// The handle on the game's "active screen may have changed" event, or null when that seam is unavailable.
    /// </summary>
    private static IDisposable? _screenContextSubscription;

    /// <summary>Whether the screen event can wake a parked scan and enable current-screen gating.</summary>
    private static volatile bool _screenContextSubscribed;

    /// <summary>Live lobby screens registered by <see cref="Patches.LobbyScreenMountPatch"/> or startup seeding.</summary>
    private static readonly LobbyScreenRegistry Screens = new(IsAliveNode);
    private static readonly LobbyCheckpointState Checkpoints = new(CouchCoopMod.LobbyCheckpoints);

    /// <summary>Cached typed gate facts for the current lobby.</summary>
    private static readonly LobbyGateFactsCache GateFactsCache = new();

    // Main-thread only (the scan timer), like the panels themselves.
    private static HostTransportAlertState _alertState = HostTransportAlertState.Initial;

    /// <summary>
    /// Raised on the main thread when an evaluation finds a multiplayer host lobby.
    /// </summary>
    public static event Action? HostLobbyPresented;
    public static event Action<bool>? SoloEntryPresented;
    private static bool _soloEntryPresented;

    private static void SetSoloEntryPresented(bool presented)
    {
        if (_soloEntryPresented == presented) return;
        _soloEntryPresented = presented;
        SoloEntryPresented?.Invoke(presented);
    }

    public static void Initialize()
    {
        lock (Gate)
        {
            if (_initialized)
            {
                return;
            }

            _initialized = true;
        }

        // Give pending mount hooks one last attempt after runtime setup, before lobby screens can mount.
        try
        {
            Patches.LobbyScreenMountPatch.Apply();
        }
        catch (Exception exception)
        {
            // Keep startup seeding and evaluation available if the retry fails.
            CouchCoopLog.Stderr(
                $"lobby screen mount retry failed: {exception.GetType().Name}: {exception.Message}");
        }

        // Retry pending lobby-assignment hooks at the same startup point.
        try
        {
            Patches.LobbyAssignmentPatch.Apply();
        }
        catch (Exception exception)
        {
            CouchCoopLog.Stderr(
                $"lobby assignment retry failed: {exception.GetType().Name}: {exception.Message}");
        }

        SubscribeScreenContext();

        try
        {
            if (Engine.GetMainLoop() is not SceneTree { Root: { } root })
            {
                CouchCoopLog.Stderr("qr host panel unavailable: scene tree not ready");
                return;
            }

            // This is the first point at which the controller can actually seed or scan. Do not report it
            // armed before a valid tree exists: an early engine failure is not a usable lobby controller.
            Checkpoints.ControllerArmed();

            // Seed once to catch lobby screens that mounted before the hooks were installed.
            var seeded = 0;
            foreach (var screen in FindLobbyScreens(root))
            {
                if (!GodotObject.IsInstanceValid(screen))
                {
                    continue;
                }

                var registration = Screens.Add(screen.GetInstanceId());
                if (registration.Added)
                {
                    seeded++;
                    ConnectVisibility(screen);
                    if (CheckpointKind(screen) is { } kind)
                    {
                        Checkpoints.ScreenMounted(screen.GetInstanceId(), kind);
                    }
                }
            }

            CouchCoopLog.Stderr($"qr host panel armed seeded={seeded}");
            // Wake for any registered screens, including those found by the seed.
            WakeEvaluation();
        }
        catch (Exception exception)
        {
            CouchCoopLog.Stderr($"qr host panel scan failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>Register a newly mounted lobby screen and connect its visibility signal on the game thread.</summary>
    /// <remarks>
    /// Early mounts are registered for initialization. Once initialized, defer evaluation to the next frame
    /// because a mount can occur mid-transition, before the current screen is safe to read.
    /// </remarks>
    public static void NoteLobbyScreenMounted(Node? screen)
    {
        if (screen is null || !GodotObject.IsInstanceValid(screen))
        {
            return;
        }

        var registration = Screens.Add(screen.GetInstanceId());
        if (!registration.Added)
        {
            return; // already known — a re-ready must not connect a second signal or start a second timer chain
        }

        ConnectVisibility(screen);

        if (CheckpointKind(screen) is { } kind)
        {
            Checkpoints.ScreenMounted(screen.GetInstanceId(), kind);
        }

        CouchCoopLog.Stderr($"lobby screen mounted screen={screen.GetType().Name}");

        bool initialized;
        lock (Gate)
        {
            initialized = _initialized;
        }

        if (initialized)
        {
            WakeEvaluation();
        }
    }

    /// <summary>Invalidate the gate facts after a lobby assignment on the game thread.</summary>
    /// <remarks>Defer evaluation so it reads the assigned role after the game callback returns.</remarks>
    public static void NoteLobbyAssigned()
    {
        bool initialized;
        lock (Gate)
        {
            initialized = _initialized;
        }

        // Before Initialize there is nothing to evaluate; its own seed pass wakes the first evaluation. Still mark
        // the facts, so that evaluation reads.
        GateFactsCache.MarkDirty();
        if (initialized)
        {
            WakeEvaluation();
        }
    }

    /// <summary>Request a layout refresh on the next evaluation.</summary>
    /// <remarks>May be called off the game thread, so the timer performs the layout work.</remarks>
    public static void RefreshAll()
    {
        lock (Gate)
        {
            _refreshRequested = true;
        }
    }

    public static void Shutdown()
    {
        IDisposable? subscription;
        lock (Gate)
        {
            _initialized = false;
            _scanScheduled = false;
            _chainProductive = false;
            _refreshRequested = false;
            _scanTimer = null;
            _alertState = HostTransportAlertState.Initial;
            // Whatever was remembered belongs to the generation being torn down; the next one reads afresh.
            GateFactsCache.Invalidate();
            GateFactsCache.MarkDirty();
            subscription = _screenContextSubscription;
            _screenContextSubscription = null;
        }

        _screenContextSubscribed = false;
        try
        {
            subscription?.Dispose();
        }
        catch (Exception exception)
        {
            CouchCoopLog.Stderr(
                $"qr host panel screen context unsubscribe failed: {exception.GetType().Name}: {exception.Message}");
        }

        if (Engine.GetMainLoop() is not SceneTree { Root: { } root } || !GodotObject.IsInstanceValid(root))
        {
            Screens.Clear();
            SetSoloEntryPresented(false);
            return;
        }

        // Disconnect before clearing the registry to avoid duplicate handlers on surviving screens after reload.
        DisconnectVisibility();
        Screens.Clear();
        SetSoloEntryPresented(false);

        foreach (var screen in FindLobbyScreens(root))
        {
            RemoveFrom(screen);
        }
    }

    public static void RemoveFrom(Node? node)
    {
        if (node is null || !GodotObject.IsInstanceValid(node))
        {
            return;
        }

        node.GetNodeOrNull<CouchCoopQrHostPanel>(CouchCoopQrHostPanel.NodeName)?.QueueFree();
    }
}
