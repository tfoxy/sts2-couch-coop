using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Runtime;

namespace CouchCoop.Mod.Session;

public sealed partial class HeadlessClientManager
{
    /// <summary>
    /// Kill the headless instance owning <paramref name="netId"/> and drop that slot's name claim, returning true
    /// when a live process was actually killed. This is the ZOMBIE REAP: an instance that is up but has no live ENet
    /// connection to the host's game can neither play nor be rejoined, and it squats on the slot so that even a
    /// correctly netId-bound respawn would be short-circuited into sharing the zombie (see the reuse branch of
    /// <see cref="EnsureHeadlessAsync"/>). Clearing it is what makes the next spawn on this seat clean.
    /// <para>
    /// Unlike <see cref="Release"/> — which deliberately KEEPS the name claim so a departing player's netId stays
    /// reserved for their reconnect — this drops the claim, because the point is to leave nothing of the broken
    /// instance behind. Sessions still pointing at the slot are dropped so their later <see cref="Release"/> is a
    /// no-op. No-op (false) for a netId outside the seat guard band or a slot with no process.
    /// </para>
    /// <para>
    /// The range check is the guard band (<see cref="SlotCeiling"/>), NOT the live lobby's current cap: a slot that holds
    /// a process is what makes a reap meaningful, and asking the cap would cost a hop to the game's main thread for a
    /// fact this method does not need. (A cap that has shrunk since the seat was spawned no longer hides a zombie there.)
    /// </para>
    /// </summary>
    public bool ReapSeat(ulong netId)
    {
        if (!TryNetIdToSlot(netId, SlotCeiling, out var slot))
        {
            return false;
        }

        lock (_lock)
        {
            if (_disposed || !_processBySlot.ContainsKey(slot))
            {
                return false;
            }

            CouchCoopLog.Stderr($"reaping stuck headless (up but not connected) slot={slot} netId={netId}");
            // A reap DROPS the claim, unlike Release.
            foreach (var sk in _sessionToSlot.Where(p => p.Value == slot).Select(p => p.Key).ToList())
                _sessionToSlot.Remove(sk);
            _detachedSlots.Remove(slot);
            RemoveNameForSlotLocked(slot);
            // Slot reuse needs immediate termination; a graceful stop would delay it while holding _lock.
            // A zombie has no ENet leave to flush anyway.
            return ShutdownSlotLocked(slot, graceful: false);
        }
    }

    /// <summary>
    /// Kills the headless process for <paramref name="sessionId"/> and frees its slot. Returns the freed
    /// netId (<see cref="SlotToNetId"/>) when it actually kills/frees the slot's process, so the caller can
    /// evict that now-dead peer from the host's ENet server (the host keeps the peer registered after a
    /// SIGKILL, so the next headless reusing the netId would fail its ENet join). Returns null when this is
    /// a no-op: the session has no headless instance, or another session has since taken over the slot
    /// (same-name reconnect / reuse-transfer — that live instance must NOT be evicted).
    /// </summary>
    public ulong? Release(Guid sessionId) => ReleaseForBrowser(sessionId)?.NetId;

    internal PeerCleanupTicket? ReleaseForBrowser(Guid sessionId, long? reconnectTicket = null)
    {
        lock (_lock)
        {
            if (reconnectTicket is { } ticket && !IsBrowserReconnectCurrentLocked(sessionId, ticket)) return null;
            _browserAttempts.Remove(sessionId);
            if (!_sessionToSlot.TryGetValue(sessionId, out var slot)) return null;
            CancelBrowserReconnectGraceLocked(slot);
            _sessionToSlot.Remove(sessionId);
            // Only kill the process if no other session has taken over this slot.
            if (_sessionToSlot.ContainsValue(slot))
            {
                ConnectionRegistry.Shared.RecordDiagnostic(sessionId, "cleanup", "Healthy game retained for another browser using the same seat.");
                return null;
            }
            // KEEP the name→slot claim so the player can reconnect to the SAME netId and land the game's native
            // mid-run rejoin (the host holds their RunState seat keyed by that netId). The claim is reclaimed for
            // a different player only if every slot fills up. We still SIGKILL for immediate slot reuse
            // and return the netId so the caller evicts the now-dead ENet peer, freeing the netId for
            // the reconnecting headless to reuse.
            var stopped = ShutdownSlotLocked(slot, graceful: false);
            ConnectionRegistry.Shared.RecordDiagnostic(sessionId, "cleanup", stopped
                ? "Owned game terminated after its last lobby browser disconnected."
                : "Owned game could not be terminated; its seat remains reserved.");
            if (!stopped) return null;
            // A retry may arrive before the host-side peer eviction finishes. Reserve this netId until
            // eviction is confirmed; the callback itself must run outside _lock.
            if (_evictStalePeer is null) return new PeerCleanupTicket(SlotToNetId(slot), 0);
            var cleanupTicket = new PeerCleanupTicket(SlotToNetId(slot), ++_nextPeerCleanupTicket);
            _pendingPeerCleanup[slot] = new(cleanupTicket.Id, "The previous peer has not yet been removed.");
            return cleanupTicket;
        }
    }

    internal void ConfirmPeerCleanup(PeerCleanupTicket ticket)
    {
        if (ticket.Id == 0 || !TryNetIdToSlot(ticket.NetId, SlotCeiling, out var slot)) return;
        lock (_lock)
            if (_pendingPeerCleanup.TryGetValue(slot, out var pending) && pending.Id == ticket.Id)
                _pendingPeerCleanup.Remove(slot);
    }

    internal bool TryBeginPeerCleanup(PeerCleanupTicket ticket)
    {
        if (ticket.Id == 0) return true;
        if (!TryNetIdToSlot(ticket.NetId, SlotCeiling, out var slot)) return false;
        lock (_lock)
        {
            if (!_pendingPeerCleanup.TryGetValue(slot, out var pending)
                || pending.Id != ticket.Id || pending.InFlight) return false;
            _pendingPeerCleanup[slot] = pending with { InFlight = true };
            return true;
        }
    }

    internal void PeerCleanupFailed(PeerCleanupTicket ticket, Exception exception)
    {
        if (ticket.Id == 0 || !TryNetIdToSlot(ticket.NetId, SlotCeiling, out var slot)) return;
        lock (_lock)
            if (_pendingPeerCleanup.TryGetValue(slot, out var pending) && pending.Id == ticket.Id)
                _pendingPeerCleanup[slot] = pending with { Reason = exception.Message, InFlight = false };
    }

    // A new join is the only retry trigger. This does not add a timer or a game-state poll.
    private void RetryPendingPeerCleanup()
    {
        if (_evictStalePeer is null) return;
        KeyValuePair<int, PeerCleanupPending>[] pending;
        lock (_lock) pending = _pendingPeerCleanup.ToArray();
        foreach (var (slot, state) in pending)
        {
            var ticket = new PeerCleanupTicket(SlotToNetId(slot), state.Id);
            if (!TryBeginPeerCleanup(ticket)) continue;
            try
            {
                _evictStalePeer(ticket.NetId);
                ConfirmPeerCleanup(ticket);
            }
            catch (Exception exception)
            {
                PeerCleanupFailed(ticket, exception);
                CouchCoopLog.Stderr($"peer cleanup still pending netId={ticket.NetId}: {exception.Message}");
            }
        }
    }

    /// <summary>
    /// Mark the slot owning <paramref name="sessionId"/> as DETACHED — its browser disconnected DURING A RUN, but
    /// the headless is intentionally KEPT ALIVE (still ENet-joined to the host's run as its netId) so the browser
    /// reconnects instantly to the live run. The session is dropped (so a later Release for it is a no-op) but the
    /// process and name→slot claim are preserved. No-op if another session still owns the slot (e.g. a second tab)
    /// or the slot has no live process. Called instead of <see cref="Release"/> on a mid-run disconnect.
    /// </summary>
    public void MarkDetached(Guid sessionId) => MarkDetached(sessionId, reconnectTicket: null);

    internal void MarkDetached(Guid sessionId, long? reconnectTicket)
    {
        lock (_lock)
        {
            if (reconnectTicket is { } ticket && !IsBrowserReconnectCurrentLocked(sessionId, ticket)) return;
            _browserAttempts.Remove(sessionId);
            if (!_sessionToSlot.TryGetValue(sessionId, out var slot)) return;
            CancelBrowserReconnectGraceLocked(slot);
            _sessionToSlot.Remove(sessionId);
            ConnectionRegistry.Shared.RecordDiagnostic(sessionId, "cleanup", "Healthy game retained during the run so this browser can reconnect.");
            // Another live session still owns this slot → it's not detached; leave it owned.
            if (_sessionToSlot.ContainsValue(slot)) return;
            // Keep the process + name claim alive; remember to reap it when the run ends.
            if (_processBySlot.ContainsKey(slot))
            {
                _detachedSlots.Add(slot);
                CouchCoopLog.Stderr($"headless detached (kept alive mid-run) slot={slot} pid={SlotPidLocked(slot)} netId={SlotToNetId(slot)}");
            }
        }
    }

    /// <summary>
    /// Reap every DETACHED slot — kill its kept-alive headless and drop its name claim — and return the freed
    /// netIds so the caller can evict the (already game-disconnected) ENet peers. Called once the host has left both
    /// the run and any lobby (the roster observer sees the game on the menu), so kept-alive headless from departed
    /// browsers don't linger as phantom players into the next lobby. Detached slots whose browser already reconnected were removed from
    /// the set by <see cref="EnsureHeadlessAsync"/>, so they're untouched.
    /// </summary>
    public IReadOnlyList<ulong> ReapDetachedSlots()
    {
        lock (_lock)
        {
            if (_detachedSlots.Count == 0) return [];
            var freed = new List<ulong>();
            foreach (var slot in _detachedSlots.ToList())
            {
                CouchCoopLog.Stderr($"reaping detached headless on run-end slot={slot} pid={SlotPidLocked(slot)} netId={SlotToNetId(slot)}");
                RemoveNameForSlotLocked(slot);
                if (ShutdownSlotLocked(slot, graceful: false))
                {
                    foreach (var session in _sessionToSlot.Where(pair => pair.Value == slot).Select(pair => pair.Key).ToList())
                        _sessionToSlot.Remove(session);
                    freed.Add(SlotToNetId(slot));
                }
            }
            _detachedSlots.Clear();
            return freed;
        }
    }

    private void RegisterHostExit()
    {
        if (CouchCoopMod.IsHeadlessClient) return;
        _processExitHandler = (_, _) => Dispose();
        AppDomain.CurrentDomain.ProcessExit += _processExitHandler;
        var registration = HostTermSignal.Select(false,
            CouchCoopMod.EngineAvailable && CouchCoopMod.IsHeadlessDisplay(), RuntimeInformation.IsOSPlatform);
        if (registration == HostTermSignal.Registration.HostCancel)
        {
            var sequence = new HostTermExitSequence(
                stopSeats: StopHostSeatsAsync,
                disarm: DisarmHostCaptureAsync,
                captureEnabled: () => RenderStreamSelf.Enabled,
                seatCount: CountLiveSeatProcesses,
                leave: reason => HeadlessProcessExit.Leave(reason, CouchCoopLog.Info, CouchCoopLog.Stderr,
                    HeadlessProcessExit.PlatformExit, static () => Environment.Exit(0),
                    HeadlessProcessExit.Select(RuntimeInformation.IsOSPlatform)));
            _termSignal = HostTermSignal.Register(sequence);
        }
        else if (registration == HostTermSignal.Registration.HostQuit)
        {
            var sequence = new HostTermQuitSequence(
                post: GameDeferred.PostQuitReplay,
                beginExit: CouchCoopMod.BeginHostExit,
                quit: () =>
                {
                    var game = MegaCrit.Sts2.Core.Nodes.NGame.Instance;
                    if (game is null)
                    {
                        CouchCoopLog.Info("windowed host SIGTERM: game unavailable — waiting for the force-exit backstop.");
                        return;
                    }
                    game.Quit();
                });
            _termSignal = HostTermSignal.Register(sequence);
        }
    }

    private Task DisarmHostCaptureAsync()
    {
        BeginHostExit();
        lock (_lock) return _hostCaptureDisarm ?? Task.CompletedTask;
    }

    /// <summary>Signals every live seat once without waiting, freeing slots or disposing process handles.</summary>
    internal void BeginHostExit()
    {
        var signalled = 0;
        lock (_lock)
        {
            if (_hostExiting) return;
            if (CouchCoopMod.EngineAvailable)
            {
                // Headless TERM exits directly. Admit its disarm before sealing the queue; the windowed
                // quit prefix instead starts disarm synchronously on the main thread after sealing it.
                _hostCaptureDisarm = CouchCoopMod.BeginHostExit(
                    !CouchCoopMod.HostExiting && RenderStreamSelf.Enabled && CouchCoopMod.IsHeadlessDisplay()
                        ? RenderStreamCaptureQuit.DisarmDeferredAsync : null);
            }
            _hostExiting = true;
            _phoneTexturePrepareStop.Cancel();
            _hostExitStarted = Stopwatch.GetTimestamp();
            foreach (var slot in _browserReconnectPending.Keys.ToArray()) CancelBrowserReconnectGraceLocked(slot);
            foreach (var process in _processBySlot.Values)
            {
                try
                {
                    if (process.HasExited) continue;
                    signalled++;
                    process.RequestGracefulStop();
                }
                catch
                {
                    // A failed signal cannot prevent the other seats being asked to stop; their watchdogs remain.
                }
            }
        }

        CouchCoopLog.Stderr($"headless host exit: asked {signalled} seat(s) to stop.");
    }

    // Keep signal registrations alive until direct exit; Dispose also unregisters them.
    internal Task StopHostSeatsAsync()
    {
        BeginHostExit();
        lock (_lock) return _hostExitTask ??= Task.Run(FinishHostExitAsync);
    }

    public void Dispose()
    {
        var stop = StopHostSeatsAsync();
        // Never hold _lock while waiting: ProcessExit, browser teardown and seat status callbacks also take it.
        stop.GetAwaiter().GetResult();
        _termSignal?.Dispose();
        if (_processExitHandler is not null) AppDomain.CurrentDomain.ProcessExit -= _processExitHandler;
        HeadlessConnectionControl.Shared.StatusChanged -= OnChildStatus;
    }

    private async Task FinishHostExitAsync()
    {
        IHeadlessProcess[] seats;
        lock (_lock) seats = _processBySlot.Values.ToArray();
        var remaining = GracefulStopTimeout - Stopwatch.GetElapsedTime(_hostExitStarted);
        if (remaining > TimeSpan.Zero && seats.Length > 0)
        {
            using var deadline = new CancellationTokenSource(remaining);
            try
            {
                await Task.WhenAll(seats.Select(process => WaitForHostSeatExitAsync(process, deadline.Token)))
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }
        // All seats were signalled before any kill. Do not spend another per-seat wait confirming a kill here.
        foreach (var process in seats)
        {
            try
            {
                if (!process.HasExited)
                {
                    if (process is IHeadlessProcessExitSignal signal) signal.KillForHostExit();
                    else process.Kill();
                }
            }
            catch (Exception exception) { CouchCoopLog.Stderr("headless host exit kill failed: " + exception.Message); }
            finally { try { process.Dispose(); } catch { } }
        }
        _windowsSeatJob.Dispose();
        lock (_lock)
        {
            _disposed = true;
            _processBySlot.Clear();
            _nameToSlot.Clear();
            _sessionToSlot.Clear();
            _detachedSlots.Clear();
            _pendingPeerCleanup.Clear();
            foreach (var slot in _ownedConnections.Keys.ToArray()) ForgetConnectionLocked(slot);
            QueueOwnedSeatCountChangedLocked();
        }
    }

    private static async Task WaitForHostSeatExitAsync(IHeadlessProcess process, CancellationToken token)
    {
        try
        {
            if (!process.HasExited && process is IHeadlessProcessExitSignal signal)
                await signal.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { /* An unusable exit notification still reaches the hard-kill fallback. */ }
    }

    /// <summary>
    /// Drop the dead PROCESS handle for any slot whose headless has exited (orphaned/crashed, or its WS torn
    /// down without reaching <see cref="Release"/>). KEEPS the slot's name→slot claim so a same-name reconnect
    /// re-spawns on the same slot/netId (the reconnect-identity contract). Caller holds _lock.
    /// </summary>
    private void ReapDeadSlotsLocked()
    {
        List<int>? dead = null;
        foreach (var kv in _processBySlot)
        {
            bool exited;
            try { exited = kv.Value.HasExited; }
            catch { exited = true; } // process handle gone → treat as dead
            if (exited) (dead ??= []).Add(kv.Key);
        }
        if (dead is null) return;
        foreach (var slot in dead)
        {
            CouchCoopLog.Stderr($"headless reaping dead slot={slot}");
            // Drop any sessions still pointing at this dead slot so their later Release is a no-op. The name
            // claim is intentionally retained so the player keeps the same netId on reconnect.
            foreach (var sk in _sessionToSlot.Where(p => p.Value == slot).Select(p => p.Key).ToList())
                _sessionToSlot.Remove(sk);
            ShutdownSlotLocked(slot, graceful: false); // already exited; just dispose the handle
        }
    }

    /// <summary>
    /// The OS process id of the seat currently on <paramref name="slot"/>, for the lifecycle log lines that have to
    /// be reconcilable with an OS-level crash report. <c>headless spawned</c> records the pid once at launch, but a
    /// seat is REUSED across reconnects and torn down later, so across a long session there was no line tying a pid
    /// back to the slot it belonged to — which is exactly what defeated an external crash report (issue #3).
    ///
    /// Never throws: a seat's identity in a log line is not worth failing a join or a teardown over, and
    /// <see cref="IHeadlessProcess.Id"/> reads through a handle that can go away underneath us — the surrounding
    /// process inspection guards the same way. Caller holds <c>_lock</c>.
    /// </summary>
    private string SlotPidLocked(int slot)
    {
        if (!_processBySlot.TryGetValue(slot, out var proc)) return "none";
        try { return proc.Id.ToString(CultureInfo.InvariantCulture); }
        catch { return "unknown"; }
    }

    /// <summary>
    /// Stop the process for <paramref name="slot"/> and remove its bookkeeping. When
    /// <paramref name="graceful"/> is set, first asks the process to leave ENet cleanly (SIGTERM) so
    /// the host drops its peer (no phantom lobby player) and only escalates to SIGKILL if it doesn't
    /// exit within <see cref="GracefulStopTimeout"/>. Caller holds _lock; the brief blocking wait runs
    /// under the lock, which is acceptable on the rare teardown path. Returns false if no such slot.
    /// </summary>
    private bool ShutdownSlotLocked(int slot, bool graceful)
    {
        if (_hostExiting) return false; // Host exit owns the common deadline and process handles now.
        CancelBrowserReconnectGraceLocked(slot);
        if (!_processBySlot.TryGetValue(slot, out var proc)) return false;
        if (_ownedConnections.TryGetValue(slot, out var owned) && owned.Quarantined)
        {
            // A failed termination or peer eviction leaves this slot unsafe to reuse. Keep its process handle and
            // identity until a later cleanup proves both sides have been released.
            return false;
        }
        try
        {
            bool alreadyExited;
            try { alreadyExited = proc.HasExited; }
            catch
            {
                if (owned is not null) QuarantineLocked(owned, "The client process could not be inspected during shutdown.");
                return false;
            }

            if (!alreadyExited && graceful && proc.RequestGracefulStop())
            {
                // Poll for a clean exit (the headless flushing its ENet leave to the host). If it
                // doesn't exit in time, fall through to a hard kill below.
                var deadline = DateTime.UtcNow + GracefulStopTimeout;
                while (DateTime.UtcNow < deadline)
                {
                    try { if (proc.HasExited) { alreadyExited = true; break; } }
                    catch { alreadyExited = true; break; }
                    Thread.Sleep(50);
                }
            }

            if (!alreadyExited)
            {
                try
                {
                    if (!proc.HasExited) proc.Kill();
                    if (!proc.HasExited)
                    {
                        if (owned is not null) QuarantineLocked(owned, "The forced shutdown request did not terminate the client process.");
                        return false;
                    }
                }
                catch (Exception exception)
                {
                    if (owned is not null) QuarantineLocked(owned, $"The forced shutdown request failed: {exception.Message}");
                    return false;
                }
            }
        }
        catch
        {
            if (owned is not null) QuarantineLocked(owned, "The client shutdown did not complete.");
            return false;
        }
        _processBySlot.Remove(slot);
        _detachedSlots.Remove(slot);
        QueueOwnedSeatCountChangedLocked();
        ForgetConnectionLocked(slot);
        proc.Dispose();
        return true;
    }

    /// <summary>
    /// Publish process ownership changes without invoking foreign code under <see cref="_lock"/>. A generation
    /// accompanies the count because an old queued zero may run after a replacement seat has already been added;
    /// consumers ignore such stale notifications. Detached seats remain in <see cref="_processBySlot"/> and
    /// therefore continue to demand hosting supervision until they are actually reaped.
    /// </summary>
    private void QueueOwnedSeatCountChangedLocked()
    {
        var count = _processBySlot.Count;
        if (count == _publishedOwnedSeatCount)
        {
            return;
        }

        _publishedOwnedSeatCount = count;
        var generation = ++_ownedSeatDemandGeneration;
        var callback = _ownedSeatCountChanged;
        if (callback is null)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                callback(count, generation);
            }
            catch (Exception exception)
            {
                CouchCoopLog.Stderr(
                    $"owned-seat demand callback failed: {exception.GetType().Name}: {exception.Message}");
            }
        });
    }
}
