using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Localization;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using Godot;
using System;

namespace CouchCoop.Mod.HostUi;

public static partial class CouchCoopQrHostPanelController
{
    /// <summary>The nodes behind a set of registered ids, skipping any that went stale in between.</summary>
    private static List<Node> ResolveScreens(IReadOnlyList<ulong> ids)
    {
        var screens = new List<Node>(ids.Count);
        foreach (var id in ids)
        {
            if (GodotObject.InstanceFromId(id) is Node node && GodotObject.IsInstanceValid(node))
            {
                screens.Add(node);
            }
        }

        return screens;
    }

    /// <summary>
    /// Read the two engine facts the gate needs, per screen, plus whether the current-screen seam could answer
    /// at all. The returned list is index-aligned with <paramref name="screens"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>Sts2ScreenContext.Current</c> is resolved ONCE per evaluation and compared by reference — which is
    /// exactly what <c>Sts2ScreenContext.IsCurrent</c> does per call — because the evaluation also has to
    /// distinguish "this screen is not the current one" from "the seam cannot tell me what the current one is".
    /// Only the first is a reason to skip work; the second is the fallback, and asking per screen would throw
    /// that distinction away.
    /// </para>
    /// <para>
    /// CALLERS MUST BE AT A FRAME BOUNDARY — i.e. inside the <see cref="ScheduleScan"/> timer callback, which
    /// is the only caller. Resolving the current screen from within a game callback (a <c>_Ready</c> postfix,
    /// the active-screen event) reads <c>ActiveScreenContext</c> mid-transition and faults; the <c>catch</c>
    /// below does not help, because this runtime cannot turn that fault into a managed exception. See
    /// <see cref="WakeEvaluation"/> for the full account.
    /// </para>
    /// </remarks>
    private static List<LobbyScreenFacts> Survey(List<Node> screens, out bool currentScreenKnown)
    {
        object? current = null;
        try
        {
            using var permit = ZeroClientGuard.Permit(ZeroClientAllowances.QrHostPanel);
            current = GameScreenContext.GetCurrent();
        }
        catch
        {
            // Documented as total, but a null answer is the safe reading either way: it opens the fallback.
        }

        currentScreenKnown = _screenContextSubscribed && current is not null;

        var facts = new List<LobbyScreenFacts>(screens.Count);
        foreach (var screen in screens)
        {
            facts.Add(new LobbyScreenFacts(
                screen.GetInstanceId(),
                IsVisibleInTree(screen),
                ReferenceEquals(screen, current)));
        }

        return facts;
    }

    /// <summary>One evaluation. Returns whether the bounded tick chain should keep running.</summary>
    private static bool Evaluate()
    {
        // FIRST, and infallible: prune freed screens and take the occupancy answer before any Godot call
        // that could throw, so "should I keep ticking?" is never decided by a transient fault.
        var ids = Screens.Live();
        if (ids.Count == 0)
        {
            // No lobby in the tree at all is an unmount as far as the alert is concerned, and this is the
            // early return the rest of the evaluation takes on the main menu and mid-run — so the latch has
            // to be re-armed HERE, not only below.
            SetSoloEntryPresented(false);
            GateFactsCache.Invalidate();
            DecideHostTransportAlert(null);
            return false;
        }

        var screens = ResolveScreens(ids);
        var facts = Survey(screens, out var currentScreenKnown);
        var plan = LobbyEvaluationPlanner.Decide(facts, currentScreenKnown);

        if (!plan.PullState)
        {
            // Nothing is both visible and current, so there is no lobby whose gate facts could be decided; what
            // was remembered describes a lobby the player is no longer on, and the next one reads afresh. Hidden
            // screens still give up their panels: removal is keyed on VISIBILITY, exactly as before, so a lobby
            // parked visible under a modal keeps its panel (and with it CouchCoop's own open dialog, which is that
            // panel's child).
            GateFactsCache.Invalidate();
            for (var index = 0; index < screens.Count; index++)
            {
                if (facts[index].Visible)
                {
                    continue;
                }

                var screen = screens[index];
                if (CheckpointKind(screen) is { } kind)
                {
                    Checkpoints.EndVisibleEpoch(screen.GetInstanceId(), kind);
                }
                RemoveFrom(screen);
            }

            if (plan.Alert == LobbyAlertUpdate.Rearm)
            {
                SetSoloEntryPresented(false);
                DecideHostTransportAlert(null);
            }

            return plan.KeepTicking;
        }

        // A lobby screen is the screen the player is on. The gate facts come from the last push (see the class
        // remarks): read now if something pushed since, otherwise the remembered answer. A heartbeat tick with
        // nothing pushed reads nothing from the game here.
        var snapshot = CouchCoopMod.HostUiSnapshot;
        var gateFacts = ResolveGateFacts(screens, facts, currentScreenKnown);
        // Keep the QR entry point reachable when the browser listener failed. The dialog's empty state
        // names that failure; hiding the only host-facing explanation stranded controller users in the lobby.
        var solo = CouchCoopLobbyHostGate.IsSoloLobby(gateFacts);
        var shouldShow = CouchCoopLobbyHostGate.IsHostLobby(gateFacts) || solo;
        var evaluation = CouchCoopLobbyHostGate.Classify(gateFacts);
        // A host lobby is on screen: arm the LAN/WAN services that no longer start at mod init. Raised on
        // IsHostLobby (not ShouldShow) so a host whose listener failed to bind still gets them — and never
        // on a singleplayer lobby, which is the whole point of gating here rather than at the mount patch.
        // The subscriber is idempotent and self-latching, so re-raising it every tick is harmless; keeping
        // the raise unconditional means there is no "already armed?" flag here to fall out of sync.
        if (CouchCoopLobbyHostGate.IsHostLobby(gateFacts))
        {
            try
            {
                HostLobbyPresented?.Invoke();
            }
            catch (Exception exception)
            {
                CouchCoopLog.Stderr(
                    $"host lobby arm failed: {exception.GetType().Name}: {exception.Message}");
            }
        }

        bool refresh;
        lock (Gate)
        {
            refresh = _refreshRequested;
            _refreshRequested = false;
        }

        CouchCoopQrHostPanel? mounted = null;
        for (var index = 0; index < screens.Count; index++)
        {
            var screen = screens[index];
            try
            {
                // Index-aligned with `screens` by construction: Survey emits one fact per screen, in order.
                var screenFacts = facts[index];

                // A lobby parked visible UNDERNEATH the current screen is left entirely alone — panel
                // included. See LobbyEvaluationPlanner.IsParkedUnderAnotherScreen for why removal must not
                // follow "not current".
                if (LobbyEvaluationPlanner.IsParkedUnderAnotherScreen(screenFacts, currentScreenKnown))
                {
                    continue;
                }

                if (screenFacts.Visible && CheckpointKind(screen) is { } kind)
                {
                    Checkpoints.VisibleHostLobbyEvaluated(screen.GetInstanceId(), kind, evaluation);
                }

                // Unconditional: `mounted ??= ScanScreen(...)` would short-circuit and skip installing on a
                // second visible lobby screen. Only the FIRST panel is remembered, as the alert's host.
                var panel = ScanScreen(screen, snapshot, shouldShow, solo, refresh, screenFacts.Visible);
                mounted ??= panel;
            }
            catch (Exception exception)
            {
                // PER SCREEN, deliberately. One stale node used to throw out of the whole tick, and since
                // the next tick walks the same tree it threw again — for the rest of the process, with both
                // panels gone and surviving main-menu round trips. Isolating a screen keeps its siblings
                // working and lets the next tick re-install once the stale node has actually gone.
                CouchCoopLog.Stderr(
                    $"qr host panel screen scan failed: {exception.GetType().Name}: {exception.Message}");
            }
        }

        SetSoloEntryPresented(solo && mounted is not null);
        DecideHostTransportAlert(solo ? null : mounted);
        return true;
    }

    /// <summary>
    /// The gate facts for the lobby screen this evaluation is about: remembered, or read through
    /// <see cref="CouchCoopGameFacts"/> when something pushed since the last read.
    /// </summary>
    /// <remarks>
    /// The screen handed to the reader is the one <see cref="Survey"/> already found current, so the game's current
    /// screen is resolved once per evaluation and no second seam is consulted. When the current-screen seam could not
    /// answer (<paramref name="currentScreenKnown"/> false: the existing safety valve) there is no push to mark, so the
    /// facts are read on every evaluation exactly as that valve always pulled — with the typed reader in place of
    /// the old state snapshot.
    /// </remarks>
    private static GateFacts? ResolveGateFacts(
        List<Node> screens,
        List<LobbyScreenFacts> facts,
        bool currentScreenKnown)
    {
        var index = LobbyEvaluationPlanner.GateScreenIndex(facts, currentScreenKnown);
        var gateScreen = index >= 0 ? screens[index] : null;
        var screenId = gateScreen is not null ? gateScreen.GetInstanceId() : 0UL;
        return GateFactsCache.Resolve(
            screenId,
            alwaysRead: !currentScreenKnown,
            read: () =>
            {
                // A lobby screen is on screen and current: that host player is the demand (named allowance).
                using var permit = ZeroClientGuard.Permit(ZeroClientAllowances.LobbyGateFacts);
                return CouchCoopGameFacts.ReadGates(gateScreen);
            });
    }

    /// <summary>
    /// One screen's half of <see cref="Evaluate"/>, isolated so a stale node cannot poison the whole
    /// evaluation.
    /// </summary>
    /// <param name="visible">
    /// This screen's <c>IsVisibleInTree</c>, as surveyed for the gate. Passed rather than re-read so the panel
    /// decision and the gate decision cannot disagree about what was on screen this evaluation.
    /// </param>
    /// <returns>The QR panel mounted on this screen, or <see langword="null"/> if none is usable yet.</returns>
    private static CouchCoopQrHostPanel? ScanScreen(
        Node screen,
        CouchCoopHostUiSnapshot snapshot,
        bool shouldShow,
        bool solo,
        bool refresh,
        bool visible)
    {
        if (!GodotObject.IsInstanceValid(screen))
        {
            return null;
        }

        CouchCoopQrHostPanel? mounted = null;

        // Isolate installation so a transient node failure cannot stop later refreshes.
        try
        {
            if (!visible)
            {
                if (CheckpointKind(screen) is { } hiddenKind)
                {
                    Checkpoints.EndVisibleEpoch(screen.GetInstanceId(), hiddenKind);
                }
                RemoveFrom(screen);
            }
            else if (!shouldShow)
            {
                if (CheckpointKind(screen) is { } nonHostKind)
                {
                    Checkpoints.EndPanelInstallEpoch(screen.GetInstanceId(), nonHostKind);
                }
                RemoveFrom(screen);
            }
            else
            {
                mounted = EnsurePanel(screen, snapshot, refresh, solo);
            }
        }
        catch (Exception exception)
        {
            CouchCoopLog.Stderr(
                $"qr host panel step failed: {exception.GetType().Name}: {exception.Message}");
        }

        return mounted;
    }

    /// <summary>
    /// Runs the once-per-mount latch and pops the alert on the evaluation it says to.
    /// </summary>
    /// <param name="mounted">
    /// The visible host-lobby panel, or <see langword="null"/> for "no host lobby on screen" — which
    /// re-arms the latch, so backing out to the menu and coming back shows the alert again.
    /// </param>
    /// <remarks>
    /// NOT called at all when a lobby is visible but not current (<see cref="LobbyAlertUpdate.Hold"/>): a modal
    /// opening over the lobby is not an unmount, and passing null there would re-arm the latch and pop the alert
    /// again every time the player closed a dialog.
    /// </remarks>
    private static void DecideHostTransportAlert(CouchCoopQrHostPanel? mounted)
    {
        // A panel that went stale between install and here is NOT a mount: treating it as one would both
        // throw on ShowHostTransportAlert and burn the once-per-mount latch on an alert nobody saw.
        if (mounted is not null && !GodotObject.IsInstanceValid(mounted))
        {
            mounted = null;
        }

        var notice = CouchCoopHostUiNotices.HostTransportNote;
        var decision = HostTransportAlert.Decide(
            _alertState,
            mounted is not null,
            notice);
        _alertState = decision.Next;

        if (!decision.Open || mounted is null)
        {
            return;
        }

        if (notice is { } localizedNotice)
        {
            mounted.ShowHostTransportAlert(localizedNotice);
        }
        CouchCoopLog.Stderr($"host transport alert shown note={notice?.ResolveForLanguage(CouchCoopLocalization.EnglishLanguage)}");
    }
}
