using System.Diagnostics;
using System.Security.Cryptography;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Server;

namespace CouchCoop.Mod.Session;

public sealed partial class HeadlessClientManager
{
    private readonly Dictionary<int, OwnedConnection> _ownedConnections = [];
    private readonly Dictionary<Guid, BrowserAttempt> _browserAttempts = [];
    private readonly Dictionary<int, Task> _connectionCleanup = [];
    private Func<ulong, bool>? _membershipProbe;
    // What the monitor asks once a seat has joined; null means the join-wait probe above. Separate because the
    // monitor asks every 250 ms for the seat's whole life, so it can use a cheaper question than lobby membership.
    private Func<ulong, bool>? _monitorMembershipProbe;
    private Func<int>? _controlPort;
    private long _processGeneration;

    internal void ConfigureConnectionMonitoring(
        Func<ulong, bool> membershipProbe, Func<int> controlPort, Func<ulong, bool>? monitorMembershipProbe = null)
    {
        HeadlessConnectionControl.Shared.StatusChanged -= OnChildStatus;
        HeadlessConnectionControl.Shared.StatusChanged += OnChildStatus;
        _membershipProbe = membershipProbe;
        _monitorMembershipProbe = monitorMembershipProbe;
        _controlPort = controlPort;
    }

    /// <param name="hostFacts">
    /// The lobby cap and run presence the caller has ALREADY read for this join (the join handler reads them in the same
    /// hop as the roster its spawn decision is made on), so this entry point does not ask the game again. Null keeps the
    /// manager's own probes, which is what every caller without a join in hand (a test, a standalone server) uses. A
    /// manager that was given no probe stays unprobed either way: the stock three seats and no run refusal.
    /// </param>
    public async Task<int?> EnsureHeadlessAsync(Guid sessionId, string? displayName, CancellationToken ct,
        bool allowNewSlot = true, Action<ulong, string?>? onSlotBound = null, ulong? targetNetId = null,
        JoinSeatFacts? hostFacts = null)
    {
        Task[] cleanup;
        lock (_lock)
        {
            if (_disposed || _hostExiting) return null;
            cleanup = _connectionCleanup.Values.ToArray();
        }
        await Task.WhenAll(cleanup).WaitAsync(ct).ConfigureAwait(false);
        await CleanupExitedConnectionsAsync(ct).ConfigureAwait(false);
        ConnectionRegistry.Shared.ConfigureView(sessionId, requiresChild: true, reused: true);
        var launchLogs = ConnectionAttemptLogs.CaptureStart(ConnectionRegistry.HostLogPath, null);
        // BEFORE ANY SEAT PROCESS OF THIS SESSION CAN EXIST, copy the host's own save profile aside — the last
        // line of defence behind SeatCloudSaveIsolationPatch, and the only one that survives a seat which never
        // loads our code at all (a refused lane, an assembly conflict, the loader's blanket catch). Once per host
        // process, synchronous, and best-effort to the point of being unable to fail a join.
        //
        // HERE, AND NOT AT THE SPAWN, for the same reason the three probes below are here: _lock is taken by the
        // game's MAIN THREAD on every screen change, and a whole profile copy inside it is the room-load freeze
        // all over again. This needs no slot and nothing the lock protects, so it has no business under it. The
        // trade — this entry is also reached by joins that reuse or are refused — is argued in EnsureForThisHostOnce.
        HostProfileBackup.EnsureForThisHostOnce();
        // ALL THREE of these are settled BEFORE _lock is taken, and for the same reason: the MaxSlot probe marshals
        // to the game's main thread (RunInProgress is a plain typed read today, but is an injected probe and keeps
        // the same discipline), and the port survey can block on a dropped packet. The main thread takes _lock on
        // every screen change, so any of them evaluated under it stalls (the cap probe deadlocks) the game.
        // A join that already read the cap and run presence hands them in (hostFacts), and then nothing here asks the
        // game again: one read per join instead of one for the join context and one for each probe.
        var maxSlot = hostFacts is { } knownCap && _maxSeatsProbe is not null
            ? MaxSlotFromCap(knownCap.MaxCouchSeats)
            : MaxSlot;
        var runInProgress = hostFacts is { } knownRun && _runInProgressProbe is not null
            ? knownRun.RunInProgress
            : RunInProgress;
        RetryPendingPeerCleanup();
        // The standalone manager used by allocation tests has no game roster observer.
        var routeMode = _supportsSharedRelay ? SeatBrowserRouteMode.Shared : SeatBrowserRouteMode.Direct;
        var occupiedSeatPorts = routeMode == SeatBrowserRouteMode.Direct
            ? await SurveySeatPortsAsync(maxSlot, displayName, targetNetId, ct).ConfigureAwait(false)
            : new Dictionary<int, string>();
        foreach (var (occupiedSlot, owner) in occupiedSeatPorts)
        {
            ConnectionRegistry.Shared.RecordDiagnostic(sessionId, $"seat port {SlotToPort(occupiedSlot)}", owner);
        }
        // The diagnostic above lands on the joining player's own row, whose entire detail surface is hidden while
        // that row has no issue — so on the success this survey usually produces (the player is simply routed to
        // the next port) the host was never told anything at all. Raise it where it can be seen.
        ReportForeignSeatPortOwners(occupiedSeatPorts);
        HeadlessAllocation? allocation;
        try
        {
            allocation = AllocateHeadless(
                sessionId, displayName, ct, maxSlot, occupiedSeatPorts, runInProgress, allowNewSlot, onSlotBound,
                routeMode,
                targetNetId);
        }
        catch
        {
            foreach (var log in await launchLogs.ReadErrorsAsync().ConfigureAwait(false))
                ConnectionRegistry.Shared.AttachLogExcerpt(sessionId, log.Source, log.Text, log.Status);
            throw;
        }
        var port = allocation?.Port;
        if (port is null)
        {
            foreach (var log in await launchLogs.ReadErrorsAsync().ConfigureAwait(false))
                ConnectionRegistry.Shared.AttachLogExcerpt(sessionId, log.Source, log.Text, log.Status);
            return null;
        }
        var slot = (port.Value - HostPort) / PortStep;
        if (_membershipProbe is null) return allocation!.NewProcess
            ? await WaitForReadyAsync(slot, sessionId, ct).ConfigureAwait(false) : port;
        OwnedConnection? owned;
        var unusable = false;
        lock (_lock)
        {
            if (!_ownedConnections.TryGetValue(slot, out owned) || !_processBySlot.TryGetValue(slot, out var process)) return null;
            owned.Process = process;
            if (owned.Quarantined)
                unusable = true;
            else if (ProcessExited(process))
            {
                owned.Failure ??= ProcessExitedIssue(process);
                unusable = true;
            }
            else
            {
                _browserAttempts[sessionId] = new(slot, owned.Generation, ConnectionRegistry.Shared.AttemptId(sessionId));
                if (owned.RouteMode == SeatBrowserRouteMode.Direct && !owned.MonitorStarted)
                {
                    owned.MonitorStarted = true;
                    _ = Task.Run(() => MonitorConnectionAsync(owned));
                }
            }
        }
        if (unusable)
        {
            if (owned!.Quarantined)
            {
                ConnectionRegistry.Shared.Fail(sessionId, "seat-cleanup-pending",
                    "A previous client process still owns this seat.",
                    "Wait for that process to exit, or restart the host before retrying.", owned.QuarantineReason);
            }
            else await StopFailedConnectionAsync(owned).ConfigureAwait(false);
            return null;
        }
        ConnectionRegistry.Shared.BindProcess(sessionId, owned.Process.Id, owned.Generation);
        ConnectionRegistry.Shared.BindLogs(sessionId, owned.Logs);
        ConnectionRegistry.Shared.RecordDiagnostic(sessionId, "process", $"pid={owned.Process.Id}; slot={slot}; generation={owned.Generation}; netId={SlotToNetId(slot)}");
        if (owned.RouteMode == SeatBrowserRouteMode.Shared)
            return await WaitForSharedReadyAsync(owned, sessionId, port.Value, ct).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        var deadline = SeatReadyTimeout;
        // The second, much shorter deadline: not "is this seat usable yet" but "is OUR CODE in it at all". See
        // DefaultSeatContactTimeoutSeconds, including what it does NOT guarantee.
        var contactDeadline = SeatContactTimeout;
        // The verdict is rebuilt from the host's own facts on every pass and replaces the one sentence that used
        // to end in "child HTTP listener: not responding" for three unrelated causes. See SeatReadinessVerdict.
        var verdict = SeatReadinessVerdict.Describe(
            ReadinessFacts(owned, null, member: false, port.Value, started, deadline));
        while (Stopwatch.GetElapsedTime(started) < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent(owned)) return null;
            if (owned.Failure is not null || owned.Quarantined) { await StopFailedConnectionAsync(owned).ConfigureAwait(false); return null; }
            var status = HeadlessConnectionControl.Shared.Snapshot(slot, owned.Generation);
            // ABOVE first contact and above the contact deadline below, so a seat whose POST never lands is
            // still HEARD — by file — inside the window that would otherwise kill it. See ObserveSeatStatusFile.
            status = ObserveSeatStatusFile(owned, status);
            LogFirstContact(owned, status);
            var member = _membershipProbe(SlotToNetId(slot));
            // NOT ONE WORD from this process, well past the point where our own guard says hello, and the
            // rest of the readiness deadline buys nothing. WHICH failure that is turns first on
            // whether the host's lobby has this seat, so the membership probe above moved ahead of it:
            //   * a member — CouchCoop DID run: only CommandLineOverridePatch could have made it join, and the
            //     cloud isolation guard runs before that patch and exits on failure, so the saves are provably
            //     covered. See SeatSilentAfterJoinCode for why saying otherwise here would be a false alarm.
            //   * NOT a member — and that is NOT proof that nothing of ours ran. Membership proves CouchCoop; its
            //     absence proves nothing, because a seat joins only after the game's own asset preload, and on a
            //     slow machine a perfectly healthy seat is still outside the lobby at this deadline. So the seat's
            //     own port record is asked first: only our browser server writes it, and only after the guard.
            //     Without one, this is a game holding the account's Steam Cloud save storage with no protection
            //     this host can confirm — the exposure the deadline exists to cut short.
            // Either way the evidence is gathered rather than assumed — see ClassifySilentSeatAsync.
            if (status?.Status is null && Stopwatch.GetElapsedTime(started) >= contactDeadline)
            {
                owned.Failure ??= await ClassifySilentSeatAsync(owned, port.Value, member, contactDeadline, ct)
                    .ConfigureAwait(false);
                await StopFailedConnectionAsync(owned).ConfigureAwait(false);
                return null;
            }
            var fresh = status is not null && Fresh(status);
            verdict = SeatReadinessVerdict.Describe(ReadinessFacts(owned, status, member, port.Value, started, deadline));
            ApplyToAttempt(sessionId, owned, registry => registry.RecordDiagnostic(sessionId, "join readiness", verdict.Detail));
            LogCauseChange(owned, verdict);
            if (verdict.Cause == SeatReadinessCause.PortConflict)
            {
                // The seat says it bound a port that is not the one we hand the browser. Nothing downstream can
                // recover from that, and waiting out the deadline would only turn a one-second answer into a
                // 75-second one — this is the backstop that makes any imprecision in the pre-spawn survey
                // harmless. See SeatReadinessVerdict.PortTakenCode.
                owned.Failure ??= verdict.Issue;
                await StopFailedConnectionAsync(owned).ConfigureAwait(false);
                return null;
            }
            if (status?.Status?.NativePhase.Equals("Connecting", StringComparison.OrdinalIgnoreCase) == true)
                ApplyToAttempt(sessionId, owned, registry => registry.Advance(sessionId, ConnectionStage.Joining));
            if (member && status?.Status is { NativePhase: "Connecting" or "starting" } && fresh)
            {
                var probe = await _readinessProbe(port.Value, ct).ConfigureAwait(false);
                // Retained on the connection so the monitor below can keep naming the cause after this loop has
                // returned — that is the only place the network-path verdict can be reached.
                owned.ListenerResponding = probe.Responding;
                owned.ListenerProbeFailure = probe.Failure;
                owned.ListenerReachability = probe.Reachability;
                verdict = SeatReadinessVerdict.Describe(ReadinessFacts(owned, status, member, port.Value, started, deadline));
                ApplyToAttempt(sessionId, owned, registry => registry.RecordDiagnostic(sessionId, "join readiness", verdict.Detail));
                LogCauseChange(owned, verdict);
                if (!probe.Responding)
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    continue;
                }
                // The probe above is awaited, and a file-fed seat's freshness is only ever as new as this host's
                // last read — so re-read here too, or a slow probe could leave the redirect gated on a status
                // that went stale while nothing was wrong.
                var afterProbe = ObserveSeatStatusFile(
                    owned, HeadlessConnectionControl.Shared.Snapshot(slot, owned.Generation));
                if (!IsCurrent(owned) || owned.Quarantined) return null;
                SetTerminalFailure(owned, afterProbe?.Status);
                if (ProcessExited(owned.Process!)) owned.Failure ??= ProcessExitedIssue(owned.Process!);
                if (owned.Failure is not null)
                {
                    await StopFailedConnectionAsync(owned).ConfigureAwait(false);
                    return null;
                }
                if (afterProbe is null || !Fresh(afterProbe) || !_membershipProbe(SlotToNetId(slot)))
                {
                    // Readiness can change while HTTP is awaited. Keep waiting within the existing deadline;
                    // missing readiness is not a confirmed failure and cannot enter terminal cleanup.
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    continue;
                }
                owned.HasJoined = true;
                // A SUCCESSFUL join says how it was heard, and only when that is worth saying. This sentence
                // replaces the verdict detail that carried the evidence tail, so a machine whose direct report
                // is blocked — and whose join therefore rests entirely on the file fallback — would otherwise
                // produce a report indistinguishable from a healthy one. Nothing is added on the healthy path.
                var carriedByFile = afterProbe!.LastChannel == HeadlessStatusChannel.File;
                ApplyToAttempt(sessionId, owned, registry => registry.RecordDiagnostic(sessionId, "join readiness",
                    "Host lobby membership, live owned process, authenticated child heartbeat and child HTTP listener confirmed."
                    + (carriedByFile ? " " + DescribeControlChannel(afterProbe) + "." : string.Empty)));
                ApplyToAttempt(sessionId, owned, registry => registry.SetReadiness(sessionId, true, afterProbe!.Status!.ConnectedChildBrowserCount > 0));
                return port;
            }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        // The deadline names the cause it actually observed rather than always saying "startup timeout": a
        // blocked loopback and a seat that was merely slow produced byte-identical text before this.
        owned.Failure ??= verdict.Issue;
        await StopFailedConnectionAsync(owned).ConfigureAwait(false);
        return null;
    }

    private void PrepareConnectionLocked(int slot, Guid sessionId, SeatBrowserRouteMode routeMode)
    {
        if (_membershipProbe is null) return;
        var owned = new OwnedConnection(slot, ++_processGeneration, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), _seatNoticeTime)
        {
            RouteMode = routeMode,
            RouteId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
            PipeName = SeatBrowserPipe.EndpointFor("CCSeat" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16))),
        };
        _ownedConnections[slot] = owned;
        _browserAttempts[sessionId] = new(slot, owned.Generation, ConnectionRegistry.Shared.AttemptId(sessionId));
        HeadlessConnectionControl.Shared.Register(slot, owned.Generation, sessionId, owned.Token);
        ConnectionRegistry.Shared.BindProcess(sessionId, null, owned.Generation);
        ConnectionRegistry.Shared.ConfigureView(sessionId, requiresChild: true);
        ConnectionRegistry.Shared.Advance(sessionId, ConnectionStage.Initializing);
    }

    /// <summary>The browser route for a ready shared-mode seat; null for direct seats.</summary>
    public string? SharedMirrorPathForPort(int port)
    {
        var slot = (port - HostPort) / PortStep;
        if (slot < MinSlot || SlotToPort(slot) != port) return null;
        lock (_lock)
        {
            if (!_ownedConnections.TryGetValue(slot, out var owned)
                || owned.RouteMode != SeatBrowserRouteMode.Shared
                || owned.Quarantined || owned.Process is null || ProcessExited(owned.Process)) return null;
            return "/ws?seat=" + owned.RouteId;
        }
    }

    public bool SharedRouteExpectedForPort(int port)
    {
        var slot = (port - HostPort) / PortStep;
        lock (_lock)
        {
            if (_ownedConnections.TryGetValue(slot, out var owned))
                return owned.RouteMode == SeatBrowserRouteMode.Shared;
        }
        return _supportsSharedRelay;
    }

    public bool TryResolveSeatRelay(string routeId, out string pipeName, out string token)
    {
        pipeName = token = string.Empty;
        if (routeId.Length != 32 || !routeId.All(Uri.IsHexDigit)) return false;
        lock (_lock)
        {
            var owned = _ownedConnections.Values.FirstOrDefault(candidate =>
                candidate.RouteMode == SeatBrowserRouteMode.Shared
                && string.Equals(candidate.RouteId, routeId, StringComparison.Ordinal)
                && !candidate.Quarantined && candidate.Process is not null
                && !ProcessExited(candidate.Process));
            if (owned is null) return false;
            pipeName = owned.PipeName;
            token = owned.Token;
            return true;
        }
    }

    /// <summary>Report a failed browser upgrade, stopping the seat only when its relay is broken.</summary>
    public async Task ReportSeatRelayFailureAsync(string routeId, string detail, bool terminal = true)
    {
        OwnedConnection? owned;
        Guid[] clients;
        ConnectionIssue issue;
        lock (_lock)
        {
            owned = _ownedConnections.Values.FirstOrDefault(candidate =>
                candidate.RouteMode == SeatBrowserRouteMode.Shared
                && string.Equals(candidate.RouteId, routeId, StringComparison.Ordinal));
            if (owned is null || !IsCurrent(owned)) return;
            issue = new ConnectionIssue("seat-relay-unavailable",
                "This player's game view could not reach its private relay.",
                "Retry the connection. If it happens again, restart the host game.", detail);
            if (terminal) owned.Failure ??= issue;
            clients = _browserAttempts.Where(pair => pair.Value.Slot == owned.Slot
                && pair.Value.Generation == owned.Generation).Select(pair => pair.Key).ToArray();
        }
        foreach (var id in clients)
        {
            SeatNoticeHub.Shared.Publish(id, new SeatNotice(
                CouchCoop.MirrorProtocol.Envelopes.BrowserSeatNoticeCauses.RelayUnavailable, detail));
            ApplyToAttempt(id, owned, registry => registry.Fail(id, issue.Code,
                issue.Summary, issue.Action, issue.Detail));
        }
        if (terminal) await StopFailedConnectionAsync(owned).ConfigureAwait(false);
    }

    private void ApplyConnectionEnvironmentLocked(int slot, ProcessStartInfo start)
    {
        if (!_ownedConnections.TryGetValue(slot, out var owned)) return;
        var port = _controlPort?.Invoke() ?? 0;
        if (port <= 0) throw new InvalidOperationException("The host connection-control listener is unavailable.");
        start.Environment["COUCHCOOP_HEADLESS_CONTROL_URL"] = $"http://127.0.0.1:{port}/internal/client-status";
        start.Environment["COUCHCOOP_HEADLESS_CONTROL_TOKEN"] = owned.Token;
        start.Environment["COUCHCOOP_HEADLESS_CONTROL_GENERATION"] = owned.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (owned.RouteMode == SeatBrowserRouteMode.Shared)
        {
            start.Environment[SeatBrowserPipe.RouteEnvironmentVariable] = owned.RouteId;
            start.Environment[SeatBrowserPipe.NameEnvironmentVariable] = owned.PipeName;
            start.Environment[SeatBrowserPipe.TokenEnvironmentVariable] = owned.Token;
        }
        else
        {
            start.Environment.Remove(SeatBrowserPipe.RouteEnvironmentVariable);
            start.Environment.Remove(SeatBrowserPipe.NameEnvironmentVariable);
            start.Environment.Remove(SeatBrowserPipe.TokenEnvironmentVariable);
        }
    }

    /// <summary>
    /// Bind this slot's attempt to the two log FILES a failure will be explained from.
    /// </summary>
    /// <remarks>
    /// Paths, not user directories. A seat launched without user-dir isolation has no <c>logs/godot.log</c> of
    /// its own — its log is the per-slot file <c>--log-file</c> points at (see
    /// <c>HeadlessClientManager.SeatLogPath</c>), and deriving one from the shared user dir would either report
    /// the HOST's log as the client's or, as it did, report nothing at all.
    /// </remarks>
    private void CaptureConnectionLogsLocked(int slot, string? hostLogPath, string? clientLogPath)
    {
        if (_ownedConnections.TryGetValue(slot, out var owned))
            owned.Logs = ConnectionAttemptLogs.CaptureSeatSpawn(hostLogPath, clientLogPath);
    }

    /// <summary>
    /// Record the two files this seat writes into its own Godot user dir — the browser port it bound, and the
    /// status record it falls back to when it cannot POST one. For the same reason the log paths above are
    /// recorded here: the launcher is the only place the seat's user directory is known, and re-deriving it
    /// later would have to re-answer a question (isolated, or fallen back to the host's profile?) that was
    /// already settled at the spawn.
    /// </summary>
    private void CaptureSeatFilePathsLocked(int slot, string? seatUserDir)
    {
        if (!_ownedConnections.TryGetValue(slot, out var owned) || string.IsNullOrWhiteSpace(seatUserDir)) return;
        // The seat resolves these as `user://couch-coop/<name>` from inside its own process
        // (CouchCoopUserFile.TryResolve); this is the same directory from outside, which is why it takes the
        // seat's Godot user dir rather than its slot base.
        var couchCoop = Path.Combine(seatUserDir, HeadlessUserDirSeeder.CouchCoopDirName);
        owned.SeatPortFilePath = Path.Combine(couchCoop, BrowserPortFile.FileNameFor(slot));
        owned.SeatStatusFilePath = Path.Combine(couchCoop, SeatStatusFile.FileNameFor(slot));
    }

    /// <summary>
    /// Point this manager at where a seat of <paramref name="slot"/> keeps its files, for a caller that started
    /// the process itself.
    /// </summary>
    /// <remarks>
    /// The unit harness injects a launcher, so the real spawn — the only place a seat's user directory is known,
    /// and therefore the only caller of <see cref="CaptureSeatFilePathsLocked"/> — never runs. Without this the
    /// host's file fallback would be reachable only from a live leg, and a channel that carries a join is not
    /// something to leave untested. Production code does not call it.
    /// </remarks>
    /// <returns>
    /// The seat's bearer token and the status-record path just derived for it — everything a harness needs to
    /// write a record the way a real seat would, since the token is the key that signs it. Null when there is no
    /// such connection.
    /// </returns>
    internal (string Token, string StatusPath)? CaptureSeatFiles(int slot, string seatUserDir)
    {
        lock (_lock)
        {
            CaptureSeatFilePathsLocked(slot, seatUserDir);
            return _ownedConnections.TryGetValue(slot, out var owned) && owned.SeatStatusFilePath is { } path
                ? (owned.Token, path)
                : null;
        }
    }

    private void ForgetConnectionLocked(int slot)
    {
        if (!_ownedConnections.Remove(slot, out var owned)) return;
        HeadlessConnectionControl.Shared.Unregister(slot, owned.Generation);
        foreach (var id in _browserAttempts.Where(p => p.Value.Slot == slot && p.Value.Generation == owned.Generation).Select(p => p.Key).ToArray())
            _browserAttempts.Remove(id);
    }

    private sealed class OwnedConnection(int slot, long generation, string token, TimeProvider? noticeTime = null)
    {
        public int Slot { get; } = slot;
        public long Generation { get; } = generation;
        public string Token { get; } = token;
        public SeatBrowserRouteMode RouteMode;
        public string RouteId = string.Empty;
        public string PipeName = string.Empty;
        /// <summary>When this seat was claimed, for the elapsed figure the readiness verdict prints.</summary>
        public long StartedTicks { get; } = Stopwatch.GetTimestamp();
        public IHeadlessProcess? Process;
        public bool MonitorStarted, HasJoined, Quarantined;
        /// <summary>Whether this seat's first-contact figure has been written; see <c>LogFirstContact</c>.</summary>
        public bool FirstContactLogged;
        /// <summary>
        /// The last result of the host's own loopback probe of this seat's assigned port, and why it failed.
        /// Null until the join wait has probed at all. Retained past that wait because the monitor keeps naming
        /// the readiness cause and has no probe of its own — re-probing on its 250 ms tick would be a poll.
        /// </summary>
        public bool? ListenerResponding;
        public string? ListenerProbeFailure;
        /// <summary>What a raw TCP connect found when the HTTP probe last failed; see the probe's own doc.</summary>
        public SeatPortReachability ListenerReachability;
        /// <summary>The readiness cause already written to the host log; see <c>LogCauseChange</c>.</summary>
        public SeatReadinessCause? LoggedCause;
        /// <summary>
        /// Where this seat will write the browser port it actually bound (<c>BrowserPortFile</c>), resolved at
        /// LAUNCH because that is where the seat's user directory is known — and read only on the failure path,
        /// by <c>ClassifySilentSeatAsync</c>, as the one fact about a seat this host can learn with no network.
        /// Null when the seat's user dir could not be resolved at all.
        /// </summary>
        public string? SeatPortFilePath;
        /// <summary>
        /// Where this seat writes its status record when it cannot POST one (<c>SeatStatusFile</c>), resolved at
        /// LAUNCH for the same reason as the path above — and <see cref="LastFileSequence"/> is the highest
        /// sequence this host has already taken out of that file. See <c>TryObserveSeatStatusFileAsync</c> for
        /// why the host tracks that itself rather than letting the control channel refuse the repeats.
        /// </summary>
        public string? SeatStatusFilePath;
        public long LastFileSequence;
        /// <summary>
        /// What this seat should currently be telling its VIEWERS, and since when. Per seat rather than per
        /// viewer because the settling delay measures how long a cause has held for the seat, and a viewer that
        /// drops and reconnects mid-episode must not restart that clock.
        /// </summary>
        public readonly SeatNoticeSpeaker Notice = new(noticeTime);
        public ConnectionIssue? Failure;
        public ConnectionAttemptLogs? Logs;
        public string? QuarantineReason;
    }
    private sealed record HeadlessAllocation(int Port, bool NewProcess);
    private sealed record BrowserAttempt(int Slot, long Generation, string? AttemptId);
}
