using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Legacy;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    private static readonly Regex RenderRoute = new(
        @"^/render-stream/([0-9a-fA-F]{32})/(ws|resources/sha256/[0-9a-f]{64})$", RegexOptions.CultureInvariant);
    private static readonly Regex PrivateHub = new(@"^(127\.0\.0\.1|\[::1\]):([1-9][0-9]{0,4})$", RegexOptions.CultureInvariant);
    private static readonly Regex PrivateOrigin = new(@"^http://(127\.0\.0\.1|localhost|\[::1\]):([1-9][0-9]{0,4})$", RegexOptions.CultureInvariant);

    internal TimeProvider ResourceIdleClock { get; init; } = TimeProvider.System;

    // An in-place resize does not replace the capture. Use the same identity between requests and in flight.
    private readonly record struct RenderArmIdentity(string Listen, string Token, string CertificateHash, int Version);

    private static RenderArmIdentity ArmIdentity(
        (string Listen, string Token, string CertificateHash, string RootSize, int StreamVersion) arm)
        => new(arm.Listen, arm.Token, arm.CertificateHash, arm.StreamVersion);

    private RenderResourceConnection BeginResourceConnection(NetworkAdmissionLimiter.Lease lease)
    {
        var current = (rendererSwapHost as HotReloadableBrowserServerHost)?.CaptureGenerationGuard();
        return new(() => !_generationStopped && current?.Invoke() != false && !lease.Crowded);
    }

    private sealed class RenderResourceConnection(Func<bool> canReuse) : IDisposable
    {
        private const int MaxFiles = 256;
        private int _files;
        private string? _route;
        private RenderArmIdentity? _arm;
        private (string Name, string Credential)? _seat;
        internal Stream? SeatPipe { get; set; }

        public void Dispose()
        {
            SeatPipe?.Dispose();
            SeatPipe = null;
        }

        internal bool BindRoute(string route) => (_route ??= route) == route;

        internal bool Admit(RenderAdmission admission)
        {
            var current = ArmIdentity(admission.Arm);
            _arm ??= current;
            return _seat is null && _arm == current;
        }

        // The seat retains its arm identity on this pipe. Never reconnect a bound route to another pipe.
        internal bool AdmitSeat(string name, string credential)
        {
            var current = (name, credential);
            _seat ??= current;
            return _arm is null && _seat == current;
        }

        internal Func<bool>? ForResponse(CouchCoopHttpRequest request)
            => request.CanKeepAlive && ++_files < MaxFiles ? canReuse : null;
    }

    private async Task<bool> HandleRenderStreamAsync(Stream browser, CouchCoopHttpRequest request, ReadOnlyMemory<byte> rawHeader,
        bool secure, bool fromSeatPipe, IPAddress remoteAddress, IPAddress? localAddress,
        RenderResourceConnection? resources, CancellationToken token)
    {
        // Validate the browser's public origin before translating it to the private hub's allow-list.
        // Both clients use this relay. While enabled, the older page and Website retain /ws's
        // origin rules alongside the session client's. Native viewers send no Origin.
        if (request.Header("Origin") is { } publicOrigin
            && (CouchCoopWebOrigin.Normalize(publicOrigin) != publicOrigin
                || !(LegacyPage.Enabled && CouchCoopWebOrigin.IsAllowedWebSocketOrigin(publicOrigin, request.Header("Host")))
                    && !CouchCoopWebOrigin.AllowsSession(request, remoteAddress, localAddress, secure, fromSeatPipe)))
        {
            await RenderStreamRelay.ErrorAsync(browser, 403, null, token).ConfigureAwait(false);
            return false;
        }
        var route = RenderRoute.Match(request.RawPath);
        if (!route.Success || request.Query.Length != 0 || rawHeader.IsEmpty)
        {
            await RenderStreamRelay.ErrorAsync(browser, 410, request.Header("Origin"), token).ConfigureAwait(false);
            return false;
        }
        if (request.Method is not ("GET" or "OPTIONS") || request.Header("Transfer-Encoding") is not null
            || request.Header("Content-Length") is { } length && length != "0"
            || route.Groups[2].Value == "ws" && !request.IsWebSocketUpgrade)
        {
            await RenderStreamRelay.ErrorAsync(browser, 405, request.Header("Origin"), token).ConfigureAwait(false);
            return false;
        }
        // Resolve a different route as a fresh, single request, after releasing the previous seat.
        if (resources?.BindRoute(route.Groups[1].Value) == false)
        {
            resources.Dispose();
            resources = null;
        }
        var relay = rendererSwapHost as IHotRenderStreamRelayHost;
        if (_isHeadlessClient || rendererSwapHost is IHotSelfRenderStreamHost { SupportsSelfRenderStream: true }
            && relay?.RenderStreamSeatRoute == route.Groups[1].Value)
        {
            return await RelayLocalRenderStreamAsync(browser, request, route, resources, token).ConfigureAwait(false);
        }
        if (!_isHeadlessClient)
        {
            if (_headlessManager is null || !_headlessManager.TryResolveSeatRelay(route.Groups[1].Value, out var name, out var credential)
                || resources?.AdmitSeat(name, credential) == false)
            {
                await RenderStreamRelay.ErrorAsync(browser, 410, request.Header("Origin"), token).ConfigureAwait(false);
                return false;
            }
            try
            {
                if (resources is not null)
                {
                    resources.SeatPipe ??= await SeatBrowserPipe.ConnectRenderAsync(name, credential, remoteAddress,
                        secure, token).ConfigureAwait(false);
                    return await RenderStreamRelay.ForwardAsync(resources.SeatPipe, browser, request, rawHeader,
                        token, keepAlive: resources.ForResponse(request), requireUpstreamReuse: true).ConfigureAwait(false);
                }
                if (route.Groups[2].Value != "ws" || !await TryRelaySeatStreamDirectAsync(name, credential, browser,
                        request, route.Groups[1].Value, remoteAddress, token).ConfigureAwait(false))
                    await SeatBrowserPipe.RelayRenderAsync(name, credential, browser, request, rawHeader,
                        remoteAddress, secure, token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException
                or OperationCanceledException && !token.IsCancellationRequested)
            {
                // Capture requests never retire a seat or its control transport.
                await RenderStreamRelay.ErrorAsync(browser, error is TimeoutException ? 504 : 502, request.Header("Origin"), token).ConfigureAwait(false);
            }
        }
        return false;
    }

    /// <summary>
    /// Connects a seat's viewer to the seat's capture from the host, so no stream byte passes through the seat. The
    /// viewer gets what the seat's pipe would have given it. False means the seat gave no usable admission and
    /// nothing has been written, so the pipe serves this viewer. After an admission there is no way back to the pipe:
    /// a second one could meet another arm, or need a second slot.
    /// </summary>
    private async Task<bool> TryRelaySeatStreamDirectAsync(string name, string credential, Stream browser,
        CouchCoopHttpRequest request, string route, IPAddress remoteAddress, CancellationToken token)
    {
        await using var admission = await SeatBrowserPipe.AdmitRenderAsync(name, credential, remoteAddress, route, token)
            .ConfigureAwait(false);
        CouchCoopLog.Info(admission is null ? "seat stream via pipe reason=unavailable" : "seat stream direct");
        if (admission is null) return false;
        var origin = request.Header("Origin");
        Task RefuseAsync(int status, CancellationToken cancellation)
            => RenderStreamRelay.SeatErrorAsync(browser, status, origin, cancellation);
        if (admission.Hub is not { } hub)
        {
            await RenderStreamRelay.SeatResponseAsync(browser, admission.RefusalResponse, origin, token).ConfigureAwait(false);
            return true;
        }
        // The seat's words are checked again: the host connects to nothing but a loopback capture.
        if (!TryParsePrivateHub(hub.Listen, out var address, out var port) || !IsPrivateOrigin(hub.Origin))
        {
            await RefuseAsync(502, token).ConfigureAwait(false);
            return true;
        }
        TcpClient upstream;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            upstream = await RenderStreamRelay.ConnectUpstreamAsync(address, port, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is SocketException or IOException or OperationCanceledException && !token.IsCancellationRequested)
        {
            await RefuseAsync(error is OperationCanceledException ? 504 : 502, token).ConfigureAwait(false);
            return true;
        }
        using (upstream)
        {
            switch (await admission.IsCurrentAsync(token).ConfigureAwait(false))
            {
                case SeatRenderArm.Current:
                    await RenderStreamRelay.ForwardAsync(upstream.GetStream(), browser, request,
                        RenderStreamRelay.RequestHeader(request, "/render-stream", hub.Listen, hub.Origin), token,
                        async cancellation => await admission.IsCurrentAsync(cancellation).ConfigureAwait(false) == SeatRenderArm.Current,
                        writeError: RefuseAsync).ConfigureAwait(false);
                    break;
                case SeatRenderArm.Changed:
                    await RefuseAsync(410, token).ConfigureAwait(false);
                    break;
                default:
                    // The seat is gone: the answer for a seat that has exited.
                    await RenderStreamRelay.ErrorAsync(browser, 410, origin, token).ConfigureAwait(false);
                    break;
            }
        }
        return true;
    }

    private async Task<bool> RelayLocalRenderStreamAsync(Stream browser, CouchCoopHttpRequest request, Match route,
        RenderResourceConnection? resources, CancellationToken token)
    {
        var access = HostBrowserAccess;
        var accessState = access?.State;
        var refused = TryAdmitLocalRender(route.Groups[1].Value,
            _isHeadlessClient || accessState is { Allowed: true }, out var admission);
        if (refused == 0 && resources?.Admit(admission) == false)
            refused = 410;
        if (refused != 0)
        {
            await RenderStreamRelay.ErrorAsync(browser, refused, request.Header("Origin"), token).ConfigureAwait(false);
            return false;
        }
        var (arm, hub, port, origin) = admission;
        bool Current() => (_isHeadlessClient || access?.IsAllowed(accessState!.Generation) == true)
            && IsCurrentArm(arm);
        using var accessStop = access is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
        var relayToken = accessStop?.Token ?? token;
        void AccessChanged(HostBrowserAccessState state)
        {
            if (state.Allowed && state.Generation == accessState!.Generation) return;
            try { accessStop!.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        if (access is not null) access.Changed += AccessChanged;
        try
        {
            // Recheck after subscribing so a change during admission cannot escape the relay's lifetime.
            if (access is not null && !access.IsAllowed(accessState!.Generation))
            {
                await RenderStreamRelay.ErrorAsync(browser, 410, request.Header("Origin"), token).ConfigureAwait(false);
                return false;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(relayToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            using var upstream = await RenderStreamRelay.ConnectUpstreamAsync(
                hub, port, deadline.Token).ConfigureAwait(false);
            if (!Current())
            {
                await RenderStreamRelay.ErrorAsync(browser, 410, request.Header("Origin"), token).ConfigureAwait(false);
                return false;
            }
            var target = route.Groups[2].Value == "ws" ? "/render-stream" : "/" + route.Groups[2].Value;
            return await RenderStreamRelay.ForwardAsync(upstream.GetStream(), browser, request,
                RenderStreamRelay.RequestHeader(request, target, arm.Listen, origin), relayToken,
                _ => new ValueTask<bool>(Current()), keepAlive: resources?.ForResponse(request)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (accessStop?.IsCancellationRequested == true && !token.IsCancellationRequested)
        {
            await RenderStreamRelay.ErrorAsync(browser, 410, request.Header("Origin"), token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is SocketException or IOException or OperationCanceledException && !token.IsCancellationRequested)
        {
            await RenderStreamRelay.ErrorAsync(browser, error is OperationCanceledException ? 504 : 502,
                request.Header("Origin"), token).ConfigureAwait(false);
        }
        finally
        {
            if (access is not null) access.Changed -= AccessChanged;
        }
        return false;
    }

    /// <summary>
    /// The seat's half of a direct connection: it runs the local relay's checks, tells the host where its capture
    /// listens, then says whether that arm is still current each time the host asks. Only the allocating host's pipe
    /// may ask, and the connection's WebSocket slot is held until the host closes it.
    /// </summary>
    private async Task AnswerRenderHubAsync(Stream host, CouchCoopHttpRequest request, bool fromSeatPipe,
        CancellationToken token)
    {
        var pipeToken = Environment.GetEnvironmentVariable(SeatBrowserPipe.TokenEnvironmentVariable);
        if (!_isHeadlessClient || !fromSeatPipe || request.Method != "GET" || !request.IsWebSocketUpgrade
            || request.Header("Origin") is not null || string.IsNullOrEmpty(pipeToken)
            || request.Header("X-CouchCoop-Pipe-Token") is not { } supplied
            || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(pipeToken), Encoding.ASCII.GetBytes(supplied)))
        {
            await HttpResponseWriter.WriteJsonErrorAsync(host, HttpStatusCode.NotFound,
                "not-found", "Route was not found.", token).ConfigureAwait(false);
            return;
        }
        var refused = TryAdmitLocalRender(request.QueryValues.GetValueOrDefault("route", ""), accessAllowed: true,
            out var admission);
        if (refused != 0)
        {
            await RenderStreamRelay.ErrorAsync(host, refused, null, token).ConfigureAwait(false);
            return;
        }
        try
        {
            byte[] answer =
            [
                .. "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"u8,
                .. JsonSerializer.SerializeToUtf8Bytes(new SeatRenderHub(admission.Arm.Listen, admission.Origin)),
                (byte)'\n',
            ];
            await host.WriteAsync(answer, token).ConfigureAwait(false);
            var question = new byte[1];
            while (await host.ReadAsync(question, token).ConfigureAwait(false) == 1 && question[0] == '?')
            {
                question[0] = (byte)(IsCurrentArm(admission.Arm) ? '1' : '0');
                await host.WriteAsync(question, token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    private readonly record struct RenderAdmission(
        (string Listen, string Token, string CertificateHash, string RootSize, int StreamVersion) Arm,
        IPAddress Hub, int Port, string Origin);

    /// <summary>
    /// The checks a capture passes before anyone connects to its hub, shared by the local relay and by the seat's
    /// answer to a host that connects itself. Returns 0, or the status that refuses the viewer.
    /// </summary>
    private int TryAdmitLocalRender(string route, bool accessAllowed, out RenderAdmission admission)
    {
        admission = default;
        var relay = rendererSwapHost as IHotRenderStreamRelayHost;
        var status = rendererSwapHost?.RendererStatus;
        if (!accessAllowed
            || relay is not { SupportsRenderStreamRelay: true } || relay.RenderStreamSeatRoute != route
            || status is not { State: "armed", Snapshot: { } arm })
            return 410;
        var origin = (Environment.GetEnvironmentVariable("GRC_LIVE_ALLOWED_ORIGINS") ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(IsPrivateOrigin);
        if (!TryParsePrivateHub(arm.Listen, out var address, out var port) || origin is null)
            return 502;
        admission = new(arm, address, port, origin);
        return 0;
    }

    private static bool TryParsePrivateHub(string listen, out IPAddress address, out int port)
    {
        address = IPAddress.None;
        port = 0;
        var hub = PrivateHub.Match(listen);
        if (!hub.Success || !int.TryParse(hub.Groups[2].Value, out port) || port > 65535) return false;
        address = IPAddress.Parse(hub.Groups[1].Value.Trim('[', ']'));
        return true;
    }

    private static bool IsPrivateOrigin(string origin)
        => PrivateOrigin.Match(origin) is { Success: true } match && int.Parse(match.Groups[2].Value) <= 65535;

    // Presentation size can change within the same capture arm.
    private bool IsCurrentArm((string Listen, string Token, string CertificateHash, string RootSize, int StreamVersion) arm)
        => rendererSwapHost!.RendererStatus is { State: "armed", Snapshot: { } current }
            && ArmIdentity(current) == ArmIdentity(arm);
}
