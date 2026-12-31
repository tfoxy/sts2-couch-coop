using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;

namespace CouchCoop.Mod.Session;

public sealed partial class HeadlessClientManager
{
    private readonly HashSet<Guid> _sessionClaims = [];
    // The control claim ends before disconnect handling. Retain the device kind with the
    // seat binding, including during reconnect grace, until that binding is retired.
    private readonly HashSet<Guid> _sessionSeatBindings = [];
    public bool SupportsSessionRelay => _supportsSharedRelay;

    public bool SessionSeatFree(ulong netId)
    {
        lock (_lock)
            return TryNetIdToSlot(netId, SlotCeiling, out var slot)
                && !HasConnectedDeviceLocked(slot) && !_runFinishedCleanup.ContainsKey(slot)
                && !_finishedSlots.Contains(slot) && !_hostExiting;
    }

    private bool HasPresentationReturnLocked(int slot)
        => _ownedConnections.GetValueOrDefault(slot)?.PresentationReturnUntil is { } deadline
            && _browserReconnectTime.GetTimestamp() < deadline;

    private bool HasConnectedDeviceLocked(int slot)
    {
        if (HasPresentationReturnLocked(slot)) return true;
        // The last device's binding survives only so expiry can release the game.
        return _browserReconnectPending.TryGetValue(slot, out var departed)
            ? _sessionToSlot.Any(pair => pair.Value == slot && pair.Key != departed.SessionId)
            : _sessionToSlot.ContainsValue(slot);
    }

    public bool CanReturnToSessionSeat(ulong netId, string? displayName)
    {
        var name = NormalizeName(displayName);
        lock (_lock)
            return name is not null
                && TryNetIdToSlot(netId, SlotCeiling, out var slot)
                && !_hostExiting && !_finishedSlots.Contains(slot) && !_runFinishedCleanup.ContainsKey(slot)
                && string.Equals(SeatNameForSlotLocked(slot), name, StringComparison.OrdinalIgnoreCase);
    }

    public long SessionOwnerChanges(ulong netId)
    {
        lock (_lock)
            return TryNetIdToSlot(netId, SlotCeiling, out var slot) ? _ownerChanges.GetValueOrDefault(slot) : 0;
    }

    public void BeginSessionClaim(Guid sessionId)
    {
        lock (_lock) _sessionClaims.Add(sessionId);
    }

    public void EndSessionClaim(Guid sessionId)
    {
        lock (_lock) _sessionClaims.Remove(sessionId);
    }

    public bool OwnsSessionRoute(Guid sessionId, string route)
    {
        lock (_lock) return _sessionClaims.Contains(sessionId) && _sessionToSlot.TryGetValue(sessionId, out var slot)
            && _ownedConnections.TryGetValue(slot, out var owned) && !owned.Quarantined && owned.RouteId == route;
    }

    // A detached game can outlive the reconnect window during a run. Reserve the place
    // for the replacement view independently of the process lifetime.
    public void ReservePresentationReturn(Guid sessionId, string route)
    {
        lock (_lock)
        {
            if (OwnsSessionRoute(sessionId, route))
                _ownedConnections[_sessionToSlot[sessionId]].PresentationReturnUntil = _browserReconnectTime.GetTimestamp()
                    + (long)(BrowserReconnectGrace.TotalSeconds * _browserReconnectTime.TimestampFrequency);
        }
    }

    /// <summary>
    /// Surveys candidate ports concurrently before locked allocation so a slow probe cannot block
    /// the main thread. Allocation reuses live seats before acting on their port results.
    /// </summary>
    private async Task<Dictionary<int, string>> SurveySeatPortsAsync(
        int maxSlot,
        string? displayName,
        int? targetSlot,
        CancellationToken cancellationToken)
    {
        var slots = new List<int>();
        void Consider(int slot)
        {
            if (slot >= MinSlot && slot <= maxSlot && !slots.Contains(slot)) slots.Add(slot);
        }

        if (targetSlot is int boundSlot) slots.Add(boundSlot);
        if (NormalizeName(displayName) is { } name)
        {
            lock (_lock)
            {
                if (_nameToSlot.TryGetValue(name, out var claimed)) Consider(claimed);
            }
        }

        for (var slot = MinSlot; slot <= maxSlot && slots.Count < MaxSurveyedSeatPorts; slot++) Consider(slot);

        var probed = await Task.WhenAll(slots.Select(async slot =>
            (Slot: slot, Owner: await _seatPortProbe(SlotToPort(slot), cancellationToken).ConfigureAwait(false))))
            .ConfigureAwait(false);

        var occupied = new Dictionary<int, string>();
        foreach (var (slot, owner) in probed)
        {
            if (!string.IsNullOrWhiteSpace(owner)) occupied[slot] = owner;
        }

        return occupied;
    }


    /// <summary>
    /// Highest allocatable slot from the current lobby cap, bounded by <see cref="SlotCeiling"/>.
    /// Read the cap afresh because it can change. Do so before acquiring <c>_lock</c> because the probe
    /// may wait on the main thread, which also takes it.
    /// </summary>
    private int MaxSlot
    {
        get
        {
            // A missing or failed probe uses the stock cap. A successful probe with no cap uses the reserved
            // netId range so an existing seat can still be resolved. New-player admission is checked separately.
            int? seats = null;
            var probed = false;
            if (_maxSeatsProbe is not null)
            {
                try
                {
                    seats = _maxSeatsProbe();
                    probed = true;
                }
                catch (Exception ex)
                {
                    // A cap we cannot read must never cost anyone their seat: fall back to the stock three.
                    CouchCoopLog.Stderr($"max-seats probe failed ({ex.GetType().Name}: {ex.Message}) — assuming {DefaultSeats}.");
                }
            }

            return SlotForSeats(seats, probed);
        }
    }

    // With no known cap, a successful probe uses the full reserved range. Missing or failed probes use the stock cap.
    private static int SlotForSeats(int? seats, bool probed)
    {
        var ceiling = SlotCeiling - MinSlot + 1;
        var effective = seats ?? (probed ? ceiling : DefaultSeats);
        return MinSlot - 1 + Math.Clamp(effective, 1, ceiling);
    }

    /// <summary>
    /// Uses a caller-supplied cap without querying the game. Managers without a cap probe use the stock limit.
    /// </summary>
    private int MaxSlotFromCap(int? maxCouchSeats)
        => _maxSeatsProbe is null ? SlotForSeats(null, probed: false) : SlotForSeats(maxCouchSeats, probed: true);

    /// <summary>
    /// Whether an active run blocks new seat processes. A load-saved-run lobby is between runs,
    /// and a missing or failing probe leaves admission to the game. Evaluate before taking <c>_lock</c>.
    /// </summary>
    private bool RunInProgress
    {
        get
        {
            if (_runInProgressProbe is null) return false;
            try
            {
                return _runInProgressProbe();
            }
            catch (Exception ex)
            {
                CouchCoopLog.Stderr(
                    $"run-in-progress probe failed ({ex.GetType().Name}: {ex.Message}) — assuming no run.");
                return false;
            }
        }
    }

    // Trim + case-fold display names so reconnects/dedup are stable regardless of incidental
    // whitespace or capitalization differences from the browser.
    private static string? NormalizeName(string? name)
    {
        var trimmed = name?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    /// <summary>
    /// Allocates or reuses a seat, preferring <paramref name="boundSlot"/> for a saved seat
    /// and otherwise looking up <paramref name="displayName"/>. Readiness is checked by the caller.
    /// </summary>
    /// <param name="allowNewSlot">
    /// If false, refuses a name that has no claim, even when a dead seat could be reclaimed.
    /// With <paramref name="boundSlot"/>, refuses only a slot that no name has claimed.
    /// A session already on its seat is unaffected.
    /// </param>
    /// <param name="onSlotBound">Reports the binding before launch so the host can set the player's name.</param>
    /// <param name="maxSlot">Lobby cap already resolved to a slot limit before locking.</param>
    /// <param name="runInProgress">Blocks launches and still allows reuse of a live seat.</param>
    /// <param name="occupiedSeatPorts">Pre-lock survey results used to avoid or reject occupied ports.</param>
    private HeadlessAllocation? AllocateHeadless(
        Guid sessionId,
        string? displayName,
        CancellationToken ct,
        int maxSlot,
        IReadOnlyDictionary<int, string> occupiedSeatPorts,
        bool runInProgress,
        bool allowNewSlot = true,
        Action<ulong, string?>? onSlotBound = null,
        SeatBrowserRouteMode routeMode = SeatBrowserRouteMode.Direct,
        int? boundSlot = null,
        MirrorSeatDescription? selectedSeat = null,
        Action? onSelectionChanged = null)
    {
        var name = NormalizeName(displayName);
        int slot;
        // Set when we respawn on a claimed-but-dead slot (a reconnect): after releasing the lock we force-evict
        // any stale ENet peer still holding this netId so the respawned headless's same-netId handshake isn't
        // rejected (IdCollision). Done off the lock — the eviction marshals to the game thread.
        var evictNetIdAfterSpawn = (ulong?)null;
        lock (_lock)
        {
            if (_disposed || _hostExiting)
            {
                if (_hostExiting) CouchCoopLog.Stderr("headless spawn refused: host is exiting");
                return null;
            }
            ReapDeadSlotsLocked();

            // Already assigned to this session (e.g. caller re-entered). A netId-BOUND request short-circuits only
            // when the session is already on THAT seat — otherwise the viewer picked a different seat on the same
            // connection and must actually be re-bound, not silently handed their previous instance.
            if (_sessionToSlot.TryGetValue(sessionId, out slot)
                && (boundSlot is null || slot == boundSlot))
            {
                SetSeatBindingLocked(sessionId, slot);
                CancelBrowserReconnectGraceLocked(slot);
                _detachedSlots.Remove(slot);
                if (boundSlot is not null) ReportSlotBound(onSlotBound, slot, SeatNameForSlotLocked(slot));
                return new(SlotToPort(slot), NewProcess: false);
            }

            // Drop dead PROCESS handles for orphaned/crashed headless (Release never ran). KEEPS each slot's
            // name claim so a same-name reconnect re-spawns on the same slot/netId (see ReapDeadSlotsLocked).
            ReapDeadSlotsLocked();

            // A netId-BOUND request names its slot outright; a plain request resolves one from the display name.
            if (boundSlot is int seatSlot)
            {
                // The player may have changed while readiness cleanup ran, even if the
                // replacement has already disconnected and the lobby slot is free again.
                var owner = SeatNameForSlotLocked(seatSlot);
                var occupied = HasConnectedDeviceLocked(seatSlot);
                if (selectedSeat is { } picked && (picked.NetId != SlotToNetId(seatSlot)
                    || picked.OwnerChanges != _ownerChanges.GetValueOrDefault(seatSlot)
                    || (owner is not null && !string.Equals(owner, name, StringComparison.OrdinalIgnoreCase)
                        && (occupied || !string.Equals(owner, picked.ClaimedName, StringComparison.OrdinalIgnoreCase)))))
                {
                    onSelectionChanged?.Invoke();
                    return null;
                }
                if (_runFinishedCleanup.ContainsKey(seatSlot)) return null;
                // A manual pick shares the current screen. Decide under the binding lock:
                // another viewer may have claimed this seat since the picker was shown.
                if (occupied)
                {
                    if (owner is null || _finishedSlots.Contains(seatSlot)) return null;
                    name = owner;
                }
            }

            // A connected device keeps its place. A retained lobby game is free to join.
            var claimed = boundSlot ?? (name is not null && _nameToSlot.TryGetValue(name, out var named) ? named : -1);
            if (_sessionClaims.Contains(sessionId) && !_supportsSharedRelay) return null;

            // New names prefer a free slot. In a full lobby, treat the longest-idle game
            // like an explicit pick so binding, renaming and timer cancellation stay atomic.
            var newSlot = 0;
            if (claimed == -1)
            {
                if (!allowNewSlot) return null;
                newSlot = AllocateSlotForNewNameLocked(maxSlot, occupiedSeatPorts);
                if (newSlot == 0 && name is not null && !runInProgress)
                    boundSlot = _browserReconnectPending
                        .Where(pair => pair.Key <= maxSlot && !HasConnectedDeviceLocked(pair.Key))
                        .OrderBy(pair => pair.Value.Ticket)
                        .Select(pair => (int?)pair.Key)
                        .FirstOrDefault();
            }

            var reusingClaim = false;
            if (boundSlot is int seatBoundSlot)
            {
                slot = seatBoundSlot;
                var returning = CanReturnToSessionSeat(SlotToNetId(slot), name);

                // Only a seat without a remembered name needs allowNewSlot. The active-run launch gate still applies.
                var seatAlreadyClaimed = SeatNameForSlotLocked(slot) is not null;
                BindSeatLocked(sessionId, slot);
                if (!seatAlreadyClaimed && !allowNewSlot)
                {
                    RemoveSeatBindingLocked(sessionId);
                    return null;
                }

                reusingClaim = seatAlreadyClaimed;
                if (name is not null && !returning)
                {
                    RemoveNameForSlotLocked(slot);
                    // When a session device is involved in a move, keep the name on the original seat
                    // while a device still holds it. The destination remembers the name for returns.
                    if (_nameToSlot.TryGetValue(name, out var oldSlot)
                        && (_sessionToSlot.ContainsValue(oldSlot) || _browserReconnectPending.ContainsKey(oldSlot))
                        && (_sessionClaims.Contains(sessionId) || _sessionToSlot.Any(pair =>
                            pair.Value == oldSlot && _sessionSeatBindings.Contains(pair.Key))))
                        _unclaimedSeatNames[slot] = name;
                    else
                    {
                        _nameToSlot.Remove(name);
                        _nameToSlot[name] = slot;
                    }
                }

                if (_processBySlot.ContainsKey(slot))
                {
                    CouchCoopLog.Stderr($"headless reuse (netId-bound) slot={slot} pid={SlotPidLocked(slot)} netId={SlotToNetId(slot)} name={name} newSession={sessionId:N}");
                    ReportSlotBound(onSlotBound, slot, name);
                    return new(SlotToPort(slot), NewProcess: false);
                }

                evictNetIdAfterSpawn = SlotToNetId(slot);
                CouchCoopLog.Stderr($"headless netId-bound spawn slot={slot} netId={SlotToNetId(slot)} name={name} session={sessionId:N}");
            }
            else if (name is not null && _nameToSlot.TryGetValue(name, out var claimedSlot))
            {
                slot = claimedSlot;
                if (_runFinishedCleanup.ContainsKey(slot)) return null;
                BindSeatLocked(sessionId, slot);

                if (_processBySlot.ContainsKey(slot))
                {
                    // Headless still live → share it (e.g. a second browser tab with the same name).
                    CouchCoopLog.Stderr($"headless reuse slot={slot} pid={SlotPidLocked(slot)} name={name} newSession={sessionId:N}");
                    // Still a BINDING (this session now owns the slot), so report it: the live instance's netId
                    // may have lost its name override in the meantime (e.g. a lobby disconnect cleared it), and
                    // re-asserting costs one idempotent action.
                    ReportSlotBound(onSlotBound, slot, name);
                    return new(SlotToPort(slot), NewProcess: false);
                }

                // A dead seat can respawn on the same netId between runs. Evict any stale peer after releasing
                // the lock so the replacement can join with that identity.
                reusingClaim = true;
                evictNetIdAfterSpawn = SlotToNetId(slot);
                CouchCoopLog.Stderr($"headless reconnect slot={slot} netId={SlotToNetId(slot)} name={name} session={sessionId:N}");
            }
            else
            {
                slot = newSlot;
                if (slot == 0)
                {
                    var pendingSeat = _pendingPeerCleanup
                        .Where(entry => entry.Key >= MinSlot && entry.Key <= maxSlot
                            && !_processBySlot.ContainsKey(entry.Key))
                        .Select(entry => entry.Value)
                        .FirstOrDefault();
                    if (pendingSeat is not null)
                    {
                        ConnectionRegistry.Shared.Fail(sessionId, "seat-cleanup-pending",
                            "A previous client still owns a network seat.",
                            "Retry after the host removes that peer, or restart the host.",
                            pendingSeat.Reason);
                    }
                    // Every slot has a LIVE process. The one refusal a host can actually do something
                    // about: close a window, or raise the lobby cap.
                    return null;
                }
                SetSeatBindingLocked(sessionId, slot);
                if (name is not null) _nameToSlot[name] = slot;
            }

            // Reuse has already returned. Refuse a new process during an active run because the host
            // will reject its join. The load-saved-run lobby still allows launches.
            if (runInProgress)
            {
                CouchCoopLog.Stderr(
                    $"headless spawn refused slot={slot} netId={SlotToNetId(slot)} name={name}: a run is in progress");
                ConnectionRegistry.Shared.Fail(
                    sessionId,
                    HeadlessDisconnectReason.RunInProgressCode,
                    "The run is already in progress, so this player's game cannot be started for it.",
                    "The host has to reload the saved run to let this player back in.",
                    $"No game process is running for netId {SlotToNetId(slot)} and the host refuses any client that "
                    + "is not already connected once a run has begun, so no new one was launched.");
                // Unwind exactly as the port-owner refusal below does: drop this session, and keep a claim we did
                // not create — the player's seat stays theirs for the rejoin once the host reloads the save.
                RemoveSeatBindingLocked(sessionId);
                if (!reusingClaim) RemoveNameForSlotLocked(slot);
                return null;
            }

            // A pinned seat or a lobby with no free ports cannot route around this conflict.
            // Refuse before launching because the browser will be sent to the assigned port.
            if (occupiedSeatPorts.TryGetValue(slot, out var portOwner))
            {
                var verdict = SeatReadinessVerdict.Describe(new SeatReadinessFacts(
                    ExpectedPort: SlotToPort(slot),
                    ReportedPort: 0,
                    PortOwner: portOwner,
                    HostMember: false,
                    NativePhase: null,
                    HeartbeatFresh: false,
                    ListenerResponding: null,
                    ProbeFailure: null,
                    TcpReachability: SeatPortReachability.NotProbed,
                    ConnectedBrowserCount: 0,
                    // No seat was spawned on this slot, so nothing has reported arrivals — "has not said",
                    // which is not the same as "nothing ever reached it" and must not read as one.
                    SeatViewerArrivals: null,
                    ElapsedMs: 0,
                    DeadlineMs: (long)SeatReadyTimeout.TotalMilliseconds));
                var issue = verdict.Issue;
                CouchCoopLog.Stderr(
                    $"headless spawn refused slot={slot} port={SlotToPort(slot)}: {portOwner}");
                ConnectionRegistry.Shared.Fail(sessionId, issue.Code, issue.Summary, issue.Action, issue.Detail);
                // Unwind exactly as the launch-refused path does: drop this session, and only forget the claim if
                // WE just created it — a reconnect's pre-existing claim stays so the player can retry on the same
                // netId once the port is freed.
                RemoveSeatBindingLocked(sessionId);
                if (!reusingClaim) RemoveNameForSlotLocked(slot);
                return null;
            }

            if (_pendingPeerCleanup.TryGetValue(slot, out var pendingCleanup))
            {
                ConnectionRegistry.Shared.Fail(sessionId, "seat-cleanup-pending",
                    "A previous client still owns this network seat.",
                    "Retry after the host removes that peer, or restart the host.", pendingCleanup.Reason);
                RemoveSeatBindingLocked(sessionId);
                if (!reusingClaim) RemoveNameForSlotLocked(slot);
                return null;
            }

            // Report the binding before launch so the host can set the display name before the seat joins.
            ReportSlotBound(onSlotBound, slot, name);

            // Update running seats and have the roster ready before the new seat reports relay readiness.
            WriteMultiplayerNamesFileLocked(slot, name);

            // Handle failures around the injected launcher so the real process and test fakes share cleanup.
            IHeadlessProcess? proc;
            try
            {
                // A binding callback can initiate teardown reentrantly while this lock is held.
                if (_disposed || _hostExiting) return null;
                PrepareConnectionLocked(slot, sessionId, routeMode);
                proc = _launcher(slot);
            }
            catch (Exception launchError)
            {
                CouchCoop.Mod.Connections.ConnectionRegistry.Shared.Fail(sessionId, "launch-exception",
                    "The game process could not be launched.", "Check the game installation and retry. Copy this report if it fails again.", launchError.ToString());
                ForgetConnectionLocked(slot);
                // Unwind a thrown launch so a retry cannot reuse a binding with no listening process.
                RemoveSeatBindingLocked(sessionId);
                if (!reusingClaim) RemoveNameForSlotLocked(slot);
                throw; // the join handler converts this into a visible `joinRejection: "join-failed"`
            }

            if (proc is null)
            {
                // A null launcher result is not always a mystery. When LaunchReal refused for a missing
                // listener, CouchSeatAvailability names either the known bind failure or a host start that
                // CouchCoop never observed. A genuine Process.Start null keeps the generic sentence.
                var (code, summary, action, detail) = CouchSeatAvailability.UnavailableDetail is { } couchSeatRefusal
                    ? (CouchSeatAvailability.UnavailableCode!,
                        CouchSeatAvailability.UnavailableCode == CouchSeatAvailability.HostTransportNotStartedCode
                            ? CouchSeatAvailability.HostTransportNotStartedSummary : CouchSeatAvailability.IssueSummary,
                        CouchSeatAvailability.UnavailableCode == CouchSeatAvailability.HostTransportNotStartedCode
                            ? CouchSeatAvailability.HostTransportNotStartedAction : CouchSeatAvailability.IssueAction,
                        couchSeatRefusal)
                    : ("launch-refused",
                        "The game process did not start.",
                        "Make sure the host lobby is accepting couch players, then retry.",
                        "The process launcher returned no process handle. No further cause is available.");
                CouchCoop.Mod.Connections.ConnectionRegistry.Shared.Fail(sessionId, code, summary, action, detail);
                ForgetConnectionLocked(slot);
                // Spawn failed: drop this session. Only forget the claim if WE just created it (a new name) —
                // a reconnect's pre-existing claim is left intact so the player can retry on the same netId.
                RemoveSeatBindingLocked(sessionId);
                if (!reusingClaim) RemoveNameForSlotLocked(slot);
                return null;
            }
            _processBySlot[slot] = proc;
            _finishedSlots.Remove(slot);
            QueueOwnedSeatCountChangedLocked();
            if (_ownedConnections.TryGetValue(slot, out var owned))
            {
                owned.Process = proc;
                CouchCoop.Mod.Connections.ConnectionRegistry.Shared.BindProcess(sessionId, proc.Id, owned.Generation);
            }
        }

        // Clear the stale peer outside the lock so the replacement can reconnect with the same netId.
        if (evictNetIdAfterSpawn is ulong staleNetId)
        {
            try { _evictStalePeer?.Invoke(staleNetId); }
            catch (Exception ex) { CouchCoopLog.Stderr($"evict stale peer netId={staleNetId} failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        return new(SlotToPort(slot), NewProcess: true);
    }

    private void BindSeatLocked(Guid sessionId, int slot)
    {
        // A return replaces the retired grace binding; all live devices keep their bindings.
        if (_browserReconnectPending.TryGetValue(slot, out var pending) && pending.SessionId != sessionId
            && _sessionToSlot.GetValueOrDefault(pending.SessionId) == slot)
            RemoveSeatBindingLocked(pending.SessionId);
        SetSeatBindingLocked(sessionId, slot);
        CancelBrowserReconnectGraceLocked(slot);
        _detachedSlots.Remove(slot);
    }

    private void SetSeatBindingLocked(Guid sessionId, int slot)
    {
        if (_ownedConnections.TryGetValue(slot, out var owned)) owned.PresentationReturnUntil = null;
        _sessionToSlot[sessionId] = slot;
        if (_sessionClaims.Contains(sessionId)) _sessionSeatBindings.Add(sessionId);
        else _sessionSeatBindings.Remove(sessionId);
        SeatDevicesChanged?.Invoke();
    }

    private void RemoveSeatBindingLocked(Guid sessionId)
    {
        _sessionSeatBindings.Remove(sessionId);
        if (_sessionToSlot.Remove(sessionId)) SeatDevicesChanged?.Invoke();
    }

    /// <summary>
    /// Reports the netId and name under <c>_lock</c> before launch. Callbacks must avoid re-entry and
    /// must never wait on threads that need the lock. Callback exceptions cannot abort the join.
    /// </summary>
    private static void ReportSlotBound(Action<ulong, string?>? onSlotBound, int slot, string? name)
    {
        if (onSlotBound is null) return;
        try
        {
            onSlotBound(SlotToNetId(slot), name);
        }
        catch (Exception ex)
        {
            CouchCoopLog.Stderr($"slot-bound callback netId={SlotToNetId(slot)} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <param name="occupiedPortSlots">
    /// Prefer free ports. If all candidates are occupied, select one so the caller can report a port conflict.
    /// </param>
    private int AllocateSlotForNewNameLocked(int maxSlot, IReadOnlyDictionary<int, string>? occupiedPortSlots = null)
    {
        if (occupiedPortSlots is { Count: > 0 })
        {
            var free = PickSlotForNewNameLocked(maxSlot, slot => !_pendingPeerCleanup.ContainsKey(slot) && !occupiedPortSlots.ContainsKey(slot));
            if (free != 0) return free;
        }

        return PickSlotForNewNameLocked(maxSlot, slot => !_pendingPeerCleanup.ContainsKey(slot));
    }

    private int PickSlotForNewNameLocked(int maxSlot, Func<int, bool> acceptable)
    {
        var claimed = _nameToSlot.Values.Concat(_unclaimedSeatNames.Keys).ToHashSet();
        for (var s = MinSlot; s <= maxSlot; s++)
            if (!_processBySlot.ContainsKey(s) && !claimed.Contains(s) && acceptable(s)) return s;
        for (var s = MinSlot; s <= maxSlot; s++)
            if (!_processBySlot.ContainsKey(s) && acceptable(s)) { RemoveNameForSlotLocked(s); return s; }
        return 0;
    }
}
