using CouchCoop.Mod.Runtime;
using Godot;
using System;
using System.Threading.Tasks;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Startup attach for headless services whose Init runs before the game has a SceneTree: wait on a background task
/// until the root exists, then hand the attach to the game main thread, where creating nodes and touching the tree
/// is safe.
/// </summary>
internal static class SceneTreeInstall
{
    private const int MaxAttempts = 120;
    private const int RetryDelayMs = 250;

    /// <param name="logLabel">Prefix of the attempt-failed and gave-up log lines, e.g. <c>[fmod] install</c>.</param>
    /// <param name="attachOnMainThread">Runs on the main thread with the root seen by the background check.</param>
    internal static void Start(string logLabel, Action<Node> attachOnMainThread)
        => Start(logLabel, (_, root) => attachOnMainThread(root));

    /// <param name="attachOnMainThread">Runs on the main thread with the tree and root seen by the background
    /// check.</param>
    internal static void Start(string logLabel, Action<SceneTree, Node> attachOnMainThread)
        => _ = Task.Run(() => WaitAndAttachAsync(logLabel, attachOnMainThread));

    private static async Task WaitAndAttachAsync(string logLabel, Action<SceneTree, Node> attachOnMainThread)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            try
            {
                if (Engine.GetMainLoop() is SceneTree { Root: { } root } tree && GodotObject.IsInstanceValid(root))
                {
                    GameDeferred.Post(() => attachOnMainThread(tree, root));
                    return;
                }
            }
            catch (Exception exception)
            {
                CouchCoopLog.Stderr(
                    $"{logLabel} attempt failed: {exception.GetType().Name}: {exception.Message}");
            }

            await Task.Delay(RetryDelayMs).ConfigureAwait(false);
        }

        CouchCoopLog.Stderr($"{logLabel} gave up (SceneTree never became ready)");
    }
}
