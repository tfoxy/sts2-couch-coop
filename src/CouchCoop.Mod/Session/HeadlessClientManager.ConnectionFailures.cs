using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Server;

namespace CouchCoop.Mod.Session;

public sealed partial class HeadlessClientManager
{
    private static bool ProcessExited(IHeadlessProcess process)
    {
        try { return process.HasExited; }
        catch { return true; }
    }

    private static ConnectionIssue ProcessExitedIssue(IHeadlessProcess process)
    {
        string exitCode;
        try { exitCode = process.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture); } catch { exitCode = "unknown"; }
        return new("process-exited", "The client game process closed unexpectedly.",
            "Retry the connection. If the game closes again, copy this report.", $"Process exit code: {exitCode}.");
    }

    /// <summary>
    /// Keeps the seat's build-mismatch detail and explains the shared-profile case, where the launcher
    /// cannot pin the mod copy in seat-specific settings.
    /// </summary>
    internal static string SeatBuildMismatchDetail(string? reportedDetail, bool seatsShareTheHostProfile)
    {
        var detail = string.IsNullOrWhiteSpace(reportedDetail)
            ? "The client game did not report which build it loaded."
            : reportedDetail;
        return seatsShareTheHostProfile
            ? detail + " This platform has no per-player game profile, so the host cannot tell a player's game "
                + "which copy of CouchCoop to load — with two copies installed, the game picks one per process "
                + "and can pick differently for each player."
            : detail;
    }

    /// <summary>
    /// The issue a seat is failed with when this host cannot confirm it is staying out of the account's Steam
    /// Cloud save storage. English here, as every issue is, and word-for-word the
    /// <c>couchcoop_connection_error_seat_cloud_isolation_*</c> catalog entries the panel and the phone render.
    /// </summary>
    internal static ConnectionIssue SeatCloudIsolationIssue(string detail)
        => new(
            SeatCloudIsolationCode,
            "This player's game could not promise to leave your Steam Cloud saves alone.",
            // Both a failed guard and missing contact use this issue. Cloud sync may have run before silence
            // can be detected, so the summary only says protection could not be confirmed.
            "It was stopped. Restart the game and try again, and copy this report if it happens again.",
            detail);

    /// <summary>
    /// Uses the same summary and action as the localized silent-seat issue. Directs the host to the seat log
    /// because the remaining setup runs inside that player's game.
    /// </summary>
    internal static ConnectionIssue SeatSilentAfterJoinIssue(string detail)
        => new(
            SeatSilentAfterJoinCode,
            "This player's game started and joined, then stopped responding.",
            "Try again. If it keeps happening, check that player's own log (its path is in this report) and try "
                + "again with other mods disabled.",
            detail);

    /// <summary>
    /// Matches the English catalog text. The host can act on the issue because status delivery is local.
    /// </summary>
    internal static ConnectionIssue SeatControlBlockedIssue(string detail)
        => new(
            SeatControlBlockedCode,
            "This player's game is running, but it cannot report back to your game.",
            "Allow Slay the Spire 2 through this computer's firewall and security software, turn off any VPN, "
                + "proxy or network-filtering software on this computer, then try again.",
            detail);

    /// <summary>
    /// At the contact deadline, reads the seat's port record and probes HTTP only for a direct seat
    /// already in the lobby. The record can identify the actual port even when status delivery fails.
    /// </summary>
    private async Task<ConnectionIssue> ClassifySilentSeatAsync(
        OwnedConnection owned,
        int expectedPort,
        bool member,
        TimeSpan deadline,
        CancellationToken cancellationToken)
    {
        var record = BrowserPortFile.Read(owned.SeatPortFilePath);
        SeatListenerProbeResult? probe = null;
        // Relay seats use a private pipe, so a reply on their logical port could be from another program.
        var sharedRelay = owned.RouteMode == SeatBrowserRouteMode.Shared;
        if (member && !sharedRelay)
        {
            var answer = await _readinessProbe(expectedPort, cancellationToken).ConfigureAwait(false);
            owned.ListenerResponding = answer.Responding;
            owned.ListenerProbeFailure = answer.Failure;
            owned.ListenerReachability = answer.Reachability;
            probe = answer;
        }

        return ClassifySilentSeat(
            owned.Slot,
            expectedPort,
            ProcessId(owned.Process),
            record,
            probe,
            DescribeControlChannel(HeadlessConnectionControl.Shared.Snapshot(owned.Slot, owned.Generation)),
            deadline,
            member,
            sharedRelay);
    }

    /// <summary>
    /// Classifies contact failure using only the supplied lobby, process, port and status-delivery evidence.
    /// </summary>
    /// <param name="probe">The host's loopback probe result, or null when no probe was made.</param>
    /// <param name="member">Whether this seat joined the host's lobby.</param>
    /// <param name="sharedRelay">Whether the seat uses a relay, which has no seat listener to probe.</param>
    internal static ConnectionIssue ClassifySilentSeat(
        int slot,
        int expectedPort,
        int seatProcessId,
        (int Port, int Pid)? portRecord,
        SeatListenerProbeResult? probe,
        string controlChannel,
        TimeSpan deadline,
        bool member,
        bool sharedRelay = false)
    {
        // Believed only when the record is THIS process's: it outlives a killed seat by design, so a stale one
        // must never read as a live listener. See BrowserPortFile.
        var ours = portRecord is { } written && seatProcessId > 0 && written.Pid == seatProcessId;
        var boundHere = ours && portRecord!.Value.Port == expectedPort;
        var evidence = SilentSeatEvidence(portRecord, ours, boundHere, expectedPort, probe, controlChannel, sharedRelay);

        // A matching process that reports a different port establishes a port conflict without a heartbeat.
        if (ours && portRecord!.Value.Port != expectedPort)
        {
            return SeatReadinessVerdict.IssueFor(
                SeatReadinessCause.PortConflict,
                "This player's game recorded that it bound port "
                + portRecord.Value.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " rather than port "
                + expectedPort.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ", which is the one the browser is sent to — so the address that player was given answers to "
                + "something that is not their game. " + evidence);
        }

        // Outside the lobby, only the seat's own port record confirms it started with cloud isolation.
        // Any process could answer an HTTP probe.
        if (!member)
        {
            return boundHere
                ? SeatControlBlockedIssue(ControlBlockedDetail(deadline, expectedPort, member: false) + " " + evidence)
                : SeatCloudIsolationIssue(NoSeatContactDetail(deadline) + " " + evidence);
        }

        return probe is { Responding: true } || boundHere
            ? SeatControlBlockedIssue(ControlBlockedDetail(deadline, expectedPort, member: true) + " " + evidence)
            : SeatSilentAfterJoinIssue(SilentAfterJoinDetail(deadline, slot, viewProbed: !sharedRelay) + " " + evidence);
    }

    /// <summary>
    /// What the questions above found, in one English sentence every one of those details ends with — so a
    /// report that names the wrong cause can still be re-read, exactly as the readiness verdict's tail is.
    /// </summary>
    private static string SilentSeatEvidence(
        (int Port, int Pid)? record,
        bool ours,
        bool boundHere,
        int expectedPort,
        SeatListenerProbeResult? probe,
        string controlChannel,
        bool sharedRelay)
    {
        var port = expectedPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Distinguish a wrong port reported by this process from a record left by another process.
        var file = record is { } written
            ? (boundHere
                ? $"this player's game recorded that it bound port {port} itself"
                : ours
                    ? "this player's game recorded that it bound port "
                        + written.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + " rather than port " + port
                    : "the record on disk names port "
                        + written.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + " under process "
                        + written.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + ", which is not the process this host started for this player")
            : sharedRelay
                ? "this player's game serves its view through the host's private relay and has recorded no bound "
                    + "port of its own"
                : "this player's game has recorded no bound port of its own";
        return "Observed: " + file
            + "; this computer's own request to port " + port + ": "
            + (probe is not { } asked
                ? sharedRelay
                    ? "not made (a game on the host's private relay has no port of its own to ask)"
                    : "not made (a game outside the host's lobby is judged on its own port record alone)"
                : asked.Responding
                    ? "answered"
                    : $"no answer ({asked.Failure ?? "no failure detail was captured"})")
            + "; " + controlChannel
            + ".";
    }

    /// <summary>
    /// Reports per-seat acceptance and refusal counts, host-wide refusals, and the latest delivery channel.
    /// File delivery exposes fallback use even if the join succeeded.
    /// </summary>
    internal static string DescribeControlChannel(HeadlessConnectionControlSnapshot? status)
    {
        var refusals = HeadlessConnectionControl.Shared.Refusals;
        var seat = status is null
            ? "this seat has no control-channel registration on the host"
            : "status reports accepted from this seat: "
                + status.AcceptedCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ", refused: "
                + status.RefusedCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + (status.RefusedCount > 0 ? $" (last: {status.LastRefusal})" : string.Empty);
        return seat + "; status reports this host refused from any process: "
            + refusals.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + (refusals.Count > 0 ? $" (last: {refusals.Last})" : string.Empty)
            + "; " + DescribeDeliveringChannel(status);
    }

    /// <summary>
    /// Which channel this seat's last accepted status came in on, in the same English the tail above is written
    /// in. <c>AcceptedCount</c> at zero is the case that has no answer: nothing has arrived by any route, which
    /// the sentence has to say rather than defaulting to the ordinary channel and reading as reassurance.
    /// </summary>
    private static string DescribeDeliveringChannel(HeadlessConnectionControlSnapshot? status)
    {
        if (status is null || status.AcceptedCount == 0)
            return "no status has reached this host by either the direct report or this player's status file";
        return status.LastChannel == HeadlessStatusChannel.File
            ? "the last status reached this host through this player's status file rather than a direct report ("
                + status.FileAcceptedCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " of them), so the direct report is being blocked on this computer and co-op is working around it"
            : "the last status reached this host as a direct report"
                + (status.FileAcceptedCount > 0
                    ? ", after "
                        + status.FileAcceptedCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + " earlier ones that had to come through this player's status file"
                    : string.Empty);
    }

    private static int ProcessId(IHeadlessProcess? process)
    {
        try { return process?.Id ?? 0; }
        catch { return 0; }
    }

    /// <summary>
    /// Explains failed local status delivery for a serving seat. Outside the lobby, the seat's own
    /// port record supplies the startup and isolation evidence.
    /// </summary>
    internal static string ControlBlockedDetail(TimeSpan deadline, int expectedPort, bool member)
        => (member
                ? "This player's game joined the host's lobby and is serving on port "
                    + expectedPort.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + ", so it started correctly and is still running"
                : "This player's game has not joined the host's lobby yet, but it recorded that it is serving on port "
                    + expectedPort.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + ", which only CouchCoop does and only once its Steam Cloud save protection is installed — so "
                    + "CouchCoop is running inside it and your saves were protected")
            + " — but it could not report a single status to the host within "
            + ((long)deadline.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture)
            + " seconds. That report is an ordinary local request from one copy of the game to the other over "
            + "this computer's own loopback address (127.0.0.1), so nothing outside this computer is involved: "
            + "no router, no Wi-Fi and not the joining player's device. Something on this computer is stopping "
            + "one program from talking to another — a proxy setting, a VPN client, or security software. "
            // The seat falls back to a file when that request fails, and this host reads it, so reaching this
            // text means BOTH ways of being heard failed. Saying so is what keeps the remedy above honest: the
            // reader has to know the obvious workaround was already tried automatically.
            + "Couch Co-Op also looked for the status this player's game leaves in its own game folder when it "
            + "cannot report directly, and found nothing it could use either.";

    /// <summary>
    /// Points to the seat log when a joined seat stays silent and listener evidence is inconclusive.
    /// </summary>
    /// <param name="viewProbed">Whether a direct listener was probed and gave no answer.</param>
    internal static string SilentAfterJoinDetail(TimeSpan deadline, int slot, bool viewProbed = true)
        => "This player's game joined the host's lobby, so CouchCoop started inside it and your Steam Cloud "
            + "saves were protected, but it then reported nothing to the host within "
            + ((long)deadline.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture)
            + (viewProbed
                ? " seconds of being started, and this host could not reach its game view either. Everything "
                    + "between joining and serving that view"
                : " seconds of being started. Everything between joining and serving its game view")
            + " is setup only that player's game does — so the host's own "
            + "game is unaffected, and another installed mod failing in it is the most common reason. The "
            + "reason, if there is one, is in slot "
            + slot.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "'s own log, whose path is listed with this report.";

    /// <summary>
    /// Reports unconfirmed isolation when the host has no status, lobby membership or matching port record.
    /// Startup sync may already have run. The host profile backup is best-effort.
    /// </summary>
    internal static string NoSeatContactDetail(TimeSpan deadline)
        => "This player's game did not report anything to the host within "
            + ((long)deadline.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture)
            + " seconds of being started and had not joined the host's lobby, so this host cannot confirm "
            + "CouchCoop is running inside it. A game without CouchCoop in it shares this computer's Steam Cloud "
            + "save storage with the host and may already have run its own startup cloud sync, so it is stopped "
            + "instead of being given the rest of the startup deadline. Before the first player's game of a "
            + "session starts, Couch Co-Op copies the host's save profile into couch-coop/save-backups/ — look "
            + "there first if the host's progress ever looks wrong.";

    /// <summary>
    /// Identifies provisional native failures that a later specific join refusal can replace.
    /// </summary>
    private static bool IsGenericNativeFailure(string? code)
        => code is "native-join-rejected" or "native-disconnected";

    /// <summary>
    /// Uses a reported refusal code or classifies generic error detail without replacing an existing specific code.
    /// </summary>
    private static string? JoinRefusalOf(HeadlessConnectionStatus? status)
    {
        if (status is null) return null;
        if (HeadlessDisconnectReason.IsJoinRefusal(status.ErrorCode)) return status.ErrorCode;
        return status.ErrorCode is null || !HeadlessDisconnectReason.IsSpecific(status.ErrorCode)
            ? HeadlessDisconnectReason.TryClassify(status.ErrorDetail)
            : null;
    }

    /// <summary>
    /// The issue for one of the host game's own refusals. The detail stays the seat's raw report, which is what
    /// names the refusal in the game's own words.
    /// </summary>
    private static ConnectionIssue JoinRefusalIssue(string code, string? detail) => code switch
    {
        HeadlessDisconnectReason.GameContentMismatchCode => new(
            code,
            "This player's game loaded different game content than the host.",
            "A mod failed to load, or loaded differently, in this player's game. Check that player's own log (its "
                + "path is in this report) for mod errors, then try again.",
            detail ?? "The host's game refused the connection because the game content did not match."),
        HeadlessDisconnectReason.ModMismatchCode => new(
            code,
            "This player's game loaded a different set of mods than the host.",
            "A mod failed to load, or is missing, in this player's game. Check that player's own log (its path is "
                + "in this report) for mod errors, then try again.",
            detail ?? "The host's game refused the connection because the loaded mods did not match."),
        _ => new(
            HeadlessDisconnectReason.RunInProgressCode,
            "The run was already in progress, so the host refused this player's game.",
            "The host has to reload the saved run to let this player back in.",
            detail ?? "The host's game refused the connection with RunInProgress."),
    };

    private bool SetTerminalFailure(OwnedConnection owned, HeadlessConnectionStatus? status)
    {
        // The seat's specific word on a drop the host has already written down generically — or will, from the
        // same report. Checked ahead of the phase arms below because it is the one case that must be allowed to
        // REPLACE a recorded failure.
        if (JoinRefusalOf(status) is { } refusal
            && (owned.Failure is null || IsGenericNativeFailure(owned.Failure.Code)))
        {
            owned.Failure = JoinRefusalIssue(refusal, status!.ErrorDetail);
            return true;
        }

        // A report must declare cloud isolation. Preserve a named startup failure because the guard can fail
        // before a seat is able to make that declaration.
        if (status is { CloudSaveIsolated: false, ErrorCode: null }
            && (owned.Failure is null || IsGenericNativeFailure(owned.Failure.Code)))
        {
            owned.Failure = SeatCloudIsolationIssue(UndeclaredCloudIsolationDetail);
            return true;
        }

        if (status?.NativePhase.Equals("Failed", StringComparison.OrdinalIgnoreCase) == true)
        {
            if (status.ErrorCode == StreamingSeatRole.CaptureRefusedErrorCode)
                _captureLoadProbe.BlockStreaming(status.ErrorDetail ?? "The seat refused to load its capture.");
            // Give build mismatches and unavailable ports their own remedies because both fail before native join.
            owned.Failure ??= status.ErrorCode switch
            {
                StreamingSeatRole.CaptureRefusedErrorCode =>
                    new(SeatCaptureRefusedCode, "This player's game couldn't load the new renderer.",
                        "Retry — the next attempt uses the classic renderer.", status.ErrorDetail),
                HeadlessSeatBuildGuard.MismatchErrorCode =>
                    new(SeatBuildMismatchCode, "This player's game is running a different version of CouchCoop than the host.",
                        "Both copies of the mod are installed. Unsubscribe the CouchCoop item in the Steam Workshop, or redeploy the mod, so only one remains — then retry.",
                        SeatBuildMismatchDetail(status.ErrorDetail, SeatsShareTheHostProfile)),
                // The seat installed CouchCoop, ran the check, and could not close every write path. It names the
                // cause itself, so it arrives here rather than through the missing-declaration arm above, and it
                // keeps the seat's own detail — which lists the paths it could not close.
                HeadlessSeatCloudIsolationGuard.FailureErrorCode =>
                    SeatCloudIsolationIssue(
                        status.ErrorDetail
                        ?? "The client game did not report which cloud save paths it could not close."),
                HeadlessSeatPortGuard.UnavailableErrorCode =>
                    SeatReadinessVerdict.IssueFor(
                        SeatReadinessCause.PortConflict,
                        status.ErrorDetail ?? "The client game did not report which port it could not bind."),
                _ => new("native-join-rejected", "The game rejected the connection to the host.",
                    "Check that game and mod versions match, then retry. Copy this report if it continues.",
                    $"{status.ErrorCode ?? "Unknown native error"}: {status.ErrorDetail ?? "No native error detail was supplied."}"),
            };
        }
        else if (status?.NativePhase.Equals("Disconnected", StringComparison.OrdinalIgnoreCase) == true)
            owned.Failure ??= new("native-disconnected", "The client game disconnected from the host.",
                "Reconnect this device. Copy this report if it drops again.", status.ErrorDetail ?? status.ErrorCode);
        return owned.Failure is not null;
    }

    private void QuarantineLocked(OwnedConnection owned, string reason)
    {
        lock (_lock)
        {
            if (_ownedConnections.GetValueOrDefault(owned.Slot) != owned || _processBySlot.GetValueOrDefault(owned.Slot) != owned.Process)
                return;
            owned.Quarantined = true;
            owned.QuarantineReason ??= reason;
        }
    }

    private void ClearQuarantineLocked(OwnedConnection owned)
    {
        if (_ownedConnections.GetValueOrDefault(owned.Slot) != owned || _processBySlot.GetValueOrDefault(owned.Slot) != owned.Process)
            return;
        owned.Quarantined = false;
        owned.QuarantineReason = null;
    }
}
