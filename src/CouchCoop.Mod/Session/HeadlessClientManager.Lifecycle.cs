using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using CouchCoop.MirrorProtocol.Envelopes;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Runtime;

namespace CouchCoop.Mod.Session;

public sealed partial class HeadlessClientManager
{
    /// <summary>
    /// Reaps a stale seat process and drops its session bindings and claim so the slot can be used again.
    /// Accepts slots anywhere in the reserved netId range, including above the current lobby cap.
    /// Returns true when the process bookkeeping was cleared.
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
                RemoveSeatBindingLocked(sk);
            _detachedSlots.Remove(slot);
            RemoveNameForSlotLocked(slot);
            // Slot reuse needs immediate termination; a graceful stop would delay it while holding _lock.
            // A zombie has no ENet leave to flush anyway.
            return ShutdownSlotLocked(slot, graceful: false);
        }
    }

    /// <summary>
    /// Releases this session and returns the netId for peer cleanup if it stopped the seat.
    /// A missing seat or a seat still held by another device returns null.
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
            RemoveSeatBindingLocked(sessionId);
            // Only kill the process if no other device still holds this slot.
            if (_sessionToSlot.ContainsValue(slot))
            {
                ConnectionRegistry.Shared.RecordDiagnostic(sessionId, "cleanup", "Healthy game retained for another browser using the same seat.");
                return null;
            }
            // Retain the name claim so a reconnect can reuse the same netId. It can be reclaimed if slots fill up.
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
    /// Drops the browser binding during a run while keeping the seat process and name claim for reconnect.
    /// Marks the seat detached when it still has a process handle and no other session owns it.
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
            RemoveSeatBindingLocked(sessionId);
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
    /// Reaps detached seats after the host leaves both the run and lobby. Returns freed netIds for peer cleanup.
    /// A reconnect clears the detached flag before this runs, preserving the seat.
    /// </summary>
    public IReadOnlyList<ulong> ReapDetachedSlots()
    {
        lock (_lock)
        {
            var freed = new List<ulong>();
            foreach (var slot in _finishedSlots)
            {
                if (SeatNameForSlotLocked(slot) is not null)
                {
                    RemoveNameForSlotLocked(slot);
                    freed.Add(SlotToNetId(slot));
                }
            }
            _finishedSlots.Clear();
            foreach (var slot in _detachedSlots.ToList())
            {
                CouchCoopLog.Stderr($"reaping detached headless on run-end slot={slot} pid={SlotPidLocked(slot)} netId={SlotToNetId(slot)}");
                RemoveNameForSlotLocked(slot);
                if (ShutdownSlotLocked(slot, graceful: false))
                {
                    foreach (var session in _sessionToSlot.Where(pair => pair.Value == slot).Select(pair => pair.Key).ToList())
                        RemoveSeatBindingLocked(session);
                    freed.Add(SlotToNetId(slot));
                }
            }
            _detachedSlots.Clear();
            return freed;
        }
    }

    // A finished seat owns its last-gasp message. Keep the process and control/relay registrations
    // until it exits, but retire the browser bindings immediately so release cannot kill it first.
    private void BeginRunFinishedLocked(int slot)
    {
        if (_hostExiting || _runFinishedCleanup.ContainsKey(slot)
            || !_processBySlot.TryGetValue(slot, out var process)) return;
        if (_ownedConnections.TryGetValue(slot, out var owned))
        {
            owned.Failure = null;
            foreach (var (id, attempt) in owned.LastAttempts)
                ConnectionRegistry.Shared.RunFinished(id, attempt.AttemptId, attempt.Generation);
        }
        var statusChanged = _finishedSlots.Add(slot);
        CancelBrowserReconnectGraceLocked(slot);
        _detachedSlots.Remove(slot);
        var viewers = _sessionToSlot.Where(pair => pair.Value == slot).Select(pair => pair.Key)
            .Union(_browserAttempts.Where(pair => pair.Value.Slot == slot).Select(pair => pair.Key)).ToArray();
        foreach (var id in viewers)
        {
            // The owning host socket can still deliver completion after the seat view or run roster is gone.
            SeatNoticeHub.Shared.Publish(id, new SeatNotice(BrowserSeatNoticeCauses.RunFinished, null));
            RemoveSeatBindingLocked(id);
            _browserAttempts.Remove(id);
        }
        _runFinishedCleanup[slot] = Task.Run(() => FinishRunFinishedAsync(slot, process));
        // A terminal report can arrive after the last game roster signal. Wake the session fan-out
        // independently, off the bookkeeping lock because it reads game facts on the main thread.
        if (statusChanged && SeatStatusChanged is not null)
        {
            _ = Task.Run(() =>
            {
                try { SeatStatusChanged?.Invoke(); }
                catch (Exception exception)
                {
                    CouchCoopLog.Stderr($"seat status callback failed: {exception.GetType().Name}: {exception.Message}");
                }
            });
        }
    }

    private async Task FinishRunFinishedAsync(int slot, IHeadlessProcess process)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_runFinishedStop.Token);
        deadline.CancelAfter(SeatShutdownGrace);
        try
        {
            if (!process.HasExited)
            {
                if (process is IHeadlessProcessExitSignal signal)
                    await signal.WaitForExitAsync(deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
                else
                    await Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        catch
        {
            // An unavailable exit notification still grants the seat its full grace period.
            try { await Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        bool exited = false;
        try
        {
            // Never signal SIGTERM here: it could win the race against the game's run-ended disconnect.
            if (!process.HasExited) process.Kill();
            exited = process.HasExited;
        }
        catch (Exception exception)
        {
            CouchCoopLog.Stderr($"finished seat shutdown failed slot={slot}: {exception.Message}");
        }

        lock (_lock)
        {
            _runFinishedCleanup.Remove(slot);
            if (_processBySlot.GetValueOrDefault(slot) != process) return;
            if (exited)
                ForgetProcessLocked(slot, process);
            else if (_ownedConnections.TryGetValue(slot, out var owned))
                QuarantineLocked(owned, "The finished seat's process could not be terminated.");
        }
    }

    /// <summary>On Windows a seat that is still closing can keep the host's port from being bound.</summary>
    internal bool EndsFinishedSeatsBeforeHostBind { get; init; } = OperatingSystem.IsWindows();

    internal static readonly TimeSpan FinishedSeatBindWait = TimeSpan.FromSeconds(1);

    /// <summary>Whether the host's port is still held. Throws on any other socket error.</summary>
    internal Func<bool> HostPortBusy { get; init; } = IsHostPortBusy;

    private static bool IsHostPortBusy()
    {
        // The address the game's ENet host binds. The IPv6 wildcard would not do: on Windows a dual-stack bind
        // succeeds while the IPv4 port is still held. No address-reuse option: it would hide the holder.
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            probe.Bind(new IPEndPoint(IPAddress.Any, CouchCoopHostTransport.EnetPort));
            return false;
        }
        catch (SocketException exception) when (exception.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            return true;
        }
    }

    /// <summary>
    /// Runs on the game main thread just before a host binds its port: kills the seats of a finished run that are
    /// still closing, then waits for them to exit and for the port to be free,
    /// <see cref="FinishedSeatBindWait"/> at most in total. Their cleanup tasks still release the slots.
    /// </summary>
    internal void EndFinishedSeatsBeforeHostBind()
    {
        if (!EndsFinishedSeatsBeforeHostBind) return;
        var entered = Stopwatch.GetTimestamp();
        TimeSpan Left() => TimeSpan.FromTicks(
            Math.Max(0, (FinishedSeatBindWait - Stopwatch.GetElapsedTime(entered)).Ticks));
        IHeadlessProcess[] seats;
        // Not held while waiting: the cleanup tasks take it as soon as their seats exit.
        lock (_lock)
        {
            seats = _runFinishedCleanup.Keys.Select(slot => _processBySlot.GetValueOrDefault(slot))
                .OfType<IHeadlessProcess>().ToArray();
        }

        using var deadline = new CancellationTokenSource(Left());
        var exits = new List<Task>();
        foreach (var process in seats)
        {
            try
            {
                if (process.HasExited || process is not IHeadlessProcessExitSignal signal) continue;
                // Unlike Kill(), this does not wait for the exit itself, so the one limit covers every seat.
                signal.KillForHostExit();
                exits.Add(signal.WaitForExitAsync(deadline.Token));
            }
            catch (Exception exception)
            {
                CouchCoopLog.Stderr($"finished seat kill before host bind failed: {exception.Message}");
            }
        }
        if (exits.Count == 0) return;

        var all = Task.WhenAll(exits);
        try { all.Wait(Left()); }
        catch (AggregateException) { }

        // The exit is not enough: Windows frees the port some milliseconds after it signals the exit, and a bind
        // in between still fails. Nothing signals a freed port, so try it until it binds.
        var portWaitStarted = Stopwatch.GetTimestamp();
        var portFree = false;
        try
        {
            while (!(portFree = !HostPortBusy()) && Left() > TimeSpan.Zero) Thread.Sleep(2);
        }
        catch (SocketException exception)
        {
            CouchCoopLog.Stderr($"port probe before host bind failed: {exception.SocketErrorCode}: {exception.Message}");
        }
        CouchCoopLog.Stderr($"ended {exits.Count} finished seat(s) before the host bind; "
            + $"exitConfirmed={all.IsCompletedSuccessfully}; portFree={portFree} after "
            + $"{Stopwatch.GetElapsedTime(portWaitStarted).TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)}ms.");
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
            _runFinishedStop.Cancel();
            _phoneTexturePrepareStop.Cancel();
            _hostExitStarted = Stopwatch.GetTimestamp();
            foreach (var slot in _browserReconnectPending.Keys.ToArray()) CancelBrowserReconnectGraceLocked(slot);
            foreach (var (slot, process) in _processBySlot)
            {
                if (_runFinishedCleanup.ContainsKey(slot)) continue;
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
        Task[] finishing;
        lock (_lock)
        {
            seats = _processBySlot.Where(pair => !_runFinishedCleanup.ContainsKey(pair.Key)).Select(pair => pair.Value).ToArray();
            finishing = _runFinishedCleanup.Values.ToArray();
        }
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
        await Task.WhenAll(finishing).ConfigureAwait(false);
        _runFinishedStop.Dispose();
        _windowsSeatJob.Dispose();
        lock (_lock)
        {
            _disposed = true;
            _processBySlot.Clear();
            _nameToSlot.Clear();
            _unclaimedSeatNames.Clear();
            _sessionToSlot.Clear();
            _sessionSeatBindings.Clear();
            _detachedSlots.Clear();
            _finishedSlots.Clear();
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
            if (_runFinishedCleanup.ContainsKey(kv.Key)) continue;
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
                RemoveSeatBindingLocked(sk);
            ShutdownSlotLocked(slot, graceful: false); // already exited; just dispose the handle
        }
    }

    /// <summary>
    /// Gets the current seat PID for lifecycle logs while <c>_lock</c> is held.
    /// Uses a placeholder for missing or unreadable handles so logging cannot fail a join or teardown.
    /// </summary>
    private string SlotPidLocked(int slot)
    {
        if (!_processBySlot.TryGetValue(slot, out var proc)) return "none";
        try { return proc.Id.ToString(CultureInfo.InvariantCulture); }
        catch { return "unknown"; }
    }

    /// <summary>
    /// Stops a seat and clears its process bookkeeping while the caller holds <c>_lock</c>.
    /// A graceful stop gives ENet time to release the peer before hard kill. Returns true on confirmed cleanup.
    /// </summary>
    private bool ShutdownSlotLocked(int slot, bool graceful)
    {
        if (_hostExiting || _runFinishedCleanup.ContainsKey(slot)) return false;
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
        ForgetProcessLocked(slot, proc);
        return true;
    }

    private void ForgetProcessLocked(int slot, IHeadlessProcess proc)
    {
        _processBySlot.Remove(slot);
        _detachedSlots.Remove(slot);
        QueueOwnedSeatCountChangedLocked();
        ForgetConnectionLocked(slot);
        proc.Dispose();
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
