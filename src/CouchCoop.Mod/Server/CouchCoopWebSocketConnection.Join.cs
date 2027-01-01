using System.Net;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Session;
using CouchCoop.MirrorProtocol.Envelopes;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopWebSocketConnection
{
    /// <summary>
    /// Register the browser-chosen display name for a headless slot's netId at SLOT-BIND time — the callback
    /// <see cref="HeadlessClientManager.EnsureHeadlessAsync"/> fires before it launches the instance.
    /// <para>
    /// Dispatched to the thread pool on purpose. The manager invokes this while holding its internal slot lock
    /// (that is what makes "before the spawn" possible), whereas <c>SetClientName</c> executes a semantic action
    /// that marshals to — and blocks on — the Godot main thread. The main thread takes that same slot lock when it
    /// disposes the manager at game shutdown, so blocking here would be a lock-order inversion (a hang on exit).
    /// Handing the action off keeps the lock held for microseconds; the action itself still lands many seconds
    /// before the headless finishes loading and the host builds its nameplate.
    /// </para>
    /// </summary>
    private void RegisterClientNameAtSlotBind(ulong netId, string? displayName)
    {
        _ = Task.Run(() =>
        {
            try
            {
                _lobby.SetClientName(netId, displayName);
            }
            catch (Exception exception)
            {
                // Naming is cosmetic: never let it surface as a failed join.
                CouchCoopLog.Stderr($"early SetClientName({netId}) failed: {exception.GetType().Name}: {exception.Message}");
            }
        });
    }

    /// <summary>
    /// Merge a visit id into THIS connection, so the HTTP arrivals that preceded the socket belong to the
    /// same attempt instead of forming a second, ownerless record. Untrusted input: anything that is not a
    /// minted visit id is dropped, and a value that matches nothing is simply a no-op.
    /// </summary>
    private void PromoteVisit(BrowserSessionHandle session, string? visitId)
    {
        var visit = ConnectionArrivalLog.NormalizeVisitId(visitId);
        if (visit is null) return;
        _arrivals.Promote(visit, session.Id);
        // A seat has no registry rows of its own — it reports through HeadlessConnectionReporter — so only the
        // host records the correlation as a fact on the row.
        if (!CouchCoopMod.IsHeadlessClient)
            ConnectionRegistry.Shared.RecordDiagnostic(session.Id, "visit", visit);
    }

    private bool TryStartJoin(BrowserSessionHandle session, BrowserJoinRequestEnvelope join, CancellationToken cancellationToken)
        => _joinOperation.TryStart(cancellationToken, token => RunJoinAsync(session, join, token));

    /// <summary>
    /// Which <c>joinRejection</c> code answers a spawn that came back with NO port, and the English evidence
    /// tail that rides under it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// THE NAMED CAUSES SURVIVE THE REJECTION. The seat readiness verdict already classifies four unrelated
    /// conditions, each with its own fix, and each already has translated copy on both the host panel and the
    /// phone (<c>MIRROR_SEAT_NOTICE_KEYS</c>). But a join that is REFUSED used to collapse all of them into
    /// "spawn-failed", whose copy is "Couldn't start your game view — please try again": an invitation to retry
    /// something no retry can fix. In one observed case a pinned rejoin onto a port another program owned
    /// failed within a second and told the player exactly that — while the sentence it needed
    /// ("Nothing to change on this device — ask whoever is hosting to restart Slay the Spire 2") already existed,
    /// translated, in all 14 catalogs, reachable only down the redirect path.
    /// </para>
    /// <para>
    /// So the three named seat causes are forwarded VERBATIM as the rejection code and the client renders them
    /// through the same seat-notice surface the redirect path uses. Any other code — including a future one this
    /// build has never heard of — falls through to the arms below, unchanged.
    /// </para>
    /// <para>
    /// Ordering: a named cause outranks the spawn-window arms for the same reason
    /// <see cref="HeadlessDisconnectReason.RunInProgressCode"/> does — it is a statement about WHY the seat could
    /// not be served, and the window is only a statement about whether one was allowed to be tried.
    /// </para>
    /// </remarks>
    internal static (string Rejection, string? Detail) ClassifyFailedSpawn(
        ConnectionIssue? failure,
        bool spawnAllowed,
        bool isSeatRejoin,
        bool hasNameClaim)
    {
        var evidence = failure?.Detail ?? failure?.Summary;

        if (failure?.Code == HeadlessDisconnectReason.RunInProgressCode)
        {
            // The allocator refused to LAUNCH into a running run. Rule 6 in the join decision catches this
            // for every join the seat table has an opinion on; reaching here means it did not (no seat table,
            // or a seat whose verdict had not been evaluated yet), so the same answer is given from the same
            // code the picker's disabled rows carry. Not "spawn-failed": nothing failed and a retry changes
            // nothing until the host reloads the save, so copy that invites an immediate retry would be a lie.
            return (MirrorSeatStatuses.UnavailableRejection, evidence);
        }

        if (failure?.Code is SeatReadinessVerdict.PortTakenCode
            or SeatReadinessVerdict.PortBlockedCode
            or SeatReadinessVerdict.NetworkPathCode
            // The fourth: this player's game is running and serving, and cannot report to the host. Forwarded
            // for the same reason as the three above — the viewer would otherwise get "spawn-failed", which
            // invites the one thing that cannot help (retrying), for a cause whose only fix is on the host's
            // machine. The page maps it onto the copy it already has for a host-side block.
            or HeadlessClientManager.SeatControlBlockedCode
            // A missing couch listener is a host-side cause: either ENet failed to bind, or CouchCoop never
            // observed the host start. Forward each exact code so the page can give the matching action.
            or CouchSeatAvailability.NoCouchListenerCode
            or CouchSeatAvailability.HostTransportNotStartedCode)
        {
            // A cause with a fix. `failure.Code` is non-null inside this pattern.
            return (failure.Code, evidence);
        }

        if (spawnAllowed || isSeatRejoin)
        {
            // Spawn window (or an allowed seat rejoin), but no port: the respawn failed, else the pool is
            // full. A seat rejoin is a respawn by definition, so it reports "spawn-failed" rather than
            // pretending the name was unknown.
            return (failure is not null || isSeatRejoin || hasNameClaim ? "spawn-failed" : "no-free-instance", evidence);
        }

        // Not a spawn window (a run is active), not a seat that exists here, and no existing claim to reuse
        // (rules 2 & 5). Self-describing, so it carries no evidence tail.
        return ("not-a-session-player", null);
    }

    private static bool SessionSeatExists(CouchCoopLobbyParticipation.JoinDescription read, ulong netId)
        => read.Context.MayRejoinNetId(netId)
            || (read.Context.SpawnAllowed && read.Roster?.Lobby?.IsSavedRun != true);

    // Legacy pages refresh their directory with every session envelope. Layered connections
    // never send those envelopes, so a previous page's verdict can be from another screen.
    // With minor 1, and in a saved-run lobby hosted here, they are judged by this join's own roster.
    private string? SeatRejection(ulong? netId, IReadOnlyDictionary<ulong, MirrorSeatStatus>? statuses)
    {
        if (!_minor1 && statuses is null) return _envelopeFactory.RefuseSeatJoin(netId);
        return netId is { } id && statuses is not null && statuses.TryGetValue(id, out var status)
            && !status.IsReady ? MirrorSeatStatuses.UnavailableRejection : null;
    }

    // Match against this join's roster, even if the picker is asleep. Only an ordinary
    // lobby can still hold a returning player's name after its peer has disappeared.
    private MirrorSeatDescription? FindSessionSeat(IReadOnlyList<MirrorSeatDescription> seats,
        CouchCoopLobbyParticipation.JoinDescription read, string name, SessionPlayerIds.Owner? picked)
    {
        if (read.Roster is not { } roster) return null;
        var players = _envelopeFactory.SessionRoster(roster, exactSeat: picked is not null);
        foreach (var player in players)
        {
            if (player.IsHost || !MirrorSeatNetIds.TryParsePlayerId(player.PlayerId, out var id)
                || !MirrorSeatNetIds.IsMirrorSeat(id) || (picked is not null && picked.NetId != id)) continue;
            var seat = seats.FirstOrDefault(candidate => candidate.NetId == id);
            if (seat.NetId == id && (picked is null || picked.Changes == seat.OwnerChangesFor(name))
                && string.Equals(SessionPlayers.SeatName(seat, player.Name), name, StringComparison.OrdinalIgnoreCase))
                return seat;
        }
        if (picked is not null && roster is { Run: null, Lobby.IsSavedRun: false } && read.Context.SpawnAllowed
            && !read.Context.MayRejoinNetId(picked.NetId))
        {
            var retained = seats.FirstOrDefault(seat => seat.NetId == picked.NetId);
            if (retained.OwnerChanges == picked.Changes && !retained.RunFinished
                && string.Equals(retained.ClaimedName, name, StringComparison.OrdinalIgnoreCase)) return retained;
        }
        return null;
    }

    private async Task RunJoinAsync(BrowserSessionHandle session, BrowserJoinRequestEnvelope join,
        CancellationToken cancellationToken, string? requestedPlayerId = null)
    {
        var requestId = string.IsNullOrWhiteSpace(join.RequestId) ? Guid.NewGuid().ToString("N") : join.RequestId;
        _rendererProtocol2 = join.RendererProtocol == 2;
        _viewerName = join.Name;
        var connectionAttemptId = ConnectionRegistry.Shared.BeginAttempt(session.Id);
        ConnectionRegistry.Shared.SetDisplayName(session.Id, join.Name);
        ConnectionRegistry.Shared.RecordDiagnostic(session.Id, "transport", _isSecure ? "Host WebSocket over TLS" : "Host WebSocket over HTTP");
        ConnectionRegistry.Shared.RecordDiagnostic(session.Id, "gameVersion", _envelopeFactory.RuntimeHost.Capabilities.GameVersion);

        int? headlessPort = null;
        string? headlessPath = null;
        bool? directView = null;
        string? joinRejection = null;
        // Server-fault text carried to the viewer when the block below throws. Null on every ordinary path.
        string? joinRejectionDetail = null;

        // TELL THE VIEWER WHAT THIS IS DOING. Everything below can take 20-60 seconds (a cold seat spawn is
        // awaited inline), and until this ticker existed the browser had a bare spinner for all of it — the same
        // spinner a join that had already died showed for the full deadline. The registry rows above are the
        // single source of the stage/step/elapsed it streams; the `finally` stops it before the terminal reply
        // below, so progress can never arrive after the answer it was describing.
        var progress = JoinProgressTicker.Start(
            ConnectionRegistry.Shared, session.Id, requestId, SendJoinProgressAsync, cancellationToken);

        // An unexpected fault in the join decision below must reach the VIEWER, not just the log. Everything
        // here — the lobby context read, the spawn, the secure-port resolution — used to run bare inside the
        // receive loop's own try, whose catch answers with an `action-result`; the mirror client does not read
        // that message type, so a throw was delivered, discarded, and the join screen spun on "Joining…"
        // forever with nothing in the host log either. Converting it into `joinRejection` puts it on the one
        // channel the client already treats as TERMINAL, so any future fault here fails visibly by default.
        try
        {
            var hostPick = requestedPlayerId == _envelopeFactory.PlayerIds.Host;
            var picked = requestedPlayerId is not null && !hostPick ? _envelopeFactory.PlayerIds.Find(requestedPlayerId) : null;
            if (_headlessManager is null)
            {
                // No manager (this process IS a headless client, or the host couldn't resolve its exe):
                // there is nothing to spawn. This explicit join chooses the current process; the browser
                // still has to request watch and pass the independent host-access policy before receiving it.
                directView = _isHeadlessClient ? true : DirectOnlyHostView(_lobby.DescribeMirrorJoinContext()) ?? true;
            }
            else
            {
                await AssignAsync(_headlessManager, picked).ConfigureAwait(false);
            }

            async Task AssignAsync(HeadlessClientManager manager, SessionPlayerIds.Owner? selection)
            {
                // One read for this allocation: the roster the spawn decision below is made on and, in the
                // same hop onto the main thread, the lobby cap and run presence the seat manager launches on (handed to
                // EnsureHeadlessAsync so it does not ask again). No game-state snapshot is built for any of it.
                var joinRead = _lobby.DescribeJoin();
                var ctx = joinRead.Context;
                var directOnly = ctx.IsSingleplayerRun || ctx.IsSingleplayerLobby || ctx.IsMainMenu;
                // Merge the host's names before allocating a seat. Running seats get changes over the
                // pipe, and a new seat gets the current roster as soon as it reports relay readiness.
                if (!directOnly && ctx.RosterNames is { Count: > 0 } rosterNames)
                {
                    manager.PublishRosterNames(rosterNames);
                }

                // A saved-run lobby hosted here takes only the players in its save, so a name finds its seat there.
                var savedLobby = ctx.SpawnAllowed && joinRead.Roster is { Run: null, Lobby.IsSavedRun: true };
                // Elsewhere a plain session uses saved names only as a fallback for a vanished seatId.
                var resolveSeatByName = !directOnly && (_minor1 || savedLobby || (_layered && join.PlayerId is not null));
                var seats = resolveSeatByName
                    ? manager.DescribeSeats(joinRead.Seats.MaxCouchSeats, ctx.SeatNetIds) : [];
                var statuses = (_minor1 || (_layered && savedLobby)) && !directOnly && joinRead.Roster is { } roster
                    ? _envelopeFactory.PreviewSeats(roster, seats) : null;
                var trimmedName = join.Name?.Trim();
                ulong? targetNetId = null;
                if (MirrorSeatNetIds.TryParsePlayerId(join.PlayerId?.Trim(), out var pickedNetId)
                    && MirrorSeatNetIds.IsMirrorSeat(pickedNetId)
                    && (!_layered || (SessionSeatExists(joinRead, pickedNetId)
                        && seats.Any(seat => seat.NetId == pickedNetId && !seat.RunFinished))))
                {
                    targetNetId = pickedNetId;
                }

                // A current selection wins over the device's stored name. A vanished seat or
                // superseded player id leaves the original name to follow the ordinary join path.
                MirrorSeatDescription? selected = null;
                if (selection is not null && !directOnly)
                {
                    selected = FindSessionSeat(seats, joinRead, selection.Name, selection);
                    if (selected is not null)
                    {
                        targetNetId = selected.Value.NetId;
                        trimmedName = selection.Name;
                    }
                }
                if (resolveSeatByName && !hostPick && targetNetId is null && trimmedName is not null
                    && !string.Equals(trimmedName, ctx.HostName, StringComparison.OrdinalIgnoreCase)
                    && joinRead.Roster is { Run: not null } or { Lobby.IsSavedRun: true })
                {
                    selected = FindSessionSeat(seats, joinRead, trimmedName, null);
                    targetNetId = selected?.NetId;
                }

                if (directOnly)
                {
                    // Routing chooses this process without consulting seats. Watch and input still pass
                    // the independent host-access policy, including transitions and protected menus.
                    directView = DirectOnlyHostView(ctx);
                }
                else if (string.IsNullOrWhiteSpace(trimmedName))
                {
                    // No selection: reply screen-only so the client shows the picker/name field. No spawn.
                }
                else if (hostPick || (targetNetId is null && ctx.HostName is not null
                    && string.Equals(trimmedName, ctx.HostName, StringComparison.OrdinalIgnoreCase)))
                {
                    // Rule 4: the HOST seat was selected — never spawn; watch the host's own stream.
                    directView = true;
                }
                else if (resolveSeatByName && targetNetId is null && joinRead.Roster is { Run: not null } or { Lobby.IsSavedRun: true }
                    && !(joinRead.Roster.Run is not null && manager.NetIdForClaimedName(trimmedName) is ulong claimed
                        && ctx.MayRejoinNetId(claimed)))
                {
                    // The older page has its own code for this. A session client's answer is worded from name-unknown.
                    joinRejection = _layered ? SessionWire.NameUnknown : "not-a-session-player";
                }
                else if (_minor1 && !manager.CanStartSessionCapture())
                {
                    joinRejection = SessionWire.PictureUnsupported;
                }
                else if (_layered && joinRead.Seats.RunInProgress && targetNetId is { } runSeat
                    && !seats.Any(seat => seat.NetId == runSeat && seat.ProcessLive))
                {
                    joinRejection = MirrorSeatStatuses.UnavailableRejection;
                }
                else if (SeatRejection(
                    // WHICH SEAT IS BEING JUDGED. A roster tap says so outright; a free-text submit does not,
                    // so the name's own slot claim answers for it. That second half is not a nicety: the
                    // browser's automatic reconnect re-joins with the REMEMBERED NAME and no player id, so with
                    // only `targetNetId` this rule was skipped for precisely the join that most needed it — a
                    // device coming back to a seat whose process had died. It would fall through, be allowed to
                    // spawn, and the host would refuse the instance ~30s later. A name with no claim here is
                    // still unjudged and still falls through to name resolution below, exactly as before.
                    targetNetId ?? manager.NetIdForClaimedName(trimmedName), statuses) is { } seatRejection)
                {
                    // Rule 6: the picked SEAT is not joinable right now (mid-run with no game-connected
                    // instance, or a lobby zombie awaiting its reap — MirrorSeatDirectory's matrix). The
                    // picker already renders those rows disabled; enforcing it here too means a stale
                    // roster, a retried request or a hand-crafted client cannot drive a join the picker
                    // would not offer — which would spawn an instance the game then refuses, i.e. a join
                    // that silently fails.
                    joinRejection = seatRejection;
                }
                else
                {
                    // A non-host seat / new remote player. SPAWN only while the host accepts joins
                    // (allowNewSlot), else REUSE an already-claimed slot (mid-run reconnect). A brand-new
                    // name with no spawn window / no claim returns null → rejected below.
                    //
                    // A picked SEAT widens that window: a netId that already has a seat in the live run
                    // or in the loaded save is a RESPAWN of an existing peer, which is exactly what the
                    // game's netId-gated rejoin accepts (see MirrorJoinContext.MayRejoinNetId). Without
                    // this, a player who dropped out of a run could see their seat and still not take
                    // it — the roster filter was only half of that defect.
                    var isSeatRejoin = targetNetId is ulong wantedSeat && ctx.MayRejoinNetId(wantedSeat);
                    var changed = false;
                    headlessPort = await manager.EnsureHeadlessAsync(
                        session.Id,
                        trimmedName,
                        cancellationToken,
                        allowNewSlot: ctx.SpawnAllowed || isSeatRejoin,
                        // Name the netId the INSTANT its slot is bound — before the headless process even
                        // starts, and 20-60s before EnsureHeadlessAsync returns (it waits for the instance
                        // to ENet-join, preload ~770 assets and serve HTTP). The host builds this player's
                        // NRemoteLobbyPlayer nameplate ONCE, from PlatformUtil.GetPlayerNameRaw, as soon as
                        // the headless completes its handshake — so naming only after readiness (what the
                        // post-readiness call below used to be the ONLY source of) always lost that race
                        // and left the widget showing GetPlayerNameRaw's fallback: the durable
                        // mp_names.json roster as this host process read it at ITS start, which can name
                        // an earlier holder of the netId. The override below wins wherever it exists,
                        // which is why registering it early — not blanking the roster — is the fix.
                        onSlotBound: (netId, owner) =>
                        {
                            trimmedName = owner ?? trimmedName;
                            RegisterClientNameAtSlotBind(netId, owner);
                        },
                        // Explicit picks and saved players bind to their own slot.
                        targetNetId: targetNetId, isSeatRejoin: isSeatRejoin,
                        hostFacts: joinRead.Seats, selectedSeat: selected,
                        onSelectionChanged: () => changed = true).ConfigureAwait(false);
                    if (changed && selection is not null)
                    {
                        // The owner changed during allocation. Resolve once more by the submitted
                        // name only, without ever binding to the replacement player's screen.
                        await AssignAsync(manager, null).ConfigureAwait(false);
                        return;
                    }
                    if (headlessPort is int readyPort)
                    {
                        if (targetNetId is not null && !string.Equals(trimmedName, join.Name?.Trim(), StringComparison.Ordinal))
                        {
                            _viewerName = trimmedName;
                            ConnectionRegistry.Shared.SetDisplayName(session.Id, trimmedName);
                        }
                        headlessPath = manager.SharedMirrorPathForPort(readyPort);
                        if (manager.SharedRouteExpectedForPort(readyPort) && headlessPath is null)
                        {
                            headlessPort = null;
                            joinRejection = "spawn-failed";
                            joinRejectionDetail = "The player's private browser relay stopped before the view opened.";
                        }
                        // The headless's REAL ENet player IS this browser's player. Name that real netId
                        // so the host lobby AND the per-viewer mirror show the chosen display name instead
                        // of the raw netId ("1002"). No synthetic host-local seat is added (that produced
                        // the old "phantom" second lobby player). Redundant with the slot-bound
                        // registration above and kept deliberately: it is idempotent, costs one action,
                        // and re-asserts the name if the early attempt was dropped (e.g. the semantic
                        // action ran before the peer existed).
                        var netId = HeadlessClientManager.NetIdForPort(readyPort);
                        _lobby.SetClientName(netId, trimmedName);
                        if (_minor1)
                        {
                            var changes = manager.SessionOwnerChanges(netId);
                            _sessionPlayerId = _envelopeFactory.PlayerIds.ForSeat(netId, trimmedName, changes);
                        }
                    }
                    else
                    {
                        var failure = ConnectionRegistry.Shared.Snapshot().Rows
                            .FirstOrDefault(row => row.Id == session.Id)?.Issue;
                        (joinRejection, joinRejectionDetail) = ClassifyFailedSpawn(
                            failure,
                            spawnAllowed: ctx.SpawnAllowed,
                            isSeatRejoin: isSeatRejoin,
                            hasNameClaim: manager.HasNameClaim(trimmedName));
                    }
                }
            }

            if (_minor1 && directView is not null)
            {
                if (!HasSelfRenderStream || _headlessManager?.CaptureLoadBlocked == true)
                    joinRejection = SessionWire.PictureUnsupported;
                else if (directView == false) joinRejection = SessionWire.AccessOff;
                else _sessionPlayerId = _envelopeFactory.PlayerIds.Host;
            }

            // TLS viewers must be redirected to the headless instance's SECURE port. The client
            // builds its redirect URL from the PAGE's scheme (buildSeatMirrorWebSocketUrl picks
            // wss: for an https: page) and this port verbatim, so handing an https page the
            // plain-HTTP port produces `wss://host:<http-port>` — a socket that cannot complete,
            // which is how a secure-origin viewer could watch but never take a seat.
            //
            // FAIL CLOSED. If the instance has no secure port we refuse the join rather than send
            // the HTTP one: a redirect the browser will block (mixed content) or hang on is a
            // silent dead end, whereas a rejection reaches the picker with copy the player can act
            // on. "spawn-failed" is reused deliberately — it is the one existing code whose
            // frontend copy ("Couldn't start your game view — please try again.") is both honest
            // and accurate, since a retry moments later usually succeeds once the certificate has
            // landed. An unrecognised code would render as "That name is not from a session
            // player", which would be a lie.
            if (!_layered && ShouldRequestSecureOriginForSeat(_isSecure, headlessPath, headlessPort, joinRejection)
                && headlessPort is int insecurePort)
            {
                int? securePort;
                if (_directIpAddress is { } address)
                {
                    // One bounded readiness operation for the exact address/CA; never poll or downgrade.
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    deadline.CancelAfter(SecurePortResolveTimeout);
                    securePort = _prepareDirectIpSeat is null ? null
                        : await _prepareDirectIpSeat(insecurePort, address, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
                }
                else
                {
                    await HeadlessClientManager.RequestSecureOriginAsync(insecurePort, cancellationToken).ConfigureAwait(false);
                    // Existing hostname preparation poll remains unchanged.
                    securePort = await HeadlessClientManager.TryResolveSecurePortAsync(
                        insecurePort, SecurePortResolveTimeout, cancellationToken).ConfigureAwait(false);
                }

                if (securePort is int resolved)
                {
                    headlessPort = resolved;
                }
                else
                {
                    headlessPort = null;
                    joinRejection = "spawn-failed";
                    CouchCoopLog.Stderr(
                        "secure-origin join refused: headless instance on port "
                        + $"{insecurePort.ToString(System.Globalization.CultureInfo.InvariantCulture)} reported no secure port.");
                }
            }
        }
        catch (Exception joinException) when (!cancellationToken.IsCancellationRequested)
        {
            // Shutdown is excluded by the filter above: a cancelled token means the socket is going away, which
            // is not a join failure and has no viewer left to tell.
            headlessPort = null;
            headlessPath = null;
            directView = null;
            joinRejection = "join-failed";
            joinRejectionDetail = "The game could not complete the join. Try again.";
            // Attempt-scoped: a run that finished while this join was waiting has already retired the attempt, and
            // its normal end must not come back as a failure row.
            ConnectionRegistry.Shared.ForAttempt(session.Id, connectionAttemptId, registry => registry.Fail(
                session.Id, "launch-exception", "The host could not complete the game launch.",
                "Retry this connection. If it fails again, copy this report.", joinException.ToString()));
            MessageDiagnostics.Write("join-failed",
                $"mirror join failed for '{join.Name}': {joinException}");
        }
        finally
        {
            // The attempt is decided — by a port, a direct view, a rejection, a throw or the socket going away.
            // Awaited, not just cancelled: the viewer must never be told "still starting" after being told how
            // this ended.
            await progress.StopAsync().ConfigureAwait(false);
        }

        // A close can arrive just after readiness. Do not reply to a tab that is already gone;
        // teardown below owns its slot release.
        cancellationToken.ThrowIfCancellationRequested();

        // The registry bookkeeping below is scoped to this join's attempt: if the run finished while the join was
        // waiting for its seat, that attempt was retired as a normal end, and a late rejection or advance must not
        // resurrect it (a failure row for a finished run, or a live row for a seat that is gone).
        if (joinRejection is not null)
        {
            ConnectionRegistry.Shared.ForAttempt(session.Id, connectionAttemptId, registry => registry.Fail(
                session.Id, joinRejection,
                "The game could not complete the connection.", "Try reconnecting this device.", joinRejectionDetail));
        }
        else if ((headlessPort is not null || headlessPath is not null || directView == true)
            && ConnectionRegistry.Shared.ForAttempt(session.Id, connectionAttemptId, registry =>
            {
                if (directView == true) registry.UseShortPath(session.Id);
                registry.Advance(session.Id, ConnectionStage.LoadingView);
            }))
        {
            var expectedAttempt = connectionAttemptId;
            _ = ConnectionRegistry.Shared.NoticeSlowViewWhenDueAsync(session.Id, expectedAttempt, cancellationToken);
        }

        if (_layered)
        {
            _sessionJoin = new(connectionAttemptId, directView == true, headlessPath, joinRejection);
            return;
        }
        await SendEnvelopeAsync(await _envelopeFactory.CreateSessionEnvelope(
            _viewerName,
            requestId,
            session,
            headlessPath is null ? headlessPort : null,
            directView,
            joinRejection,
            joinRejectionDetail,
            connectionAttemptId,
            cancellationToken,
            headlessMirrorPath: headlessPath).ConfigureAwait(false)).ConfigureAwait(false);
    }

    internal static bool? DirectOnlyHostView(CouchCoopLobbyParticipation.MirrorJoinContext context)
        => context.IsSingleplayerRun || context.IsSingleplayerLobby || context.IsMainMenu
            ? CouchPlayModeStore.Current switch
            {
                CouchPlayMode.EveryScreen => true,
                CouchPlayMode.SoloScreens => !context.IsMainMenu,
                _ => false,
            }
            : null;

    internal static IPAddress? DirectIpAddressFromRequest(bool isSecure, string? host)
        => isSecure && Uri.TryCreate($"https://{host}/", UriKind.Absolute, out var uri)
            && IPAddress.TryParse(uri.Host, out var address)
            && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? address : null;

    internal static bool ShouldRequestSecureOriginForSeat(
        bool isSecure,
        string? headlessPath,
        int? headlessPort,
        string? joinRejection)
        => isSecure && headlessPath is null && headlessPort.HasValue && joinRejection is null;
}
