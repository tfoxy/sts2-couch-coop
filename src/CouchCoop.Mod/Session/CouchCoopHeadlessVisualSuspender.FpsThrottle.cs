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
    /// Restore the game frame rate immediately on player input, with less latency than waiting for the next idle
    /// check tick (~250ms at 8fps). Called from <see cref="Protocol.BrowserInputExecutor"/> on any input; safe
    /// from any thread — the fps write itself is marshalled onto the main thread. Node-resume + enemy-action
    /// (scene-delta) activity are still handled by the Timer <see cref="Tick"/>.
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
        GameDeferred.Post(() =>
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
        });
    }

    /// <summary>
    /// The host's real ACTIVE frame-rate baseline (the mirror "refresh rate"), for reporting a TRUTHFUL panel label.
    /// Returns the tracked baseline once it's known (<see cref="_baselineCaptured"/> — a headless client that has
    /// ticked, or any instance after <see cref="SetBaselineMaxFps"/>), which is the UN-throttled value, not the idle
    /// cap of 8. Otherwise — the desktop host, where the suspender is never installed nor ticked (Install is gated on
    /// IsHeadlessClient) so no baseline was captured — reads the live <see cref="Engine.MaxFps"/> (the game's real
    /// FpsLimit) on the game main thread. 0 means unlimited/vsync; callers map that as they see fit.
    ///
    /// Main-thread-safe: the live read is marshalled via the same <c>GameDeferred.Post(...)</c> idiom
    /// used across this file, with a TaskCompletionSource fallback (mirrors
    /// <c>CouchCoopWebSocketConnection.AnswerMainThreadPingAsync</c>). Off-engine — every C# test runner here — the
    /// deferred read is skipped entirely on the <c>CouchCoopMod.EngineAvailable</c> latch and this resolves to the
    /// (uncaptured) <see cref="_baselineMaxFps"/> = 0, so callers emit null. See the latch's own comment in the body
    /// for why a try/catch around the native call was never enough.
    /// </summary>
    public static async Task<int> GetEffectiveBaselineMaxFpsAsync()
    {
        // Fast path: a known baseline needs no main-thread hop (plain advisory field read). Covers every headless
        // client (ticked, or after SetBaselineMaxFps) — return the un-throttled baseline even while idle-throttled.
        if (_baselineCaptured)
        {
            return _baselineMaxFps;
        }

        // THE LATCH, NOT THE TRY/CATCH, IS WHAT MAKES THE NEXT LINE SAFE — the same correction already written out
        // at CouchCoopCacheRoot's ResolveGameDataDir, for the same reason, because the comment this replaced made
        // exactly the promise that one warns against. `GameDeferred.Post(...)` is a GodotSharp native
        // call. The catch below only covers a process where GodotSharp fails to LOAD; in one that has the DLL on
        // its probing path but no engine behind it — which every C# test runner here is, because they copy
        // GodotSharp.dll — the managed call BINDS, JITS AND THEN SEGFAULTS, uncatchably. Measured: a bare
        // CouchCoopBrowserServer exits 139 on its first `/ws`, because CreateSessionEnvelope calls this on the
        // accept path (dump: signal 11 on the accept thread, this frame on top).
        //
        // The old comment's claim — "in a unit test the deferred call can't run, so it resolves immediately …
        // nothing breaks" — described the THROW path, which is not the path a test takes. Nothing broke only for
        // as long as every suite that reached here happened to have latched `_baselineCaptured` above first.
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
