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

    /// <summary>Survey visibility and current-screen status in the same order as <paramref name="screens"/>.</summary>
    /// <remarks>
    /// Resolve the current screen once so an unavailable answer can trigger fallback.
    /// Call at a frame boundary because screen-transition callbacks can expose incomplete state.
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
        // Prune and check occupancy first so a failed screen read cannot prevent parking an empty scan.
        var ids = Screens.Live();
        if (ids.Count == 0)
        {
            // An empty registry ends the current presentation and re-arms the transport alert.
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
            // Invalidate the cached facts and remove hidden panels. Visible panels keep their open dialogs.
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

        var snapshot = CouchCoopMod.HostUiSnapshot;
        var gateFacts = ResolveGateFacts(screens, facts, currentScreenKnown);
        // Keep the QR entry reachable so the dialog can explain a listener failure.
        var solo = CouchCoopLobbyHostGate.IsSoloLobby(gateFacts);
        var shouldShow = CouchCoopLobbyHostGate.IsHostLobby(gateFacts) || solo;
        var evaluation = CouchCoopLobbyHostGate.Classify(gateFacts);
        // Report discovery demand on each multiplayer host lobby evaluation.
        // Discovery starts only after the browser listener binds.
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

                // Preserve the panel and any open dialog while this lobby is covered.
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
                // Isolate stale screens so their siblings can still be evaluated this tick.
                CouchCoopLog.Stderr(
                    $"qr host panel screen scan failed: {exception.GetType().Name}: {exception.Message}");
            }
        }

        SetSoloEntryPresented(solo && mounted is not null);
        DecideHostTransportAlert(solo ? null : mounted);
        return true;
    }

    /// <summary>Reuse cached typed gate facts while the same lobby is current and its facts are fresh.</summary>
    /// <remarks>Read on every eligible evaluation when screen context is unavailable.</remarks>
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

    internal static bool AlertPending() => _alertState is { Mounted: true, ShownThisMount: false };

    internal static void ContinueAlert(CouchCoopText drawn)
        => _alertState = HostTransportAlert.Continue(_alertState, drawn, CouchCoopHostUiNotices.HostTransportNote);

    /// <summary>Show the transport alert once per host lobby mount.</summary>
    /// <param name="mounted">The visible host panel, or <see langword="null"/> to re-arm the alert.</param>
    /// <remarks>Skip this update while a modal covers the lobby so its dismissal leaves the alert latched.</remarks>
    private static void DecideHostTransportAlert(CouchCoopQrHostPanel? mounted)
    {
        // Re-arm if the panel was freed before it could show the alert.
        if (mounted is not null && !GodotObject.IsInstanceValid(mounted))
        {
            mounted = null;
        }

        var notice = CouchCoopHostUiNotices.HostTransportNote;
        var decision = HostTransportAlert.Decide(
            _alertState,
            mounted is not null,
            notice?.Resolve(), mounted?.SharedDialogOpen == true);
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
