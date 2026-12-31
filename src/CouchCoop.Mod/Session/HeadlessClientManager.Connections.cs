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

    /// <summary>
    /// Reuses or starts a seat and returns its logical port once ready, or null if the join cannot complete.
    /// A standalone manager, which has no membership probe, returns a reused seat's port without waiting.
    /// </summary>
    /// <param name="hostFacts">
    /// A pre-read lobby cap and run state that avoids querying the game again. Null uses the configured probes.
    /// </param>
    /// <param name="onSelectionChanged">
    /// Signals that the selected owner changed before binding. Runs under the allocation lock.
    /// </param>
    /// <param name="isSeatRejoin">The current roster or save contains this exact target netId.</param>
    public async Task<int?> EnsureHeadlessAsync(Guid sessionId, string? displayName, CancellationToken ct,
        bool allowNewSlot = true, Action<ulong, string?>? onSlotBound = null, ulong? targetNetId = null,
        JoinSeatFacts? hostFacts = null, MirrorSeatDescription? selectedSeat = null,
        Action? onSelectionChanged = null, bool isSeatRejoin = false)
    {
        Task[] cleanup;
        lock (_lock)
        {
            if (_disposed || _hostExiting) return null;
            cleanup = _connectionCleanup.Values.Concat(_runFinishedCleanup.Values).ToArray();
        }
        await Task.WhenAll(cleanup).WaitAsync(ct).ConfigureAwait(false);
        await CleanupExitedConnectionsAsync(ct).ConfigureAwait(false);
        ConnectionRegistry.Shared.ConfigureView(sessionId, requiresChild: true, reused: true);
        var launchLogs = ConnectionAttemptLogs.CaptureStart(ConnectionRegistry.HostLogPath, null);
        // Attempt a best-effort backup of the host's saves once per host process, in case a seat never loads
        // CouchCoop. A skipped or failed copy does not block the join. Runs outside _lock so file I/O cannot
        // stall the game thread.
        HostProfileBackup.EnsureForThisHostOnce();
        // Resolve the cap, run state and port availability before locking. Probes can wait on the main
        // thread or on sockets, and the main thread also needs the lock.
        var maxSlot = hostFacts is { } knownCap && _maxSeatsProbe is not null
            ? MaxSlotFromCap(knownCap.MaxCouchSeats)
            : MaxSlot;
        // Validate once for both the port survey and the bind. Only the targeted seat
        // can exceed the player count. New names still allocate within maxSlot.
        int? targetSlot = null;
        if (targetNetId is ulong wantedNetId)
        {
            if (!TryNetIdToSlot(wantedNetId, isSeatRejoin ? SlotCeiling : maxSlot, out var wantedSlot))
            {
                CouchCoopLog.Stderr($"headless netId-bound join rejected: netId={wantedNetId} is not a couch-coop seat");
                return null;
            }
            targetSlot = wantedSlot;
        }
        var runInProgress = hostFacts is { } knownRun && _runInProgressProbe is not null
            ? knownRun.RunInProgress
            : RunInProgress;
        RetryPendingPeerCleanup();
        // The standalone manager used by allocation tests has no game roster observer.
        var routeMode = _supportsSharedRelay ? SeatBrowserRouteMode.Shared : SeatBrowserRouteMode.Direct;
        var occupiedSeatPorts = routeMode == SeatBrowserRouteMode.Direct
            ? await SurveySeatPortsAsync(maxSlot, displayName, targetSlot, ct).ConfigureAwait(false)
            : new Dictionary<int, string>();
        foreach (var (occupiedSlot, owner) in occupiedSeatPorts)
        {
            ConnectionRegistry.Shared.RecordDiagnostic(sessionId, $"seat port {SlotToPort(occupiedSlot)}", owner);
        }
        // Report occupied ports at host level so the warning is visible even when the join succeeds.
        ReportForeignSeatPortOwners(occupiedSeatPorts);
        HeadlessAllocation? allocation;
        try
        {
            allocation = AllocateHeadless(
                sessionId, displayName, ct, maxSlot, occupiedSeatPorts, runInProgress, allowNewSlot, onSlotBound,
                routeMode, targetSlot, selectedSeat, onSelectionChanged);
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
            if (!_ownedConnections.TryGetValue(slot, out owned) || !_processBySlot.TryGetValue(slot, out var process)
                || _runFinishedCleanup.ContainsKey(slot)) return null;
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
                BindBrowserAttemptLocked(owned, sessionId);
                ConnectionRegistry.Shared.BindProcess(sessionId, process.Id, owned.Generation);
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
        ConnectionRegistry.Shared.BindLogs(sessionId, owned.Logs);
        ConnectionRegistry.Shared.RecordDiagnostic(sessionId, "process", $"pid={owned.Process.Id}; slot={slot}; generation={owned.Generation}; netId={SlotToNetId(slot)}");
        if (owned.RouteMode == SeatBrowserRouteMode.Shared)
            return await WaitForSharedReadyAsync(owned, sessionId, port.Value, ct).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        var deadline = SeatReadyTimeout;
        // First contact establishes that the seat can report status before it needs to serve a browser.
        var contactDeadline = SeatContactTimeout;
        var verdict = SeatReadinessVerdict.Describe(
            ReadinessFacts(owned, null, member: false, port.Value, started, deadline));
        while (Stopwatch.GetElapsedTime(started) < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent(owned)) return null;
            if (owned.Failure is not null || owned.Quarantined) { await StopFailedConnectionAsync(owned).ConfigureAwait(false); return null; }
            var status = HeadlessConnectionControl.Shared.Snapshot(slot, owned.Generation);
            // Read file fallback before testing the contact deadline so either channel can establish contact.
            status = ObserveSeatStatusFile(owned, status);
            LogFirstContact(owned, status);
            var member = _membershipProbe(SlotToNetId(slot));
            // If neither status channel has delivered, classify silence using lobby and listener evidence
            // and end the join at the contact deadline.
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
                // An unexpected bound port is terminal because the browser is given the assigned port.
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
                if (!IsCurrent(owned)) return null;
                NoteProcessExit(owned);
                if (!IsCurrent(owned)) return null;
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
                // Keep file-delivery evidence in the success report so the host can see fallback carried the join.
                var carriedByFile = afterProbe!.LastChannel == HeadlessStatusChannel.File;
                ApplyToAttempt(sessionId, owned, registry => registry.RecordDiagnostic(sessionId, "join readiness",
                    "Host lobby membership, live owned process, authenticated child heartbeat and child HTTP listener confirmed."
                    + (carriedByFile ? " " + DescribeControlChannel(afterProbe) + "." : string.Empty)));
                ApplyToAttempt(sessionId, owned, registry => registry.SetReadiness(sessionId, true, afterProbe!.Status!.ConnectedChildBrowserCount > 0));
                return port;
            }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        // Report the last observed cause when readiness runs out.
        owned.Failure ??= verdict.Issue;
        await StopFailedConnectionAsync(owned).ConfigureAwait(false);
        return null;
    }

    private void BindBrowserAttemptLocked(OwnedConnection owned, Guid sessionId)
    {
        // Keep the last detached attempt until a newer viewer claims this process. Active attempts
        // remain associated with it so completion can retire every currently attached viewer.
        foreach (var (id, previous) in owned.LastAttempts.ToArray())
            if (_browserAttempts.GetValueOrDefault(id) != previous)
                owned.LastAttempts.Remove(id);
        var attempt = new BrowserAttempt(owned.Slot, owned.Generation, ConnectionRegistry.Shared.AttemptId(sessionId));
        _browserAttempts[sessionId] = attempt;
        owned.LastAttempts[sessionId] = attempt;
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
        BindBrowserAttemptLocked(owned, sessionId);
        if (routeMode == SeatBrowserRouteMode.Shared)
            _seatNames.Register(slot, owned.Generation, owned.PipeName, owned.Token);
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

    /// <summary>Whether the seat behind this route was launched with WebTransport reachable from other machines.</summary>
    public bool SeatExposesWebTransport(string routeId)
    {
        lock (_lock)
        {
            return _ownedConnections.Values.Any(candidate => candidate.WebTransportOnAllInterfaces
                && string.Equals(candidate.RouteId, routeId, StringComparison.Ordinal));
        }
    }

    /// <summary>The UDP and TCP hub port given to the seat behind this route, or null when no seat has it.</summary>
    public int? SeatHubPort(string routeId)
    {
        lock (_lock)
        {
            foreach (var (slot, owned) in _ownedConnections)
                if (string.Equals(owned.RouteId, routeId, StringComparison.Ordinal)) return HubPortForLaunch(slot);
            return null;
        }
    }

    /// <summary>
    /// The range of UDP ports players connect to on seats launched in <c>seat</c> mode, for the host's screen: one
    /// port per seat, up to the last seat the lobby can hold. Null when seats listen for no other machine.
    /// </summary>
    public (int First, int Last)? SeatUdpPorts()
        => SessionWebTransportStore.Current == SessionWebTransportMode.Seat && SeatsServeWebTransport
            ? SeatUdpPortRange()
            : null;

    /// <summary>The range <c>seat</c> mode uses with no lobby to ask: the stock seats' ports.</summary>
    public static (int First, int Last) StockSeatUdpPorts
        => (StreamingSeatLaunch.HubPortForSlot(MinSlot), StreamingSeatLaunch.HubPortForSlot(SlotForSeats(null, probed: false)));

    /// <summary>The range <see cref="SeatUdpPorts"/> names, whatever the mode in force, to describe that choice.</summary>
    public (int First, int Last) SeatUdpPortRange()
    {
        // Before the lock: the probe may wait on the main thread.
        int? cap = null;
        try { cap = _maxSeatsProbe?.Invoke(); }
        catch (Exception ex)
        {
            CouchCoopLog.Stderr($"max-seats probe failed ({ex.GetType().Name}: {ex.Message}) — assuming {DefaultSeats}.");
        }
        int last;
        lock (_lock)
        {
            // With no lobby to ask, as during a run: the stock seats, and any seat already beyond them.
            last = cap is { } known
                ? SlotForSeats(known, probed: true)
                : _processBySlot.Keys.Append(SlotForSeats(null, probed: false)).Max();
        }
        return (HubPortForLaunch(MinSlot), HubPortForLaunch(last));
    }

    /// <summary>The port of the host's browser listener; 0 while it is unknown.</summary>
    public int HostBrowserPort => _controlPort?.Invoke() ?? 0;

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
    /// Records the actual seat log paths at launch so shared-profile seats still report their own log.
    /// </summary>
    private void CaptureConnectionLogsLocked(int slot, string? hostLogPath, string? clientLogPath)
    {
        if (_ownedConnections.TryGetValue(slot, out var owned))
            owned.Logs = ConnectionAttemptLogs.CaptureSeatSpawn(hostLogPath, clientLogPath);
    }

    /// <summary>
    /// Saves the seat's fallback status path while the launcher's user-directory choice is known.
    /// </summary>
    private void CaptureSeatStatusPathLocked(int slot, string? seatUserDir)
    {
        if (!_ownedConnections.TryGetValue(slot, out var owned) || string.IsNullOrWhiteSpace(seatUserDir)) return;
        // The seat resolves this as `user://couch-coop/<name>` from inside its own process
        // (CouchCoopUserFile.TryResolve); this is the same directory from outside, which is why it takes the
        // seat's Godot user dir rather than its slot base.
        var couchCoop = Path.Combine(seatUserDir, HeadlessUserDirSeeder.CouchCoopDirName);
        owned.SeatStatusFilePath = Path.Combine(couchCoop, SeatStatusFile.FileNameFor(slot));
    }

    /// <summary>
    /// Lets tests with an injected launcher locate and sign fallback status records.
    /// </summary>
    /// <returns>The signing token and status-file path, or null if the slot has no owned connection.</returns>
    internal (string Token, string StatusPath)? CaptureSeatStatusFile(int slot, string seatUserDir)
    {
        lock (_lock)
        {
            CaptureSeatStatusPathLocked(slot, seatUserDir);
            return _ownedConnections.TryGetValue(slot, out var owned) && owned.SeatStatusFilePath is { } path
                ? (owned.Token, path)
                : null;
        }
    }

    private void ForgetConnectionLocked(int slot)
    {
        if (!_ownedConnections.Remove(slot, out var owned)) return;
        _seatNames.Forget(slot, owned.Generation);
        HeadlessConnectionControl.Shared.Unregister(slot, owned.Generation);
        foreach (var id in _browserAttempts.Where(p => p.Value.Slot == slot && p.Value.Generation == owned.Generation).Select(p => p.Key).ToArray())
            _browserAttempts.Remove(id);
    }

    private sealed class OwnedConnection(int slot, long generation, string token, TimeProvider? noticeTime = null)
    {
        internal long? PresentationReturnUntil;
        public int Slot { get; } = slot;
        public long Generation { get; } = generation;
        public string Token { get; } = token;
        public SeatBrowserRouteMode RouteMode;
        /// <summary>Whether this process was launched with WebTransport listening on every interface.</summary>
        public bool WebTransportOnAllInterfaces;
        public string RouteId = string.Empty;
        public string PipeName = string.Empty;
        /// <summary>When this seat was claimed, for the elapsed figure the readiness verdict prints.</summary>
        public long StartedTicks { get; } = Stopwatch.GetTimestamp();
        public IHeadlessProcess? Process;
        public bool MonitorStarted, HasJoined, Quarantined;
        /// <summary>Whether this seat's first-contact figure has been written; see <c>LogFirstContact</c>.</summary>
        public bool FirstContactLogged;
        /// <summary>
        /// Null until the join wait probes the listener. The monitor reuses this result to avoid probing again.
        /// </summary>
        public bool? ListenerResponding;
        public string? ListenerProbeFailure;
        /// <summary>What a raw TCP connect found when the HTTP probe last failed; see the probe's own doc.</summary>
        public SeatPortReachability ListenerReachability;
        /// <summary>The readiness cause already written to the host log; see <c>LogCauseChange</c>.</summary>
        public SeatReadinessCause? LoggedCause;
        /// <summary>The path where this seat writes fallback status when its HTTP report fails.</summary>
        public string? SeatStatusFilePath;
        public readonly object StatusFileGate = new();
        public long LastFileSequence;
        /// <summary>
        /// What this seat should currently be telling its VIEWERS, and since when. Per seat rather than per
        /// viewer because the settling delay measures how long a cause has held for the seat, and a viewer that
        /// drops and reconnects mid-episode must not restart that clock.
        /// </summary>
        public readonly SeatNoticeSpeaker Notice = new(noticeTime);
        public readonly Dictionary<Guid, BrowserAttempt> LastAttempts = [];
        public ConnectionIssue? Failure;
        public ConnectionAttemptLogs? Logs;
        public string? QuarantineReason;
    }
    private sealed record HeadlessAllocation(int Port, bool NewProcess);
    private sealed record BrowserAttempt(int Slot, long Generation, string? AttemptId);
}
