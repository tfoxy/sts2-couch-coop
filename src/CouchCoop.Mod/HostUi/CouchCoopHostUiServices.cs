using System.Net;
using System.Net.Sockets;
using CouchCoop.Mod.Localization;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Server.LanRtc;
using CouchCoop.MirrorProtocol.Discovery;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.HostUi;

public sealed partial class CouchCoopHostUiServices : IAsyncDisposable
{
    public const string BrowserServerUnavailableCode = "browser-server-unavailable";
    public const string HostUiStartupFailedCode = "host-ui-startup-failed";
    public const string HostUiStartupDisposeFailedCode = "host-ui-startup-dispose-failed";
    public const string HostUiOverlayStartupFailedCode = "host-ui-overlay-startup-failed";
    public const string NoAdvertisableHostAddressCode = "no-advertisable-host-address";

    // Advertised in the discovery reply when there is no LAN address at all. See the comment at its use site.
    public const string DiscoveryFallbackHost = "127.0.0.1";

    private readonly CouchCoopRuntimeHost _runtime;
    private readonly string _staticRoot;
    private readonly IPAddress _bindAddress;
    private readonly int _preferredPort;
    private readonly Action<string> _log;
    private readonly LobbySupportCheckpoints? _checkpoints;
    private readonly bool _deferDiscoveryServices;
    private readonly Func<SecureOriginCertificates> _createCertificates;
    private readonly List<CouchCoopHostUiDiagnostic> _diagnostics = [];
    private readonly object _discoveryGate = new();
    private HotReloadableBrowserServerHost? _browserServer;
    private HostDiscoveryResponder? _discovery;
    private MdnsResponder? _mdns;
    private HostAnnouncer? _announcer;
    private readonly bool _announceToPlayers;
    /// <summary>Test seam; null takes the announcer's handle from the host library.</summary>
    internal Func<IAnnouncerHandle?>? AcquireAnnouncerHandle { get; set; }
    internal HostAnnouncer? Announcer
    {
        get { lock (_discoveryGate) return _announcer; }
    }
    private LanRtcHost? _lanRtc;
    internal string? LanRtcIdentityStorageRoot { get; set; }
    internal LanRtcModuleFactory? CreateLanRtcModule { get; set; }
    /// <summary>Test seam; null reads <see cref="LanRtcHost.EnableEnvironmentVariable"/>.</summary>
    internal bool? LanRtcEnabled { get; set; }
    private SecureOriginCertificates? _secureCertificates;
    private CouchCoopHostUiSnapshot _snapshot = CouchCoopHostUiSnapshot.Unavailable([]);

    // The URIs StartAsync resolved, kept so a DEFERRED discovery start can answer with exactly the same
    // addresses the listener and the QR already agreed on. Null until StartAsync has bound.
    private Uri? _listenerBaseUri;
    private Uri? _joinBaseUri;
    private bool _discoveryStarted;
    private bool _discoveryRequested;
    private long _discoveryGeneration;
    // Guarded by _discoveryGate.
    private bool _reportedNoForwarding;
    private CancellationTokenSource? _discoveryStop;
    private Task _discoveryTeardown = Task.CompletedTask;
    private Task _discoveryNetworkTeardown = Task.CompletedTask;
    private Task _secureOriginTask = Task.CompletedTask;
    private Task _discoveryStartup = Task.CompletedTask;

    internal Task DiscoveryServicesReady
    {
        get { lock (_discoveryGate) return _discoveryStartup; }
    }

    internal bool DiscoveryServicesRunning
    {
        get { lock (_discoveryGate) return _discoveryStarted; }
    }

    // Available only while discovery services own the browser-port UDP bind. Its lifetime follows those services.
    public BrowserPortUdpSocket? BrowserPortUdpSocket
    {
        get { lock (_discoveryGate) return _discovery?.UdpSocket; }
    }

    /// <param name="deferDiscoveryServices">
    /// When <see langword="true"/>, <see cref="StartAsync"/> brings up ONLY the browser listener and leaves
    /// the LAN discovery responder, the mDNS name and the announcements for
    /// <see cref="StartDiscoveryServices"/>. See that method for why.
    /// <para>
    /// Defaults to <see langword="false"/> so every existing caller — the test suites, the hosted harness,
    /// and a headless SEAT, which is spawned only when co-op is already in use and enables its secure
    /// listener on demand when a TLS viewer needs it.
    /// </para>
    /// </param>
    /// <param name="announceToPlayers">
    /// Whether the discovery services also announce this PC on the LAN (<see cref="HostAnnouncer"/>). Off unless
    /// asked for, so that no test or harness broadcasts, and never asked for by a headless seat.
    /// </param>
    public CouchCoopHostUiServices(
        CouchCoopRuntimeHost runtime,
        string? staticRoot = null,
        IPAddress? bindAddress = null,
        int preferredPort = 13337,
        Action<string>? log = null,
        bool deferDiscoveryServices = false,
        LobbySupportCheckpoints? checkpoints = null,
        Func<SecureOriginCertificates>? createCertificates = null,
        bool announceToPlayers = false)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _staticRoot = staticRoot ?? DefaultStaticRoot();
        _bindAddress = bindAddress ?? IPAddress.Any;
        _preferredPort = preferredPort;
        _log = log ?? CouchCoopLog.Stderr;
        _deferDiscoveryServices = deferDiscoveryServices;
        _announceToPlayers = announceToPlayers;
        _checkpoints = checkpoints;
        _createCertificates = createCertificates ?? (() => new SecureOriginCertificates(log: _log));
    }

    public CouchCoopHostUiSnapshot Snapshot => _snapshot with { DirectIpHttps = _directIpService?.State };

    public async Task<CouchCoopHostUiSnapshot> StartAsync(CancellationToken cancellationToken = default)
    {
        if (_browserServer?.IsRunning == true)
        {
            return _snapshot;
        }

        _diagnostics.Clear();
        _browserServer = new HotReloadableBrowserServerHost(
            _runtime,
            _staticRoot,
            _bindAddress,
            _preferredPort,
            log: _log,
            requestSecureOrigin: RequestSecureOrigin);

        try
        {
            var listenerBaseUri = await _browserServer.StartAsync(cancellationToken).ConfigureAwait(false);
            if (listenerBaseUri.Scheme == "pipe")
            {
                // A shared-mode seat serves browser streams only through its private pipe. It has no
                // browser URL to advertise and no discovery or certificate listener to start. Keep the
                // server alive for the relay and return before UriBuilder sees a URI with Port == -1.
                _snapshot = new CouchCoopHostUiSnapshot(
                    Available: false, JoinBaseUri: null, ListenerBaseUri: listenerBaseUri, Diagnostics: []);
                return _snapshot;
            }
            var joinBaseUri = TryCreateAdvertisedJoinBaseUri(listenerBaseUri);
            if (joinBaseUri is null)
            {
                AddDiagnostic(NoAdvertisableHostAddressCode, "No LAN-reachable host address was available for the browser server.");
                _log($"host-discovery falling back to {DiscoveryFallbackHost} — no LAN address to advertise");
                // B2: the server IS up, so this is a warning rather than a failure — a phone on the same
                // machine can still reach it, and the QR dialog still offers the `.local` name.
            }

            _snapshot = new CouchCoopHostUiSnapshot(
                Available: joinBaseUri is not null,
                JoinBaseUri: joinBaseUri,
                ListenerBaseUri: listenerBaseUri,
                Diagnostics: [.. _diagnostics]);

            _listenerBaseUri = listenerBaseUri;
            _joinBaseUri = joinBaseUri;
            InitializeDirectIpHttps();
            _checkpoints?.HostBrowserListener(available: true);

            if (!_deferDiscoveryServices)
            {
                StartDiscoveryServices();
            }

            if (joinBaseUri is not null)
            {
                _log($"browser server available url={joinBaseUri}");
                // B1: the ADVERTISED url, never the wildcard the listener bound — this is a line a host may
                // read out loud to somebody typing it into a phone.
            }
        }
        catch (Exception exception) when (exception is SocketException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            CouchCoop.Mod.Connections.ConnectionRegistry.Shared.ReportHostIssue("host-service-failed",
                "The browser connection service could not start.", "Restart the game. If the service still fails, copy this report.", exception.ToString());
            AddDiagnostic(BrowserServerUnavailableCode, "The browser server could not be started.", exception.GetType().Name);
            // B3: THE event this whole panel exists for. It is also why the panel's gate is IsHostLobby and
            // not ShouldShow — a host with no listener has no QR either, and would otherwise see nothing at
            // all on the one screen where the failure matters.
            _snapshot = CouchCoopHostUiSnapshot.Unavailable([.. _diagnostics]);
            _checkpoints?.HostBrowserListener(available: false);
            await DisposeBrowserServerAsync().ConfigureAwait(false);
        }

        return _snapshot;
    }

    /// <summary>
    /// Bring up the LAN discovery responder and the <c>.local</c> mDNS name. Certificate acquisition is
    /// deliberately deferred until a player selects the secure QR method or a TLS viewer needs a seat.
    /// Safe to call repeatedly and from any thread; each hosting session starts the services once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// WHY THIS IS NOT PART OF <see cref="StartAsync"/> ANY MORE. These network services used to start at
    /// mod init — so a player who
    /// installed the mod and never opened a co-op lobby still had a multicast socket parsing every mDNS
    /// datagram on their LAN, a UDP responder, and a 30s interface re-enumeration for the whole session. None
    /// of that is needed until
    /// somebody is actually about to hand out a join address, and that moment has a name: a HOST lobby on
    /// screen. <c>CouchCoopQrHostPanelController.HostLobbyPresented</c> is the trigger.
    /// </para>
    /// <para>
    /// The browser LISTENER deliberately stays in <see cref="StartAsync"/>. It is a parked
    /// <c>AcceptTcpClientAsync</c> that costs nothing while idle, it is the "idle server" the product accepts,
    /// and the port file plus every QA harness expect the port to exist from launch.
    /// </para>
    /// <para>
    /// Leaving the lobby for a run keeps discovery alive, including while seats are detached. Only the
    /// end of hosting stops these services. The browser listener remains available for HTTP and ready TLS;
    /// they have no periodic discovery work and may still serve browsers showing the connection screen.
    /// </para>
    /// <para>
    /// No-op when the listener never bound: with no <c>_listenerBaseUri</c> there is no port to advertise,
    /// and a discovery reply pointing at nothing is worse than none.
    /// </para>
    /// </remarks>
    public void StartDiscoveryServices()
    {
        lock (_discoveryGate)
        {
            if (_discoveryRequested || _listenerBaseUri is null) return;
            _discoveryRequested = true;
            var generation = ++_discoveryGeneration;
            if (_discoveryNetworkTeardown.IsCompleted)
            {
                StartDiscoveryServicesCore(generation);
                _discoveryStartup = Task.CompletedTask;
            }
            else
            {
                // A previous mDNS goodbye must finish before the new session announces the same name.
                // Completion wakes this directly; no polling interval is added to startup or input.
                _discoveryStartup = RestartDiscoveryAfterTeardownAsync(generation, _discoveryNetworkTeardown);
            }
        }
    }

    private async Task RestartDiscoveryAfterTeardownAsync(long generation, Task teardown)
    {
        await teardown.ConfigureAwait(false);
        lock (_discoveryGate)
        {
            if (_discoveryRequested && generation == _discoveryGeneration && _listenerBaseUri is not null)
                StartDiscoveryServicesCore(generation);
        }
    }

    // Called only under _discoveryGate, so publication cannot race an end-of-hosting transition.
    private void StartDiscoveryServicesCore(long generation)
    {
        var listenerBaseUri = _listenerBaseUri!;
        var joinBaseUri = _joinBaseUri;
        _discoveryStarted = true;
        _discoveryStop = new CancellationTokenSource();

        // Answer LAN host-discovery probes on the SAME numeric port the TCP listener chose (port-walk
        // parity). The reply is connect-ready — the advertised LAN IPv4 the QR already computed + the real port
        // + this machine's name. A bind failure logs `host-discovery-unavailable` and leaves the host unharmed.
        //
        // The fallback host used to be `listenerBaseUri.Host`, which in this branch is ALWAYS the
        // wildcard the listener bound ("0.0.0.0"/"::") — joinBaseUri is only null when the listener is
        // wildcard-bound and no LAN address was found. The Godot client uses reply.Host verbatim as a connect
        // target (ConnectScreen fills "{Host}:{Port}" into the address field), so we were advertising a
        // tappable row that can never connect. Loopback is the honest answer instead: a host with no LAN
        // address is unreachable from off-box by definition, so the only prober that can still reach us is on
        // THIS machine — and 127.0.0.1 is exactly right for it. The lobby QR stays `Available: false` with the
        // `no-advertisable-host-address` diagnostic; we do not paint loopback onto a QR a phone might scan.
        HostDiscoveryReply Reply() => new(
            joinBaseUri?.Host ?? DiscoveryFallbackHost,
            listenerBaseUri.Port,
            joinBaseUri?.ToString(),
            Environment.MachineName,
            HostDiscovery.ProtocolVersion);
        _discovery = new HostDiscoveryResponder(listenerBaseUri!.Port, Reply, _log);

        // The same facts as the replies, so that both say one thing about this PC.
        if (_announceToPlayers)
        {
            // This runs on the game thread: the announcer's own thread builds the request.
            var settingsDirectory = _discovery.SettingsDirectory;
            _announcer = new HostAnnouncer(AcquireAnnouncerHandle ?? HostAnnouncer.FromLibrary,
                () => HostDiscoveryResponder.ConfigureRequest(Reply(), settingsDirectory), _log,
                state => Connections.ConnectionRegistry.Shared.SetDeviceTrouble(HostAnnouncer.ReadTrouble(state)),
                Connections.HostReachabilityWatch.Shared,
                Connections.ConnectionRegistry.Shared.EndDeviceTrouble);
        }

        // Session clients reach their seats through this socket while the host's choice says so, live changes included.
        if (_browserServer is { IsHeadlessClient: false })
        {
            SessionWebTransportStore.Changed += OnSessionWebTransportChanged;
            ApplySessionWebTransport();
        }

        if (_browserServer is { IsHeadlessClient: false } server &&
            joinBaseUri is not null && IPAddress.TryParse(joinBaseUri.Host, out var rtcAddress))
        {
            if (LanRtcEnabled ?? LanRtcHost.EnabledByEnvironment())
                _lanRtc = LanRtcHost.TryStart(new IPEndPoint(rtcAddress, listenerBaseUri.Port), _discovery.UdpSocket,
                    server.ServeLanRtcAsync, _log, LanRtcIdentityStorageRoot, CreateLanRtcModule);
            else
                _log($"LAN RTC off; set {LanRtcHost.EnableEnvironmentVariable}=1 to advertise the Website tunnel.");
        }

        // Publish `<machine>.local` ourselves. The QR dialog's default row is that name, and until now
        // we only PREDICTED that the OS would publish it — true for avahi/Bonjour, false on a stock Windows
        // box (no `.local` responder at all, and Environment.MachineName is the NetBIOS name, so even a
        // Bonjour install may publish a DIFFERENT string than the QR shows). Feeding the responder the exact
        // output of QrHostOptions.ToMdnsHostName makes the published name byte-identical to the rendered one.
        //
        // The fallback address is only used when a query's arrival interface is indeterminate; it is the
        // same ranked LAN IPv4 the QR advertises, so the two can never disagree. Any socket failure leaves
        // the responder inert (see MdnsResponder) — the QR's literal-IP rows are unaffected.
        _mdns = new MdnsResponder(
            QrHostOptions.ToMdnsHostName(Environment.MachineName),
            joinBaseUri is not null && IPAddress.TryParse(joinBaseUri.Host, out var advertisedAddress)
                ? advertisedAddress
                : null,
            _log);

        // Keep the secure link visible, but do not acquire its certificate until its row is explicitly
        // selected. The host's browser listener and the LAN-only discovery paths are already available.
        if (_browserServer?.SecurePort > 0 && _secureCertificates is not null)
        {
            _snapshot = _snapshot with
            {
                SecurePort = _browserServer.SecurePort,
                SecureDomain = _secureCertificates.Domain,
                SecureUnavailableReason = null,
            };
        }
        else
        {
            _snapshot = _snapshot with
            {
                SecureDomain = LocalIpCoCertificateProvider.DefaultDomain,
                SecureUnavailableReason = SecureOriginCertificates.Enabled
                    ? CouchCoopSecureText.Idle
                    : CouchCoopSecureText.Disabled(SecureOriginCertificates.EnabledEnvironmentVariable),
            };
        }

        // On macOS, start the "bound but unreachable" clock HERE and nowhere else. The listener itself came up
        // at mod init and stays up for the whole process, so a threshold measured from the bind would warn every
        // player who launched the game and never opened a co-op lobby. `_deferDiscoveryServices` is true only for
        // the windowed host, and in that mode this method runs only once a HOST LOBBY is on screen — which is
        // the first moment "nobody has connected" is worth saying out loud. A headless SEAT (deferred:false) is
        // never armed: its listener is reached by the host redirecting a browser to it, not by a phone.
        if (_deferDiscoveryServices)
        {
            Connections.HostReachabilityWatch.Shared.Arm(joinBaseUri?.ToString() ?? listenerBaseUri.ToString());
        }

        _log("host discovery services started (lan discovery + mdns)");
    }

    private void OnSessionWebTransportChanged(SessionWebTransportMode _)
    {
        lock (_discoveryGate) ApplySessionWebTransport();
    }

    // Called only under _discoveryGate. Reads the mode in force, so late or reordered notices settle on it. Leaving
    // shared refuses new entries only: the socket stays on its port and serves the entries it has.
    private void ApplySessionWebTransport()
    {
        if (_discovery?.UdpSocket is not { } udp) return;
        if (SessionWebTransportStore.Current != SessionWebTransportMode.Shared)
        {
            udp.StopForwarding();
            return;
        }

        udp.StartForwarding();
        if (udp.Forwarder is not null || _reportedNoForwarding) return;
        _reportedNoForwarding = true;
        _log("host-ui diagnostic code=session-webtransport-unavailable detail=udp-port-not-bound");
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeBrowserServerAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Acquire the published wildcard certificate on explicit demand and enable TLS on the browser listener.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Fire-and-forget by design when called by the UI or the internal seat route. LAN-only play never calls
    /// this method, and failure only affects the secure QR row; the plain listener remains available.
    /// </para>
    /// <para>
    /// The snapshot is replaced as the request moves through checking, ready and unavailable. An open QR
    /// dialog observes those secure-origin changes and updates the selected row when setup completes.
    /// </para>
    /// </remarks>
    public Task RequestSecureOriginAsync()
    {
        lock (_discoveryGate)
        {
            if (_browserServer?.SecurePort > 0 && _secureCertificates is not null)
            {
                return Task.CompletedTask;
            }

            if (!SecureOriginCertificates.Enabled)
            {
                _snapshot = _snapshot with
                {
                    SecureUnavailableReason = CouchCoopSecureText.Disabled(SecureOriginCertificates.EnabledEnvironmentVariable),
                };
                return Task.CompletedTask;
            }

            if (!_discoveryStarted || _discoveryStop is null)
            {
                _snapshot = _snapshot with { SecureUnavailableReason = CouchCoopSecureText.SetupFailed };
                return Task.CompletedTask;
            }

            if (!_secureOriginTask.IsCompleted)
            {
                return _secureOriginTask;
            }

            var generation = _discoveryGeneration;
            var cancellationToken = _discoveryStop.Token;
            _snapshot = _snapshot with
            {
                SecureDomain = LocalIpCoCertificateProvider.DefaultDomain,
                SecureUnavailableReason = CouchCoopSecureText.Checking,
            };
            _secureOriginTask = StartSecureOriginAsync(_joinBaseUri, generation, cancellationToken);
            return _secureOriginTask;
        }
    }

    private Task StartSecureOriginAsync(Uri? joinBaseUri, long generation, CancellationToken cancellationToken)
    {
        if (!SecureOriginCertificates.Enabled)
        {
            _snapshot = _snapshot with
            {
                SecureUnavailableReason = CouchCoopSecureText.Disabled(SecureOriginCertificates.EnabledEnvironmentVariable),
            };
            return Task.CompletedTask;
        }

        // Nothing to derive a secure name from: the wildcard maps a dashed IPv4 label, so the fetch is
        // only worth a WAN round-trip when SOME adapter owns an address a phone could come back to. The
        // advertised address is checked first (cheap, and the common case), but it no longer decides
        // alone — the QR dialog offers a secure row PER ADAPTER, so a machine advertising a `.local`
        // name or an odd override still wants the certificate for its ordinary wifi adapter's row.
        var advertisedEligible = joinBaseUri is not null
            && IPAddress.TryParse(joinBaseUri.Host, out var advertised)
            && SecureOriginHost.IsSecureOriginEligible(advertised);
        if (!advertisedEligible
            && !QrHostOptions.BestPerAdapter(LanAddresses.Gather())
                .Any(candidate => SecureOriginHost.IsSecureOriginEligible(candidate.Address)))
        {
            _snapshot = _snapshot with { SecureUnavailableReason = CouchCoopSecureText.AddressIneligible };
            return Task.CompletedTask;
        }

        return Task.Run(async () =>
        {
            SecureOriginCertificates? certificates = null;
            var retained = false;
            try
            {
                certificates = _createCertificates();
                lock (_discoveryGate)
                {
                    if (generation != _discoveryGeneration || !_discoveryStarted || cancellationToken.IsCancellationRequested)
                        return;
                    _snapshot = _snapshot with { SecureDomain = certificates.Domain };
                }
                await certificates.StartAsync(cancellationToken).ConfigureAwait(false);
                lock (_discoveryGate)
                {
                    if (generation != _discoveryGeneration || !_discoveryStarted || cancellationToken.IsCancellationRequested)
                        return;
                    var status = certificates.Status;
                    if (!status.IsReady || _browserServer is null)
                    {
                        _snapshot = _snapshot with { SecureUnavailableReason = status.Text };
                        return;
                    }

                    if (_browserServer.TryStartSecureListener(certificates))
                    {
                        _secureCertificates = certificates;
                        retained = true;
                        _snapshot = _snapshot with
                        {
                            SecurePort = _browserServer.SecurePort,
                            SecureDomain = certificates.Domain,
                            SecureUnavailableReason = null,
                        };
                    }
                    else
                    {
                        _snapshot = _snapshot with { SecureUnavailableReason = CouchCoopSecureText.SetupFailed };
                    }
                }
            }
            catch (Exception exception)
            {
                lock (_discoveryGate)
                {
                    if (generation != _discoveryGeneration || !_discoveryStarted) return;
                    _snapshot = _snapshot with { SecureUnavailableReason = CouchCoopSecureText.SetupFailed };
                }
                _log($"host-ui diagnostic code={SecureOriginCertificates.UnavailableCode} "
                    + $"detail={exception.GetType().Name}: {exception.Message}");
            }
            finally
            {
                if (!retained) certificates?.Dispose();
            }
        });
    }

    public IHotServerHost? HotServerHost => _browserServer;

    private void RequestSecureOrigin()
    {
        _ = RequestSecureOriginAsync();
    }

    public Task ActivateHotReloadGenerationAsync(
        ICouchCoopHotGeneration generation,
        int generationNumber,
        CancellationToken cancellationToken = default)
        => _browserServer is null
            ? throw new InvalidOperationException("The browser server has not been started.")
            : _browserServer.ReplaceGenerationAsync(generation, generationNumber, cancellationToken);



    /// <summary>Stop hosting-only work after the hosting session ends, never on a viewer disconnect.</summary>
    public ValueTask StopDiscoveryServicesAsync()
    {
        lock (_discoveryGate)
        {
            _discoveryRequested = false;
            ++_discoveryGeneration;
            Connections.HostReachabilityWatch.Shared.Disarm();
            if (!_discoveryStarted) return new ValueTask(_discoveryTeardown);
            _discoveryStarted = false;
            SessionWebTransportStore.Changed -= OnSessionWebTransportChanged;
            var mdns = _mdns;
            var discovery = _discovery;
            var lanRtc = _lanRtc;
            _lanRtc = null;
            lanRtc?.Stop();
            var announcer = _announcer;
            _announcer = null;
            var stop = _discoveryStop;
            var secureTask = _secureOriginTask;
            _mdns = null;
            _discovery = null;
            _discoveryStop = null;
            _secureOriginTask = Task.CompletedTask;
            stop?.Cancel();
            // Dispose detached instances only. A late completion cannot touch a later session's fields.
            _discoveryNetworkTeardown = Task.WhenAll(DisposeOneAsync(mdns), DisposeOneAsync(announcer),
                DisposeLanRtcAndDiscoveryAsync(lanRtc, discovery));
            _discoveryTeardown = DisposeDiscoveryAsync(
                _discoveryNetworkTeardown, secureTask, stop, _discoveryTeardown);
            return new ValueTask(_discoveryTeardown);
        }
    }

    private async Task DisposeLanRtcAndDiscoveryAsync(LanRtcHost? lanRtc, HostDiscoveryResponder? discovery)
    {
        await DisposeOneAsync(lanRtc).ConfigureAwait(false);
        await DisposeOneAsync(discovery).ConfigureAwait(false);
    }

    private async Task DisposeDiscoveryAsync(Task networkTeardown, Task secureTask,
        CancellationTokenSource? stop, Task previousTeardown)
    {
        try
        {
            // A cancelled provider can finish late. Keep cleanup accounted for without delaying the
            // next session's LAN announcement or QR readiness behind an old WAN request.
            await Task.WhenAll(networkTeardown, secureTask, previousTeardown).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _log($"host discovery teardown failed: {exception.GetType().Name}: {exception.Message}");
        }
        finally { stop?.Dispose(); }
    }

    private async Task DisposeOneAsync(IAsyncDisposable? service)
    {
        if (service is null) return;
        try { await service.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception)
        {
            _log($"host discovery dispose failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private async ValueTask DisposeBrowserServerAsync()
    {
        if (_directIpService is not null)
        {
            if (ReferenceEquals(DirectIpHttpsSetup.Current, _directIpService)) DirectIpHttpsSetup.Current = null;
            await _directIpService.DisposeAsync().ConfigureAwait(false);
            _directIpService = null;
            _directIpAuthority = null;
        }
        lock (_discoveryGate)
        {
            _listenerBaseUri = null;
            _joinBaseUri = null;
        }
        await StopDiscoveryServicesAsync().ConfigureAwait(false);

        if (_browserServer is not null)
        {
            // Disables TLS too — its certificate context is owned by the browser server host.
            await _browserServer.DisposeAsync().ConfigureAwait(false);
            _browserServer = null;
        }

        _secureCertificates?.Dispose();
        _secureCertificates = null;
    }

    private Uri? TryCreateAdvertisedJoinBaseUri(Uri listenerBaseUri)
    {
        var advertisedHost = AdvertisedHostFor(listenerBaseUri.Host);
        return advertisedHost is null
            ? null
            : new UriBuilder(listenerBaseUri)
            {
                Host = advertisedHost,
                Path = "/",
                Query = string.Empty,
                Fragment = string.Empty
            }.Uri;
    }

    // The address-selection diagnostics — and only those — also go to godot.log through STS2's logger so the
    // lines carry the [INFO] tag and remain available after launcher-side stdio capture ends. A
    // ranked-candidate log precisely so that "it shows the wrong IP" is
    // falsifiable from a user's log, and it was unreadable in the field.
    //
    // Scoped to this one call site on purpose. `_log` is the shared sink for this class AND is handed to
    // HotReloadableBrowserServerHost + HostDiscoveryResponder, so repointing it would push per-request server and
    // discovery chatter into godot.log too. Startup address selection is a handful of lines, once.
    //
    // This method is unreachable from the test suite (address ranking runs solely for a WILDCARD-bound listener,
    // and every test binds loopback) — which is why CouchCoopLog's try/catch is enough: like GD.Print, an STS2
    // logger call outside an engine could fail hard, and nothing here is exercised without one. Do not call it
    // from a path the tests exercise.
    private void LogAddressSelection(string message)
    {
        _log(message);
        CouchCoop.Mod.Session.CouchCoopLog.Info(message);
    }

    private string? AdvertisedHostFor(string listenerHost)
    {
        // The env override is a safety valve: it wins over the ranking AND over an explicit bind address, because
        // its whole purpose is to rescue a machine whose topology we read wrong.
        if (LanAddressRanking.ReadAdvertisedHostOverride(LogAddressSelection) is { } overridden)
        {
            LogAddressSelection($"advertised-host override host={overridden} source={LanAddressRanking.AdvertisedHostEnvironmentVariable}");
            return overridden;
        }

        if (!IPAddress.TryParse(listenerHost, out var address))
        {
            return listenerHost;
        }

        if (!IPAddress.Any.Equals(address) && !IPAddress.IPv6Any.Equals(address))
        {
            return address.ToString();
        }

        return FindLanIpv4Address()?.ToString();
    }

    // Was "first IPv4 on the first Up, non-loopback interface" — pure enumeration order, which on a Windows
    // box with a mesh VPN installed advertises the unreachable 100.64/10 CGNAT address. Now ranked (see
    // LanAddressRanking): default gateway first, then ethernet > wifi > other, then range penalties.
    private IPAddress? FindLanIpv4Address()
    {
        var ranked = LanAddresses.Ranked(LogAddressSelection);
        if (ranked.Count == 0)
        {
            LogAddressSelection("lan-address none found");
            return null;
        }

        // Log the LOSERS too, not just the winner. "It shows the wrong IP" is otherwise unfalsifiable from a user's
        // log: this line set says exactly which addresses were on the table and what each one scored.
        for (var index = 0; index < ranked.Count; index++)
        {
            LogAddressSelection($"lan-address candidate rank={index} {LanAddressRanking.Describe(ranked[index])}");
        }

        return ranked[0].Address;
    }

    private void AddDiagnostic(string code, string message, string? detail = null)
    {
        var diagnostic = new CouchCoopHostUiDiagnostic(code, message, detail);
        _diagnostics.Add(diagnostic);
        _log($"host-ui diagnostic code={diagnostic.Code} detail={diagnostic.Detail ?? "none"}");
    }

    private static string DefaultStaticRoot()
    {
        var assemblyDirectory = Path.GetDirectoryName(typeof(CouchCoopHostUiServices).Assembly.Location);
        return Path.GetFullPath(Path.Combine(
            ResolvePayloadRoot(
                string.IsNullOrWhiteSpace(assemblyDirectory) ? AppContext.BaseDirectory : assemblyDirectory),
            "frontend"));
    }

    /// <summary>
    /// The payload root — the directory holding <c>frontend/</c> — given the directory THIS ASSEMBLY was
    /// loaded from.
    /// </summary>
    /// <remarks>
    /// The two are not always the same directory. A released payload carries the assemblies that differ
    /// between game builds under <c>lanes/&lt;floor version&gt;/</c> and the loader picks one at load time,
    /// while everything both lanes share — <c>frontend/</c> above all — ships ONCE at the payload root. So
    /// this assembly can be a level deeper than the files it serves, and resolving them beside itself would
    /// hand the browser a static root that does not exist.
    /// <para>
    /// A dev deploy (<c>scripts/build-local-mod.sh</c>) is flat and single-lane, so the two directories
    /// coincide and this returns its argument unchanged.
    /// </para>
    /// <para>
    /// The <c>lanes</c> name is duplicated from <c>CouchCoopLaneSelection.LanesDirectoryName</c> in the
    /// loader rather than shared: the loader is deliberately dependency-free and this assembly never
    /// references it. The packaged layout is pinned by <c>scripts/verify-release-archive.sh</c>, which is
    /// what stops the two spellings drifting apart unnoticed.
    /// </para>
    /// </remarks>
    internal static string ResolvePayloadRoot(string assemblyDirectory)
    {
        if (string.IsNullOrWhiteSpace(assemblyDirectory))
        {
            return assemblyDirectory;
        }

        var trimmed = assemblyDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(trimmed);
        if (string.IsNullOrEmpty(parent))
        {
            return assemblyDirectory;
        }

        // Only `<root>/lanes/<something>` is a lane directory. Comparing the PARENT's name rather than the
        // assembly directory's own keeps a mod installed under a path that merely contains a "lanes"
        // segment from being rewritten.
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetFileName(parent), "lanes", comparison))
        {
            return assemblyDirectory;
        }

        var payloadRoot = Path.GetDirectoryName(parent);
        return string.IsNullOrEmpty(payloadRoot) ? assemblyDirectory : payloadRoot;
    }
}

/// <param name="SecurePort">
/// The HTTP listener's bound port once TLS is ready, or <c>0</c> while the secure origin is unavailable.
/// </param>
/// <param name="SecureDomain">The active certificate provider's DNS suffix, e.g. <c>my.local-ip.co</c>.</param>
/// <param name="SecureUnavailableReason">
/// Semantic text explaining why the secure origin is not on offer, or <see langword="null"/> when it is.
/// The QR dialog resolves it under the disabled row in the active locale.
/// </param>
public sealed record CouchCoopHostUiSnapshot(
    bool Available,
    Uri? JoinBaseUri,
    Uri? ListenerBaseUri,
    IReadOnlyList<CouchCoopHostUiDiagnostic> Diagnostics,
    int SecurePort = 0,
    string? SecureDomain = null,
    CouchCoopText? SecureUnavailableReason = null,
    DirectIpHttpsState? DirectIpHttps = null)
{
    public static CouchCoopHostUiSnapshot Unavailable(IReadOnlyList<CouchCoopHostUiDiagnostic> diagnostics)
        => new(Available: false, JoinBaseUri: null, ListenerBaseUri: null, Diagnostics: diagnostics);

    /// <summary>
    /// The advertised LAN IPv4 the join URI carries, or <see langword="null"/> when the advertised
    /// host is not an IPv4 literal (a <c>.local</c> name or an operator override).
    /// </summary>
    public IPAddress? AdvertisedIpv4
        => JoinBaseUri is not null && IPAddress.TryParse(JoinBaseUri.Host, out var address) ? address : null;
}

public sealed record CouchCoopHostUiDiagnostic(string Code, string Message, string? Detail = null);
