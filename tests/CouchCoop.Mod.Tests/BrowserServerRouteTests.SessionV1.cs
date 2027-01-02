using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CouchCoop.MirrorProtocol.Envelopes;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Core.SceneInspection;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    // Only the game's renderer publication and the action sink are synthetic. Both the hermetic checks and
    // the standalone fixture enter through ServeAsync, including the public session routes and relay.
    private sealed class SessionHost : IHotRendererSwapHost, IHotRenderStreamRelayHost, IHotSelfRenderStreamHost,
        IHotPresentationHost, ISessionRenderer, ISessionFixture
    {
        internal int Port = 13366;
        internal string Token = new('a', 64);
        internal int Width = 1920, Height = 1080;
        internal long Revision = 5;
        internal string? Mode = "parametersOnly";
        internal string Hash = "";
        // The standalone fixture arms for whichever client joins, as a seat's capture does.
        internal bool ModeFollowsViewer;
        internal string? HostedRoot;
        internal int Receipts, Releases, PackRequests;
        private int _offers, _profiles, _predictors, _controls, _relays;
        public void RequestArrived(string path)
        {
            switch (path)
            {
                case "/client/session/offer.json": Interlocked.Increment(ref _offers); break;
                case "/client/session/profile.json": Interlocked.Increment(ref _profiles); break;
                case "/client/session/predictor.wasm": Interlocked.Increment(ref _predictors); break;
                case SessionWire.Control: Interlocked.Increment(ref _controls); break;
                case var relay when relay.StartsWith("/render-stream/", StringComparison.Ordinal):
                    Interlocked.Increment(ref _relays);
                    break;
            }
        }
        internal string Requests => $"session requests offer={_offers} profile={_profiles} predictor={_predictors} control={_controls} relay={_relays}";
        public bool CapturePictures { get; set; }
        internal readonly ConcurrentQueue<string> PictureReceipts = new();
        private readonly Dictionary<string, (long Connection, long Sequence)> _pictureConnections = new();
        private long _nextPictureConnection;
        private SessionPicture? _unnamedPicture;
        private string? _unnamedStream;
        private bool _logDelivered;

        internal void SelectPicture(uint frame, string instance, string? streamId = null)
        {
            if (streamId is null && Pages.Length > 1)
                throw new InvalidOperationException("A shared picture needs its stream ID.");
            var item = new SessionObject("target", 1, instance, null, "group", 0, 15, 0,
                [0, 0, 400, 240], [1, 0, 0, 1, 760, 420], [0, 0], [0, -120]);
            var picture = new SessionPicture(frame, [item]);
            lock (_pictureConnections)
            {
                _logDelivered = true;
                if (streamId is null)
                {
                    // The original single-view fixture command has no stream ID. Its receipt
                    // supplies the identity, or a synthetic connection for a legacy client.
                    streamId = _unnamedStream;
                    _unnamedPicture = streamId is null ? picture : null;
                }
                else _unnamedPicture = null;
                if (streamId is not null) SelectPicture(picture, streamId);
            }
        }

        private void SelectPicture(SessionPicture picture, string streamId)
        {
            if (!_pictureConnections.TryGetValue(streamId, out var state))
            {
                state = (++_nextPictureConnection, 0);
                SessionHandCapture.Connected(state.Connection);
            }
            state.Sequence++;
            _pictureConnections[streamId] = state;
            SessionHandCapture.SamplePicture(picture);
            SessionHandCapture.Selected(state.Connection, streamId, state.Sequence, picture.Frame);
        }

        internal void LeavePicture(string streamId)
        {
            lock (_pictureConnections)
            {
                if (_pictureConnections.Remove(streamId, out var state))
                    SessionHandCapture.Left(state.Connection);
                if (_unnamedStream == streamId)
                {
                    _unnamedStream = null;
                    _unnamedPicture = null;
                }
            }
        }

        internal TaskCompletionSource? PausedGate;
        internal readonly TaskCompletionSource PicturesPaused = NewPictureGate();
        public Task PicturesPausedAsync(CancellationToken token)
        {
            if (PausedGate is not { } gate) return Task.CompletedTask;
            PicturesPaused.TrySetResult();
            return gate.Task.WaitAsync(token);
        }

        public void PictureReceived(string? streamId)
        {
            if (streamId is not null)
            {
                PictureReceipts.Enqueue(streamId);
                Console.WriteLine($"session picture receipt {streamId}");
            }
            if (!CapturePictures) return;
            var single = Pages.Length <= 1;
            lock (_pictureConnections)
            {
                var next = streamId ?? new string('0', 32);
                if (single && _unnamedPicture is { } picture && next != _unnamedStream)
                {
                    if (_unnamedStream is { } previous) LeavePicture(previous);
                    SelectPicture(picture, next);
                }
                _unnamedPicture = null;
                _unnamedStream = next;
            }
        }

        internal bool TraceDevices;
        public void PictureBound(Guid device, string streamId)
        {
            if (TraceDevices) Console.WriteLine($"session bound {device:N} {streamId}");
        }

        public void Delivered(JsonElement action)
        {
            if (!TraceDevices && Volatile.Read(ref _logDelivered)) Console.WriteLine($"session delivered {action.GetRawText()}");
        }
        public void PackRequested() => Interlocked.Increment(ref PackRequests);
        internal readonly ConcurrentQueue<BrowserSettingsRequestEnvelope> Applied = new();
        // What the game would hold of the screen settings, and the touch mod of a seat that is a process of its own.
        internal int Rate = 60;
        internal int ConfiguredRate = 60;
        internal int FrameCapWriteThread;
        public HostViewFrameCap HostFrameCap { get; }
        public SessionHost() => HostFrameCap = new(() => Rate, fps =>
        {
            Rate = fps;
            FrameCapWriteThread = Environment.CurrentManagedThreadId;
        }, () => ConfiguredRate);
        internal bool Freeze;
        internal bool StillParticles;
        internal Action<bool>? ParticleSettingApplied;
        internal TouchModControl? Touch;
        // The game actions of a seat that is a process of its own.
        internal RecordingSpirectlRuntime? Sink;
        public BrowserSettingsRequestEnvelope? RunningSettings => new("settings", RefreshRate: Rate, StreamFreezeSpines: Freeze,
            StreamStaticParticles: StillParticles);
        public TouchSession? ModSession(Action<TouchSession> listen) => Touch?.ModSession(listen);
        internal Action? BeforeObserveSettings;
        public IDisposable ObserveSettings(Action listener)
        {
            Interlocked.Exchange(ref BeforeObserveSettings, null)?.Invoke();
            return Touch?.ObserveSettings(listener) ?? SessionTouch.ObserveSettings(listener);
        }
        public bool HasSessionViewers => Touch?.HasSessionViewers ?? SessionTouch.HasSessionViewers;
        public IDisposable ObserveBrowserSettings(Action listener)
            => Touch?.ObserveBrowserSettings(listener) ?? SessionTouch.ObserveBrowserSettings(listener);
        public void NotifySettingsChanged()
        {
            if (Touch is { } control) control.NotifySettingsChanged();
            else SessionTouch.NotifySettingsChanged();
        }
        public void SettingsApplied(BrowserSettingsRequestEnvelope settings, bool session = false)
        {
            Rate = settings.RefreshRate ?? Rate;
            Freeze = settings.StreamFreezeSpines ?? Freeze;
            if (session && settings.StreamStaticParticles is { } still)
            {
                StillParticles = still;
                ParticleSettingApplied?.Invoke(still);
            }
            Applied.Enqueue(settings);
        }
        private readonly Dictionary<string, (string Owner, bool Requested)> _pages = new(StringComparer.Ordinal);
        internal (string Page, string Owner, bool Requested)[] Pages
        {
            get { lock (_pages) return _pages.Select(p => (p.Key, p.Value.Owner, p.Value.Requested)).ToArray(); }
        }
        internal int Claims;
        internal TaskCompletionSource Attempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Queued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Full = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void QueueFull() => Full.TrySetResult();
        internal TaskCompletionSource? Resume;
        public Task BeforeExecutionAsync(CancellationToken token)
        {
            if (Resume is not { } gate) return Task.CompletedTask;
            Queued.TrySetResult();
            return gate.Task.WaitAsync(token);
        }
        public bool DelayAttempt { get; set; }
        public Task WaitForAttemptAsync(CancellationToken token) => Attempt.Task.WaitAsync(token);
        // Holds one settings record between its writing and its sending; Seen tells that the control reader got to a receipt.
        internal TaskCompletionSource? SettingsGate;
        internal TaskCompletionSource SettingsWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task SettingsWrittenAsync(CancellationToken token)
        {
            if (Interlocked.Exchange(ref SettingsGate, null) is not { } gate) return Task.CompletedTask;
            SettingsWritten.TrySetResult();
            return gate.Task.WaitAsync(token);
        }
        // Keeps the view from acting on a fallback it has read.
        internal TaskCompletionSource? FallbackGate;
        internal readonly TaskCompletionSource FallbackArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task FallbackArrivedAsync(CancellationToken token)
        {
            if (Interlocked.Exchange(ref FallbackGate, null) is not { } gate) return Task.CompletedTask;
            FallbackArrived.TrySetResult();
            return gate.Task.WaitAsync(token);
        }
        public void Presented()
        {
            Console.WriteLine($"session receipt {Interlocked.Increment(ref Receipts)}");
            Seen.TrySetResult();
        }
        public bool SupportsSelfRenderStream => true;
        public bool SupportsRenderStreamRelay { get; set; } = true;
        public string RenderStreamSeatRoute { get; set; } = Guid.NewGuid().ToString("N");
        public SessionRenderer SessionRenderer { get; set; } = new();
        internal HotReloadableBrowserServerHost? RealHost;
        internal RenderStreamSwapTests.FakeCapture? Capture;
        internal Action<double?>? ShapeRequested;
        private readonly HeadlessClientManagerTests.ReconnectClock _clock = new();
        internal Task AdvanceShapeAsync(int ms) => OnGameThread(() => _clock.Advance(TimeSpan.FromMilliseconds(ms)));
        internal Action<bool>? AttachTried;
        public bool TryAttachSessionView(string pageId, long revision)
        {
            var attached = RealHost?.TryAttachSessionView(pageId, revision) ?? revision == Revision;
            AttachTried?.Invoke(attached);
            return attached;
        }
        internal HotReloadableBrowserServerHost UseRealSwap(CouchCoopRuntimeHost runtime, string root)
        {
            RealHost = new(runtime, root);
            SessionRenderer = RealHost.SessionRenderer;
            Capture = new([]) { SupportsParametersOnly = true, SupportsCaptureFrames = true };
            RealHost.CreateRendererSwap = changed => new RenderStreamSwap(Capture,
                (delay, fire) => _clock.CreateTimer(_ => fire(), null, delay, Timeout.InfiniteTimeSpan),
                _ => { }, () => { }, changed, _ => { }, time: _clock);
            RealHost.SubscribeRendererChanged(() => Changed?.Invoke());
            return RealHost;
        }
        // Stands in for the manager on a view this host serves itself.
        internal int? HubPort;
        internal bool UdpClosed;
        public int? WebTransportHubPort => HubPort;
        public bool WebTransportUdpClosed => UdpClosed;
        public SessionPublication SessionPublication => RealHost?.SessionPublication ??
            new("armed", true, Width, Height, 1, Revision, "arm", Mode, RendererStatus.Snapshot);
        public (string State, string? Reason,
            (string Listen, string Token, string CertificateHash, string RootSize, int StreamVersion)? Snapshot) RendererStatus
            => RealHost?.RendererStatus ?? ("armed", null, ($"127.0.0.1:{Port}", Token, Hash, $"{Width}x{Height}", 24));
        public long PresentationRevision => RealHost?.PresentationRevision ?? Revision;
        public bool MirrorRestoreComplete => RealHost?.MirrorRestoreComplete ?? true;
        public (long Epoch, bool Ready, int Width, int Height) PresentationStatus => RealHost?.PresentationStatus ?? (1, true, Width, Height);
        private event Action? Changed;
        public IDisposable SubscribeRendererChanged(Action handler)
        {
            Changed += handler;
            return new CallbackCancellation(() => Changed -= handler);
        }
        internal void Replace() { Interlocked.Increment(ref Revision); Changed?.Invoke(); }
        public void ClaimPresentationPage(string pageId, string owner)
        {
            RealHost?.ClaimPresentationPage(pageId, owner);
            lock (_pages)
            {
                _pages[pageId] = (owner, false);
                Claims++;
            }
        }
        public bool IsPresentationPageOwner(string pageId, string owner)
        {
            if (RealHost is not null) return RealHost.IsPresentationPageOwner(pageId, owner);
            lock (_pages) return _pages.TryGetValue(pageId, out var page) && page.Owner == owner;
        }
        public void UpdatePresentationPage(string pageId, string owner, bool watch, bool? stream, double? aspect)
        {
            if (RealHost is { } real)
            {
                GameMainThread.Invoke(() =>
                {
                    var resizes = Capture!.PresentationSizes.Count;
                    real.UpdatePresentationPage(pageId, owner, watch, stream, aspect);
                    if (Capture.CurrentState == "arming")
                    {
                        var size = Capture.Options!["GRC_ROOT_SIZE"].Split(':')[1];
                        // The hosted fixture uses the real swap, so the capture ID first exists here.
                        if (HostedRoot is not null) SessionHandCapture.Arm("arm", fixedTime: 0);
                        Capture.EmitArmed(new($"127.0.0.1:{Port}", Token, Hash, size, 24, "arm",
                            Capture.Options.GetValueOrDefault("GRC_SHADER_POLICY")));
                    }
                    else if (Capture.PresentationSizes.Count > resizes)
                        Capture.EmitPresentationChanged(Capture.PresentationSizes[^1].Width, "arm");
                    return true;
                });
            }
            lock (_pages)
            {
                if (!_pages.TryGetValue(pageId, out var page) || page.Owner != owner) return;
                _pages[pageId] = (owner, watch && (stream ?? page.Requested));
                if (ModeFollowsViewer) Mode = CouchCoop.Mod.Session.SessionRenderer.RequiresParametersOnly(pageId) ? "parametersOnly" : null;
            }
            if (HostedRoot is not null && watch && stream == false && !SessionRenderer.IsSessionPage(pageId)
                && Pages.Any(p => p.Requested && SessionRenderer.IsSessionPage(p.Page)))
                Console.WriteLine("session shared mirror");
            if (stream == true && CouchCoop.Mod.Session.SessionRenderer.IsSessionPage(pageId)) ShapeRequested?.Invoke(aspect);
        }
        public void ReleasePresentationPage(string pageId, string owner)
        {
            RealHost?.ReleasePresentationPage(pageId, owner);
            lock (_pages)
            {
                if (!_pages.TryGetValue(pageId, out var page) || page.Owner != owner) return;
                _pages.Remove(pageId);
                if (_pages.Count == 0 && CapturePictures)
                {
                    lock (_pictureConnections)
                    {
                        foreach (var stream in _pictureConnections.Keys.ToArray()) LeavePicture(stream);
                        _unnamedStream = null;
                        _unnamedPicture = null;
                    }
                }
            }
            Console.WriteLine($"session release {Interlocked.Increment(ref Releases)}");
            Released.TrySetResult();
        }
        public bool WantsRenderStream(string pageId)
        {
            if (RealHost is not null) return RealHost.WantsRenderStream(pageId);
            lock (_pages) return _pages.TryGetValue(pageId, out var page) && page.Requested;
        }
        public void RequestRenderer(string pageId, bool wantsStream, double? aspect) => throw new InvalidOperationException();
        public void ReleaseRenderer(string pageId) => throw new InvalidOperationException();
    }

    private static async Task WithSessionServerAsync(SessionHost host,
        Func<CouchCoopBrowserServer, RecordingSpirectlRuntime, TestHostBrowserAccess, Task> body, IPAddress? bindAddress = null, bool seat = false, bool realSwap = false,
        HeadlessClientManager? manager = null, CouchCoopGameFactsTests.FakeFacts? facts = null)
    {
        using var root = new TempStaticRoot();
        var runtime = new RecordingSpirectlRuntime { ActionSucceeds = true };
        using var main = new HopCountingMainThread();
        var prior = GameMainThread.Source;
        GameMainThread.Source = main;
        try
        {
            await CouchCoopGameFactsTests.WithSourceAsync(facts ?? new CouchCoopGameFactsTests.FakeFacts(), async () =>
            {
                using var access = new TestHostBrowserAccess();
                var envelope = runtime.NewEnvelopeFactory();
                if (host.TraceDevices) TraceSessionInput(runtime, envelope.RuntimeHost);
                await using var real = realSwap ? host.UseRealSwap(envelope.RuntimeHost, root.Path) : null;
                await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(host.HostedRoot ?? root.Path),
                    new CapturingAssetAdapter(), envelope, preferredPort: 0, headlessManager: manager, headlessManagerFactory: () => null,
                    isHeadlessClient: seat, rendererSwapHost: host, hostBrowserAccess: access,
                    bindAddress: bindAddress, clientPackRoot: Path.Combine(root.Path, "absent"));
                await server.StartAsync();
                await body(server, runtime, access);
            });
        }
        finally { GameMainThread.Source = prior; }
    }

    // session-host <certificate.pem> <key.pem> <hub-port> <hub-token-file> <width> <height> [late]
    // Optional suffix after [late]: shared, or seat <name> <seat-port> <seat-token-file> <audio-token-file>.
    // Both identify devices in the execution and picture log. The latter runs the seat behind the public host.
    // hosted <frontend-directory> serves both built pages on the same listener as the session, alone or before seat.
    // The scene command holds a marker scene for whichever page subscribes, now or later.
    // The runner owns the HTTPS certificate, the parameters-only hub and the allowed client origin.
    // COUCHCOOP_SESSION_WEBTRANSPORT works as on a host, over the fixture's own port; SESSION_HOST_WT_HASH is the
    // hub's certificate hash, and SESSION_HOST_WT_UDP=closed offers it with no UDP socket bound.
    internal static async Task RunSessionHostAsync(string[] args)
    {
        var host = new SessionHost
        {
            Port = int.Parse(args[3]), Token = File.ReadAllText(args[4]).Trim(),
            Width = int.Parse(args[5]), Height = int.Parse(args[6]), DelayAttempt = args.ElementAtOrDefault(7) == "late",
            ModeFollowsViewer = true, CapturePictures = true,
            Hash = Environment.GetEnvironmentVariable("SESSION_HOST_WT_HASH")?.Trim() ?? "",
            UdpClosed = Environment.GetEnvironmentVariable("SESSION_HOST_WT_UDP") == "closed",
        };
        // The runner's hub is offered only for a mode it names.
        var webTransport = SessionWebTransportStore.Override ?? SessionWebTransportMode.Off;
        if (webTransport != SessionWebTransportMode.Off) host.HubPort = host.Port;
        var bind = Environment.GetEnvironmentVariable("COUCHCOOP_SESSION_HOST_BIND");
        var address = string.IsNullOrEmpty(bind) ? null : IPAddress.Parse(bind);
        var options = args.Skip(host.DelayAttempt ? 8 : 7).ToArray();
        var screen = host;
        ListeningModule? sound = null;
        if (options is ["hosted", var frontend, ..])
        {
            RenderStreamSelf.MarkLoaded();
            host.HostedRoot = frontend;
            // The old renderer's page asks a seat for a main-thread ping, and there is no engine to defer to.
            GameDeferred.Enqueue = work => _ = Task.Run(() => GameMainThread.Invoke(() => { work(); return true; }));
            options = options[2..];
        }
        if (options is ["seat", var name, var port, var viewFile, var audioFile])
        {
            screen = new SessionHost
            {
                Port = int.Parse(port), Token = File.ReadAllText(viewFile).Trim(),
                Width = host.Width, Height = host.Height, ModeFollowsViewer = true, CapturePictures = true,
                TraceDevices = true, StillParticles = true,
            };
            sound = new ListeningModule();
            await WithStandaloneSeatAsync(host, screen, address, name, File.ReadAllText(audioFile).Trim(), sound, Run);
            return;
        }
        host.TraceDevices = options is ["shared"];
        await WithSessionServerAsync(host, Run, address, realSwap: host.HostedRoot is not null);

        async Task Run(CouchCoopBrowserServer server, RecordingSpirectlRuntime runtime, TestHostBrowserAccess access)
        {
            if (host.HostedRoot is null) SessionHandCapture.Arm(screen.SessionPublication.SessionId, fixedTime: 0);
            using var capture = new CallbackCancellation(() => SessionHandCapture.Arm(null));
            using var certificate = X509Certificate2.CreateFromPemFile(args[1], args[2]);
            Expect(server.TryStartSecureListener(certificate), "session fixture HTTPS listener");
            await using var udp = webTransport == SessionWebTransportMode.Shared && !host.UdpClosed
                ? new BrowserPortUdpSocket(server.SecurePort, _ => null, Console.Error.WriteLine,
                    address ?? IPAddress.Loopback)
                : null;
            udp?.StartForwarding();
            Expect(udp is null || udp.Forwarder is not null, "session fixture UDP forwarder");
            Console.WriteLine($"session ready {server.SecurePort}");
            while (await Console.In.ReadLineAsync() is { } command)
            {
                // The external capture fixture reports a static control's actual
                // instance and selected frame. A shared capture appends the stream ID
                // to the original picture command, and reports its departure with left.
                switch (command.Split(' '))
                {
                    case ["picture", var frame, var instance]:
                        screen.SelectPicture(uint.Parse(frame), instance);
                        continue;
                    case ["picture", var frame, var instance, var streamId]:
                        screen.SelectPicture(uint.Parse(frame), instance, streamId);
                        continue;
                    case ["left", var streamId]:
                        screen.LeavePicture(streamId);
                        continue;
                }
                switch (command)
                {
                    case "mirror" when host.HostedRoot is not null:
                        Expect(runtime.SceneSubscriptionActive, "shared mirror is watching the host scene");
                        runtime.PushSceneDelta(MarkerScene());
                        break;
                    case "scene" when host.HostedRoot is not null:
                        runtime.ReplayFullSceneOnSubscribe = true;
                        runtime.PushSceneDelta(MarkerScene());
                        break;
                    case "sound" when sound is not null:
                        Console.WriteLine($"session sound opens={sound.Opened.Length} closes={sound.Closes}");
                        continue;
                    case "requests": Console.WriteLine(host.Requests); continue;
                    case "attempt": host.Attempt.TrySetResult(); break;
                    case "revoke": access.Set(false); break;
                    case "grant": access.Set(true); break;
                    case "replace": screen.Replace(); break;
                    case "deny": screen.SupportsRenderStreamRelay = false; break;
                    case "allow": screen.SupportsRenderStreamRelay = true; break;
                    case "stop":
                        Console.WriteLine($"session pack requests {host.PackRequests}");
                        return;
                    default: throw new ArgumentException("Unknown fixture command.");
                }
                Console.WriteLine($"session {command} receipts={host.Receipts} releases={screen.Releases} cancellations={runtime.InputCancellations}");
            }
        }
    }

    // The sample scene's node as a flat magenta rectangle, which a browser test can find on the picture.
    private static RuntimeSceneDelta MarkerScene()
    {
        var scene = BuildSampleSceneDelta();
        var marker = scene.Upserts.Single() with
        {
            Name = "Marker", NodeType = "ColorRect", NinePatch = false,
            FillColor = new(1, 0, 1, 1, "#ff00ffff"),
        };
        return scene with { Upserts = [marker] };
    }

    private static async Task<(ClientWebSocket Socket, Task Done)> ConnectSessionAsync(CouchCoopBrowserServer server,
        CancellationToken token, bool secure = true, string? origin = "https://client.example", IPAddress? from = null,
        string path = SessionWire.Control, string? authority = null, IPAddress? at = null)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var socket = new ClientWebSocket();
        if (authority is not null) socket.Options.SetRequestHeader("Host", authority);
        if (origin is not null) socket.Options.SetRequestHeader("Origin", origin);
        var connecting = socket.ConnectAsync(new Uri($"ws://{listener.LocalEndpoint}{path}"), token);
        var peer = await listener.AcceptTcpClientAsync(token);
        async Task Serve()
        {
            using (peer) await server.ServeAsync(peer.GetStream(), secure, from ?? IPAddress.Loopback, token, bodyEndsAtEof: false, at);
        }
        var serving = Serve();
        await connecting;
        return (socket, serving);
    }

    private const string SessionJoinText = """{"type":"join","name":"Alex","layer":"C","viewGeneration":1,"sessionVersion":1,"streamVersion":24,"shaderMode":"parametersOnly"}""";
    private static readonly string SessionHostShadersJoinText = SessionJoinText.Replace("parametersOnly", "host");

    private static async Task SharedViewAsync(CancellationToken token, Action<bool, string> check)
    {
        static JsonElement Parse(string text) => SessionWire.Parse(Encoding.UTF8.GetBytes(text));
        var pairs = new List<(string First, string Second)> { (SessionJoinText, ProfileJoinText) };
#if EXPECT_CLIENT_PREDICTOR
        pairs.Add((ProfileJoinText, ProfileJoinText.Replace("\"B\"", "\"A\"")));
#endif
        foreach (var pair in pairs)
        foreach (var firstLeaves in new[] { true, false })
        {
            var host = new SessionHost { ModeFollowsViewer = true };
            await WithSessionServerAsync(host, async (server, runtime, access) =>
            {
                string Join(string join) => firstLeaves ? join : join.Replace("parametersOnly", "host");
                var first = await ConnectSessionAsync(server, token);
                using var a = first.Socket;
                await SendControlAsync(a, Join(pair.First));
                var streamA = Parse(await ReadNextWsMessageOfTypeAsync(a, "stream"));
                var pageA = host.Pages.Single();

                var second = await ConnectSessionAsync(server, token);
                using var b = second.Socket;
                await SendControlAsync(b, Join(pair.Second));
                var streamB = Parse(await ReadNextWsMessageOfTypeAsync(b, "stream"));
                var pageB = host.Pages.Single(p => p.Page != pageA.Page);
                check(streamA.GetProperty("descriptor").GetRawText() == streamB.GetProperty("descriptor").GetRawText()
                    && streamA.GetProperty("presentationRevision").GetInt32() == streamB.GetProperty("presentationRevision").GetInt32(),
                    "both layers receive the same stream and revision");
                check(host.Pages.All(p => p.Requested && host.SessionRenderer.Owns(p.Owner)),
                    "both session pages own the view");

                var rival = await ConnectSessionAsync(server, token);
                using var rejected = rival.Socket;
                await SendControlAsync(rejected, firstLeaves ? SessionHostShadersJoinText : SessionJoinText);
                check(await DenialAsync(rejected) == EffectsRefusal, "shared shader refusal in either join order");
                await rejected.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
                await rival.Done.WaitAsync(token);
                check(host.Claims == 2 && host.Pages.Length == 2 && host.Releases == 0,
                    "incompatible shaders are refused before registering a page");

                async Task Input(ClientWebSocket socket, int id, string key)
                {
                    await SendControlAsync(socket, JsonSerializer.Serialize(new { type = "input", viewGeneration = 1,
                        requestId = id, sequence = id, displayedRevision = 5, action = new { kind = "key", key, pressed = true } }));
                    var reply = await UninterruptedResultAsync(socket, "result", token);
                    check(reply.GetProperty("outcome").GetString() == "ok" && runtime.LastActionRequest?.RequestId == id.ToString(),
                        "each owner can send input");
                }
                await Input(a, 1, "Space");
                await Input(b, 1, "Enter");

                var leaving = firstLeaves ? first : second;
                var active = firstLeaves ? second : first;
                var retired = firstLeaves ? pageA : pageB;
                var remaining = firstLeaves ? pageB : pageA;
                const string leave = """{"type":"leave","viewGeneration":1}""";
                await SendControlAsync(leaving.Socket, leave);
                await leaving.Done.WaitAsync(token);
                host.SessionRenderer.Release(retired.Owner);
                host.ReleasePresentationPage(retired.Page, retired.Owner);
                check(host.Pages.SequenceEqual([remaining]) && host.Releases == 1
                    && host.SessionRenderer.Owns(remaining.Owner) && !host.SessionRenderer.Owns(retired.Owner)
                    && host.WantsRenderStream(remaining.Page), "leaving and stale release preserve the remaining page and stream");
                await Input(active.Socket, 2, "Space");
                await SendControlAsync(active.Socket, leave);
                await active.Done.WaitAsync(token);
                check(host.Pages.Length == 0 && host.Releases == 2 && !host.SessionRenderer.Owns(remaining.Owner),
                    "the last leave releases its page");
            });
        }
    }

    private static async Task RelayedPadNamesAsync(CancellationToken token, Action<bool, string> check)
    {
        await SessionSeatsAsync(token, joined: async (socket, _, _, seat) =>
        {
            _ = await NextSettingsAsync(socket);
            var sink = seat.Sink!;
            sink.OnAction = () => sink.ActionSucceeds = sink.LastActionRequest?.ControllerInput != "rightStickPress";
            var cancellations = sink.InputCancellations;
            async Task Pad(int id, string name, bool pressed, string outcome)
            {
                await SendControlAsync(socket, JsonSerializer.Serialize(new
                {
                    type = "input", viewGeneration = 1, requestId = id, sequence = id, displayedRevision = 5,
                    action = new { kind = "pad", input = name, pressed },
                }));
                var result = await UninterruptedResultAsync(socket, "result", token);
                check(result.GetProperty("requestId").GetInt32() == id
                    && result.GetProperty("outcome").GetString() == outcome, $"{name} answers {outcome}");
                check(sink.LastActionRequest is { Kind: SemanticActionKind.ControllerInput } action
                    && action.RequestId == id.ToString() && action.ControllerInput == name && action.KeyPressed == pressed,
                    "the relayed pad name and edge reach the seat's executor unchanged");
            }

            await Pad(1, "rightStickUp", true, "ok");
            using var logged = new StringWriter();
            var previous = Console.Error;
            try
            {
                Console.SetError(logged);
                for (var id = 2; id <= 4; id++) await Pad(id, "rightStickPress", true, "refused");
            }
            finally { Console.SetError(previous); }
            var failures = logged.ToString().Split('\n').Where(line => line.Contains("input failed:", StringComparison.Ordinal)).ToArray();
            // The process-wide limiter may already have logged a failure in a preceding suite.
            check(failures.Length <= 1 && failures.All(line => line.Contains("semantic upstream failure", StringComparison.Ordinal)),
                "repeated executor refusals share the existing failure log rate limit");
            Console.WriteLine($"Relayed pad refusals: {failures.Length} failure logs for 3 refused inputs");
            await Pad(5, "rightStickUp", false, "ok");
            check(seat.Pages.Length == 1 && seat.Releases == 0 && sink.InputCancellations == cancellations,
                "a refusal leaves the view and its input ownership intact");
            await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
            await seat.Released.Task.WaitAsync(token);
        });
    }

    internal static async Task RunSessionRoutesAsync(string? vectors)
    {
        int checks = 0;
        void Check(bool ok, string label) { Expect(ok, label); checks++; }
        void Invalid(Action action)
        {
            try { action(); }
            catch (JsonException) { checks++; return; }
            throw new InvalidOperationException("Expected a rejected session message.");
        }
        foreach (var anchor in new[] { "top-center", "bottom-left" })
        {
            using var offer = JsonDocument.Parse(SessionWire.Offer(true, anchor == "top-center" ? null : anchor, isSecure: true));
            Check(offer.RootElement.GetProperty("settingsAnchor").GetString() == anchor, "per-game anchor");
        }
        using (var offer = JsonDocument.Parse(SessionWire.Offer(true, null, isSecure: true)))
        {
            if (SessionProfile.Enabled)
            {
                var features = offer.RootElement.GetProperty("layers").EnumerateArray()
                    .SelectMany(layer => layer.GetProperty("features").EnumerateArray()
                        .Select(feature => (Layer: layer.GetProperty("layer").GetString(), Feature: feature)))
                    .Where(item => item.Feature.GetProperty("id").GetString() == "streamIdentity").ToArray();
                Check(features is [{ Layer: "B", Feature: var feature }]
                    && feature.GetProperty("label").GetString() == "Extra controls on a shared screen",
                    "stream identity is offered once on B");
            }
        }
        var exact = SessionJoinText.PadRight(SessionWire.Limit);
        JsonElement Parse(string text) => SessionWire.Parse(Encoding.UTF8.GetBytes(text));
        Check(SessionWire.Join(Parse(exact)) == "Alex", "16 KiB inclusive");
        Invalid(() => Parse(exact + " "));
        Invalid(() => Parse(SessionJoinText.Replace("\"name\"", "\"name\":1,\"name\"")));
        Invalid(() => SessionWire.Join(Parse(SessionJoinText.Replace("parametersOnly", "source"))));
        string Identity(string join, string value = "true") => join[..^1] + ",\"streamIdentity\":" + value + "}";
        Invalid(() => SessionWire.Join(Parse(Identity(SessionJoinText))));
        Invalid(() => SessionWire.Join(Parse(Identity(ProfileJoinText, "false"))));
        Invalid(() => SessionWire.Join(Parse(Identity(ProfileJoinText, "\"true\""))));
        if (SessionProfile.Enabled)
            Check(SessionWire.Join(Parse(Identity(ProfileJoinText))) == "Alex", "B negotiates stream identity");
        if (SessionProfile.Predictor is not null)
            Check(SessionWire.Join(Parse(Identity(ProfileJoinText.Replace("\"B\"", "\"A\"")))) == "Alex",
                "A negotiates the same feature");
        Check(SessionWire.Join(Parse(SessionHostShadersJoinText)) == "Alex", "a viewer may ask for the game's shaders");
        Invalid(() => SessionWire.Join(Parse(SessionJoinText.Replace("Alex", new string('x', 257)))));
        Invalid(() => Parse(SessionJoinText + "{}"));
        string Extra(string value) => SessionJoinText[..^1] + ",\"extra\":" + value + "}";
        foreach (int n in new[] { 64, 65 })
        {
            var array = "[" + string.Join(",", Enumerable.Repeat("0", n)) + "]";
            var obj = "{" + string.Join(",", Enumerable.Range(0, n).Select(i => $"\"{i}\":0")) + "}";
            foreach (var value in new[] { array, obj })
            {
                if (n == 64) Check(Parse(Extra(value)).TryGetProperty("extra", out _), "container at limit");
                else Invalid(() => Parse(Extra(value)));
            }
        }
        Check(Parse(Extra("[[[[[[[0]]]]]]]")).TryGetProperty("extra", out _), "eight containers");
        Invalid(() => Parse(Extra("[[[[[[[[0]]]]]]]]")));
        Invalid(() => SessionWire.Join(Parse(SessionJoinText.Replace("Alex", "A\\u0000B"))));
        string Sample(uint index) => JsonSerializer.Serialize(new { type = "input", viewGeneration = 1, sequence = index,
            requestId = index, displayedRevision = 5, action = new { kind = "wheel", x = 5, y = 7, ticks = -1 } });
        Check(SessionWire.Input(Parse(Sample(1)), 0, false).Button == "wheel-down", "wheel direction");
        Invalid(() => SessionWire.Input(Parse(Sample(1)), 1, false));
        Invalid(() => SessionWire.Input(Parse(Sample(3)), 1, false));
        Invalid(() => SessionWire.Input(Parse(Sample(0)), uint.MaxValue, false));
        string? Values(int? rate, bool? freeze, bool profile) => SessionWire.Values(
            new("settings", RefreshRate: rate, StreamFreezeSpines: freeze), profile) is { } values
            ? JsonSerializer.Serialize(values, BrowserJson.Options) : null;
        // A client refuses a whole record for one value outside the setting's range.
        Check(Values(0, false, true) == """{"stream_freeze_spines":false}"""
            && Values(120, true, false) == """{"streamFreezeSpines":true}"""
            && Values(4, null, true) == """{"refresh_rate":4}""" && Values(null, null, true) is null,
            "only values a setting can hold are reported");
        if (vectors is not null) Check(ReplaySessionVectors(vectors) > 64, "C0 control sends replayed");
        SessionAspectParserChecks(Check);

        // Every part has a limit of its own: one that hangs is named, and a new part takes no time from the others.
        // The token also stops the part's servers, so any late failure is the limit's.
        async Task PartAsync(string name, Func<CancellationToken, Task> part)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var started = Stopwatch.GetTimestamp();
            try { await part(deadline.Token); }
            catch (Exception error) when (deadline.IsCancellationRequested)
            {
                throw new TimeoutException($"the session part '{name}' ran past its 20 s", error);
            }
            Console.WriteLine($"Session v1 part {name}: {Stopwatch.GetElapsedTime(started).TotalSeconds:0.0} s");
        }
        async Task SeatPipeAsync(CancellationToken token)
        {
            using var root = new TempStaticRoot();
            var renderer = new SessionHost();
            var runtime = new RecordingSpirectlRuntime();
            await using var seat = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), runtime.NewEnvelopeFactory(), preferredPort: 0,
                isHeadlessClient: true, rendererSwapHost: renderer);
            await seat.StartAsync();
            var endpoint = SeatBrowserPipe.EndpointFor(Guid.NewGuid().ToString("N"));
            var credential = new string('b', 64);
            await using var pipe = SeatBrowserPipe.Start(endpoint, credential, seat.ServeAsync);
            using (var insecure = await SeatBrowserPipe.ConnectSessionAsync(endpoint, credential, false, token))
            {
                await AssertHttpPredictionDeniedAsync(insecure, token);
                Expect(renderer.Pages.Length == 0 && renderer.Releases == 0, "HTTP A join never takes the seat presentation");
            }
            var left = 0;
            // The seat process outlives its viewer: a rejoin reports what the last one left.
            foreach (var (values, change) in new[]
            {
                ("""{"refreshRate":60,"streamFreezeSpines":false}""", """{"refreshRate":30,"streamFreezeSpines":true}"""),
                ("""{"refreshRate":30,"streamFreezeSpines":true}""", ""),
            })
            {
                using var link = await SeatBrowserPipe.ConnectSessionAsync(endpoint, credential, true, token);
                Task Send(string text) => link.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(),
                    WebSocketMessageType.Text, true, token).AsTask();
                await Send(SessionJoinText);
                JsonElement? message;
                do { message = await SessionWire.ReadAsync(link, token); }
                while (message is { } update && update.GetProperty("type").GetString() is "progress" or "seat" or "access");
                Expect(message is { } stream && stream.TryGetProperty("descriptor", out var descriptor)
                    && descriptor.GetProperty("resourceBase").GetString() == "/render-stream/" + renderer.RenderStreamSeatRoute,
                    $"independent seat control through the private pipe: {message?.GetRawText() ?? "closed"}");
                async Task ReportedAsync(string expected)
                    => Expect(await SessionWire.ReadAsync(link, token) is { } reply
                        && reply.GetProperty("type").GetString() == "settings"
                        && reply.GetProperty("values").GetRawText() == expected, "the seat reports " + expected);
                await ReportedAsync(values);
                if (change.Length > 0)
                {
                    await Send($$"""{"type":"settings","viewGeneration":1,"values":{{change}}}""");
                    await ReportedAsync(change);
                }
                await Send("""{"type":"leave","viewGeneration":1}""");
                // Not the release of the page: the seat is free for the next viewer only after it, and closes last.
                while (await SessionWire.ReadAsync(link, token) is not null) { }
                Expect(renderer.Pages.Length == 0 && renderer.Releases == ++left, "each leave releases the seat's page once");
            }
        }

        var previousOrigin = Environment.GetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable);
        var previousDirect = Environment.GetEnvironmentVariable(StreamingSeatDescriptor.DirectEnvironmentVariable);
        Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, "https://client.example");
        Environment.SetEnvironmentVariable(StreamingSeatDescriptor.DirectEnvironmentVariable, "1");
        try
        {
            await PartAsync("relayed pad names", token => WithSessionServerAsync(new SessionHost(),
                (_, _, _) => RelayedPadNamesAsync(token, Check)));
            await PartAsync("unknown access during join", token => UnknownAccessDuringJoinAsync(token, Check));
            await PartAsync("refusals", token => SessionRefusalsAsync(token, Check));
            await PartAsync("languages", token => SessionLanguagesAsync(token, Check));
            SessionAddressRules(Check);
            await PartAsync("device addresses", token => SessionAddressRoutesAsync(token, Check));
            await PartAsync("device address relay", token => SessionAddressRelayAsync(token, Check));
            await PartAsync("device address socket", token => SessionAddressSocketAsync(token, Check));
            await PartAsync("tunnel join", token => WithSessionServerAsync(new SessionHost(), async (server, _, _) =>
            {
                var link = await ConnectSessionAsync(server, token, secure: true, origin: "https://tunnel.example",
                    from: IPAddress.Parse("203.0.113.8"), authority: "tunnel.example:443");
                using var socket = link.Socket;
                await SendControlAsync(socket, SessionJoinText);
                var descriptor = await StreamDescriptorAsync(socket);
                Check(descriptor.GetProperty("url").GetString()!.StartsWith("/render-stream/", StringComparison.Ordinal),
                    "a page from the secure tunnel joins and receives its stream");
                await LeaveListeningAsync(socket, link.Done, token);
            }));
            var host = new SessionHost { DelayAttempt = true };
            await PartAsync("control", token => WithSessionServerAsync(host, async (server, runtime, access) =>
            {
                var first = await ConnectSessionAsync(server, token);
                var second = await ConnectSessionAsync(server, token);
                using var a = first.Socket;
                using var b = second.Socket;
                await Task.WhenAll(SendControlAsync(a, SessionJoinText), SendControlAsync(b, SessionJoinText));
                async Task<JsonElement> Reply(ClientWebSocket socket)
                {
                    while (true)
                    {
                        var record = Parse(await ReadWsMessageAsync(socket, token));
                        if (record.GetProperty("type").GetString() != "progress") return record;
                    }
                }
                var replies = await Task.WhenAll(Reply(a), Reply(b));
                Check(replies.All(reply => reply.GetProperty("type").GetString() == "seat"),
                    "both simultaneous claims are admitted");
                foreach (var viewer in new[] { a, b })
                {
                    Check((await Reply(viewer)).GetProperty("allowed").GetBoolean(), "seat has access");
                    var stream = await Reply(viewer);
                    Check(stream.GetProperty("presentationRevision").GetInt32() == 5
                        && stream.GetProperty("descriptor").GetProperty("url").GetString() == $"/render-stream/{host.RenderStreamSeatRoute}/ws",
                        "same ready revision and relay despite legacy direct flag");
                    var running = await Reply(viewer);
                    Check(running.GetProperty("type").GetString() == "settings"
                        && running.GetProperty("values").GetRawText() == """{"refreshRate":60,"streamFreezeSpines":false}""",
                        "a join reports the running settings after the stream");
                }
                await SendControlAsync(b, """{"type":"leave","viewGeneration":1}""");
                await second.Done.WaitAsync(token);
                Check(host.Pages.Length == 1 && host.Releases == 1, "one departure leaves the other claim intact");
                var active = a;
                string Input(int n, int rev) => JsonSerializer.Serialize(new { type = "input", viewGeneration = 1,
                    requestId = n, sequence = n, displayedRevision = rev, action = new { kind = "key", key = "Space", pressed = true } });
                await SendControlAsync(active, Input(1, 4));
                Check((await Reply(active)).GetProperty("outcome").GetString() == "accessDenied" && runtime.LastActionRequest is null,
                    "stale revision never executes");
                await SendControlAsync(active, Input(2, 5));
                Check((await Reply(active)).GetProperty("outcome").GetString() == "ok"
                    && runtime.LastActionRequest?.RequestId == "2", "current input executes");
                await SendControlAsync(active, """{"type":"settings","viewGeneration":1,"values":{"refreshRate":30}}""");
                Check((await Reply(active)).GetProperty("values").GetProperty("refreshRate").GetInt32() == 30, "settings round trip");
                host.Attempt.TrySetResult();
                var id = (await Reply(active)).GetProperty("attemptId").GetString();
                var receipt = JsonSerializer.Serialize(new { type = "firstFrame", viewGeneration = 1, attemptId = id });
                await SendControlAsync(active, receipt);
                await SendControlAsync(active, receipt);
                host.Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await SendControlAsync(active, Input(3, 5));
                await host.Queued.Task.WaitAsync(token);
                for (int i = 4; i <= 66; i++) await SendControlAsync(active, Input(i, 5));
                // A stale sample would itself count against the limit. Use the fixture's queue signal instead.
                await host.Full.Task.WaitAsync(token);
                access.Set(false);
                Check(!(await Reply(active)).GetProperty("allowed").GetBoolean(), "revocation retires queued input");
                Check(host.Receipts == 1, "delayed attempt accepts exactly one receipt");
                access.Set(true);
                Check((await Reply(active)).GetProperty("allowed").GetBoolean(), "viewer remains connected");
                await SendControlAsync(active, Input(67, 5));
                host.Resume.TrySetResult();
                var fresh = await Reply(active);
                Check(fresh.GetProperty("outcome").GetString() == "ok" && fresh.GetProperty("requestId").GetInt32() == 67
                    && runtime.LastActionRequest?.RequestId == "67", "full revoked queue retires before fresh input");
                await SendControlAsync(active, """{"type":"leave","viewGeneration":1}""");
                await Task.WhenAll(first.Done, second.Done).WaitAsync(token);
                Check(host.Releases == 2 && runtime.InputCancellations == 2, "one release each on access loss and leave");
                host.Attempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
                foreach (var replace in new[] { false, true })
                {
                    var link = await ConnectSessionAsync(server, token);
                    using var socket = link.Socket;
                    await SendControlAsync(socket, SessionJoinText);
                    _ = await ReadNextWsMessageOfTypeAsync(socket, "stream");
                    await SendControlAsync(socket, Input(1, (int)host.Revision));
                    Check(Parse(await ReadNextWsMessageOfTypeAsync(socket, "result")).GetProperty("outcome").GetString() == "ok",
                        "replacement holds a key");
                    if (replace) host.Replace();
                    else socket.Abort();
                    await link.Done.WaitAsync(token);
                }
                Check(host.Releases == 4 && runtime.InputCancellations == 4, "link loss and equal-size replacement release once");
                // A capture that carries shader code serves only a viewer that asked for it, and the reverse.
                foreach (var (mode, join, type) in new[]
                {
                    (null, SessionHostShadersJoinText, "stream"), ("parametersOnly", SessionHostShadersJoinText, "denied"),
                    (null, SessionJoinText, "denied"),
                })
                {
                    host.Mode = mode;
                    var link = await ConnectSessionAsync(server, token);
                    using var socket = link.Socket;
                    await SendControlAsync(socket, join);
                    using var record = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, type));
                    if (type == "denied")
                        Check(record.RootElement.GetProperty("text").GetString() == PictureRefusal, "incompatible picture refusal");
                    socket.Abort();
                    await link.Done.WaitAsync(token);
                    checks++;
                }
                host.Mode = "parametersOnly";
                host.SupportsRenderStreamRelay = false;
                var unavailable = await ConnectSessionAsync(server, token);
                using var denied = unavailable.Socket;
                await SendControlAsync(denied, SessionJoinText);
                var refusal = await Reply(denied);
                Check(refusal.GetProperty("type").GetString() == "denied"
                    && refusal.GetProperty("text").GetString() == PictureRefusal, "missing relay refusal without direct fallback");
                Check(!unavailable.Done.IsCompleted, "denial waits for the viewer to consume the reason");
                await denied.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
                await unavailable.Done.WaitAsync(token);
            }));
            CheckInputOwnership(Check);
            using (var ownershipDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                await SharedInputOwnershipAsync(seat: false, ownershipDeadline.Token, Check);
            await PartAsync("shared access cancellation", token => SharedFixtureAccessCancellationAsync(token, Check));
            await PartAsync("shared view", token => SharedViewAsync(token, Check));
            await PartAsync("shared settings", token => SharedSessionSettingsAsync(token, Check));
            await PartAsync("still particles", token => SessionParticleSettingsAsync(token, Check));
            await PartAsync("picture shape", token => SessionAspectRoutesAsync(token, Check));
            await PartAsync("shared browser settings", token => SharedBrowserSettingsAsync(false, token, Check));
            await PartAsync("shared pictures", token => SessionIdentityRoutesAsync(token, Check));
            await PartAsync("seat process", token => SessionProcessAsync(true, token, Check));
            await PartAsync("host process", token => SessionProcessAsync(false, token, Check));
            await RunSharedLegacyAsync(seat: false, Check);
            // These three need the main thread and the game facts of a server, and none of its viewers.
            Task Served(Func<Task> body) => WithSessionServerAsync(new SessionHost(), (_, _, _) => body());
            await PartAsync("seat pipe", token => Served(() => Task.WhenAll(SeatPipeAsync(token), SeatPipeAsync(token))));
            using (new EnvScope("COUCHCOOP_LEGACY_PAGE", "0"))
            {
                await PartAsync("seat pipe without legacy page", token => Served(() => SeatPipeAsync(token)));
                await PartAsync("host relay without legacy page", token => Served(() => SessionSeatsAsync(token,
                    profile: true, secure: false, minor1: true)));
            }
            await PartAsync("seats", token => Served(() => SessionSeatsAsync(token)));
            await PartAsync("relayed picture shape", token => Served(() => RelayedSessionAspectAsync(token, Check)));
            await PartAsync("relayed still particles", token => Served(() => RelayedParticleSettingsAsync(token, Check)));
            await PartAsync("webtransport", token => Served(() => SessionWebTransportRoutesAsync(token, Check)));
            await PartAsync("audio", token => Served(() => SessionAudioRoutesAsync(token, Check)));
            await PartAsync("profile", token => Served(() => ProfileRoutesAsync(token, Check)));
            await PartAsync("sound", token => Served(() => SessionSoundRoutesAsync(token, Check)));
            checks += 2;
            TouchModDecisionChecks(Check);
            IncludedTouchModCheck(Check);
            await PartAsync("touch viewers", token => TouchModViewerRoutesAsync(token, Check));
            await PartAsync("touch sessions", token => TouchModSessionRoutesAsync(token, Check));
            await PartAsync("touch records", token => TouchModRecordRoutesAsync(token, Check));
            await PartAsync("touch choices", token => TouchModChoiceRoutesAsync(token, Check));
            await PartAsync("touch seat records", token => TouchModSeatRecordRoutesAsync(token, Check));
            TouchModPointerMarkParserChecks(Check);
            await PartAsync("pointer marks", token => TouchModPointerMarkRoutesAsync(token, Check));
            await PartAsync("touch profile", token => TouchModProfileRoutesAsync(token, Check));
        }
        finally
        {
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, previousOrigin);
            Environment.SetEnvironmentVariable(StreamingSeatDescriptor.DirectEnvironmentVariable, previousDirect);
        }
        Console.WriteLine($"Session v1: {checks} assertions");
    }

    private static int ReplaySessionVectors(string path)
    {
        using var vectors = JsonDocument.Parse(File.ReadAllBytes(path));
        var count = 0;
        var marked = 0;
        foreach (var scenario in vectors.RootElement.EnumerateObject())
        {
            // Both belong to one join.
            uint last = 0;
            var marks = false;
            foreach (var step in scenario.Value.EnumerateArray())
            {
                if (!step.GetProperty("expected").TryGetProperty("effects", out var effects)) continue;
                foreach (var effect in effects.EnumerateArray())
                {
                    // The client was given the record that says the host reads marks.
                    if (effect.TryGetProperty("type", out var given) && given.GetString() == "settings"
                        && effect.TryGetProperty("gestures", out _)) marks = true;
                    if (!effect.TryGetProperty("message", out var message)) continue;
                    var wire = SessionWire.Parse(Encoding.UTF8.GetBytes(message.GetRawText()));
                    var type = wire.GetProperty("type").GetString();
                    if (type == "join")
                    {
                        (last, marks) = (0, false);
                        if (wire.GetProperty("layer").GetString() == "C")
                        {
                            _ = SessionWire.Join(wire);
                            count++;
                        }
                    }
                    if (type == "input")
                    {
                        var input = SessionWire.Input(wire, last++, true, marks: marks);
                        var action = wire.GetProperty("action");
                        Expect(input.Ack == true && input.RequestId == last.ToString(), "ordered golden input");
                        Expect((input.PointerDevice is not null) == action.TryGetProperty("pointer", out _)
                            && input.PointerCanceled == action.TryGetProperty("cancelled", out _), "golden pointer marks");
                        if (input.PointerDevice is not null) marked++;
                        count++;
                    }
                }
            }
        }
        Console.WriteLine($"Session v1 golden joins and inputs: {count}, marked inputs: {marked}");
        return count;
    }
}
