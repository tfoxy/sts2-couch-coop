using System.Diagnostics;
using System.Globalization;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Server;

namespace CouchCoop.Mod.Session;

public sealed partial class HeadlessClientManager
{
    /// <summary>
    /// Raise (once) the host-service warning for seat ports a FOREIGN program holds, naming each port and what
    /// answered on it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// THE HOST'S OWN LIVE SEATS ARE NOT SQUATTERS, and the survey cannot tell the difference: it asks the port
    /// whether anything answers, and a seat this host started answers. Every ordinary two-player session would
    /// otherwise raise this warning about itself. The slots with a process of ours are subtracted here rather
    /// than in <c>SurveySeatPortsAsync</c>, whose result feeds slot selection and where a live own seat is
    /// already excluded by its process handle.
    /// </para>
    /// <para>
    /// ONE ROW FOR THE WHOLE SURVEY: <see cref="ConnectionRegistry.ReportHostIssue"/> deduplicates by code, so
    /// repeated joins against the same squatter do not stack rows. The first report's detail is the one the row
    /// keeps.
    /// </para>
    /// </remarks>
    private void ReportForeignSeatPortOwners(IReadOnlyDictionary<int, string> occupiedSeatPorts)
    {
        if (occupiedSeatPorts.Count == 0) return;
        HashSet<int> ours;
        lock (_lock) ours = _processBySlot.Keys.ToHashSet();
        var foreign = occupiedSeatPorts.Where(pair => !ours.Contains(pair.Key)).OrderBy(pair => pair.Key).ToArray();
        if (foreign.Length == 0) return;
        var ports = string.Join("; ", foreign.Select(pair =>
            $"{SlotToPort(pair.Key).ToString(System.Globalization.CultureInfo.InvariantCulture)} ({pair.Value})"));
        ConnectionRegistry.Shared.ReportHostIssue(
            SeatPortOccupiedCode,
            // Word-for-word the English twin of couchcoop_connection_error_seat_port_occupied_{summary,action}, so
            // a copied report and the panel above it never read as two different findings.
            "Another program on this computer is using one of the ports Couch Co-Op gives players.",
            "Co-op still works. Players are routed around that port. Close the other program if a player later "
                + "cannot connect.",
            "Checked before starting a player's game. Ports in this mod's player range that already had an owner, "
                + $"and what answered on them: {ports}. The player who was joining got a free port instead, so "
                + "their join was unaffected. A player whose seat is pinned (a rejoin, or a returning name the "
                + "host's run knows by its seat) cannot be moved, so the same owner would fail that join outright.",
            isWarning: true);
    }

    /// <summary>
    /// Write ONE line per seat process saying how long it took to say anything at all, the first time it does.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the measurement the contact deadline is set from, and it exists because the deadline was chosen
    /// without one. It is the seat's hello (<see cref="HeadlessSeatCloudIsolationGuard"/>) landing, so what it
    /// measures is "spawn → our code is running and has closed the cloud writes" — game boot plus mod init up to
    /// the first patch — on THIS computer. A figure anywhere near
    /// <see cref="DefaultSeatContactTimeoutSeconds"/> means the default is too tight for that machine.
    /// </para>
    /// <para>
    /// One line per seat PROCESS, not per join: a reused seat has spoken long ago, and re-announcing its first
    /// contact on every rejoin would be a number about nothing. Stderr, like the readiness causes beside it.
    /// </para>
    /// </remarks>
    private static void LogFirstContact(OwnedConnection owned, HeadlessConnectionControlSnapshot? status)
    {
        if (owned.FirstContactLogged || status?.Status is not { } first) return;
        owned.FirstContactLogged = true;
        CouchCoopLog.Stderr(
            $"seat first contact slot={owned.Slot} afterMs="
            + ((long)Stopwatch.GetElapsedTime(owned.StartedTicks).TotalMilliseconds)
                .ToString(System.Globalization.CultureInfo.InvariantCulture)
            + $" phase={first.NativePhase} cloudIsolated={first.CloudSaveIsolated}");
    }

    /// <summary>
    /// Write the readiness cause to the host log the first time it becomes this cause, and not again until it
    /// changes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One line per TRANSITION, deliberately: the verdict is recomputed five times a second during a join and
    /// four times a second for as long as a seat lives, and a line per evaluation would be the flood the
    /// godot-log-hygiene rule exists to prevent. What this buys is a diagnosis that is visible WHILE a live leg
    /// is running — the copyable report is the durable record, but nobody can watch one.
    /// </para>
    /// <para>
    /// And silent while nothing is wrong. Every healthy join is "still starting" for its whole 20-60 seconds, so
    /// announcing that on each spawn would be noise in the one file a support report is read from. A transition
    /// BACK to still-starting is logged, because that is a named condition clearing rather than a seat dying,
    /// and the difference is not otherwise recoverable from the log.
    /// </para>
    /// </remarks>
    private static void LogCauseChange(OwnedConnection owned, SeatReadinessVerdictResult verdict)
    {
        var previous = owned.LoggedCause;
        if (previous == verdict.Cause) return;
        owned.LoggedCause = verdict.Cause;
        if (verdict.Cause == SeatReadinessCause.StillStarting && previous is null) return;
        CouchCoopLog.Stderr(
            $"seat readiness slot={owned.Slot} cause={verdict.Cause}: {verdict.Detail}");
    }

    /// <summary>
    /// Everything the host knows about <paramref name="owned"/>'s readiness right now, in the shape
    /// <see cref="SeatReadinessVerdict"/> reads.
    /// </summary>
    private static SeatReadinessFacts ReadinessFacts(
        OwnedConnection owned,
        HeadlessConnectionControlSnapshot? status,
        bool member,
        int expectedPort,
        long startedTicks,
        TimeSpan deadline)
        => new(
            ExpectedPort: expectedPort,
            // The seat's own word for where it is listening. 0 until it has one, which is "not up yet" and must
            // never read as a disagreement — every heartbeat from before this field existed would say 0.
            ReportedPort: status?.Status?.BrowserPort ?? 0,
            // The pre-spawn survey's finding is not carried here: a slot whose port had an owner never got
            // spawned into (AllocateHeadless fails it outright), so by this point the only port evidence left is
            // what the seat itself reports.
            PortOwner: null,
            HostMember: member,
            NativePhase: status?.Status?.NativePhase,
            HeartbeatFresh: status is not null && Fresh(status),
            ListenerResponding: owned.ListenerResponding,
            ProbeFailure: owned.ListenerProbeFailure,
            TcpReachability: owned.ListenerReachability,
            ConnectedBrowserCount: status?.Status?.ConnectedChildBrowserCount ?? 0,
            // The seat's own arrival evidence, straight off the heartbeat. NOT coalesced to 0 when it is
            // missing: null is "the seat has not said", and the verdict that reads this one accuses the
            // player's network, so it must never be reachable by a defaulted field.
            SeatViewerArrivals: status?.Status?.ViewerArrivalCount,
            ElapsedMs: (long)Stopwatch.GetElapsedTime(startedTicks).TotalMilliseconds,
            DeadlineMs: (long)deadline.TotalMilliseconds,
            // Free: the counters ride the snapshot this caller already holds, plus one locked read of the
            // host's own refusal pair. Nothing here touches the disk or the network.
            ControlChannel: DescribeControlChannel(status));

    private bool IsCurrent(OwnedConnection owned)
    {
        lock (_lock) return !_disposed && !_hostExiting && _ownedConnections.GetValueOrDefault(owned.Slot) == owned
            && _processBySlot.GetValueOrDefault(owned.Slot) == owned.Process;
    }

    private static bool Fresh(HeadlessConnectionControlSnapshot snapshot)
        => snapshot.ObservedMonotonicTick is { } at && Stopwatch.GetElapsedTime(at) < TimeSpan.FromSeconds(10);

    /// <summary>
    /// When this host has no fresh word from a seat, look for one the seat left on DISK — and put it through
    /// exactly the door a POSTed status goes through.
    /// </summary>
    /// <remarks>
    /// <para>
    /// WHY. Seen in the field: a seat that had joined the lobby, bound its port and was idling
    /// healthily, whose every status POST to this host was being filtered by something on that computer. The
    /// host could then name the fault but not survive it. The seat writes the same status into its own Godot
    /// user dir once its POST has failed (<see cref="SeatStatusFile"/>), and this is where the host picks it up
    /// — a path with no socket on it, which is the point when the socket is what is in doubt.
    /// </para>
    /// <para>
    /// ONLY WHEN THERE IS NOTHING FRESH, which is by construction the only time the seat has written anything.
    /// A healthy seat's snapshot short-circuits on the first line and this never touches the disk.
    /// </para>
    /// <para>
    /// NOT A PARALLEL PATH: the record goes into <c>HeadlessConnectionControl.Observe</c>, so the sequence rule,
    /// the generation check, the <c>StatusChanged</c> event and every refusal downstream — the cloud-isolation
    /// one included — are the ones that already exist. What this adds ahead of that call is only what the
    /// transport would otherwise have guaranteed: the record is signed with the token THIS host issued, and
    /// written by the process THIS host started (<see cref="BrowserPortFile"/>'s pid rule, for its reason — a
    /// record outlives a killed seat by design).
    /// </para>
    /// <para>
    /// The pid rule compares the seat's own <c>Environment.ProcessId</c> with the process handle this host
    /// holds, so a <c>COUCHCOOP_HEADLESS_WRAPPER</c> that does not <c>exec</c> the game — a QA lever, never a
    /// shipped configuration, and the documented recipes all exec — leaves the host holding the WRAPPER's pid
    /// and no record can match. That costs the fallback, never correctness: the outcome is exactly the
    /// behaviour that shipped before it.
    /// </para>
    /// <para>
    /// THE SEQUENCE IS TRACKED HERE AS WELL AS IN <c>Observe</c>, and that is not redundant. These loops run
    /// four to five times a second while the seat rewrites its file once a second, so re-submitting what has
    /// already been taken would have this host refuse its own reads — and each of those refusals lands on the
    /// process-wide counter that <see cref="DescribeControlChannel"/> reports, i.e. on the exact evidence a
    /// support report reads to tell "nothing arrived" from "this host said no". Observe stays the authority;
    /// this only keeps the host from arguing with itself.
    /// </para>
    /// </remarks>
    private HeadlessConnectionControlSnapshot? ObserveSeatStatusFile(
        OwnedConnection owned, HeadlessConnectionControlSnapshot? current)
    {
        if (!OverdueForAStatus(current)) return current;
        if (owned.SeatStatusFilePath is not { } path) return current;
        var status = SeatStatusFile.Read(path, owned.Token, ProcessId(owned.Process), owned.Generation);
        if (status is null) return current;
        var previous = Volatile.Read(ref owned.LastFileSequence);
        if (status.Sequence <= previous
            || Interlocked.CompareExchange(ref owned.LastFileSequence, status.Sequence, previous) != previous)
        {
            return current;
        }

        HeadlessConnectionControl.Shared.Observe(
            owned.Token, owned.Generation, status, HeadlessStatusChannel.File);
        return HeadlessConnectionControl.Shared.Snapshot(owned.Slot, owned.Generation) ?? current;
    }

    /// <summary>
    /// Whether this seat is late enough with a status that it is worth looking on disk for one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A seat heartbeats once a second, so two seconds means "a report that should have arrived has not". A
    /// healthy session therefore never reads the disk at all, which is the cost this whole fallback had to
    /// stay inside.
    /// </para>
    /// <para>
    /// DELIBERATELY NOT <see cref="Fresh"/>, which is ten seconds. Ten is the window after which a joined seat
    /// is failed as <c>child-status-lost</c> — so reading the file only once the snapshot had aged out of it
    /// would leave a seat the fallback is CARRYING permanently one read away from being killed, and would drive
    /// every verdict, notice and panel row off status up to ten seconds old. The two intervals answer different
    /// questions: this one is "should I look?", that one is "is this seat gone?".
    /// </para>
    /// </remarks>
    private static bool OverdueForAStatus(HeadlessConnectionControlSnapshot? snapshot)
        => snapshot?.ObservedMonotonicTick is not { } at
            || Stopwatch.GetElapsedTime(at) >= TimeSpan.FromSeconds(2);

    private void ApplyToAttempt(Guid sessionId, OwnedConnection expected, Action<ConnectionRegistry> action)
    {
        BrowserAttempt? attempt;
        lock (_lock)
        {
            if (_ownedConnections.GetValueOrDefault(expected.Slot) != expected
                || _processBySlot.GetValueOrDefault(expected.Slot) != expected.Process
                || !_browserAttempts.TryGetValue(sessionId, out attempt)
                || attempt.Slot != expected.Slot
                || attempt.Generation != expected.Generation)
                return;
        }
        ConnectionRegistry.Shared.ForAttempt(sessionId, attempt.AttemptId, action);
    }

    private void OnChildStatus(HeadlessConnectionControlSnapshot snapshot)
    {
        var status = snapshot.Status;
        // Observe has already refreshed authenticated liveness, and the shared-relay subscriber still wakes
        // its monitor. Healthy reports need no synchronous manager work: both readiness paths already advance
        // Joining. Taking _lock here makes every ordinary heartbeat wait for another seat's profile seeding
        // and process launch, delaying its HTTP reply past the control deadline. Keep failures synchronous so
        // their cause is retained before the reporting child can exit.
        if (status is { CloudSaveIsolated: true }
            && string.IsNullOrEmpty(status.ErrorCode)
            && string.IsNullOrEmpty(status.ErrorDetail)
            && !status.NativePhase.Equals("Failed", StringComparison.OrdinalIgnoreCase)
            && !status.NativePhase.Equals("Disconnected", StringComparison.OrdinalIgnoreCase))
            return;

        OwnedConnection? owned;
        Guid[] clients;
        lock (_lock)
        {
            owned = _ownedConnections.GetValueOrDefault(snapshot.Slot);
            if (owned is null || owned.Generation != snapshot.Generation) return;
            clients = _browserAttempts.Where(p => p.Value.Slot == owned.Slot && p.Value.Generation == owned.Generation).Select(p => p.Key).ToArray();
        }
        if (SetTerminalFailure(owned, status))
        {
            var failure = owned.Failure!;
            foreach (var id in clients) ApplyToAttempt(id, owned, registry => registry.Fail(id, failure.Code, failure.Summary, failure.Action, failure.Detail));
        }
        else if (status?.NativePhase == "Connecting")
            foreach (var id in clients) ApplyToAttempt(id, owned, registry => registry.Advance(id, ConnectionStage.Joining));
    }

    public async Task FinishReportedFailureAsync(Guid sessionId)
    {
        OwnedConnection? owned;
        lock (_lock)
        {
            owned = _browserAttempts.TryGetValue(sessionId, out var attempt) ? _ownedConnections.GetValueOrDefault(attempt.Slot) : null;
        }
        if (owned is not null && IsCurrent(owned))
        {
            SetTerminalFailure(owned, HeadlessConnectionControl.Shared.Snapshot(owned.Slot, owned.Generation)?.Status);
            if (owned.Process is not null && ProcessExited(owned.Process))
                owned.Failure ??= ProcessExitedIssue(owned.Process);
        }
        if (owned?.Failure is not null) await StopFailedConnectionAsync(owned).ConfigureAwait(false);
        else if (owned?.Logs is not null && ConnectionRegistry.Shared.Snapshot().Rows
                     .Any(row => row.Id == sessionId && row.Issue is not null))
        {
            // Capture the affected process before disconnect releases its slot for reuse. A browser failure
            // must not stop a healthy process that still serves another browser or an active run.
            var logs = await owned.Logs.ReadErrorsAsync().ConfigureAwait(false);
            ApplyToAttempt(sessionId, owned, registry =>
            {
                foreach (var log in logs) registry.AttachLogExcerpt(sessionId, log.Source, log.Text, log.Status);
            });
        }
    }

    private async Task MonitorConnectionAsync(OwnedConnection owned)
    {
        try
        {
            while (IsCurrent(owned))
            {
                var status = ObserveSeatStatusFile(
                    owned, HeadlessConnectionControl.Shared.Snapshot(owned.Slot, owned.Generation));
                var native = status?.Status;
                SetTerminalFailure(owned, native);
                var member = (_monitorMembershipProbe ?? _membershipProbe!)(SlotToNetId(owned.Slot));
                // The same four-cause verdict the join wait uses, kept running after the redirect. This is the
                // only place the NETWORK PATH cause can be reached: the join returns as soon as the host itself
                // can reach the seat, so "the seat is up, the host can talk to it, and no viewer ever arrived"
                // is only observable from here. A port disagreement is terminal on this side too — it means the
                // browser is being pointed at an address this seat does not serve.
                var verdict = SeatReadinessVerdict.Describe(ReadinessFacts(
                    owned, status, member, SlotToPort(owned.Slot), owned.StartedTicks, TimeSpan.Zero));
                LogCauseChange(owned, verdict);
                Guid[] clients;
                lock (_lock) clients = _browserAttempts.Where(p => p.Value.Slot == owned.Slot && p.Value.Generation == owned.Generation).Select(p => p.Key).ToArray();
                // TELL THE PLAYER, not just the panel. Every other consumer of this verdict stops at the HOST —
                // the log line above, the registry diagnostic below, and the copyable report behind it — and the
                // one person who could act on the cause, the viewer whose seat it is, has only ever seen a
                // spinner. That is worst for the network-path cause, which is reachable only here and describes
                // a device that was handed a port it cannot open. Deliberately ABOVE the failure bail below, so
                // a port conflict (which kills this seat on this very tick) still reaches the browser before its
                // seat goes away. The speaker decides whether this cause is worth saying yet; the hub decides
                // who has not already been told, and can neither block nor fault this loop.
                // …AND THE HOST'S OWN ROW, from this same decision. Before this, the panel had no path to the
                // verdict at all: it inferred a cause of its own from the seat's child-browser count and called a
                // viewer who never arrived a lost browser tab, while the phone in that player's hand was being
                // told — correctly — that its network path was blocked. Reading the speaker's answer rather than
                // the verdict directly is what keeps the two surfaces identical: one settling delay, one
                // withdrawal, one moment. `null` means "nothing to say", and withdraws the row as it withdraws
                // the phone's notice. A WARNING, never a failure — the seat is alive and the join completed.
                var notice = owned.Notice.Observe(verdict);
                var condition = notice is null ? null : verdict.Issue;
                foreach (var id in clients)
                {
                    SeatNoticeHub.Shared.Publish(id, notice);
                    ApplyToAttempt(id, owned, registry => registry.ReportSeatCondition(id, condition));
                }
                if (verdict.Cause == SeatReadinessCause.PortConflict) owned.Failure ??= verdict.Issue;
                if (owned.Process!.HasExited)
                    owned.Failure ??= ProcessExitedIssue(owned.Process);
                if (owned.HasJoined && status is not null && !Fresh(status))
                    owned.Failure ??= new("child-status-lost", "The client game stopped responding to the host.",
                        "Retry the connection. Copy this report if the client becomes unresponsive again.", "No authenticated child heartbeat arrived for 10 seconds.");
                if (owned.Failure is not null) { await StopFailedConnectionAsync(owned).ConfigureAwait(false); return; }
                foreach (var id in clients)
                {
                    ApplyToAttempt(id, owned, registry =>
                    {
                        if (native?.NativePhase.Equals("Connecting", StringComparison.OrdinalIgnoreCase) == true)
                            registry.Advance(id, ConnectionStage.Joining);
                        // Only while something is actually diagnosable. The verdict's elapsed figure changes every
                        // second, so recording it unconditionally would bump the registry revision (and repaint the
                        // panel) once a second for every connected seat, for the whole session — and say nothing.
                        // A seat with a browser attached always classifies as "still starting", so this is silent
                        // the moment the join succeeds.
                        if (verdict.Cause != SeatReadinessCause.StillStarting)
                            registry.RecordDiagnostic(id, "view readiness", verdict.Detail);
                        registry.SetReadiness(id, member, native?.ConnectedChildBrowserCount > 0);
                        registry.NoticeSlowView(id);
                    });
                }
                await Task.Delay(250).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            if (!IsCurrent(owned)) return;
            owned.Failure ??= new("process-monitor-failed", "The host could not monitor the client game.",
                "Retry the connection and copy this report if it repeats.", exception.ToString());
            await StopFailedConnectionAsync(owned).ConfigureAwait(false);
        }
    }

    private Task StopFailedConnectionAsync(OwnedConnection owned)
    {
        lock (_lock)
        {
            if (_connectionCleanup.TryGetValue(owned.Slot, out var cleanup)) return cleanup;
            if (!IsCurrent(owned)) return Task.CompletedTask;
            var task = Task.Run(() => CleanupFailedConnectionAsync(owned));
            _connectionCleanup[owned.Slot] = task;
            return task;
        }
    }

    private async Task CleanupFailedConnectionAsync(OwnedConnection owned)
    {
        Guid[] clients;
        lock (_lock) clients = _browserAttempts.Where(p => p.Value.Slot == owned.Slot && p.Value.Generation == owned.Generation).Select(p => p.Key).ToArray();
        var issue = owned.Failure!;
        foreach (var id in clients) ApplyToAttempt(id, owned, registry => registry.Fail(id, issue.Code, issue.Summary, issue.Action, issue.Detail));
        var started = Stopwatch.GetTimestamp();
        HeadlessConnectionControl.Shared.RequestShutdown(owned.Slot, owned.Generation);
        try { owned.Process!.RequestGracefulStop(); }
        catch { /* The control request and bounded hard-kill fallback still cover a failed signal. */ }
        var forced = false;
        Exception? killFailure = null;
        try
        {
            while (IsCurrent(owned) && !owned.Process!.HasExited && Stopwatch.GetElapsedTime(started) < SeatShutdownGrace)
                await Task.Delay(100).ConfigureAwait(false);
            if (IsCurrent(owned) && !owned.Process!.HasExited)
            {
                try
                {
                    owned.Process.Kill();
                    forced = true;
                    var killStarted = Stopwatch.GetTimestamp();
                    while (!owned.Process.HasExited && Stopwatch.GetElapsedTime(killStarted) < TimeSpan.FromSeconds(1))
                        await Task.Delay(25).ConfigureAwait(false);
                    if (!owned.Process.HasExited)
                        killFailure = new InvalidOperationException("The forced shutdown request did not terminate the client process.");
                }
                catch (Exception exception)
                {
                    killFailure = exception;
                }
            }
            var logs = owned.Logs is null
                ? new[] { new ConnectionLogExcerpt("host", "unavailable", "The attempt log path was unavailable."), new ConnectionLogExcerpt("client", "unavailable", "The attempt log path was unavailable.") }
                : await owned.Logs.ReadErrorsAsync().ConfigureAwait(false);
            foreach (var id in clients)
            {
                ApplyToAttempt(id, owned, registry =>
                {
                    registry.RecordDiagnostic(id, "cleanup", forced ? $"Forced exit after the {SeatShutdownGrace.TotalSeconds.ToString(CultureInfo.InvariantCulture)}-second graceful shutdown deadline." : "Client exited before the forced shutdown deadline.");
                    foreach (var log in logs) registry.AttachLogExcerpt(id, log.Source, log.Text, log.Status);
                    if (killFailure is not null) registry.RecordDiagnostic(id, "cleanupKillFailed", killFailure.ToString());
                });
            }
            if (killFailure is not null)
            {
                // Retain ownership when termination is indeterminate. Removing the handle would allow another
                // child to launch on this seat while the old process might still own its network peer.
                QuarantineLocked(owned, killFailure.Message);
                return;
            }
            // A concurrent release or hosting teardown can retire this generation while logs are read.
            if (!IsCurrent(owned)) return;
            // Keep the slot reserved until its peer has been removed and log capture has completed.
            try { _evictStalePeer?.Invoke(SlotToNetId(owned.Slot)); }
            catch (Exception exception)
            {
                foreach (var id in clients) ApplyToAttempt(id, owned, registry => registry.RecordDiagnostic(id, "peerCleanup", exception.ToString()));
                QuarantineLocked(owned, $"The host could not remove the prior network peer: {exception.Message}");
                return;
            }
            lock (_lock)
            {
                if (IsCurrent(owned))
                {
                    ClearQuarantineLocked(owned);
                    foreach (var id in _sessionToSlot.Where(p => p.Value == owned.Slot).Select(p => p.Key).ToArray()) _sessionToSlot.Remove(id);
                    RemoveNameForSlotLocked(owned.Slot);
                    ShutdownSlotLocked(owned.Slot, graceful: false);
                }
            }
        }
        finally { lock (_lock) _connectionCleanup.Remove(owned.Slot); }
    }

    internal void EndHosting()
    {
        lock (_lock)
        {
            foreach (var slot in _processBySlot.Keys.ToArray()) ShutdownSlotLocked(slot, graceful: false);
            _sessionToSlot.Clear(); _nameToSlot.Clear(); _detachedSlots.Clear(); _browserAttempts.Clear();
            _pendingPeerCleanup.Clear();
        }
    }

    private async Task CleanupExitedConnectionsAsync(CancellationToken ct)
    {
        OwnedConnection[] exited;
        lock (_lock)
        {
            exited = _ownedConnections.Values.Where(owned => owned.Process is not null && ProcessExited(owned.Process)).ToArray();
            foreach (var owned in exited) owned.Failure ??= ProcessExitedIssue(owned.Process!);
        }

        foreach (var owned in exited)
            await StopFailedConnectionAsync(owned).WaitAsync(ct).ConfigureAwait(false);
    }
}
