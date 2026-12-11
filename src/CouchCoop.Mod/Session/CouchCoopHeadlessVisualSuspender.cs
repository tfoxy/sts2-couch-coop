using CouchCoop.Mod.Runtime;
using Godot;
using System;
using System.Collections.Generic;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Headless-only CPU saver. It freezes the game-side visual simulation the browser mirror never
/// consumes — decorative per-frame animators (<see cref="FreezeDecorativeAnimators"/>), particle nodes
/// (<see cref="FreezeAllParticles"/>), and spine skeletons (<see cref="FreezeAllSpine"/>) — using base
/// <see cref="Node"/> APIs only. Particles and spine flip <see cref="Node.ProcessMode"/> to
/// <see cref="Node.ProcessModeEnum.Disabled"/>; the decorative freeze picks per type between that and the
/// narrower <see cref="Node.SetProcess"/>(false), because ProcessMode=Disabled ALSO pauses the node's own
/// TWEEN_PAUSE_BOUND tweens (see <see cref="DecorativeAnimatorTypes"/> — this is what used to strand the combat
/// energy orb off-position). Each freeze preserves the prior node state for runtime thaw. Periodic scans for
/// new nodes run only while a browser mirror streams. The remaining idle-gated lever is the frame-rate throttle:
/// after <see cref="IdleThresholdMs"/> of no activity it drops <see cref="Engine.MaxFps"/> and restores it on
/// the next input/scene-delta. Pending asset loads keep the normal frame rate until their completion tasks finish.
///
/// Why this reclaims CPU: the profiler proved the live <c>--headless</c> flow spends its per-frame budget on the
/// game's SCRIPT simulation — spine skeletal mesh deformation (which spine-godot runs in
/// <c>NOTIFICATION_INTERNAL_PROCESS</c>) and particle simulation — NOT on rasterization (the dummy renderer does
/// zero draw calls). The mirror never consumes that visual work: for spine it streams only the anim NAME + a
/// WALL-CLOCK track time and the browser plays a server-baked clip on its own rAF clock; for particles it streams
/// the spec and the browser re-runs the sim. So a skeleton deforming its idle clip (or an enemy attacking) is
/// computing a mesh every frame for nobody. Freezing it always — not just when idle — is pure waste elimination.
///
/// Spine freeze without losing anim-TYPE changes: a permanently-frozen SpineSprite no longer runs its process, so
/// it stops emitting the <c>animation_started</c> signal and its native track queue stops advancing on its own —
/// which is how the producer used to learn the current animation. The producer instead observes each animation
/// change where it is REQUESTED, on a hook that fires whether or not the node is processing (spirectl
/// <c>Sts2SpineAnimationHooks</c>), and REPLAYS the sequence off wall-clock. So the mirror still switches
/// idle→attack→idle with the node frozen; only the game-side deformation is gone. (This is the spine analog of the
/// particle <c>Restart()</c> hook that keeps one-shot re-bursts replaying on frozen particle nodes.) The one
/// exception is <see cref="SpineFreezeExemptScriptTypes"/>: self-freeing one-shot VFX overlays, which need
/// their own <c>animation_completed</c> to fire in order to disappear.
///
/// The particle freeze has the same problem — one-shot VFX that delete themselves when their particles report
/// <c>finished</c>, a signal only the (now disabled) particle process emits, so the VFX node is never freed and its
/// subtree stays in the game tree forever (the live-confirmed phantom potion). It is solved two ways.
/// <see cref="ParticleFreezeExemptScriptTypes"/> is the narrow, live-proven exemption (one entry). The general cure
/// keeps everything frozen and SYNTHESIZES what the disabled process owed: when the freeze walk disables a one-shot
/// that is mid-burst, it schedules that node's END-OF-BURST for the burst's natural end
/// (<see cref="FinishNudgeDelaySeconds"/> — Godot's own <c>lifetime * (2 - explosiveness)</c> plus a margin), which
/// preserves game pacing and lets the browser's re-simulated burst finish its tail before the removal delta lands.
/// <c>Patches.HeadlessParticleRestartNudgePatch</c> extends this to bursts (re)started AFTER the node was frozen, and
/// <c>Patches.HeadlessDeathDelayCapPatch</c> caps the one death-sequence await that no particle signal can reach
/// (the ceremonial beast's, whose particle restart is driven by a now-frozen SPINE animation event).
///
/// A due nudge does TWO things, because a one-shot's own process owes its listeners a <c>finished</c> AND owes the
/// NODE a cleared <c>Emitting</c> flag (Godot ends the cycle from the very process this freeze disables). Only the
/// first was synthesized, so a frozen mid-burst one-shot latched <c>Emitting == true</c> FOREVER and the mirror
/// producer kept streaming <c>particleEmitting: true</c> — which is how the browser ended up drawing a permanent
/// "energy ring" burst (<c>vfx_common_ring_polar_a</c> and the rest of the regent energy-counter VFX cluster: all
/// one-shots that sit dormant until the counter fires them) over an energy counter the real game was showing
/// bare.
/// <see cref="ComputeDueNudgeActions"/> keeps the end-of-cycle signal and emitting-flag repair together.
///
/// Spine Runtimes License Agreement: the freeze here touches ONLY Godot base-Node
/// APIs — it identifies spine by the native class string (<see cref="LooksLikeSpine"/> matches the "Spine" family:
/// SpineSprite / SpineMesh2D / SpineSlotNode / SpineBoneNode) and flips <see cref="Node.ProcessMode"/>. It never
/// calls any spine-godot method. (The producer's anim capture lives in spirectl and observes the game's own
/// animation requests / reads animation names — game-produced data, shipping/patching no Spine
/// Runtimes.) <see cref="Node.ProcessModeEnum.Disabled"/> is the same lever spirectl's still-capture path already
/// uses to freeze SpineSprites (<c>Sts2AssetExtractProvider.RenderAssets.cs</c>).
///
/// Crash-safety: this removes / reparents / nulls nothing (orthogonal to the known spine scene-transition
/// GP-fault, which was REMOVING SpineSlot/BoneNode structural children). It only flips
/// <see cref="Node.ProcessMode"/> / the per-node <see cref="Node.SetProcess"/> flag on steady-state nodes (freezing
/// runs on a once-per-<see cref="RescanIntervalMs"/> scan, so a node has ~1s to build its skeleton before it is
/// frozen — the same timing the old idle freeze used).
///
/// Late-appearing nodes: while a mirror streams, every freeze re-scans the tree once per <see cref="RescanIntervalMs"/>,
/// so nodes that spawn later (a combat scene loading, a summoned enemy) are caught on the next scan. A returning
/// viewer receives a full scene keyframe; scans resume on the normal due Timer tick. Each scan skips
/// already-frozen nodes (per-category instance-id set), so it is a cheap allocation-free tree walk.
///
/// Implementation mirrors <see cref="CouchCoopHeadlessCpuProfiler"/>: the mod has no Godot source generator, so
/// a custom <c>Node._Process</c> never fires — the tick is driven off a built-in <see cref="Godot.Timer"/>'s
/// <c>Timeout</c> signal, and the timer create + tree walk marshal onto the game main thread via
/// <c>GameDeferred.Post(...)</c>. It runs for any WINDOWLESS instance (a spawned headless client OR a
/// <c>--headless</c> dev/server host — both serve the browser mirror, with no display of their own). Installed from
/// <see cref="CouchCoopMod"/>.Init's windowless branch.
///
/// NOT headless-ONLY any more, on two counts. (1) The browser Settings panel can turn a freeze on for ANY instance:
/// a WINDOWED host never runs the startup Install, so nothing here is applied there — which is exactly why
/// <see cref="EffectiveFreezes"/> (installed-aware), not the raw <c>_freeze*</c> flags, is what the <c>session</c>
/// envelope reports to the panel. (2) When a viewer does turn one on there, <see cref="EnsureFreezeMachinery"/>
/// installs in RESCAN-ONLY mode: the Timer, viewer-gated once-per-<see cref="RescanIntervalMs"/> freeze rescan and
/// owed finish nudges — no idle <see cref="Engine.MaxFps"/> throttle or baseline capture — so the freeze catches
/// nodes that spawn later without dropping the frame rate of a game a human is watching. On such an instance the
/// freeze is VISIBLE (it is the host's own screen); the panel says so.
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

    // Idle frame-rate throttle: while idle we ALSO drop Engine.MaxFps to a low value, which linearly cuts every
    // per-frame cost at once (FMOD's native update callback, decorative _Process animations, the engine's tick
    // over the whole tree) — far more than freezing individual nodes. 24fps is just a copied player setting
    // (NGame sets Engine.MaxFps=SettingsSave.FpsLimit once; nothing re-asserts it on headless), and the co-op
    // ENet client tolerates low-fps servicing by a huge margin (host peer timeout ~20s, 500ms pings). 8fps keeps
    // the 0.2s check timer near-nominal and ENet servicing brisk.
    private const int DefaultIdleMaxFps = 8;

    // Loading is work even before a browser starts streaming. Track each load's existing completion task,
    // so a quiet startup or scene transition cannot be mistaken for an idle seat.
    private static readonly PendingAssetLoads AssetLoads = new();

    private static readonly object Gate = new();
    // Written under Gate, read from any thread (the effective-state accessor the session envelope calls, and the
    // runtime setters) — volatile so a browser thread never sees a stale "not installed".
    private static volatile bool _started;
    private static volatile bool _enabled = true;
    // RESCAN-ONLY install (see EnsureFreezeMachinery): the Timer, viewer-gated once-per-second freeze rescan,
    // and owed finish nudges run; there is no idle Engine.MaxFps throttle or baseline capture. A WINDOWED host gets
    // when a viewer turns a freeze on from the browser Settings panel; the windowless startup path installs the
    // full suspender (rescan + idle throttle) as before.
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

    // ALWAYS-ON decorative freeze (independent of idle). These node types run a purely-decorative per-frame
    // animation (a spinning counter orb, a bobbing enemy-intent icon, a flickering candle) that combat never awaits
    // — but whose transform churn makes the mirror producer walk + emit EVERY frame, which (a) is the dominant
    // headless cost and (b) keeps the client "active" so the idle throttle never engages. Freezing them once stops
    // the churn so a "thinking" combat goes quiet; the browser reproduces the motion on its own clock (see
    // `animAttributes.ts` / `CosmeticAnimator.cs` + the presentation catalog's `animation` bindings). Matched by C#
    // type NAME (GetType().Name) — these are script classes on native Control/Node2D bases, so GetClass() would be
    // ambiguous. Prior state is retained until thaw; freed nodes are ignored when restoring.
    //
    // TWO MECHANISMS, because "decorative" nodes come in two shapes, and using the wrong one strands the node:
    //
    //   * <see cref="DecorFreeze.ProcessOnly"/> — the churn comes from the node's own `_Process` OVERRIDE. Freeze
    //     with <see cref="Node.SetProcess"/>(false), which clears ONLY per-frame NOTIFICATION_PROCESS delivery
    //     (`Node::can_process_notification` reads the separate `data.process` flag) and leaves
    //     `Node::can_process()` untouched.
    //   * <see cref="DecorFreeze.WholeNode"/> — the churn IS a bound tween chain and the node has no `_Process` at
    //     all. Pausing the bound tween is the POINT, so these keep ProcessMode=Disabled.
    //
    // Why the distinction is load-bearing (the energy-orb bug): Godot 4.5.1 tweens default to TWEEN_PAUSE_BOUND,
    // and `Tween::can_process()` returns `bound_node->is_inside_tree() && bound_node->can_process()` — while
    // `Node::_can_process()` returns FALSE outright for PROCESS_MODE_DISABLED. So ProcessMode=Disabled also pauses
    // every tween the node created on ITSELF via CreateTween(). The combat energy counter SLIDES IN on exactly such
    // a tween at the start of a fight, so freezing it mid-slide stranded it off-position FOREVER — the whole orb
    // sat outside the combat UI, or (when the strand left the cull-eligible Label just across the cull margin while
    // the shader/particle orb nodes stayed resident) only its text vanished. Independent per-process scan phase is
    // why it hit ~2 of 4 players. (A recording of the old behaviour: the counter pinned at
    // (-20.374207, 5.4331055) for all 1190 deltas — a tween frozen part-way through its slide, not a layout bug.)
    //
    // Rejected alternative — "freeze only the %RotationLayers subtree": ProcessMode on a CHILD does not stop the
    // PARENT's `_Process` from writing `RotationDegrees` onto that child, so the churn would continue unchanged.
    /// <summary>Which freeze mechanism a decorative animator type gets. Public for the regression test.</summary>
    public enum DecorFreeze
    {
        /// <summary>SetProcess(false) — kills the `_Process` override; self-bound tweens keep running.</summary>
        ProcessOnly,

        /// <summary>ProcessMode=Disabled — also pauses self-bound tweens (which IS the churn for these).</summary>
        WholeNode,
    }

    /// <summary>
    /// The decorative-freeze policy, keyed by C# type NAME. Public so
    /// <c>HeadlessDecorativeFreezeTests</c> can assert the invariant that keeps the energy orb on-position:
    /// every <see cref="DecorFreeze.ProcessOnly"/> type overrides <c>_Process</c> (so SetProcess actually stops its
    /// churn) and every <see cref="DecorFreeze.WholeNode"/> type does NOT (so ProcessMode is the only lever left).
    /// </summary>
    public static readonly Dictionary<string, DecorFreeze> DecorativeAnimatorTypes = new()
    {
        // Combat energy orb. Its per-frame work is 100% decorative (the %RotationLayers rings spinning). Its
        // slide-in / slide-out POSITION tweens are self-bound and must keep running, or the counter strands
        // off-screen — see above.
        ["NEnergyCounter"] = DecorFreeze.ProcessOnly,
        // DELIBERATELY ABSENT — the combat star counter (`NStarCounter`). Do not add it back; the omission is
        // pinned by HeadlessDecorativeFreezeTests.TheStarCounterIsNeverFrozen.
        // Freezing it stopped the browser's star COUNT from ever rising. On screen a gain RAMPS the number up to
        // its new total over a moment, and that ramp is the only thing that writes the label on the way up — a
        // spend lands on it at once, which is why spending alone looked healthy. So a frozen seat sat on a stale
        // count for the rest of the fight (Venerate as the Regent: `…/StarCounter/MarginContainer/CountLabel`
        // never left its old value) while the game's own window was correct.
        // Re-admitting its spin costs the wire NOTHING, because the PRODUCER already removes that spin rather
        // than leaning on this freeze to stop it: spirectl's `Sts2OrbSpinFold` names the star counter's rotation
        // layers (`Icon/RotationLayers/Layer1|Layer2` in star_counter.tscn) and `Sts2RuntimeSceneWatcher` divides
        // the accumulated rotation analytically back out to the layers' authored rest angle before emitting, so
        // the spin never reaches a delta and cannot double up with the client's own `rotate` replay
        // (`animAttributes.ts`). That fold is local-transform-mode only, which CouchCoop satisfies —
        // `EmitLocalTransforms = true` in CouchCoopMod. A doubled spin comes back only if the fold is switched
        // OFF (`SPIRECTL_ORB_SPIN_FOLD=0`, or the master `SPIRECTL_DECOR_EMIT_SUPPRESS=0`), and then it is the
        // browser's rings turning at twice their rate — not a stale count.
        // The per-frame cost this hands back is small and bounded: per seat per frame, two rotation writes and
        // one smoothing step. The label re-renders only when the integer it shows actually changes.
        // If a future round DOES find a reason to freeze it, it is ProcessOnly and never WholeNode: a gain
        // brightens the star icon and settles it back over ~200ms on a self-bound tween that ProcessMode=Disabled
        // strands mid-flight, leaving the icon permanently too bright.
        // Enemy intent icon: its per-frame work bobs %IntentHolder and cycles the icon's flip-book at 15fps.
        // CAVEAT (pre-existing, NOT introduced here): that same per-frame cycle is the only thing that writes
        // `%Intent.Texture`, so a frozen intent keeps showing the PREVIOUS intent's icon after the frame list is
        // swapped (the value label + particle texture DO update — they are written elsewhere).
        ["NIntent"] = DecorFreeze.ProcessOnly,
        // Tezcatara candle-fire root (Node2D script). It runs no per-frame process at all: the flame's pulse
        // (scale.Y in [0.85,1.05] of its rest height) and its side-to-side lean (skew ±0.15rad) are self-chaining
        // tween chains — pure transform churn on 79 roots that floods the mirror producer every frame forever.
        // Bound tweens are TWEEN_PAUSE_BOUND, so ProcessMode=Disabled on the root stops both chains, which is
        // precisely what we want here. The browser replays the flicker/sway with a client-side `flameFlicker` sine
        // loop keyed on the quad leaves.
        ["NRestSiteFireVfx"] = DecorFreeze.WholeNode,
    };

    internal readonly record struct ProcessFlags(bool Process, bool PhysicsProcess);
    private static long _lastDecorativeScanMs;
    // Mutable + volatile: the browser Settings panel can flip it at runtime (SetFreezeDecor), read here on the
    // main-thread scan and written from a WS background thread.
    private static volatile bool _freezeDecor = true;

    // ALWAYS-ON particle freeze (independent of idle). Particle nodes run a per-frame CPU simulation that the
    // browser reproduces itself from the streamed particle spec, so the game-side sim is pure waste at ALL times.
    // Freezing them once (ProcessMode.Disabled) reclaims the particle-sim CPU during active play too, not just
    // idle. The original process mode is retained for runtime thaw. The one exception is
    // <see cref="ParticleFreezeExemptScriptTypes"/>: self-freeing one-shot VFX overlays, which need
    // their own particles' `finished` signal to fire in order to disappear (the particle twin of the spine
    // exemption above). What a frozen node can no longer do FOR ITSELF — end a one-shot cycle: emit `finished`,
    // clear `Emitting` — is synthesized at the burst's natural end (see the end-of-burst nudge section below).
    // Mutable + volatile so the browser Settings panel can toggle it at runtime (SetFreezeParticles).
    private static volatile bool _freezeParticles = true;

    // ---- One-shot end-of-burst nudge (the general cure for self-freeing particle VFX, and for a latched flag) ----
    //
    // A one-shot particle node's own PROCESS ends its cycle, and that process is exactly what the freeze disables.
    // Two different things are owed at that moment, and BOTH have to be synthesized:
    //
    //   (1) the `finished` SIGNAL. Five VFX take themselves off screen only once it arrives (the hit and block
    //       sparks, the line burst — which is itself the emitter — the ground fire, and the ceremonial beast's
    //       death burst; the rename guards in HeadlessParticleFinishNudgeTests pin each). Without it a frozen
    //       one-shot leaks its VFX subtree forever, and the beast's can hold a death sequence open with nothing
    //       bounding the wait.
    //   (2) the `Emitting` FLAG. Godot clears it from that same process at the end of the cycle, so on a frozen
    //       node it LATCHES true forever. Nothing in the game cares — but the mirror producer streams it, and the
    //       browser draws a burst for as long as it says true. That is the permanent "energy ring" over the combat
    //       energy counter: the whole regent energy-VFX cluster (vfx_common_ring_polar_a, vfx_common_glow,
    //       vfx_common_ray, vfx_starry_impact_small_stars, vfx_starry_impact_constellation_small_a — every one of
    //       them authored `one_shot = true, emitting = false`) latched on after its first burst and never let go,
    //       while the real game's counter sat bare.
    //
    // Rather than exempting each VFX by name — an allow-list that has to chase every new VFX, that cannot help the
    // beast at all (its DeathParticles are SIBLINGS of the script's subtree: the script node lives at
    // Visuals/NCeremonialBeastVfx while the particles are `../../DeathParticles`, so a subtree exemption rooted at
    // the script never covers them), and that does nothing whatsoever for (2) — we keep EVERYTHING frozen and
    // synthesize both at the moment the node's own process would have acted.
    //
    // Natural TIMING, not "act immediately", and this is load-bearing for BOTH halves: the browser re-simulates the
    // burst on its own clock. Emitting `finished` at freeze time would free the VFX (and ship its removal delta)
    // while the client is still drawing the burst's opening frames; clearing `Emitting` at freeze time would erase
    // a burst the client has only just started drawing — the same defect as the stuck ring, mirrored. Instead we
    // schedule for when Godot itself would have acted — `lifetime * (2 - explosiveness)` is the engine's own
    // `active_time` for a one-shot cycle (particles.cpp), plus a small margin — so game pacing and the client's
    // tail both survive. Clamped so a pathological spec can neither fire instantly nor pin an entry forever.
    //
    // A nudge on a node nobody listens to is a plain no-op, so this needs no allow-list. EmitSignal and the
    // `Emitting` write are both Object-layer calls, unaffected by ProcessMode.Disabled.
    private const double FinishNudgeMarginSeconds = 0.25;
    private const double MinFinishNudgeSeconds = 0.5;
    private const double MaxFinishNudgeSeconds = 10.0;

    // instance id -> due Environment.TickCount64. Drained by Tick (0.2s cadence): this mod has no Godot source
    // generator, so a custom `_Process` never fires and everything is Timer-driven. Guarded by its own gate
    // because the Harmony restart hook (HeadlessParticleRestartNudgePatch) also writes here.
    private static readonly Dictionary<ulong, long> _pendingFinishNudges = [];
    private static readonly object _nudgeGate = new();

    // ALWAYS-ON spine freeze (independent of idle). Spine nodes run per-frame skeletal mesh deformation that the
    // browser reproduces itself by playing a server-baked clip off its own wall-clock, so the game-side sim is
    // pure waste at ALL times. Freezing them once (ProcessMode.Disabled) reclaims that CPU during active play too.
    // The original process mode is retained for runtime thaw. Anim-TYPE changes still reach the mirror because
    // the producer captures them where the animation is requested (spirectl Sts2SpineAnimationHooks), not from
    // the node's now-frozen per-frame process.
    // Mutable + volatile so the browser Settings panel can toggle it at runtime (SetFreezeSpines).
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
                // Adopt the EFFECTIVE state as the new baseline: nothing is frozen in a process that never
                // installed, whatever the startup defaults say. Without this, the first browser toggle would
                // start a rescan that also froze the other two levers (their defaults are ON), i.e. the panel
                // would show two unchecked boxes over two freezes that just took effect — the exact lie this
                // whole path exists to remove. The caller then flips its ONE lever back on immediately after.
                _freezeParticles = false;
                _freezeSpine = false;
                _freezeDecor = false;
            }

            _rescanOnly = rescanOnly;
            _started = true;
        }

        // Rescan-only: no idle throttle at all (0 disables ApplyFpsThrottle). A windowed host's frame rate is the
        // player's own on-screen frame rate — dropping it to 8fps because the game went quiet would be a visible
        // stutter on the TV, and it is not what the viewer asked for by ticking "Freeze particles".
        _idleFps = rescanOnly ? 0 : DefaultIdleMaxFps;
        if (!rescanOnly)
        {
            Patches.HeadlessAssetLoadingActivityPatch.Apply();
        }
        CouchCoopLog.Stderr(
            $"[suspend] {(rescanOnly ? "on-demand freeze rescan enabling (browser Settings toggle on a non-headless instance)" : "headless idle visual suspend enabling")}; "
            + $"idle fps cap={(_idleFps > 0 ? _idleFps.ToString() : "off")}");

        // Catch one-shots that are (re)started AFTER their node was already frozen — the freeze walk only sees a
        // node's state at scan time. Only worth installing when the particle freeze is actually on;
        // the patch itself is best-effort and degrades to a log line if a target can't be resolved. (A rescan-only
        // install has just zeroed the flags, so the particle setter applies the patch itself — see
        // SetFreezeParticles.)
        if (_freezeParticles)
        {
            Patches.HeadlessParticleRestartNudgePatch.Apply();
        }

        SceneTreeInstall.Start("[suspend] install", AttachOnMainThread);
        return true;
    }

    /// <summary>
    /// True once the freeze machinery is installed in this process, including while disabled.
    /// False on a WINDOWED host that never installed it — where the <c>_freeze*</c> flags still hold
    /// their startup defaults but NOTHING is frozen, which is why <see cref="EffectiveFreezes"/> and not the raw flags is
    /// what the session envelope reports.
    /// </summary>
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

    /// <summary>
    /// The effective-state RULE, pure so <c>HostPerformanceEnvelopeTests</c> can assert it with no live process:
    /// an active suspender applies its flags verbatim; a process without active machinery applies
    /// NOTHING, whatever its env-seeded flags say (a windowed host — <c>CouchCoopMod.Init</c> only installs for
    /// <c>IsHeadlessClient || IsHeadlessDisplay()</c>).
    /// </summary>
    public static FreezeStates ComputeEffectiveFreezes(bool installed, bool particles, bool spines, bool decor)
        => installed ? new FreezeStates(particles, spines, decor) : new FreezeStates(false, false, false);

    /// <summary>
    /// What THIS instance actually has frozen right now — the truth the <c>session</c> envelope carries so the
    /// browser Settings panel's "Host performance" checkboxes can seed from the instance they are about to control
    /// (headless seat: the env defaults; the host's own windowed game: all off until a viewer turns one on).
    /// Plain volatile field reads: no Godot call, so no main-thread hop is needed (unlike
    /// <see cref="GetEffectiveBaselineMaxFpsAsync"/>, which reads <see cref="Engine.MaxFps"/>).
    /// </summary>
    public static FreezeStates EffectiveFreezes()
        => ComputeEffectiveFreezes(_started && _enabled, _freezeParticles, _freezeSpine, _freezeDecor);

    /// <summary>
    /// Make sure the freeze machinery is RUNNING before a runtime toggle turns a freeze on, installing it in
    /// rescan-only mode if this process never had it (a windowed host driven from the browser Settings panel).
    /// Returns false only when the kill-switch refuses, in which case the caller must NOT flip its lever.
    ///
    /// Why an install and not a bare walk: the freeze walk only ever sees the nodes that exist AT SCAN TIME. Before
    /// this, ticking a box on a non-headless instance ran exactly one walk with no maintenance — the combat that
    /// loaded a second later, every summoned enemy and every new VFX kept simulating, so the freeze silently
    /// decayed into a half-frozen scene. The Timer's once-per-second rescan is what makes it stick.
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

    // Runs on the game main thread (Timer.Timeout). One timestamp compare per tick; the tree walk runs only on
    // the idle transition and then throttled while suspended.
    private static void Tick(Node root)
    {
        if (!_enabled || !GodotObject.IsInstanceValid(root))
        {
            return;
        }

        // Capture the real baseline Engine.MaxFps once (=24 here, the copied player FpsLimit) — must run on the
        // main thread, and before we ever throttle, so we never save a throttled value as the baseline. Skipped in
        // rescan-only mode: there is no throttle to restore from, and latching a baseline there would make
        // GetEffectiveBaselineMaxFpsAsync report that stale snapshot instead of the windowed host's LIVE fps limit
        // (which the player can still change in the game's own settings).
        if (!_baselineCaptured && !_rescanOnly)
        {
            _baselineCaptured = true;
            _baselineMaxFps = Engine.MaxFps;
        }

        // While a mirror is streaming (regardless of idle), freeze decorative per-frame animators (so their
        // transform churn stops driving the mirror producer every frame), every particle node (the browser
        // re-runs the particle sim itself), and every spine node (the browser plays a baked clip off wall-clock;
        // anim-type changes still reach the mirror via the producer's CreatureAnimator hook). All three share one
        // scan throttled to once per RescanIntervalMs; each is individually kill-switched and a cheap no-op once the combat
        // scene's nodes are all frozen.
        var nowDeco = System.Environment.TickCount64;
        if (StreamingViewerDemandState.HasViewers && nowDeco - _lastDecorativeScanMs >= RescanIntervalMs)
        {
            _lastDecorativeScanMs = nowDeco;
            if (_freezeDecor) FreezeDecorativeAnimators(root);
            if (_freezeParticles) FreezeAllParticles(root);
            if (_freezeSpine) FreezeAllSpine(root);
        }

        // EVERY tick (not throttled to the rescan cadence): fire the end-of-burst owed by frozen one-shots whose
        // natural burst time has now elapsed — the `finished` the awaiting VFX need in order to free themselves,
        // and the `Emitting` clear that stops the mirror drawing an ended burst. Empty-map fast path.
        FlushFinishNudges(nowDeco);

        // Rescan-only (browser-toggled freeze on a non-headless instance): the viewer-gated freezes and owed
        // finish nudges above are the WHOLE job.
        // Everything below is the headless idle FPS throttle, which a windowed host must never get — its frame
        // rate is what a human is watching.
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

    // Script classes whose WHOLE SUBTREE is exempt from the always-on spine freeze, matched by C# type NAME
    // (GetType().Name — a script class on a native Node2D base, so GetClass() would be ambiguous), exactly like
    // DecorativeAnimatorTypes above.
    //
    // NVfxSpine is the game's generic one-shot spine-overlay driver (res://scenes/vfx/vfx_bite.tscn,
    // vfx_scratch, vfx_gaze, vfx_chain, vfx_flying_slash, vfx_adrenaline, kaiser_crab_boss_explosion). Its
    // _Ready plays a single non-looping clip and connects `animation_completed` → QueueFreeSafely, i.e. THE
    // NODE DELETES ITSELF WHEN THE CLIP ENDS. Freezing its SpineSprite (ProcessMode.Disabled) stops the spine
    // update that fires that signal, so the completion never arrives, the node is never freed, and the mirror
    // keeps a dead attack overlay on screen replaying forever. These overlays are transient
    // and tiny (one skeleton for well under a second), so leaving them simulating costs nothing measurable
    // next to the permanent creature/background skeletons the freeze exists for.
    private static readonly HashSet<string> SpineFreezeExemptScriptTypes =
    [
        "NVfxSpine",
    ];

    /// <summary>
    /// The particle twin of <see cref="SpineFreezeExemptScriptTypes"/>: script classes whose WHOLE SUBTREE is
    /// exempt from the always-on particle freeze, matched by C# type NAME (<c>GetType().Name</c> — a script class
    /// on a native Node2D base, so <c>GetClass()</c> would be ambiguous), exactly like
    /// <see cref="DecorativeAnimatorTypes"/>. Public so <c>HeadlessParticleFreezeExemptionTests</c> can assert the
    /// names still resolve against the installed STS2 assemblies and still have the self-free shape.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>NPotionFlashVfx</c> (<c>res://scenes/vfx/vfx_potion_flash.tscn</c>) is the live-confirmed leak. The
    /// scene is added under a potion as the last beat of the potion-obtained animation. It paints a copy of the
    /// potion into its own 60x60 SubViewport and uses that as the texture of a one-shot <c>%Flash</c>
    /// CPUParticles2D, then removes itself once that burst reports <c>finished</c>. ProcessMode.Disabled stops
    /// CPUParticles2D's internal process, which is the ONLY emitter of <c>finished</c> — so under the freeze the
    /// VFX is never removed, and its copy of the potion lives in the tree forever.
    /// </para>
    /// <para>
    /// That leak is what the browser saw as a phantom potion pinned over the top-left portrait: the duplicate sits
    /// inside a SubViewport with no computable viewport→screen prefix, so the producer streamed it at
    /// viewport-local coordinates (≈ the design origin). spirectl's viewport-content prune now keeps that node off
    /// the wire; this exemption removes the game-side cause — belt and braces, and it also stops dead flash VFX
    /// from accumulating in the tree (one per potion ever obtained).
    /// </para>
    /// <para>
    /// A plain exemption is enough here — no need for the heavier "advance/emit <c>finished</c> at freeze time"
    /// fallback. The scan cannot catch the node in a half-built state: it runs on the game main thread off the
    /// suspender's Timer, and Godot propagates <c>_Ready</c> synchronously inside <c>AddChild</c>, so a VFX is
    /// never merely in-tree-but-not-ready when the walk sees it. And the freeze does not out-race the one-shot: the
    /// exempted particles keep processing off the real frame delta, so they finish in wall-clock time even under
    /// the idle <see cref="DefaultIdleMaxFps"/> cap (8 frames per second still advance 1s of sim per 1s of clock).
    /// The exemption window is genuinely exercised, too — Godot emits <c>finished</c> only once the post-burst
    /// inactive time exceeds the particle lifetime (≈2s for this scene), while the freeze re-scans every
    /// <see cref="RescanIntervalMs"/>, so every potion flash used to get caught mid-flight.
    /// </para>
    /// <para>
    /// Cost: one amount=1 CPUParticles2D (plus whatever particles ride along in the duplicated potion subtree)
    /// simulating for ~2s per potion obtained. Nothing next to the permanent combat emitters this freeze exists
    /// for, and self-limiting — the node deletes itself, which is the entire point.
    /// </para>
    /// <para>
    /// Deliberately NOT exempted, because they are covered by a BETTER mechanism: the other five self-free-on-
    /// <c>finished</c> VFX — <c>NHitSparkVfx</c>, <c>NBlockSparkVfx</c>, <c>NLineBurstVfx</c>, <c>NGroundFireVfx</c>
    /// and <c>NCeremonialBeastVfx</c> — stay frozen and instead get the synthesized <c>finished</c> nudge
    /// (<see cref="ShouldNudgeOnFreeze"/> / <see cref="FinishNudgeDelaySeconds"/>, plus
    /// <c>HeadlessParticleRestartNudgePatch</c> for bursts started after the freeze), with
    /// <c>HeadlessDeathDelayCapPatch</c> as the backstop for the beast's <c>IDeathDelayer.GetDelayTask</c>.
    /// </para>
    /// <para>
    /// Why the nudge rather than five more exemptions — VERIFIED, not assumed: the headless dummy renderer DOES
    /// fire GPU-particle <c>finished</c> node-side (particle cycle bookkeeping is engine-side, not a draw), so a
    /// plain exemption WOULD have worked for the four scene-rooted VFX. It loses on the other three counts.
    /// (1) Shape: it cannot fix <c>NCeremonialBeastVfx</c> at all. That script sits at
    /// <c>CeremonialBeast/Visuals/NCeremonialBeastVfx</c> while the particles it drives are SIBLINGS of
    /// <c>Visuals</c> (at <c>../../DeathParticles</c>), so a subtree exemption rooted at the script node never
    /// reaches them, and exempting the creature root would un-freeze the whole boss. (2) Maintenance: the
    /// exemption is a name allow-list that silently rots on a rename and has to chase every VFX the game adds; the
    /// nudge is shape-based (<c>OneShot &amp;&amp; Emitting</c>) and covers future pooled VFX for free — a nudge on
    /// a node with no <c>finished</c> listener is a no-op. (3) Cost: an exempted node keeps SIMULATING, which is
    /// exactly the CPU this freeze exists to reclaim; the nudge keeps everything frozen and costs one dictionary
    /// entry and one <c>EmitSignal</c>.
    /// </para>
    /// <para>
    /// <c>NPotionFlashVfx</c> nonetheless keeps its exemption: it is live-proven, and exempt subtrees are skipped
    /// BEFORE the freeze, so they are never nudged — the two mechanisms cannot collide.
    /// </para>
    /// </remarks>
    public static readonly HashSet<string> ParticleFreezeExemptScriptTypes =
    [
        "NPotionFlashVfx",
    ];

    /// <summary>
    /// The node NAME spirectl gives the throwaway <c>SubViewport</c> it parents onto <c>SceneTree.Root</c> for an
    /// OFF-SCREEN EXTRACTION — a spine-still render, a composed background render, a geometry bake. KEEP IN
    /// LOCKSTEP with spirectl, which stamps it (the same convention the terminal-animation token rule uses across
    /// the two repos): the string is the whole contract, so a rename on either side silently un-exempts the
    /// subtree.
    /// </summary>
    public const string OffscreenExtractionNodeName = "Sts2OffscreenExtraction";

    private static Node? RootOrNull()
        => Engine.GetMainLoop() is SceneTree { Root: { } root } && GodotObject.IsInstanceValid(root) ? root : null;
}
