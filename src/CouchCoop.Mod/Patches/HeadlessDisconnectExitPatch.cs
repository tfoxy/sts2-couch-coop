using System.Reflection;
using CouchCoop.Mod.Session;
using CouchCoop.MirrorProtocol.Envelopes;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Runs;

namespace CouchCoop.Mod.Patches;

/// <summary>
/// Makes a HEADLESS co-op instance EXIT when its connection to the host game is permanently gone, instead of
/// parking forever behind STS2's network-error / "report a bug" modal.
///
/// <para>THE DEFECT.</para>
/// A headless instance is a real ENet client of the host's game, but it has no human and no retry: the client
/// flow answers a lost host with a network-error dialog (<see cref="NErrorPopup"/>), which on a normal client is
/// something the player dismisses. On a headless there is nobody to dismiss it, so the instance sat at a main
/// menu behind an invisible modal *forever* — burning a CPU core, holding its seat's slot, and streaming that
/// dead menu to whatever browser was attached. The host's own bookkeeping never noticed either, because the
/// process was still very much alive (see <see cref="MirrorSeatDirectory"/>: process liveness is what drives a
/// seat offline).
///
/// <para>THE FIX, IN TWO PATCHES (headless only — installed from <c>CouchCoopMod.Init</c> under
/// <c>IsHeadlessClient</c>, so a real player's game keeps every dialog it has today).</para>
/// <list type="bullet">
///   <item><description>
///   PREFIX on <c>NErrorPopup.Create(NetErrorInfo)</c> → return null, skipping the original. Every caller already
///   null-checks the result (the game itself returns null in other situations), so suppression is a supported
///   shape rather than a hack. Overload care: three static <c>Create</c> siblings exist
///   (<c>NetErrorInfo</c>, <c>LocString/LocString/LocString?/bool</c>, <c>string/string/bool</c>) and only the
///   NETWORK one is patched — resolution is by parameter type, never by name.
///   </description></item>
///   <item><description>
///   POSTFIX on <c>NetClientGameService.OnDisconnectedFromHost(ulong, NetErrorInfo)</c> → start the exit
///   sequence. That method only reports drops we were connected for, so it fires only on a POST-JOIN
///   disconnect — which for a headless is always permanent: it has no reconnect logic of its own, and mid-run
///   the host would refuse it anyway. Exiting hands the seat back cleanly, with a distinct terminal status for
///   completed runs so the viewer can wait for the next lobby.
///   </description></item>
/// </list>
///
/// <para>
/// RELATIONSHIP TO <see cref="HeadlessHostWatchdog"/>: that watchdog covers a different (narrower) case — the host
/// PROCESS is gone, which it detects by polling the host pid and answers with this same exit sequence. It cannot see a host that is
/// alive but has dropped us: returning to the main menu, abandoning the run, a checksum divergence, an ENet
/// timeout. Those are precisely the cases that left an instance parked behind the modal, and they are what this
/// patch answers. Where both apply (host killed) either may fire first; both end in the process exiting, and the
/// exit sequence is one-shot.
/// </para>
/// <para>
/// Null-guarded like the other patches: a game update that renames either target logs and skips (a reflection test
/// fails the build first) rather than throwing during mod init.
/// </para>
/// </summary>
internal static class HeadlessDisconnectExitPatch
{
    private static readonly object _sync = new();
    private static bool _applied;
    private static HeadlessDisconnectExitSequence? _sequence;

    /// <summary>
    /// The two Harmony targets, as (declaring type, method name, parameter types) — the exact tuples
    /// <see cref="AccessTools.Method(Type, string, Type[], Type[])"/> resolves. Shared with the reflection test so
    /// it asserts precisely what is patched, including the <c>Create</c> overload discrimination.
    /// </summary>
    internal static IReadOnlyList<(Type Type, string Name, Type[] Args)> Targets { get; } =
    [
        (typeof(NErrorPopup), nameof(NErrorPopup.Create), [typeof(NetErrorInfo)]),
        (typeof(NetClientGameService), nameof(NetClientGameService.OnDisconnectedFromHost), [typeof(ulong), typeof(NetErrorInfo)]),
    ];

    internal static void Apply()
    {
        lock (_sync)
        {
            if (_applied) return;
            _applied = true; // one-shot regardless of outcome — Init can run more than once

            _sequence ??= CreateSequence();
            var harmony = new Harmony("com.couchcoop.headless-disconnect-exit");

            PatchOne(
                harmony,
                typeof(NErrorPopup),
                nameof(NErrorPopup.Create),
                [typeof(NetErrorInfo)],
                prefix: nameof(PrefixSuppressNetworkErrorPopup));

            PatchOne(
                harmony,
                typeof(NetClientGameService),
                nameof(NetClientGameService.OnDisconnectedFromHost),
                [typeof(ulong), typeof(NetErrorInfo)],
                postfix: nameof(PostfixOnDisconnectedFromHost));
        }
    }

    internal static bool RequestExit(string reason)
    {
        CouchCoop.Mod.Connections.ConnectionInputAvailability.Stop();
        var sequence = Volatile.Read(ref _sequence);
        if (sequence is null)
        {
            return false;
        }

        _ = Task.Run(() => sequence.StartAsync(string.IsNullOrWhiteSpace(reason) ? "connection-ended" : reason));
        return true;
    }

    // Production wiring for the sequence: the last gasp goes out over THIS instance's own browser server (the
    // viewers attached to the headless), capture disarms beside the notify, then the seat leaves the process
    // without SceneTree.Quit(). The backstop is a SIGKILL. Kept here so the sequence stays game-free and testable.
    private static HeadlessDisconnectExitSequence CreateSequence() => new(
        notifyViewers: static (reason, cancellationToken) =>
            NotifyViewersAsync(reason, cancellationToken, CouchCoopMod.CloseBrowserConnectionsAsync),
        quit: HeadlessProcessExit.Now,
        disarm: RenderStreamCaptureQuit.DisarmDeferredAsync,
        // A reason that arrives after the shutdown has started still has somewhere to go: one terminal status to
        // the HOST, which is the only surface that outlives this process. Without it the refinement would be a
        // log line in a file nobody reads, in a seat that is about to disappear.
        refineReason: ReportRefinedReason);

    internal static async Task NotifyViewersAsync(
        string reason,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, Task> closeViewers)
    {
        // Reserve time for the viewer envelope even if the seat's control POST is still in flight.
        using var flushDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        flushDeadline.CancelAfter(HeadlessDisconnectExitSequence.NotifyTimeout / 2);
        try
        {
            await HeadlessConnectionReporter.FlushForExitAsync(flushDeadline.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            CouchCoopLog.Stderr($"headless disconnect-exit status flush failed: {exception.GetType().Name}: {exception.Message}");
        }
        await closeViewers(ReloadReason(reason), cancellationToken).ConfigureAwait(false);
    }

    internal static string ReloadReason(string reason)
        => reason == HeadlessDisconnectReason.RunFinishedCode || HeadlessConnectionReporter.RunFinished
            ? BrowserServerReloadReasons.RunFinished
            : BrowserServerReloadReasons.HeadlessHostDisconnected;

    /// <summary>
    /// Send the refined disconnect reason to the host as this seat's terminal status, best-effort and bounded.
    /// </summary>
    /// <remarks>
    /// The exit sequence awaits this report under its notify bound if it starts before the quit step;
    /// a later report is best-effort. The force-exit backstop stays armed throughout. The
    /// host treats a specific seat code as a refinement of the generic one it has already recorded (see
    /// <c>HeadlessClientManager.SetTerminalFailure</c>), so a late arrival still corrects the panel and a lost
    /// one leaves it exactly as it was.
    /// </remarks>
    private static async Task ReportRefinedReason(string reason)
    {
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (reason == HeadlessDisconnectReason.RunFinishedCode)
            {
                cancel.CancelAfter(HeadlessDisconnectExitSequence.NotifyTimeout / 2);
                await HeadlessConnectionReporter.FlushForExitAsync(cancel.Token).ConfigureAwait(false);
                return;
            }
            await HeadlessConnectionReporter.ReportTerminalFailureAsync(
                reason,
                "The host refused this player's game after the connection had already been reported lost, "
                + "so this is the specific reason behind that generic drop.",
                cancel.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            HeadlessLog.Write(
                $"reporting the refined disconnect reason failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private static void PatchOne(
        Harmony harmony,
        Type type,
        string name,
        Type[] args,
        string? prefix = null,
        string? postfix = null)
    {
        var label = $"{type.Name}.{name}({string.Join(", ", Array.ConvertAll(args, a => a.Name))})";
        var target = AccessTools.Method(type, name, args);
        if (target is null)
        {
            CouchCoopLog.Stderr(
                $"HeadlessDisconnectExitPatch: {label} not found — headless clean-exit on disconnect is DISABLED.");
            return;
        }

        try
        {
            harmony.Patch(
                target,
                prefix: prefix is null ? null : new HarmonyMethod(Handler(prefix)),
                postfix: postfix is null ? null : new HarmonyMethod(Handler(postfix)) { priority = Priority.First });
        }
        catch (Exception exception)
        {
            // Seat-side and after the fact: the seat still joins, it just cannot exit cleanly when the host
            // goes. Recorded and logged; no row (the seat's registry is not the host's panel).
            CouchCoopPatchDiagnostics.PatchFailed(
                nameof(HeadlessDisconnectExitPatch),
                $"Harmony patch of {label} failed ({exception.GetType().Name}: {exception.Message}).",
                costsCoop: false);
        }
    }

    private static MethodInfo Handler(string name)
        => typeof(HeadlessDisconnectExitPatch).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!;

    // Harmony prefix: skip the original and hand back null — the shape every caller already handles.
    private static bool PrefixSuppressNetworkErrorPopup(ref NErrorPopup? __result)
    {
        __result = null;
        return false;
    }

    // Harmony postfix: the host connection is gone for good. Fire-and-forget so the game's net update path is
    // never blocked by the last-gasp send; the sequence is one-shot, so repeat notifications are free.
    private static void PostfixOnDisconnectedFromHost(NetErrorInfo info)
        => RequestExit(ClassifyAndStamp(info));

    internal static string ClassifyAndStamp(NetErrorInfo info)
    {
#if STS2_API_V113
        return ClassifyAndStamp(info, RunManager.Instance.HasRunEnded);
#else
        return ClassifyAndStamp(info, hasRunEnded: false);
#endif
    }

    /// <summary>
    /// Turn the game's rendered disconnect info into the reason the exit sequence records — a known connection
    /// issue CODE where we recognise one, the rendering itself otherwise.
    /// </summary>
    /// <remarks>
    /// This used to be a bare <c>info.ToString()</c>, which is why the one refusal a player can act on arrived as
    /// free text and left with the process. Classifying it here is what lets the sequence tell a reason that says
    /// something from one that only says the socket closed — see <see cref="HeadlessDisconnectReason"/>.
    /// </remarks>
    internal static string ClassifyAndStamp(NetErrorInfo info, bool hasRunEnded)
    {
        if (hasRunEnded || IsGameOverDisconnect(info))
        {
            // Stamp the terminal status before the runtime's disconnect observer can queue its native report.
            HeadlessConnectionReporter.MarkRunFinished();
            return HeadlessDisconnectReason.RunFinishedCode;
        }

        try
        {
            return HeadlessDisconnectReason.Classify(info.ToString());
        }
        catch
        {
            return "unknown";
        }
    }

    private static bool IsGameOverDisconnect(NetErrorInfo info)
    {
        try
        {
            return info.GetReason() == NetError.QuitGameOver;
        }
        catch
        {
            // The typed conversion may fail. Preserve the existing textual classification of such errors.
            return false;
        }
    }
}
