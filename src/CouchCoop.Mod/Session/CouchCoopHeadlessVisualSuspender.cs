using CouchCoop.Mod.Runtime;
using Godot;
using System;
using System.Collections.Generic;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Freezes game-side decorative, particle, and spine simulation that the browser mirror replays.
/// Uses Godot base-node processing controls and saves the original state for runtime thaw.
/// Viewer demand gates periodic rescans. Windowed hosts install freezes on demand.
/// Headless installs also throttle idle FPS, with pending asset loads holding the active rate.
/// </summary>
public static partial class CouchCoopHeadlessVisualSuspender
{
    // Session envelopes and viewer-demand changes also use this type in the game-free server. Keep
    // Godot-typed static initialization on the engine side of that boundary.
    private static class EngineState
    {
        // Main-thread-only. Demand from before attachment is picked up when the timer joins the tree.
        internal static Godot.Timer? TickTimer;

        // Preserve the first pre-freeze state across rescans, separately for the two decor mechanisms.
        internal static readonly FrozenNodeStates<Node.ProcessModeEnum> DecorativeFrozenIds = new();
        internal static readonly FrozenNodeStates<ProcessFlags> DecorativeProcessFrozenIds = new();
        internal static readonly FrozenNodeStates<Node.ProcessModeEnum> ParticleFrozenIds = new();
        internal static readonly FrozenNodeStates<Node.ProcessModeEnum> SpineFrozenIds = new();
    }

    public const string NodeName = "CouchCoopHeadlessVisualSuspender";

    // Check often enough that resume latency on activity is small. The periodic root walks are viewer-gated and
    // at most once per RescanIntervalMs; finish nudges and headless FPS supervision keep their 200ms cadence.
    private const double CheckIntervalSeconds = 0.2;
    private const long IdleThresholdMs = 1000;
    private const long RescanIntervalMs = 1000;

    // Reduce per-frame work while keeping the activity timer and co-op network servicing responsive.
    private const int DefaultIdleMaxFps = 8;

    // Loading is work even before a browser starts streaming. Track each load's existing completion task,
    // so a quiet startup or scene transition cannot be mistaken for an idle seat.
    private static readonly PendingAssetLoads AssetLoads = new();

    private static readonly object Gate = new();
    // Written under Gate, read from any thread (the effective-state accessor the session envelope calls, and the
    // runtime setters) — volatile so a browser thread never sees a stale "not installed".
    private static volatile bool _started;
    private static volatile bool _enabled = true;
    // A windowed install runs viewer-gated rescans and particle finish nudges at the player's frame rate.
    private static volatile bool _rescanOnly;
    private static int _idleFps; // resolved in Install: 0 = throttle disabled; >0 = idle Engine.MaxFps cap

    // Main-thread-only state (all mutated inside Tick, which runs on the game main thread via the Timer signal).
    // _suspended tracks the idle FPS-throttle transition only (the node freezes below are always-on, not idle-gated).
    private static bool _suspended;
    // FPS-throttle state: baseline captured once on the first tick; _fpsThrottled is read from a background thread
    // (NotifyMainThreadActivity) and written on the main thread, so it's volatile.
    private static int _baselineMaxFps;
    private static bool _baselineCaptured;
    private static volatile bool _fpsThrottled;

    // The browser replays decorative motion locally. Disable callbacks for ProcessOnly so bound
    // position tweens keep running. Disable the whole node when the bound tween is the decoration.
    /// <summary>Which freeze mechanism a decorative animator type gets.</summary>
    public enum DecorFreeze
    {
        /// <summary>Disables process callbacks and preserves bound tweens.</summary>
        ProcessOnly,

        /// <summary>Disables the node so its bound decorative tweens pause too.</summary>
        WholeNode,
    }

    /// <summary>Freeze mechanism by C# script type, which distinguishes scripts on the same native base.</summary>
    public static readonly Dictionary<string, DecorFreeze> DecorativeAnimatorTypes = new()
    {
        // Keep the energy orb's bound position tweens running so the orb can slide into view.
        ["NEnergyCounter"] = DecorFreeze.ProcessOnly,
        // Keep NStarCounter processing so its displayed count can rise. The producer folds out its spin.
        // The intent icon can retain its previous frame while its process callback is frozen.
        ["NIntent"] = DecorFreeze.ProcessOnly,
        // Pause the candle's bound pulse and sway tweens so the browser can replay them locally.
        ["NRestSiteFireVfx"] = DecorFreeze.WholeNode,
    };

    internal readonly record struct ProcessFlags(bool Process, bool PhysicsProcess);
    private static long _lastDecorativeScanMs;
    // Mutable + volatile: the browser Settings panel can flip it at runtime (SetFreezeDecor), read here on the
    // main-thread scan and written from a WS background thread.
    private static volatile bool _freezeDecor = true;

    // The browser simulates particles from the streamed spec. Save the original process mode for thaw.
    private static volatile bool _freezeParticles = true;

    // At the end of a frozen one-shot burst, clear its emitting flag and notify completion listeners.
    // Bound the delay so the browser can draw the burst's tail and pending entries can expire.
    private const double FinishNudgeMarginSeconds = 0.25;
    private const double MinFinishNudgeSeconds = 0.5;
    private const double MaxFinishNudgeSeconds = 10.0;

    // Instance id to due TickCount64. Tick and the restart hook share the map under _nudgeGate.
    private static readonly Dictionary<ulong, long> _pendingFinishNudges = [];
    private static readonly object _nudgeGate = new();

    // The browser plays baked clips using animation requests captured independently of node processing.
    private static volatile bool _freezeSpine = true;

    // Effective stream stills setting, independent of the mirror freezes.
    private static volatile bool _streamFreezeSpines;
    public static bool StreamFreezeSpines => _streamFreezeSpines;

    /// <summary>Idempotent.</summary>
    public static void Install() => Install(rescanOnly: false);

    // The shared install body. `rescanOnly` installs the freeze machinery WITHOUT the headless-only extras — see
    // _rescanOnly and EnsureFreezeMachinery. Returns true when the machinery is running afterwards (already
    // installed counts).
    private static bool Install(bool rescanOnly)
    {
        lock (Gate)
        {
            if (_started)
            {
                return true;
            }

            if (rescanOnly)
            {
                // Start from the effective all-off state so the first browser toggle applies only its own freeze.
                _freezeParticles = false;
                _freezeSpine = false;
                _freezeDecor = false;
            }

            _rescanOnly = rescanOnly;
            _started = true;
        }

        // Keep the player's frame rate during an on-demand windowed freeze.
        _idleFps = rescanOnly ? 0 : DefaultIdleMaxFps;
        if (!rescanOnly)
        {
            Patches.HeadlessAssetLoadingActivityPatch.Apply();
        }
        CouchCoopLog.Stderr(
            $"[suspend] {(rescanOnly ? "on-demand freeze rescan enabling (browser Settings toggle on a non-headless instance)" : "headless idle visual suspend enabling")}; "
            + $"idle fps cap={(_idleFps > 0 ? _idleFps.ToString() : "off")}");

        // Catch bursts started after a node freezes. SetFreezeParticles also applies the hook on demand.
        if (_freezeParticles)
        {
            Patches.HeadlessParticleRestartNudgePatch.Apply();
        }

        SceneTreeInstall.Start("[suspend] install", AttachOnMainThread);
        return true;
    }

    /// <summary>Whether the freeze machinery has been installed, including while disabled.</summary>
    public static bool IsInstalled => _started;

    /// <summary>Whether the suspender is enabled, including before its Timer attaches. Defaults to true.</summary>
    public static bool IsEnabled => _enabled;

    /// <summary>
    /// Enable or fully release the suspender without changing the per-category configuration.
    /// Calls from other threads defer the transition to the game main thread.
    /// </summary>
    public static void SetEnabled(bool on)
    {
        // Remember demand immediately, even if installation has queued attachment but has not run it yet.
        _enabled = on;
        if (!_started) return;

        if (OS.GetThreadCallerId() == OS.GetMainThreadId()) ReconcileEnabledStateOnMainThread();
        else GameDeferred.Post(ReconcileEnabledStateOnMainThread);
    }

    internal readonly record struct EnableActions(bool ReleaseAll, FreezeStates FreezeNow);

    internal static EnableActions ComputeEnableActions(bool enabled, bool hasViewers, FreezeStates configured)
        => new(!enabled, enabled && hasViewers ? configured : default);

    private static void ReconcileEnabledStateOnMainThread()
    {
        var actions = ComputeEnableActions(_enabled, StreamingViewerDemandState.HasViewers,
            new FreezeStates(_freezeParticles, _freezeSpine, _freezeDecor));
        // Stop first on disable, before restoring nodes or clearing owed particle work.
        ReconcileTimerDemandOnMainThread();
        if (actions.ReleaseAll)
        {
            RestoreFps();
            _suspended = false;
            _fpsThrottled = false;
            Unfreeze(EngineState.ParticleFrozenIds);
            Unfreeze(EngineState.SpineFrozenIds);
            Unfreeze(EngineState.DecorativeFrozenIds);
            UnfreezeProcess(EngineState.DecorativeProcessFrozenIds);
            ClearPendingFinishNudges();
        }
        else if (actions.FreezeNow != default && RootOrNull() is { } root)
        {
            if (actions.FreezeNow.Decor) FreezeDecorativeAnimators(root);
            if (actions.FreezeNow.Particles) FreezeAllParticles(root);
            if (actions.FreezeNow.Spines) FreezeAllSpine(root);
            _lastDecorativeScanMs = System.Environment.TickCount64;
        }
    }

    /// <summary>The three always-on freezes as they are EFFECTIVELY applied in one process.</summary>
    public readonly record struct FreezeStates(bool Particles, bool Spines, bool Decor);

    /// <summary>Returns the configured freezes when the machinery is active, or all off otherwise.</summary>
    public static FreezeStates ComputeEffectiveFreezes(bool installed, bool particles, bool spines, bool decor)
        => installed ? new FreezeStates(particles, spines, decor) : new FreezeStates(false, false, false);

    /// <summary>Reports effective freeze settings to the browser. Safe to read from any thread.</summary>
    public static FreezeStates EffectiveFreezes()
        => ComputeEffectiveFreezes(_started && _enabled, _freezeParticles, _freezeSpine, _freezeDecor);

    /// <summary>
    /// Install rescan-only mode on demand so a browser toggle also reaches nodes that spawn later.
    /// </summary>
    private static bool EnsureFreezeMachinery() => _started || Install(rescanOnly: true);

    // Runs on the game main thread (deferred). Attaches a repeating Timer whose Timeout drives Tick.
    private static void AttachOnMainThread(Node root)
    {
        if (!GodotObject.IsInstanceValid(root) || root.GetNodeOrNull(NodeName) is not null)
        {
            return;
        }

        var timer = new Godot.Timer
        {
            Name = NodeName,
            WaitTime = CheckIntervalSeconds,
            OneShot = false,
            Autostart = false,
            // Always so the idle check keeps running even if the tree pauses; also keeps THIS timer node out of
            // the set of things that could ever freeze itself (it's a Timer, not a spine/particle node anyway).
            ProcessMode = Node.ProcessModeEnum.Always,
        };
        timer.Timeout += () => Tick(root);
        root.AddChild(timer);
        EngineState.TickTimer = timer;
        ReconcileEnabledStateOnMainThread();
        CouchCoopLog.Info(
            $"[suspend] headless idle visual suspend ready (idle>={IdleThresholdMs}ms, check={CheckIntervalSeconds:0.##}s, "
            + $"idle fps cap={(_idleFps > 0 ? _idleFps.ToString() : "off")})");
    }

    // Browser demand arrives from a worker. Only the deferred main-thread callback touches the Godot Timer.
    // It reads current demand, so an older queued callback cannot undo a newer viewer transition.
    internal static void QueueTimerDemandReconcile()
    {
        if (_started && _enabled && _rescanOnly)
        {
            GameDeferred.Post(ReconcileTimerDemandOnMainThread);
        }
    }

    public static bool ShouldRunTimer(bool enabled, bool rescanOnly, bool hasViewers, bool hasPendingFinishNudges) =>
        enabled && (!rescanOnly || hasViewers || hasPendingFinishNudges);

    private static void ReconcileTimerDemandOnMainThread()
    {
        if (EngineState.TickTimer is not { } timer || !GodotObject.IsInstanceValid(timer)
            || !timer.IsInsideTree())
        {
            return;
        }

        bool hasPendingFinishNudges;
        lock (_nudgeGate)
        {
            hasPendingFinishNudges = _pendingFinishNudges.Count > 0;
        }

        if (ShouldRunTimer(_enabled, _rescanOnly, StreamingViewerDemandState.HasViewers, hasPendingFinishNudges))
        {
            // An overdue repeating Timer can report IsStopped=true while still processing internally.
            if (!timer.IsProcessingInternal()) timer.Start();
        }
        else
        {
            timer.Stop();
        }
    }

    // Runs viewer-gated rescans, pending particle completions, and headless idle FPS checks on the main thread.
    private static void Tick(Node root)
    {
        if (!_enabled || !GodotObject.IsInstanceValid(root))
        {
            return;
        }

        // Capture the headless baseline before applying any throttling. Windowed settings use the live cap.
        if (!_baselineCaptured && !_rescanOnly)
        {
            _baselineCaptured = true;
            _baselineMaxFps = Engine.MaxFps;
        }

        // Throttle the three viewer-gated freeze walks on a shared interval, independent of idle state.
        var nowDeco = System.Environment.TickCount64;
        if (StreamingViewerDemandState.HasViewers && nowDeco - _lastDecorativeScanMs >= RescanIntervalMs)
        {
            _lastDecorativeScanMs = nowDeco;
            if (_freezeDecor) FreezeDecorativeAnimators(root);
            if (_freezeParticles) FreezeAllParticles(root);
            if (_freezeSpine) FreezeAllSpine(root);
        }

        // Deliver owed particle completions each tick so they can finish between freeze scans.
        FlushFinishNudges(nowDeco);

        // Windowed hosts keep their active frame rate while running freezes and finish nudges.
        if (_rescanOnly)
        {
            // Flush first: the last owed finished signal must be delivered before the timer parks.
            ReconcileTimerDemandOnMainThread();
            return;
        }

        var idle = !AssetLoads.HasPendingLoads && HeadlessIdleActivity.MsSinceActivity() >= IdleThresholdMs;

        if (!idle)
        {
            if (_suspended)
            {
                Resume();
            }

            return;
        }

        // Idle. The node freezes (decor/particles/spine) are all always-on above; the only idle-gated lever left
        // is the frame-rate throttle. Drop the frame rate on the idle transition (restored on the next activity).
        if (!_suspended)
        {
            _suspended = true;
            ApplyFpsThrottle();
        }
    }

    // Skip whole subtrees by C# script type so one-shot overlays receive the animation completion
    // signal they need to remove themselves.
    private static readonly HashSet<string> SpineFreezeExemptScriptTypes =
    [
        "NVfxSpine",
    ];

    /// <summary>
    /// Skip whole subtrees by C# script type so the potion flash can finish and remove itself.
    /// Other frozen one-shots use the synthesized finish nudge.
    /// </summary>
    public static readonly HashSet<string> ParticleFreezeExemptScriptTypes =
    [
        "NPotionFlashVfx",
    ];

    /// <summary>Keep this viewport name in sync with spirectl so every freeze walk skips extraction rigs.</summary>
    public const string OffscreenExtractionNodeName = "Sts2OffscreenExtraction";

    private static Node? RootOrNull()
        => Engine.GetMainLoop() is SceneTree { Root: { } root } && GodotObject.IsInstanceValid(root) ? root : null;
}
