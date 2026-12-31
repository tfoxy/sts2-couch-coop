using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Localization;
using CouchCoop.Mod.Session;
using Godot;

namespace CouchCoop.Mod.HostUi.Shared;

/// <summary>The existing host operations, with the engine and stores behind a testable command boundary.</summary>
internal sealed record HostDialogCommandTarget(
    Func<IDisposable> OpenGuard, Action WarmCapture, Action<QrSelectionMemory> SaveSelection,
    Action RequestSecureOrigin, Action OpenHttpsSetup, Func<string, bool> Copy,
    Func<ConnectionRegistrySnapshot> ReadConnections, Func<Guid, string?> ReadReport,
    Func<Guid, bool> Dismiss, Func<Guid, string, bool> FixFirewall,
    Func<CouchPlayMode, bool> SetCouchPlay, ISeatModSelectionSource ModSelection,
    Action PrepareTextures, Action CancelTextures, Action ContinueNotice);

/// <summary>One opening's commands. The mount supplies the snapshot and schedules the acknowledged sections.</summary>
internal sealed class HostDialogCommands(HostDialogCommandTarget target, Action<bool> copied,
    Action<IReadOnlyList<string>> refresh) : IDisposable
{
    private IDisposable? _guard;
    private HostDialogState? _lastModState;
    private readonly HashSet<string> _pressedMods = new(SeatModSelectionPlan.IdComparer);
    internal SeatModPress? PendingMods { get; private set; }
    internal CouchCoopText? ModNote { get; private set; }

    internal static HostDialogCommandTarget ForHost(HeadlessClientManager? seats, Action openHttpsSetup, Action continueNotice)
        => new(HostOnlyInputGuard.OpenModal, RenderStreamSelf.CouchUsed, CouchCoopQrSelectionPreference.Write,
            () => _ = Task.Run(CouchCoopMod.RequestSecureOrigin), openHttpsSetup,
            text => CouchCoopClipboard.TryCopy(text, DisplayServer.ClipboardSet, DisplayServer.ClipboardGet),
            ConnectionRegistry.Shared.Snapshot, ConnectionRegistry.Shared.BuildReport, ConnectionRegistry.Shared.Dismiss,
            HostReachabilityWatch.Shared.Firewall.TryFix, CouchPlayModeStore.TrySet, SeatModSelectionService.Shared,
            () =>
            {
                if (seats?.PhoneTexturePrepareRequest() is { } request) seats.StartPhoneTexturePreparation(request);
            },
            () => seats?.CancelPhoneTexturePreparation(), continueNotice);

    internal void Open()
    {
        if (_guard is not null) return;
        _guard = target.OpenGuard();
        target.WarmCapture();
    }

    public void Dispose()
    {
        _guard?.Dispose();
        _guard = null;
        ClearModSelection();
    }

    internal void ClearModSelection()
    {
        PendingMods = null;
        ModNote = null;
        _lastModState = null;
        _pressedMods.Clear();
    }

    internal string Report(string id, HostDialogState state)
        => CurrentProblem(id, state) is { } row ? target.ReadReport(row.Id) ?? "" : "";

    internal void Handle(string name, IReadOnlyDictionary<string, string> args, HostDialogState state, bool stale = false)
    {
        var id = args.GetValueOrDefault("id", "");
        // Even a refused press must acknowledge a page that is waiting for the next snapshot.
        // The mount may coalesce these acknowledgments with source events in the next frame.
        IReadOnlyList<string> sections = name switch
        {
            "choose_network" or "choose_way" or "setup_way" => ["networks", "ways", "code"],
            "code_action" or "set_couch_play" => ["couch_play", "code", "notices"],
            "problem_action" or "dismiss" => ["players", "textures", "notices"],
            "prepare_textures" or "cancel_textures" => ["textures"],
            "toggle_mod" or "confirm_mods" or "cancel_mods" => ["mods", "textures"],
            "notice_action" => ["notices"],
            _ => [],
        };
        try
        {
            // A solo transition can precede the next draw. Refuse old actions but still answer the page.
            if (stale && name is not ("opened" or "closed"))
            {
                if (name is "copy" or "copy_report") copied(false);
                return;
            }
            switch (name)
            {
                case "opened": Open(); break;
                case "closed": Dispose(); break;
                case "choose_network":
                    if (state.Snapshot.Selection.ChooseNetwork(id)) SelectionChanged(state);
                    break;
                case "choose_way":
                    if (state.Snapshot.Selection.ChooseMethod(id)) SelectionChanged(state, explicitMethod: true);
                    break;
                case "setup_way":
                    if (id == "direct-https" && state.Snapshot.Selection.ChooseMethod(id)) SelectionChanged(state, explicitMethod: true);
                    break;
                case "code_action":
                    if (id == HostDialogState.EnableCouchPlay && CouchPlayPanelModel.ShowsEnable(state.Snapshot.Solo, state.Snapshot.CouchPlay))
                        target.SetCouchPlay(CouchPlayPanelModel.EnableMode);
                    else if (id == HostDialogState.SetupHttps && state.Snapshot.Selection.Url is null
                        && !CouchPlayPanelModel.ShowsEnable(state.Snapshot.Solo, state.Snapshot.CouchPlay)
                        && state.Snapshot.Selection.Selected is { Kind: QrHostOptionKind.DirectIpSecure, Selectable: true })
                        target.OpenHttpsSetup();
                    break;
                case "copy":
                    Copy(args.GetValueOrDefault("text", ""));
                    break;
                case "copy_report":
                    CopyReport(id, state);
                    break;
                case "problem_action":
                    Fix(id, args.GetValueOrDefault("action", ""), state);
                    break;
                case "dismiss":
                    if (CurrentProblem(id, state) is { } row) target.Dismiss(row.Id);
                    break;
                case "prepare_textures":
                    if (state.Snapshot.Textures is { Available: true, Active: null }) target.PrepareTextures();
                    break;
                case "cancel_textures":
                    if (state.Snapshot.Textures.Active is { Cancelling: false }) target.CancelTextures();
                    break;
                case "toggle_mod":
                    if (!state.Snapshot.Solo) ToggleMod(id, state);
                    break;
                case "confirm_mods":
                    if (!state.Snapshot.Solo) ConfirmMods();
                    break;
                case "cancel_mods":
                    PendingMods = null;
                    ModNote = null;
                    break;
                case "set_couch_play":
                    if (state.Snapshot.Solo && CouchPlayPanelModel.Choose(id) is { } mode) target.SetCouchPlay(mode);
                    break;
                case "notice_action":
                    if (id == HostDialogState.TransportNotice && args.GetValueOrDefault("action") == HostDialogState.Continue
                        && state.Snapshot.TransportAlert && !state.Snapshot.Solo) target.ContinueNotice();
                    break;
            }
        }
        finally
        {
            if (sections.Count > 0) refresh(sections);
        }
    }

    private void SelectionChanged(HostDialogState state, bool explicitMethod = false)
    {
        var selection = state.Snapshot.Selection;
        target.SaveSelection(selection.Memory);
        if (QrMethodPresentation.OpensSetup(selection.Selected, explicitMethod)) target.OpenHttpsSetup();
        if (selection.Selected is { Kind: QrHostOptionKind.Secure, Enabled: false, Selectable: true }) target.RequestSecureOrigin();
    }

    private ConnectionStatusRow? CurrentProblem(string id, HostDialogState state)
    {
        if (!state.ProblemRows.ContainsKey(id)) return null;
        // A waiting problem can move from the live client to its retained issue row. Never apply an
        // old command to a different issue on the same client.
        return target.ReadConnections().Rows.FirstOrDefault(row => row.Issue is not null && !row.Dismissed
            && HostDialogState.ProblemId(row) == id);
    }

    private void Fix(string id, string action, HostDialogState state)
    {
        if (state.ProblemRows.GetValueOrDefault(id)?.Issue is not { Firewall: { CanFix: true } drawn } issue
            || issue.Outcome is ConnectionIssueOutcome.Recovered or ConnectionIssueOutcome.Ended
            || action != HostDialogState.FirewallActionId(drawn)) return;
        if (CurrentProblem(id, state) is { Issue: { Firewall: { CanFix: true } current } live } row
            && live.Outcome is not (ConnectionIssueOutcome.Recovered or ConnectionIssueOutcome.Ended)
            && current.Verdict == drawn.Verdict)
            target.FixFirewall(row.Id, drawn.Verdict);
    }

    private void Copy(string text)
    {
        var ok = false;
        try { ok = text.Length > 0 && target.Copy(text); }
        finally { copied(ok); }
    }

    private void CopyReport(string id, HostDialogState state)
    {
        var ok = false;
        try
        {
            var report = Report(id, state);
            ok = report.Length > 0 && target.Copy(report);
        }
        finally { copied(ok); }
    }

    private void ToggleMod(string id, HostDialogState state)
    {
        // A switch follows the next update. Ignore duplicate presses on the same drawn state until
        // the page has received its acknowledgment, including when the write was refused.
        if (!ReferenceEquals(_lastModState, state))
        {
            _lastModState = state;
            _pressedMods.Clear();
        }
        if (!_pressedMods.Add(id) || PendingMods is not null) return;
        var inventory = target.ModSelection.ReadInventory();
        var chosen = target.ModSelection.ReadExplicitlyDisabled();
        if (inventory.Any(mod => SeatModSelectionPlan.IdComparer.Equals(mod.Id, id) && mod.AffectsGameplay)) return;
        ApplyModPress(SeatModPanelModel.Press(inventory, chosen, id));
    }

    private void ConfirmMods()
    {
        if (PendingMods is not { } pending) return;
        var inventory = target.ModSelection.ReadInventory();
        var chosen = target.ModSelection.ReadExplicitlyDisabled();
        PendingMods = null;
        if (inventory.Any(mod => SeatModSelectionPlan.IdComparer.Equals(mod.Id, pending.Id) && mod.AffectsGameplay)) return;
        ApplyModPress(SeatModPanelModel.Confirm(inventory, chosen, pending.Id));
    }

    private void ApplyModPress(SeatModPress press)
    {
        PendingMods = press.Kind == SeatModPressKind.ConfirmTurnOff ? press : null;
        ModNote = PendingMods is null ? press.Detail : null;
        if (press.Next is { } next) target.ModSelection.WriteExplicitlyDisabled([.. next]);
    }
}
