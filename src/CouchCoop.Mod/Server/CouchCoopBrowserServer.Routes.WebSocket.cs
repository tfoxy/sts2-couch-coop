using System.Net;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Server.SessionUdp;
using CouchCoop.MirrorProtocol.Envelopes;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    private async Task HandleWebSocketUpgradeAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        bool isSecure,
        IPAddress remoteAddress,
        CancellationToken cancellationToken)
    {
        // THE capability check. Every HTTP route above serves public game content behind a wildcard CORS
        // grant; this socket joins a seat and drives input, and no browser has ever applied CORS to a
        // WebSocket. So the Origin header is checked here — see CouchCoopWebOrigin for why an ABSENT
        // Origin is allowed (non-browser clients) and why same-origin is decided against the Host header.
        if (!CouchCoopWebOrigin.IsAllowedWebSocketOrigin(request.Header("Origin"), request.Header("Host")))
        {
            RecordWebSocketArrival(request, remoteAddress, ConnectionArrivalOutcome.OriginRefused);
            _networkDiagnostics.Write("websocket-origin-refused",
                "browser-server diagnostic code=websocket-origin-refused "
                + $"origin={request.Header("Origin")} host={request.Header("Host")} "
                + $"detail=set {CouchCoopWebOrigin.OriginCheckEnvironmentVariable}=0 to disable this check");
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.Forbidden,
                "origin-not-allowed",
                "This page's origin is not allowed to open the game socket.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (request.Path == "/ws" && request.QueryValues.GetValueOrDefault("lane") == "audio")
        {
            if (!_isHeadlessClient)
            {
                await AcceptHostAudioLaneAsync(stream, request, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (Environment.GetEnvironmentVariable("COUCHCOOP_AUDIO") != "off")
            {
                await SeatAudioLaneConnection.AcceptAsync(stream, request, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        if (request.Path == "/audio")
        {
            var audio = AudioService();
            if (audio is null)
                await RefuseAudioUpgradeAsync(stream, cancellationToken).ConfigureAwait(false);
            else
                await AudioRenderLaneConnection.AcceptAsync(stream, request, audio, cancellationToken).ConfigureAwait(false);
            return;
        }

        await AcceptGameSocketAsync(stream, request, isSecure, remoteAddress, cancellationToken).ConfigureAwait(false);
    }

    private bool CanAssignSession(bool minor1, out string? refusal)
    {
        refusal = null;
        if (envelopeFactory is null) return false;
        if (_isHeadlessClient) return true;
        var context = minor1
            ? CouchCoopLobbyParticipation.DescribeMirrorJoinContext(Volatile.Read(ref _pickerRoster))
            : new CouchCoopLobbyParticipation(envelopeFactory.RuntimeHost).DescribeMirrorJoinContext();
        var direct = CouchCoopWebSocketConnection.DirectOnlyHostView(context);
        var hostCapture = HasSelfRenderStream && _headlessManager?.CaptureLoadBlocked != true;
        if (_headlessManager is not null && direct is null)
        {
            // A shared seat needs no host screen permission. The host can also share its
            // own view by name even when there is no seat to launch.
            var hasSeat = _headlessManager.SupportsSessionRelay
                && (context.SpawnAllowed || context.SeatNetIds?.Any(MirrorSeatNetIds.IsMirrorSeat) == true);
            if (!minor1) return hasSeat;
            if (_headlessManager.RenderStreamUnavailableReason is not null)
            {
                if (context.HostName is not null && hostCapture && _pickerAccess.Value.State.Allowed) return true;
                refusal = SessionWire.PictureUnsupported;
                return false;
            }
            if (hasSeat || context.HostName is null) return hasSeat;
        }
        if (!minor1) return direct != false && HasSelfRenderStream;
        if (!hostCapture) refusal = SessionWire.PictureUnsupported;
        else if (direct == false || CouchCoopWebSocketConnection.ScreenAccessOff(_pickerAccess.Value.State))
            refusal = SessionWire.AccessOff;
        return refusal is null;
    }

    // A server that serves a generation of the browser host has no listener of its own; its manager knows the port.
    private int BrowserPort => BaseUri?.Port ?? _headlessManager?.HostBrowserPort ?? 0;

    // What a session client can be offered now. Shared needs the host's UDP socket on the browser port.
    private SessionWebTransportMode OfferedSessionWebTransport()
    {
        var fixture = rendererSwapHost as ISessionFixture;
        // Only a host with seats to serve reads the choice; a seat's process has no manager.
        if (fixture?.WebTransportHubPort is null && _headlessManager?.SeatsServeWebTransport != true)
            return SessionWebTransportMode.Off;
        var mode = SessionWebTransportStore.Current;
        return mode == SessionWebTransportMode.Shared && fixture?.WebTransportUdpClosed != true
            && !BrowserPortUdpListeners.Listens(BrowserPort)
                ? SessionWebTransportMode.Off : mode;
    }

    // Whether the streaming seats this host launches carry an audio track.
    private bool OffersSessionAudio()
        => _headlessManager is { RenderStreamUnavailableReason: null }
            && Audio.Host.GrcStreamAudio.SeatsCarryTrack;

    // Admit a session client to its seat's loopback port through the UDP socket on the browser port. Gives the
    // port the client is to use and what takes the admission back; null when this host cannot forward to it.
    private (int Port, IDisposable? Entry)? ForwardSessionWebTransport(string route, int hubPort, IPAddress client)
    {
        var port = BrowserPort;
        if ((rendererSwapHost as ISessionFixture)?.WebTransportUdpClosed == true) return (port, null);
        if (BrowserPortUdpListeners.ForwarderFor(port) is not { } forwarder) return null;
        var prefix = SessionWebTransport.Prefix(route);
        var entry = forwarder.TryReserve(prefix, hubPort, client);
        return entry is null ? null : (port, entry);
    }

    private async Task AcceptGameSocketAsync(Stream stream, CouchCoopHttpRequest request, bool isSecure,
        IPAddress remoteAddress, CancellationToken cancellationToken)
    {
        if (envelopeFactory is null)
        {
            RecordWebSocketArrival(request, remoteAddress, ConnectionArrivalOutcome.RuntimeUnavailable);
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.ServiceUnavailable,
                "runtime-unavailable",
                "The embedded spirectl runtime is not configured.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        // The viewer reached the socket. On a SEAT this is the arrival that answers "did that device ever
        // get here?" — the seat's URL carries the visit id the host's page minted, so the two processes'
        // arrival logs describe the same visit.
        RecordWebSocketArrival(request, remoteAddress, ConnectionArrivalOutcome.WebSocket);

        var connectionEnvelopeFactory = new BrowserStateEnvelopeFactory(
            envelopeFactory.RuntimeHost,
            _sessionRegistry,
            // The host's ONE seat directory (see _mirrorSeats): its grace-window bookkeeping must outlive any
            // single connection, so the same instance is shared rather than one built per socket.
            mirrorSeats: MirrorSeats(),
            readSessionFacts: envelopeFactory.SessionFactsReader);
        var diagnosticVisit = request.QueryValues.GetValueOrDefault(BrowserLifecycleDiagnostics.WebSocketVisitSelector);
        if (_lifecycleSocketRole is { } socketRole)
            _lifecycleDiagnostics?.RecordSocketEvent(diagnosticVisit, socketRole, "open");
        var current = (rendererSwapHost as HotReloadableBrowserServerHost)?.CaptureGenerationGuard() ?? (() => true);
        try
        {
            await CouchCoopWebSocketConnection.AcceptAsync(
                    stream,
                    request,
                    connectionEnvelopeFactory,
                    _connections,
                    () => _sceneObserver,
                    RegisterConnection,
                    UnregisterConnection,
                    RegisterSceneStreaming,
                    OnConnectionStaticBgChanged,
                    isSecure,
                    _headlessManager,
                    _isHeadlessClient,
                    _arrivals,
                    _onSceneAck,
                    cancellationToken,
                    HostBrowserAccess,
                    PrepareDirectIpSeatAsync, RegisterHostWatch,
                    rendererSwapHost, OfferedSessionWebTransport, ForwardSessionWebTransport,
                    remoteAddress, current, () => !_generationStopped,
                    state => CancelFixtureAccessInput(state, current)).ConfigureAwait(false);
        }
        catch
        {
            if (_lifecycleSocketRole is { } failedRole)
                _lifecycleDiagnostics?.RecordSocketEvent(diagnosticVisit, failedRole, "error");
            throw;
        }
        finally
        {
            if (_lifecycleSocketRole is { } closedRole)
                _lifecycleDiagnostics?.RecordSocketEvent(diagnosticVisit, closedRole, "close");
        }
    }

    private async Task AcceptHostAudioLaneAsync(Stream stream, CouchCoopHttpRequest request, CancellationToken token)
    {
        var access = HostBrowserAccess;
        if (request.QueryValues.ContainsKey("seat") || access is null
            || access.State is not { Allowed: true } admitted || AudioService() is null)
        {
            await RefuseAudioUpgradeAsync(stream, token).ConfigureAwait(false);
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        // Room transitions suspend admission but preserve existing audio lanes.
        void AccessChanged(HostBrowserAccessState state)
        {
            if (state.SceneResetGeneration <= admitted.SceneResetGeneration) return;
            try { stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        access.Changed += AccessChanged;
        try
        {
            // A hard revocation can race the subscription, even if access has already been granted again.
            if (access.State.SceneResetGeneration > admitted.SceneResetGeneration)
                await RefuseAudioUpgradeAsync(stream, token).ConfigureAwait(false);
            else
                await SeatAudioLaneConnection.AcceptAsync(stream, request, stop.Token, host: true).ConfigureAwait(false);
        }
        finally { access.Changed -= AccessChanged; }
    }

    private static Task RefuseAudioUpgradeAsync(Stream stream, CancellationToken token) =>
        HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.ServiceUnavailable,
            "audio-unavailable", "Audio rendering is unavailable.", token);
}
