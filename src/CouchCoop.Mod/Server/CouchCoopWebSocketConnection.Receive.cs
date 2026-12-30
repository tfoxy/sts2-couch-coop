using System.Buffers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Diagnostics;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Session;
using CouchCoop.MirrorProtocol.Envelopes;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopWebSocketConnection
{
    private async Task ReceiveLoopAsync(WebSocket socket, BrowserSessionHandle session, CancellationToken cancellationToken)
    {
        using var pooledBuffer = new PooledInboundBuffer(InitialInboundBufferBytes);
        var buffer = pooledBuffer.Bytes;
        while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            // A rare diagnostic/action message may approach the 256 KiB cap. Release that oversized rent before
            // waiting for the socket's next ordinary message instead of pinning it for the connection lifetime.
            if (buffer.Length > RetainedInboundBufferBytes)
            {
                buffer = pooledBuffer.Resize(InitialInboundBufferBytes, copyCount: 0);
            }

            var messageLength = 0;
            ValueWebSocketReceiveResult result;
            do
            {
                var atLimit = messageLength == MaxInboundMessageBytes;
                if (!atLimit && messageLength == buffer.Length)
                {
                    buffer = pooledBuffer.Resize(
                        Math.Min(MaxInboundMessageBytes, buffer.Length * 2), messageLength);
                }

                // At the limit, an empty final continuation still completes a valid message. Reuse one byte
                // only to detect overflow: any write makes the whole message invalid and closes it below,
                // while a zero-byte continuation leaves the accumulated JSON intact. Never grow past the cap.
                var receiveMemory = atLimit
                    ? buffer.AsMemory(0, 1)
                    : buffer.AsMemory(messageLength, Math.Min(buffer.Length - messageLength, MaxInboundMessageBytes - messageLength));
                result = await socket.ReceiveAsync(receiveMemory, cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (!CouchCoopMod.IsHeadlessClient && (socket.CloseStatus is null or WebSocketCloseStatus.NormalClosure
                        or WebSocketCloseStatus.EndpointUnavailable or WebSocketCloseStatus.Empty))
                        ConnectionRegistry.Shared.TransportClosing(session.Id);
                    await CloseBoundedAsync(socket, WebSocketCloseStatus.NormalClosure, "closed", cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    await CloseBoundedAsync(socket, WebSocketCloseStatus.InvalidMessageType, "binary-not-supported", cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (result.Count > MaxInboundMessageBytes - messageLength)
                {
                    await CloseBoundedAsync(socket, WebSocketCloseStatus.MessageTooBig, "message-too-large", cancellationToken).ConfigureAwait(false);
                    return;
                }

                messageLength += result.Count;
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text)
            {
                await SendResultAsync(new BrowserActionResultEnvelope(
                    "action-result",
                    Guid.NewGuid().ToString("N"),
                    BrowserActionErrorCodes.InvalidMessage,
                    "Only text WebSocket messages are supported.")).ConfigureAwait(false);
                continue;
            }

            // Parse the occupied UTF-8 memory directly. The document is disposed before this pooled array is
            // reused or returned, including every continue and exception path below.
            string? inboundRequestId = null;
            var latProbe = SeatLatProbe.Current;
            var receivedUs = latProbe is null ? 0 : SeatLatProbe.MonoUs();
            try
            {
                using var document = JsonDocument.Parse(buffer.AsMemory(0, messageLength));
                var type = document.RootElement.TryGetProperty("type", out var typeElement)
                    ? typeElement.GetString()
                    : null;
                if (document.RootElement.TryGetProperty("requestId", out var requestIdElement)
                    && requestIdElement.ValueKind == JsonValueKind.String)
                {
                    inboundRequestId = requestIdElement.GetString();
                }
                if (CouchCoopMod.HostExiting)
                {
                    await SendResultAsync(InvalidMessage(inboundRequestId, "host-exiting")).ConfigureAwait(false);
                    continue;
                }

                if (string.Equals(type, "join", StringComparison.Ordinal))
                {
                    var join = document.Deserialize<BrowserJoinRequestEnvelope>(BrowserJson.Options);
                    if (join is null)
                    {
                        await SendResultAsync(InvalidMessage(null, "WebSocket join message was invalid.")).ConfigureAwait(false);
                    }
                    else
                    {
                        // PROMOTION, NOT A GHOST. The browser read this id out of the document the host served
                        // it and sends it back here; merging it into this connection's row is what makes the
                        // `GET /` that preceded this socket part of the same attempt. Done before the join is
                        // started so a join that fails still carries its arrivals into the report.
                        PromoteVisit(session, join.Visit);

                        // Mirror join gating (rules: only instance a NEW headless client while the host accepts
                        // joins — MP character-select / load-saved-game — and never for the host seat or a
                        // singleplayer run; a run-active brand-new name is rejected; an existing player still
                        // reconnects/reuses). One of three outcomes rides the session reply:
                        //  - DirectView: request the host stream in place (no redirect) when the host is
                        //    selected, or this process IS a headless client. Access is authorized separately.
                        //  - HeadlessMirrorPort: SPAWN or REUSE this player's headless; the client redirects to it.
                        //  - JoinRejection: the name isn't servable → client shows the picker with a message.
                        if (!TryStartJoin(session, join, cancellationToken))
                        {
                            var requestId = string.IsNullOrWhiteSpace(join.RequestId) ? null : join.RequestId;
                            await SendResultAsync(InvalidMessage(requestId, "A join is already in progress.")).ConfigureAwait(false);
                        }
                    }

                    continue;
                }

                if (string.Equals(type, "client-frame-presented", StringComparison.Ordinal))
                {
                    var attemptId = document.RootElement.TryGetProperty("attemptId", out var attempt)
                        && attempt.ValueKind == JsonValueKind.String ? attempt.GetString() : null;
                    ConnectionRegistry.Shared.Presented(session.Id, attemptId);
                    continue;
                }

                if (string.Equals(type, "client-view-error", StringComparison.Ordinal))
                {
                    var attemptId = document.RootElement.TryGetProperty("attemptId", out var attempt)
                        && attempt.ValueKind == JsonValueKind.String ? attempt.GetString() : null;
                    var code = document.RootElement.TryGetProperty("code", out var codeElement)
                        && codeElement.ValueKind == JsonValueKind.String ? codeElement.GetString() : null;
                    var detail = document.RootElement.TryGetProperty("detail", out var detailElement)
                        && detailElement.ValueKind == JsonValueKind.String ? detailElement.GetString() : null;
                    ConnectionRegistry.Shared.ClientViewError(session.Id, attemptId, code, detail);
                    continue;
                }

                if (string.Equals(type, "client-vitals", StringComparison.Ordinal))
                {
                    // The browser's bounded resource census. Unlike the two receipts above it carries no attempt
                    // verdict and changes nothing about the row's outcome — it is evidence for a report that may
                    // never be written, kept because the failure it exists for (the web view being killed by the
                    // phone's OS) destroys every other witness. See ClientVitalsReceipt for why the host renders
                    // the line rather than storing what it was sent.
                    //
                    // FILED AGAINST THE CONNECTION, NOT THE ATTEMPT, which is why the envelope's `attemptId` is
                    // not read here. Facts are per-connection, and "this page is holding 41M canvas pixels" is
                    // true of the browser on the other end of this socket whichever attempt happens to be
                    // current. The client still withholds the census until it HAS an attempt id — not to address
                    // it, but because before the first presented frame there is nothing on the page worth
                    // censusing.
                    var vitals = ClientVitalsReceipt.Render(document.RootElement);
                    if (vitals is not null)
                    {
                        ConnectionRegistry.Shared.RecordDiagnostic(session.Id, ClientVitalsReceipt.FactKey, vitals);
                    }

                    continue;
                }

                if (string.Equals(type, "scene-ack", StringComparison.Ordinal))
                {
                    // Flow control: the client finished rendering the last scene delta → release the next one.
                    GrantSceneCredit();
                    _onSceneAck?.Invoke();
                    continue;
                }

                if (string.Equals(type, "session-refresh", StringComparison.Ordinal))
                {
                    // `{type:"session-refresh"}`: send this connection's `session` again. The new renderer asks once
                    // when the hub refused its token (the seat restarted with a new one), to learn the current
                    // descriptor. Echo an optional id so a stream end can distinguish this answer from queued
                    // renderer updates. Read-only and cheap: one roster read, no game state.
                    await ResendSessionAsync(null, cancellationToken, inboundRequestId).ConfigureAwait(false);
                    continue;
                }

                if (string.Equals(type, "renderer", StringComparison.Ordinal))
                {
                    if (IsSelfRenderStreamPage
                        && document.RootElement.TryGetProperty("renderer", out var renderer)
                        && renderer.ValueKind == JsonValueKind.String
                        && renderer.GetString() is "stream" or "mirror")
                    {
                        var wantsStream = renderer.GetString() == "stream";
                        _rendererProtocol2 = document.RootElement.TryGetProperty("rendererProtocol", out var protocol)
                            && protocol.ValueKind == JsonValueKind.Number && protocol.TryGetInt32(out var version) && version == 2;
                        // Without protocol 2 the page cannot follow presentation epochs, so neither renderer is served.
                        _rendererPageReason = _rendererProtocol2 ? null : RendererUpdateRequiredReason;
                        if (!_rendererProtocol2)
                        {
                            await ReloadForRendererUpdateAsync(cancellationToken).ConfigureAwait(false);
                            continue;
                        }
                        var aspect = document.RootElement.TryGetProperty("aspect", out var value) ? BrowserAspect.Read(value) : null;
                        if (!_isHeadlessClient && HasSelfRenderStream)
                        {
                            _hostRenderStreamRequested = wantsStream;
                            // Stop the mirror subscription before capture attach can schedule another full walk.
                            if (wantsStream)
                                await SetSceneStreamingAsync(false, AccessState.Generation, Interlocked.Read(ref _watchEpoch)).ConfigureAwait(false);
                        }
                        if (_rendererSwapHost is not null)
                        {
                            if (!RequestPageRenderer(wantsStream, aspect))
                            {
                                _rendererPageReason = "shader-policy";
                                await ResendSessionAsync(null, cancellationToken).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            _fallbackRendererState = wantsStream ? new("failed", "no-capture") : new("mirror");
                            await ResendSessionAsync(null, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    continue;
                }

                if (string.Equals(type, "watch", StringComparison.Ordinal))
                {
                    // A watch request supplies demand, never authorization. Malformed/absent `on` means off.
                    var on = document.RootElement.TryGetProperty("on", out var onElement)
                        && onElement.ValueKind == JsonValueKind.True;
                    // Stream intent can precede the renderer request, so the first watch need not start a
                    // node mirror that this page will never draw. It does not arm capture or grant access.
                    if (on && !_isHeadlessClient && HasSelfRenderStream
                        && document.RootElement.TryGetProperty("renderer", out var watchRenderer)
                        && watchRenderer.ValueKind == JsonValueKind.String && watchRenderer.GetString() == "stream"
                        && document.RootElement.TryGetProperty("rendererProtocol", out var watchProtocol)
                        && watchProtocol.ValueKind == JsonValueKind.Number
                        && watchProtocol.TryGetInt32(out var watchVersion) && watchVersion == 2)
                        _hostRenderStreamRequested = true;
                    SetWatchRequested(on);
                    if (on && AccessState.Allowed && !_isHeadlessClient && ConnectionRegistry.Shared.AttemptId(session.Id) is null)
                    {
                        var attemptId = ConnectionRegistry.Shared.BeginAttempt(session.Id);
                        ConnectionRegistry.Shared.ConfigureView(session.Id, requiresChild: false);
                        ConnectionRegistry.Shared.Advance(session.Id, ConnectionStage.LoadingView);
                        _ = ConnectionRegistry.Shared.NoticeSlowViewWhenDueAsync(session.Id, attemptId, cancellationToken);
                        await SendEnvelopeAsync(await _envelopeFactory.CreateSessionEnvelope(_viewerName, "watch", session,
                            directView: true, connectionAttemptId: attemptId, cancellationToken: cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
                    }
                    await RefreshHostAccessAsync().ConfigureAwait(false);
                    continue;
                }

                if (string.Equals(type, "ping", StringComparison.Ordinal))
                {
                    // Latency probe: echo the client's `t0` back through the SAME send path as scene deltas (so the
                    // measured RTT reflects real send congestion). No game interaction.
                    var t0 = document.RootElement.TryGetProperty("t0", out var t0Element)
                        && t0Element.TryGetDouble(out var t0Value)
                        ? t0Value
                        : 0;
                    // `mainThread:true` = the "game end-to-end" probe: answer only AFTER the game main thread
                    // services a deferred callback, so the RTT also captures the game's per-frame processing delay
                    // (governed by the refresh-rate setting). Done OFF the receive loop (like input) so the wait
                    // never stalls other messages.
                    var mainThread = document.RootElement.TryGetProperty("mainThread", out var mtElement)
                        && mtElement.ValueKind == JsonValueKind.True;
                    if (mainThread)
                    {
                        if (_mainThreadPingGate.TryBegin())
                        {
                            _ = Task.Run(() => AnswerMainThreadPingAsync(t0));
                        }
                    }
                    else
                    {
                        await SendPongAsync(t0).ConfigureAwait(false);
                    }

                    continue;
                }

                if (string.Equals(type, "settings", StringComparison.Ordinal))
                {
                    // Browser Settings panel → toggle THIS GAME PROCESS's optimization levers at runtime. Which
                    // process that is depends on how the viewer got here: a joined seat's own per-viewer headless
                    // instance, or — for a direct-view/host-watch viewer, who has no instance of their own — the
                    // HOST's own game. No reply; the effect is observable in the stream.
                    var settings = document.Deserialize<BrowserSettingsRequestEnvelope>(BrowserJson.Options);
                    if (settings is not null)
                    {
                        // Stage-B walk skip: `staticBg` is PER-CONNECTION state (an input to the server's unanimity
                        // aggregate), not a process lever, so it is handled here rather than in the static
                        // ApplyBrowserSettings. Notify only on a REAL flip — the server recomputes its aggregate
                        // (and possibly re-stamps the live bg root) on every notification.
                        if (settings.StaticBg is bool staticBg && staticBg != _wantsStaticBg)
                        {
                            _wantsStaticBg = staticBg;
                            _onStaticBgChanged?.Invoke(staticBg);
                        }

                        var streamChanged = false;
                        if (settings.StreamClientDecor is bool decor && decor != _wantsStreamClientDecor)
                        {
                            _wantsStreamClientDecor = decor;
                            streamChanged = true;
                        }
                        if (settings.StreamClientFlipbooks is bool flipbooks && flipbooks != _streamClientFlipbooks)
                        {
                            _streamClientFlipbooks = flipbooks;
                            streamChanged = true;
                        }
                        if (settings.StreamClientTweens is bool tweens && tweens != _wantsStreamClientTweens)
                        {
                            _wantsStreamClientTweens = tweens;
                            streamChanged = true;
                        }
                        if (settings.StreamStaticParticles is bool streamStaticParticles && streamStaticParticles != _wantsStreamStaticParticles)
                        {
                            _wantsStreamStaticParticles = streamStaticParticles;
                            streamChanged = true;
                        }
                        if (settings.StreamStaticBg is bool streamStaticBg && streamStaticBg != _wantsStreamStaticBg)
                        {
                            _wantsStreamStaticBg = streamStaticBg;
                            streamChanged = true;
                        }
                        if (settings.StreamStaticBgReady is { } ready && ready != StreamStaticBgReady)
                        {
                            Volatile.Write(ref _streamStaticBgReady, ready);
                            streamChanged = true;
                        }
                        if (settings.StreamStaticBgSource is not null || settings.StreamStaticBgSourceFor is not null || !_wantsStreamStaticBg)
                        {
                            var previous = StreamStaticBgAdmission;
                            var admission = _wantsStreamStaticBg ? new SeatStillAdmission(
                                settings.StreamStaticBgSource is null ? previous?.Path
                                    : CouchCoopSeatStillSource.ValidSourcePath(settings.StreamStaticBgSource),
                                settings.StreamStaticBgSourceFor is null ? previous?.SourceFor
                                    : CouchCoopSeatStillSource.ValidSourceFor(settings.StreamStaticBgSourceFor)) : null;
                            if (admission != previous)
                            {
                                Volatile.Write(ref _streamStaticBgSource, admission);
                                streamChanged = true;
                            }
                        }
                        if (!_wantsStreamStaticBg) Volatile.Write(ref _streamStaticBgReady, null);
                        if (streamChanged) _onStaticBgChanged?.Invoke(_wantsStaticBg);

                        var generation = AccessState.Generation;
                        ExecuteWithAccess(generation, Interlocked.Read(ref _watchEpoch), () => { ApplyBrowserSettings(settings); return true; }, false);
                    }

                    continue;
                }

                if (string.Equals(type, "input", StringComparison.Ordinal))
                {
                    if (!ConnectionInputAvailability.IsAvailable) continue;
                    if (messageLength > MaxInputMessageBytes)
                    {
                        await SendResultAsync(new BrowserActionResultEnvelope(
                            "input-result",
                            string.IsNullOrWhiteSpace(inboundRequestId) ? Guid.NewGuid().ToString("N") : inboundRequestId,
                            InvalidInputMessageCode,
                            "WebSocket input messages must not exceed 4 KiB.")).ConfigureAwait(false);
                        continue;
                    }

                    latProbe?.Received(inboundRequestId, receivedUs);
                    var input = document.Deserialize<BrowserInputRequestEnvelope>(BrowserJson.Options);
                    if (input is null)
                    {
                        await SendResultAsync(InvalidMessage(null, "WebSocket input message was invalid.")).ConfigureAwait(false);
                    }
                    else
                    {
                        // Enqueue + return immediately; a single worker injects off-loop and coalesces the hover
                        // flood, so the receive loop stays responsive to the ping/scene-ack/click that follow in
                        // the stream. Injecting inline here would block the loop on the game thread (the lag bug).
                        await QueueInputAsync(input, cancellationToken).ConfigureAwait(false);
                    }

                    continue;
                }

                if (!ConnectionInputAvailability.IsAvailable) continue;
                var action = document.Deserialize<BrowserActionRequestEnvelope>(BrowserJson.Options);
                BrowserActionResultEnvelope response;
                if (action is null || !string.Equals(action.Type, "action", StringComparison.Ordinal))
                {
                    response = InvalidMessage(action?.RequestId, "WebSocket message type must be action or join.");
                }
                else
                {
                    // Every connection here is a MIRROR connection: it holds no bound browser identity (see the executor's
                    // note), and the game process this socket serves IS its seat.
                    if (_isHeadlessClient)
                    {
                        // Keep receiving watch changes and EOF while actions wait for the game thread.
                        await QueueGameplayActionAsync(action, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    var inputGeneration = HostInputGeneration;
                    response = ExecuteWithAccess(AccessState.Generation, Interlocked.Read(ref _watchEpoch),
                        () => _actionExecutor.ExecuteAsync(action, cancellationToken).GetAwaiter().GetResult(),
                        AccessDenied(action.RequestId, "action-result"), inputGeneration);
                }

                await SendResultAsync(response).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                MessageDiagnostics.Write("invalid-message", $"websocket message failed: {ex}");
                await SendResultAsync(InvalidMessage(inboundRequestId, "The game could not process this message.")).ConfigureAwait(false);
            }
        }
    }

    private sealed class PooledInboundBuffer : IDisposable
    {
        public PooledInboundBuffer(int minimumLength)
        {
            Bytes = ArrayPool<byte>.Shared.Rent(minimumLength);
        }

        public byte[] Bytes { get; private set; }

        public byte[] Resize(int minimumLength, int copyCount)
        {
            var replacement = ArrayPool<byte>.Shared.Rent(minimumLength);
            Bytes.AsSpan(0, copyCount).CopyTo(replacement);
            ArrayPool<byte>.Shared.Return(Bytes);
            Bytes = replacement;
            return replacement;
        }

        public void Dispose()
        {
            var bytes = Bytes;
            Bytes = [];
            if (bytes.Length > 0) ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private static BrowserActionResultEnvelope InvalidMessage(string? requestId, string message)
        => new(
            "action-result",
            string.IsNullOrWhiteSpace(requestId) ? Guid.NewGuid().ToString("N") : requestId,
            BrowserActionErrorCodes.InvalidMessage,
            message);

    // Apply a browser Settings-panel change to the game instance THIS SERVER runs in. Each field is optional; a null
    // field leaves that lever unchanged. All Godot touches are marshalled onto the main thread inside the suspender
    // setters, so this is safe to call from the receive loop's thread.
    //
    // WHICH instance (the panel copy depends on this):
    //   * a JOINED mirror seat is redirected to its own headless instance, whose server handles its settings — one
    //     viewer, one game, invisible to everyone else;
    //   * a DIRECT-VIEW viewer (the [Host] row) stays on the HOST socket, so these levers apply
    //     to the host's OWN game — the one on the TV. Freezing there is VISIBLE, and the host socket is SHARED by
    //     every direct-view watcher, so the last writer wins for all of them. Both are acceptable and fully
    //     reversible (the freezes resume their nodes on the way back off), and the panel labels the direct-view case
    //     so nobody is told "doesn't change what you see" while they watch the host's particles stop.
    // The freezes are no longer headless-only: SetFreeze* installs the rescan machinery on demand for an instance
    // that never had it (see CouchCoopHeadlessVisualSuspender.EnsureFreezeMachinery), and the `session` envelope
    // reports the effective per-instance state so the panel seeds from the truth instead of assuming defaults.
    //
    // `staticBg` is connection-scoped and updates the combat-background walk-skip aggregate. Animation replay
    // settings are no longer producer switches: the current producer emits its complete hint stream.
    private void ApplyBrowserSettings(BrowserSettingsRequestEnvelope settings)
    {
        // A browser server can also run in the hermetic HostedServerHarness, where GodotSharp is deliberately
        // absent. The same EngineAvailable latch that keeps static-background work out of that process must gate
        // these game-side settings too. In every actual Godot host CouchCoopMod.Init sets it before serving /ws,
        // so production settings retain their existing behavior and errors.
        if (CouchCoopMod.EngineAvailable)
            ApplyBrowserSettingsInGodot(settings);

        if (!SessionRenderer.SharingEnabled) return;
        var fixture = _rendererSwapHost as ISessionFixture;
        fixture?.SettingsApplied(settings);
        if (settings.RefreshRate is not null || settings.StreamFreezeSpines is not null
            || settings.FreezeParticles is not null || settings.FreezeSpines is not null || settings.FreezeDecor is not null)
        {
            if (fixture is not null) fixture.NotifySettingsChanged();
            else SessionTouch.NotifySettingsChanged();
        }
    }

    // Keep Godot-typed calls in their own JIT body: a Godot-less harness must be able to parse a settings message
    // and take the guard above without resolving the suspender's GodotSharp dependencies.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ApplyBrowserSettingsInGodot(BrowserSettingsRequestEnvelope settings)
    {
        if (settings.RefreshRate is int fps && fps is >= 4 and <= 60)
        {
            // ExecuteWithAccess already admitted this request on the game thread. The
            // shared settings feed must see the cap in the same order as session requests.
            if (SessionRenderer.SharingEnabled) CouchCoopHeadlessVisualSuspender.ApplyBaselineMaxFps(fps);
            else CouchCoopHeadlessVisualSuspender.SetBaselineMaxFps(fps);
        }

        if (settings.FreezeParticles is bool freezeParticles)
        {
            CouchCoopHeadlessVisualSuspender.SetFreezeParticles(freezeParticles);
        }

        if (settings.FreezeSpines is bool freezeSpines)
        {
            CouchCoopHeadlessVisualSuspender.SetFreezeSpines(freezeSpines);
        }

        if (settings.StreamFreezeSpines is bool streamFreezeSpines)
        {
            CouchCoopHeadlessVisualSuspender.SetStreamFreezeSpines(streamFreezeSpines);
        }

        if (settings.FreezeDecor is bool freezeDecor)
        {
            CouchCoopHeadlessVisualSuspender.SetFreezeDecor(freezeDecor);
        }
    }
}
