using CouchCoop.Mod.Session;
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Core.Artifacts;
using Spirectl.Sts2.Core.Models;
using Spirectl.Sts2.Core.SceneInspection;
using Spirectl.Sts2.Embedding;
using Spirectl.Sts2.Live;

namespace CouchCoop.Mod.Runtime;

public sealed class CouchCoopRuntimeHost : IDisposable, ICouchCoopCapabilityPolicy, IRuntimeAssetSource, IAnimationHintSource, ISemanticActionSource
{
    // The ids spirectl publishes, taken from its own constants rather than re-spelled here: a literal that
    // drifts from the published list reads as "no such capability" and refuses every call behind it, silently.
    // spirectl pins EmbeddableCapabilityIds against the list GetCapabilities() actually returns, so these names
    // are checked by its build, and a capability renamed upstream fails OUR compile instead of our runtime.
    public const string StateCapability = EmbeddableCapabilityIds.State;
    public const string GameModelsCapability = EmbeddableCapabilityIds.GameModels;
    public const string SemanticActionsCapability = EmbeddableCapabilityIds.SemanticActions;
    public const string AssetExtractionCapability = EmbeddableCapabilityIds.AssetExtraction;
    public const string SpineCatalogCapability = EmbeddableCapabilityIds.SpineCatalog;

    /// <summary>
    /// The capability id for baking a spine GEOCLIP (per-part posed geometry) rather than rendering a raster clip.
    /// </summary>
    /// <remarks>
    /// Published by spirectl and guarded on directly. It carried a fallback to
    /// <see cref="AssetExtractionCapability"/> for as long as this id was believed to be unpublished; it was
    /// published all along, so the fallback only ever masked which gate had refused.
    /// </remarks>
    public const string SpineGeoClipBakeCapability = EmbeddableCapabilityIds.SpineGeoClipBake;

    public const string LiveSts2HostCapability = EmbeddableCapabilityIds.LiveSts2Host;
    public const string AnimationHintsCapability = EmbeddableCapabilityIds.AnimationHints;

    // Live runtime scene-tree stream — the transport the mirror renders off. Kept independent of
    // StateCapability; CouchCoop uses typed game facts for roster and join decisions.
    public const string SceneCapability = EmbeddableCapabilityIds.SceneWatch;

    private readonly IRuntimeCapabilitySource _capabilitiesSource;
    private readonly IRuntimeAssetSource _assetsSource;
    private readonly IAnimationHintSource _animationHintSource;
    private readonly IRuntimeSceneDeltaSource _sceneDeltaSource;
    private readonly IGameModelSource _modelSource;
    private readonly ISpineCatalogSource _spineCatalogSource;
    private readonly ISpineGeoClipBaker _spineGeoClipBaker;
    private readonly ISemanticActionSource _actionSource;
    private readonly IRuntimeSceneWatchControlSource _sceneWatchControlSource;
    private readonly IRuntimeMultiplayerConnectionSource _multiplayerConnection;
    private readonly IDisposable? _lifetime;
    private readonly Action<string> _log;
    private readonly Action<ulong> _disconnectSeatPeer;
    private readonly Lazy<EmbeddableRuntimeCapabilities> _capabilities;
    // This runtime survives browser-server reloads. Its input ownership is game-thread-only.
    private readonly Dictionary<(SemanticActionKind Kind, string Control), string> _heldInputs = new();
    internal event Action? HeldInputsChanged;
    internal bool HoldsInput(string connection) => _heldInputs.ContainsValue(connection);
    private long _inputGeneration;
    private bool _cancellingInput;
    private bool _inputCancellationFailed;
    private long _reloadCancellationsOwed;
    private long _reloadCancellationsPaid;

    public CouchCoopRuntimeHost(CouchCoopRuntimeDependencies runtime, Action<string>? log = null,
        Action<ulong>? disconnectSeatPeer = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        _capabilitiesSource = runtime.Capabilities;
        _assetsSource = runtime.Assets;
        _animationHintSource = runtime.AnimationHints;
        _sceneDeltaSource = runtime.SceneDelta;
        _modelSource = runtime.Models;
        _spineCatalogSource = runtime.SpineCatalog;
        _spineGeoClipBaker = runtime.SpineGeoClipBaker;
        _actionSource = runtime.Actions;
        _sceneWatchControlSource = runtime.SceneWatchControls;
        _multiplayerConnection = runtime.MultiplayerConnection ?? EmptyMultiplayerConnectionSource.Instance;
        _lifetime = runtime.Lifetime;
        _log = log ?? CouchCoopLog.Stderr;
        _disconnectSeatPeer = disconnectSeatPeer ?? GameSeatPeerCleanup.Disconnect;
        _capabilities = new Lazy<EmbeddableRuntimeCapabilities>(
            DiscoverCapabilities,
            LazyThreadSafetyMode.ExecutionAndPublication);
        Assets = new HostedAssetProvider(this, _assetsSource.Assets);
    }

    public ISpirectlAssetProvider Assets { get; }
    public void CancelInjectedInput()
    {
        // Access-monitor teardown can run on a socket thread, outside the connection's input dispatcher.
        GameMainThread.Invoke(CancelInputOnGameThread);
    }

    private bool CancelInputOnGameThread()
    {
        if (_cancellingInput) return false;
        _cancellingInput = true;
        _inputCancellationFailed = true;
        try
        {
            if (_actionSource is not IInjectedInputControlSource input)
                throw new NotSupportedException("The runtime cannot safely cancel injected input.");
            input.CancelInjectedInput();
            var released = _heldInputs.Count != 0;
            _heldInputs.Clear();
            _inputGeneration++;
            _inputCancellationFailed = false;
            if (released) HeldInputsChanged?.Invoke();
            return true;
        }
        finally { _cancellingInput = false; }
    }

    // The loader publishes the debt with the generation. Neither publishing it nor posting payment waits
    // for the game thread. An input may overtake the post, so it also checks the debt before delivery.
    public void OweReloadInputCancellation() => Interlocked.Increment(ref _reloadCancellationsOwed);

    public void PostReloadInputCancellation()
    {
        void Pay()
        {
            try { PayReloadInputCancellation(); }
            catch (Exception exception) { _log($"reload input cancellation failed: {exception.GetType().Name}"); }
        }
        try
        {
            if (GameDeferred.HasDeferredQueue) GameDeferred.Post(Pay);
            else _ = GameMainThread.InvokeAsync(() => { Pay(); return Task.FromResult(true); });
        }
        catch (Exception exception) { _log($"reload input cancellation post failed: {exception.GetType().Name}"); }
    }

    private bool PayReloadInputCancellation()
    {
        while (_reloadCancellationsPaid < Volatile.Read(ref _reloadCancellationsOwed))
        {
            if (!CancelInputOnGameThread()) return false;
            _reloadCancellationsPaid++;
        }
        return true;
    }

    /// <summary>Cancel global input only when this connection still holds a control.</summary>
    public void ReleaseInput(string connection)
    {
        GameMainThread.Invoke(() =>
        {
            // Every currently held input is about to be released by the swap. A page claim must not
            // cancel it a second time before the deferred payment or the first new input.
            if (_reloadCancellationsPaid == Volatile.Read(ref _reloadCancellationsOwed)
                && _heldInputs.ContainsValue(connection)) CancelInputOnGameThread();
            return true;
        });
    }

    /// <summary>The connection whose input the game last executed. Game thread only.</summary>
    public string? LastBrowserInput => _lastBrowserInput.Connection;

    private (string? Connection, long Delivery) _lastBrowserInput;
    private long _browserInputDelivery;

    /// <summary>Execute raw browser input and record its delivered edges on the game thread.</summary>
    public EmbeddableActionResult ExecuteBrowserInput(string connection, EmbeddableActionRequest request, Func<bool>? current = null)
    {
        RequireCapability(SemanticActionsCapability);
        return GameMainThread.Invoke(() =>
        {
            // The publication guard also synchronizes with the debt being recorded. Recheck after payment:
            // a retired action that was already admitted must not press again after its generation was released.
            if (!PayReloadInputCancellation() || current?.Invoke() == false)
                return new EmbeddableActionResult(false, null, new EmbeddableRuntimeError("host-access-denied", "The input lifetime ended."));
            var generation = _inputGeneration;
            // The runtime can report success for an edge suppressed during a failed cancellation.
            var track = !_cancellingInput && !_inputCancellationFailed;
            // The game's setting callbacks can run inside the input's execution. Keep this connection visible
            // during delivery, but a refused or throwing input must not take credit for later choices.
            var previous = _lastBrowserInput;
            var delivery = ++_browserInputDelivery;
            if (track) _lastBrowserInput = (connection, delivery);
            var delivered = false;
            try
            {
                var result = _actionSource.ExecuteAction(request);
                delivered = result.Success;
                if (delivered && track && !_cancellingInput && !_inputCancellationFailed && generation == _inputGeneration)
                    RecordInput(connection, request);
                return result;
            }
            finally
            {
                // A successful nested delivery may already have superseded this one.
                if (track && !delivered && _lastBrowserInput.Delivery == delivery) _lastBrowserInput = previous;
            }
        }) ?? new EmbeddableActionResult(false, null, new EmbeddableRuntimeError("host-exiting", "The host is exiting."));
    }

    private void RecordInput(string connection, EmbeddableActionRequest request)
    {
        string? control = request.Kind switch
        {
            SemanticActionKind.MouseClick when request.MouseButton is RawMouseButtonKind.Left or RawMouseButtonKind.Right
                or RawMouseButtonKind.Middle => request.MouseButton.Value.ToString(),
            SemanticActionKind.KeyInput when Sts2BrowserKeyMap.TryMap(request.Key, out var key) => key.ToString(),
            SemanticActionKind.ControllerInput when Sts2BrowserPadMap.TryMapCandidates(request.ControllerInput, out var actions)
                => actions[0],
            _ => null
        };
        if (control is null) return;
        var id = (request.Kind, control);
        var pressed = request.Kind == SemanticActionKind.MouseClick ? request.MousePressed : request.KeyPressed;
        if (pressed == true)
        {
            if (_heldInputs.GetValueOrDefault(id) == connection) return;
            _heldInputs[id] = connection;
        }
        else if (!_heldInputs.Remove(id)) return;
        HeldInputsChanged?.Invoke();
    }

    /// <summary>Host-side seat lifecycle operation, exposed to the source-linked hot-reload server.</summary>
    public void DisconnectSeatPeer(ulong netId) => _disconnectSeatPeer(netId);
    public ISpineGeoClipBaker SpineGeoClipBaker => _spineGeoClipBaker;
    public EmbeddableAssetBatchResult GetPresentationAssets(PresentationAssetBatchRequest request)
    {
        ThrowIfExiting();
        return _assetsSource.GetPresentationAssets(request);
    }
    public IRuntimeSceneWatchControls SceneWatchControls => _sceneWatchControlSource.SceneWatchControls;
    public MultiplayerConnectionSnapshot? GetCurrentMultiplayerConnection()
    {
        ZeroClientGuard.EnterPort(ZeroClientEntries.MultiplayerConnectionRead);
        return _multiplayerConnection.GetCurrentMultiplayerConnection();
    }

    public IDisposable SubscribeMultiplayerConnection(Action<MultiplayerConnectionSnapshot> onEvent)
    {
        ZeroClientGuard.EnterPort(ZeroClientEntries.MultiplayerConnectionSubscribe);
        return _multiplayerConnection.SubscribeMultiplayerConnection(onEvent);
    }

    private sealed class EmptyMultiplayerConnectionSource : IRuntimeMultiplayerConnectionSource
    {
        public static EmptyMultiplayerConnectionSource Instance { get; } = new();

        public MultiplayerConnectionSnapshot? GetCurrentMultiplayerConnection() => null;

        public IDisposable SubscribeMultiplayerConnection(Action<MultiplayerConnectionSnapshot> onEvent)
            => EmptySubscription.Instance;

        private sealed class EmptySubscription : IDisposable
        {
            public static EmptySubscription Instance { get; } = new();
            public void Dispose() { }
        }
    }

    public EmbeddableRuntimeCapabilities Capabilities => _capabilities.Value;

    public IReadOnlyList<CouchCoopRuntimeNotice> Notices
        => [.. Capabilities.Capabilities.Select(CouchCoopRuntimeNotice.FromCapability)];

    public bool HasCapability(string capabilityId)
        => TryFindCapability(capabilityId, out var capability) && capability.Supported;

    public CouchCoopRuntimeNotice RequireCapability(string capabilityId)
    {
        ThrowIfExiting();
        if (!TryFindCapability(capabilityId, out var capability))
        {
            var missing = new CouchCoopRuntimeNotice(
                capabilityId,
                Supported: false,
                Provisional: true,
                UnsupportedReason: "The embedded spirectl runtime did not report this capability.");
            LogUnsupported(missing);
            throw new NotSupportedException($"Spirectl capability '{capabilityId}' is not reported.");
        }

        var notice = CouchCoopRuntimeNotice.FromCapability(capability);
        if (!notice.Supported)
        {
            LogUnsupported(notice);
            throw new NotSupportedException(
                $"Spirectl capability '{capabilityId}' is unsupported: {notice.UnsupportedReason ?? "no reason provided"}");
        }

        return notice;
    }

    public EmbeddableRuntimeCapabilities GetCapabilities() => Capabilities;

    // Subscribe ONCE to the live Godot-tween timing HINT stream. Distinct from the state and
    // combat-event subscriptions: hints are a hot, ephemeral, non-buffered PRE-ARM signal (no
    // sequence / ring / replay) used only to arm CSS transition timings. The FIRST subscription
    // ENABLES the producer's cheap "lite" capture path; disposing the LAST disables it. onHint fires
    // on the GAME thread at tween finalize, so it MUST be non-blocking (the collector only enqueues
    // into a bounded channel). Returns the subscription's IDisposable.
    public IDisposable SubscribeAnimationHints(
        AnimationHintSubscriptionRequest request,
        Action<TweenAnimationHint> onHint,
        Action<EmbeddableRuntimeError>? onError = null)
    {
        ZeroClientGuard.EnterPort(ZeroClientEntries.AnimationHintSubscribe);
        RequireCapability(AnimationHintsCapability);
        return _animationHintSource.SubscribeAnimationHints(request, onHint, onError);
    }

    public IAsyncEnumerable<TweenAnimationHint> WatchAnimationHintsAsync(
        AnimationHintSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        ZeroClientGuard.EnterPort(ZeroClientEntries.AnimationHintSubscribe);
        RequireCapability(AnimationHintsCapability);
        return _animationHintSource.WatchAnimationHintsAsync(request, cancellationToken);
    }

    // Subscribe ONCE to the live scene-DELTA stream (the "mirror" transport). The callback fires on a
    // background thread whenever the live tree changes; the first emission is a Full keyframe, then
    // incremental deltas. This is the read-only transport the mirror consumes.
    public IDisposable SubscribeRuntimeSceneDelta(
        RuntimeSceneSubscriptionRequest request,
        Action<RuntimeSceneDelta> onDelta,
        Action<EmbeddableRuntimeError>? onError = null)
    {
        ZeroClientGuard.EnterPort(ZeroClientEntries.SceneSubscribe);
        RequireCapability(SceneCapability);
        return new MainThreadLifetime(_sceneDeltaSource.SubscribeRuntimeSceneDelta(request, onDelta, onError));
    }

    public ModelCatalogOperationResult GetModels(ModelCatalogRequestSnapshot request)
    {
        RequireCapability(GameModelsCapability);
        return GameMainThread.Invoke(() => _modelSource.GetModels(request));
    }

    public SpineCatalogOperationResult GetSpineCatalog(SpineCatalogRequestSnapshot request)
    {
        RequireCapability(SpineCatalogCapability);
        return GameMainThread.Invoke(() => _spineCatalogSource.GetSpineCatalog(request));
    }

    /// <summary>
    /// Bake one (scene, node, animation) into a geoclip artifact DIRECTORY — per-part posed triangles, uvs, tints,
    /// blend mode, draw order and the atlas pages they sample. Forwarded exactly as
    /// <see cref="GetSpineCatalog"/> is, capability guard included.
    /// </summary>
    /// <remarks>
    /// BLOCKING, and NOT callable from the Godot MAIN THREAD: the runtime posts the bake onto that thread and
    /// waits for engine frames, so a call from there cannot make progress. spirectl checks it and answers a
    /// structured error instead of deadlocking, but the check is a belt — the only caller,
    /// <c>CouchCoopGeoclipProvider</c>, offloads with <c>Task.Run</c> behind the extraction gate, and that must
    /// stay that way.
    /// </remarks>
    public SpineGeoClipBakeResultSnapshot BakeSpineGeoClip(SpineGeoClipBakeRequestSnapshot request)
    {
        RequireCapability(SpineGeoClipBakeCapability);
        return _spineGeoClipBaker.BakeSpineGeoClip(request);
    }

    public EmbeddableActionResult ExecuteAction(EmbeddableActionRequest request)
    {
        RequireCapability(SemanticActionsCapability);
        return GameMainThread.Invoke(() => _actionSource.ExecuteAction(request))
            ?? new EmbeddableActionResult(false, null, new EmbeddableRuntimeError("host-exiting", "The host is exiting."));
    }

    public void Dispose()
    {
        if (_lifetime is not null) new MainThreadLifetime(_lifetime).Dispose();
    }

    private static void ThrowIfExiting()
    {
        if (CouchCoopMod.HostExiting) throw new OperationCanceledException("The host is exiting.");
    }

    // Runtime scene unsubscription and disposal can themselves synchronously dispatch to the game thread.
    private sealed class MainThreadLifetime(IDisposable inner) : IDisposable
    {
        public void Dispose() => GameMainThread.Invoke(() => { inner.Dispose(); return true; });
    }

    private EmbeddableRuntimeCapabilities DiscoverCapabilities()
    {
        var capabilities = _capabilitiesSource.GetCapabilities();
        foreach (var notice in capabilities.Capabilities
                     .Where(capability => !capability.Supported)
                     .Select(CouchCoopRuntimeNotice.FromCapability))
        {
            LogUnsupported(notice);
        }

        return capabilities;
    }

    /// <summary>
    /// Which capability id the geoclip bake is guarded on: the dedicated one when this runtime publishes it at
    /// all (supported or not — an explicitly UNSUPPORTED entry must still be honoured, and
    /// <see cref="RequireCapability"/> is what reports its reason), otherwise
    /// <see cref="AssetExtractionCapability"/>. See <see cref="SpineGeoClipBakeCapability"/> for why the fallback
    /// exists rather than a hard requirement on an id nothing publishes.
    /// </summary>
    private bool TryFindCapability(string capabilityId, out EmbeddableRuntimeCapability capability)
    {
        capability = Capabilities.Capabilities.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, capabilityId, StringComparison.Ordinal))!;
        return capability is not null;
    }

    private void LogUnsupported(CouchCoopRuntimeNotice notice)
    {
        _log(
            "unsupported spirectl capability "
            + $"id={notice.CapabilityId} supported={notice.Supported} provisional={notice.Provisional} "
            + $"reason={notice.UnsupportedReason ?? "unspecified"}");
    }

    private sealed class HostedAssetProvider(CouchCoopRuntimeHost host, ISpirectlAssetProvider inner) : ISpirectlAssetProvider
    {
        public EmbeddableAssetResult GetAsset(EmbeddableAssetRequest request)
        {
            host.RequireCapability(AssetExtractionCapability);
            return inner.GetAsset(request);
        }

        public EmbeddableAssetBatchResult GetAssets(EmbeddableAssetBatchRequest request)
        {
            host.RequireCapability(AssetExtractionCapability);
            return inner.GetAssets(request);
        }
    }
}
