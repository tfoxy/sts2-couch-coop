using System.Diagnostics;
using System.Globalization;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Server;

namespace CouchCoop.Mod.Session;

public sealed partial class HeadlessClientManager
{
    /// <summary>
    /// Reports occupied ports after excluding the host's seats, whose listeners also answer the survey.
    /// The registry deduplicates the warning by issue code.
    /// </summary>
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
    /// Logs elapsed startup time through the first accepted status once per seat process so the host can
    /// compare it with the contact deadline. A reused seat keeps its original timing.
    /// </summary>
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
    /// Logs readiness changes once per transition to keep repeated checks from flooding the log.
    /// Initial startup is quiet. A return to starting is logged when a previous cause clears.
    /// </summary>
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
            // Zero means the seat has not reported a bound port.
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
            && _processBySlot.GetValueOrDefault(owned.Slot) == owned.Process
            && !_runFinishedCleanup.ContainsKey(owned.Slot);
    }

    private static bool Fresh(HeadlessConnectionControlSnapshot snapshot)
        => snapshot.ObservedMonotonicTick is { } at && Stopwatch.GetElapsedTime(at) < TimeSpan.FromSeconds(10);

    /// <summary>
    /// Reads fallback status when reports are overdue or the process has exited, and submits it through the ordinary control path.
    /// Authenticate the file against the current seat token, process and generation. Skip already submitted
    /// sequences so repeated reads do not inflate refusal counts.
    /// </summary>
    private HeadlessConnectionControlSnapshot? ObserveSeatStatusFile(
        OwnedConnection owned, HeadlessConnectionControlSnapshot? current, bool processExited = false)
    {
        if (!processExited && !OverdueForAStatus(current)) return current;
        if (owned.SeatStatusFilePath is not { } path) return current;
        // An exit can be observed by both the monitor and browser teardown. Neither may declare a failure
        // while the other is submitting the final status. This gate is used only on the fallback path.
        lock (owned.StatusFileGate)
        {
            current = HeadlessConnectionControl.Shared.Snapshot(owned.Slot, owned.Generation) ?? current;
            if (!processExited && !OverdueForAStatus(current)) return current;
            var status = SeatStatusFile.Read(path, owned.Token, ProcessId(owned.Process), owned.Generation);
            if (status is null || status.Sequence <= owned.LastFileSequence || status.Sequence <= current?.Status?.Sequence)
                return current;
            owned.LastFileSequence = status.Sequence;
            HeadlessConnectionControl.Shared.Observe(
                owned.Token, owned.Generation, status, HeadlessStatusChannel.File);
            return HeadlessConnectionControl.Shared.Snapshot(owned.Slot, owned.Generation) ?? current;
        }
    }

    private void NoteProcessExit(OwnedConnection owned)
    {
        if (owned.Process is not { } process || !ProcessExited(process) || !IsCurrent(owned)) return;
        // The final POST may have failed just after a healthy heartbeat. Recover the authenticated final
        // status before deciding that the process exited unexpectedly, even if that heartbeat is still fresh.
        var status = ObserveSeatStatusFile(owned,
            HeadlessConnectionControl.Shared.Snapshot(owned.Slot, owned.Generation), processExited: true);
        if (status?.Status?.ErrorCode == HeadlessDisconnectReason.RunFinishedCode)
            SetTerminalFailure(owned, status.Status);
        if (IsCurrent(owned)) owned.Failure ??= ProcessExitedIssue(process);
    }

    /// <summary>
    /// Looks for fallback status when there is no report or the last one is overdue, before liveness expires.
    /// </summary>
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
        _seatNames.Observe(snapshot);
        var status = snapshot.Status;
        // Healthy reports already refresh liveness and notify the relay monitor. Skip the launch lock so the
        // HTTP reply can proceed. Handle failures synchronously to retain the cause before the seat exits.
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
        if (SetTerminalFailure(owned, status) && owned.Failure is { } failure)
        {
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
            NoteProcessExit(owned);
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
                if (!IsCurrent(owned)) return;
                var member = (_monitorMembershipProbe ?? _membershipProbe!)(SlotToNetId(owned.Slot));
                // Keep diagnosing after handoff because the browser path can fail after the host reaches the seat.
                var verdict = SeatReadinessVerdict.Describe(ReadinessFacts(
                    owned, status, member, SlotToPort(owned.Slot), owned.StartedTicks, TimeSpan.Zero));
                LogCauseChange(owned, verdict);
                Guid[] clients;
                lock (_lock) clients = _browserAttempts.Where(p => p.Value.Slot == owned.Slot && p.Value.Generation == owned.Generation).Select(p => p.Key).ToArray();
                // The browser notice and host row share the same settling delay and clear together.
                // Publish before terminal cleanup so a port conflict can still reach the browser.
                var notice = owned.Notice.Observe(verdict);
                var condition = notice is null ? null : verdict.Issue;
                foreach (var id in clients)
                {
                    SeatNoticeHub.Shared.Publish(id, notice);
                    ApplyToAttempt(id, owned, registry => registry.ReportSeatCondition(id, condition));
                }
                if (verdict.Cause == SeatReadinessCause.PortConflict) owned.Failure ??= verdict.Issue;
                NoteProcessExit(owned);
                if (!IsCurrent(owned)) return;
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
                        // Record a cause only when there is one to report. Elapsed time would otherwise
                        // keep changing the registry and refreshing the host panel.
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
            if (_runFinishedCleanup.TryGetValue(owned.Slot, out var finished)) return finished;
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
        var started = Stopwatch.GetTimestamp();
        var forced = false;
        Exception? killFailure = null;
        try
        {
            if (!IsCurrent(owned) || owned.Failure is not { } issue) return;
            foreach (var id in clients) ApplyToAttempt(id, owned, registry => registry.Fail(id, issue.Code, issue.Summary, issue.Action, issue.Detail));
            HeadlessConnectionControl.Shared.RequestShutdown(owned.Slot, owned.Generation);
            try { owned.Process!.RequestGracefulStop(); }
            catch { /* The control request and bounded hard-kill fallback still cover a failed signal. */ }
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
                    foreach (var id in _sessionToSlot.Where(p => p.Value == owned.Slot).Select(p => p.Key).ToArray()) RemoveSeatBindingLocked(id);
                    RemoveNameForSlotLocked(owned.Slot);
                    ShutdownSlotLocked(owned.Slot, graceful: false);
                }
            }
        }
        finally { lock (_lock) _connectionCleanup.Remove(owned.Slot); }
    }

    internal void EndHosting(bool runFinished = false)
    {
        lock (_lock)
        {
            foreach (var slot in _processBySlot.Keys.ToArray())
            {
                if (runFinished) BeginRunFinishedLocked(slot);
                else ShutdownSlotLocked(slot, graceful: false);
            }
            _sessionToSlot.Clear(); _sessionSeatBindings.Clear(); _nameToSlot.Clear(); _unclaimedSeatNames.Clear(); _detachedSlots.Clear(); _browserAttempts.Clear();
            _pendingPeerCleanup.Clear();
        }
    }

    private async Task CleanupExitedConnectionsAsync(CancellationToken ct)
    {
        OwnedConnection[] exited;
        lock (_lock)
        {
            exited = _ownedConnections.Values.Where(owned => IsCurrent(owned) && owned.Process is not null && ProcessExited(owned.Process)).ToArray();
        }

        foreach (var owned in exited)
        {
            NoteProcessExit(owned);
            await StopFailedConnectionAsync(owned).WaitAsync(ct).ConfigureAwait(false);
        }
    }
}
