using CouchCoop.Mod.Diagnostics;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using CouchCoop.MirrorProtocol.Envelopes;
using Spirectl.Sts2.Core.SceneInspection;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopWebSocketConnection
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
    private sealed record QueuedGameplayAction(BrowserActionRequestEnvelope Request, long Generation, long InputEpoch,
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
    private long _fullPresentationEpoch = -1;
    private long _fullPresentationRevision = -1;
    private bool HasSelfRenderStream => _isHeadlessClient
        || _rendererSwapHost is IHotSelfRenderStreamHost { SupportsSelfRenderStream: true };
    private bool IsSelfRenderStreamPage => _isHeadlessClient
        || HasSelfRenderStream && _watchRequested && AccessState.Allowed;
    private bool _presentationClaimed;
    private bool? _presentationWatching;
    private bool _seatInputRoute;
    // A streamed seat can keep accepting input after the mirror watch ends.
    private long _seatInputEpoch;
    private long _streamPresentationEpoch = -1;
    private long _streamPresentationRevision = -1;
    private IHotPresentationHost? PresentationHost => _rendererSwapHost as IHotPresentationHost;
    private (long Epoch, bool Ready, int Width, int Height, long Revision) Presentation
        => PresentationHost?.PresentationStatusWithRevision ?? (0, true, 1920, 1080, _rendererSwapHost?.PresentationRevision ?? 0);
    private long _lastRejectedPresentationRevision = -1;
    private long _pointerPresentationRevision;
    private string RendererPageId => _presentationPageId ?? _id.ToString("N");
    // A refused renderer fences this page from input, scenes and capture until it changes renderer or reloads.
    private bool RendererUpdateRequired => _rendererPageReason is not null;
    private const string RendererUpdateRequiredReason = "renderer-update-required";
    private int _rendererUpdateReloadSent;
    private bool AllowsPresentationInput(long? epoch, long? revision = null)
    {
        if (!GenerationAcceptsInput) return false;
        var hasPresentation = HasSelfRenderStream;
        if (!hasPresentation && revision is null) return true;
        var p = Presentation;
        if (revision is { } displayedRevision && displayedRevision != p.Revision)
        {
            var last = Interlocked.Read(ref _lastRejectedPresentationRevision);
            if (p.Revision > last && Interlocked.CompareExchange(ref _lastRejectedPresentationRevision, p.Revision, last) == last)
                CouchCoopLog.Stderr($"input dropped for presentation revision {displayedRevision}; current revision is {p.Revision}");
            return false;
        }
        if (!hasPresentation) return p.Ready;
        if (!IsSelfRenderStreamPage) return false;
        // Input names the presentation epoch it was aimed at; input without one is never admitted.
        if (_closing || !p.Ready || RendererUpdateRequired || epoch is not { } displayed || displayed != p.Epoch) return false;
        if (PresentationHost is { } host && !host.IsPresentationPageOwner(RendererPageId, _id.ToString("N"))) return false;
        if (_rendererSwapHost?.WantsRenderStream(RendererPageId) == true)
            return _rendererSwapHost.RendererStatus.Snapshot is not null;
        return p.Width == 1920 && p.Height == 1080 && _watchRequested
            && Interlocked.Read(ref _fullPresentationEpoch) == p.Epoch
            && Interlocked.Read(ref _fullPresentationRevision) == p.Revision;
    }

    private bool AllowsPresentationWork(long generation, long inputEpoch, long? epoch, long? revision = null)
        => generation == Presentation.Epoch && inputEpoch == Interlocked.Read(ref _seatInputEpoch)
            && AllowsPresentationInput(epoch, revision);
    private BrowserRendererStateDto _fallbackRendererState = new("mirror");
    private readonly IHostBrowserAccess? _hostAccess;
    private volatile bool _watchRequested;
    private bool _mirrorRestoreBlocked;
    private bool _watchCounted;
    private long _watchEpoch;
    private long _streamWatchEpoch = -1;
    private readonly Action<bool>? _onHostWatchChanged;
    // This legacy socket shows a view: its client handles touch itself.
    private readonly HostTouchViewer _touchViewer;
    private readonly SemaphoreSlim _accessTransitionGate = new(1, 1);
    private long _streamAccessGeneration = -1;
    private volatile bool _accessReady;
    private volatile bool _closing;
    private Func<bool> _generationActive = static () => true;
    private Func<bool> _generationServing = static () => true;
    private Action<HostBrowserAccessState>? _cancelFixtureAccessInput;
    private bool GenerationAcceptsInput => _generationActive() && _generationServing();
    private static readonly HostBrowserAccessState UnavailableAccess = new(false, "unavailable", 0);
    private HostBrowserAccessState AccessState => _isHeadlessClient
        ? new(true, "allowed", Presentation.Epoch) : _hostAccess?.State ?? UnavailableAccess;
    private long HostInputGeneration => _hostAccess?.InputGeneration ?? 0;
    private bool AllowsAccess(long generation) => GenerationAcceptsInput && (_isHeadlessClient
        ? !_closing && Presentation is { Ready: true, Width: 1920, Height: 1080 } p && p.Epoch == generation && !RendererUpdateRequired
        : (!_closing && _watchRequested && _hostAccess?.IsAllowed(generation) == true));
    private bool AllowsWork(long generation, long watchEpoch)
        => watchEpoch == Interlocked.Read(ref _watchEpoch) && AllowsAccess(generation);
    private bool AllowsSceneWork(long generation, long watchEpoch)
        => AllowsWork(generation, watchEpoch) && !MirrorRestorePending && !SuppressHostMirrorScene
            && MatchesScenePresentation();
    private bool MatchesScenePresentation()
    {
        if (!HasSelfRenderStream) return true;
        var presentation = Presentation;
        return _streamPresentationEpoch == presentation.Epoch && _streamPresentationRevision == presentation.Revision;
    }

    private bool AllowsSceneFrame(long generation, long watchEpoch, long presentationEpoch, long presentationRevision)
        => generation == _streamAccessGeneration && watchEpoch == _streamWatchEpoch
            && presentationEpoch == _streamPresentationEpoch && presentationRevision == _streamPresentationRevision
            && WantsSceneStream;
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
        _touchViewer = new(() => !_closing && (_watchCounted || _isHeadlessClient && _seatInputRoute) && AccessState.Allowed);
        _rendererSwapHost = rendererSwapHost;
        _pointerPresentationRevision = Presentation.Revision;
        _onHostWatchChanged = onHostWatchChanged;
        _watchRequested = sceneStreaming;
        _wantsStaticBg = wantsStaticBg;
        _isSecure = isSecure;
        _prepareDirectIpSeat = prepareDirectIpSeat;
        _arrivals = arrivals ?? throw new ArgumentNullException(nameof(arrivals));
        _onSceneAck = onSceneAck;
        _actionExecutor = new BrowserActionExecutor(envelopeFactory.RuntimeHost);
        _inputExecutor = new BrowserInputExecutor(envelopeFactory.RuntimeHost, _id.ToString("N"), () => GenerationAcceptsInput);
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
    internal bool IsSessionViewer => _layered;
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
        IHotRendererSwapHost? rendererSwapHost = null,
        Func<SessionWebTransportMode>? offeredWebTransport = null,
        Func<string, int, IPAddress, (int Port, IDisposable? Entry)?>? forwardWebTransport = null,
        IPAddress? remoteAddress = null,
        Func<bool>? generationActive = null,
        Func<bool>? generationServing = null,
        Action<HostBrowserAccessState>? cancelFixtureAccessInput = null)
    {
        if (request.Path == SessionWire.Control)
        {
            var connection = new CouchCoopWebSocketConnection(envelopeFactory, connections, getSceneObserver,
                onConnectionOpened, onConnectionClosed, onSceneStreamingChanged, onStaticBgChanged, headlessManager,
                isHeadlessClient, false, false, isSecure, arrivals ?? ConnectionArrivalLog.Shared, onSceneAck,
                hostAccess, prepareDirectIpSeat, onHostWatchChanged, rendererSwapHost)
            {
                _layered = true,
                _offeredWebTransport = offeredWebTransport,
                _forwardWebTransport = forwardWebTransport,
                _remoteAddress = remoteAddress ?? IPAddress.None,
                _generationActive = generationActive ?? (static () => true),
                _generationServing = generationServing ?? (static () => true),
                _cancelFixtureAccessInput = cancelFixtureAccessInput,
            };
            await connection.AcceptCoreAsync(stream, request, cancellationToken).ConfigureAwait(false);
            return;
        }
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
            {
                _generationActive = generationActive ?? (static () => true),
                _generationServing = generationServing ?? (static () => true),
                _cancelFixtureAccessInput = cancelFixtureAccessInput,
            }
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
        if (!_layered && !string.Equals(request.Path, "/ws", StringComparison.Ordinal))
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
            ConnectionRegistry.Shared.ConnectedFromUserAgent(session.Id, request.Header("User-Agent"), _arrivals);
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
        if (_layered) _presentationPageId = SessionRenderer.PagePrefix + _id.ToString("N");
        else SyncPresentationPage();
        _connections[_id] = this;
        // A publication can reach us as soon as the connection is registered.
        var previousRevision = Interlocked.Read(ref _pointerPresentationRevision);
        Interlocked.CompareExchange(ref _pointerPresentationRevision, Presentation.Revision, previousRevision);
        try
        {
            _onConnectionOpened();
            if (_layered)
            {
                await RunSessionAsync(socket, session, cancellationToken).ConfigureAwait(false);
                return;
            }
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
            SyncHandTargets();
            Volatile.Write(ref _streamStaticBgSource, null);
            SetWatchRequested(false);
            if (!_layered) EndLegacyInput();
            _touchViewer.Dispose();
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
                if (_layered) _headlessManager.EndSessionClaim(session.Id);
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

    private static BrowserActionResultEnvelope AccessDenied(string? requestId, string type)
        => new(type, requestId ?? "", "host-access-denied",
            "Host access is temporarily unavailable. Check couch play and the current screen at the game machine.");

    private T ExecuteWithAccess<T>(long generation, long watchEpoch, Func<T> action, T denied, long? inputGeneration = null)
    {
        // Saved seat settings are independent of presentation readiness and host privacy.
        if (_isHeadlessClient) return GameMainThread.Invoke(() => GenerationAcceptsInput ? action() : denied);
        if (!Current()) return denied;
        // Recheck immediately before execution on the game thread.
        return GameMainThread.Invoke(() => Current() ? action() : denied);

        bool Current() => AllowsWork(generation, watchEpoch)
            && (inputGeneration is null || inputGeneration == HostInputGeneration);
    }

    private async Task QueueGameplayActionAsync(BrowserActionRequestEnvelope action, CancellationToken cancellationToken)
    {
        var generation = AccessState.Generation;
        var inputEpoch = Interlocked.Read(ref _seatInputEpoch);
        if (!AllowsPresentationWork(generation, inputEpoch, action.PresentationEpoch))
        {
            if (IsOldClientEpochlessRequest(action.PresentationEpoch))
            {
                await ReloadForRendererUpdateAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            await SendResultAsync(AccessDenied(action.RequestId, "action-result")).ConfigureAwait(false);
            return;
        }
        await _actionQueue.Writer.WriteAsync(new(action, generation, inputEpoch, cancellationToken), cancellationToken).ConfigureAwait(false);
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
                var result = GameMainThread.Invoke(() => AllowsPresentationWork(queued.Generation, queued.InputEpoch, action.PresentationEpoch)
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

    private bool RequestPageRenderer(bool stream, double? aspect)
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
        var accepted = true;
        // The shared host can swap generations between receipt and execution. Seat presentation updates
        // also retire input on the game thread. Other standalone hosts own their dispatch.
        if (!(_rendererSwapHost is HotReloadableBrowserServerHost
            || (_isHeadlessClient && !_layered && _presentationClaimed && PresentationHost is not null)
            ? GameMainThread.Invoke(UpdateRenderer) : UpdateRenderer())) return false;
        if (!stream) SyncHandTargets();
        _onStaticBgChanged?.Invoke(_wantsStaticBg);
        return accepted;

        bool UpdateRenderer()
        {
            if (!GenerationAcceptsInput) return false;
            if (_rendererProtocol2) _rendererPageReason = null;
            if (PresentationHost is { } presentation)
                presentation.UpdatePresentationPage(RendererPageId, _id.ToString("N"), _watchRequested, stream, aspect);
            else _rendererSwapHost?.RequestRenderer(RendererPageId, stream, aspect);
            accepted = !stream || _layered || _rendererSwapHost is not ISessionRenderer
                || _rendererSwapHost.WantsRenderStream(RendererPageId);
            if (!accepted) _rendererPageReason = EffectsRefusal;
            RefreshSeatInputRoute();
            return true;
        }
    }

    private void SyncPresentationPage()
    {
        if (_layered || !HasSelfRenderStream || _closing || !GenerationAcceptsInput) return;
        if (IsSelfRenderStreamPage
            ? _presentationClaimed && _presentationWatching == _watchRequested
            : !_presentationClaimed) return;
        GameMainThread.Invoke(() =>
        {
            if (_closing || !GenerationAcceptsInput) return false;
            if (!IsSelfRenderStreamPage)
            {
                if (_presentationClaimed) EndLegacyInput();
                return true;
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
            RefreshSeatInputRoute();
            return true;
        });
    }

    // On the game thread. A seat can draw its stream without a mirror watch. Retire input only
    // when both routes are gone, including a renderer change on an already unwatched page.
    private void RefreshSeatInputRoute()
    {
        if (!_isHeadlessClient || _layered || !_presentationClaimed || !GenerationAcceptsInput) return;
        var hasRoute = !RendererUpdateRequired
            && (PresentationHost is not { } host || host.IsPresentationPageOwner(RendererPageId, _id.ToString("N")))
            && (_presentationWatching == true || _rendererSwapHost?.WantsRenderStream(RendererPageId) == true);
        var lostRoute = _seatInputRoute && !hasRoute;
        _seatInputRoute = hasRoute;
        _touchViewer.Sync();
        if (!lostRoute) return;
        Interlocked.Increment(ref _seatInputEpoch);
        _inputExecutor.ResetPointerBinding();
        ReleaseInput();
    }

    private void SetWatchRequested(bool requested)
    {
        lock (_sceneLock)
        {
            if (_watchRequested != requested || _watchCounted != requested)
            {
                // Fence work immediately, before starting/stopping demand or waiting on a send.
                Interlocked.Increment(ref _watchEpoch);
                ResetDeliveredScene();
                _watchRequested = requested;
            }
        }
        if (requested) SyncPresentationPage();
        if (_watchCounted != requested)
        {
            _watchCounted = requested;
            if (requested)
            {
                if (_hostAccess is not null) _hostAccess.Changed += OnHostAccessChanged;
                _onHostWatchChanged?.Invoke(true);
            }
            else
            {
                if (_hostAccess is not null) _hostAccess.Changed -= OnHostAccessChanged;
                // The last host watcher stops the monitor, which already cancels all input.
                _onHostWatchChanged?.Invoke(false);
                if (!_isHeadlessClient) EndLegacyInput();
            }
            _touchViewer.Sync();
        }
        if (!requested)
        {
            SyncPresentationPage();
            SyncHandTargets();
        }
    }

    private void EndLegacyInput()
    {
        if (!_generationActive() && (!_presentationClaimed || PresentationHost is { } host
            && !host.IsPresentationPageOwner(RendererPageId, _id.ToString("N")))) return;
        try
        {
            GameMainThread.Invoke(() =>
            {
                ReleaseInput();
                if (_presentationClaimed)
                {
                    _presentationClaimed = false;
                    _presentationWatching = null;
                    _seatInputRoute = false;
                    _touchViewer.Sync();
                    if (PresentationHost is { } presentation) presentation.ReleasePresentationPage(RendererPageId, _id.ToString("N"));
                    else _rendererSwapHost?.ReleaseRenderer(RendererPageId);
                }
                return true;
            });
        }
        catch (Exception exception) { MessageDiagnostics.Write("input-cancel-failed", $"page release failed: {exception.GetType().Name}"); }
    }

    private void ReleaseInput()
    {
        if (!_generationActive()) return;
        try
        {
            GameMainThread.Invoke(() =>
            {
                if (_generationActive()) _envelopeFactory.RuntimeHost.ReleaseInput(_id.ToString("N"));
                return true;
            });
        }
        catch (Exception exception) { MessageDiagnostics.Write("input-cancel-failed", $"input cancellation failed: {exception.GetType().Name}"); }
    }

    private void OnHostAccessChanged(HostBrowserAccessState state)
    {
        // The authoritative state has already changed synchronously. Do no scene/game reads in this callback.
        _touchViewer.Sync();
        if (_handTargets is not null) SyncHandTargets();
        if (_accessReady && _watchRequested && !_closing)
        {
            if (!state.Allowed && _hostAccess is not HostBrowserAccessMonitor)
                _cancelFixtureAccessInput?.Invoke(state);
            _ = Task.Run(() => RefreshHostAccessAsync(granted: state.Allowed));
        }
    }

    internal void OnRendererChanged()
    {
        // Publication runs on the game thread, where the input executor owns its placement.
        var revision = Presentation.Revision;
        if (Interlocked.Exchange(ref _pointerPresentationRevision, revision) != revision)
            _inputExecutor.ResetPointerBinding();
        RefreshSeatInputRoute();
        // Only published facts here; session and observer work runs outside the capture callback.
        if (_accessReady && !_closing) _ = Task.Run(() => RefreshHostAccessAsync(rendererChanged: true));
    }

    private bool MirrorRestorePending => HasSelfRenderStream && (RendererUpdateRequired || (PresentationHost is not null
        ? Presentation is not { Ready: true, Width: 1920, Height: 1080 }
        : _rendererSwapHost is { MirrorRestoreComplete: false } swap && swap.RendererStatus.State is "mirror" or "failed"));

    private async Task RefreshHostAccessAsync(bool rendererChanged = false, bool granted = false)
    {
        await _accessTransitionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_closing) return;
            var state = AccessState;
            SyncPresentationPage();
            if (_handTargets is not null) SyncHandTargets();
            var watchEpoch = Interlocked.Read(ref _watchEpoch);
            // Even a revoke/reopen that completed before this worker ran invalidates the old retained scene.
            if (MirrorRestorePending || SuppressHostMirrorScene || !state.Allowed || _streamAccessGeneration != state.Generation || _streamWatchEpoch != watchEpoch
                || !MatchesScenePresentation() || !_watchRequested)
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
        => _layered ? SendSessionAsync(new { type = "progress", viewGeneration = _generation, text = _sessionLanguage.Text("progress_" + progress.Stage.Replace('-', '_')) }, _sessionToken)
            : SendBytesAsync(Encoding.UTF8.GetBytes(BrowserJson.Serialize(progress)));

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
        if (_layered || session is null || _socket is not { State: WebSocketState.Open })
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

    // An input or gameplay action with no presentation epoch, on a self-render-stream page whose socket never declared
    // renderer protocol 2, comes from a tab older than the protocol: it can never be admitted, so the tab is reloaded.
    // A protocol-2 socket's epoch-less or stale request stays a plain refusal.
    private bool IsOldClientEpochlessRequest(long? epoch)
        => epoch is null && !_rendererProtocol2 && IsSelfRenderStreamPage;

    // Fence a page that cannot speak renderer protocol 2: no scene, no capture demand, a failed renderer state with
    // the update reason, then the `server-reload` envelope (an old client reloads on it) and a close. Once per socket.
    private async Task ReloadForRendererUpdateAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _rendererUpdateReloadSent, 1) != 0) return;
        _rendererPageReason = RendererUpdateRequiredReason;
        await SetSceneStreamingAsync(false, AccessState.Generation, Interlocked.Read(ref _watchEpoch)).ConfigureAwait(false);
        RequestPageRenderer(false, null);
        await ResendSessionAsync(null, cancellationToken).ConfigureAwait(false);
        await CloseForServerReloadAsync(RendererUpdateRequiredReason, cancellationToken).ConfigureAwait(false);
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
        var inputGeneration = _isHeadlessClient ? Interlocked.Read(ref _seatInputEpoch) : HostInputGeneration;
        var watchEpoch = Interlocked.Read(ref _watchEpoch);
        var access = AccessState;
        // Legacy input can omit the revision. Fence it at the revision that admitted it to the queue.
        if (input.PresentationRevision is null && HasSelfRenderStream)
            input = input with { PresentationRevision = Presentation.Revision };
        if ((!_isHeadlessClient && !AllowsAccess(access.Generation))
            || !AllowsPresentationInput(input.PresentationEpoch, input.PresentationRevision))
        {
            if (IsOldClientEpochlessRequest(input.PresentationEpoch))
            {
                await ReloadForRendererUpdateAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            await SendResultAsync(AccessDenied(input.RequestId, "input-result")).ConfigureAwait(false);
            return;
        }
        input = input with { AccessGeneration = access.Generation, InputGeneration = inputGeneration,
            WatchEpoch = watchEpoch };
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
                    ? GameMainThread.Invoke(() => AllowsPresentationWork(input.AccessGeneration, input.InputGeneration, input.PresentationEpoch, input.PresentationRevision)
                        ? _inputExecutor.Execute(input) : AccessDenied(input.RequestId, "input-result"))
                    : ExecuteWithAccess(input.AccessGeneration, input.WatchEpoch,
                        () => AllowsPresentationInput(input.PresentationEpoch, input.PresentationRevision) ? _inputExecutor.Execute(input)
                            : AccessDenied(input.RequestId, "input-result"), AccessDenied(input.RequestId, "input-result"),
                        input.InputGeneration);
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
