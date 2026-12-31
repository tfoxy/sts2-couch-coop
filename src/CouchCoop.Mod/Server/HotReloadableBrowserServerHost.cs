using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Legacy;

namespace CouchCoop.Mod.Server;

public sealed class HotReloadableBrowserServerHost : IHotServerHost, IHotBrowserDemandHost, IHotDirectIpHttpsHost, IHotRendererSwapHost, IHotRenderStreamRelayHost, IHotSelfRenderStreamHost, IHotPresentationHost, ISessionRenderer, IAsyncDisposable
{
    private readonly CouchCoopRuntimeHost _runtime;
    private readonly IPAddress _bindAddress;
    private readonly int _preferredPort;
    private readonly Action<string> _log;
    private readonly object _generationGate = new();
    private readonly HeadlessClientManager? _headlessManager;
    private readonly CouchCoop.Mod.Connections.BrowserDemandLedger _browserDemand;
    private readonly Action<int, long> _inputGuardDemand = RootWindowEmbeddingGuard.CreateBrowserDemandReporter();
    private readonly Action<int, long> _zeroClientSeatDemand = ZeroClientGuard.CreateOwnedSeatReporter();
    private readonly Action? _requestSecureOrigin;
    private TcpListener? _listener;
    private SeatBrowserPipe? _seatPipe;
    private CancellationTokenSource? _stop;
    private Task? _acceptLoop;
    private ICouchCoopHotGeneration? _generation;
    private int _generationNumber;
    // The dispatch identity travels with the request through HTTP parsing and the WebSocket handshake.
    // Source-linked server generations share this host, but are constructed before they are activated.
    private readonly AsyncLocal<ICouchCoopHotGeneration?> _dispatchGeneration = new();

    public Func<bool> CaptureGenerationGuard()
    {
        var dispatched = _dispatchGeneration.Value;
        return () =>
        {
            // The generation and its owed cancellation are published together. The gate is held only
            // for publication/reads and never across a game-thread dispatch.
            lock (_generationGate) return dispatched is null || ReferenceEquals(dispatched, _generation);
        };
    }
    private readonly SecureBrowserListener _secureListener;
    private CouchCoop.Mod.Connections.ConnectionHostingTracker? _connectionHosting;
    public NetworkAdmissionLimiter Admission { get; }

    public HotReloadableBrowserServerHost(
        CouchCoopRuntimeHost runtime,
        string staticRoot,
        IPAddress? bindAddress = null,
        int preferredPort = 13337,
        string? resourceCacheRoot = null,
        Action<string>? log = null,
        Action? requestSecureOrigin = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        StaticRoot = string.IsNullOrWhiteSpace(staticRoot) ? throw new ArgumentException("Static root is required.", nameof(staticRoot)) : staticRoot;
        _bindAddress = bindAddress ?? IPAddress.Loopback;
        _preferredPort = preferredPort;
        ResourceCacheRoot = resourceCacheRoot;
        _log = log ?? CouchCoopLog.Stderr;
        _requestSecureOrigin = requestSecureOrigin;
        _secureListener = new SecureBrowserListener(_log);
        var lobby = new CouchCoopLobbyParticipation(_runtime);
        _headlessManager = CouchCoopMod.IsHeadlessClient
            ? null
            : HeadlessClientManager.TryCreate(
                netId => lobby.DisconnectClient(netId, requireSuccess: true),
                lobby.MaxCouchSeats,
                // Once the host is in a run its netcode refuses any client that is not already connected, so no
                // seat process may be launched — see HeadlessClientManager.RunInProgress.
                lobby.IsRunInProgress,
                ReportOwnedSeatDemand);
        _headlessManager?.ConfigureConnectionMonitoring(
            lobby.IsGamePlayerConnected, () => BaseUri?.Port ?? 0, lobby.IsSeatPeerConnected);
        Admission = new NetworkAdmissionLimiter(() => new CouchCoopLobbyParticipation(_runtime).MaxLobbyPlayers());
        _browserDemand = new((count, generation) =>
        {
            _inputGuardDemand(count, generation);
            _connectionHosting?.SetBrowserDemand(count, generation);
        });
        if (!IsHeadlessClient) _connectionHosting = new(_headlessManager);
        _generation = new BuiltInBrowserServerGeneration(this);
    }

    private sealed record RendererPublication(string State, string? Reason, RenderStreamSnapshot? Snapshot, string[] WantingPages,
        bool MirrorRestoreComplete, long Epoch = 0, bool Ready = true, int Width = 1920, long Revision = 0);
    private RendererPublication _rendererPublication = new("mirror", null, null, [], true);
    private RenderStreamSwap? _rendererSwap;
    private volatile bool _rendererDisposed;
    private event Action? RendererChanged;
    internal Func<Action, RenderStreamSwap> CreateRendererSwap { get; set; } = RenderStreamSwap.CreateForSeat;
    private RenderStreamSwap GetRendererSwap()
    {
        if (_rendererSwap is not null) return _rendererSwap;
        _rendererSwap = CreateRendererSwap(PublishRenderer);
        LegacyPage.RegisterPresentation(_rendererSwap, _sessionRenderer);
        _runtime.HeldInputsChanged += UpdateSessionHolds;
        return _rendererSwap;
    }

    private void UpdateSessionHolds() => _rendererSwap?.UpdateHolds(page =>
        _presentationPages.TryGetValue(page, out var entry) && entry.Owner is { } owner && _runtime.HoldsInput(owner));

    public bool TryAttachSessionView(string pageId, long revision)
        => GameMainThread.Invoke(() => _rendererSwap?.TryAttachSessionView(pageId, revision) == true);

    public (string State, string? Reason,
        (string Listen, string Token, string CertificateHash, string RootSize, int StreamVersion)? Snapshot) RendererStatus
    {
        get
        {
            var published = Volatile.Read(ref _rendererPublication);
            var snapshot = published.Snapshot;
            return (published.State, published.Reason, snapshot is null ? null
                : (snapshot.Listen, snapshot.Token, snapshot.CertificateHash, snapshot.RootSize, snapshot.StreamVersion));
        }
    }

    private readonly SessionRenderer _sessionRenderer = new();
    public SessionRenderer SessionRenderer => _sessionRenderer;

    public SessionPublication SessionPublication
    {
        get
        {
            var p = Volatile.Read(ref _rendererPublication);
            var s = p.Snapshot;
            return new(p.State, p.Ready, p.Width, 1080, p.Epoch, p.Revision, s?.SessionId, s?.ShaderMode,
                s is null ? null : (s.Listen, s.Token, s.CertificateHash, s.RootSize, s.StreamVersion));
        }
    }

    public bool SupportsSelfRenderStream => RenderStreamSelf.Enabled;
    private static readonly string SelfRenderStreamRoute = Guid.NewGuid().ToString("N");
    public bool SupportsRenderStreamRelay => true;
    public string? RenderStreamSeatRoute => IsHeadlessClient
        ? Environment.GetEnvironmentVariable(SeatBrowserPipe.RouteEnvironmentVariable)
        : SupportsSelfRenderStream ? SelfRenderStreamRoute : null;

    private sealed record PresentationPage(string? Owner, bool Watch, bool? Stream, double? Aspect, long ReleasedOrder = 0);
    private long _presentationReleaseOrder;
    private readonly ConcurrentDictionary<string, PresentationPage> _presentationPages = new(StringComparer.Ordinal);
    public (long Epoch, bool Ready, int Width, int Height) PresentationStatus
    {
        get { var p = Volatile.Read(ref _rendererPublication); return (p.Epoch, p.Ready, p.Width, 1080); }
    }

    public (long Epoch, bool Ready, int Width, int Height, long Revision) PresentationStatusWithRevision
    {
        get { var p = Volatile.Read(ref _rendererPublication); return (p.Epoch, p.Ready, p.Width, 1080, p.Revision); }
    }
    public long PresentationRevision => Volatile.Read(ref _rendererPublication).Revision;
    public string? StreamSessionId => Volatile.Read(ref _rendererPublication).Snapshot?.SessionId;

    public void ClaimPresentationPage(string pageId, string owner)
    {
        if ((!IsHeadlessClient && !SupportsSelfRenderStream) || _rendererDisposed) return;
        GameMainThread.Invoke(() =>
        {
            if (_rendererDisposed) return false;
            if (_presentationPages.TryGetValue(pageId, out var prior))
            {
                if (prior.Owner is { } previous && previous != owner)
                {
                    try { _runtime.ReleaseInput(previous); }
                    catch (Exception exception) { _log($"replaced page input cancellation failed: {exception.GetType().Name}"); }
                }
                _presentationPages[pageId] = prior with { Owner = owner, ReleasedOrder = 0 };
            }
            else _presentationPages[pageId] = new(owner, false, null, null);
            return true;
        });
    }

    public bool IsPresentationPageOwner(string pageId, string owner)
        => !_rendererDisposed && _presentationPages.TryGetValue(pageId, out var page) && page.Owner == owner;

    public void UpdatePresentationPage(string pageId, string owner, bool watch, bool? stream, double? aspect)
    {
        if ((!IsHeadlessClient && !SupportsSelfRenderStream) || _rendererDisposed) return;
        GameMainThread.Invoke(() =>
        {
            if (_rendererDisposed) return false;
            _presentationPages.TryGetValue(pageId, out var prior);
            // A new connection claims the page with a null choice; stale callbacks cannot claim it back.
            if (prior is null || prior.Owner != owner) return false;
            var page = new PresentationPage(owner, watch, stream ?? prior.Stream,
                stream is null ? prior.Aspect : aspect);
            _presentationPages[pageId] = page;
            if (!GetRendererSwap().UpdatePage(pageId, page.Stream, page.Watch, page.Aspect, stream is not null))
                _presentationPages[pageId] = prior;
            return true;
        });
    }

    public void ReleasePresentationPage(string pageId, string owner)
    {
        if ((!IsHeadlessClient && !SupportsSelfRenderStream) || _rendererDisposed) return;
        GameMainThread.Invoke(() =>
        {
            if (_presentationPages.TryGetValue(pageId, out var page) && page.Owner == owner)
            {
                _presentationPages[pageId] = page with { Owner = null, Watch = false, ReleasedOrder = ++_presentationReleaseOrder };
                _rendererSwap?.Release(pageId);
                // Keep recent reconnect preferences without retaining every page for the seat's lifetime.
                var retired = _presentationPages.Where(p => p.Value.Owner is null).OrderByDescending(p => p.Value.ReleasedOrder)
                    .Skip(RenderStreamSwap.MaxRetainedPages).Select(p => p.Key).ToArray();
                foreach (var id in retired) _presentationPages.TryRemove(id, out _);
            }
            return true;
        });
    }

    public bool MirrorRestoreComplete => Volatile.Read(ref _rendererPublication).MirrorRestoreComplete;

    public bool WantsRenderStream(string pageId)
        => Array.IndexOf(Volatile.Read(ref _rendererPublication).WantingPages, pageId) >= 0;

    public void RequestRenderer(string pageId, bool wantsStream, double? aspect)
    {
        if ((!IsHeadlessClient && !SupportsSelfRenderStream) || _rendererDisposed) return;
        GameMainThread.Invoke(() =>
        {
            if (_rendererDisposed) return false;
            GetRendererSwap().Request(pageId, wantsStream, aspect);
            return true;
        });
    }

    public void ReleaseRenderer(string pageId)
    {
        if ((!IsHeadlessClient && !SupportsSelfRenderStream) || _rendererDisposed) return;
        GameMainThread.Invoke(() => { _rendererSwap?.Release(pageId); return true; });
    }

    private void PublishRenderer()
    {
        var swap = _rendererSwap!;
        if (swap.PresentationEpoch != _rendererPublication.Epoch || swap.PresentationRevision != _rendererPublication.Revision)
        {
            try { _runtime.CancelInjectedInput(); }
            catch (Exception exception) { _log($"presentation input cancellation failed: {exception.GetType().Name}"); }
        }
        Volatile.Write(ref _rendererPublication, new(swap.State, swap.Reason, swap.Snapshot, swap.WantingPages, swap.MirrorRestoreComplete,
            swap.PresentationEpoch, swap.PresentationReady, swap.PresentationWidth, swap.PresentationRevision));
        RendererChanged?.Invoke();
    }

    // Called on the main thread before capture teardown; pending swap callbacks cannot re-arm.
    internal void StopRenderer()
    {
        _rendererDisposed = true;
        _runtime.HeldInputsChanged -= UpdateSessionHolds;
        _rendererSwap?.Dispose();
    }

    public IDisposable SubscribeRendererChanged(Action handler)
    {
        RendererChanged += handler;
        return new RendererSubscription(this, handler);
    }

    private sealed class RendererSubscription(HotReloadableBrowserServerHost owner, Action handler) : IDisposable
    {
        private HotReloadableBrowserServerHost? _owner = owner;
        public void Dispose()
        {
            var host = Interlocked.Exchange(ref _owner, null);
            if (host is not null) host.RendererChanged -= handler;
        }
    }

    internal Action CaptureFirstUse { get; set; } = RenderStreamSelf.CouchUsed;

    public Action<int, long> CreateBrowserDemandReporter()
    {
        var report = _browserDemand.CreateReporter();
        return (count, generation) =>
        {
            if (count > 0 && !IsHeadlessClient) CaptureFirstUse();
            report(count, generation);
        };
    }

    /// <summary>
    /// The seat manager's owned-seat count, fanned out to its two consumers. The tripwire hears first: the hosting
    /// tracker starts supervising as soon as it is told, and that must already be demand.
    /// </summary>
    internal void ReportOwnedSeatDemand(int count, long generation)
    {
        _zeroClientSeatDemand(count, generation);
        _connectionHosting?.SetOwnedSeatDemand(count, generation);
    }

    /// <summary>Whether the hosting tracker is currently supervising (test and diagnostics read).</summary>
    internal bool IsHostingSupervisionActive => _connectionHosting?.IsMonitoring == true;

    public object RuntimeHost => _runtime;

    public object? HeadlessManager => _headlessManager;

    public string StaticRoot { get; }

    public string? ResourceCacheRoot { get; }

    public bool IsHeadlessClient => CouchCoopMod.IsHeadlessClient;

    public Uri? BaseUri { get; private set; }

    public bool IsRunning => (_listener is not null || _seatPipe is not null) && BaseUri is not null;

    /// <summary>
    /// The host browser port when TLS is enabled, or <c>0</c> before the certificate is ready.
    /// </summary>
    /// <remarks>
    /// HTTP and HTTPS share the port actually bound by the host's one TCP listener.
    /// </remarks>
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

    Task<int?> IHotDirectIpHttpsHost.PrepareDirectIpSeatAsync(int port, string address, CancellationToken token)
        => IPAddress.TryParse(address, out var ip)
            ? PrepareDirectIpSeatAsync?.Invoke(port, ip, token) ?? Task.FromResult<int?>(null)
            : Task.FromResult<int?>(null);
    Task<int?> IHotDirectIpHttpsHost.EnableDirectIpSeatAsync(string bundle, string address, string ca, int hostPort, CancellationToken token)
        => EnableDirectIpSeatAsync?.Invoke(new(bundle, address, ca, hostPort), token) ?? Task.FromResult<int?>(null);
    Task<bool> IHotDirectIpHttpsHost.RefreshDirectIpSeatMaterialAsync(string bundle, string address, string ca, int hostPort, CancellationToken token)
        => RefreshDirectIpSeatMaterialAsync?.Invoke(new(bundle, address, ca, hostPort), token) ?? Task.FromResult(false);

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


    public void Log(string message) => _log(message);

    /// <summary>
    /// Enable TLS on the running HTTP listener. Best-effort and idempotent.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="StartAsync"/> on purpose. Certificate acquisition is a network round-trip
    /// that must NEVER delay the browser server coming up, so the host starts HTTP first and calls this
    /// later, once <see cref="SecureOriginCertificates"/> has an answer.
    /// </remarks>
    public bool TryStartSecureListener(SecureOriginCertificates certificates, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(certificates);

        if (_secureListener.IsHostnameRunning)
        {
            return true;
        }

        if (_listener is null || BaseUri is null || certificates.Certificate is null)
        {
            return false;
        }

        if (cancellationToken.IsCancellationRequested ||
            !_secureListener.TryEnable(certificates.Certificate, certificates.Intermediates))
        {
            return false;
        }

        // Published so the /secure-port route can report it: a HOST that redirects a TLS viewer to this
        // instance has no other way to learn the port we actually walked to.
        SecureOriginEndpoint.Publish(BaseUri.Port);
        _log($"secure-origin listening port={BaseUri.Port}");
        return true;
    }

    // The stream is already decrypted; this finds the live generation and hands it the stream.
    //
    // A generation that predates the secure origin (any hot-reloaded logic assembly, whose
    // ICouchCoopHotGeneration comes from the shared contracts assembly and therefore cannot know about
    // streams) is answered honestly with 503 rather than being handed a socket it would try to re-read from
    // scratch. Hot-reload is a development path; the shipped built-in generation implements the stream seam.
    private async Task DispatchSecureClientCoreAsync(TcpClient client, Stream stream, CancellationToken cancellationToken)
    {
        ICouchCoopHotGeneration? generation;
        lock (_generationGate)
        {
            generation = _generation;
        }

        _dispatchGeneration.Value = generation;
        if (generation is BuiltInBrowserServerGeneration builtIn)
        {
            await builtIn.ServeAsync(
                stream,
                isSecure: true,
                (client.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (generation is ICouchCoopAddressedStreamGeneration addressedGeneration)
        {
            await addressedGeneration.ServeAsync(stream, true,
                (client.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (generation is ICouchCoopStreamGeneration streamGeneration)
        {
            await streamGeneration.ServeAsync(stream, isSecure: true, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.ServiceUnavailable,
                generation is null ? "hot-reload-generation-unavailable" : "secure-origin-unsupported-generation",
                generation is null
                    ? "The CouchCoop browser server generation has not loaded yet."
                    : "The active hot-reload generation cannot serve the secure origin; use the plain-HTTP address.",
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    // A hot-reload GENERATION SWAP is not a restart: the listener, the port and every open socket survive
    // it. Anything this class reports as a start or a stop would therefore be describing an event that did
    // not happen to anyone holding a connection.
    public async Task<Uri> StartAsync(CancellationToken cancellationToken = default)
    {
        if ((_listener is not null || _seatPipe is not null) && BaseUri is not null)
        {
            return BaseUri;
        }

        if (IsHeadlessClient && Environment.GetEnvironmentVariable(SeatBrowserPipe.NameEnvironmentVariable) is not null)
        {
            _seatPipe = SeatBrowserPipe.StartFromEnvironment(DispatchPipeClientAsync,
                body => HeadlessClientNameSync.Running?.Accept(body) is not null)
                ?? throw new InvalidOperationException("The seat browser pipe was not configured.");
            BaseUri = new Uri("pipe://localhost/seat-browser");
            // The built-in browser generation is installed by the constructor, so the pipe can answer now.
            HeadlessConnectionReporter.PublishRelayReady();
            return BaseUri;
        }

        TcpListener listener;
        try
        {
            if (!IsHeadlessClient)
            {
                // The host has exactly one browser address. Walking to another port would make the QR
                // and configured firewall rule misleading, so a conflict is a startup error.
                if (_preferredPort is <= 0 or > ushort.MaxValue)
                    throw new InvalidOperationException($"Browser port {_preferredPort} is outside 1..65535.");
                cancellationToken.ThrowIfCancellationRequested();
                listener = new TcpListener(_bindAddress, _preferredPort);
                listener.Start();
            }
            else
                listener = HeadlessSeatPortGuard.Bind(_bindAddress, _preferredPort, IsHeadlessClient, cancellationToken);
        }
        catch (SeatPortUnavailableException failure)
        {
            // Names the cause to the host over the authenticated control channel, then terminates this process.
            // Never returns; the rethrow exists so the compiler (and a future non-exiting variant) sees a path.
            HeadlessSeatPortGuard.ReportAndExit(failure);
            throw;
        }
        catch (SocketException failure) when (!IsHeadlessClient)
        {
            var detail = $"Browser port {_preferredPort} on {_bindAddress} is occupied: {failure.SocketErrorCode}.";
            CouchCoop.Mod.Connections.ConnectionRegistry.Shared.ReportHostIssue(
                "host-browser-port-occupied", "The shared browser port is already in use.",
                "Free the configured browser port and restart the host.", detail, isWarning: false);
            throw new InvalidOperationException(detail, failure);
        }

        _listener = listener;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        BaseUri = new Uri($"http://{_bindAddress}:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        // Publish the host's bound port for tools that find the game by its user directory.
        BrowserPortFile.Publish(BaseUri.Port);
        // A direct seat reports its bound port to the host over the authenticated heartbeat.
        HeadlessConnectionReporter.PublishBrowserPort(BaseUri.Port);
        _acceptLoop = AcceptLoopAsync(_stop.Token);
        return BaseUri;
    }

    private async Task DispatchPipeClientAsync(Stream stream, bool isSecure, IPAddress remoteAddress,
        CancellationToken cancellationToken)
    {
        ICouchCoopHotGeneration? generation;
        lock (_generationGate) generation = _generation;
        _dispatchGeneration.Value = generation;
        if (generation is BuiltInBrowserServerGeneration builtIn)
            await builtIn.ServeAsync(stream, isSecure, remoteAddress, cancellationToken).ConfigureAwait(false);
        else if (generation is ICouchCoopAddressedStreamGeneration addressedGeneration)
            await addressedGeneration.ServeAsync(stream, isSecure, remoteAddress, cancellationToken).ConfigureAwait(false);
        else if (generation is ICouchCoopStreamGeneration streamGeneration)
            await streamGeneration.ServeAsync(stream, isSecure, cancellationToken).ConfigureAwait(false);
        else
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.ServiceUnavailable,
                "seat-generation-unavailable", "The player's game view is not ready.", cancellationToken).ConfigureAwait(false);
    }

    // Tunnels must preserve the authenticated address; legacy addressless generations fail closed.
    internal async Task ServeLanRtcAsync(Stream stream, IPAddress remoteAddress, CancellationToken token)
    {
        ICouchCoopHotGeneration? generation;
        lock (_generationGate) generation = _generation;
        ZeroClientGuard.ClientOpened();
        try
        {
            _dispatchGeneration.Value = generation;
            if (generation is BuiltInBrowserServerGeneration builtIn)
                await builtIn.ServeAsync(stream, false, remoteAddress, token).ConfigureAwait(false);
            else if (generation is ICouchCoopAddressedStreamGeneration addressed)
                await addressed.ServeAsync(stream, false, remoteAddress, token).ConfigureAwait(false);
            else
                await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.ServiceUnavailable,
                    "tunnel-generation-unavailable", "The active browser server cannot serve LAN tunnels.", token).ConfigureAwait(false);
        }
        finally { ZeroClientGuard.ClientClosed(); }
    }

    public async Task ReplaceGenerationAsync(
        ICouchCoopHotGeneration generation,
        int generationNumber,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);

        ICouchCoopHotGeneration? previous;
        int previousNumber;
        lock (_generationGate)
        {
            previous = _generation;
            previousNumber = _generationNumber;
            if (previous is not null) _runtime.OweReloadInputCancellation();
            _generation = generation;
            _generationNumber = generationNumber;
        }
        if (previous is not null) _runtime.PostReloadInputCancellation();
        // A generation swap keeps the pipe bound. Reassert readiness for the new browser generation.
        if (_seatPipe is not null) HeadlessConnectionReporter.PublishRelayReady();

        if (previous is not null)
        {
            await StopAndDisposeGenerationAsync(
                previous,
                new HotReloadShutdownContext("server-reload", generationNumber),
                cancellationToken).ConfigureAwait(false);
            _log($"hot-reload generation swapped previous={previousNumber} active={generationNumber}");
        }
        else
        {
            _log($"hot-reload generation activated active={generationNumber}");
        }
    }

    /// <summary>
    /// Send every attached browser a <c>server-reload</c> envelope carrying <paramref name="reason"/> and close
    /// its socket, WITHOUT tearing down the listener or the generation itself. Used as the headless instance's
    /// last gasp before it exits on a permanent host disconnect: the viewers learn why their view is going away
    /// (and can act on the reason) instead of only seeing a bare TCP close.
    /// <para>
    /// Reuses the hot-reload shutdown path deliberately — it is the one code path that already broadcasts to and
    /// closes every connection in order. Best-effort: a no-op when no generation is loaded, and safe to call from
    /// any thread.
    /// </para>
    /// </summary>
    public Task CloseConnectionsAsync(string reason, CancellationToken cancellationToken = default)
    {
        ICouchCoopHotGeneration? generation;
        int generationNumber;
        lock (_generationGate)
        {
            generation = _generation;
            generationNumber = _generationNumber;
        }

        return generation?.StopAsync(new HotReloadShutdownContext(reason, generationNumber), cancellationToken)
            ?? Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (IsHeadlessClient)
            GameMainThread.Invoke(() => { StopRenderer(); return true; });
        _inputGuardDemand(0, long.MaxValue);
        _zeroClientSeatDemand(0, long.MaxValue);
        _connectionHosting?.Dispose();
        _connectionHosting = null;
        if (_seatPipe is not null)
        {
            HeadlessConnectionReporter.PublishRelayStopped();
            await _seatPipe.DisposeAsync().ConfigureAwait(false);
            _seatPipe = null;
        }
        SecureOriginEndpoint.Publish(0);
        SecureOriginEndpoint.PublishDirectIp(0);
        _secureListener.Disable();

        _stop?.Cancel();
        _listener?.Stop();
        // Before the accept loop is awaited: from here nothing is served on that port, and a reader that trusted
        // a stale file would hang on a socket that will never answer.
        BrowserPortFile.Clear();

        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        ICouchCoopHotGeneration? generation;
        lock (_generationGate)
        {
            generation = _generation;
        }

        if (generation is not null)
        {
            await StopAndDisposeGenerationAsync(
                generation,
                new HotReloadShutdownContext("server-stop", _generationNumber),
                CancellationToken.None).ConfigureAwait(false);
            lock (_generationGate) _generation = null;
        }

        _headlessManager?.Dispose();
        _stop?.Dispose();
        _stop = null;
        _acceptLoop = null;
        _listener = null;
        BaseUri = null;
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        var listener = _listener ?? throw new InvalidOperationException("Server has not started.");
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            // Before admission, deliberately: even a connection our own limiter turns away proves that inbound
            // packets reach this listener, which is the single thing HostReachabilityWatch is asking about.
            //
            // AND THIS IS THE LOOP A REAL HOST RUNS. There are three accept loops carrying this call; the twin
            // in CouchCoopBrowserServer.StartAsync serves the standalone/test path that a shipped host never
            // reaches (the `_mirrorSeats` note at the top of that file records the last feature wired only
            // there and dead in production). While this third loop was missing it, every plain-HTTP arrival on
            // a shipped host was invisible to the watch: the 90s "no phone or browser has connected" row was
            // measured live, twice, behind a phone that had already made three inbound requests — which the
            // arrival log recorded, because ConnectionArrivalLog is written deeper, inside the generation's
            // request handling. A false "nobody can reach this host" is the exact wrong signal this whole
            // diagnostic exists to delete, so HostReachabilityAcceptLoopTests pins the call from outside.
            var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            CouchCoop.Mod.Connections.HostReachabilityWatch.Shared.NoteInboundConnection(remote);

            var lease = Admission.TryAcquireHttp(remote);
            if (lease is null)
            {
                client.Dispose();
                continue;
            }
            Admission.AttachHttp(client, lease);
            try
            {
                _ = Task.Run(() => DispatchAcceptedClientAsync(client, cancellationToken), CancellationToken.None);
            }
            catch
            {
                Admission.TakeAttachedHttp(client)?.Dispose();
                client.Dispose();
                throw;
            }
        }
    }

    private async Task DispatchAcceptedClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        ZeroClientGuard.ClientOpened();
        try
        {
            await _secureListener.ClassifyAndServeAsync(client, Admission, DispatchClientCoreAsync,
                DispatchSecureClientCoreAsync, cancellationToken).ConfigureAwait(false);
        }
        finally { ZeroClientGuard.ClientClosed(); }
    }

    private async Task DispatchClientCoreAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            ICouchCoopHotGeneration? generation;
            lock (_generationGate)
            {
                generation = _generation;
            }

            if (generation is null)
            {
                using var disposeClient = client;
                try
                {
                    await using var stream = client.GetStream();
                    await HttpResponseWriter.WriteJsonErrorAsync(
                        stream,
                        HttpStatusCode.ServiceUnavailable,
                        "hot-reload-generation-unavailable",
                        "The CouchCoop browser server generation has not loaded yet.",
                        cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                }

                return;
            }

            _dispatchGeneration.Value = generation;
            await generation.HandleClientAsync(client, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // A generation normally takes ownership of the attached lease. If it failed before doing so (or no
            // generation was active), reclaim it here so the listener's bounded task slot cannot leak.
            Admission.TakeAttachedHttp(client)?.Dispose();
        }
    }

    private static async Task StopAndDisposeGenerationAsync(
        ICouchCoopHotGeneration generation,
        HotReloadShutdownContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            await generation.StopAsync(context, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await generation.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class BuiltInBrowserServerGeneration(HotReloadableBrowserServerHost host)
        : ICouchCoopHotGeneration, ICouchCoopStreamGeneration
    {
        private readonly CouchCoopBrowserServer _server = new(
            new StaticSpaFileProvider(host.StaticRoot),
            new CachedSpirectlAssetHttpAdapter(new SpirectlAssetHttpAdapter(host._runtime.Assets, host._runtime), new SpirectlAssetBinaryCache()),
            new BrowserStateEnvelopeFactory(host._runtime),
            resourceCacheRoot: host.ResourceCacheRoot,
            headlessManager: host._headlessManager,
            isHeadlessClient: host.IsHeadlessClient,
            log: host.Log,
            admission: host.Admission,
            onBrowserDemandChanged: host.CreateBrowserDemandReporter(),
            requestSecureOrigin: host._requestSecureOrigin,
            rendererSwapHost: host)
        {
            PrepareDirectIpSeatAsync = (port, address, token) => host.PrepareDirectIpSeatAsync?.Invoke(port, address, token) ?? Task.FromResult<int?>(null),
            RefreshDirectIpSeatMaterialAsync = (request, token) => host.RefreshDirectIpSeatMaterialAsync?.Invoke(request, token) ?? Task.FromResult(false),
            EnableDirectIpSeatAsync = (request, token) => host.EnableDirectIpSeatAsync?.Invoke(request, token) ?? Task.FromResult<int?>(null),
        };

        public string DescribeOverlayLayoutJson()
            => string.Empty;

        public Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
            => _server.HandleClientAsync(client, cancellationToken);

        public Task ServeAsync(Stream stream, bool isSecure, CancellationToken cancellationToken)
            => _server.ServeAsync(stream, isSecure, cancellationToken);

        public Task ServeAsync(Stream stream, bool isSecure, IPAddress remoteAddress, CancellationToken cancellationToken)
            => _server.ServeAsync(stream, isSecure, remoteAddress, cancellationToken);

        public Task StopAsync(HotReloadShutdownContext context, CancellationToken cancellationToken)
            => _server.StopGenerationAsync(context.Reason, cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await _server.StopGenerationAsync("built-in-generation-dispose").ConfigureAwait(false);
        }
    }
}
