using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.HostUi.Shared;
using CouchCoop.Mod.Localization;
using CouchCoop.Mod.Session;
using static HostDialogStateTests;

internal static class HostDialogCommandsTests
{
    private static int _checks;

    internal static void Run()
    {
        _checks = 0;
        LifetimeAndSelection();
        ClipboardAndProblems();
        SoloTransition();
        TexturesAndCouchPlay();
        Mods();
        Notices();
        Console.WriteLine($"shared host commands: {_checks} checks passed");
    }

    private static void LifetimeAndSelection()
    {
        using var host = new Host();
        host.Send("opened");
        host.Send("opened");
        Check(host.Guards == 1 && host.Warms == 1, "opening takes one guard and warms capture once");
        host.Send("choose_network", "ipv4|192.168.1.22");
        Check(host.Saved.Single() == host.Input.Selection.Memory && host.Input.Selection.Network!.Host == "192.168.1.22", "network choice saved");
        host.Acknowledged("networks", "ways", "code");
        host.Send("choose_way", "secure");
        Check(host.Saved.Last().Method == "secure" && host.SecureRequests == 1, "pending domain choice saved and requested");
        host.Send("choose_network", "ipv4|192.168.1.20");
        Check(host.SecureRequests == 2 && host.Saved.Last() == host.Input.Selection.Memory, "network switch requests pending domain again");
        host.Send("choose_network", "missing");
        Check(host.Saved.Count == 3, "unknown network does not save");
        host.Acknowledged("networks", "ways", "code");
        host.Send("choose_way", "direct-https");
        Check(host.SetupRequests == 1 && host.Saved.Last().Method == "direct-https", "explicit HTTPS selection opens guide");
        host.Send("setup_way", "direct-https");
        Check(host.SetupRequests == 2, "setup button opens guide");
        host.Send("code_action", HostDialogState.SetupHttps);
        Check(host.SetupRequests == 3, "code setup placeholder opens guide");
        host.Acknowledged("couch_play", "code", "notices");
        host.Send("choose_network", "mdns");
        Check(host.SetupRequests == 3, "network change never opens HTTPS guide");
        host.Send("choose_way", "web");
        host.Send("setup_way", "direct-https");
        host.Send("code_action", HostDialogState.SetupHttps);
        Check(host.SetupRequests == 3 && host.Saved.Count == 6, "unsupported method or setup cannot change selection or open guide");
        host.Input = Snapshot(Selection(new("direct-https", "192.168.1.20"), direct: new(14452, ["192.168.1.20"])));
        host.Send("code_action", HostDialogState.SetupHttps);
        Check(host.SetupRequests == 3, "ready code has no setup placeholder action");
        host.Send("setup_way", "direct-https");
        Check(host.SetupRequests == 4, "ready way still offers device setup");
        host.Send("closed");
        host.Send("closed");
        Check(host.Guards == 0 && host.Releases == 1, "closed releases the guard exactly once");
        host.Send("opened");
        host.Commands.Dispose();
        Check(host.Guards == 0 && host.Releases == 2, "disposal also releases guard");
    }

    private static void ClipboardAndProblems()
    {
        using var host = new Host();
        var waiting = Row(1, "Leo", ConnectionDeviceKind.Phone, ConnectionStage.LoadingView,
            Issue(ConnectionIssueOutcome.Waiting), issueId: Id(10));
        var blocked = Row(2, null, ConnectionDeviceKind.Unknown, ConnectionStage.Failed,
            Issue(ConnectionIssueOutcome.Failed, new("blocked"), "192.168.1.33"), live: false);
        host.Connections = new(1, [waiting, blocked]);
        var state = host.Draw();
        var waitingId = Id(10).ToString("D");
        var blockedId = Id(2).ToString("D");
        Check(host.Commands.Report(waitingId, state) == $"report {Id(1):D}", "live issue resolves to client report");
        host.Send("copy", text: "address", state: state);
        host.Send("copy_report", waitingId, state: state);
        host.CopySucceeds = false;
        host.Send("copy", text: "another address", state: state);
        host.Send("copy_report", blockedId, state: state);
        host.Send("copy_report", "missing", state: state);
        host.Send("copy", text: "", state: state);
        Check(host.Copies.SequenceEqual(new[] { "address", $"report {Id(1):D}", "another address", $"report {Id(2):D}" })
            && host.Copied.SequenceEqual(new[] { true, true, false, false, false, false }), "all copy replies are ordered, including failures and missing reports");
        host.Send("problem_action", blockedId, "allow:not_allowed", state: state);
        Check(host.Fixes.Count == 0, "action must match drawn firewall verdict");
        host.Connections = new(2, [waiting, blocked with { Issue = blocked.Issue! with { Firewall = new("not_allowed") } }]);
        host.Send("problem_action", blockedId, "allow:blocked", state: state);
        Check(host.Fixes.Count == 0, "stale firewall verdict refused");
        host.Acknowledged("players");
        host.Connections = new(3, [waiting, blocked with { Issue = blocked.Issue! with { Firewall = new("blocked", Busy: true) } }]);
        host.Send("problem_action", blockedId, "allow:blocked", state: state);
        Check(host.Fixes.Count == 0, "current busy action refused");
        host.Connections = new(4, [waiting, blocked]);
        host.Send("problem_action", blockedId, "allow:blocked", state: state);
        Check(host.Fixes.SequenceEqual(new[] { (Id(2), "blocked") }), "firewall gets row and drawn verdict");
        host.Connections = new(5, [waiting with { Attempt = waiting.Attempt! with { IssueId = Id(11) } }, blocked]);
        host.Send("dismiss", waitingId, state: state);
        Check(host.Dismissed.Count == 0 && host.Commands.Report(waitingId, state) == "", "new issue on same live client cannot receive stale dismiss or report");
        host.Connections = new(6, [Row(10, "Leo", ConnectionDeviceKind.Phone, issue: Issue(ConnectionIssueOutcome.Recovered), live: false), blocked]);
        Check(host.Commands.Report(waitingId, state) == $"report {Id(10):D}", "same issue resolves to archived report");
        host.Send("dismiss", waitingId, state: state);
        Check(host.Dismissed.SequenceEqual(new[] { Id(10) }), "same issue can be dismissed after archival");
        host.Acknowledged("players");
    }

    private static void SoloTransition()
    {
        using var host = new Host();
        var drawn = host.Draw();
        var args = new Dictionary<string, string> { ["id"] = "visuals", ["text"] = "address" };
        host.Commands.Handle("toggle_mod", args, drawn, stale: true);
        host.Acknowledged("mods");
        host.Commands.Handle("copy", args, drawn, stale: true);
        host.Commands.Handle("copy_report", args, drawn, stale: true);
        Check(host.Mods.Writes == 0 && host.Copies.Count == 0 && host.Copied is [false, false],
            "refused commands between a solo change and redraw still get a reply");
    }

    private static void TexturesAndCouchPlay()
    {
        using var host = new Host();
        host.Send("prepare_textures");
        Check(host.Prepared == 1, "prepare starts available idle job");
        host.Acknowledged("textures");
        host.Input = host.Input with { Textures = new(true, new(false, null)) };
        host.Send("prepare_textures");
        host.Send("cancel_textures");
        Check(host.Prepared == 1 && host.Cancelled == 1, "running job can cancel and cannot restart");
        host.Input = host.Input with { Textures = new(true, new(true, null)) };
        host.Send("cancel_textures");
        host.Input = host.Input with { Textures = new(false) };
        host.Send("prepare_textures");
        Check(host.Prepared == 1 && host.Cancelled == 1, "unavailable or cancelling job refuses command");
        host.Acknowledged("textures");
        host.Send("set_couch_play", "EveryScreen");
        host.Send("code_action", HostDialogState.EnableCouchPlay);
        Check(host.PlayWrites.Count == 0, "multiplayer cannot set solo couch play");
        host.Input = host.Input with { Solo = true };
        host.RefusePlay = true;
        host.Send("code_action", HostDialogState.EnableCouchPlay);
        Check(host.PlayWrites.Single() == CouchPlayMode.SoloScreens && host.Input.CouchPlay == CouchPlayMode.Off, "failed save leaves stored mode in snapshot");
        host.Acknowledged("couch_play", "code");
        host.RefusePlay = false;
        host.Send("code_action", HostDialogState.EnableCouchPlay);
        host.Send("set_couch_play", "EveryScreen");
        host.Send("set_couch_play", "Off");
        host.Send("set_couch_play", "unknown");
        Check(host.PlayWrites.SequenceEqual(new[] { CouchPlayMode.SoloScreens, CouchPlayMode.SoloScreens, CouchPlayMode.EveryScreen, CouchPlayMode.Off }) && host.Input.CouchPlay == CouchPlayMode.Off, "all couch play changes use the store and unknown mode is refused");
        host.Acknowledged("couch_play", "code");
    }

    private static void Mods()
    {
        using var host = new Host();
        var state = host.Draw();
        host.Send("toggle_mod", "game", state: state);
        host.Send("toggle_mod", "locked", state: state);
        Check(host.Mods.Writes == 0 && host.Commands.PendingMods is null, "gameplay and dependencies cannot be disabled");
        host.Send("toggle_mod", "visuals", state: state);
        host.Send("toggle_mod", "VISUALS", state: state);
        Check(host.Mods.Writes == 1 && host.Mods.Disabled.SetEquals(new[] { "visuals" }), "duplicate press before acknowledgment cannot undo toggle");
        host.Acknowledged("mods", "textures");
        host.Send("toggle_mod", "visuals");
        Check(host.Mods.Writes == 2 && host.Mods.Disabled.Count == 0, "next drawn state can toggle back on");
        host.Send("toggle_mod", "base");
        Check(host.Commands.PendingMods?.Id == "base" && host.Mods.Writes == 2, "cascade awaits confirmation");
        host.Send("cancel_mods");
        Check(host.Commands.PendingMods is null && host.Mods.Writes == 2, "cancel clears confirmation without write");
        host.Acknowledged("mods");
        host.Send("toggle_mod", "base");
        host.Send("confirm_mods");
        host.Send("confirm_mods");
        Check(host.Mods.Writes == 3 && host.Mods.Disabled.SetEquals(new[] { "base" }) && host.Commands.PendingMods is null, "confirm stores only explicit disable and clears ask");
        host.Send("toggle_mod", "visuals");
        Check(host.Mods.Writes == 3 && host.Commands.ModNote is not null, "held-off dependency cannot toggle");
        host.Send("toggle_mod", "base");
        host.Mods.Refuse = true;
        host.Send("toggle_mod", "visuals");
        Check(host.Mods.Writes == 5 && host.Mods.Disabled.Count == 0, "refused mod save keeps current stored choice");
        host.Acknowledged("mods", "textures");
        host.Input = host.Input with { Solo = true };
        host.Send("toggle_mod", "visuals");
        host.Send("confirm_mods");
        Check(host.Mods.Writes == 5, "solo cannot change seat mods");
    }

    private static void Notices()
    {
        using var host = new Host();
        host.Input = host.Input with { TransportNote = new CouchCoopText("couchcoop_steam_offline"), TransportAlert = true };
        host.Send("notice_action", HostDialogState.TransportNotice, "unknown");
        host.Send("notice_action", "unknown", HostDialogState.Continue);
        Check(host.Continued == 0, "unknown notice action refused");
        host.Send("notice_action", HostDialogState.TransportNotice, HostDialogState.Continue);
        host.Send("notice_action", HostDialogState.TransportNotice, HostDialogState.Continue);
        Check(host.Continued == 1 && !host.Input.TransportAlert, "Continue acknowledges the active alert only");
        host.Acknowledged("notices");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException($"shared host commands: {description}");
        _checks++;
    }

    private sealed class ModStore : ISeatModSelectionSource
    {
        internal HashSet<string> Disabled = new(SeatModSelectionPlan.IdComparer);
        internal int Writes;
        internal bool Refuse;
        public IReadOnlyList<SeatModDescriptor> ReadInventory() => Inventory();
        public IReadOnlySet<string> ReadExplicitlyDisabled() => Disabled;
        public void WriteExplicitlyDisabled(IReadOnlyCollection<string> ids)
        {
            Writes++;
            if (!Refuse) Disabled = new(ids, SeatModSelectionPlan.IdComparer);
        }
    }

    private sealed class Host : IDisposable
    {
        internal HostDialogSnapshot Input = Snapshot();
        internal ConnectionRegistrySnapshot Connections = new(0, []);
        internal readonly ModStore Mods = new();
        internal readonly List<QrSelectionMemory> Saved = [];
        internal readonly List<string> Copies = [];
        internal readonly List<bool> Copied = [];
        internal readonly List<Guid> Dismissed = [];
        internal readonly List<(Guid, string)> Fixes = [];
        internal readonly List<CouchPlayMode> PlayWrites = [];
        private readonly List<IReadOnlyList<string>> _updates = [];
        internal readonly HostDialogCommands Commands;
        internal int Guards, Releases, Warms, SecureRequests, SetupRequests, Prepared, Cancelled, Continued;
        internal bool CopySucceeds = true, RefusePlay;

        internal Host()
        {
            Commands = new(new(
                () => { Guards++; return new Lease(() => { Guards--; Releases++; }); },
                () => Warms++, Saved.Add, () => SecureRequests++, () => SetupRequests++,
                text => { Copies.Add(text); return CopySucceeds; }, () => Connections, id => $"report {id:D}",
                id => { Dismissed.Add(id); return true; }, (id, verdict) => { Fixes.Add((id, verdict)); return true; },
                mode => { PlayWrites.Add(mode); if (RefusePlay) return false; Input = Input with { CouchPlay = mode }; return true; },
                Mods, () => Prepared++, () => Cancelled++, () => { Continued++; Input = Input with { TransportAlert = false }; }),
                Copied.Add, _updates.Add);
        }

        internal HostDialogState Draw() => new(Input with { Connections = Connections,
            Mods = new(Mods.ReadInventory(), Mods.Disabled, Commands.PendingMods, Commands.ModNote) });

        internal void Send(string command, string id = "", string action = "", string text = "", HostDialogState? state = null)
            => Commands.Handle(command, new Dictionary<string, string> { ["id"] = id, ["action"] = action, ["text"] = text }, state ?? Draw());

        internal void Acknowledged(params string[] sections)
            => Check(_updates.Count > 0 && sections.All(section => _updates[^1].Contains(section)), $"command acknowledges {string.Join(", ", sections)}");

        public void Dispose() => Commands.Dispose();
    }

    private sealed class Lease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }
}
