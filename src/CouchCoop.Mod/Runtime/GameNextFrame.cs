using System.Runtime.CompilerServices;
using CouchCoop.Mod.Session;
using Godot;

namespace CouchCoop.Mod.Runtime;

/// <summary>
/// Runs a piece of work on the game's next processed frame, on the game main thread.
/// </summary>
/// <remarks>
/// Reading the active screen synchronously inside a game callback (the screen-changed event, a lobby postfix) is unsafe:
/// it faults the process without a managed exception. Every roster read therefore waits for the next frame boundary,
/// exactly like the QR host panel's evaluation and the hosting tracker's. Posting is not a blocking marshal, so it is
/// safe to call while a mod lock is held. With no engine behind the process there is no frame to wait for, and the work
/// goes to the thread pool instead of being dropped.
/// </remarks>
internal static class GameNextFrame
{
    // Test seam for the frame-arming decision in a process without Godot.
    internal static Func<Action, bool>? ArmFrameOverride { get; set; }

    internal static void Schedule(Action work) => Schedule(work, null);

    /// <summary>
    /// Reports a detected drop via the thread pool. If host exit races an admitted dispatch, both callbacks can
    /// run in either order, so each must check whether it still owns the pending post.
    /// A synchronous exception posting to the dispatcher propagates to the caller.
    /// </summary>
    internal static void Schedule(Action work, Action? onDropped)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (CouchCoopMod.HostExiting)
        {
            if (onDropped is not null) QueueDrop(onDropped);
            return;
        }
        if (!CouchCoopMod.EngineAvailable)
        {
            Queue(work);
            return;
        }

        var posted = GameMainThread.InvokeAsync(() => Task.FromResult(AfterNextFrame(work)));
        if (onDropped is null)
        {
            _ = posted.ContinueWith(
                task => CouchCoopLog.Stderr($"next-frame scheduling failed: {task.Exception?.GetBaseException().Message}"),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            return;
        }

        _ = posted.ContinueWith(
            static (task, state) =>
            {
                if (task.Status == TaskStatus.RanToCompletion && task.Result) return;
                QueueDrop((Action)state!);
                if (task.IsFaulted)
                {
                    try { CouchCoopLog.Stderr($"next-frame scheduling failed: {task.Exception?.GetBaseException().Message}"); }
                    catch { }
                }
            },
            onDropped,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void Queue(Action callback)
        => ThreadPool.QueueUserWorkItem(static state => ((Action)state!).Invoke(), callback);

    private static void QueueDrop(Action callback)
        => ThreadPool.QueueUserWorkItem(static state =>
        {
            try { ((Action)state!).Invoke(); }
            catch (Exception exception)
            {
                try { CouchCoopLog.Stderr($"next-frame drop callback failed: {exception.Message}"); }
                catch { }
            }
        }, callback);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool AfterNextFrame(Action work)
    {
        if (ArmFrameOverride is { } armFrame) return armFrame(work);
        if (Engine.GetMainLoop() is SceneTree { Root: { } root } && GodotObject.IsInstanceValid(root))
        {
            // Once armed, shutdown can destroy the tree before the timer fires or suppress work when it fires
            // after host exit. Neither case reports a drop.
            return GameDeferred.TryDelay(root.GetTree(), 0, work, out _);
        }

        try { work(); }
        catch (Exception exception)
        {
            try { CouchCoopLog.Stderr($"next-frame work failed: {exception.Message}"); }
            catch { }
        }
        return true;
    }
}
