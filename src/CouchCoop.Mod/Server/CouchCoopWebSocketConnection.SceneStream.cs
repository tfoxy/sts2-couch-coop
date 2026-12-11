using System.Net.WebSockets;
using CouchCoop.Mod.Protocol;
using Spirectl.Sts2.Core.SceneInspection;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopWebSocketConnection
{
    // Broadcast entry point for a scene delta (the mirror transport). Coalescing + non-blocking: fold the
    // delta's changed/removed ids into the pending accumulator and (once the keyframe is sent) kick the drain
    // if it isn't already running. The producer runs on the game thread and must not stall on a slow client.
    public void QueueSceneDelta(RuntimeSceneDelta delta, long? accessGeneration = null)
    {
        var watchEpoch = Interlocked.Read(ref _watchEpoch);
        var startPump = false;
        lock (_sceneLock)
        {
            // Closes the fan-out race: BroadcastSceneDelta reads WantsSceneStream without a lock, so a delta can
            // still arrive here microseconds after the gate shut. Dropping it under the lock guarantees a gated
            // connection accumulates NOTHING (no fold, no queue, no send) — the "zero scene bytes" invariant.
            if (!WantsSceneStream || watchEpoch != _streamWatchEpoch || (accessGeneration is { } generation && generation != _streamAccessGeneration))
            {
                return;
            }

            _sceneCoalescer.Fold(delta);
            _scenePending = true;

            // Self-heal: if a render-ack was lost, re-grant credit after the timeout so the stream can't stall.
            if (!_sceneCredit && Environment.TickCount64 - _lastSceneSendMs > SceneAckTimeoutMs)
            {
                _sceneCredit = true;
            }

            if (!_sceneReady || _scenePumpRunning || !_sceneCredit)
            {
                return;
            }

            _scenePumpRunning = true;
            startPump = true;
        }

        if (startPump)
        {
            _ = Task.Run(DrainSceneAsync, CancellationToken.None);
        }
    }

    private void ResetDeliveredScene()
    {
        Interlocked.Exchange(ref _fullPresentationEpoch, -1);
        Interlocked.Exchange(ref _fullPresentationRevision, -1);
    }

    /// <summary>
    /// Turn this connection's scene stream on or off (the stream watch gate). Idempotent.
    /// <para>
    /// OFF is a hard stop: the fan-out predicate stops reaching us, the pending accumulator AND the order baseline
    /// are dropped (never hold a stale coalesced delta — or a stale order to diff against — across a gap), the pump
    /// is shut, and the server stops counting us as a streaming viewer (which shuts the scene producer down once
    /// the last viewer gates off).
    /// </para>
    /// <para>
    /// ON re-runs the connect sequence exactly, and in the same order, because the reasons are the same:
    /// <list type="number">
    /// <item>reset the coalescer — the incremental state is meaningless across a gap, and `_lastSentOrder` MUST go
    /// with it or the next order patch diffs against an order the client no longer holds;</item>
    /// <item>open the gate (so the fan-out reaches us) while keeping the pump SHUT, so deltas emitted from here on
    /// are folded but not sent;</item>
    /// <item>register as streaming — this is what (re)starts the scene observer, so it must precede the keyframe
    /// that reads from it;</item>
    /// <item>send a FULL keyframe: the client's retained tree is arbitrarily stale, so only a whole-tree re-seed
    /// is correct;</item>
    /// <item>release the pump — the deltas folded in step 2 now drain, coalesced, strictly AFTER the keyframe.</item>
    /// </list>
    /// </para>
    /// </summary>
    private async Task SetSceneStreamingAsync(bool on, long generation, long watchEpoch)
    {
        if (!on)
        {
            lock (_sceneLock)
            {
                if (!_sceneStreaming)
                {
                    return;
                }

                _sceneStreaming = false;
                ResetDeliveredScene();
                _sceneReady = false;
                _scenePending = false;
                _sceneCoalescer.Reset();
            }

            SyncStreamingRegistration();
            return;
        }

        long presentationEpoch;
        long presentationRevision;
        lock (_sceneLock)
        {
            var presentation = Presentation;
            if (SuppressHostMirrorScene) return;
            if (MirrorRestorePending)
            {
                _mirrorRestoreBlocked = true;
                return;
            }
            if (!AllowsWork(generation, watchEpoch)) return;
            _mirrorRestoreBlocked = false;
            if (_sceneStreaming)
            {
                return;
            }

            _streamPresentationEpoch = presentationEpoch = HasSelfRenderStream ? presentation.Epoch : 0;
            _streamPresentationRevision = presentationRevision = HasSelfRenderStream ? presentation.Revision : 0;
            _sceneCoalescer.Reset();
            _scenePending = false;
            // A gate-off mid-flight can strand the single send credit; re-grant it so the re-enabled stream
            // isn't stalled until the 500ms self-heal.
            _sceneCredit = true;
            _sceneReady = false;
            _streamAccessGeneration = generation;
            _streamWatchEpoch = watchEpoch;
            _sceneStreaming = true;
        }

        SyncStreamingRegistration();

        var keyframe = _getSceneObserver()?.BuildKeyframe();
        if (keyframe is not null)
        {
            await SendSceneKeyframeAsync(keyframe, generation, watchEpoch, presentationEpoch, presentationRevision).ConfigureAwait(false);
        }

        EnableScenePump(generation, watchEpoch, presentationEpoch, presentationRevision);
    }

    // Send a connect / watch:on keyframe through the quarantining serializer. A node that cannot be serialized costs
    // only itself: the rest of the tree is sent, and the node is re-queued into the (just reset) coalescer, so the
    // pump that EnableScenePump releases next resolves it again. Before this, one such node made the keyframe throw,
    // and EnableScenePump never ran, so a viewer reconnecting while it existed got no stream at all.
    private async Task SendSceneKeyframeAsync(RuntimeSceneDelta keyframe, long generation, long watchEpoch, long presentationEpoch,
        long presentationRevision)
    {
        var result = SceneDeltaSafeSerializer.Serialize(keyframe, presentationEpoch: presentationEpoch);
        ReportSceneSerializeFaults(result, keyframe: true);
        if (result.HasRequeue)
        {
            lock (_sceneLock)
            {
                if (AllowsSceneFrame(generation, watchEpoch, presentationEpoch, presentationRevision))
                {
                    _sceneCoalescer.Requeue(result.Requeue);
                    _scenePending = true;
                }
            }
        }

        if (result.Bytes is not null)
        {
            await SendBytesAsync(result.Bytes, CancellationToken.None, sceneGeneration: generation, sceneWatchEpoch: watchEpoch,
                sceneFull: keyframe.Full, scenePresentationEpoch: presentationEpoch, scenePresentationRevision: presentationRevision).ConfigureAwait(false);
        }
    }

    private void ReportSceneSerializeFaults(SceneDeltaSerializeResult result, bool keyframe)
    {
        if (result.HasFaults)
        {
            var observer = _getSceneObserver();
            SceneSerializeDiagnostics.Shared.Report(result, keyframe, id => observer?.DescribeNodePath(id));
        }
    }

    // Report this connection's CURRENT streaming state to the server, at most once per real transition (the count
    // must stay balanced across gate flips, disconnects and teardown). Deliberately outside `_sceneLock`: the
    // callback runs the server's observer start/stop, and starting the scene observer can synchronously deliver a
    // delta straight back into QueueSceneDelta — which takes `_sceneLock`.
    private void SyncStreamingRegistration()
    {
        lock (_streamCountLock)
        {
            var desired = _sceneStreaming;
            if (_streamingCounted == desired)
            {
                return;
            }

            _streamingCounted = desired;
            _onSceneStreamingChanged(desired);
        }
    }

    // Allow the coalescing drain to run; called AFTER the Full keyframe is sent (on connect and on every gate
    // re-enable). Kicks the drain if deltas accumulated meanwhile.
    private void EnableScenePump(long generation, long watchEpoch, long presentationEpoch, long presentationRevision)
    {
        var startPump = false;
        lock (_sceneLock)
        {
            if (!AllowsSceneFrame(generation, watchEpoch, presentationEpoch, presentationRevision))
            {
                return; // gated off again while the keyframe was in flight — leave the pump shut
            }

            _sceneReady = true;
            if (_scenePending && !_scenePumpRunning && _sceneCredit)
            {
                _scenePumpRunning = true;
                startPump = true;
            }
        }

        if (startPump)
        {
            _ = Task.Run(DrainSceneAsync, CancellationToken.None);
        }
    }

    // The client acked rendering the last scene delta → grant credit for the next one (flow control). Kicks the
    // drain if a coalesced delta is pending. Driven by the mirror client's `scene-ack` after each rendered frame.
    private void GrantSceneCredit()
    {
        var startPump = false;
        lock (_sceneLock)
        {
            _sceneCredit = true;
            if (_sceneReady && _scenePending && !_scenePumpRunning)
            {
                _scenePumpRunning = true;
                startPump = true;
            }
        }

        if (startPump)
        {
            _ = Task.Run(DrainSceneAsync, CancellationToken.None);
        }
    }

    private async Task DrainSceneAsync()
    {
        long generation = -1;
        long watchEpoch = -1;
        long presentationEpoch = -1;
        long presentationRevision = -1;
        try
        {
            while (true)
            {
                CoalescedSceneDelta? toSend;
                lock (_sceneLock)
                {
                    generation = _streamAccessGeneration;
                    watchEpoch = _streamWatchEpoch;
                    presentationEpoch = _streamPresentationEpoch;
                    presentationRevision = _streamPresentationRevision;
                    // Stop when the stream is gated off, nothing is pending, OR the client hasn't acked the last
                    // frame (flow control) — an ack (or the self-heal timeout) re-kicks the pump.
                    if (!WantsSceneStream || !_sceneReady || !_scenePending || !_sceneCredit)
                    {
                        _scenePumpRunning = false;
                        return;
                    }

                    _scenePending = false;
                    toSend = _sceneCoalescer.Take(
                        () => _getSceneObserver()?.BuildKeyframe(),
                        requests => _getSceneObserver()?.ResolveUpserts(requests) ?? [],
                        (oldOrder, newOrder) => _getSceneObserver() is { } observer
                            ? observer.BuildStructureIndexes(oldOrder, newOrder)
                            : (EmptyStructureIndex, EmptyStructureIndex));
                    if (toSend is not null)
                    {
                        // Consume the credit: no further send until the client acks this frame rendered.
                        _sceneCredit = false;
                        _lastSceneSendMs = Environment.TickCount64;
                    }
                }

                if (toSend is null)
                {
                    continue;
                }

                // Take has already cleared these ids and spent the credit, so a frame that cannot be serialized
                // must give both back rather than drop them: the quarantining serializer sends what it can and
                // names the nodes it could not carry, which go back into the coalescer.
                var result = SceneDeltaSafeSerializer.Serialize(toSend.Delta, toSend.OrderPatch, presentationEpoch);
                ReportSceneSerializeFaults(result, toSend.Delta.Full);
                if (result.HasFaults || result.Bytes is null)
                {
                    lock (_sceneLock)
                    {
                        if (!AllowsSceneFrame(generation, watchEpoch, presentationEpoch, presentationRevision)) continue;
                        // Deltas folded while this frame was serializing are new work; a re-queue alone is not.
                        var foldedMeanwhile = _scenePending;
                        if (result.HasRequeue)
                        {
                            _sceneCoalescer.Requeue(result.Requeue);
                            _scenePending = true;
                        }

                        // Nothing of an incremental frame could be sent: re-seed with a keyframe at once rather than
                        // leave the client missing its removals or order. A keyframe that fails outright is not
                        // retried, so this recovery runs at most once per failed delta.
                        var reseed = result.Failure is not null && !toSend.Delta.Full;
                        if (reseed)
                        {
                            _sceneCoalescer.RequestKeyframe();
                            _scenePending = true;
                        }

                        if (result.Bytes is null)
                        {
                            // Nothing went on the wire, so no ack will come back for it: restore the credit.
                            _sceneCredit = true;
                            if (!foldedMeanwhile && !reseed)
                            {
                                // Only re-queued work is pending. Resolving it again right now would fail the same
                                // way, so park the pump with credit and work in hand: the next delta from the
                                // producer (the signal that the scene changed) restarts it.
                                _scenePumpRunning = false;
                                return;
                            }
                        }
                    }
                }

                // Last check before the wire: the gate can shut while this frame was being resolved/serialized,
                // and a gated connection must not receive it (the loop's top check then parks the pump).
                if (result.Bytes is not { } bytes || !_sceneStreaming)
                {
                    continue;
                }

                await SendBytesAsync(bytes, CancellationToken.None, sceneGeneration: generation, sceneWatchEpoch: watchEpoch,
                    sceneFull: toSend.Delta.Full, scenePresentationEpoch: presentationEpoch, scenePresentationRevision: presentationRevision).ConfigureAwait(false);
                lock (_sceneLock)
                {
                    if (AllowsSceneFrame(generation, watchEpoch, presentationEpoch, presentationRevision))
                        _sceneDrainFaults = 0;
                }
            }
        }
        catch (Exception exception) when (IsSceneTransportEnd(exception))
        {
            // Socket closing/closed mid-drain; teardown removes this connection.
            lock (_sceneLock)
            {
                _scenePumpRunning = false;
            }
        }
        catch (Exception exception)
        {
            // Anything else is a bug in resolving or sending a frame, not the socket going away, and it used to end
            // the pump silently with the credit spent — the stream then stayed dark until the 500 ms self-heal AND
            // a later delta happened to coincide. Say so, give the credit back, and re-seed the client with a
            // keyframe (the failed frame's ids are already out of the coalescer). Re-kick at once only for the first
            // failure in a row; a repeat waits for the next delta, so a fault that recurs cannot spin this loop.
            SceneSerializeDiagnostics.Shared.Write("drain", () =>
                $"[scene] scene pump failed: {exception.GetType().Name}: {exception.Message}");
            var restart = false;
            lock (_sceneLock)
            {
                _scenePumpRunning = false;
                if (AllowsSceneFrame(generation, watchEpoch, presentationEpoch, presentationRevision))
                {
                    _sceneCredit = true;
                    _sceneCoalescer.RequestKeyframe();
                    _scenePending = true;
                    if (_sceneReady && _sceneDrainFaults++ == 0)
                    {
                        _scenePumpRunning = true;
                        restart = true;
                    }
                }
                else if (WantsSceneStream && _sceneReady && _scenePending && _sceneCredit)
                {
                    // A retired worker must release the pump to fresh work without changing its credit
                    // or re-queuing a frame from the retired lifetime.
                    _scenePumpRunning = true;
                    restart = true;
                }
            }

            if (restart)
            {
                _ = Task.Run(DrainSceneAsync, CancellationToken.None);
            }
        }
    }

    private bool IsSceneTransportEnd(Exception exception)
        => exception is WebSocketException or OperationCanceledException or ObjectDisposedException
           || _socket is not { State: WebSocketState.Open };
}
