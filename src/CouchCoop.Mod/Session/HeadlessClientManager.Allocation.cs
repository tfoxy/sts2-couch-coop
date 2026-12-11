using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;

namespace CouchCoop.Mod.Session;

public sealed partial class HeadlessClientManager
{
    /// <summary>
    /// Which seat ports are already owned by something else on this computer, measured BEFORE <c>_lock</c> is
    /// taken and handed to the locked allocation as a plain lookup.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The pre-lock timing is the same rule <see cref="MaxSlot"/> documents, for a different reason: this probe
    /// does not marshal to the game's main thread, but it CAN block for
    /// <see cref="SeatPortAvailability.ProbeTimeout"/> per port when a local firewall rule drops the packet
    /// instead of refusing it — and the main thread takes <c>_lock</c> on every screen change. Probes run
    /// concurrently so a pathological port costs one timeout for the whole survey, not one each.
    /// </para>
    /// <para>
    /// A slot already running one of OUR seats surveys as occupied (its own listener answers). That is harmless:
    /// every branch that could act on the result returns earlier for a live process.
    /// </para>
    /// </remarks>
    private async Task<Dictionary<int, string>> SurveySeatPortsAsync(
        int maxSlot,
        string? displayName,
        ulong? targetNetId,
        CancellationToken cancellationToken)
    {
        var slots = new List<int>();
        void Consider(int slot)
        {
            if (slot >= MinSlot && slot <= maxSlot && !slots.Contains(slot)) slots.Add(slot);
        }

        if (targetNetId is ulong netId && TryNetIdToSlot(netId, maxSlot, out var boundSlot)) Consider(boundSlot);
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
    /// The highest slot currently allocatable: <see cref="MinSlot"/> plus however many seats the live lobby has
    /// room for, clamped to <see cref="SlotCeiling"/>.
    /// <para>
    /// Read FRESH on every use rather than cached at construction, deliberately. The two multiplayer limit mods
    /// raise the lobby cap at different moments — "Unlimited" rewrites the argument the lobby is built with (right
    /// from the start), while "Multiplayer Limit Break" writes the field from its own join/connect hooks (so an
    /// early read still sees the stock 4) — and the host mod is constructed long before either has run. A cached
    /// cap would pin us to whatever happened to be true at startup.
    /// </para>
    /// <para>
    /// NEVER evaluate this while holding <c>_lock</c>. The probe (CouchCoopLobbyParticipation.MaxCouchSeats) is a
    /// lobby-cap read that BLOCKS on a marshal to the game's main thread, and the main thread itself takes <c>_lock</c>
    /// (<see cref="DescribeSeats()"/> via the screen-change session resend, <see cref="Dispose"/> at shutdown) — so a
    /// probe under the lock is an ABBA deadlock that freezes the whole game. That was the room-load freeze: a room
    /// change fires the session resend on BOTH the scene-watcher thread and the main thread; the watcher won the
    /// lock, evaluated this inside it, and parked forever on a main thread that was parked on the lock. Public
    /// entry points snapshot this once, before locking, and hand the value to their locked helpers.
    /// </para>
    /// </summary>
    private int MaxSlot
    {
        get
        {
            // UNPROBED (a standalone server, a test) is a different answer from PROBED-AND-UNKNOWN. With no probe
            // nothing here has ever known the lobby and the stock three seats are the historical behaviour. A
            // probe that reports null means there is a host but no lobby to ask RIGHT NOW — mid-run, or on the
            // main menu — and the stock three would then be a cap we invented: the netId-BOUND respawn path is
            // live exactly then, so assuming three is how a mid-run rejoin by seat 1005 of an eight-player game
            // used to be refused as "not a seat". With no cap to apply, the guard band is the only real limit,
            // which is what it is for. Nothing widens the NEW-peer window, which MirrorJoinContext.SpawnAllowed
            // still shuts whenever there is no lobby.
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

    // The top slot for a lobby with room for `seats` couch seats: `probed` says whether anyone asked the lobby at all
    // (see MaxSlot's remarks for why unprobed and probed-and-unknown differ).
    private static int SlotForSeats(int? seats, bool probed)
    {
        var ceiling = SlotCeiling - MinSlot + 1;
        var effective = seats ?? (probed ? ceiling : DefaultSeats);
        return MinSlot - 1 + Math.Clamp(effective, 1, ceiling);
    }

    /// <summary>
    /// <see cref="MaxSlot"/> for a caller that has ALREADY read the live lobby's couch-seat room (with the roster, in
    /// one hop to the main thread) and hands it in, so this asks the game nothing. A manager built with no probe was
    /// never told there is a lobby to ask and keeps the stock three seats whatever it is handed, exactly as
    /// <see cref="MaxSlot"/> does; a manager with a probe treats a null answer as "no lobby to ask right now".
    /// </summary>
    private int MaxSlotFromCap(int? maxCouchSeats)
        => _maxSeatsProbe is null ? SlotForSeats(null, probed: false) : SlotForSeats(maxCouchSeats, probed: true);

    /// <summary>
    /// Whether the host's game is currently INSIDE a run (anything past character select). The one question that
    /// decides whether a seat whose process is gone may be launched again — see the refusal in
    /// <see cref="AllocateHeadless"/>.
    /// <para>
    /// FALSE on the multiplayer load-saved-run lobby, deliberately and load-bearingly: the host is between runs
    /// there (no live run, a save waiting to be resumed), and that lobby is the one screen a departed seat
    /// genuinely CAN rejoin through. Gating on this predicate therefore shuts the mid-run launch without touching
    /// the rejoin flow that works.
    /// </para>
    /// <para>
    /// Do not evaluate this while holding <c>_lock</c>; public entry points snapshot it before locking and hand the
    /// value down. The production probe is one typed member read (no state snapshot, no marshal), so today it could
    /// not deadlock; the discipline stays because the probe is an injected delegate, and one that waited on the
    /// game's main thread — which takes <c>_lock</c> — would bring back the deadlock <see cref="MaxSlot"/> spells out.
    /// </para>
    /// <para>
    /// A missing probe, or one that throws, reads as NO RUN. The gate exists to refuse a launch the host would
    /// reject anyway, so guessing "in a run" from an unreadable state would cost a player their seat on a screen
    /// where nothing was wrong; the game refuses the peer itself if we are wrong the other way.
    /// </para>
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
    /// Ensures a headless instance exists for <paramref name="sessionId"/> and returns its
    /// browser-server port once it responds to HTTP. Returns null if all slots are occupied
    /// or if the headless process fails to become ready within <see cref="DefaultSeatReadyTimeoutSeconds"/>
    /// (overridable — see <see cref="SeatReadyTimeoutEnvironmentVariable"/>).
    /// <para>
    /// A player's <paramref name="displayName"/> CLAIMS a slot (→ a fixed netId) for the host's lifetime. A
    /// same-name return reuses that slot: if its headless is still LIVE it is shared as-is — that shared instance
    /// is the whole mid-run RECONNECT, and it is load-bearing: the browser goes away, the seat's process keeps
    /// playing (see <see cref="MarkDetached"/>), and the returning browser re-attaches to the peer the run still
    /// has. If the process is GONE the claim is remembered but a replacement can only be launched between runs;
    /// see <see cref="RunInProgress"/> and the refusal in <see cref="AllocateHeadless"/>.
    /// </para>
    /// <para>
    /// When <paramref name="allowNewSlot"/> is false, only REUSE of an existing name claim is permitted — a
    /// brand-new name returns null instead of launching, so no NEW mirror client is instanced mid-run. That flag
    /// is about a new PLAYER; whether a claimed-but-dead seat may be re-launched is a separate question, answered
    /// by <see cref="RunInProgress"/> (a launch mid-run is refused on every path).
    /// </para>
    /// <para>
    /// <paramref name="onSlotBound"/> reports <c>(netId, name)</c> the moment this player's slot is bound —
    /// BEFORE the headless process is launched, and therefore ~20-60s before this method returns (readiness).
    /// It exists so the caller can register the display-name override for that netId early enough to beat the
    /// HOST's nameplate: the host writes <c>NRemoteLobbyPlayer</c>'s label ONCE in <c>_Ready()</c> from
    /// <c>PlatformUtil.GetPlayerNameRaw</c>, whose fallback is the durable <c>mp_names.json</c> roster as the host
    /// process parsed it at ITS start — i.e. whoever last held this netId, possibly in an earlier session.
    /// Registering only after readiness (the old behavior) always lost that race, so a NEW joiner's widget kept
    /// the fallback name. The cure is this early override, not erasing the roster (it is deliberately durable —
    /// see <see cref="MultiplayerNamesFile"/>): an override always wins where one exists.
    /// See <see cref="ReportSlotBound"/> for the callback's re-entrancy contract.
    /// </para>
    /// <para>
    /// <paramref name="targetNetId"/> switches slot selection from "by name" to "by SEAT": the slot is
    /// <c>netId - 1000</c> (<see cref="TryNetIdToSlot"/>) instead of whatever <see cref="AllocateSlotForNewNameLocked"/>
    /// happens to pick. This is what makes a rejoin THROUGH THE LOAD-SAVED-RUN LOBBY work at all: that lobby
    /// disconnects any client whose netId is not in the loaded save (<c>NetError.NotInSaveGame</c>), so a headless
    /// spawned on a name-chosen slot almost never carries the seat's netId and is bounced on arrival, no matter
    /// how the picker labelled it. Passing the seat's netId here is the whole cure. It does NOT open a rejoin into
    /// a RUNNING run — nothing does; see <paramref name="runInProgress"/>. Everything else on this method is
    /// unchanged and applies equally: the slot is still name-CLAIMED (so a later same-name return reuses it), a
    /// live instance on that slot is still shared rather than respawned, a detach is still cleared, and
    /// <paramref name="onSlotBound"/> still fires before the launch.
    /// </para>
    /// </summary>
    /// <param name="maxSlot">
    /// The caller's PRE-LOCK snapshot of <see cref="MaxSlot"/>. Taken by the caller, not here, because the same
    /// value is needed to decide which seat ports to survey — and both must be settled before <c>_lock</c>.
    /// </param>
    /// <param name="runInProgress">
    /// The caller's PRE-LOCK snapshot of <see cref="RunInProgress"/> — taken by the caller for the same reason
    /// <paramref name="maxSlot"/> is (see <see cref="RunInProgress"/>).
    /// True refuses every LAUNCH here; it never touches the reuse of a process that is already running.
    /// </param>
    /// <param name="occupiedSeatPorts">
    /// Seat slots whose browser port already has a foreign owner (see <see cref="SurveySeatPortsAsync"/>). A
    /// brand-new player is routed around them; a PINNED seat — a netId-bound rejoin, or a returning name whose
    /// claim is its identity in the host's run — cannot move, so an owner on its port fails the join immediately
    /// with <see cref="SeatReadinessVerdict.PortTakenCode"/> rather than spawning a seat the browser could never
    /// reach.
    /// </param>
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
        ulong? targetNetId = null)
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
                && (targetNetId is null || SlotToNetId(slot) == targetNetId.Value))
            {
                CancelBrowserReconnectGraceLocked(slot);
                _detachedSlots.Remove(slot);
                return new(SlotToPort(slot), NewProcess: false);
            }

            // Drop dead PROCESS handles for orphaned/crashed headless (Release never ran). KEEPS each slot's
            // name claim so a same-name reconnect re-spawns on the same slot/netId (see ReapDeadSlotsLocked).
            ReapDeadSlotsLocked();

            // A netId-BOUND request names its slot outright; a plain request resolves one from the display name.
            int? boundSlot = null;
            if (targetNetId is ulong wantedNetId)
            {
                if (!TryNetIdToSlot(wantedNetId, maxSlot, out var seatSlot))
                {
                    // The caller handed us a netId that is not one of our seats (the host itself, a genuine remote
                    // player, a garbled id). Refusing here — rather than clamping into range — keeps us from ever
                    // spawning an instance that impersonates somebody else's peer.
                    CouchCoopLog.Stderr($"headless netId-bound join rejected: netId={wantedNetId} is not a couch-coop seat");
                    return null;
                }

                boundSlot = seatSlot;
            }

            // Same display name → reuse that player's claimed slot (→ same netId). Take over this session.
            var reusingClaim = false;
            if (boundSlot is int seatBoundSlot)
            {
                // ---- netId-BOUND path ------------------------------------------------------------------------
                // The seat, not the name, decides the slot. Everything below mirrors the name-reuse branch (session
                // takeover, detach clear, live-instance sharing, respawn + stale-peer eviction) — only the SELECTION
                // differs. The name claim is then (re)pointed at this slot so a later plain same-name return lands
                // back on the same seat.
                slot = seatBoundSlot;
                foreach (var sk in _sessionToSlot.Where(p => p.Value == slot && p.Key != sessionId).Select(p => p.Key).ToList())
                    _sessionToSlot.Remove(sk);
                _sessionToSlot[sessionId] = slot;
                CancelBrowserReconnectGraceLocked(slot);
                _detachedSlots.Remove(slot);

                // Whether this counts as consuming a NEW slot: an already-claimed seat is a reconnect (always
                // allowed, exactly as the name-reuse branch is), an unclaimed one is a fresh instance and obeys
                // allowNewSlot. The caller widens that window for a seat that already exists in the live run or the
                // loaded save (CouchCoopLobbyParticipation.DescribeMirrorJoinContext) — that is a RESPAWN of an
                // existing peer, which the game accepts, not a new peer joining mid-run.
                var seatAlreadyClaimed = _nameToSlot.ContainsValue(slot);
                if (!seatAlreadyClaimed && !allowNewSlot)
                {
                    _sessionToSlot.Remove(sessionId);
                    return null;
                }

                reusingClaim = seatAlreadyClaimed;
                if (name is not null)
                {
                    // Re-point the claim: drop any OTHER slot this name held, and any OTHER name holding this slot,
                    // so the name↔slot map stays a bijection (RemoveNameForSlotLocked / the dictionary do one each).
                    _nameToSlot.Remove(name);
                    RemoveNameForSlotLocked(slot);
                    _nameToSlot[name] = slot;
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
                // Detach any OTHER session bound to this slot so its WS-close doesn't kill our (re)used process.
                foreach (var sk in _sessionToSlot.Where(p => p.Value == slot && p.Key != sessionId).Select(p => p.Key).ToList())
                    _sessionToSlot.Remove(sk);
                _sessionToSlot[sessionId] = slot;
                CancelBrowserReconnectGraceLocked(slot);
                // The browser is back: this slot is no longer "browser-gone, kept alive mid-run".
                _detachedSlots.Remove(slot);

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

                // Claimed but the headless died → re-spawn on the SAME slot (same netId) below, so that BETWEEN
                // RUNS the returning player presents the identity the lobby (or the loaded save) knows them by.
                //
                // THIS IS NOT A MID-RUN REJOIN, and it used to claim it was. The comment here read "so the host's
                // run-in-progress rejoin accepts this returning player"; the host does no such thing. Observed on
                // a live host after a seat's process died mid-run and the browser auto-reconnected by name — the
                // replacement instance was spawned on the same slot, carried the same netId 1002, and the host
                // refused it on arrival anyway:
                //
                //   [StartRunLobby (…)] Client 1002 connected but we are already beginning the run!
                //   [ENetHost] Disconnecting client 1002, reason: RunInProgress
                //
                // 1002 WAS a player in that run. Being the run's own netId is not enough: the host admits peers
                // while the lobby is up and stops when the run begins, so a process that is not already connected
                // has no way back in until the host reloads the save. The `runInProgress` gate below is what stops
                // us from spending ~30s of the player's time launching a seat to be refused.
                //
                // Evict any stale peer on this netId after the lock (see evictNetIdAfterSpawn) in case the dead
                // headless's Release never ran (ungraceful drop / no clean WS close).
                reusingClaim = true;
                evictNetIdAfterSpawn = SlotToNetId(slot);
                CouchCoopLog.Stderr($"headless reconnect slot={slot} netId={SlotToNetId(slot)} name={name} session={sessionId:N}");
            }
            else
            {
                // No existing claim for this name → serving it would LAUNCH a new headless. Forbidden mid-run
                // (allowNewSlot:false): the host's run no longer accepts a newly joining peer. The reuse branch
                // above (an existing claim) is unaffected, so a mid-run RECONNECT still works.
                if (!allowNewSlot) return null;
                // New (or anonymous) player → a fully-free slot, else reclaim a claimed-but-dead one. A brand-new
                // player has no netId to keep, so a slot whose port is already owned by something else is simply
                // skipped: they join on the next one instead of failing at all.
                slot = AllocateSlotForNewNameLocked(maxSlot, occupiedSeatPorts);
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
                _sessionToSlot[sessionId] = slot;
                if (name is not null) _nameToSlot[name] = slot;
            }

            // THE MID-RUN LAUNCH GATE. Every branch above that could hand back a LIVE process has already
            // returned, so reaching this line means we are about to start a new game process and walk it up to
            // the host's ENet listener. The host will refuse it: once the run begins it disconnects any client
            // that is not already connected, its own seats included (see the log quoted in the reconnect branch
            // above). Refusing here instead costs the player a second and an accurate sentence, where letting it
            // through costs ~30s of "Joining…" and then the generic "check that game and mod versions match".
            //
            // Scoped as tightly as the defect: this refuses a LAUNCH, never a REUSE — the mid-run browser
            // reconnect to a seat whose process is still playing is the load-bearing path here and returns above,
            // untouched. And RunInProgress reads FALSE on the multiplayer load-saved-run lobby, which is the one
            // screen a departed seat genuinely can come back through, so that flow stays open too.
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
                _sessionToSlot.Remove(sessionId);
                if (!reusingClaim) RemoveNameForSlotLocked(slot);
                return null;
            }

            // The slot is settled and we are about to SPAWN on it (every reuse branch above has already returned).
            // If its browser port has a foreign owner, this join cannot work: the host hands the browser
            // SlotToPort(slot) and probes that same port, and the seat is no longer allowed to walk away from it.
            // Failing here costs about a second; the alternative is the 75-second deadline and a message that
            // blames the seat's listener. The brand-new-name branch above has already preferred a free port, so
            // reaching this line means the slot could not move — a netId-bound rejoin, a returning name whose
            // claim IS its identity in the host's run, or a lobby in which every seat port is taken.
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
                _sessionToSlot.Remove(sessionId);
                if (!reusingClaim) RemoveNameForSlotLocked(slot);
                return null;
            }

            if (_pendingPeerCleanup.TryGetValue(slot, out var pendingCleanup))
            {
                ConnectionRegistry.Shared.Fail(sessionId, "seat-cleanup-pending",
                    "A previous client still owns this network seat.",
                    "Retry after the host removes that peer, or restart the host.", pendingCleanup.Reason);
                _sessionToSlot.Remove(sessionId);
                if (!reusingClaim) RemoveNameForSlotLocked(slot);
                return null;
            }

            // The slot (→ netId) is now bound to this player, on BOTH paths above (a reconnect respawn on an
            // existing claim, and a brand-new claim). Report it BEFORE the spawn below so the caller's display-name
            // override is in place while the headless is still loading — the host only builds that player's
            // NRemoteLobbyPlayer nameplate when the instance completes its ENet handshake, ~10-15s from here.
            ReportSlotBound(onSlotBound, slot, name);

            // Publish the active roster (this joiner, every other named slot, and the host's published view of
            // everyone else — see PublishRosterNames) so the headless we're about to launch resolves real display
            // names instead of raw netIds. Written before the process starts so its NullPlatformUtilStrategy reads
            // the fresh file at construction.
            WriteMultiplayerNamesFileLocked(slot, name);

            // The launch is wrapped HERE rather than inside LaunchReal, deliberately: LaunchReal is only
            // reachable with a real game executable, so failure handling written inside it would be
            // unreachable from the unit suite. Wrapping `_launcher(slot)` means the FakeProcess harness
            // exercises both failure shapes — a null return and a throw — which is where the interesting
            // behaviour is.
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
                // A launcher that THROWS must unwind exactly like one that returns null. Without this the binding
                // made above survives the failure, and the viewer's very next attempt short-circuits at the top of
                // this method to `return SlotToPort(slot)` — handing the browser a port that nothing is listening
                // on, which is a WORSE outcome than the failure it is retrying. Found by the retry leg of
                // BrowserServerRouteTests.AssertJoinFaultReachesTheViewerAsync; the shipped
                // KeyNotFoundException (see ApplyMemoryTuning) was exactly such a throw.
                _sessionToSlot.Remove(sessionId);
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
                _sessionToSlot.Remove(sessionId);
                if (!reusingClaim) RemoveNameForSlotLocked(slot);
                return null;
            }
            _processBySlot[slot] = proc;
            QueueOwnedSeatCountChangedLocked();
            if (_ownedConnections.TryGetValue(slot, out var owned))
            {
                owned.Process = proc;
                CouchCoop.Mod.Connections.ConnectionRegistry.Shared.BindProcess(sessionId, proc.Id, owned.Generation);
            }
        }

        // Reconnect respawn: clear any stale ENet peer on this netId now (off the lock), well before the freshly
        // spawned headless finishes loading assets and attempts its handshake (~10-15s) — so the host accepts the
        // same-netId rejoin instead of rejecting it as an IdCollision. No-op if the peer was already evicted.
        if (evictNetIdAfterSpawn is ulong staleNetId)
        {
            try { _evictStalePeer?.Invoke(staleNetId); }
            catch (Exception ex) { CouchCoopLog.Stderr($"evict stale peer netId={staleNetId} failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        return new(SlotToPort(slot), NewProcess: true);
    }

    /// <summary>
    /// Hand the caller the netId this player just bound, plus the name they bound it with, so a display-name
    /// override can be registered before the headless exists (see <see cref="EnsureHeadlessAsync"/>).
    /// <para>
    /// RE-ENTRANCY CONTRACT — read before wiring a callback: this runs INSIDE <c>_lock</c>, deliberately, because
    /// the whole point is to fire before <c>_launcher(slot)</c>. A callback therefore MUST NOT (a) re-enter this
    /// manager (self-deadlock) or (b) block waiting on another thread that can take <c>_lock</c> — notably the
    /// Godot main thread, which enters <see cref="Dispose"/> at game shutdown. The in-repo caller
    /// (CouchCoopWebSocketConnection) satisfies (b) by handing its <c>SetClientName</c> action to the thread pool
    /// instead of blocking on the main-thread marshal. Exceptions are swallowed: a naming callback must never
    /// abort a join.
    /// </para>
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
    /// Slots whose browser port already has a foreign owner. Preferred AGAINST, not forbidden: a new player who
    /// can take another seat should just take it, but when every candidate's port is occupied the honest outcome
    /// is the named <see cref="SeatReadinessVerdict.PortTakenCode"/> failure the caller raises — not "no seat
    /// available", which would send the host looking for a window to close.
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
        var claimed = _nameToSlot.Values.ToHashSet();
        for (var s = MinSlot; s <= maxSlot; s++)
            if (!_processBySlot.ContainsKey(s) && !claimed.Contains(s) && acceptable(s)) return s;
        for (var s = MinSlot; s <= maxSlot; s++)
            if (!_processBySlot.ContainsKey(s) && acceptable(s)) { RemoveNameForSlotLocked(s); return s; }
        return 0;
    }
}
