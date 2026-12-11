using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using Godot;
using System;

namespace CouchCoop.Mod.HostUi;

/// <summary>
/// Finds the lobby screens and keeps exactly one <see cref="CouchCoopQrHostPanel"/> installed on each
/// for as long as this instance is hosting a lobby.
/// </summary>
/// <remarks>
/// <para>
/// This controller owns the sole native host surface: it decides from a few typed facts read through
/// <see cref="CouchCoopGameFacts"/>, never from a full state snapshot.
/// </para>
/// <para>
/// An evaluation GATES as well as installs: <see cref="CouchCoopLobbyHostGate"/> is evaluated every time and the
/// panel is installed or removed from the answer, so there is no separate teardown path that could miss a
/// transition. The bounded 0.25s tick is the mounted panel's HEARTBEAT (see <see cref="LobbyEvaluationPlan"/>), and it
/// runs ONLY while a lobby screen is the current screen, parking the moment it is not.
/// </para>
/// <para>
/// THE GATE FACTS ARE PUSHED, NOT POLLED. What the gate decides on (is a run in progress, and is the lobby on
/// screen a host lobby) is read through <see cref="CouchCoopGameFacts"/> only when something pushed that it may
/// have changed: the game's screen event, a screen mount, a screen's visibility change, or the hook on a lobby
/// assignment (<see cref="Patches.LobbyAssignmentPatch"/>). Each of those marks the facts dirty; the next evaluation
/// reads once and remembers the answer (<see cref="LobbyGateFactsCache"/>), and a heartbeat tick with nothing
/// pushed reuses it. There is no full state snapshot on this path at all.
/// </para>
/// <para>
/// WHAT THE EVALUATION NO LONGER DOES — and this is the point of the whole file, in two rounds.
/// </para>
/// <para>
/// ROUND ONE removed the SEARCH. It used to FIND its screens by recursively walking the entire scene tree from
/// <c>SceneTree.Root</c>, every 0.25s, forever, on the game main thread: in combat, on the map, on the main menu,
/// with a browser client connected or with none ever connected. Per node that was a native
/// <c>IsInstanceValid</c>, a <c>GetType()</c> and a <c>GetChildren()</c> that allocates a Godot array and
/// marshals a managed wrapper per child, so on a multi-thousand-node combat tree it was a periodic main-thread
/// hitch that an unmodded game does not pay. Screens now arrive by
/// <see cref="Patches.LobbyScreenMountPatch"/> and live in <see cref="LobbyScreenRegistry"/>. The recursive walk
/// survives as a ONE-SHOT startup seed (and the shutdown sweep) — see <see cref="Initialize"/>.
/// </para>
/// <para>
/// ROUND TWO removed the TIMER. The registry-gated chain was documented as existing "only while the registry is
/// occupied", and that turned out to be the whole session: the game readies its character-select screen during
/// main-menu LOAD and never frees that node, so <see cref="LobbyScreenRegistry.Live"/> never emptied and the
/// chain never parked. The early-out made each tick cheap — a prune plus one <c>IsVisibleInTree</c> per screen —
/// but 4 Hz of cheap, forever, is still a timer an unmodded game does not run. Presence is PUSHED now:
/// <c>Sts2ScreenContext.SubscribeUpdated</c> (the game's own "the active screen may have changed" event) plus
/// Godot's <c>visibility_changed</c> on each registered screen wake <see cref="Evaluate"/>, and the tick exists
/// only between them, while a lobby screen is actually current.
/// </para>
/// <para>
/// CURRENT, NOT MERELY VISIBLE. The gate on the facts read is
/// <c>visible AND Sts2ScreenContext.IsCurrent(screen)</c>. A screen parked visible underneath the one the player
/// is on is not the current screen, so the pull stops there — but such a screen KEEPS ITS PANEL. Removal is
/// driven by visibility and nothing else, because the game's current-screen answer is whatever is on top,
/// including a modal opened over the lobby, and CouchCoop's own dialog is a child of the panel that would be
/// torn down with it. See <see cref="LobbyEvaluationPlanner"/>, where that rule lives and is tested.
/// </para>
/// <para>
/// THE SAFETY VALVE. Everything above is optional by construction. If the active-screen event cannot be
/// subscribed (an older or newer game build), or the current screen cannot be resolved at that moment, the
/// evaluation falls back to EXACTLY the pre-existing behaviour — pull on visible, tick unconditionally — and
/// says so once on stderr. A screen-detection change must not be able to cost the lobby its QR button.
/// </para>
/// <para>
/// That same evaluation is the mod's only mount/unmount signal, so it also drives
/// <see cref="HostTransportAlert"/>'s once-per-mount latch. The latch is this in-memory field and
/// nothing else — see that type's remarks for why there is deliberately no persistence.
/// </para>
/// </remarks>
public static partial class CouchCoopQrHostPanelController
{
    /// <summary>The bounded re-read that covers a live <c>netGameType</c> flip, while a lobby is current.</summary>
    private const double TickSeconds = 0.25;

    /// <summary>
    /// First delay after a WAKE. Zero, so the evaluation lands on the next processed frame: a Godot signal or the
    /// game's screen event can be raised mid-transition, and the timer callback is the same safe point the tick
    /// has always installed from. It also coalesces a burst of events into one evaluation, because the
    /// <see cref="_scanScheduled"/> latch holds until the timer fires.
    /// </summary>
    /// <remarks>
    /// This frame boundary is not a nicety, it is the crash guard: it is the whole of what separates a game
    /// callback from reading engine state the game has not finished writing. Keep every wake path on the near
    /// side of it — see <see cref="WakeEvaluation"/>.
    /// </remarks>
    private const double WakeSeconds = 0.0;

    private static readonly object Gate = new();
    private static bool _initialized;
    private static bool _scanScheduled;

    /// <summary>
    /// Whether the running chain has actually found a current lobby. Purely a log gate: a wake arms without
    /// asking the engine anything, so "a chain started" is no longer news — "a chain reached a lobby" is.
    /// </summary>
    private static bool _chainProductive;
    private static bool _refreshRequested;
    // Keep the pending timer wrapper with the controller until its callback has run; the scan chain owns this
    // callback and must not rely on a temporary local surviving until the next tick.
    private static SceneTreeTimer? _scanTimer;

    /// <summary>
    /// The handle on the game's "active screen may have changed" event, or null when that seam is unavailable.
    /// </summary>
    private static IDisposable? _screenContextSubscription;

    /// <summary>
    /// Whether presence is actually being PUSHED to us. Read on the evaluation path; written once by
    /// <see cref="Initialize"/> and cleared by <see cref="Shutdown"/>, hence volatile.
    /// </summary>
    /// <remarks>
    /// The whole current-screen gate hangs off this. Without a subscription nothing would ever wake the
    /// evaluation, so gating on "is this the current screen?" would strand the panel — the fallback is not an
    /// optimisation to skip, it is the correctness condition for the gate.
    /// </remarks>
    private static volatile bool _screenContextSubscribed;

    /// <summary>
    /// The lobby screens currently alive, fed by <see cref="Patches.LobbyScreenMountPatch"/>. The tick runs
    /// only while this is occupied; that is the whole idle-cost fix.
    /// </summary>
    private static readonly LobbyScreenRegistry Screens = new(IsAliveNode);
    private static readonly LobbyCheckpointState Checkpoints = new(CouchCoopMod.LobbyCheckpoints);

    /// <summary>The last gate facts read for the current lobby screen; see the class remarks.</summary>
    private static readonly LobbyGateFactsCache GateFactsCache = new();

    // Main-thread only (the scan timer), like the panels themselves.
    private static HostTransportAlertState _alertState = HostTransportAlertState.Initial;

    /// <summary>
    /// Raised (main thread) on the first evaluation that finds a HOST lobby on screen — the moment co-op is
    /// plausibly about to be used.
    /// </summary>
    /// <remarks>
    /// This is the arming signal for the LAN/WAN services that used to start unconditionally at mod init:
    /// see <see cref="CouchCoopHostUiServices.StartDiscoveryServices"/>. It fires on a HOST lobby only — a
    /// singleplayer character-select is not a co-op session and must arm nothing — which is why it is raised
    /// from the evaluation, where the state gate has already been answered, rather than from the mount patch.
    /// </remarks>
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

        // SECOND CHANCE at the mount patch, and the last one. Init applies it with the other patches, at the
        // very top of the mod's startup; this runs at the bottom, after the spirectl runtime has been composed.
        // A native precondition that was not satisfied up there may well be by now — the failure that motivated
        // this cost every patch in the mod, and a dlopen 18 ms later succeeded — and a target already installed
        // is not touched again. Still long before any lobby screen runs its _Ready, which is the ordering that
        // matters. Nothing retries after this: the miss is reported, loudly, by the patch itself.
        try
        {
            Patches.LobbyScreenMountPatch.Apply();
        }
        catch (Exception exception)
        {
            // _initialized is latched above, so a throw escaping here would cost the seed walk and every later
            // arm — the panel would be gone for the process over a retry that was only ever a second chance.
            CouchCoopLog.Stderr(
                $"lobby screen mount retry failed: {exception.GetType().Name}: {exception.Message}");
        }

        // The same second chance for the lobby-assignment hooks (see Patches.LobbyAssignmentPatch).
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

            // ONE-SHOT seed, not a tick. The mount patch only hears about screens readied AFTER it was
            // installed, so a lobby already on screen (a hot-reload generation, or a patch that landed late)
            // would otherwise never be found. This is the only full-tree walk left on the live path and it
            // runs exactly once per process.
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
            // Only does anything if the seed found a screen at all (a hot-reload generation, a patch that
            // landed late); the evaluation it schedules then parks itself unless that screen is current.
            // Otherwise nothing runs until a wake says otherwise.
            WakeEvaluation();
        }
        catch (Exception exception)
        {
            CouchCoopLog.Stderr($"qr host panel scan failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>
    /// A lobby screen has just been readied. Called from <see cref="Patches.LobbyScreenMountPatch"/> on the
    /// game main thread; connects the screen's visibility signal and wakes an evaluation for the next frame.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Registers even before <see cref="Initialize"/> has run (a screen readied that early is vanishingly
    /// unlikely, but dropping it would cost the lobby its panels for the rest of the process): the evaluation is
    /// then armed by <see cref="Initialize"/>'s own pass over the registry.
    /// </para>
    /// <para>
    /// A MOUNT IS NOT A LOBBY. The game readies its character-select screen during main-menu load and reuses
    /// that same node when the player later opens the lobby — no second <c>_Ready</c>, so no second call here.
    /// This is therefore only ever the moment a screen becomes KNOWN; whether it is on screen is
    /// <see cref="Evaluate"/>'s question, asked again on every wake.
    /// </para>
    /// <para>
    /// That main-menu load is also why nothing here may ask the game about its screens: this body runs inside
    /// the character-select <c>_Ready</c>, which the game invokes from underneath
    /// <c>NSceneContainer.SetCurrentScene</c> — the current screen is mid-assignment and reading it faults
    /// hard. Register, connect, wake; see <see cref="WakeEvaluation"/>.
    /// </para>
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

    /// <summary>
    /// The game has just assigned a lobby to a lobby screen (<see cref="Patches.LobbyAssignmentPatch"/>). Called on
    /// the game main thread from inside the game's own initializer; wakes an evaluation for the next frame.
    /// </summary>
    /// <remarks>
    /// This asks the game nothing, for the reason <see cref="NoteLobbyScreenMounted"/> spells out: the initializer is
    /// a game callback, and reading engine state from inside one faults the process. The role of a saved-run lobby
    /// is recorded by the patch before this is called; the evaluation one frame later is what reads it.
    /// </remarks>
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

    /// <summary>
    /// Ask every installed QR panel to re-apply its layout on the next evaluation.
    /// </summary>
    /// <remarks>
    /// A FLAG, AND DELIBERATELY NOTHING ELSE — this is the one entry point here that is NOT main-thread. The
    /// hot-reload shell calls it by reflection (<c>CouchCoopHotReloadProtocol.RefreshOverlayLayout</c>) from
    /// whichever thread served the reload request, and the locale hook calls it under its own lock, so touching
    /// a Godot object from here would be a cross-thread call into the engine. It does not need to wake an
    /// evaluation either: a re-layout only has an effect while a panel is on screen, and while a lobby is
    /// current the 0.25s chain is running and picks the flag up within a tick.
    /// </remarks>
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

        // A live tick chain checks _scanScheduled only when it re-arms, so an in-flight timer may still fire
        // once after this. Emptying the registry is what makes that last tick a no-op: it parks itself — so it
        // happens on BOTH arms below, tree or no tree.
        if (Engine.GetMainLoop() is not SceneTree { Root: { } root } || !GodotObject.IsInstanceValid(root))
        {
            Screens.Clear();
            SetSoloEntryPresented(false);
            return;
        }

        // Drop the visibility connections BEFORE the registry forgets which screens have one, so a later
        // Initialize (a hot-reload generation) re-registering the same surviving node cannot connect twice and
        // double-fire. A freed screen took its connection with it and is pruned by Live() here.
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
