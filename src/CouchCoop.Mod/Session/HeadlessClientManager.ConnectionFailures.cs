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
    /// The technical detail a <see cref="SeatBuildMismatchCode"/> row carries: what the seat reported, plus —
    /// when this host could not isolate its seats — WHY the mismatch was reachable at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// On a host with per-seat user dirs this failure should be unreachable: the seeder rewrites each seat's own
    /// <c>settings.save</c> so the row for the other installed copy of the mod is disabled
    /// (<see cref="HeadlessSeatModSelection"/>), and the seat then loads what the host loaded. That pin runs
    /// INSIDE the seeder, over a file the seat owns.
    /// </para>
    /// <para>
    /// Without isolation there is no such file — the only <c>settings.save</c> on the machine is the host's own,
    /// and rewriting it is out of the question — so the game chooses per process and can choose differently for
    /// a seat. The remedy the player is given does not change (keep one copy installed), but a support report
    /// that does not say this reads as a random failure on a machine where it is in fact deterministic.
    /// </para>
    /// </remarks>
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
            // NOT "before it could write anything", which this used to say. That holds for a seat whose own guard
            // refused, and not for one that never spoke: a game with no CouchCoop in it may have run its own
            // startup cloud sync inside the contact deadline (see NoSeatContactDetail). One code covers both, so
            // the copy claims only what is true of both.
            "It was stopped. Restart the game and try again, and copy this report if it happens again.",
            detail);

    /// <summary>
    /// The issue a seat is failed with when it joined the host's lobby and then went silent. English here, as
    /// every issue is, and word-for-word the <c>couchcoop_connection_error_seat_silent_*</c> catalog entries the
    /// panel and the phone render.
    /// </summary>
    /// <remarks>
    /// The action names the seat's OWN log and the other mods, and neither is a guess: every step between
    /// joining and reporting is seat-only setup, and a seat loads the same Workshop mod set as its host (see
    /// <c>SeatCloudSaveIsolationPatch</c> for why it cannot be launched without one). It deliberately does not
    /// mention ports, firewalls or the player's network — nothing on that side of the wire has been reached yet.
    /// </remarks>
    internal static ConnectionIssue SeatSilentAfterJoinIssue(string detail)
        => new(
            SeatSilentAfterJoinCode,
            "This player's game started and joined, then stopped responding.",
            "Try again. If it keeps happening, check that player's own log (its path is in this report) and try "
                + "again with other mods disabled.",
            detail);

    /// <summary>
    /// The issue a seat is failed with when it is running and serving and cannot reach the host's control
    /// channel. English here, as every issue is, and word-for-word the
    /// <c>couchcoop_connection_error_seat_control_*</c> catalog entries the panel and the phone render.
    /// </summary>
    /// <remarks>
    /// The action is addressed to whoever is at the HOST, because that is the only machine involved — and it
    /// names no port, because the seat's port is demonstrably working (that is how this cause was reached) and
    /// the request being blocked is the host's own control listener. Nothing here mentions the joining player's
    /// device or network; see <see cref="SeatControlBlockedCode"/>.
    /// </remarks>
    internal static ConnectionIssue SeatControlBlockedIssue(string detail)
        => new(
            SeatControlBlockedCode,
            "This player's game is running, but it cannot report back to your game.",
            "Allow Slay the Spire 2 through this computer's firewall and security software, turn off any VPN, "
                + "proxy or network-filtering software on this computer, then try again.",
            detail);

    /// <summary>
    /// Which of the two silences this is — a seat that STOPPED, or one that is running and cannot report —
    /// asked with the two pieces of evidence that do not depend on the channel that is already not working.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ON THE FAILURE PATH ONLY, and that is what pays for it. A healthy join never reaches the contact
    /// deadline, so this costs a live-and-well seat nothing; the same trade
    /// <c>DefaultHttpReadinessAsync</c>'s follow-up TCP connect already makes for the probe in the other
    /// direction. Both facts are gathered ONCE, here, rather than on the 200 ms readiness pass.
    /// </para>
    /// <para>
    /// THE PORT FILE IS ASKED FIRST BECAUSE IT NEEDS NO NETWORK. The seat writes the port it bound into its own
    /// user dir (<see cref="BrowserPortFile"/>) — so when the suspicion is that this machine is filtering one
    /// program talking to another, the file is the one piece of evidence that suspicion cannot touch. It is
    /// believed only when its pid is the process WE started: the record outlives a killed seat by design.
    /// </para>
    /// <para>
    /// THREE ANSWERS, not two: the record can also show the seat serving on a port that is NOT the one the
    /// browser is being sent to, which is a port conflict and has the port conflict's remedy. That arm exists
    /// only because the file does — the verdict's own port-disagreement test reads the heartbeat, which is by
    /// definition absent here.
    /// </para>
    /// <para>
    /// The probe runs UNGATED BY HEARTBEAT FRESHNESS, which is the whole point. The readiness loop's own probe
    /// is reached only once a fresh status has arrived, so the host used to hold its single cheapest question —
    /// "is anything serving on the port I am about to hand out?" — behind the very report it never got, and
    /// printed `host loopback probe of the assigned port: not yet probed` on a seat that would have answered it.
    /// Its result is stored on the connection so the evidence tail and the monitor can read it afterwards.
    /// </para>
    /// <para>
    /// A SEAT OUTSIDE THE LOBBY IS NOT PROBED. Its verdict can rest only on the port record (see
    /// <see cref="ClassifySilentSeat"/>), so the probe would add a sentence to the report and nothing to the
    /// decision — and it costs up to several seconds on Windows, where a refused loopback connect takes ~2 s to
    /// say so. That is several more seconds for a game that may have no protection in it at all, which is the
    /// exposure this deadline exists to cut short.
    /// </para>
    /// </remarks>
    private async Task<ConnectionIssue> ClassifySilentSeatAsync(
        OwnedConnection owned,
        int expectedPort,
        bool member,
        TimeSpan deadline,
        CancellationToken cancellationToken)
    {
        var record = BrowserPortFile.Read(owned.SeatPortFilePath);
        SeatListenerProbeResult? probe = null;
        // A relay seat serves its view over the host's private pipe and binds no port, so a request to the
        // logical port would be asking a question about a listener that is not supposed to exist — and an
        // unrelated program answering on it would read as this seat serving. It is not asked.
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
    /// The decision the two gathered facts support, and only that — no file, no socket, no clock.
    /// </summary>
    /// <remarks>
    /// Split out from <see cref="ClassifySilentSeatAsync"/> so all three answers are assertable: the file half
    /// of this cannot be reached through the unit suite's injected launcher (no real seat process ever writes a
    /// record), and a diagnosis nobody can test is how the wrong one ships. The wiring above it — which file,
    /// which port, which probe — is what the live leg proves.
    /// </remarks>
    /// <param name="probe">This host's own request to the seat's port, or <see langword="null"/> when it was not
    /// made — see <see cref="ClassifySilentSeatAsync"/> for why a seat outside the lobby is not probed.</param>
    /// <param name="member">Whether the host's lobby lists this seat. See <see cref="SeatSilentAfterJoinCode"/>
    /// for what that proves, and the non-member arm below for what its absence does not.</param>
    /// <param name="sharedRelay">Whether the seat serves its view through the host's private relay rather than a
    /// port of its own. The verdicts are the same; only the evidence sentences say what was not asked, and why.</param>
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

        // A PORT DISAGREEMENT, from the seat's own record rather than from its heartbeat. The readiness verdict
        // already treats "the seat bound a port that is not the one we hand the browser" as a port conflict
        // (SeatReadinessVerdict.Classify, arm 1) — but it can only see that over the channel that is silent
        // here, so this shape used to be unreachable whenever the report never arrived. The remedy is the port
        // conflict's, not the control channel's: whatever the browser is sent to is not this player's game.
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

        // OUTSIDE THE LOBBY, ONLY THE SEAT'S OWN RECORD CAN CLEAR IT. Lobby membership proves CouchCoop ran; its
        // absence proves nothing, because a seat joins only after the game's own asset preload and a healthy one
        // on a slow machine is still outside the lobby at this deadline. The record is the proof that remains:
        // only our browser server writes it, only after the cloud isolation guard has passed, and it is believed
        // only under the pid this host started. A probe answer is NOT enough here, unlike for a member — any
        // program can answer on a port, and the claim being cleared is that a player's saves were protected.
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
        // THREE readings of one record, because two of them are opposite findings. A record from OUR process on
        // another port is a live seat serving the wrong address; a record from another process is a leftover
        // from a seat that is gone. Saying "not the port and process this host started" for both — as this did
        // — accuses a running seat of being somebody else's.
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
    /// What this host has heard on the control channel for one seat, and what it has REFUSED across all of them.
    /// </summary>
    /// <remarks>
    /// The two halves answer different questions and only together answer the one that matters. A seat's own
    /// accepted count at zero says the host never heard it; the process-wide refusal count at zero then says
    /// the host never turned anything away either — so nothing ever arrived, and the POST is not reaching this
    /// process at all. A non-zero refusal count is the opposite finding with the opposite fix: it DID arrive,
    /// and this host rejected it (a stale generation, a token from a seat this host has replaced). Neither was
    /// observable before this; the same silence covered both.
    /// <para>
    /// The third half, since the file fallback: WHICH CHANNEL carried the last status. A seat only writes its
    /// status file after its POST has failed, so "delivered by file" is itself the finding — this computer is
    /// filtering one program's request to another and the join survived it anyway. Without this line a report
    /// from a rescued machine would look exactly like a report from a healthy one.
    /// </para>
    /// </remarks>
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
    /// The detail for a seat that is RUNNING AND SERVING and still cannot get a status to the host.
    /// </summary>
    /// <remarks>
    /// Says what the wire is — two processes of one game, on one computer, over the loopback address — because
    /// without that the reader has no way to know that none of the usual suspects (the router, the Wi-Fi, the
    /// player's device, the seat's own port) can be involved. See <see cref="SeatControlBlockedCode"/>.
    /// <para>
    /// The opening differs for a seat the lobby does not list yet, because what licenses "it is running" differs:
    /// for a member it is the join; outside the lobby it is only the seat's own port record, which is also what
    /// establishes that its saves were protected — the reader of this text was, until this arm existed, told the
    /// opposite about the same seat.
    /// </para>
    /// </remarks>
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
    /// The detail for a seat that reached the host's lobby and then said nothing within the contact deadline.
    /// Names the slot so the reader can find that seat's log, which is the only place the reason exists.
    /// </summary>
    /// <remarks>
    /// IT NO LONGER ASSERTS THAT THE SEAT STOPPED. This text is now reached only when the host has also failed
    /// to reach that seat's port AND the seat has recorded no port of its own, which makes "it stopped" the
    /// likeliest reading but still not a measured one — a wedged listener produces the same evidence. So the
    /// cause is offered rather than stated, and the one thing that IS established (it joined, so our code ran
    /// and the saves were protected) is stated plainly. The seat that is provably still serving gets
    /// <see cref="ControlBlockedDetail"/> instead, which is what this used to be printed for as well.
    /// </remarks>
    /// <param name="viewProbed">Whether this host asked the seat's own port and got no answer. A seat on the
    /// shared relay has no port to ask, so its text claims nothing about reaching the view.</param>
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
    /// The detail for a seat that never said anything at all within
    /// <see cref="SeatContactTimeoutEnvironmentVariable"/>'s deadline, never reached the host's lobby, AND left no
    /// port record of its own. It says the host CANNOT CONFIRM CouchCoop is running there, not that it is absent:
    /// a seat is outside the lobby until well after the game's asset preload, so a healthy seat whose reports and
    /// status file both failed ends up here too. A silent seat the lobby DOES list gets
    /// <see cref="SilentAfterJoinDetail"/>, and one that recorded its port gets <see cref="ControlBlockedDetail"/>.
    /// </summary>
    /// <remarks>
    /// HONEST ABOUT WHAT THIS IS. It SHRINKS the window; it does not close it. A seat with no CouchCoop in it
    /// runs the game's own startup cloud sync at the game's own startup time, which is inside this deadline — so
    /// stopping it here is not a guarantee that it wrote nothing, only that it stopped long before the 75-second
    /// readiness deadline would have noticed. The text says so, and points at the actual safety net,
    /// <see cref="HostProfileBackup"/>, taken before the first seat of a session is spawned. It describes what that
    /// backup does rather than claiming one was taken: the backup is best-effort and records no outcome this
    /// text could read.
    /// </remarks>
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
    /// Whether <paramref name="code"/> is one of the catch-all native failures — the ones recorded when the seat
    /// could say only that its connection ended.
    /// </summary>
    /// <remarks>
    /// These exist to be OVERWRITTEN. The seat's transport publishes a generic drop before the game reports the
    /// reason behind it, so the generic code wins the race to the row and a plain <c>??=</c> then pins the panel
    /// to "check that game and mod versions match" — advice a player cannot act on, for a refusal that has a real
    /// remedy. A specific code arriving afterwards replaces one of these; nothing replaces a specific one.
    /// </remarks>
    private static bool IsGenericNativeFailure(string? code)
        => code is "native-join-rejected" or "native-disconnected";

    /// <summary>
    /// Which of the host game's own refusals <paramref name="status"/> reports, if any.
    /// </summary>
    /// <remarks>
    /// Two shapes reach here. A seat that was connected and then dropped classifies the reason itself and sends
    /// the code (<see cref="HeadlessDisconnectReason.IsJoinRefusal"/>). A seat the join HANDSHAKE turned away never
    /// gets that far: its only report is the generic network error, with the game's rendered reason as the
    /// detail — so the host reads the detail too. A status that already names a cause of ours is left alone.
    /// </remarks>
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

        // THE SEAT HAS TO SAY IT, every time, and this is where a seat that does not gets stopped. A heartbeat is
        // authenticated, so something is running in that process — but a process that does not declare the cloud
        // isolation is one whose writes reach the host account's save storage, and it is talking to us now rather
        // than in 75 seconds. Restricted to a seat that has named no cause of its own: the two guards report
        // their own terminal failures from BEFORE this declaration can be true (the build guard runs above the
        // isolation guard by design), and their named cause is the better diagnosis in both cases.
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
            // A build mismatch is a terminal failure like any other, but it is NOT a native rejection: the seat
            // never reached the network, and "check that game and mod versions match" is the one next action a
            // player cannot act on. It has a remedy — remove one of the two installed copies of this mod — so it
            // gets its own code and says so. The detail comes from the seat and names the file it loaded.
            //
            // The port guard's refusal is mapped the same way and for the same reason: the seat could not bind
            // the port it was assigned, which is a host-side port conflict with a real remedy (restart the game
            // and free the port), not a game that refused the connection.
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
