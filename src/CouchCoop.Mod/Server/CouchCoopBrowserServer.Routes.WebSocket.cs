using System.Net;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Protocol;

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

        if (_isHeadlessClient && Environment.GetEnvironmentVariable("COUCHCOOP_AUDIO") != "off"
            && request.Path == "/ws" && request.QueryValues.GetValueOrDefault("lane") == "audio")
        {
            await SeatAudioLaneConnection.AcceptAsync(stream, request, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (request.Path == "/audio")
        {
            var audio = AudioService();
            if (audio is null)
                await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.ServiceUnavailable,
                    "audio-unavailable", "Audio rendering is unavailable.", cancellationToken).ConfigureAwait(false);
            else
                await AudioRenderLaneConnection.AcceptAsync(stream, request, audio, cancellationToken).ConfigureAwait(false);
            return;
        }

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
                    PrepareDirectIpSeatAsync, RegisterHostWatch, rendererSwapHost).ConfigureAwait(false);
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
}
