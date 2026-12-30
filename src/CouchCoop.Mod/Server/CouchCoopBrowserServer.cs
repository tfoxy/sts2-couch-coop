using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Diagnostics;
using CouchCoop.Mod.Audio;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using CouchCoop.MirrorProtocol.Assets;
using CouchCoop.MirrorProtocol.SceneModel;
using Spirectl.Sts2.Core.SceneInspection;
using Spirectl.Sts2.Embedding;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer(
    StaticSpaFileProvider staticFiles,
    ICouchCoopAssetHttpAdapter assets,
    BrowserStateEnvelopeFactory? envelopeFactory = null,
    IPAddress? bindAddress = null,
    int preferredPort = 13337,
    string? resourceCacheRoot = null,
    HeadlessClientManager? headlessManager = null,
    bool? isHeadlessClient = null,
    Action<string>? log = null,
    NetworkAdmissionLimiter? admission = null,
    ConnectionArrivalLog? arrivals = null,
    BrowserLifecycleDiagnostics? lifecycleDiagnostics = null,
    string? lifecycleSocketRole = null,
    Action? onSceneAck = null,
    Func<Action, IDisposable?>? subscribeScreenUpdated = null,
    Action<int, long>? onBrowserDemandChanged = null,
    Action<int, long>? onSceneStreamingDemandChanged = null,
    Func<Action<RosterFacts?>, IDisposable?>? subscribeRoster = null,
    AudioService? injectedAudioService = null,
    Action? requestSecureOrigin = null,
    IHostBrowserAccess? hostBrowserAccess = null,
    IHotRendererSwapHost? rendererSwapHost = null,
    Func<HeadlessClientManager?>? headlessManagerFactory = null,
    string? clientPackRoot = null) : IAsyncDisposable
{
    /// <summary>Harness-only synthetic seat port injected into the control document; null in product hosting.</summary>
    public int? SyntheticSeatPort { get; set; }
    private readonly IPAddress _bindAddress = bindAddress ?? IPAddress.Loopback;
    private readonly ClientPackRoute _clientPack = new(
        clientPackRoot ?? Path.Combine(staticFiles.RootDirectory, "..", ClientPackRoute.DirectoryName),
        clientPackRoot is null ? staticFiles.DeployedRootDirectory : null);
    private readonly Action<string> _log = log ?? CouchCoopLog.Stderr;
    private readonly RateLimitedDiagnosticLog _networkDiagnostics = new(log ?? CouchCoopLog.Stderr);
    // Pre-WebSocket arrivals. The PROCESS-owned log by default (a seat is its own process and keeps its own),
    // injectable so a test server records into an instance of its own rather than into the shared one.
    private readonly ConnectionArrivalLog _arrivals = arrivals ?? ConnectionArrivalLog.Shared;
    private readonly BrowserLifecycleDiagnostics? _lifecycleDiagnostics = lifecycleDiagnostics;
    private readonly string? _lifecycleSocketRole = lifecycleSocketRole is "host" or "seat"
        ? lifecycleSocketRole
        : null;
    private readonly Action? _onSceneAck = onSceneAck;
    private readonly Action<int, long>? _onBrowserDemandChanged = onBrowserDemandChanged;
    private readonly Action? _requestSecureOrigin = requestSecureOrigin;
    private readonly Action<int, long> _onSceneStreamingDemandChanged =
        onSceneStreamingDemandChanged ?? StreamingViewerDemandState.CreateStreamingDemandReporter();
    private readonly bool _isHeadlessClient = isHeadlessClient ?? CouchCoopMod.IsHeadlessClient;
    private readonly Lazy<IHostBrowserAccess> _hostBrowserAccess = new(() => hostBrowserAccess
        ?? CreateHostAccessMonitor(envelopeFactory, rendererSwapHost));
    private static HostBrowserAccessMonitor CreateHostAccessMonitor(BrowserStateEnvelopeFactory? factory,
        IHotRendererSwapHost? renderer)
    {
        // Capture the generation at subscription time, not on the game thread of a later cancellation.
        var current = (renderer as HotReloadableBrowserServerHost)?.CaptureGenerationGuard();
        return new HostBrowserAccessMonitor(() =>
        {
            if (current?.Invoke() == false) return;
            GameMainThread.Invoke(() =>
            {
                if (current?.Invoke() != false) factory?.RuntimeHost.CancelInjectedInput();
                return true;
            });
        });
    }
    private readonly object _accessDemandGate = new();
    private int _requestedHostWatchCount;
    private IHostBrowserAccess? HostBrowserAccess => _isHeadlessClient ? null : _hostBrowserAccess.Value;
    private readonly bool _ownsHeadlessManager = headlessManager is null;
    private readonly BrowserSessionRegistry _sessionRegistry = new();
    private readonly ConcurrentDictionary<Guid, CouchCoopWebSocketConnection> _connections = new();
    private readonly NetworkAdmissionLimiter _admission = admission ?? new NetworkAdmissionLimiter(
        () => envelopeFactory is null ? null : new CouchCoopLobbyParticipation(envelopeFactory.RuntimeHost).MaxLobbyPlayers());
    private readonly AudioTmpSfxRoute _audioTmpSfxRoute = new(new GodotAudioTmpSfxSource());
    private readonly object _audioGate = new();
    private AudioService? _audioService = injectedAudioService;
    private bool _audioUnavailable;

    private AudioService? AudioService()
    {
        if (_isHeadlessClient || Environment.GetEnvironmentVariable("COUCHCOOP_AUDIO") == "off") return null;
        lock (_audioGate)
        {
            if (_audioService is not null) return _audioService;
            if (_audioUnavailable) return null;
            string? executable = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
            if (executable is null) { _audioUnavailable = true; return null; }
            string package = Path.Combine(Path.GetDirectoryName(executable)!, "SlayTheSpire2.pck");
            if (!File.Exists(package)) { _audioUnavailable = true; return null; }
            try { return _audioService = new AudioService(package); }
            catch (Exception error)
            {
                _audioUnavailable = true;
                _log($"audio-unavailable {error.GetType().Name}");
                return null;
            }
        }
    }
    private readonly object _observerGate = new();
    // The roster observer's subscription, held while a viewer is parked on the join picker (RefreshObserversLocked).
    // `subscribeRoster` is the test seam; production reads the game through CouchCoopRosterObserver.
    private readonly Func<Action<RosterFacts?>, IDisposable?> _subscribeRoster =
        subscribeRoster ?? (handler => CouchCoopRosterObserver.Subscribe(handler));
    private IDisposable? _rosterSubscription;
    private CouchCoopSceneObserver? _sceneObserver;
    private long _sceneAccessGeneration = -1;
    private long _scenePresentationEpoch = -1;
    private bool HasSelfRenderStream => _isHeadlessClient
        || rendererSwapHost is IHotSelfRenderStreamHost { SupportsSelfRenderStream: true };
    // Encounter-load geoclip prerender (OFF by default — COUCHCOOP_PRERENDER_ENCOUNTER_GEOCLIPS=1). Its lifetime is
    // deliberately the scene observer's: it reads the observer's retained keyframe for its roster, and the observer
    // exists only while a mirror client is STREAMING, which is also the only condition under which anything would
    // ever ask for a geoclip.
    private CouchCoopEncounterGeoclipPrerender? _encounterGeoclips;
    // The hint collector for the MIRROR path: the hint hub fans out to every subscriber, so the mirror keeps its
    // own buffer, drained (destructively) by BroadcastSceneDelta.
    private CouchCoopAnimationHintCollector? _mirrorHintCollector;
    private int _mirrorConnectionCount;
    private long _browserDemandGeneration;
    // Stream gate: how many of the mirror connections above currently WANT the scene stream. The scene
    // observer (the producer's whole-tree walk — by far the most expensive thing this host does) is driven by
    // THIS number, not by _mirrorConnectionCount: while every viewer sits on the join picker the walk stops
    // entirely. The remainder (_mirrorConnectionCount - _streamingMirrorConnectionCount) is the GATED count,
    // which conversely keeps the (much cheaper) roster observer alive — see RefreshObserversLocked.
    private int _streamingMirrorConnectionCount;
    private long _sceneStreamingDemandGeneration;
    // A dispatched old-generation WS can reach stream registration after StopGenerationAsync snapshots its
    // connections. Never let that late registration revive this generation's process-wide visual-scan demand.
    // StartAsync clears this only for a standalone server explicitly started again; the shipped hot-reload
    // generation does not call StartAsync.
    private volatile bool _generationStopped;
    // Stage-B walk skip: how many STREAMING mirror connections still NEED the live combat bg subtree (their
    // staticBg declaration is off). Recomputed from the live
    // connection set in RefreshObserversLocked (no balanced bookkeeping: connect/disconnect/gate-flip all funnel
    // through it, and a staticBg settings flip funnels through OnConnectionStaticBgChanged). Guarded by
    // _observerGate like the counts above.
    private int _bgStreamNeededCount;
    // The last desired-skip value handed to the tracker, so the (deferred, main-thread) stamp work is scheduled on
    // real transitions only. Guarded by _observerGate.
    private bool _bgSkipDesired;
    // How many GATED connections (not streaming) declare the static background — in practice the host socket a
    // seat viewer keeps open after joining a headless seat (it streams nothing, but the still it shows is the
    // HOST's publish, delivered on this socket's `session` re-sends). Recomputed from the live connection set in
    // RefreshBgSkipLocked alongside the needed count. Feeds the warm gate and the screen-event probe; NEVER the
    // skip unanimity (a gated viewer receives no scene bytes, so it has no vote on what the walk streams).
    // Guarded by _observerGate.
    private int _gatedStaticBgViewerCount;
    // Stream demand includes the gated host coordination socket; only actual stream pages vote to hide.
    private int _streamStaticBgViewerCount;
    private int _streamStaticBgPageCount;
    // The HOST's subscription to the game's "the screen on top may have changed" event, held while anybody shows a
    // still (RefreshScreenProbeLocked). Its handler only asks the tracker for a probe, which is what keeps the
    // host's publish — the one every seat viewer displays — live while no host socket streams. `_screenProbeArmed`
    // records that we WANT it (the seam may return null — the event unavailable — and must not be retried on every
    // refresh). Both guarded by _observerGate.
    private readonly Func<Action, IDisposable?> _subscribeScreenUpdated =
        subscribeScreenUpdated ?? SubscribeGameScreenUpdated;
    private IDisposable? _screenProbeSubscription;
    private bool _screenProbeArmed;
    private TcpListener? _listener;
    // Non-null on the host (slot 1); null on headless client instances (they only serve one
    // browser player and never spawn further headless instances). The eviction callback lets a reconnect
    // respawn force-disconnect a stale ENet peer still holding its netId (so the same-netId rejoin isn't
    // rejected as an IdCollision); routed through the host's CouchCoopLobbyParticipation.DisconnectClient.
    private readonly HeadlessClientManager? _headlessManager = headlessManager ?? (headlessManagerFactory is not null
        ? headlessManagerFactory()
        : CreateHeadlessManager(envelopeFactory, isHeadlessClient ?? CouchCoopMod.IsHeadlessClient));
    // ONE per host, shared by every per-connection envelope factory: it holds the grace-window bookkeeping that
    // decides whether a live-but-disconnected seat is still cold-starting or is a zombie, which a per-connection
    // instance would reset on every reconnect. Built on FIRST USE (the reap needs a lobby participation object,
    // which needs the envelope factory's runtime host, so it cannot be a field initializer).
    //
    // IT USED TO BE BUILT IN StartAsync, WHICH THE SHIPPED PATH NEVER CALLS. HotReloadableBrowserServerHost owns
    // the TCP listener and hands each accepted socket straight to a generation's HandleClientAsync, so on a real
    // host this field stayed null for the process's whole life: every connection got a null directory, which is
    // the documented "no opinion" degradation — EVERY seat reports ready and RefuseJoin never refuses. The seat
    // status was therefore inert in production while the standalone server and the unit tests (both of which do
    // call StartAsync) exercised it correctly. Building it where it is USED is what makes the two agree.
    private MirrorSeatDirectory? _mirrorSeats;
    private readonly object _mirrorSeatsGate = new();
    private CancellationTokenSource? _stop;
    private Task? _acceptLoop;
    private CouchCoopSpineClipProvider? _spineClips;
    // The managed geoclip cache (the /geoclips/ route's SECOND root) and its on-demand producer, both built on
    // first use like _spineClips. Constructing the store touches no filesystem — it only resolves a path.
    private CouchCoopGeoclipStore? _geoclipStore;
    private CouchCoopGeoclipProvider? _geoclips;

    // Static-background image producer for the /bg/ route (lazily built like _spineClips).
    private CouchCoopStaticBackgroundProvider? _staticBackgrounds;
    // Static-background tracker: Stage-A probe/publish half (fed screen changes off the scene stream, publishes
    // the current combat bg descriptor, re-sends sessions when it changes) + Stage-B stamping half (deferred
    // main-thread walk-skip stamping driven by the unanimity aggregate). Built lazily because the resend callback
    // needs `this`; several creation paths race (the scene-observer thread via BroadcastSceneDelta, and whichever
    // thread runs RefreshBgSkipLocked's first real transition or arms the screen-event probe), so creation is
    // CAS-guarded — see StaticBgTracker.
    private CouchCoopStaticBackgroundTracker? _staticBgTracker;

    // Track F2a: content-addressed ASTC transcode cache for the /res?fmt=astc variant (lazily built like the two
    // above). Null-safe: when no transcode root resolves the route just serves the original bytes.
    private AstcTranscodeCache? _astcCache;

    public Uri? BaseUri { get; private set; }
    public bool IsRunning => _listener is not null && BaseUri is not null;

    // Optional TLS on the same TCP listener; inactive until a caller supplies a certificate.
    private readonly SecureBrowserListener _secureListener = new(log);

    /// <summary>The shared browser port when TLS is ready, or <c>0</c> otherwise.</summary>
    public int SecurePort => _secureListener.IsHostnameRunning ? BaseUri?.Port ?? 0 : 0;

    public int DirectIpSecurePort => _secureListener.IsDirectIpRunning ? BaseUri?.Port ?? 0 : 0;
    public Func<IPAddress, CancellationToken, Task<DirectIpCertificateMaterial?>>? DirectIpCertificateRefresh
    {
        get => _secureListener.DirectIpCertificateRefresh;
        set => _secureListener.DirectIpCertificateRefresh = value;
    }
    public bool DirectIpRefreshOnEveryHandshake
    {
        get => _secureListener.DirectIpRefreshOnEveryHandshake;
        set => _secureListener.DirectIpRefreshOnEveryHandshake = value;
    }
    public Func<int, IPAddress, CancellationToken, Task<int?>>? PrepareDirectIpSeatAsync { get; set; }
    public Func<DirectIpSeatPreparation, CancellationToken, Task<int?>>? EnableDirectIpSeatAsync { get; set; }
    public Func<DirectIpSeatPreparation, CancellationToken, Task<bool>>? RefreshDirectIpSeatMaterialAsync { get; set; }

    public bool TryStartDirectIpListener(DirectIpCertificateMaterial material)
    {
        if (BaseUri is null || !_secureListener.TryEnableDirectIp(material)) return false;
        SecureOriginEndpoint.PublishDirectIp(BaseUri.Port);
        return true;
    }

    public void DisableDirectIpListener()
    {
        _secureListener.DisableDirectIp();
        SecureOriginEndpoint.PublishDirectIp(0);
    }


    /// <summary>
    /// Enable TLS on this server's existing HTTP listener. Returns <see langword="false"/>
    /// when there is no certificate or HTTP listener yet.
    /// </summary>
    /// <remarks>
    /// This is the standalone-server and test path. The SHIPPED host does not come through here — it uses
    /// <see cref="HotReloadableBrowserServerHost"/>, which owns its own listener and has its own
    /// <c>TryStartSecureListener</c>. Both exist deliberately: a feature wired only into <c>StartAsync</c>
    /// would be exercised by every test and dead in production (see the note on <c>_mirrorSeats</c> above
    /// for the last time that happened).
    /// </remarks>
    public bool TryStartSecureListener(
        System.Security.Cryptography.X509Certificates.X509Certificate2? certificate,
        System.Security.Cryptography.X509Certificates.X509Certificate2Collection? intermediates = null,
        CancellationToken cancellationToken = default)
    {
        if (_secureListener.IsHostnameRunning)
        {
            return true;
        }

        if (BaseUri is null || certificate is null)
        {
            return false;
        }

        if (cancellationToken.IsCancellationRequested || !_secureListener.TryEnable(certificate, intermediates))
        {
            return false;
        }

        // Published so the /secure-port route can report it: a HOST that redirects a TLS viewer to this
        // instance has no other way to learn the port we actually walked to.
        SecureOriginEndpoint.Publish(BaseUri.Port);
        _log($"secure-origin listening port={BaseUri.Port}");
        return true;
    }

    private IDisposable? _rendererSubscription;
    private bool _decorSubscribed;
    private void OnStreamDecorChanged() => _ = Task.Run(ResendSessions);
    private IDisposable? _browserSettingsSubscription;
    private void OnBrowserSettingsChanged() => _ = Task.Run(ResendSessions);

    private void OnRendererChanged()
    {
        // Capture callbacks must not wait on server observer work.
        _ = Task.Run(() => { lock (_observerGate) RefreshBgSkipLocked(); });
        foreach (var connection in _connections.Values) connection.OnRendererChanged();
    }

    private long _fixtureAccessCancellation = -1;
    private void CancelFixtureAccessInput(HostBrowserAccessState state, Func<bool> current)
    {
        if (!current()) return;
        GameMainThread.Invoke(() =>
        {
            if (current() && state.Generation > _fixtureAccessCancellation)
            {
                envelopeFactory?.RuntimeHost.CancelInjectedInput();
                _fixtureAccessCancellation = state.Generation;
            }
            return true;
        });
    }

    private void RegisterConnection()
    {
        int count;
        long generation;
        lock (_observerGate)
        {
            // A dispatched old-generation request may finish its handshake after StopGenerationAsync took
            // the connection snapshot. Reject it before it can remain usable without a scene stream.
            if (_generationStopped) throw new OperationCanceledException("Browser server generation stopped.");
            _rendererSubscription ??= HasSelfRenderStream ? rendererSwapHost?.SubscribeRendererChanged(OnRendererChanged) : null;
            if (!_decorSubscribed)
            {
                CouchCoopStreamDecorFreeze.Changed += OnStreamDecorChanged;
                _decorSubscribed = true;
            }
            if (_mirrorConnectionCount == 0 && _headlessManager is not null)
                _headlessManager.SeatStatusChanged += ResendSessions;
            _browserSettingsSubscription ??= (rendererSwapHost as ISessionFixture)?.ObserveBrowserSettings(OnBrowserSettingsChanged)
                ?? SessionTouch.ObserveBrowserSettings(OnBrowserSettingsChanged);
            _mirrorConnectionCount++;
            RefreshObserversLocked();
            count = _mirrorConnectionCount;
            generation = ++_browserDemandGeneration;
        }
        PublishBrowserDemand(count, generation);
    }

    private void UnregisterConnection()
    {
        int count;
        long generation;
        lock (_observerGate)
        {
            _mirrorConnectionCount = Math.Max(0, _mirrorConnectionCount - 1);
            if (_mirrorConnectionCount == 0 && _headlessManager is not null)
                _headlessManager.SeatStatusChanged -= ResendSessions;
            if (_mirrorConnectionCount == 0)
            {
                _browserSettingsSubscription?.Dispose();
                _browserSettingsSubscription = null;
            }
            RefreshObserversLocked();
            count = _mirrorConnectionCount;
            generation = ++_browserDemandGeneration;
        }
        PublishBrowserDemand(count, generation);
    }

    private void PublishBrowserDemand(int count, long generation)
    {
        try
        {
            _onBrowserDemandChanged?.Invoke(count, generation);
        }
        catch (Exception exception)
        {
            _log($"browser demand callback failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    // Requested watch demand survives permission blocks; coordination sockets never start the policy.
    // Connections attach their listener before acquiring demand and detach before releasing it.
    private void RegisterHostWatch(bool requested)
    {
        if (_isHeadlessClient) return;
        lock (_accessDemandGate)
        {
            if (_generationStopped) return;
            var previous = _requestedHostWatchCount;
            _requestedHostWatchCount = requested ? previous + 1 : Math.Max(0, previous - 1);
            if (previous == 0 && _requestedHostWatchCount > 0) HostBrowserAccess?.Start();
            else if (previous > 0 && _requestedHostWatchCount == 0) HostBrowserAccess?.Stop();
            _pickerObserver?.Wake();
        }
    }

    // One mirror connection's scene stream was gated on (true) or off (false). The connection guarantees the
    // calls are balanced (it reports `false` on teardown if it was still streaming), so the total is exact across
    // gate flips and disconnects alike.
    private void RegisterSceneStreaming(bool streaming)
    {
        int count;
        long generation;
        lock (_observerGate)
        {
            if (_generationStopped) return;
            _streamingMirrorConnectionCount = streaming
                ? _streamingMirrorConnectionCount + 1
                : Math.Max(0, _streamingMirrorConnectionCount - 1);
            RefreshObserversLocked();
            count = _streamingMirrorConnectionCount;
            generation = ++_sceneStreamingDemandGeneration;
        }
        PublishSceneStreamingDemand(count, generation);
    }

    private void PublishSceneStreamingDemand(int count, long generation)
    {
        try
        {
            _onSceneStreamingDemandChanged(count, generation);
        }
        catch (Exception exception)
        {
            _log($"scene streaming demand callback failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    // Mirror connections currently GATED (connected, but not asking for the scene stream) — i.e. viewers parked on
    // the join picker.
    private int GatedMirrorConnectionsLocked => Math.Max(0, _mirrorConnectionCount - _streamingMirrorConnectionCount);

    private long _rosterGeneration;
    private readonly object _rosterWorkGate = new();
    private Task _rosterWork = Task.CompletedTask;
    private CouchCoopRosterReaction? _rosterReaction;

    public async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using var disposeClient = client;
        using var lease = _admission.TakeAttachedHttp(client)
            ?? _admission.TryAcquireHttp((client.Client.RemoteEndPoint as IPEndPoint)?.Address);
        if (lease is null)
        {
            return;
        }
        // Disable Nagle: mirror scene-delta frames are small single writes, and Nagle interacting with the
        // client's delayed-ACK can stall each frame up to ~40ms. Best-effort — a socket that rejects the option
        // must not fail the connection.
        try { client.NoDelay = true; } catch (SocketException) { } catch (ObjectDisposedException) { }
        using var stream = client.GetStream();
        await ServeCoreAsync(stream, isSecure: false, lease, (client.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Serve one already-established byte stream — the TLS path's entry point.
    /// </summary>
    /// <remarks>
    /// <see cref="SecureBrowserListener"/> has already accepted the socket, set <c>NoDelay</c> and completed
    /// the TLS handshake, so it owns the <see cref="TcpClient"/> and hands us only the decrypted
    /// <see cref="SslStream"/>. Everything below this point is scheme-agnostic: the request reader, the
    /// response writer and the WebSocket connection all take a bare <see cref="Stream"/>, which is why the
    /// secure origin needed no second copy of the routing table.
    /// </remarks>
    public Task ServeAsync(Stream stream, CancellationToken cancellationToken)
        => ServeAsync(stream, isSecure: false, cancellationToken);

    /// <summary>
    /// Serve one already-established byte stream, stating explicitly whether it arrived over TLS.
    /// </summary>
    /// <remarks>
    /// <paramref name="isSecure"/> is passed as a FLAG rather than re-derived further down by testing the
    /// stream's runtime type. The scheme is known exactly once — at the listener that accepted the socket —
    /// and a type test buried in the join path would be both easy to get wrong (an SslStream can be wrapped)
    /// and impossible to exercise from a test that does not stand up real TLS. It matters because a joined
    /// seat is redirected to a headless instance BY PORT, and an https page may only be sent a wss port.
    /// </remarks>
    public async Task ServeAsync(Stream stream, bool isSecure, CancellationToken cancellationToken)
        => await ServeAsync(stream, isSecure, IPAddress.None, cancellationToken).ConfigureAwait(false);

    public Task ServeAsync(Stream stream, bool isSecure, IPAddress remoteAddress, CancellationToken cancellationToken)
        => ServeAsync(stream, isSecure, remoteAddress, cancellationToken,
            bodyEndsAtEof: stream is LanRtc.ILanRtcRequestStream);

    internal async Task ServeAsync(Stream stream, bool isSecure, IPAddress remoteAddress,
        CancellationToken cancellationToken, bool bodyEndsAtEof)
    {
        using var lease = _admission.TryAcquireHttp(remoteAddress);
        if (lease is null) return;
        await ServeCoreAsync(stream, isSecure, lease, remoteAddress, cancellationToken, bodyEndsAtEof).ConfigureAwait(false);
    }

    private async Task ServeCoreAsync(
        Stream stream,
        bool isSecure,
        NetworkAdmissionLimiter.Lease httpLease,
        IPAddress remoteAddress,
        CancellationToken cancellationToken,
        bool bodyEndsAtEof = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        CouchCoopHttpRequest? request = null;
        CouchCoopHttpReadResult? requestRead = null;
        RenderResourceConnection? resources = null;
        try
        {
            var fromSeatPipe = stream is System.IO.Pipes.NamedPipeServerStream;
            while (true)
            {
                using (var previous = requestRead)
                {
                    // Only the host knows when the last byte reached the viewer. Its idle deadline closes
                    // the authenticated pipe too, so a slow download cannot expire the seat first.
                    requestRead = await CouchCoopHttpRequest.TryReadWithPrefixAsync(previous?.Stream ?? stream,
                        candidate => candidate.Path == "/ws" && candidate.QueryValues.ContainsKey("seat")
                            || candidate.Path.StartsWith("/render-stream/", StringComparison.Ordinal),
                        cancellationToken, previous is null ? null : ResourceIdleClock,
                        timeout: fromSeatPipe && previous is not null ? Timeout.InfiniteTimeSpan : null).ConfigureAwait(false);
                }
                if (requestRead is null && resources is not null) return;
                request = requestRead?.Request;
                if (request is not null) (rendererSwapHost as ISessionFixture)?.RequestArrived(request.Path);
                var requestStream = requestRead?.Stream ?? stream;
                var renderRequest = request?.Path.StartsWith("/render-stream/", StringComparison.Ordinal) == true;
                if (!renderRequest || request is not { Method: "GET", IsWebSocketUpgrade: false })
                {
                    resources?.Dispose();
                    resources = null;
                }
                else if (!bodyEndsAtEof && request.CanKeepAlive)
                    resources ??= BeginResourceConnection(httpLease);
                NetworkAdmissionLimiter.Lease? webSocketLease = null;
                if (request?.IsWebSocketUpgrade == true)
                {
                    webSocketLease = _admission.TryAcquireWebSocket();
                    if (webSocketLease is null)
                    {
                        RecordWebSocketArrival(request, remoteAddress, ConnectionArrivalOutcome.WebSocketCapacity);
                        await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.ServiceUnavailable,
                            "websocket-capacity", "Too many WebSocket connections are active.", cancellationToken).ConfigureAwait(false);
                        return;
                    }
                    httpLease.Dispose();
                }

                using (webSocketLease)
                {
                    if (renderRequest && request is not null)
                    {
                        if (await HandleRenderStreamAsync(requestStream, request, requestRead!.RawHeader,
                                isSecure, fromSeatPipe, remoteAddress, resources, cancellationToken).ConfigureAwait(false))
                            continue;
                        return;
                    }
                    if (_headlessManager is not null && request?.Path == "/ws"
                        && request.QueryValues.TryGetValue("seat", out var seatRoute))
                    {
                        await RelaySeatWebSocketAsync(requestStream, request, requestRead!.RawHeader,
                            seatRoute, isSecure, remoteAddress, cancellationToken).ConfigureAwait(false);
                        return;
                    }
                    await HandleRequestAsync(requestStream, request, isSecure, remoteAddress, cancellationToken,
                        bodyEndsAtEof, fromSeatPipe).ConfigureAwait(false);
                }
                return;
            }
        }
        catch (HttpHeaderLimitException)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(stream, (HttpStatusCode)431,
                "headers-too-large", "HTTP headers must be complete within 32 KiB.", cancellationToken).ConfigureAwait(false);
        }
        catch (HttpHeaderTimeoutException)
        {
            try { await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.RequestTimeout,
                "header-timeout", "HTTP headers must be complete within 10 seconds.", CancellationToken.None).ConfigureAwait(false); }
            catch { }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception exception) when (exception is IOException or SocketException && !IsAssemblyLoadFailure(exception))
        {
            _networkDiagnostics.Write("connection-closed",
                "browser-server diagnostic code=connection-closed "
                + $"target={request?.Target ?? "<unread>"} detail={exception.GetType().Name}: {exception.Message}");
        }
        catch (Exception exception)
        {
            var report = InternalServerErrorReport.Create(request, exception);
            LogInternalServerError(report, request, exception);
            if (request?.IsWebSocketUpgrade == true)
            {
                return;
            }

            try
            {
                if ((request?.Header("Accept")?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true
                        || string.Equals(request?.Header("Sec-Fetch-Mode"), "navigate", StringComparison.OrdinalIgnoreCase))
                    && TryRenderErrorPage(report, request) is { } page)
                {
                    await HttpResponseWriter.WriteHtmlAsync(stream, HttpStatusCode.InternalServerError, page,
                        cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await HttpResponseWriter.WriteJsonAsync(
                        stream,
                        HttpStatusCode.InternalServerError,
                        CreateInternalServerError(report),
                        cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception writeException) when (writeException is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                _networkDiagnostics.Write("internal-server-error-write-failed",
                    "browser-server diagnostic code=internal-server-error-write-failed "
                    + $"detail={writeException.GetType().Name}: {writeException.Message}");
            }
        }
        finally
        {
            resources?.Dispose();
            requestRead?.Dispose();
        }
    }

    private async Task RelaySeatWebSocketAsync(Stream browser, CouchCoopHttpRequest request,
        ReadOnlyMemory<byte> rawHeader, string routeId, bool isSecure, IPAddress remoteAddress,
        CancellationToken cancellationToken)
    {
        if (!request.IsWebSocketUpgrade)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(browser, HttpStatusCode.BadRequest,
                "invalid-websocket-upgrade", "A seat route requires a WebSocket upgrade.", cancellationToken).ConfigureAwait(false);
            return;
        }
        if (!CouchCoopWebOrigin.IsAllowedWebSocketOrigin(request.Header("Origin"), request.Header("Host")))
        {
            RecordWebSocketArrival(request, remoteAddress, ConnectionArrivalOutcome.OriginRefused);
            await HttpResponseWriter.WriteJsonErrorAsync(browser, HttpStatusCode.Forbidden,
                "origin-not-allowed", "This page's origin is not allowed to open the game socket.", cancellationToken).ConfigureAwait(false);
            return;
        }
        if (_headlessManager is null || !_headlessManager.TryResolveSeatRelay(routeId, out var pipeName, out var token)
            || rawHeader.IsEmpty)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(browser, HttpStatusCode.Gone,
                "seat-route-expired", "This player's game view is no longer available.", cancellationToken).ConfigureAwait(false);
            return;
        }
        if (request.QueryValues.GetValueOrDefault("lane") == "stream-audio")
        {
            if (!Audio.Host.GrcStreamAudio.Requested)
            {
                await HttpResponseWriter.WriteJsonErrorAsync(browser, HttpStatusCode.NotFound,
                    "not-found", "Route was not found.", cancellationToken).ConfigureAwait(false);
                return;
            }
            await GrcAudioLinkConnection.AcceptViewerAsync(browser, request, routeId, pipeName, token, cancellationToken).ConfigureAwait(false);
            return;
        }
        try
        {
            await SeatBrowserPipe.RelayAsync(pipeName, token, browser, rawHeader,
                remoteAddress, isSecure, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is TimeoutException or IOException or UnauthorizedAccessException
            || error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            await _headlessManager.ReportSeatRelayFailureAsync(routeId,
                $"The seat's private browser pipe did not complete a WebSocket upgrade ({error.GetType().Name}).",
                terminal: error is not SeatRelayResponseTimeoutException and not SeatRelayUpgradeRejectedException)
                .ConfigureAwait(false);
            _networkDiagnostics.Write("seat-relay-unavailable",
                $"browser-server diagnostic code=seat-relay-unavailable detail={error.GetType().Name}: {error.Message}");
            try
            {
                await HttpResponseWriter.WriteJsonErrorAsync(browser, HttpStatusCode.ServiceUnavailable,
                    "seat-relay-unavailable", "The player's game view is not answering yet.", cancellationToken).ConfigureAwait(false);
            }
            catch (IOException) { }
        }
    }

    // Session minor 1 is asked for by one `minor` with a plain integer of at least 1. Anything else
    // gets what a viewer without the query gets. QueryValues keeps one value per key, so count them.
    private static bool AsksMinor1(CouchCoopHttpRequest request)
        => request.Query.Split('&').Count(part => WebUtility.UrlDecode(part.Split('=', 2)[0]) == "minor") == 1
            && request.QueryValues.TryGetValue("minor", out var minor)
            && minor.All(char.IsAsciiDigit) && minor.Any(digit => digit != '0');

    // With a minor, the offer and the profile it describes hold the touch mod's settings, so neither is answered
    // before it is settled which those are. A profile that could still change is never served.
    private static async Task WriteSessionDocumentAsync(Stream stream, bool minor1, Func<byte[]> document,
        IReadOnlyDictionary<string, string> headers, CancellationToken token)
    {
        if (minor1 && !await SessionTouch.WaitForDecisionAsync(token).ConfigureAwait(false))
        {
            await HttpResponseWriter.WriteBytesAsync(stream, 503, "Service Unavailable", [], "text/plain", headers, token)
                .ConfigureAwait(false);
            return;
        }
        await HttpResponseWriter.WriteBytesAsync(stream, 200, "OK", document(), "application/json", headers, token)
            .ConfigureAwait(false);
    }

    private Task HandleRequestAsync(
        Stream stream,
        CouchCoopHttpRequest? request,
        bool isSecure,
        IPAddress remoteAddress,
        CancellationToken cancellationToken,
        bool tunnelBody, bool fromSeatPipe)
    {
        if (request is null)
        {
            return Task.CompletedTask;
        }

        // Reserve the session namespace before the SPA fallback and legacy socket routes.
        if (request.Path.StartsWith("/client/session/", StringComparison.Ordinal))
        {
            var origin = request.Header("Origin");
            // A previously launched seat may still listen for legacy viewers. Only the
            // authenticated pipe from the allocating host can start its session control.
            var allowed = (!_isHeadlessClient || fromSeatPipe)
                && CouchCoopWebOrigin.AllowsSession(request, remoteAddress, isSecure, fromSeatPipe);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Access-Control-Allow-Origin"] = allowed ? origin ?? "" : "",
                ["Access-Control-Allow-Methods"] = "GET, OPTIONS",
                ["Cache-Control"] = "no-store",
                ["Vary"] = "Origin",
            };
            if (!allowed)
                return HttpResponseWriter.WriteBytesAsync(stream, 403, "Forbidden", [], "text/plain", headers, cancellationToken);
            if (request.Method == "OPTIONS")
                return HttpResponseWriter.WriteBytesAsync(stream, 204, "No Content", [], "text/plain", headers, cancellationToken);
            if (request.Method == "GET" && request.Path == "/client/session/offer.json")
                return WriteSessionOfferAsync(stream, AsksMinor1(request), isSecure, headers, cancellationToken);
            if (request.Method == "GET" && request.Path == SessionPlayers.Path)
                return WritePlayersAsync(stream, null, headers, cancellationToken);
            if (request.Method == "GET" && request.RawPath.StartsWith(SessionPlayers.IconPrefix, StringComparison.Ordinal))
                return WritePlayersAsync(stream, request.RawPath, headers, cancellationToken);
            if (SessionProfile.Enabled && request.Method == "GET" && request.Path == "/client/session/profile.json")
            {
                var minor1 = AsksMinor1(request);
                return WriteSessionDocumentAsync(stream, minor1, () => SessionProfile.Served(minor1).Bytes,
                    headers, cancellationToken);
            }
            if (isSecure && request.Method == "GET" && request.Path == "/client/session/predictor.wasm"
                && SessionProfile.Predictor is { } guest)
                return HttpResponseWriter.WriteBytesAsync(stream, 200, "OK", guest,
                    "application/wasm", headers, cancellationToken);
            if (request.Method == "GET" && request.Path == SessionWire.Control && request.IsWebSocketUpgrade)
                return AcceptGameSocketAsync(stream, request, isSecure, remoteAddress, cancellationToken);
            return HttpResponseWriter.WriteBytesAsync(stream, 404, "Not Found", [], "text/plain", headers, cancellationToken);
        }

        // Ahead of the general preflight answer: to all but the allocating host this route does not exist.
        if (request.Path == SeatBrowserPipe.RenderHubPath)
        {
            return AnswerRenderHubAsync(stream, request, fromSeatPipe, cancellationToken);
        }

        // CORS preflight. The SPA's own requests should never trigger one — they are GETs whose only header
        // is a CORS-safelisted `accept` — but a preflight that 405s is an opaque failure in a browser, and
        // answering it costs four lines. `Access-Control-Allow-Origin` rides along from WriteRawAsync.
        if (string.Equals(request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            return HttpResponseWriter.WriteBytesAsync(
                stream,
                (int)HttpStatusCode.NoContent,
                "No Content",
                [],
                "text/plain",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Access-Control-Allow-Methods"] = "GET, HEAD, OPTIONS",
                    ["Access-Control-Allow-Headers"] = "accept, content-type, range",
                    ["Access-Control-Max-Age"] = "600",
                },
                cancellationToken);
        }

        if (request.Path == "/internal/audio-link")
        {
            if (!GrcAudioLinkConnection.Authorized(request, remoteAddress, _isHeadlessClient,
                    Environment.GetEnvironmentVariable(SeatBrowserPipe.TokenEnvironmentVariable)) || !request.IsWebSocketUpgrade)
                return HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.NotFound,
                    "not-found", "Route was not found.", cancellationToken);
            else return GrcAudioLinkConnection.AcceptSeatAsync(stream, request, cancellationToken);
        }

        if (string.Equals(request.Path, "/internal/client-status", StringComparison.Ordinal))
        {
            return HandleHeadlessClientStatusAsync(stream, request, remoteAddress, cancellationToken);
        }

        if (string.Equals(request.Path, BrowserLifecycleDiagnostics.Route, StringComparison.Ordinal)
            || string.Equals(request.Path, BrowserLifecycleDiagnostics.Route + "/summary", StringComparison.Ordinal))
        {
            return HandleLifecycleDiagnosticsAsync(stream, request, cancellationToken, tunnelBody);
        }

        if (string.Equals(request.Path, SecureOriginEndpoint.EnableDirectIpRoute, StringComparison.Ordinal)
            || string.Equals(request.Path, SecureOriginEndpoint.RefreshDirectIpRoute, StringComparison.Ordinal))
        {
            return HandleDirectIpSeatRouteAsync(stream, request, remoteAddress, cancellationToken);
        }

        if (string.Equals(request.Path, SecureOriginEndpoint.EnableRoute, StringComparison.Ordinal))
        {
            return HandleSecureOriginEnableRouteAsync(stream, request, remoteAddress, cancellationToken);
        }

        if (!string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.MethodNotAllowed, "method-not-allowed", "Only GET is supported.", cancellationToken);
        }

        // A direct-port host asks whether this seat has enabled TLS. Both schemes use this seat's same port;
        // zero means the certificate is not ready. The host asks over plain loopback HTTP.
        if (string.Equals(request.Path, SecureOriginEndpoint.Route, StringComparison.Ordinal))
        {
            return HttpResponseWriter.WriteJsonAsync(
                stream,
                HttpStatusCode.OK,
                new { securePort = SecureOriginEndpoint.LocalSecurePort },
                cancellationToken);
        }

        if (string.Equals(request.Path, StaticSpaFileProvider.BootManifestPath, StringComparison.Ordinal))
        {
            return HandleBootManifestRequestAsync(stream, request, cancellationToken);
        }

        if (ClientPackRoute.Matches(request.Path))
        {
            (rendererSwapHost as ISessionFixture)?.PackRequested();
            return _clientPack.ServeAsync(stream, request, cancellationToken);
        }

        if (Environment.GetEnvironmentVariable("COUCHCOOP_AUDIO") == "off"
            && request.Path.StartsWith("/audio", StringComparison.Ordinal))
        {
            return HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.NotFound,
                "not-found", "Route was not found.", cancellationToken);
        }

        if (string.Equals(request.Path, "/audio", StringComparison.Ordinal) && !request.IsWebSocketUpgrade)
        {
            return HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.BadRequest,
                "invalid-websocket-upgrade", "Missing required WebSocket upgrade headers.", cancellationToken);
        }

        if (string.Equals(request.Path, "/ws", StringComparison.Ordinal) && !request.IsWebSocketUpgrade)
        {
            RecordWebSocketArrival(request, remoteAddress, ConnectionArrivalOutcome.InvalidUpgrade);
            return HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.BadRequest,
                "invalid-websocket-upgrade",
                "Missing required WebSocket upgrade headers.",
                cancellationToken);
        }

        if (request.IsWebSocketUpgrade)
        {
            return HandleWebSocketUpgradeAsync(stream, request, isSecure, remoteAddress, cancellationToken);
        }

        if (string.Equals(request.RawPath, "/res", StringComparison.Ordinal))
        {
            return HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.BadRequest,
                "invalid-resource-route",
                "Resource route must include a res:// path, e.g. /res/images/icon.png.",
                cancellationToken);
        }

        // Each audio route returns false synchronously for a path that is not its own: a pending or faulted task means it matched.
        var tmpSfx = _audioTmpSfxRoute.TryHandleAsync(stream, request, cancellationToken);
        if (!tmpSfx.IsCompletedSuccessfully || tmpSfx.Result)
        {
            return tmpSfx;
        }

        var take = new AudioHttpRoutes(AudioService).TryHandleAsync(stream, request, cancellationToken);
        if (!take.IsCompletedSuccessfully || take.Result)
            return take;

        if (request.RawPath.StartsWith("/res/", StringComparison.Ordinal))
        {
            return HandleResourceRouteAsync(stream, request, cancellationToken);
        }

        if (request.RawPath.StartsWith("/spines/", StringComparison.Ordinal)
            || string.Equals(request.RawPath, "/spines", StringComparison.Ordinal))
        {
            return HandleSpineClipRouteAsync(stream, request, cancellationToken);
        }

        // DEV-ONLY baked geoclip artifacts (/geoclips/…). Off unless COUCHCOOP_GEOCLIPS_DIR names a directory;
        // with it unset this branch answers 404 and nothing else on the host changes. See
        // CouchCoopGeoclipDirectory for the filesystem policy and TryReadGeoclipAddress for the grammar.
        if (request.RawPath.StartsWith("/geoclips/", StringComparison.Ordinal)
            || string.Equals(request.RawPath, "/geoclips", StringComparison.Ordinal))
        {
            return HandleGeoclipRequestAsync(stream, request, cancellationToken);
        }

        // Static background image (Stage A): /bg/<id>?layers=<digest>&v=1 (combat) and /bg/events/<id>?v=1
        // (event backdrops) serve the host-rendered 2520x1080 image of the room's background scene (the mirror's
        // "Static background" setting displays it and hides the live bg subtree), encoded per
        // CouchCoopStaticBackgroundProvider.RenderCodec — jpg@0.9 today, which is why the URL carries no
        // extension and Content-Type is authoritative. The digest names the MOUNTED combat layer variant
        // (digest-absent = the deterministic-discovery variant); event backdrops mount no variants and are always
        // digest-less. Response shape follows /spines: immutable caching + X-Cache.
        if (request.RawPath.StartsWith("/bg/", StringComparison.Ordinal)
            || string.Equals(request.RawPath, "/bg", StringComparison.Ordinal))
        {
            return HandleStaticBackgroundRequestAsync(stream, request, cancellationToken);
        }

        // Perf instrument (S9/S10): the host-side halves of the shared `perf-report/1` envelope, so an A/B run
        // can put integration + server numbers next to the browser-side harness's numbers without a screenshot
        // and a guess. Read-only reporting routes; none of them changes what any client is served.
        if (request.Path.StartsWith("/perf/", StringComparison.Ordinal))
        {
            return HandlePerfReportRequestAsync(stream, request, cancellationToken);
        }

        if (string.Equals(request.RawPath, "/favicon.ico", StringComparison.Ordinal))
        {
            return HandleFaviconRouteAsync(stream, cancellationToken);
        }

        // The PWA home-screen icons, rendered from the GAME's own 1024px icon rather than from the
        // hand-drawn placeholders that used to ship in frontend/public/icons/. Same shape as /favicon.ico
        // above (one res:// key through the asset seam), plus a render size — see HandleAppIconRequestAsync.
        if (CouchCoopAppIcons.TryResolve(request.RawPath) is { } appIcon)
        {
            return HandleAppIconRequestAsync(stream, request, appIcon, cancellationToken);
        }

        if (request.RawPath.StartsWith("/models/", StringComparison.Ordinal))
        {
            return HandleModelAssetRouteAsync(stream, request, cancellationToken);
        }

        return HandleStaticFileRouteAsync(stream, request, remoteAddress, cancellationToken);
    }

    private async Task HandleLifecycleDiagnosticsAsync(Stream stream, CouchCoopHttpRequest request, CancellationToken cancellationToken, bool tunnelBody)
    {
        if (_lifecycleDiagnostics is not null && string.Equals(request.Path, BrowserLifecycleDiagnostics.Route + "/summary", StringComparison.Ordinal)
            && string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            await HttpResponseWriter.WriteJsonAsync(
                stream,
                HttpStatusCode.OK,
                _lifecycleDiagnostics.Summary(request.QueryValues.GetValueOrDefault(BrowserLifecycleDiagnostics.WebSocketVisitSelector)),
                cancellationToken).ConfigureAwait(false);
            return;
        }
        // Only the private tunnel stream has an authenticated FIN-delimited request body.
        // Ordinary HTTP requests retain their explicit length requirement.
        var hasLength = int.TryParse(request.Header("Content-Length"), out var length);
        if (_lifecycleDiagnostics is null || !string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase)
            || (!tunnelBody && !hasLength) || (hasLength && (length < 0 || length > BrowserLifecycleDiagnostics.MaximumRequestBytes)))
        {
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.NotFound, "not-found", "Route was not found.", cancellationToken).ConfigureAwait(false);
            return;
        }
        var body = tunnelBody && !hasLength
            ? await ReadTunnelBodyAsync(stream, BrowserLifecycleDiagnostics.MaximumRequestBytes, cancellationToken).ConfigureAwait(false)
            : await ReadBoundedBodyAsync(stream, length, cancellationToken).ConfigureAwait(false);
        if (!_lifecycleDiagnostics.TryAccept(body))
        {
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.BadRequest, "invalid-lifecycle", "Lifecycle payload was refused.", cancellationToken).ConfigureAwait(false);
            return;
        }
        await HttpResponseWriter.WriteBytesAsync(stream, 204, "No Content", [], "text/plain", cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The WebSocket query selector that carries a visit id to a SEAT. Optional and outside the connection
    /// contract (unlike `watch` / `staticBg`, an absent value is not an error): a client that predates the
    /// visit id, or a seat URL built by hand, connects exactly as before.
    /// </summary>
    public const string MirrorVisitSelector = "visit";

    /// <summary>
    /// Record one <c>/ws</c> arrival — accepted or refused — carrying the visit id from the connect URL when
    /// there is one.
    /// </summary>
    /// <remarks>
    /// The HOST's own <c>/ws</c> has no <c>?visit=</c>: the browser sends its visit on the <c>join</c> message
    /// instead, which is what merges it into the WebSocket row. A SEAT's URL does carry it, because by then
    /// the host knows which visit it redirected and the seat has never seen this device before.
    /// </remarks>
    private void RecordWebSocketArrival(CouchCoopHttpRequest? request, IPAddress remoteAddress, string outcome)
    {
        if (request is null) return;
        _arrivals.Record(
            remoteAddress,
            request.Path,
            outcome,
            request.QueryValues.GetValueOrDefault(MirrorVisitSelector),
            request.Header("User-Agent"));
    }

    private static async Task HandleHeadlessClientStatusAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        IPAddress remoteAddress,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase)
            || !IPAddress.IsLoopback(remoteAddress))
        {
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.NotFound, "not-found", "Route was not found.", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!TryBearer(request.Header("Authorization"), out var token)
            || !long.TryParse(request.Header("X-CouchCoop-Generation"), out var generation))
        {
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.Unauthorized, "client-status-auth", "Client status authentication failed.", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!int.TryParse(request.Header("Content-Length"), out var length) || length < 0)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.BadRequest, "client-status-body", "A valid Content-Length is required.", cancellationToken).ConfigureAwait(false);
            return;
        }
        if (length > 16 * 1024)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.RequestEntityTooLarge, "client-status-body", "Client status body exceeds 16 KiB.", cancellationToken).ConfigureAwait(false);
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        string? body;
        try { body = await ReadBoundedBodyAsync(stream, length, deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.RequestTimeout, "client-status-timeout", "Client status body timed out.", cancellationToken).ConfigureAwait(false);
            return;
        }
        if (body is null)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.RequestEntityTooLarge, "client-status-body", "Client status body is invalid.", cancellationToken).ConfigureAwait(false);
            return;
        }

        HeadlessConnectionStatus? status;
        try { status = JsonSerializer.Deserialize<HeadlessConnectionStatus>(body); }
        catch (JsonException) { status = null; }
        if (status is null || status.ConnectedChildBrowserCount < 0)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.BadRequest, "client-status-json", "Client status payload is invalid.", cancellationToken).ConfigureAwait(false);
            return;
        }

        var observed = HeadlessConnectionControl.Shared.Observe(token, generation, status);
        if (!observed.Accepted)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.Unauthorized, "client-status-auth", "Client status authentication failed.", cancellationToken).ConfigureAwait(false);
            return;
        }

        await HttpResponseWriter.WriteJsonAsync(stream, HttpStatusCode.OK, new { shutdown = observed.ShutdownRequested }, cancellationToken).ConfigureAwait(false);
    }

    private static bool TryBearer(string? authorization, out string token)
    {
        token = string.Empty;
        const string prefix = "Bearer ";
        if (authorization is null || !authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        token = authorization[prefix.Length..].Trim();
        return token.Length is > 0 and <= 512;
    }

    private static async Task<string?> ReadTunnelBodyAsync(Stream stream, int maximum, CancellationToken token)
    {
        var bytes = new byte[maximum + 1];
        var count = 0;
        while (count < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(count), token).ConfigureAwait(false);
            if (read == 0) return Encoding.UTF8.GetString(bytes, 0, count);
            count += read;
        }
        return null;
    }

    private static async Task<string?> ReadBoundedBodyAsync(Stream stream, int length, CancellationToken cancellationToken)
    {
        var bytes = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0) return null;
            offset += read;
        }

        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>
    /// Serve one PWA home-screen icon (<c>/icons/icon-{180,192,512}.png</c>) from the GAME's own app icon,
    /// resampled to the requested size by the asset seam.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Same shape as the <c>/favicon.ico</c> branch — one <c>res://</c> key through
    /// <see cref="ICouchCoopAssetHttpAdapter"/> — with two differences that are the whole reason it is a
    /// method rather than another inline if.
    /// </para>
    /// <para>
    /// <b>It FAILS OPEN.</b> An icon is chrome, and a manifest icon that 404s is worse than a placeholder:
    /// the phone renders the home-screen entry with no art and caches that outcome. A headless seat answers
    /// <c>asset-extraction-unavailable</c> by design (see <see cref="CachedSpirectlAssetHttpAdapter"/>), and
    /// a host mid-load answers a transient error, so ANY adapter error falls back to the PNG shipped in
    /// <c>frontend/public/icons/</c> — which is exactly why those files are still checked in. Only a failure
    /// of BOTH is a 404. <c>X-Icon-Source</c> says which one answered.
    /// </para>
    /// <para>
    /// <b>The ETag carries the asset-cache token.</b> The URL is fixed (the manifest and
    /// <c>index.html</c> name these paths literally) and <c>frontend/public/sw.js</c> cache-firsts
    /// <c>/icons/</c>, so a stale icon would otherwise be pinned in every installed PWA. The service
    /// worker's own build-stamp wipe is the layer that actually re-fetches for an installed app; this
    /// validator is what lets a plain HTTP cache — and any future revalidating consumer — notice that the
    /// bytes behind an unchanged URL moved when the extraction schema bumped.
    /// </para>
    /// </remarks>
    /// <summary>
    /// <c>/app-boot.json</c> — the build's boot manifest, plus this request's ORIGIN VERDICT.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A route rather than a plain static file for one reason: it is the only chance to tell a browser
    /// that its origin will be refused, EARLY and over a channel that works.
    /// </para>
    /// <para>
    /// <b>The failure this prevents.</b> HTTP here answers a wildcard CORS grant, so a browser on any
    /// origin can fetch the manifest and load the app perfectly — and then have its <c>/ws</c> upgrade
    /// refused with a 403 by <see cref="CouchCoopWebOrigin.IsAllowedWebSocketOrigin"/>. A browser cannot
    /// read the status code of a failed WebSocket handshake (the spec deliberately hides it), so the
    /// client sees an indistinguishable connection error and retries forever: the player gets a permanent
    /// "Waiting for the game…" with nothing to act on. That is exactly the outcome the join path already
    /// learned not to produce. Answering the verdict HERE turns it into one accurate sentence, before a
    /// megabyte of bundle has even been fetched.
    /// </para>
    /// <para>
    /// This is a realistic misconfiguration, not a hypothetical: an operator who deploys the client to
    /// their own domain, or rehearses behind a tunnel, without also setting
    /// <c>COUCHCOOP_WEB_ORIGIN</c> hits it immediately.
    /// </para>
    /// <para>
    /// Re-emitted field by field rather than string-patched, so a malformed manifest on disk fails here
    /// as a 404 instead of shipping a half-valid document to the bootstrap's parser.
    /// </para>
    /// </remarks>
    private async Task HandleBootManifestRequestAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        CancellationToken cancellationToken)
    {
        var file = await staticFiles
            .TryReadExactAsync(StaticSpaFileProvider.BootManifestDiskName, cancellationToken)
            .ConfigureAwait(false);
        if (file is null)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.NotFound,
                "boot-manifest-missing",
                "This host has no app boot manifest; use the plain LAN address instead.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var webOrigin = CouchCoopWebOrigin.Resolve();
        var origin = request.Header("Origin");
        var originAllowed = CouchCoopWebOrigin.IsAllowedWebSocketOrigin(origin, request.Header("Host"), webOrigin);

        using var buffer = new MemoryStream();
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(file.Bytes);
            using var writer = new System.Text.Json.Utf8JsonWriter(buffer);
            writer.WriteStartObject();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.NameEquals("tunnel")) continue;
                property.WriteTo(writer);
            }

            if (LanRtc.LanRtcAvailability.IsAvailable(request.Header("Host")))
                writer.WriteString("tunnel", LanRtc.LanRtcAvailability.Protocol);

            // Whether THIS caller's origin may open the game socket, and which origin this host expects —
            // the second so the message can name the address to go to rather than just refusing.
            writer.WriteBoolean("originAllowed", originAllowed);
            writer.WriteString("webOrigin", webOrigin);
            writer.WriteEndObject();
            writer.Flush();
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.NotFound,
                "boot-manifest-malformed",
                "This host's app boot manifest could not be read; use the plain LAN address instead.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!originAllowed)
        {
            _networkDiagnostics.Write("boot-origin-not-allowed",
                "browser-server diagnostic code=boot-origin-not-allowed "
                + $"origin={origin} expected={webOrigin} "
                + $"detail=set COUCHCOOP_WEB_ORIGIN to this origin, or {CouchCoopWebOrigin.OriginCheckEnvironmentVariable}=0");
        }

        await HttpResponseWriter.WriteBytesAsync(
            stream,
            (int)HttpStatusCode.OK,
            "OK",
            buffer.ToArray(),
            "application/json; charset=utf-8",
            // The verdict depends on the request's Origin, so this response is not shareable between
            // origins — and the manifest changes with every build besides.
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Cache-Control"] = "no-store",
                ["Vary"] = "Origin",
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleAppIconRequestAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        CouchCoopAppIcon icon,
        CancellationToken cancellationToken)
    {
        byte[]? bytes = null;
        var contentType = "image/png";
        var source = "game";
        string? failureCode = null;

        var asset = await assets.TryGetAssetAsync(
            CouchCoopAppIcons.SourceResourcePath,
            CouchCoopResourceFormat.Png,
            new CouchCoopAssetRenderSize(icon.SizePx, icon.SizePx),
            cancellationToken).ConfigureAwait(false);

        if (asset.Error is null && asset.Bytes is { Length: > 0 })
        {
            bytes = asset.Bytes;
            contentType = asset.ContentType ?? contentType;
        }
        else
        {
            failureCode = asset.Error?.Code ?? "missing-asset";
            var shipped = await staticFiles.TryReadExactAsync(icon.StaticRelativePath, cancellationToken).ConfigureAwait(false);
            if (shipped is not null)
            {
                bytes = shipped.Bytes;
                contentType = shipped.ContentType;
                source = "static";
            }
        }

        if (bytes is null)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.NotFound,
                "icon-unavailable",
                $"The app icon could not be rendered ({failureCode}) and no shipped fallback is deployed.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var etag = $"\"{SpirectlAssetBinaryCache.SchemaVersion}-{icon.SizePx.ToString(System.Globalization.CultureInfo.InvariantCulture)}-{source}-{bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)}\"";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Cache-Control"] = "public, max-age=31536000, immutable",
            ["ETag"] = etag,
            ["X-Icon-Source"] = source,
        };

        var conditional = request.Header("If-None-Match");
        if (conditional is not null && IfNoneMatchMatches(conditional, etag))
        {
            await HttpResponseWriter.WriteBytesAsync(
                stream,
                304,
                "Not Modified",
                [],
                contentType,
                headers,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await HttpResponseWriter.WriteBytesAsync(
            stream,
            200,
            "OK",
            bytes,
            contentType,
            headers,
            cancellationToken).ConfigureAwait(false);
    }

    // Weak comparison per RFC 9110 §13.1.2: the header is a comma-separated list, entries may carry a `W/`
    // prefix, and `*` matches any current representation.
    internal static bool IfNoneMatchMatches(string headerValue, string etag)
    {
        foreach (var candidate in headerValue.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (candidate == "*")
            {
                return true;
            }

            var normalized = candidate.StartsWith("W/", StringComparison.Ordinal) ? candidate[2..] : candidate;
            if (string.Equals(normalized, etag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void LogInternalServerError(InternalServerErrorReport report, CouchCoopHttpRequest? request, Exception exception)
    {
        // Retain the complete exception in the host log; the wire carries only the report's limited fields.
        _networkDiagnostics.Write("internal-server-error:" + report.FaultId,
            "browser-server diagnostic code=internal-server-error "
            + $"incident={report.Incident} faultId={report.FaultId} version={report.Version} "
            + $"target={request?.Target ?? "<unread>"} detail={exception.GetType().Name}: {exception.Message}"
            + $"{Environment.NewLine}{exception}");
    }

    // Assembly/type-load failures are NEVER a closed connection, but FileNotFoundException and FileLoadException
    // DERIVE from IOException — so the benign "connection-closed" arm above used to swallow them, leaving a request
    // that produced nothing at all indistinguishable from a client that hung up (this masked the Godot-typed call in
    // the session envelope for weeks). Excluded here so they fall through to the internal-server-error arm.
    private static bool IsAssemblyLoadFailure(Exception exception)
        => exception is FileNotFoundException or FileLoadException or TypeLoadException or BadImageFormatException;

    // The error page is the last thing a failing request can say, so rendering it must not become a second failure:
    // if the localized page cannot be built, the caller answers the JSON envelope, which carries the same report.
    private string? TryRenderErrorPage(InternalServerErrorReport report, CouchCoopHttpRequest? request)
    {
        try
        {
            return report.ToHtml(BrowserLocale.CatalogLanguage(request?.Header("Accept-Language")));
        }
        catch (Exception exception)
        {
            _networkDiagnostics.Write("internal-server-error-page-failed",
                "browser-server diagnostic code=internal-server-error-page-failed "
                + $"incident={report.Incident} detail={exception.GetType().Name}: {exception.Message}");
            return null;
        }
    }

    private static BrowserErrorEnvelope CreateInternalServerError(InternalServerErrorReport report)
        => new(
            "error",
            report.Incident,
            "internal-server-error",
            $"The game host hit an unexpected error ({report.Incident}). Copy these details into your bug report.",
            report.Incident,
            report.Fault,
            report.FaultId,
            report.Version,
            report.Route,
            report.GameVersion,
            report.LogPath);
}
