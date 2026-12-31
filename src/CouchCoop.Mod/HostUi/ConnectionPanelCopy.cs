using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Localization;

namespace CouchCoop.Mod.HostUi;

/// <summary>Catalog-backed problem copy shared by the host dialogs.</summary>
internal static class ConnectionPanelCopy
{
    private static string IssueKey(ConnectionIssue issue) => issue.Code switch
    {
        _ when issue.Firewall?.Blocks == true => issue.DeviceAddress is null ? "firewall" : "device_firewall",
        "process-exited" => "process_exit",
        Session.HeadlessClientManager.SeatBuildMismatchCode => "mod_mismatch",
        Session.HeadlessClientManager.SeatCaptureRefusedCode => "seat_capture_refused",
        // Its own key, never the generic "join" fallback: this failure is about the player's SAVES, and the join
        // copy ("check that game and mod versions match") would send the operator to look at versions while the
        // thing they need to know is that nothing was written and their saves are intact.
        Session.HeadlessClientManager.SeatCloudIsolationCode => "seat_cloud_isolation",
        // Also its own key, and for the mirror-image reason: this seat's saves are provably fine (the lobby
        // has it, so the isolation guard passed), and the thing the operator needs pointed at is that player's
        // own log and the other mods loaded beside us — not versions, ports or the network.
        Session.HeadlessClientManager.SeatSilentAfterJoinCode => "seat_silent",
        // Split out of `seat_silent`, which tells the operator their player's game stopped responding and
        // points them at its log and their other mods. This cause is reached only once the host has PROVED
        // that game is still running and serving, so that copy would send them hunting a fault that is not
        // there — the fault is on this computer, between two processes. See SeatControlBlockedCode.
        Session.HeadlessClientManager.SeatControlBlockedCode => "seat_control",
        // The three causes the old single readiness sentence used to cover. Each has its own next action — free
        // the port, allow the port through this computer's firewall, fix the path from the device — so each
        // needs its own localized copy rather than a differently-worded English detail under one key.
        Session.SeatReadinessVerdict.PortTakenCode => "seat_port",
        Session.SeatReadinessVerdict.PortBlockedCode => "seat_port_blocked",
        Session.SeatReadinessVerdict.NetworkPathCode => "seat_network",
        "seat-relay-unavailable" or "seat-relay-not-ready" => "seat_relay",
        "host-browser-port-occupied" => "host_browser_port_occupied",
        "launch-exception" or "launch-refused" or "startup-timeout" or "process-monitor-failed" => "launch",
        // Split out of "launch" for the same reason seat_run_in_progress was: the launch copy says "try joining
        // again", and no retry can bind a port another process owns. This row is also raised against the HOST
        // itself at host start, where "try joining again" would be addressed to nobody.
        Session.CouchSeatAvailability.NoCouchListenerCode => "host_no_couch_seats",
        Session.CouchSeatAvailability.HostTransportNotStartedCode => "host_transport_not_started",
        "native-join-rejected" or "native-disconnected" or "child-status-lost" => "join",
        // Split OUT of "join" deliberately. The generic join copy tells the host to check that game and mod
        // versions match, which is wrong twice over for a run already in progress: nothing is mismatched, and
        // the only thing that helps is reloading the save. Both ends of the same refusal share this code — the
        // host declining to launch a seat into a running run, and a seat the host's netcode turned away.
        Session.HeadlessDisconnectReason.RunInProgressCode => "seat_run_in_progress",
        // Also split out of "join", whose copy says the connection was lost: the host's game turned this seat away
        // at its join handshake because the two processes loaded different content or mods, and the fix is in the
        // player's own log. NOT the existing "mod_mismatch" key — that one is two copies of CouchCoop installed.
        Session.HeadlessDisconnectReason.GameContentMismatchCode => "seat_content_mismatch",
        Session.HeadlessDisconnectReason.ModMismatchCode => "seat_mod_mismatch",
        Connections.DeviceTrouble.TimeoutCode => "device_timeout",
        Connections.DeviceTrouble.RefusedCode => "device_refused",
        "browser-view-slow" => "slow",
        "browser-render-failed" or "browser-transport-lost" => "browser",
        "host-service-failed" or "host-service-stopped" => "service",
        Connections.CouchCoopPatchHealth.IssueCode => "patch",
        Connections.HostReachabilityWatch.IssueCode => "reachability",
        HostLibrary.UnavailableCode => "host_library_unavailable",
        // Split out of `reachability` because the two rows are opposite news. That one says "this may just be
        // nobody having scanned yet"; this one is raised only once this computer's own firewall has been asked
        // and has said it is the blocker, and its action is a thing to go and change here.
        Connections.HostReachabilityWatch.FirewallIssueCode => "host_firewall",
        Session.HeadlessClientManager.SharedUserDirCode => "shared_profile",
        // Distinct from `seat_port` above, and deliberately so: that one is a join that FAILED on a port with an
        // owner, this one is a join that succeeded by stepping around it. Same machine condition, opposite news,
        // and the failure copy ("restart the game, then try again") would tell the operator to fix something that
        // is not currently broken.
        Session.HeadlessClientManager.SeatPortOccupiedCode => "seat_port_occupied",
        _ => "join"
    };
    internal static string Summary(ConnectionIssue issue) => CouchCoopLocalization.Resolve($"couchcoop_connection_error_{IssueKey(issue)}_summary",
        issue.DeviceAddress is { } address ? new Dictionary<string, CouchCoopTextArgument> { ["address"] = address } : new Dictionary<string, CouchCoopTextArgument>());
    internal static string Action(ConnectionIssue issue)
    {
        var key = issue.Code == "process-exited" ? "launch" : IssueKey(issue);
        if (key == "device_firewall") key = "device_timeout";
        return CouchCoopLocalization.Resolve($"couchcoop_connection_error_{key}_action");
    }
    internal static string Outcome(ConnectionIssue issue) => CouchCoopLocalization.Resolve($"couchcoop_connection_outcome_{issue.Outcome.ToString().ToLowerInvariant()}");
}
