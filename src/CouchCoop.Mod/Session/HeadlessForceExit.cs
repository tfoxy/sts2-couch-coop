using System.Runtime.InteropServices;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Terminate THIS headless process for real, right now.
/// <para>
/// Seat SIGTERM starts the bounded exit sequence, but a Godot process that is mid-teardown — or wedged behind
/// a modal error popup, a blocked main loop, or a native FMOD/ENet thread — can outlive a polite request.
/// SIGKILL is the untrappable fallback. <see cref="Environment.Exit"/> is the managed fallback for
/// a failed p/invoke; it can still block on finalizers, which is exactly why it is second choice.
/// Windows uses TerminateProcess to avoid managed teardown during mod initialization.
/// </para>
/// <para>
/// Shared by the two paths that must guarantee a headless goes away: <see cref="HeadlessHostWatchdog"/> (the host
/// process vanished) and <see cref="HeadlessDisconnectExitSequence"/> (the game connection is permanently gone and
/// the direct process exit did not land in time).
/// </para>
/// </summary>
internal static class HeadlessForceExit
{
    private const int SIGKILL = 9;

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    /// <summary>Terminate this process natively, falling back to <see cref="Environment.Exit"/>. Never returns normally.</summary>
    public static void Now() => Exit(OperatingSystem.IsWindows(),
        () => HeadlessProcessExit.PlatformExit(HeadlessProcessExit.Route.WindowsTerminate),
        () => kill(Environment.ProcessId, SIGKILL), () => Environment.Exit(0));

    internal static void Exit(bool windows, Action terminateWindows, Action killPosix, Action managedExit)
    {
        try
        {
            if (windows) terminateWindows();
            else killPosix();
        }
        catch
        {
            // The native primitive is unavailable — fall through to the managed exit.
        }

        managedExit();
    }
}
