using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    private static HeadlessClientManager? CreateHeadlessManager(
        BrowserStateEnvelopeFactory? envelopeFactory,
        bool isHeadlessClient)
    {
        if (isHeadlessClient)
        {
            return null;
        }

        if (envelopeFactory is null)
        {
            return HeadlessClientManager.TryCreate(null, null);
        }

        var runtimeHost = envelopeFactory.RuntimeHost;
        return HeadlessClientManager.TryCreate(
            netId => new CouchCoopLobbyParticipation(runtimeHost).DisconnectClient(netId, requireSuccess: true),
            // How many seats the live lobby has room for — the stock four-player cap unless a multiplayer
            // limit mod raised it.
            () => new CouchCoopLobbyParticipation(runtimeHost).MaxCouchSeats(),
            // Whether the host is inside a run right now: once it is, no seat process may be LAUNCHED, because
            // the host's netcode refuses any client that is not already connected.
            () => new CouchCoopLobbyParticipation(runtimeHost).IsRunInProgress());
    }
    // Subscribe ONCE to the roster signals. Nothing on this path is broadcast as game state: the observer exists so a
    // GATED mirror viewer's `session` envelope stays live (roster / run status / `screen.mirrorMode`) and so the end of
    // the run and lobby can reap detached headless seats. Lazy: it runs only while at least one mirror viewer is
    // parked on the join picker (see RefreshObserversLocked). The subscription only attaches signals and arms the
    // baseline read; it is safe under _observerGate (nothing here marshals to the game thread and waits).
    private void StartRosterObserverLocked()
    {
        if (envelopeFactory is null || _rosterSubscription is not null)
        {
            return;
        }

        var generation = Interlocked.Increment(ref _rosterGeneration);
        _rosterReaction ??= CreateRosterReaction();
        try
        {
            _rosterSubscription = _subscribeRoster(roster => OnRosterRead(generation, roster));
        }
        catch (Exception exception)
        {
            _rosterSubscription = null;
            _log($"roster observer could not start: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private void StopRosterObserverLocked()
    {
        var subscription = _rosterSubscription;
        if (subscription is null)
        {
            return;
        }

        _rosterSubscription = null;
        // Anything the stopped observer already queued belongs to a dead generation and is dropped.
        Interlocked.Increment(ref _rosterGeneration);
        try
        {
            subscription.Dispose();
        }
        catch (Exception exception)
        {
            _log($"roster observer stop failed: {exception.GetType().Name}: {exception.Message}");
        }

        // Forget the roster fingerprint with the observer that produced it: the next generation must be free to
        // re-broadcast the very first roster it reads rather than compare against a signature from a previous,
        // possibly long-gone generation.
        _rosterReaction?.Reset();
    }

    // The roster read, delivered on the thread that made it (the game main thread): hand it to the serial worker and
    // return, because everything the roster triggers (a names file write, session re-sends, killing seat processes)
    // must not run on the game's frame. One at a time and in order, so a stale roster is never applied over a newer one.
    private void OnRosterRead(long generation, RosterFacts? roster)
    {
        if (roster is null)
        {
            // UNAVAILABLE is not "no lobby and no run": nothing changed that we know of, and nothing may be reaped. The
            // next signal reads again; there is no retry.
            return;
        }

        lock (_rosterWorkGate)
        {
            _rosterWork = _rosterWork.ContinueWith(
                _ => ApplyRoster(generation, roster),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }

    private void ApplyRoster(long generation, RosterFacts roster)
    {
        try
        {
            if (generation != Interlocked.Read(ref _rosterGeneration))
            {
                return; // the observer that read this has stopped
            }

            _rosterReaction?.Apply(roster);
        }
        catch (Exception exception)
        {
            _log($"roster handling failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>
    /// Re-send every connection's <c>session</c> envelope, reading what they are classified from ONCE for all of them:
    /// a roster change, a screen change and a static-background change each used to cost every connection its own game
    /// read (times the seat table's own cap read), so N phones cost N marshals to the game's main thread per change.
    /// Classification stays per connection because it depends on that connection's session. With no connection there is
    /// nothing to send and nothing is read.
    /// <para>
    /// The read waits on the game's main thread, so nothing here may hold a mod lock, and the sends are fire-and-forget
    /// exactly as before: each connection's envelope is built and written on whichever thread the caller is on, up to
    /// its first real await. Its callers run on the roster worker, the scene observer's thread and (for a static
    /// background change) the game's main thread, where the read is inline. Moving the fan-out off the caller's thread
    /// would let two changes' envelopes reach one connection out of order, so it is deliberately left as it was.
    /// </para>
    /// </summary>
    internal void ResendSessions()
    {
        if (_connections.IsEmpty || envelopeFactory is null)
        {
            return;
        }

        var facts = envelopeFactory.ReadSessionFacts(MirrorSeats());
        foreach (var connection in _connections.Values)
        {
            _ = connection.ResendSessionAsync(facts, CancellationToken.None);
        }
    }

    // What a roster read makes the server do (see CouchCoopRosterReaction). Built with the observer, under
    // _observerGate; the effects run later on the serial roster worker, never under a lock.
    private CouchCoopRosterReaction CreateRosterReaction()
        => new(
            // Host only: a headless client has no manager and publishes no names.
            publishNames: _headlessManager is { } manager ? manager.PublishRosterNames : null,
            resendSessions: ResendSessions,
            reapDetachedSeats: _headlessManager is not null && envelopeFactory is not null ? ReapDetachedHeadless : null,
            log: _log);

    // Reaps kept-alive (detached) headless instances. The HeadlessClientManager only holds detached slots after a mid-run
    // browser disconnect; a reconnect clears them, so this frees only browsers that never came back. The caller decides
    // WHEN: once the game has left both the run and any lobby (see CouchCoopRosterChange.HasLeftRunAndLobby).
    private void ReapDetachedHeadless()
    {
        if (_headlessManager is null || envelopeFactory is null)
        {
            return;
        }

        var freed = _headlessManager.ReapDetachedSlots();
        if (freed.Count == 0)
        {
            return;
        }

        // Evict the (already game-disconnected at run-end) ENet peers and drop their name overrides. Idempotent —
        // DisconnectClient is a no-op if the peer is already gone.
        //
        // Clearing the override IS correct here, unlike on a plain browser disconnect: ReapDetachedSlots only
        // returns netIds whose name→slot CLAIM it just dropped, so these seats are genuinely gone (the player did
        // not come back before the run ended) and nothing is reserved for them. Every other disconnect path keeps
        // the claim for a reconnect and must therefore KEEP the override — clearing it would fall the nameplate back
        // to the durable mp_names.json roster, which may still name an earlier holder of that netId. See the
        // matching comment in CouchCoopWebSocketConnection's disconnect handler for the full rule.
        var lobby = new CouchCoopLobbyParticipation(envelopeFactory.RuntimeHost);
        foreach (var netId in freed)
        {
            lobby.DisconnectClient(netId);
            lobby.ClearClientName(netId);
        }
    }

    // The host's shared seat directory (see _mirrorSeats). On a headless client instance — or a host that could not
    // resolve its own exe — there is no seat table to read, so the directory is built without one and reports every
    // seat ready: joinability is the game's call, and we simply have nothing extra to say.
    //
    // The reap is composed HERE rather than inside HeadlessClientManager because killing the zombie is only two
    // thirds of the cleanup. The host's ENet server keeps a SIGKILL'd peer registered — it would hold the netId and
    // make the next same-netId handshake fail as an IdCollision, i.e. the reap would break the very rejoin it exists
    // to enable — so the peer is evicted too. And the seat's display-name override is cleared, which is safe here
    // for the same reason it is safe in the run-end reap and NOT safe on a plain browser disconnect: ReapSeat drops
    // the slot's name CLAIM, so nothing is reserved for that netId any more and falling the nameplate back to the
    // durable mp_names.json roster cannot mislabel a seat that is still somebody's.
    /// <summary>
    /// The one <see cref="MirrorSeatDirectory"/> for this server generation, built on first use. Connections are
    /// accepted on the thread pool, so the build is locked: two sockets arriving together must not end up with two
    /// directories, or each would keep half the grace-window bookkeeping and a cold-starting seat could be judged
    /// on a timer that never accumulated.
    /// <para>Internal so the tests can pin that it is live WITHOUT <see cref="StartAsync"/> — see the field.</para>
    /// </summary>
    internal MirrorSeatDirectory MirrorSeats()
    {
        var existing = Volatile.Read(ref _mirrorSeats);
        if (existing is not null)
        {
            return existing;
        }

        lock (_mirrorSeatsGate)
        {
            return _mirrorSeats ??= CreateMirrorSeatDirectory();
        }
    }

    private MirrorSeatDirectory CreateMirrorSeatDirectory()
    {
        var manager = _headlessManager;
        if (manager is null || envelopeFactory is null)
        {
            return new MirrorSeatDirectory();
        }

        return new MirrorSeatDirectory(
            describeSeats: manager.DescribeSeats,
            reapSeat: netId =>
            {
                if (!manager.ReapSeat(netId))
                {
                    return; // nothing was running on that seat after all — another path already cleaned it up.
                }

                var lobby = new CouchCoopLobbyParticipation(envelopeFactory.RuntimeHost);
                lobby.DisconnectClient(netId);
                lobby.ClearClientName(netId);
            });
    }
}
