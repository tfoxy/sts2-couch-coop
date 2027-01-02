using CouchCoop.Mod.Runtime;
using Godot;
using System;
using System.Threading.Tasks;

namespace CouchCoop.Mod.Session;

public static partial class CouchCoopHeadlessVisualSuspender
{
    // Activity restores only the FPS throttle; node freezes remain until explicitly released.
    private static void Resume()
    {
        RestoreFps();
        _suspended = false;
    }

    /// <summary>
    /// Queue frame-rate restoration on the main thread as soon as player input arrives.
    /// Scene-delta activity is handled by the timer.
    /// </summary>
    public static void NotifyMainThreadActivity()
    {
        if (!_fpsThrottled)
        {
            return; // fast path: not throttled (active play) → nothing to do, no per-input deferred call
        }

        // Engine.MaxFps must be set on the main thread; CallDeferred marshals there regardless of caller thread.
        GameDeferred.Post(RestoreFps);
    }

    internal static bool ShouldTrackAssetLoading(bool enabled, bool started, bool rescanOnly, bool completed)
        => enabled && started && !rescanOnly && !completed;

    internal static void TrackAssetLoading(Task task)
    {
        if (!ShouldTrackAssetLoading(_enabled, _started, _rescanOnly, task.IsCompleted)) return;

        _ = AssetLoads.Track(task);
        HeadlessIdleActivity.Mark();
        NotifyMainThreadActivity();
    }

    // Runs on the main thread. Drop the frame rate to the idle cap (linearly cuts every per-frame cost).
    private static void ApplyFpsThrottle()
    {
        if (_idleFps <= 0 || _fpsThrottled)
        {
            return;
        }

        _fpsThrottled = true;
        Engine.MaxFps = _idleFps;
        CouchCoopLog.Info($"[suspend] idle — throttled Engine.MaxFps {_baselineMaxFps}->{_idleFps}");
    }

    // Runs on the main thread. Restore the captured baseline frame rate. Idempotent.
    private static void RestoreFps()
    {
        if (!_fpsThrottled)
        {
            return;
        }

        _fpsThrottled = false;
        Engine.MaxFps = _baselineMaxFps;
        CouchCoopLog.Info($"[suspend] activity — restored Engine.MaxFps ->{_baselineMaxFps}");
    }

    /// <summary>
    /// Set the ACTIVE (non-idle) game frame-rate cap. This is the mirror's "refresh rate": it caps how often the
    /// headless game processes, which bounds how often the scene changes and how quickly input→frame round-trips.
    /// The idle throttle still applies its own lower cap when idle. No-op for non-positive values.
    /// </summary>
    public static void SetBaselineMaxFps(int fps)
    {
        if (fps <= 0) return;
        GameDeferred.Post(() => ApplyBaselineMaxFps(fps));
    }

    // The session executor already holds the game thread and checks its lease immediately before applying.
    public static void ApplyBaselineMaxFps(int fps)
    {
        // Mark captured so the first Tick doesn't overwrite our chosen baseline with the engine default.
        _baselineCaptured = true;
        _baselineMaxFps = fps;
        // Apply now unless we're currently idle-throttled (RestoreFps will apply this baseline on the next
        // activity). Setting Engine.MaxFps directly here would fight the throttle.
        if (!_fpsThrottled)
        {
            Engine.MaxFps = fps;
        }
    }

    internal static void ApplyHostMaxFps(int fps)
    {
        if (_started && !_rescanOnly)
        {
            ApplyBaselineMaxFps(fps);
            return;
        }
        // A windowed host can change its cap from the game's own settings at any time.
        Engine.MaxFps = fps;
        _baselineCaptured = false;
    }

    /// <summary>
    /// The unthrottled cap for a caller that is on the game thread. Zero is an unset or unlimited cap.
    /// </summary>
    public static int ReadBaselineMaxFps()
        => _baselineCaptured || !CouchCoopMod.EngineAvailable ? _baselineMaxFps : Engine.MaxFps;

    /// <summary>
    /// Return the unthrottled frame-rate cap. Use the saved baseline when available, or read the
    /// live cap on the game main thread. Zero represents an unset or unlimited cap.
    /// </summary>
    public static async Task<int> GetEffectiveBaselineMaxFpsAsync()
    {
        // Fast path: a known baseline needs no main-thread hop (plain advisory field read). Covers every headless
        // client (ticked, or after SetBaselineMaxFps) — return the un-throttled baseline even while idle-throttled.
        if (_baselineCaptured)
        {
            return _baselineMaxFps;
        }

        // A game-free process can load GodotSharp without a live engine. Check the engine latch
        // before deferring the read because an unbound native call can terminate the process.
        if (!CouchCoopMod.EngineAvailable || CouchCoopMod.HostExiting)
        {
            return _baselineMaxFps; // no engine → the uncaptured baseline (0), and the caller emits null
        }

        // Desktop host / not-yet-ticked: read the live Engine.MaxFps on the game main thread.
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            GameDeferred.Post(() => tcs.TrySetResult(Engine.MaxFps));
        }
        catch
        {
            tcs.TrySetResult(_baselineMaxFps); // GodotSharp failed to LOAD — the case the latch does not cover
        }

        try
        {
            // Backstop so a stuck/paused main loop never leaks the read forever.
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            return _baselineMaxFps; // timed out — fall back to the uncaptured baseline (0 → caller emits null)
        }
    }
}
