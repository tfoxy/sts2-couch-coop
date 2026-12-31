using System.Text;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Core.Artifacts;
using Spirectl.Sts2.Core.Models;
using Spirectl.Sts2.Core.Protocol;
using Spirectl.Sts2.Core.Reference;
using Spirectl.Sts2.Core.SceneInspection;
using Spirectl.Sts2.Embedding;

internal sealed partial class BrowserServerRouteTests
{
    /// <summary>Sets an environment variable for the scope's lifetime, restoring the previous value on dispose.</summary>
    private sealed class EnvScope : IDisposable
    {
        private readonly string _name;
        private readonly string? _previous;

        public EnvScope(string name, string? value)
        {
            _name = name;
            _previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
    }

    // A seat process that only remembers being killed.
    private sealed class SeatProcessStub : IHeadlessProcess
    {
        private int _killed;
        public bool Killed => Volatile.Read(ref _killed) != 0;
        public int Id => 20002;
        public bool HasExited => Killed;
        public int ExitCode => 0;
        public bool RequestGracefulStop() => false;
        public void Kill() => Interlocked.Exchange(ref _killed, 1);
        public void Dispose() { }
    }

    private static RuntimeSceneDelta BuildSampleSceneDelta()
    {
        var node = new RuntimeSceneNodeDelta(
            Id: "1001",
            ParentId: null,
            Name: "Card",
            NodeType: "NinePatchRect",
            // Legacy global `Rect` is no longer populated by the watcher and is dropped from the wire DTO; the
            // watcher now carries placement as the node's local `Transform` (origin = position) plus its
            // node-local `LocalRect` (size). Mirror that current contract so this exercises the real wire shape.
            Rect: null,
            Visible: true,
            Opacity: 1,
            ZIndex: 0,
            Rotation: 0,
            Texture: null,
            NinePatch: true,
            Text: null,
            Transform: new RuntimeSceneTransform2DSnapshot(
                new RuntimeSceneVector2Snapshot(1, 0),
                new RuntimeSceneVector2Snapshot(0, 1),
                new RuntimeSceneVector2Snapshot(100, 200)),
            LocalRect: new RuntimeSceneRect2Snapshot(
                new RuntimeSceneVector2Snapshot(0, 0),
                new RuntimeSceneVector2Snapshot(320, 480)));

        return new RuntimeSceneDelta(
            Full: true,
            ScreenType: "run",
            ScreenInstanceId: "instance-1",
            Upserts: [node],
            RemovedIds: [],
            OrderedIds: ["1001"],
            TransformSpace: "local");
    }

    // A variant of the sample delta for the gate suite: a distinct node id + originX (so a specific frame can
    // be matched on the wire) and an explicit draw order (so a structural send is produced). The screen
    // discriminator is deliberately IDENTICAL to BuildSampleSceneDelta's, so pushing these never trips the
    // scene-path session re-send and the suite reads only the frames it asked for.
    private static RuntimeSceneDelta BuildSampleSceneDelta(
        string id,
        double originX,
        bool full,
        IReadOnlyList<string> orderedIds)
    {
        var node = new RuntimeSceneNodeDelta(
            Id: id,
            ParentId: null,
            Name: "Card" + id,
            NodeType: "NinePatchRect",
            Rect: null,
            Visible: true,
            Opacity: 1,
            ZIndex: 0,
            Rotation: 0,
            Texture: null,
            NinePatch: true,
            Text: null,
            Transform: new RuntimeSceneTransform2DSnapshot(
                new RuntimeSceneVector2Snapshot(1, 0),
                new RuntimeSceneVector2Snapshot(0, 1),
                new RuntimeSceneVector2Snapshot((float)originX, 200)),
            LocalRect: new RuntimeSceneRect2Snapshot(
                new RuntimeSceneVector2Snapshot(0, 0),
                new RuntimeSceneVector2Snapshot(320, 480)));

        return new RuntimeSceneDelta(
            Full: full,
            ScreenType: "run",
            ScreenInstanceId: "instance-1",
            Upserts: [node],
            RemovedIds: [],
            OrderedIds: orderedIds,
            TransformSpace: "local");
    }

    private sealed class TempStaticRoot : IDisposable
    {
        public TempStaticRoot()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "couchcoop-static-" + Guid.NewGuid().ToString("N"), "frontend");
            Directory.CreateDirectory(Path);
            Directory.CreateDirectory(LegacyPath);
            File.WriteAllText(System.IO.Path.Combine(LegacyPath, "index.html"), "<!doctype html><div>legacy-index</div>");
            File.WriteAllText(System.IO.Path.Combine(Path, "index.html"), "<!doctype html><div>spa-index</div>");
            File.WriteAllText(System.IO.Path.Combine(Path, "app.js"), "console.log('app');");
            File.WriteAllText(System.IO.Path.Combine(Path, "manifest.webmanifest"), "{\"name\":\"couchcoop-manifest\"}");

            // The boot manifest is emitted by the frontend build as an EXTENSIONLESS file named `app-boot`
            // (a `*.json` here would be scanned as a mod manifest by STS2 and logged as an error). The
            // `/app-boot.json` route reads it via StaticSpaFileProvider.BootManifestDiskName and re-emits it.
            File.WriteAllText(
                System.IO.Path.Combine(LegacyPath, "app-boot"),
                "{\"entry\":\"/legacy/app/index-testhash1.js\",\"css\":[\"/legacy/app/index-testhash1.css\"],\"buildId\":\"testhash1\",\"bootProtocol\":1}\n");

            // The shipped icon PNGs are the FAIL-OPEN fallback for the game-rendered ones, so a static root
            // without them cannot exercise that branch. Content is a marker, not a PNG — the route forwards
            // bytes verbatim and never parses them.
            var icons = System.IO.Path.Combine(Path, "icons");
            Directory.CreateDirectory(icons);
            foreach (var icon in CouchCoopAppIcons.All)
            {
                File.WriteAllText(System.IO.Path.Combine(Path, icon.StaticRelativePath), "shipped-icon-" + icon.SizePx.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        public string Path { get; }
        public string LegacyPath => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, "frontend-legacy");

        public void Dispose() => Directory.Delete(System.IO.Path.GetDirectoryName(Path)!, recursive: true);
    }

    private sealed class TempResourceCacheRoot : IDisposable
    {
        public TempResourceCacheRoot()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "couchcoop-resource-cache-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class CountingAssetAdapter(byte[] bytes, string contentType) : ICouchCoopAssetHttpAdapter
    {
        public int Calls { get; private set; }

        public Task<CouchCoopAssetHttpResponse> TryGetAssetAsync(string opaqueKey, CouchCoopResourceFormat format = CouchCoopResourceFormat.Raw, CouchCoopAssetRenderSize renderSize = default, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(CouchCoopAssetHttpResponse.Found(
                bytes,
                contentType,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));
        }
    }

    private sealed class CapturingAssetAdapter : ICouchCoopAssetHttpAdapter
    {
        public string? LastKey { get; private set; }

        public CouchCoopResourceFormat LastFormat { get; private set; }

        public CouchCoopAssetRenderSize LastRenderSize { get; private set; }

        public Task<CouchCoopAssetHttpResponse> TryGetAssetAsync(string opaqueKey, CouchCoopResourceFormat format = CouchCoopResourceFormat.Raw, CouchCoopAssetRenderSize renderSize = default, CancellationToken cancellationToken = default)
        {
            LastKey = opaqueKey;
            LastFormat = format;
            LastRenderSize = renderSize;
            if (string.Equals(opaqueKey, "res://images/icon.ico", StringComparison.Ordinal))
            {
                return Task.FromResult(CouchCoopAssetHttpResponse.Found(
                    [0, 0, 1, 0],
                    "image/x-icon",
                    new Dictionary<string, string> { ["Cache-Control"] = "public, max-age=31536000, immutable" }));
            }

            if (opaqueKey.StartsWith("res://shaders/subresource_fixture.tres::Shader_", StringComparison.Ordinal))
            {
                var body = opaqueKey.EndsWith("Shader_aaaaa", StringComparison.Ordinal)
                    ? "shader_type canvas_item; uniform float a = 1.0;"
                    : opaqueKey.EndsWith("Shader_bbbbb", StringComparison.Ordinal)
                        ? "shader_type canvas_item; uniform float b = 2.0;"
                        : null;
                if (body is null)
                    return Task.FromResult(CouchCoopAssetHttpResponse.Missing(new CouchCoopAssetHttpError(
                        "missing-subresource", "The parent does not contain the named sub-resource.", "key", opaqueKey)));
                return Task.FromResult(CouchCoopAssetHttpResponse.Found(
                    Encoding.UTF8.GetBytes(body),
                    "text/plain; charset=utf-8",
                    new Dictionary<string, string> { ["Cache-Control"] = "public, max-age=31536000, immutable" }));
            }

            if (string.Equals(opaqueKey, "res://scenes/cards/card_grid.tscn::GradientTexture2D_pcr5u", StringComparison.Ordinal))
                return Task.FromResult(CouchCoopAssetHttpResponse.Found(
                    Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/aV8AAAAASUVORK5CYII="),
                    "image/png",
                    new Dictionary<string, string> { ["Cache-Control"] = "public, max-age=31536000, immutable" }));

            if (opaqueKey.Contains("missing", StringComparison.Ordinal))
            {
                return Task.FromResult(CouchCoopAssetHttpResponse.Missing(new CouchCoopAssetHttpError(
                    "missing-asset",
                    "Asset was not found.",
                    "key",
                    opaqueKey,
                    [
                        new EmbeddableAssetNotice("missing-asset", "error", "Asset was not found.", "key")
                    ])));
            }

            return Task.FromResult(CouchCoopAssetHttpResponse.Found(
                [1, 2, 3],
                "image/png",
                new Dictionary<string, string> { ["Cache-Control"] = "public, max-age=31536000, immutable" }));
        }
    }

    // internal: RunPresenceTests drives the recorder directly to count state reads.
    internal enum RuntimeStateMode
    {
        MultiplayerRun,
        Lobby,
        Unsupported,
        SingleplayerAmbiguous,
        SingleplayerSafe
    }

    internal sealed class RecordingSpirectlRuntime : IRuntimeCapabilitySource, IRuntimeAssetSource, IAnimationHintSource, IRuntimeSceneDeltaSource, IGameModelSource, ISpineCatalogSource, ISpineGeoClipBaker, ISemanticActionSource, IRuntimeSceneWatchControlSource, IInjectedInputControlSource
    {
        public IRuntimeSceneWatchControls SceneWatchControls => Spirectl.Sts2.Live.Sts2RuntimeSceneWatchControls.Instance;
        private readonly RecordingAssetProvider _assets;

        public RecordingSpirectlRuntime()
        {
            _assets = new RecordingAssetProvider(Calls);
            _assets.Owner = this;
        }

        public List<string> Calls { get; } = [];
        public bool AssetExtractionSupported { get; set; } = true;
        public bool StateSupported { get; set; } = true;
        public bool SemanticActionsSupported { get; set; } = true;
        public Exception? SpineCatalogException { get; set; }
        public SpineCatalogOperationResult SpineCatalog { get; set; } = SpineCatalogOperationResult.Success(
            DataSourceKind.Stub,
            provisional: false,
            scannedSceneCount: 0,
            spineNodeCount: 0,
            entries: [],
            failures: [],
            notes: []);
        public RuntimeStateMode Mode { get; set; } = RuntimeStateMode.MultiplayerRun;
        // The lobby's netGameType. "host" is what opens the mirror SPAWN window
        // (CouchCoopLobbyParticipation.DescribeMirrorJoinContext reads exactly this), so a test that needs the join
        // handler to actually reach HeadlessClientManager sets it. Defaults to the pre-existing "multiplayer" so
        // every other assert in this file sees the state it always did.
        public string LobbyNetGameType { get; set; } = "multiplayer";
        // The typed roster for the screen `Mode` describes. The session envelope reads this through
        // `NewEnvelopeFactory`; route tests can change Mode without constructing a game snapshot.
        public RosterFacts? Roster()
            => Mode switch
            {
                RuntimeStateMode.Lobby => new RosterFacts(
                    "screens/character_select_screen",
                    new RosterLobby(
                        LobbyNetGameType,
                        "Alice",
                        IsSavedRun: false,
                        [new RosterLobbySeat("Alice", "Alice", "ironclad", true), new RosterLobbySeat("Bob", "Bob", "silent", true)],
                        []),
                    Run: null),
                RuntimeStateMode.Unsupported => new RosterFacts("main-menu", null, null),
                RuntimeStateMode.SingleplayerAmbiguous => new RosterFacts("run", null, RunRoster("singleplayer", "Alice")),
                RuntimeStateMode.SingleplayerSafe => new RosterFacts("run", null, RunRoster("multiplayer", "Alice")),
                _ => new RosterFacts("run", null, RunRoster("multiplayer", "Alice", "Bob")),
            };

        private static RosterRun RunRoster(string netType, params string[] playerIds)
            => new(
                netType,
                "Alice",
                [.. playerIds.Select(id => new RosterRunSeat(id, id, id == "Alice" ? "ironclad" : "silent", IsHost: id == "Alice", IsConnected: true))]);

        /// <summary>The lobby cap the fake game reports; null is "no lobby screen".</summary>
        public int? LobbyCap { get; set; }

        /// <summary>How many session reads (roster plus, when asked, the cap) this fake game has answered.</summary>
        public int SessionReads => Volatile.Read(ref _sessionReads);
        private int _sessionReads;

        public SessionFacts SessionFactsFor(bool withLobbyCap)
        {
            Interlocked.Increment(ref _sessionReads);
            return new SessionFacts(Roster(), withLobbyCap ? LobbyCap : null);
        }

        /// <summary>
        /// The envelope factory a route test hands its server: this runtime for everything the spirectl ports carry, and
        /// this fake game as the reader of the roster the session envelope is classified from.
        /// </summary>
        public BrowserStateEnvelopeFactory NewEnvelopeFactory(MirrorSeatDirectory? mirrorSeats = null,
            Action<string>? hostLog = null, Action<ulong>? disconnectSeatPeer = null)
            => new(
                new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(this, this, this, this, this, this, this, this, this),
                    hostLog, disconnectSeatPeer),
                mirrorSeats: mirrorSeats,
                readSessionFacts: SessionFactsFor);

        public ManualResetEventSlim? ExecuteActionGate { get; set; }
        public bool ActionSucceeds { get; set; }
        internal Action? OnAction;
        private int _inputCancellations;
        internal Action? OnInputCancellation;
        public int InputCancellations => Volatile.Read(ref _inputCancellations);
        public void CancelInjectedInput()
        {
            Interlocked.Increment(ref _inputCancellations);
            OnInputCancellation?.Invoke();
        }
        public EmbeddableActionRequest? LastActionRequest { get; private set; }
        public EmbeddableAssetRequest? LastAssetRequest { get; set; }

        public ISpirectlAssetProvider Assets => _assets;

        public EmbeddableRuntimeCapabilities GetCapabilities()
        {
            Calls.Add("GetCapabilities");
            return new EmbeddableRuntimeCapabilities(
                "spirectl/v1",
                "test-game",
                "test-bridge",
                "embedded",
                RuntimeAttachmentState.Attached,
                DataSourceKind.Stub,
                Provisional: false,
                [
                    new EmbeddableRuntimeCapability(
                        CouchCoopRuntimeHost.StateCapability,
                        CouchCoopRuntimeHost.StateCapability,
                        Supported: StateSupported,
                        Provisional: false,
                        UnsupportedReason: StateSupported ? null : "state disabled by test"),
                    Capability(CouchCoopRuntimeHost.GameModelsCapability),
                    new EmbeddableRuntimeCapability(
                        CouchCoopRuntimeHost.SemanticActionsCapability,
                        CouchCoopRuntimeHost.SemanticActionsCapability,
                        Supported: SemanticActionsSupported,
                        Provisional: false,
                        UnsupportedReason: SemanticActionsSupported ? null : "semantic actions disabled by test"),
                    new EmbeddableRuntimeCapability(
                        CouchCoopRuntimeHost.AssetExtractionCapability,
                        CouchCoopRuntimeHost.AssetExtractionCapability,
                        Supported: AssetExtractionSupported,
                        Provisional: false,
                        UnsupportedReason: AssetExtractionSupported ? null : "asset extraction disabled by test"),
                    Capability(CouchCoopRuntimeHost.LiveSts2HostCapability),
                    Capability(CouchCoopRuntimeHost.AnimationHintsCapability),
                    Capability(CouchCoopRuntimeHost.SpineCatalogCapability),
                    Capability(CouchCoopRuntimeHost.SceneCapability)
                ],
                [
                    Action(SemanticActionKind.SelectMapNode),
                    Action(SemanticActionKind.SetScrollOffset),
                ]);
        }

        private static ActionDescriptorSnapshot Action(SemanticActionKind kind)
            => new(kind.ToString(), kind, kind.ToString(), "", false, ActionImplementationStatus.Implemented, []);

        public SpineCatalogOperationResult GetSpineCatalog(SpineCatalogRequestSnapshot request)
        {
            Calls.Add("GetSpineCatalog");
            if (SpineCatalogException is not null)
            {
                throw SpineCatalogException;
            }

            return SpineCatalog;
        }

        public SpineGeoClipBakeResultSnapshot BakeSpineGeoClip(SpineGeoClipBakeRequestSnapshot request)
            => throw new NotSupportedException();

        /// <summary>
        /// The roster the typed reader would report for the game this runtime describes (the parity oracle's projection,
        /// TEST ONLY like the oracle), re-derived on every call so a test that changes <see cref="Mode"/> mid-run sees the
        /// change. Counts no state read.
        /// </summary>
        public RosterFacts? CurrentRoster() => Roster();

        /// <summary>
        /// The typed facts a join reads (the roster, run presence, the lobby cap) answering for the game this runtime
        /// describes. A test that joins over a socket installs it (<see cref="InstallGameFacts"/>) because the join no
        /// longer reads the game through the state source.
        /// </summary>
        public CouchCoopGameFactsTests.FakeFacts GameFacts()
            => new()
            {
                RosterRead = CurrentRoster,
                RunRead = () => Roster()?.Run is not null,
                CapRead = () => LobbyCap,
            };

        /// <summary>
        /// Points the typed facts front at <paramref name="facts"/> (default: <see cref="GameFacts"/>) until the returned
        /// scope is disposed.
        /// </summary>
        public IDisposable InstallGameFacts(CouchCoopGameFactsTests.FakeFacts? facts = null)
        {
            var previous = CouchCoopGameFacts.Source;
            CouchCoopGameFacts.Source = facts ?? GameFacts();
            return new FactsScope(previous);
        }

        private sealed class FactsScope(IGameFacts previous) : IDisposable
        {
            public void Dispose() => CouchCoopGameFacts.Source = previous;
        }

        public EmbeddableAssetBatchResult GetPresentationAssets(PresentationAssetBatchRequest request)
        {
            Calls.Add("GetPresentationAssets");
            return new EmbeddableAssetBatchResult("ok", []);
        }

        public EmbeddableActionResult ExecuteAction(EmbeddableActionRequest request)
        {
            Calls.Add("ExecuteAction");
            LastActionRequest = request;
            ExecuteActionGate?.Wait(TimeSpan.FromSeconds(5));
            OnAction?.Invoke();
            if (ActionSucceeds) return new EmbeddableActionResult(true, null, null);
            return new EmbeddableActionResult(false, null, new EmbeddableRuntimeError("semantic-failed", "semantic upstream failure"));
        }

        private Action<RuntimeSceneDelta>? _sceneObserver;
        private int _sceneSubscribeCount;
        private int _sceneDisposeCount;

        // Whether the server currently holds a LIVE scene-watch subscription. The scene producer is by far
        // the most expensive thing a host does, and the stream gate's whole point is that it stops while every
        // viewer sits on the join picker — so the tests assert on this, not merely on the absence of frames.
        public bool SceneSubscriptionActive
            => Volatile.Read(ref _sceneSubscribeCount) > Volatile.Read(ref _sceneDisposeCount);

        public int SceneSubscribeCount => Volatile.Read(ref _sceneSubscribeCount);

        public IDisposable SubscribeRuntimeSceneDelta(
            RuntimeSceneSubscriptionRequest request,
            Action<RuntimeSceneDelta> onDelta,
            Action<EmbeddableRuntimeError>? onError = null)
        {
            _sceneObserver = onDelta;
            Interlocked.Increment(ref _sceneSubscribeCount);
            if (ReplayFullSceneOnSubscribe && _lastFullScene is { } full) onDelta(full);
            // Deliberately does NOT clear `_sceneObserver` on dispose: a test can then keep driving deltas at the
            // (orphaned) observer to prove the server's fan-out itself drops them for a gated connection, without
            // racing an earlier connection's asynchronous teardown.
            return new CountingDisposable(this);
        }

        private sealed class CountingDisposable(RecordingSpirectlRuntime owner) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    Interlocked.Increment(ref owner._sceneDisposeCount);
            }
        }

        // Drive a live scene delta to the observer — the test's stand-in for the live watcher tick, used
        // to exercise the server's scene-delta broadcast fan-out.
        public void PushSceneDelta(RuntimeSceneDelta delta)
        {
            if (delta.Full) _lastFullScene = delta;
            _sceneObserver?.Invoke(delta);
        }

        // The real watcher answers every new subscription with a full scene; a test that moves the presentation
        // while a page watches asks for that here.
        public bool ReplayFullSceneOnSubscribe { get; set; }
        private RuntimeSceneDelta? _lastFullScene;

        // Multiple independent subscribers, keyed by id, mirroring the real bridge's
        // EmbeddableAnimationHintHub: each SubscribeAnimationHints gets its own subscription and Publish fans
        // out to ALL of them.
        private readonly object _animHintGate = new();
        private readonly Dictionary<ulong, Action<TweenAnimationHint>> _animHintObservers = [];
        private ulong _nextAnimHintSubscriberId = 1;

        // Capture the collector's subscription so a test can drive tween-timing hints, mirroring the combat
        // observer capture. Subscribing is what enables the producer in production; here it just wires the
        // push seam. The returned disposable removes only this subscriber (again mirroring the real hub).
        public IDisposable SubscribeAnimationHints(
            AnimationHintSubscriptionRequest request,
            Action<TweenAnimationHint> onHint,
            Action<EmbeddableRuntimeError>? onError = null)
        {
            ulong id;
            lock (_animHintGate)
            {
                id = _nextAnimHintSubscriberId++;
                _animHintObservers[id] = onHint;
            }

            return new AnimationHintSubscription(this, id);
        }

        // Drive a tween-timing hint to every live subscriber — the test's stand-in for the live tween hook,
        // used to exercise the server embedding hints in the next broadcast state frame.
        public void PushAnimationHint(string scene, string nodePath, string prop, double durationMs, string? trans = null, string? ease = null)
        {
            var hint = new TweenAnimationHint(scene, nodePath, prop, To: null, durationMs, trans, ease);
            Action<TweenAnimationHint>[] observers;
            lock (_animHintGate)
            {
                observers = [.. _animHintObservers.Values];
            }

            foreach (var observer in observers)
            {
                observer(hint);
            }
        }

        private void RemoveAnimationHintSubscriber(ulong id)
        {
            lock (_animHintGate)
            {
                _animHintObservers.Remove(id);
            }
        }

        private sealed class AnimationHintSubscription(RecordingSpirectlRuntime owner, ulong id) : IDisposable
        {
            private RecordingSpirectlRuntime? _owner = owner;

            public void Dispose()
            {
                var owner = _owner;
                _owner = null;
                owner?.RemoveAnimationHintSubscriber(id);
            }
        }

        public async IAsyncEnumerable<TweenAnimationHint> WatchAnimationHintsAsync(
            AnimationHintSubscriptionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ModelCatalogOperationResult GetModels(ModelCatalogRequestSnapshot request)
        {
            Calls.Add("GetModels");
            if (request.Family is not "characters" and not "relics")
            {
                return ModelCatalogOperationResult.Failure(
                    DataSourceKind.Stub,
                    provisional: false,
                    request.Family,
                    "en",
                    ModelCatalogStatus.UnsupportedFamily,
                    "unsupported-model-family",
                    "Model family is unsupported by the test runtime.",
                    []);
            }

            var models = new List<GameModelSnapshot>();
            var missing = new List<string>();
            foreach (var id in request.Ids)
            {
                if (request.Family == "characters" && id == "ironclad")
                {
                    models.Add(new CharacterGameModelSnapshot(
                        Id: "ironclad",
                        Title: "Ironclad",
                        NameColor: "#ff0000",
                        StartingHp: 80,
                        StartingGold: 99,
                        MaxEnergy: 3,
                        EnergyLabelOutlineColor: "#000000",
                        BaseOrbSlotCount: 0,
                        ShouldAlwaysShowStarCounter: false,
                        StartingRelics: ["burning_blood"],
                        CharacterSelectTitle: "Ironclad",
                        CharacterSelectDesc: "A sturdy test character.",
                        UnlockText: null,
                        DialogueColor: "#ffffff",
                        SpeechBubbleColor: "#111111",
                        MapDrawingColor: "#222222",
                        VisualsAssetKey: "model:character:ironclad:visuals",
                        IconAssetKey: "model:character:ironclad:icon",
                        IconOutlineAssetKey: "model:character:ironclad:icon-outline",
                        EnergyCounterAssetKey: "model:character:ironclad:energy",
                        MerchantAnimAssetKey: null,
                        RestSiteAnimAssetKey: null,
                        CharacterSelectBgAssetKey: null,
                        CharacterSelectBgSpineStillAssetKey: null,
                        CharacterSelectIconAssetKey: null,
                        CharacterSelectLockedIconAssetKey: null,
                        MapMarkerAssetKey: "model:character:ironclad:map-marker",
                        IconPath: null,
                        IconOutlinePath: null,
                        EnergyCounterPath: null,
                        MerchantAnimPath: null,
                        RestSiteAnimPath: null,
                        CharacterSelectBgPath: null,
                        CharacterSelectIconPath: null,
                        CharacterSelectLockedIconPath: null,
                        MapMarkerPath: null));
                }
                else if (request.Family == "relics" && id == "burning_blood")
                {
                    models.Add(new RelicGameModelSnapshot(
                        Id: "burning_blood",
                        Title: "Burning Blood",
                        Flavor: "It pulses warmly.",
                        Description: "Heal after combat.",
                        IconPath: "res://burning_blood.png",
                        IconOutlinePath: null,
                        BigIconPath: null,
                        Rarity: "starter",
                        IconAssetKey: "model:relic:burning_blood:icon",
                        IconOutlineAssetKey: "model:relic:burning_blood:outline",
                        BigIconAssetKey: "model:relic:burning_blood:big",
                        PoolId: null,
                        IsTradable: false,
                        IsAllowedInShops: false,
                        HasUponPickupEffect: false,
                        SpawnsPets: false,
                        AddsPet: false,
                        IsStackable: false,
                        MerchantCost: 0,
                        ShowCounter: false,
                        FlashSfx: null));
                }
                else
                {
                    missing.Add(id);
                }
            }

            return ModelCatalogOperationResult.Success(
                DataSourceKind.Stub,
                provisional: false,
                request.Family,
                "en",
                missing.Count == 0 ? ModelCatalogStatus.Ok : ModelCatalogStatus.Partial,
                models,
                missing,
                []);
        }

        // Required by ISpirectlRuntime; no route reads game reference data any more.
        public ReferenceOperationResult GetReference(ReferenceRequestSnapshot request)
        {
            Calls.Add("GetReference");
            return ReferenceOperationResult.Success(
                DataSourceKind.Stub,
                provisional: false,
                topic: request.Topic,
                status: ReferenceStatus.UnsupportedTopic,
                payload: null,
                missingKeys: [],
                notices: []);
        }

        private static EmbeddableRuntimeCapability Capability(string id)
            => new(id, id, Supported: true, Provisional: false, UnsupportedReason: null);

        public void ResetActionProbe()
        {
            LastActionRequest = null;
        }

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

        private sealed class RecordingAssetProvider(List<string> calls) : ISpirectlAssetProvider
        {
            public RecordingSpirectlRuntime? Owner { get; set; }

            public EmbeddableAssetResult GetAsset(EmbeddableAssetRequest request)
            {
                calls.Add("Assets.GetAsset");
                if (Owner is not null)
                {
                    Owner.LastAssetRequest = request;
                }

                if (request.Key.StartsWith("missing", StringComparison.Ordinal))
                {
                    return new EmbeddableAssetResult(
                        false,
                        null,
                        new EmbeddableAssetError(
                            "missing-asset",
                            "Asset was not found.",
                            "key",
                            request.Key,
                            [new EmbeddableAssetNotice("missing-asset", "error", "Asset was not found.", "key")]));
                }

                if (request.Key.StartsWith("spine://", StringComparison.Ordinal))
                {
                    return BuildSpineClipResult(request);
                }

                // The /bg/ route's composed static-background render (and its literal-scene fallback),
                // plus the EVENT family's literal backdrop-scene render (/bg/events/<id>).
                // The payload ECHOES the requested codec, exactly as the real extractor does — the /bg/ URL now
                // carries no file extension, so Content-Type is the only thing that names the encoding and a fake
                // that always answered "png" could not tell a working codec switch from a broken one. A key naming
                // "missing" fails structurally so the route's 404 is testable.
                if (request.Key.StartsWith("composed://combat-background/", StringComparison.Ordinal)
                    || request.Key.EndsWith("_background.tscn", StringComparison.Ordinal)
                    || request.Key.StartsWith("res://scenes/screens/char_select/char_select_bg_", StringComparison.Ordinal)
                    || request.Key.StartsWith("res://scenes/events/background_scenes/", StringComparison.Ordinal)
                    || request.Key.StartsWith("scene-subtree://", StringComparison.Ordinal))
                {
                    if (request.Key.Contains("missing", StringComparison.Ordinal))
                    {
                        return new EmbeddableAssetResult(
                            false,
                            null,
                            new EmbeddableAssetError("missing-asset", "Background was not found.", "key", request.Key));
                    }

                    var (bgFormat, bgContentType, bgBytes) = request.Format switch
                    {
                        "jpg" or "jpeg" => ("jpeg", "image/jpeg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }),
                        "webp" => ("webp", "image/webp", [(byte)'R', (byte)'I', (byte)'F', (byte)'F']),
                        _ => ("png", "image/png", [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]),
                    };

                    return new EmbeddableAssetResult(
                        true,
                        new EmbeddableAssetPayload(
                            request.RequestId ?? string.Empty,
                            request.Key,
                            "image",
                            bgFormat,
                            bgContentType,
                            request.RenderWidth ?? 1920,
                            request.RenderHeight ?? 1080,
                            bgBytes,
                            [],
                            new EmbeddableAssetProvenance("bg", request.Key, request.Key, "combat_background", "test"),
                            []),
                        null);
                }

                // Emulate spirectl's `.tres` format contract (asserted end-to-end by spirectl's own
                // suites): a raster format ("png") routes an AtlasTexture `.tres` to cropped-region PNG bytes;
                // the structure-family formats serve the raw `[gd_resource]` text under "raw".
                if (request.Key.EndsWith(".tres", StringComparison.Ordinal))
                {
                    bool raster = string.Equals(request.Format, "png", StringComparison.Ordinal);
                    byte[] tresBytes = raster
                        ? [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]
                        : Encoding.UTF8.GetBytes("[gd_resource type=\"AtlasTexture\" format=3]\n");
                    return new EmbeddableAssetResult(
                        true,
                        new EmbeddableAssetPayload(
                            request.RequestId ?? string.Empty,
                            request.Key,
                            raster ? "image" : "resource",
                            raster ? "png" : "tres",
                            raster ? "image/png" : "text/plain; charset=utf-8",
                            raster ? 32 : 0,
                            raster ? 32 : 0,
                            tresBytes,
                            [],
                            new EmbeddableAssetProvenance("root", "source", "load", "runtime", "test"),
                            []),
                        null);
                }

                return new EmbeddableAssetResult(
                    true,
                    new EmbeddableAssetPayload(
                        request.RequestId ?? string.Empty,
                        request.Key,
                        "image",
                        "webp",
                        "image/webp",
                        32,
                        32,
                        [9, 8, 7],
                        [],
                        new EmbeddableAssetProvenance("root", "source", "load", "runtime", "test"),
                        []),
                    null);
            }

        public EmbeddableAssetBatchResult GetAssets(EmbeddableAssetBatchRequest request)
        {
            calls.Add("Assets.GetAssets");
            return new EmbeddableAssetBatchResult("ok", []);
        }
    }
}
