using CouchCoop.Mod.Diagnostics;
using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using CouchCoop.MirrorProtocol.Envelopes;
using Spirectl.Sts2.Core.SceneInspection;

namespace CouchCoop.Mod.Server;

public sealed class CouchCoopWebSocketConnection
{
    private static readonly RateLimitedDiagnosticLog MessageDiagnostics = new(CouchCoopLog.Stderr);
    internal const int MaxInputMessageBytes = 4 * 1024;
    internal const string InvalidInputMessageCode = "invalid-input-message";
    private readonly BrowserStateEnvelopeFactory _envelopeFactory;
    private readonly BrowserActionExecutor _actionExecutor;
    private readonly BrowserInputExecutor _inputExecutor;
    private readonly CouchCoopLobbyParticipation _lobby;
    private readonly ConcurrentDictionary<Guid, CouchCoopWebSocketConnection> _connections;
    private readonly Func<CouchCoopSceneObserver?> _getSceneObserver;
    private readonly Action _onConnectionOpened;
    private readonly Action _onConnectionClosed;
    // Raised (true/false, always balanced) as THIS connection's scene stream is gated on/off, so the server can
    // count STREAMING mirror connections and stop the scene observer entirely when every viewer is gated.
    private readonly Action<bool> _onSceneStreamingChanged;
    // Stage-B walk skip: raised when THIS connection's staticBg declaration flips via the `settings` message (the
    // onSceneStreamingChanged shape). The server recomputes its unanimity aggregate from the live connections on
    // every notification, so — unlike the streaming count — no balanced bookkeeping is required here (disconnects
    // recompute through UnregisterConnection). Optional because only server owners that track static-background
    // unanimity need to receive this notification.
    private readonly Action<bool>? _onStaticBgChanged;
    // Whether this viewer declares it shows the STATIC combat background (so it does not need the live bg subtree
    // streamed). Seeded at accept from the required canonical `?staticBg=0|1` selector; a missing or non-canonical
    // selector rejects the WebSocket contract. Later `settings` messages can flip it live. `volatile`: written on
    // the receive loop, read by
    // the server's aggregate recompute under its own gate.
    private volatile bool _wantsStaticBg;
    private volatile bool _wantsStreamStaticBg;
    private volatile bool _wantsStreamStaticParticles;
    private volatile bool _wantsStreamClientDecor = true;
    private volatile bool _streamClientFlipbooks;
    private volatile bool _wantsStreamClientTweens = true;
    private string? _streamStaticBgReady;
    private SeatStillAdmission? _streamStaticBgSource;
    // A socket cannot be written concurrently; this gate serializes the scene fan-out (background thread)
    // against the connection's own replies (session / action-result).
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    // Per-connection COALESCING outbound for scene state. Scene state is a snapshot stream (intermediate
    // frames are disposable), so unlike combat events we never queue a FIFO of deltas — a slow client would
    // otherwise build an unbounded backlog and a click's resulting delta would land seconds late. Instead we
    // accumulate the set of changed/removed node ids (and structure/full flags) since the last send; the drain
    // resolves them to their LATEST state from the retained scene map and sends ONE coalesced delta, then
    // repeats. In-flight is bounded to 1 and end-to-end latency to a single send. Guarded by `_sceneLock`.
    private readonly object _sceneLock = new();
    private readonly SceneDeltaCoalescer _sceneCoalescer = new();
    // Defensive placeholder for the (unreachable) case where the coalescer asks for structure indices with no live
    // observer: an empty index makes the Stage 4 self-check fall back to the full array.
    private static readonly SceneStructureIndex EmptyStructureIndex = new()
    {
        RootIds = [],
        ChildIdsByParent = new Dictionary<string, IReadOnlyList<string>>(),
    };
    private bool _scenePending;
    private bool _scenePumpRunning;
    // Gate so the coalescing drain doesn't run until the Full keyframe has been sent (on connect, and again on
    // every re-enable of the stream gate below); incremental deltas accumulated meanwhile are drained, coalesced,
    // AFTER it — never before.
    private bool _sceneReady;
    // STREAM GATE. Whether this connection currently wants scene bytes at all. Set from the required canonical
    // `?watch=0|1` selector on connect and flipped live by the
    // `{"type":"watch","on":bool}` control message. While false the fan-out skips this connection entirely, nothing
    // is folded, nothing is queued, and the server stops counting us as a STREAMING mirror connection — which is
    // what lets it shut the (expensive) scene-tree producer down while every viewer sits on the join picker.
    // `volatile` because the broadcast thread reads it through WantsSceneStream without taking _sceneLock.
    private volatile bool _sceneStreaming;
    // Whether the server currently counts this connection in its streaming total. Guarded by _streamCountLock (NOT
    // _sceneLock): the notification runs the server's observer start/stop, which can synchronously deliver a delta
    // back into QueueSceneDelta — so _sceneLock must never be held across it.
    private readonly object _streamCountLock = new();
    private bool _streamingCounted;
    // APPLICATION-LEVEL FLOW CONTROL (the fix for the unbounded-lag runaway on a slow client): send the next
    // coalesced scene delta ONLY when the client has acked rendering the previous one. On localhost the kernel
    // accepts sends far faster than a weak client can parse+render them, so without this the client buffers an
    // ever-growing backlog (RTT climbing to many seconds). With it, exactly ONE delta is in flight; while the
    // client renders, new deltas COALESCE, so the next send is the latest — the stream self-paces to the
    // client's real frame rate, always showing newest state, never backing up. Starts granted (one free send);
    // a self-heal timeout (driven by incoming deltas) re-grants if an ack is ever lost so a client can't stall.
    private bool _sceneCredit = true;
    private long _lastSceneSendMs;
    private const long SceneAckTimeoutMs = 500;
    // Consecutive unexpected (non-transport) drain failures since the last successful send. Only the first one
    // re-kicks the pump immediately; see DrainSceneAsync. Guarded by `_sceneLock`.
    private int _sceneDrainFaults;
    // Per-connection INPUT drain (the fix for the residual client→server lag). The receive loop must NOT inject
    // inline: `_inputExecutor.Execute` marshals to the game thread and blocks for up to a frame, and the loop
    // reads strictly serially — so the browser's continuous hover stream (one input per animation frame while
    // the cursor moves, 40-80/s) would stall the loop, and a `ping`/`scene-ack`/`click` arriving AFTER those
    // hovers in the TCP byte stream would wait seconds to even be read (the residual multi-second RTT). Instead
    // the loop just parses + enqueues here (microseconds) and this single worker injects off-loop. Hover/
    // drag-motion is a snapshot stream (only the latest cursor position matters), so CONSECUTIVE hovers coalesce
    // to the latest — the queue stays tiny and a click is never stuck behind stale hovers. Discrete events
    // (press/release/click/key) are never dropped and keep their order. Guarded by `_inputLock`.
    private readonly object _inputLock = new();
    private readonly BoundedInputQueue _inputQueue = new(256);
    private bool _inputPumpRunning;
    private Task _inputPumpTask = Task.CompletedTask;
    private sealed record QueuedGameplayAction(BrowserActionRequestEnvelope Request, long Generation, long WatchEpoch,
        CancellationToken CancellationToken);
    private readonly Channel<QueuedGameplayAction> _actionQueue = Channel.CreateBounded<QueuedGameplayAction>(256);
    private readonly object _actionLock = new();
    private bool _actionPumpRunning;
    private Task _actionPumpTask = Task.CompletedTask;
    private readonly ConnectionJoinOperation _joinOperation;
    private readonly MainThreadPingGate _mainThreadPingGate = new();
    // Outbound SEAT NOTICES, chained. The hub calls us on the seat monitor's 250 ms loop, which must never block
    // on a socket, so each notice is handed to a task — and each task waits for the one before it, because the
    // whole point of a withdrawal is that it lands AFTER the accusation it cancels. Guarded by _seatNoticeLock.
    private readonly object _seatNoticeLock = new();
    private Task _seatNoticeSends = Task.CompletedTask;
    internal const int MaxInboundMessageBytes = 256 * 1024;
    private const int InitialInboundBufferBytes = 8 * 1024;
    private const int RetainedInboundBufferBytes = 32 * 1024;
    private readonly Guid _id = Guid.NewGuid();
    private WebSocket? _socket;
    private readonly HeadlessClientManager? _headlessManager;
    private readonly bool _isHeadlessClient;
    private string? _requestOrigin;
    private readonly IHotRendererSwapHost? _rendererSwapHost;
    private string? _rendererPageReason;
    private bool _rendererProtocol2;
    private volatile bool _hostRenderStreamRequested;
    private string? _presentationPageId;
    private long _legacyPresentationEpoch;
    private long _fullPresentationEpoch = -1;
    private bool HasSelfRenderStream => _isHeadlessClient
        || _rendererSwapHost is IHotSelfRenderStreamHost { SupportsSelfRenderStream: true };
    private bool IsSelfRenderStreamPage => _isHeadlessClient
        || HasSelfRenderStream && _watchRequested && AccessState.Allowed;
    private bool _presentationClaimed;
    private bool? _presentationWatching;
    private long _streamPresentationEpoch = -1;
    private IHotPresentationHost? PresentationHost => _rendererSwapHost as IHotPresentationHost;
    private (long Epoch, bool Ready, int Width, int Height) Presentation => PresentationHost?.PresentationStatus ?? (0, true, 1920, 1080);
    private string RendererPageId => _presentationPageId ?? _id.ToString("N");
    private bool LegacyPresentationValid => _rendererProtocol2 || Presentation.Epoch == _legacyPresentationEpoch;
    private bool AllowsPresentationInput(long? epoch)
    {
        if (!HasSelfRenderStream) return true;
        if (!IsSelfRenderStreamPage) return false;
        var p = Presentation;
        if (_closing || !p.Ready || !LegacyPresentationValid || (_rendererProtocol2 && epoch is null)
            || (epoch ?? _legacyPresentationEpoch) != p.Epoch) return false;
        if (PresentationHost is { } host && !host.IsPresentationPageOwner(RendererPageId, _id.ToString("N"))) return false;
        if (_rendererSwapHost?.WantsRenderStream(RendererPageId) == true)
            return _rendererSwapHost.RendererStatus.Snapshot is not null;
        return p.Width == 1920 && p.Height == 1080 && _watchRequested && Interlocked.Read(ref _fullPresentationEpoch) == p.Epoch;
    }

    private bool AllowsPresentationWork(long generation, long watchEpoch, long? epoch)
        => generation == Presentation.Epoch && watchEpoch == Interlocked.Read(ref _watchEpoch)
            && AllowsPresentationInput(epoch);
    private BrowserRendererStateDto _fallbackRendererState = new("mirror");
    private readonly IHostBrowserAccess? _hostAccess;
    private volatile bool _watchRequested;
    private bool _mirrorRestoreBlocked;
    private bool _watchCounted;
    private long _watchEpoch;
    private long _streamWatchEpoch = -1;
    private readonly Action<bool>? _onHostWatchChanged;
    private readonly SemaphoreSlim _accessTransitionGate = new(1, 1);
    private long _streamAccessGeneration = -1;
    private volatile bool _accessReady;
    private volatile bool _closing;
    private static readonly HostBrowserAccessState SeatAccess = new(true, "allowed", 0);
    private static readonly HostBrowserAccessState UnavailableAccess = new(false, "unavailable", 0);
    private HostBrowserAccessState AccessState => _isHeadlessClient
        ? new(true, "allowed", Presentation.Epoch) : _hostAccess?.State ?? UnavailableAccess;
    private bool AllowsAccess(long generation) => _isHeadlessClient
        ? !_closing && Presentation is { Ready: true, Width: 1920, Height: 1080 } p && p.Epoch == generation && LegacyPresentationValid
        : (!_closing && _watchRequested && _hostAccess?.IsAllowed(generation) == true);
    private bool AllowsWork(long generation, long watchEpoch)
        => watchEpoch == Interlocked.Read(ref _watchEpoch) && AllowsAccess(generation);
    private bool AllowsSceneWork(long generation, long watchEpoch)
        => AllowsWork(generation, watchEpoch) && !MirrorRestorePending && !SuppressHostMirrorScene
            && (!HasSelfRenderStream || _isHeadlessClient || _streamPresentationEpoch == Presentation.Epoch);
    private long ScenePresentationEpoch(long generation)
        => _isHeadlessClient ? generation : HasSelfRenderStream ? _streamPresentationEpoch : 0;
    // TRUE when this browser arrived over TLS. A direct-port seat needs its own TLS-ready port for a wss
    // redirect; a shared seat stays on the host's existing secure connection and route.
    private readonly bool _isSecure;
    private readonly Func<int, IPAddress, CancellationToken, Task<int?>>? _prepareDirectIpSeat;
    private IPAddress? _directIpAddress;

    // A secure seat normally loads the shared cache immediately. Allow one provider fetch (10 seconds in
    // SecureOriginCertificates) plus listener startup if a seat cache is missing or no longer valid.
    private static readonly TimeSpan SecurePortResolveTimeout = TimeSpan.FromSeconds(12);
    // The live session handle + last viewer name, retained so the server can RE-SEND this connection's session
    // envelope when the lobby roster / run status changes (keeps the shared join screen live without the full
    // state). Set in AcceptCoreAsync; _viewerName updated on a successful join.
    private BrowserSessionHandle? _session;
    private string? _viewerName;
    // Where this connection's pre-WebSocket half is recorded: the visit id the browser sends on `join` is
    // merged into THIS connection's row here, rather than left as a second, ownerless arrival.
    private readonly ConnectionArrivalLog _arrivals;
    private readonly Action? _onSceneAck;

    private CouchCoopWebSocketConnection(
        BrowserStateEnvelopeFactory envelopeFactory,
        ConcurrentDictionary<Guid, CouchCoopWebSocketConnection> connections,
        Func<CouchCoopSceneObserver?> getSceneObserver,
        Action onConnectionOpened,
        Action onConnectionClosed,
        Action<bool> onSceneStreamingChanged,
        Action<bool>? onStaticBgChanged,
        HeadlessClientManager? headlessManager,
        bool isHeadlessClient,
        bool sceneStreaming,
        bool wantsStaticBg,
        bool isSecure,
        ConnectionArrivalLog arrivals,
        Action? onSceneAck,
        IHostBrowserAccess? hostAccess,
        Func<int, IPAddress, CancellationToken, Task<int?>>? prepareDirectIpSeat,
        Action<bool>? onHostWatchChanged,
        IHotRendererSwapHost? rendererSwapHost)
    {
        _envelopeFactory = envelopeFactory ?? throw new ArgumentNullException(nameof(envelopeFactory));
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _getSceneObserver = getSceneObserver ?? throw new ArgumentNullException(nameof(getSceneObserver));
        _onConnectionOpened = onConnectionOpened ?? throw new ArgumentNullException(nameof(onConnectionOpened));
        _onConnectionClosed = onConnectionClosed ?? throw new ArgumentNullException(nameof(onConnectionClosed));
        _onSceneStreamingChanged = onSceneStreamingChanged ?? throw new ArgumentNullException(nameof(onSceneStreamingChanged));
        _onStaticBgChanged = onStaticBgChanged;
        _headlessManager = headlessManager;
        _isHeadlessClient = isHeadlessClient;
        _hostAccess = hostAccess;
        _rendererSwapHost = rendererSwapHost;
        _onHostWatchChanged = onHostWatchChanged;
        _watchRequested = sceneStreaming;
        _wantsStaticBg = wantsStaticBg;
        _isSecure = isSecure;
        _prepareDirectIpSeat = prepareDirectIpSeat;
        _arrivals = arrivals ?? throw new ArgumentNullException(nameof(arrivals));
        _onSceneAck = onSceneAck;
        _actionExecutor = new BrowserActionExecutor(envelopeFactory.RuntimeHost);
        _inputExecutor = new BrowserInputExecutor(envelopeFactory.RuntimeHost);
        _lobby = new CouchCoopLobbyParticipation(envelopeFactory.RuntimeHost);
        _joinOperation = new ConnectionJoinOperation(exception =>
        {
            if (_session is { } session)
                ConnectionRegistry.Shared.Fail(session.Id, "join-failed",
                    "The host could not finish sending the game connection result.",
                    "Reconnect this browser. If it repeats, copy the report.", exception.ToString());
            // End the receive pump so the browser can reconnect and the owned seat is cleaned up.
            _socket?.Abort();
        });
    }

    /// <summary>
    /// True when this connection currently wants the `scene-delta` stream (the stream watch gate). The scene fan-out
    /// consults this per connection, so a viewer parked on the join picker receives ZERO scene bytes.
    /// </summary>
    public bool WantsSceneStream => !_closing && _sceneStreaming && AllowsSceneWork(_streamAccessGeneration, _streamWatchEpoch);

    /// <summary>
    /// Stage-B walk skip: true when this viewer declared through the required `?staticBg=1` connect selector or a
    /// later `settings` message that it shows the STATIC combat background image, i.e. it does not need the live bg subtree
    /// streamed. The server's unanimity aggregate reads this per streaming mirror connection; false keeps
    /// the subtree flowing for everyone.
    /// </summary>
    public bool WantsStaticBg => _wantsStaticBg;

    public bool WantsStreamStaticBg => !_closing && _wantsStreamStaticBg;
    public bool WantsStreamStaticParticles => !_closing && _wantsStreamStaticParticles;
    public bool WantsStreamClientDecor => !_closing && _wantsStreamClientDecor;
    public bool SupportsStreamClientFlipbooks => !_closing && _streamClientFlipbooks;
    public bool WantsStreamClientTweens => !_closing && _wantsStreamClientTweens;
    public string? StreamStaticBgReady => Volatile.Read(ref _streamStaticBgReady);
    internal SeatStillAdmission? StreamStaticBgAdmission => Volatile.Read(ref _streamStaticBgSource);
    public bool IsRenderStreamPage => !_closing && IsSelfRenderStreamPage
        && _rendererSwapHost?.WantsRenderStream(RendererPageId) == true
        && (PresentationHost is not { } host || host.IsPresentationPageOwner(RendererPageId, _id.ToString("N")));

    // Capture supplies stream-page geometry and input targets. Keep watch/access demand, but not the
    // node mirror producer; the server's gated-viewer roster subscription keeps sessions current.
    private bool SuppressHostMirrorScene => !_isHeadlessClient && HasSelfRenderStream
        && (_hostRenderStreamRequested || IsRenderStreamPage);

    private static bool ParseRequiredBoolean(string? raw, string name) => raw switch
    {
        "0" => false,
        "1" => true,
        _ => throw new FormatException($"Missing or non-canonical `{name}` WebSocket contract selector."),
    };

    public static async Task AcceptAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        BrowserStateEnvelopeFactory envelopeFactory,
        ConcurrentDictionary<Guid, CouchCoopWebSocketConnection> connections,
        Func<CouchCoopSceneObserver?> getSceneObserver,
        Action onConnectionOpened,
        Action onConnectionClosed,
        Action<bool> onSceneStreamingChanged,
        Action<bool>? onStaticBgChanged = null,
        bool isSecure = false,
        HeadlessClientManager? headlessManager = null,
        bool isHeadlessClient = false,
        ConnectionArrivalLog? arrivals = null,
        Action? onSceneAck = null,
        CancellationToken cancellationToken = default,
        IHostBrowserAccess? hostAccess = null,
        Func<int, IPAddress, CancellationToken, Task<int?>>? prepareDirectIpSeat = null,
        Action<bool>? onHostWatchChanged = null,
        IHotRendererSwapHost? rendererSwapHost = null)
    {
        if (request.QueryValues.ContainsKey("view"))
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream, HttpStatusCode.BadRequest, "invalid-websocket-contract",
                "The obsolete `view` selector is not part of the current WebSocket contract.", cancellationToken).ConfigureAwait(false);
            return;
        }

        bool watch, staticBg;
        try
        {
            watch = ParseRequiredBoolean(request.QueryValues.GetValueOrDefault("watch"), "watch");
            staticBg = ParseRequiredBoolean(request.QueryValues.GetValueOrDefault("staticBg"), "staticBg");
            _ = ParseRequiredBoolean(request.QueryValues.GetValueOrDefault("cardFlight"), "cardFlight");
            _ = ParseRequiredBoolean(request.QueryValues.GetValueOrDefault("handTween"), "handTween");
            _ = ParseRequiredBoolean(request.QueryValues.GetValueOrDefault("trailDrive"), "trailDrive");
        }
        catch (FormatException exception)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream, HttpStatusCode.BadRequest, "invalid-websocket-contract", exception.Message, cancellationToken).ConfigureAwait(false);
            return;
        }

        // These required selectors make the current query contract explicit. Only watch/staticBg shape this
        // connection; the current producer emits animation data consistently for every admitted viewer.
        await new CouchCoopWebSocketConnection(
                envelopeFactory,
                connections,
                getSceneObserver,
                onConnectionOpened,
                onConnectionClosed,
                onSceneStreamingChanged,
                onStaticBgChanged,
                headlessManager,
                isHeadlessClient,
                watch,
                staticBg,
                isSecure,
                arrivals ?? ConnectionArrivalLog.Shared,
                onSceneAck,
                hostAccess,
                prepareDirectIpSeat,
                onHostWatchChanged,
                rendererSwapHost)
            .AcceptCoreAsync(stream, request, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task AcceptCoreAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        CancellationToken cancellationToken)
    {
        _directIpAddress = DirectIpAddressFromRequest(_isSecure, request.Header("Host"));
        // The page's Origin, which decides whether this connection is handed the streaming seat's descriptor.
        _requestOrigin = request.Header("Origin");
        if (!string.Equals(request.Path, "/ws", StringComparison.Ordinal))
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.NotFound,
                "not-found",
                "WebSocket upgrades are only accepted on /ws.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!request.IsWebSocketUpgrade
            || !request.Headers.TryGetValue("Sec-WebSocket-Key", out var key)
            || string.IsNullOrWhiteSpace(key))
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.BadRequest,
                "invalid-websocket-upgrade",
                "Missing required WebSocket upgrade headers.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteHandshakeAsync(stream, key, cancellationToken).ConfigureAwait(false);
        using var socket = WebSocket.CreateFromStream(stream, true, null, TimeSpan.FromSeconds(30));
        _socket = socket;
        using var session = _envelopeFactory.CreateSession();
        _session = session;
        if (CouchCoopMod.IsHeadlessClient) HeadlessConnectionReporter.BrowserOpened();
        else
        {
            ConnectionRegistry.Shared.Connected(session.Id, ConnectionDeviceLabel.FromUserAgent(request.Header("User-Agent")));
            ConnectionRegistry.Shared.RecordDiagnostic(session.Id, "transport", _isSecure ? "Host WebSocket over TLS" : "Host WebSocket over HTTP");
            ConnectionRegistry.Shared.RecordDiagnostic(session.Id, "gameVersion", _envelopeFactory.RuntimeHost.Capabilities.GameVersion);
            // Offer this socket as the way to reach this viewer with their seat's readiness verdict. Registered
            // HERE, before any join: the seat is bound to the session id, and the monitor's next tick finds
            // whoever is listening for it. It is also why the socket a redirected viewer keeps open (gated, but
            // open — closing it would Release() and kill their seat) is still useful to the host: on the one
            // failure where the browser cannot reach the seat it was sent to, this is the only channel left.
            SeatNoticeHub.Shared.Subscribe(session.Id, OnSeatNotice);
        }
        // A seat's connect URL carries the visit id the host's page minted (the host's own does not — that one
        // arrives on the `join` message below), so a seat can bind its arrival to this socket immediately.
        PromoteVisit(session, request.QueryValues.GetValueOrDefault(CouchCoopBrowserServer.MirrorVisitSelector));
        var rendererPage = request.QueryValues.GetValueOrDefault("rendererPage");
        _presentationPageId = rendererPage is { Length: 32 } && rendererPage.All(Uri.IsHexDigit)
            ? rendererPage.ToLowerInvariant() : _id.ToString("N");
        _legacyPresentationEpoch = Presentation.Epoch;
        SyncPresentationPage();
        _connections[_id] = this;
        try
        {
            _onConnectionOpened();
            SetWatchRequested(_watchRequested);
            // `/ws` carries no `?name=`: the client connects anonymously and joins explicitly. Send a
            // one-time `session` reply (identity + capabilities/notices). Roster / run-status changes arrive
            // as later `session` re-sends; the scene itself arrives as `scene-delta` frames.
            await SendEnvelopeAsync(await _envelopeFactory.CreateSessionEnvelope(
                viewerName: null,
                "session",
                session,
                cancellationToken: cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
            ConnectionRegistry.Shared.Advance(session.Id, ConnectionStage.Choosing);

            _accessReady = true;
            await RefreshHostAccessAsync().ConfigureAwait(false);

            await ReceiveLoopAsync(socket, session, cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException exception) when (!cancellationToken.IsCancellationRequested)
        {
            ConnectionRegistry.Shared.Fail(session.Id, "browser-transport-lost", "The browser connection ended unexpectedly.",
                "Check this device's network connection and reload the browser tab.", exception.ToString());
        }
        finally
        {
            _closing = true;
            Volatile.Write(ref _streamStaticBgSource, null);
            if (_presentationClaimed)
            {
                _presentationClaimed = false;
                // Check ownership and cancel before releasing the lease in the same game-thread operation.
                // A replacement may claim the page while this teardown is waiting for the game thread.
                try
                {
                    GameMainThread.Invoke(() =>
                    {
                        var presentation = PresentationHost;
                        try
                        {
                            if (presentation is null || presentation.IsPresentationPageOwner(RendererPageId, _id.ToString("N")))
                                _envelopeFactory.RuntimeHost.CancelInjectedInput();
                        }
                        finally
                        {
                            if (presentation is not null) presentation.ReleasePresentationPage(RendererPageId, _id.ToString("N"));
                            else _rendererSwapHost?.ReleaseRenderer(RendererPageId);
                        }
                        return true;
                    });
                }
                catch (Exception exception) { MessageDiagnostics.Write("input-cancel-failed", $"seat input cancellation failed: {exception.GetType().Name}"); }
            }
            SetWatchRequested(false);
            await _joinOperation.CancelAndWaitAsync().ConfigureAwait(false);
            _joinOperation.Dispose();
            if (CouchCoopMod.IsHeadlessClient) HeadlessConnectionReporter.BrowserClosed();
            else
            {
                // Before anything else in this branch: nothing may be handed a dead socket, and the hub's record
                // of what this viewer has been told dies with the session it belonged to — a phone that comes
                // back does so as a NEW session and must be told the verdict again rather than debounced against
                // a conversation held over a socket that no longer exists.
                SeatNoticeHub.Shared.Unsubscribe(session.Id);
                if (_headlessManager is not null) await _headlessManager.FinishReportedFailureAsync(session.Id).ConfigureAwait(false);
                ConnectionRegistry.Shared.Disconnected(session.Id);
            }
            // Closing retires the watch epoch. Drain rejected work so the worker exits.
            Task inputDrain;
            lock (_inputLock) inputDrain = _inputPumpTask;
            try { await inputDrain.ConfigureAwait(false); } catch { }
            Task actionDrain;
            lock (_actionLock) actionDrain = _actionPumpTask;
            try { await actionDrain.ConfigureAwait(false); } catch { }
            _connections.TryRemove(_id, out _);
            // Give the streaming count back BEFORE the connection count so the server sees a consistent
            // (streaming <= mirror) pair on every RefreshObserversLocked pass. Idempotent: a connection that was
            // already gated off (or never streamed) reports nothing.
            _sceneStreaming = false;
            SyncStreamingRegistration();
            _onConnectionClosed();

            // Headless lifecycle on browser disconnect, gated on whether a RUN is in progress (BrowserDisconnectSeat):
            // mid-run the seat is kept and marked detached, in the lobby it is released and its peer evicted. The
            // run-presence read is one typed member read, not a state snapshot. A detached seat is reaped once the host
            // has left both the run and any lobby (the roster observer's reap), or with the game.
            if (_headlessManager is not null)
            {
                BrowserDisconnectSeat.Apply(
                    _headlessManager, session.Id, _lobby.IsRunInProgress,
                    netId => _lobby.DisconnectClient(netId, requireSuccess: true), _lobby.ClearClientName);
            }

            // The browser identity's connection is released last, by `using var session` above
            // (BrowserSessionHandle.Dispose → BrowserSessionRegistry.Disconnect) as this method returns: a
            // lobby-only identity leaves the browser roster at zero connections, a run identity stays marked
            // disconnected. Seats are real networked clients, so the game has no lobby player to remove.
        }
    }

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

    private async Task RunJoinAsync(BrowserSessionHandle session, BrowserJoinRequestEnvelope join, CancellationToken cancellationToken)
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
            if (_headlessManager is null)
            {
                // No manager (this process IS a headless client, or the host couldn't resolve its exe):
                // there is nothing to spawn. This explicit join chooses the current process; the browser
                // still has to request watch and pass the independent host-access policy before receiving it.
                directView = _isHeadlessClient ? true : DirectOnlyHostView(_lobby.DescribeMirrorJoinContext()) ?? true;
            }
            else
            {
                // ONE read of the game for the whole join: the roster the spawn decision below is made on and, in the
                // same hop onto the main thread, the lobby cap and run presence the seat manager launches on (handed to
                // EnsureHeadlessAsync so it does not ask again). No game-state snapshot is built for any of it.
                var joinRead = _lobby.DescribeJoin();
                var ctx = joinRead.Context;
                var directOnly = ctx.IsSingleplayerRun || ctx.IsSingleplayerLobby || ctx.IsMainMenu;
                // Publish who the HOST can name (itself — a SteamID64 on a Steam-hosted session — plus
                // every remote player) to the durable roster BEFORE any spawn decision below, so the
                // seat we may be about to launch reads a complete mp_names.json at construction and
                // every ALREADY-RUNNING seat picks the newcomers up on its next name-sync tick. Without
                // this a seat can only name the couch slots this host allocated, and renders everyone
                // else — the host included — as a raw netId.
                if (!directOnly && ctx.RosterNames is { Count: > 0 } rosterNames)
                {
                    _headlessManager.PublishRosterNames(rosterNames);
                }

                var trimmedName = join.Name?.Trim();
                // A roster BUTTON tap carries the option's player id, so the seat is known exactly; a
                // free-text name submit carries none and falls through to name resolution as before.
                // Only a couch-coop SEAT netId is honoured — the host's own id (netId 1) and a genuine
                // remote player are outside the guard band and must never be spawned into.
                ulong? targetNetId = null;
                if (MirrorSeatNetIds.TryParsePlayerId(join.PlayerId?.Trim(), out var pickedNetId)
                    && MirrorSeatNetIds.IsMirrorSeat(pickedNetId))
                {
                    targetNetId = pickedNetId;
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
                else if (ctx.HostName is not null
                    && string.Equals(trimmedName, ctx.HostName, StringComparison.OrdinalIgnoreCase))
                {
                    // Rule 4: the HOST seat was selected — never spawn; watch the host's own stream.
                    directView = true;
                }
                else if (_envelopeFactory.RefuseSeatJoin(
                    // WHICH SEAT IS BEING JUDGED. A roster tap says so outright; a free-text submit does not,
                    // so the name's own slot claim answers for it. That second half is not a nicety: the
                    // browser's automatic reconnect re-joins with the REMEMBERED NAME and no player id, so with
                    // only `targetNetId` this rule was skipped for precisely the join that most needed it — a
                    // device coming back to a seat whose process had died. It would fall through, be allowed to
                    // spawn, and the host would refuse the instance ~30s later. A name with no claim here is
                    // still unjudged and still falls through to name resolution below, exactly as before.
                    targetNetId ?? _headlessManager.NetIdForClaimedName(trimmedName)) is { } seatRejection)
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
                    headlessPort = await _headlessManager.EnsureHeadlessAsync(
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
                        onSlotBound: RegisterClientNameAtSlotBind,
                        // Bind the instance to the PICKED seat's netId rather than letting the allocator
                        // choose by name. Null for a free-text name submit (no seat yet).
                        targetNetId: targetNetId,
                        hostFacts: joinRead.Seats).ConfigureAwait(false);
                    if (headlessPort is int readyPort)
                    {
                        headlessPath = _headlessManager.SharedMirrorPathForPort(readyPort);
                        if (_headlessManager.SharedRouteExpectedForPort(readyPort) && headlessPath is null)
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
                        _lobby.SetClientName(HeadlessClientManager.NetIdForPort(readyPort), trimmedName);
                    }
                    else
                    {
                        var failure = ConnectionRegistry.Shared.Snapshot().Rows
                            .FirstOrDefault(row => row.Id == session.Id)?.Issue;
                        (joinRejection, joinRejectionDetail) = ClassifyFailedSpawn(
                            failure,
                            spawnAllowed: ctx.SpawnAllowed,
                            isSeatRejoin: isSeatRejoin,
                            hasNameClaim: _headlessManager.HasNameClaim(trimmedName));
                    }
                }
            }

            // TLS viewers must be redirected to the headless instance's SECURE port. The client
            // builds its redirect URL from the PAGE's scheme (buildHeadlessMirrorWebSocketUrl picks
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
            if (ShouldRequestSecureOriginForSeat(_isSecure, headlessPath, headlessPort, joinRejection)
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
            ConnectionRegistry.Shared.Fail(session.Id, "launch-exception", "The host could not complete the game launch.",
                "Retry this connection. If it fails again, copy this report.", joinException.ToString());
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

        if (joinRejection is not null)
        {
            ConnectionRegistry.Shared.Fail(session.Id, joinRejection,
                "The game could not complete the connection.", "Try reconnecting this device.", joinRejectionDetail);
        }
        else if (headlessPort is not null || headlessPath is not null || directView == true)
        {
            if (directView == true) ConnectionRegistry.Shared.UseShortPath(session.Id);
            ConnectionRegistry.Shared.Advance(session.Id, ConnectionStage.LoadingView);
            var expectedAttempt = connectionAttemptId;
            _ = ConnectionRegistry.Shared.NoticeSlowViewWhenDueAsync(session.Id, expectedAttempt, cancellationToken);
        }

        await SendEnvelopeAsync(await _envelopeFactory.CreateSessionEnvelope(
            join.Name,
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

    private static bool? DirectOnlyHostView(CouchCoopLobbyParticipation.MirrorJoinContext context)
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
                        _rendererPageReason = wantsStream && !_rendererProtocol2 ? "renderer-update-required" : null;
                        if (wantsStream && _rendererPageReason is not null)
                        {
                            RequestPageRenderer(false, null);
                            await ResendSessionAsync(null, cancellationToken).ConfigureAwait(false);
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
                        if (_rendererSwapHost is not null) RequestPageRenderer(wantsStream, aspect);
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
                    response = ExecuteWithAccess(AccessState.Generation, Interlocked.Read(ref _watchEpoch),
                        () => _actionExecutor.ExecuteAsync(action, cancellationToken).GetAwaiter().GetResult(),
                        AccessDenied(action.RequestId, "action-result"));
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

    private static BrowserActionResultEnvelope AccessDenied(string? requestId, string type)
        => new(type, requestId ?? "", "host-access-denied",
            "Host access is temporarily unavailable. Check couch play and the current screen at the game machine.");

    private T ExecuteWithAccess<T>(long generation, long watchEpoch, Func<T> action, T denied)
    {
        // Saved seat settings are independent of presentation readiness and host privacy.
        if (_isHeadlessClient) return GameMainThread.Invoke(action);
        if (!AllowsWork(generation, watchEpoch)) return denied;
        // Admission and execution share one game-thread turn. In particular, a queued click must never use
        // the permission that was true when its network message arrived.
        return GameMainThread.Invoke(() => AllowsWork(generation, watchEpoch) ? action() : denied);
    }

    private async Task QueueGameplayActionAsync(BrowserActionRequestEnvelope action, CancellationToken cancellationToken)
    {
        var generation = AccessState.Generation;
        var watchEpoch = Interlocked.Read(ref _watchEpoch);
        if (!AllowsPresentationWork(generation, watchEpoch, action.PresentationEpoch))
        {
            await SendResultAsync(AccessDenied(action.RequestId, "action-result")).ConfigureAwait(false);
            return;
        }
        await _actionQueue.Writer.WriteAsync(new(action, generation, watchEpoch, cancellationToken), cancellationToken).ConfigureAwait(false);
        lock (_actionLock)
        {
            if (_actionPumpRunning) return;
            _actionPumpRunning = true;
            _actionPumpTask = Task.Run(DrainGameplayActionsAsync, CancellationToken.None);
        }
    }

    private async Task DrainGameplayActionsAsync()
    {
        while (true)
        {
            QueuedGameplayAction? queued;
            lock (_actionLock)
            {
                if (!_actionQueue.Reader.TryRead(out queued))
                {
                    _actionPumpRunning = false;
                    return;
                }
            }
            try
            {
                if (!ConnectionInputAvailability.IsAvailable) continue;
                var action = queued.Request;
                var result = GameMainThread.Invoke(() => AllowsPresentationWork(queued.Generation, queued.WatchEpoch, action.PresentationEpoch)
                    ? _actionExecutor.ExecuteAsync(action, queued.CancellationToken).GetAwaiter().GetResult()
                    : AccessDenied(action.RequestId, "action-result"));
                await SendResultAsync(result).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                MessageDiagnostics.Write("invalid-message", $"websocket action failed: {exception}");
                try { await SendResultAsync(InvalidMessage(queued.Request.RequestId, "The game could not process this message.")).ConfigureAwait(false); }
                catch { }
            }
        }
    }

    private void RequestPageRenderer(bool stream, double? aspect)
    {
        if (!stream)
        {
            _hostRenderStreamRequested = false;
            _wantsStreamStaticParticles = false;
            _wantsStreamClientDecor = true;
            _streamClientFlipbooks = false;
            _wantsStreamClientTweens = true;
            _wantsStreamStaticBg = false;
            Volatile.Write(ref _streamStaticBgReady, null);
            Volatile.Write(ref _streamStaticBgSource, null);
        }
        if (PresentationHost is { } presentation)
            presentation.UpdatePresentationPage(RendererPageId, _id.ToString("N"), _watchRequested, stream, aspect);
        else _rendererSwapHost?.RequestRenderer(RendererPageId, stream, aspect);
        _onStaticBgChanged?.Invoke(_wantsStaticBg);
    }

    private void SyncPresentationPage()
    {
        if (!HasSelfRenderStream || _closing) return;
        if (!IsSelfRenderStreamPage)
        {
            if (_presentationClaimed)
            {
                if (PresentationHost is { } presentation) presentation.ReleasePresentationPage(RendererPageId, _id.ToString("N"));
                else _rendererSwapHost?.ReleaseRenderer(RendererPageId);
                _presentationClaimed = false;
                _presentationWatching = null;
            }
            return;
        }
        if (!_presentationClaimed)
        {
            PresentationHost?.ClaimPresentationPage(RendererPageId, _id.ToString("N"));
            _presentationClaimed = true;
        }
        if (_presentationWatching != _watchRequested)
        {
            _presentationWatching = _watchRequested;
            PresentationHost?.UpdatePresentationPage(RendererPageId, _id.ToString("N"), _watchRequested, null, null);
        }
    }

    private void SetWatchRequested(bool requested)
    {
        if (_watchRequested != requested || _watchCounted != requested)
        {
            // Fence work immediately, before starting/stopping demand or waiting on a send.
            Interlocked.Increment(ref _watchEpoch);
            Interlocked.Exchange(ref _fullPresentationEpoch, -1);
            _watchRequested = requested;
        }
        SyncPresentationPage();
        if (_watchCounted == requested) return;
        _watchCounted = requested;
        if (requested)
        {
            if (_hostAccess is not null) _hostAccess.Changed += OnHostAccessChanged;
            _onHostWatchChanged?.Invoke(true);
        }
        else
        {
            if (_hostAccess is not null) _hostAccess.Changed -= OnHostAccessChanged;
            _onHostWatchChanged?.Invoke(false);
        }
    }

    private void OnHostAccessChanged(HostBrowserAccessState state)
    {
        // The authoritative state has already changed synchronously. Do no scene/game reads in this callback.
        if (_accessReady && _watchRequested && !_closing) _ = Task.Run(() => RefreshHostAccessAsync(granted: state.Allowed));
    }

    internal void OnRendererChanged()
    {
        // Only published facts here; session and observer work runs outside the capture callback.
        if (_accessReady && !_closing) _ = Task.Run(() => RefreshHostAccessAsync(rendererChanged: true));
    }

    private bool MirrorRestorePending => HasSelfRenderStream && (PresentationHost is not null
        ? !LegacyPresentationValid || Presentation is not { Ready: true, Width: 1920, Height: 1080 }
        : _rendererSwapHost is { MirrorRestoreComplete: false } swap && swap.RendererStatus.State is "mirror" or "failed");

    private async Task RefreshHostAccessAsync(bool rendererChanged = false, bool granted = false)
    {
        await _accessTransitionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_closing) return;
            var state = AccessState;
            SyncPresentationPage();
            var watchEpoch = Interlocked.Read(ref _watchEpoch);
            // Even a revoke/reopen that completed before this worker ran invalidates the old retained scene.
            if (MirrorRestorePending || SuppressHostMirrorScene || !state.Allowed || _streamAccessGeneration != state.Generation || _streamWatchEpoch != watchEpoch
                || HasSelfRenderStream && _streamPresentationEpoch != Presentation.Epoch || !_watchRequested)
                await SetSceneStreamingAsync(false, state.Generation, watchEpoch).ConfigureAwait(false);
            // Publish restoration before a resumed observer can send its first full scene. A policy grant also
            // re-sends the session: the scene observer stopped while access was denied, so a screen change made in
            // the meantime (a solo run left for a multiplayer lobby) reaches the browser only through this envelope.
            // A watch request does not: its viewer already holds a fresh session.
            if (rendererChanged || _mirrorRestoreBlocked || (granted && state.Allowed && _watchRequested))
                await ResendSessionAsync(null, CancellationToken.None).ConfigureAwait(false);
            if (!rendererChanged) await SendBytesAsync([], CancellationToken.None, accessUpdate: true).ConfigureAwait(false);
            if (_watchRequested && !SuppressHostMirrorScene && AllowsAccess(state.Generation))
                await SetSceneStreamingAsync(true, state.Generation, watchEpoch).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            MessageDiagnostics.Write("host-access-update", $"host access update failed: {exception.GetType().Name}");
            _socket?.Abort();
        }
        finally { _accessTransitionGate.Release(); }
    }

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
    private static void ApplyBrowserSettings(BrowserSettingsRequestEnvelope settings)
    {
        // A browser server can also run in the hermetic HostedServerHarness, where GodotSharp is deliberately
        // absent. The same EngineAvailable latch that keeps static-background work out of that process must gate
        // these game-side settings too. In every actual Godot host CouchCoopMod.Init sets it before serving /ws,
        // so production settings retain their existing behavior and errors.
        if (!CouchCoopMod.EngineAvailable)
        {
            return;
        }

        ApplyBrowserSettingsInGodot(settings);
    }

    // Keep Godot-typed calls in their own JIT body: a Godot-less harness must be able to parse a settings message
    // and take the guard above without resolving the suspender's GodotSharp dependencies.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ApplyBrowserSettingsInGodot(BrowserSettingsRequestEnvelope settings)
    {
        if (settings.RefreshRate is int fps && fps is >= 4 and <= 60)
        {
            CouchCoopHeadlessVisualSuspender.SetBaselineMaxFps(fps);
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
            if (CouchCoopStreamSpineStills.ShouldIgnoreRequest(
                CouchCoopStreamSpineStills.IsHeadedInstance, streamFreezeSpines, settings.StreamFreezeSpinesDefault))
            {
                CouchCoopLog.Info("[stream-spine] default stills request ignored: the game has a window");
            }
            else
            {
                CouchCoopHeadlessVisualSuspender.SetStreamFreezeSpines(streamFreezeSpines);
            }
        }

        if (settings.FreezeDecor is bool freezeDecor)
        {
            CouchCoopHeadlessVisualSuspender.SetFreezeDecor(freezeDecor);
        }
    }

    // Answer a `mainThread:true` latency probe: wait for the game main thread to service a deferred callback, then
    // reply. The elapsed time includes the game's per-frame scheduling delay (governed by the refresh-rate setting),
    // so the client can show game-processing latency separately from raw network RTT. Runs off the receive loop.
    private async Task AnswerMainThreadPingAsync(double t0)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            GameDeferred.Post(() =>
            {
                _mainThreadPingGate.Complete();
                tcs.TrySetResult();
            });
        }
        catch
        {
            _mainThreadPingGate.Complete();
            tcs.TrySetResult(); // no game main loop (e.g. tests) → answer immediately
        }

        try
        {
            // Backstop so a stuck/paused main loop never leaks the probe forever.
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // Timed out — answer anyway; the measured RTT will simply be large.
        }

        await SendPongAsync(t0, true).ConfigureAwait(false);
    }

    private Task SendPongAsync(double t0, bool? mainThread = null)
        => SendBytesAsync(Encoding.UTF8.GetBytes(BrowserJson.Serialize(
            new BrowserPongEnvelope("pong", t0, mainThread, SeatLatProbe.Enabled ? SeatLatProbe.MonoUs() : null))));

    // One join-progress frame, serialized exactly like the pong above (BrowserJson: web camelCase, nulls omitted)
    // and pushed through the same send gate, so it interleaves safely with the join's own reply.
    private Task SendJoinProgressAsync(BrowserJoinProgressEnvelope progress)
        => SendBytesAsync(Encoding.UTF8.GetBytes(BrowserJson.Serialize(progress)));

    // SeatNoticeHub's delivery callback. Called on the seat monitor's 250 ms loop, which must not block on a
    // socket and whose own exception handler tears the seat down — so this returns immediately and the send it
    // starts swallows everything (a closing socket is the expected failure, and teardown unregisters us anyway).
    // Chained rather than fired independently so a withdrawal can never overtake the notice it withdraws.
    private void OnSeatNotice(SeatNotice? notice)
    {
        lock (_seatNoticeLock)
        {
            _seatNoticeSends = _seatNoticeSends
                .ContinueWith(_ => SendSeatNoticeAsync(notice), CancellationToken.None,
                    TaskContinuationOptions.None, TaskScheduler.Default)
                .Unwrap();
        }
    }

    // One seat-notice frame. A null notice is the WITHDRAWAL: the same envelope with the `none` cause and no
    // detail, rather than a second type, so a client has one parse path and an older one drops both identically.
    private async Task SendSeatNoticeAsync(SeatNotice? notice)
    {
        try
        {
            await SendBytesAsync(Encoding.UTF8.GetBytes(BrowserJson.Serialize(new BrowserSeatNoticeEnvelope(
                "seat-notice",
                notice?.Cause ?? BrowserSeatNoticeCauses.None,
                notice?.Detail)))).ConfigureAwait(false);
        }
        catch
        {
            // Socket closing/closed. A diagnostic may never be the thing that fails a connection.
        }
    }

    // Re-send this connection's `session` envelope (identity + roster + run status). The server calls it when
    // the lobby roster / run status changes so the shared join screen stays live. Fan-outs are best-effort;
    // a correlated refresh must answer or invalidate the connection so its caller can reconnect.
    // `facts` is what the server's fan-out read ONCE for every connection (CouchCoopBrowserServer.ResendSessions); this
    // connection still classifies it against its own session. Null reads the roster here.
    public async Task ResendSessionAsync(SessionFacts? facts, CancellationToken cancellationToken, string? requestId = null)
    {
        var session = _session;
        if (session is null || _socket is not { State: WebSocketState.Open })
        {
            return;
        }

        try
        {
            await SendEnvelopeAsync(await _envelopeFactory.CreateSessionEnvelope(
                _viewerName,
                requestId ?? "session",
                session,
                cancellationToken: cancellationToken,
                facts: facts).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch
        {
            if (requestId is not null && _socket is { State: WebSocketState.Open } socket)
                socket.Abort();
            // Unsolicited updates tolerate transient classify failures — the next change re-sends.
        }
    }

    public async Task CloseForServerReloadAsync(string reason, CancellationToken cancellationToken)
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
        {
            return;
        }

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            await SendBytesAsync(Encoding.UTF8.GetBytes(BrowserJson.Serialize(new BrowserServerReloadEnvelope(
                "server-reload",
                "server-reload",
                reason))), deadline.Token).ConfigureAwait(false);
            await socket.CloseAsync(WebSocketCloseStatus.EndpointUnavailable, reason, deadline.Token).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                socket.Abort();
            }
            catch
            {
            }
        }
    }

    // Enqueue input for off-loop injection. Coalescing unmarked hover tails keeps routine drag motion from
    // delaying gesture edges. Start the single drain worker when it is idle.
    private async Task QueueInputAsync(BrowserInputRequestEnvelope input, CancellationToken cancellationToken)
    {
        var startPump = false;
        var access = AccessState;
        if (_isHeadlessClient ? !AllowsPresentationInput(input.PresentationEpoch)
            : !AllowsAccess(access.Generation) || !AllowsPresentationInput(input.PresentationEpoch))
        {
            await SendResultAsync(AccessDenied(input.RequestId, "input-result")).ConfigureAwait(false);
            return;
        }
        input = input with { AccessGeneration = access.Generation, WatchEpoch = Interlocked.Read(ref _watchEpoch) };
        await _inputQueue.EnqueueAsync(input, cancellationToken, SeatLatProbe.Current).ConfigureAwait(false);
        lock (_inputLock)
        {
            if (_inputPumpRunning)
            {
                return;
            }

            _inputPumpRunning = true;
            startPump = true;
        }

        if (startPump)
        {
            lock (_inputLock)
            {
                _inputPumpTask = Task.Run(DrainInputAsync, CancellationToken.None);
            }
        }
    }

    private async Task DrainInputAsync()
    {
        while (true)
        {
            BrowserInputRequestEnvelope? input;
            lock (_inputLock)
            {
                input = _inputQueue.Take();
                if (input is null)
                {
                    _inputPumpRunning = false;
                    return;
                }
            }

            try
            {
                SeatLatProbe.Current?.DrainStart(input.RequestId);
                // Game-thread injection runs off the receive loop. Discrete successes, marked hovers and
                // injection failures receive an input-result.
                if (!ConnectionInputAvailability.IsAvailable) continue;
                var inputResult = _isHeadlessClient
                    ? GameMainThread.Invoke(() => AllowsPresentationWork(input.AccessGeneration, input.WatchEpoch, input.PresentationEpoch)
                        ? _inputExecutor.Execute(input) : AccessDenied(input.RequestId, "input-result"))
                    : ExecuteWithAccess(input.AccessGeneration, input.WatchEpoch,
                        () => AllowsPresentationInput(input.PresentationEpoch) ? _inputExecutor.Execute(input)
                            : AccessDenied(input.RequestId, "input-result"), AccessDenied(input.RequestId, "input-result"));
                if (inputResult is not null)
                {
                    await SendResultAsync(inputResult).ConfigureAwait(false);
                }
            }
            catch
            {
                // Continue draining after transport failure. The lifetime check rejects retired work;
                // result delivery is best-effort during teardown.
            }
        }
    }

    private static async Task CloseBoundedAsync(
        WebSocket socket,
        WebSocketCloseStatus status,
        string description,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try { await socket.CloseOutputAsync(status, description, deadline.Token).ConfigureAwait(false); }
        catch { socket.Abort(); }
    }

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
                _sceneReady = false;
                _scenePending = false;
                _sceneCoalescer.Reset();
            }

            SyncStreamingRegistration();
            return;
        }

        lock (_sceneLock)
        {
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

            _streamPresentationEpoch = Presentation.Epoch;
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

        var presentationEpoch = ScenePresentationEpoch(generation);
        var keyframe = _getSceneObserver()?.BuildKeyframe();
        if (keyframe is not null)
        {
            await SendSceneKeyframeAsync(keyframe, generation, watchEpoch, presentationEpoch).ConfigureAwait(false);
        }

        EnableScenePump();
    }

    // Send a connect / watch:on keyframe through the quarantining serializer. A node that cannot be serialized costs
    // only itself: the rest of the tree is sent, and the node is re-queued into the (just reset) coalescer, so the
    // pump that EnableScenePump releases next resolves it again. Before this, one such node made the keyframe throw,
    // and EnableScenePump never ran, so a viewer reconnecting while it existed got no stream at all.
    private async Task SendSceneKeyframeAsync(RuntimeSceneDelta keyframe, long generation, long watchEpoch, long presentationEpoch)
    {
        var result = SceneDeltaSafeSerializer.Serialize(keyframe, presentationEpoch: presentationEpoch);
        ReportSceneSerializeFaults(result, keyframe: true);
        if (result.HasRequeue)
        {
            lock (_sceneLock)
            {
                if (_sceneStreaming && AllowsSceneWork(generation, watchEpoch) && _streamAccessGeneration == generation
                    && (!HasSelfRenderStream || presentationEpoch == Presentation.Epoch))
                {
                    _sceneCoalescer.Requeue(result.Requeue);
                    _scenePending = true;
                }
            }
        }

        if (result.Bytes is not null)
        {
            await SendBytesAsync(result.Bytes, CancellationToken.None, sceneGeneration: generation, sceneWatchEpoch: watchEpoch, sceneFull: keyframe.Full, scenePresentationEpoch: presentationEpoch).ConfigureAwait(false);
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
    private void EnableScenePump()
    {
        var startPump = false;
        lock (_sceneLock)
        {
            if (!_sceneStreaming)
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
        try
        {
            while (true)
            {
                CoalescedSceneDelta? toSend;
                lock (_sceneLock)
                {
                    generation = _streamAccessGeneration;
                    watchEpoch = _streamWatchEpoch;
                    presentationEpoch = ScenePresentationEpoch(generation);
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
                        if (!AllowsSceneWork(generation, watchEpoch) || generation != _streamAccessGeneration
                            || watchEpoch != _streamWatchEpoch
                            || HasSelfRenderStream && presentationEpoch != Presentation.Epoch) continue;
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

                await SendBytesAsync(bytes, CancellationToken.None, sceneGeneration: generation, sceneWatchEpoch: watchEpoch, sceneFull: toSend.Delta.Full, scenePresentationEpoch: presentationEpoch).ConfigureAwait(false);
                lock (_sceneLock)
                {
                    if (generation == _streamAccessGeneration && watchEpoch == _streamWatchEpoch
                        && (!HasSelfRenderStream || presentationEpoch == Presentation.Epoch))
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
                if (_sceneStreaming && AllowsSceneWork(generation, watchEpoch)
                    && generation == _streamAccessGeneration && watchEpoch == _streamWatchEpoch
                    && (!HasSelfRenderStream || presentationEpoch == Presentation.Epoch))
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

    private Task SendEnvelopeAsync(BrowserEnvelope envelope)
        => SendBytesAsync([], CancellationToken.None, sessionEnvelope: WithRenderStream(envelope));

    // Admitted self-view pages get renderer state; only negotiated, requesting pages get credentials.
    private BrowserEnvelope WithRenderStream(BrowserEnvelope envelope)
    {
        if (!string.Equals(envelope.Type, "session", StringComparison.Ordinal)) return envelope;
        if (!_isHeadlessClient) envelope = WithRenderStreamLan(envelope);
        if (!IsSelfRenderStreamPage) return envelope with { RenderStream = null, RendererState = null };
        if (_rendererSwapHost is not { } swap) return envelope with { RendererState = _fallbackRendererState };
        var status = swap.RendererStatus;
        if (_rendererPageReason is { } pageReason)
            return envelope with { RendererState = RendererState("failed", pageReason, swap.MirrorRestoreComplete) };
        var relay = swap as IHotRenderStreamRelayHost;
        var descriptor = swap.WantsRenderStream(RendererPageId)
            ? _isHeadlessClient && Environment.GetEnvironmentVariable(StreamingSeatDescriptor.DirectEnvironmentVariable) == "1"
                ? StreamingSeatDescriptor.Build(status.Snapshot, _requestOrigin,
                    Environment.GetEnvironmentVariable, StreamingSeatDescriptor.CertificateCovers)
                : relay is { SupportsRenderStreamRelay: true } && _rendererProtocol2
                    ? StreamingSeatDescriptor.BuildRelayed(status.Snapshot, relay.RenderStreamSeatRoute)
                    : null
            : null;
        if (_isHeadlessClient && descriptor is not null
            && Audio.Seat.GrcAudioCue.CredentialFor(status.Snapshot?.Token) is { } audioToken)
            descriptor = descriptor with { Audio = new(audioToken) };
        return envelope with
        {
            RenderStream = descriptor,
            RendererState = RendererState(status.State, status.Reason, swap.MirrorRestoreComplete),
        };
    }

    private BrowserRendererStateDto RendererState(string state, string? reason, bool restored)
    {
        var p = Presentation;
        return new(state, !LegacyPresentationValid ? "renderer-reconnect-required" : reason,
            restored, p.Epoch, p.Ready, p.Width, p.Height);
    }

    // On the HOST, every session carries the LAN streaming offer while a capture is configured (CAR7b): before a join
    // it decides whether the page can choose the new renderer and whether its join asks for the stream.
    private BrowserEnvelope WithRenderStreamLan(BrowserEnvelope envelope)
    {
        if (_headlessManager is not { } manager) return envelope;
        var offer = manager.RenderStreamLanOffer(_requestOrigin);
        return envelope with
        {
            RenderStreamLan = offer is { } lan ? new BrowserRenderStreamLanDto(lan.WebTransport, lan.Tls, lan.Ws,
                (_rendererSwapHost as IHotRenderStreamRelayHost)?.SupportsRenderStreamRelay == true ? true : null) : null,
            RenderStreamUnavailableReason = manager.RenderStreamUnavailableReason,
        };
    }

    private Task SendResultAsync(BrowserActionResultEnvelope envelope)
        => SendBytesAsync(Encoding.UTF8.GetBytes(BrowserJson.Serialize(envelope)));

    private Task SendBytesAsync(byte[] bytes)
        => SendBytesAsync(bytes, CancellationToken.None);

    private async Task SendBytesAsync(byte[] bytes, CancellationToken cancellationToken,
        long? sceneGeneration = null, long? sceneWatchEpoch = null, BrowserEnvelope? sessionEnvelope = null, bool accessUpdate = false, bool sceneFull = false,
        long? scenePresentationEpoch = null)
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
        {
            return;
        }

        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (sceneGeneration is { } generation
                && (!WantsSceneStream || generation != _streamAccessGeneration || sceneWatchEpoch != _streamWatchEpoch
                    || !AllowsSceneWork(generation, sceneWatchEpoch ?? -1)
                    || HasSelfRenderStream && scenePresentationEpoch is { } epoch && epoch != Presentation.Epoch)) return;
            if (sessionEnvelope is not null || accessUpdate)
            {
                var state = AccessState;
                var access = new BrowserHostAccess(state.Allowed, state.Reason, state.Generation, state.SceneResetGeneration);
                bytes = sessionEnvelope is not null
                    ? Encoding.UTF8.GetBytes(BrowserJson.Serialize(WithRenderStream(sessionEnvelope) with { HostAccess = access }))
                    : Encoding.UTF8.GetBytes(BrowserJson.Serialize(new BrowserHostAccessEnvelope("host-access", access)));
            }
            if (socket.State == WebSocketState.Open)
            {
                const int fragmentBytes = 64 * 1024;
                if (bytes.Length == 0)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    deadline.CancelAfter(HttpResponseWriter.NetworkWriteTimeout);
                    await socket.SendAsync(bytes, WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, deadline.Token).ConfigureAwait(false);
                }
                else
                {
                    for (var offset = 0; offset < bytes.Length; offset += fragmentBytes)
                    {
                        var count = Math.Min(fragmentBytes, bytes.Length - offset);
                        var flags = offset + count == bytes.Length
                            ? WebSocketMessageFlags.EndOfMessage
                            : WebSocketMessageFlags.None;
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        deadline.CancelAfter(HttpResponseWriter.NetworkWriteTimeout);
                        await socket.SendAsync(bytes.AsMemory(offset, count), WebSocketMessageType.Text, flags, deadline.Token).ConfigureAwait(false);
                    }
                }
            }
            if (sceneFull && sceneGeneration is { } fullGeneration && AllowsSceneWork(fullGeneration, sceneWatchEpoch ?? -1)
                && (scenePresentationEpoch is null || scenePresentationEpoch == Presentation.Epoch))
                Interlocked.Exchange(ref _fullPresentationEpoch, scenePresentationEpoch ?? ScenePresentationEpoch(fullGeneration));
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private static Task WriteHandshakeAsync(Stream stream, string key, CancellationToken cancellationToken)
    {
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(
            key.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        return HttpResponseWriter.WriteRawAsync(
            stream,
            101,
            "Switching Protocols",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Upgrade"] = "websocket",
                ["Connection"] = "Upgrade",
                ["Sec-WebSocket-Accept"] = accept
            },
            cancellationToken: cancellationToken);
    }
}
