using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using CouchCoop.MirrorProtocol.SceneModel;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    // The one tracker instance (CAS-guarded lazy creation; the loser's instance is discarded before it holds any
    // state). Cheap to construct — safe to call under _observerGate.
    private CouchCoopStaticBackgroundTracker StaticBgTracker
    {
        get
        {
            var existing = _staticBgTracker;
            if (existing is not null)
            {
                return existing;
            }

            var created = new CouchCoopStaticBackgroundTracker(
                onPublishedChanged: () => _ = Task.Run(() =>
                {
                    lock (_observerGate) RefreshBgSkipLocked();
                    ResendSessions();
                }),
                log: _log,
                warmVariant: WarmPublishedStaticBackground,
                renderStill: RenderSeatStillAsync);
            return Interlocked.CompareExchange(ref _staticBgTracker, created, null) ?? created;
        }
    }
    // Stage-B walk skip: recompute the unanimity aggregate and hand a CHANGED desired-skip to the tracker (whose
    // stamping half defers the actual SetMeta/RemoveMeta onto the game main thread; inert in a Godot-less host).
    // Runs under _observerGate on every connection/gate/staticBg transition. The needed count is recomputed by
    // iterating the live connection set rather than kept by balanced deltas: a connection's staticBg and streaming
    // bits flip on different threads, and iteration under the gate cannot drift. A connection that is registered
    // in _connections but not yet stream-counted only ever errs toward needed>0 — i.e. toward NOT skipping — which
    // is the safe direction.
    //
    // The same pass counts the GATED static-bg viewers (the warm gate's and the screen-event probe's input, never
    // the skip's), and re-evaluates the screen-event probe, so every transition that can change who shows a still
    // — connect, disconnect, gate flip, a `settings` staticBg flip on ANY connection — re-arms or drops it here.
    private void RefreshBgSkipLocked()
    {
        var needed = 0;
        var sceneViewers = 0;
        var gatedStaticBg = 0;
        var streamStaticBg = 0;
        var streamPages = new List<(bool WantsStaticBg, string? Ready)>();
        var particlePages = new List<bool>();
        var sessionWatching = false;
        var decorPages = new List<(bool Decor, bool Flipbooks)>();
        var tweenPages = new List<bool>();
        var connections = _connections.ToArray();
        foreach (var (_, connection) in connections)
        {
            var wantsSceneStream = connection.WantsSceneStream;
            var wantsStaticBg = connection.WantsStaticBg;
            if (wantsSceneStream) sceneViewers++;
            if (connection.WantsStreamStaticBg) streamStaticBg++;
            if (connection.IsRenderStreamPage)
            {
                streamPages.Add((connection.WantsStreamStaticBg, connection.StreamStaticBgReady));
                if (connection.IsSessionViewer) sessionWatching = true;
                else particlePages.Add(connection.WantsStreamStaticParticles);
                decorPages.Add((connection.WantsStreamClientDecor, connection.SupportsStreamClientFlipbooks));
                tweenPages.Add(connection.WantsStreamClientTweens);
            }
            if (NeedsBgStream(wantsSceneStream, wantsStaticBg))
            {
                needed++;
            }

            if (IsGatedStaticBgViewer(wantsSceneStream, wantsStaticBg))
            {
                gatedStaticBg++;
            }
        }

        _bgStreamNeededCount = needed;
        _gatedStaticBgViewerCount = gatedStaticBg;
        _streamStaticBgViewerCount = streamStaticBg;
        _streamStaticBgPageCount = streamPages.Count(page => page.WantsStaticBg);
        StaticBgTracker.SetCharacterSelectProbeDesired(!_generationStopped && _streamStaticBgPageCount > 0);
        RefreshScreenProbeLocked();

        var published = CouchCoopStaticBackgroundTracker.Published;
        var descriptorId = CouchCoopStaticBackgroundTracker.StreamHideIdentity(published);
        // Old-renderer viewers have no character-select still, regardless of their static-background setting.
        var streamHideNeeded = BackgroundSceneFamilies.TryParseCharacterSelectBackgroundId(published?.ScenePath) is not null
            ? sceneViewers : needed;
        var streamHide = ComputeStreamBgHideDesired(!_generationStopped && rendererSwapHost?.RendererStatus.State == "armed", descriptorId, streamHideNeeded, streamPages);
        // Several pages can share a seat: the first source admitted for the published descriptor wins, in
        // connection-id order.
        var stillSource = SeatStillAdmission.Select(connections.OrderBy(pair => pair.Key).Select(pair => pair.Value)
            .Where(connection => connection.IsRenderStreamPage && connection.WantsStreamStaticBg)
            .Select(connection => connection.StreamStaticBgAdmission), published?.Id);
        _staticBgTracker?.SetStreamStillSource(stillSource?.Path, stillSource?.SourceFor);
        _staticBgTracker?.SetDesiredStreamHide(streamHide ? descriptorId : null);
        _streamParticleFreezeDesired = ComputeStreamParticleFreezeDesired(
            !_generationStopped && rendererSwapHost?.RendererStatus.State == "armed", particlePages, sessionWatching);
        CouchCoopStreamStaticParticles.SetDesired(_streamParticleFreezeDesired);
        var armed = !_generationStopped && rendererSwapHost?.RendererStatus.State == "armed";
        var (decor, intents) = ComputeStreamClientDesired(armed, CouchCoopStreamSpineStills.IsHeadedInstance, decorPages);
        _streamDecorFreezeDesired = decor;
        _streamIntentsFreezeDesired = intents;
        _streamClientTweensDesired = ComputeStreamTweenDesired(armed, tweenPages);
        CouchCoopStreamTweenAnnouncer.SetDesired(_streamClientTweensDesired);
        CouchCoopStreamDecorFreeze.SetDesired(_streamDecorFreezeDesired, _streamClientTweensDesired, _streamIntentsFreezeDesired);

        var desired = ComputeBgSkipDesired(_streamingMirrorConnectionCount, needed);
        if (desired == _bgSkipDesired)
        {
            return;
        }

        _bgSkipDesired = desired;
        StaticBgTracker.SetDesiredSkip(desired);
    }

    // Render-stream pages share one capture with live mirror viewers. Hide on unanimous stream demand while
    // a background root is mounted; image readiness is diagnostic only. Live mirror demand always restores it.
    internal static bool ComputeStreamBgHideDesired(
        bool armed, string? descriptorId, int liveBgNeeded, IReadOnlyList<(bool WantsStaticBg, string? Ready)> pages)
        => armed && !string.IsNullOrEmpty(descriptorId) && liveBgNeeded == 0 && pages.Count > 0
            && pages.All(page => page.WantsStaticBg);

    private volatile bool _streamDecorFreezeDesired;
    private volatile bool _streamIntentsFreezeDesired;
    private volatile bool _streamClientTweensDesired;
    internal bool StreamDecorFreezeDesiredForTest => _streamDecorFreezeDesired;
    internal bool StreamIntentsFreezeDesiredForTest => _streamIntentsFreezeDesired;
    internal bool StreamClientTweensDesiredForTest => _streamClientTweensDesired;
    internal static (bool Decor, bool Intents) ComputeStreamClientDesired(
        bool armed, bool isHeadedInstance, IReadOnlyList<(bool Decor, bool Flipbooks)> pages)
    {
        var decor = armed && pages.Count > 0 && pages.All(page => page.Decor);
        return (decor, decor && !isHeadedInstance && pages.All(page => page.Flipbooks));
    }

    internal static bool ComputeStreamTweenDesired(bool armed, IReadOnlyList<bool> pages)
        => armed && pages.Any(wants => wants);

    private volatile bool _streamParticleFreezeDesired;
    internal bool StreamParticleFreezeDesiredForTest => _streamParticleFreezeDesired;

    internal static bool ComputeStreamParticleFreezeDesired(bool armed, IReadOnlyList<bool> pages, bool sessionWatching = false)
        => armed && !sessionWatching && pages.Count > 0 && pages.All(wantsStaticParticles => wantsStaticParticles);

    private bool HasAnyStaticBgViewer
        => _streamStaticBgViewerCount > 0
            || HasStaticBgViewer(_streamingMirrorConnectionCount, _bgStreamNeededCount, _gatedStaticBgViewerCount);

    // Stage-B walk skip, the per-connection classification: a connection needs the live combat background subtree
    // only while it is streaming and has not declared static-background rendering. Pure so the unanimity rule is
    // unit-testable.
    internal static bool NeedsBgStream(bool wantsSceneStream, bool wantsStaticBg)
        => wantsSceneStream && !wantsStaticBg;

    // Stage-B walk skip, the unanimity decision: skip the combat bg subtree from the producer walk ONLY while
    // (a) somebody is actually streaming (zero viewers ⇒ the producer is stopped anyway, and a fresh viewer must
    // never connect into a stamped tree it did not vote for), and (b) NOBODY streaming still needs the subtree.
    // Pure so the truth table is unit-testable.
    internal static bool ComputeBgSkipDesired(int streamingMirrorConnections, int bgStreamNeededCount)
        => streamingMirrorConnections > 0 && bgStreamNeededCount == 0;

    // Scenario overload for the tuple form the tests speak: each entry is one MIRROR connection's
    // (WantsSceneStream, WantsStaticBg) pair. Composes the two pure rules above so they cannot drift.
    internal static bool ComputeBgSkipDesired(
        IReadOnlyList<(bool WantsSceneStream, bool WantsStaticBg)> mirrorConnections)
    {
        var streaming = 0;
        var needed = 0;
        foreach (var (wantsSceneStream, wantsStaticBg) in mirrorConnections)
        {
            if (wantsSceneStream)
            {
                streaming++;
            }

            if (NeedsBgStream(wantsSceneStream, wantsStaticBg))
            {
                needed++;
            }
        }

        return ComputeBgSkipDesired(streaming, needed);
    }

    // The warm gate's per-connection classification for the viewers the skip unanimity ignores: a GATED
    // connection (it streams nothing) that declares the static background. That is the host socket a seat viewer
    // keeps open — the still it shows is the HOST's publish, so the host must keep that publish live and warm for
    // it even though it never votes on the walk. Pure so the rule is unit-testable beside NeedsBgStream.
    internal static bool IsGatedStaticBgViewer(bool wantsSceneStream, bool wantsStaticBg)
        => !wantsSceneStream && wantsStaticBg;

    // WARM-AT-PUBLISH admission (and the screen-event probe's): is anybody showing the static image right now?
    // Two populations. STREAMING viewers on the still are derived from the two counts the skip aggregate already
    // keeps — `needed` is exactly "streaming AND NOT staticBg", so `streaming - needed` is "streaming AND
    // staticBg". GATED viewers on the still (a seat viewer's host socket) are counted separately, because the
    // skip never sees them. Deliberately WEAKER than ComputeBgSkipDesired's unanimity: a mixed room (one viewer on
    // the still, one on the live scenery) still has somebody waiting on the picture, and so does a room whose only
    // still-viewer watches from a seat. Pure so the truth table is unit-testable.
    internal static bool HasStaticBgViewer(
        int streamingMirrorConnections,
        int bgStreamNeededCount,
        int gatedStaticBgViewers)
        => streamingMirrorConnections > bgStreamNeededCount || gatedStaticBgViewers > 0;

    // Scenario overload in the tuple form ComputeBgSkipDesired's tests speak, composing the same per-connection
    // rules so the warm gate and the skip verdict can be asserted over one connection list.
    internal static bool HasStaticBgViewer(
        IReadOnlyList<(bool WantsSceneStream, bool WantsStaticBg)> mirrorConnections)
    {
        var streaming = 0;
        var needed = 0;
        var gatedStaticBg = 0;
        foreach (var (wantsSceneStream, wantsStaticBg) in mirrorConnections)
        {
            if (wantsSceneStream)
            {
                streaming++;
            }

            if (NeedsBgStream(wantsSceneStream, wantsStaticBg))
            {
                needed++;
            }

            if (IsGatedStaticBgViewer(wantsSceneStream, wantsStaticBg))
            {
                gatedStaticBg++;
            }
        }

        return HasStaticBgViewer(streaming, needed, gatedStaticBg);
    }

    // THE HOST'S SCREEN-EVENT PROBE: hold the game-screen subscription exactly while somebody shows a still, and
    // drop it when nobody does. Called from RefreshBgSkipLocked, i.e. on every transition that can change that.
    //
    // WHY: the tracker's other probe triggers are scene deltas (only while a host socket STREAMS) and desired-skip
    // flips. A seat viewer's host socket is gated, so without this the host's publish — the descriptor every seat
    // viewer displays — would freeze at whatever it was when the last host stream stopped, and the /bg/ route
    // (which renders only the CURRENT publish) would refuse the stale URL.
    //
    // Hosts probe while any browser wants a still. Stream seats with still demand also publish their mounted descriptor
    // identity while their mirror producer is off; their images still come only from the host. The existing
    // event scheduler folds each signal and its bounded follow-up.
    //
    // Arming also requests one probe immediately: the publish may be stale from before anybody was watching.
    private void RefreshScreenProbeLocked()
    {
        var wanted = !_generationStopped && envelopeFactory is not null
            && ((!_isHeadlessClient && HasAnyStaticBgViewer) || _streamStaticBgPageCount > 0);
        if (wanted == _screenProbeArmed)
        {
            return;
        }

        if (!wanted)
        {
            StopScreenProbeLocked();
            return;
        }

        _screenProbeArmed = true;
        var tracker = StaticBgTracker;
        try
        {
            // The handler is the tracker's RequestProbe and NOTHING else: the game raises this event from inside
            // its own screen transition, where reading engine state can take the process down (see RequestProbe).
            _screenProbeSubscription = _subscribeScreenUpdated(tracker.RequestProbe);
        }
        catch (Exception exception)
        {
            // The seam is documented total; this is belt-and-braces. Without the event, scene deltas still probe
            // for streaming viewers — only seat viewers lose liveness.
            _screenProbeSubscription = null;
            _log($"static-bg screen probe subscribe failed: {exception.GetType().Name}: {exception.Message}");
        }

        // One line per transition, and only in a real game (a test host would print it per socket): the support
        // log's answer to "was the host keeping its background live for the seats?".
        if (CouchCoopMod.EngineAvailable)
        {
            _log(_screenProbeSubscription is null
                ? "static-bg screen probe unavailable: seat viewers' backgrounds follow streamed screen changes only"
                : "static-bg screen probe armed");
        }

        tracker.RequestProbe();
    }

    // Drop the screen-event subscription and any follow-up probe it earned. Idempotent.
    private void StopScreenProbeLocked()
    {
        if (_screenProbeArmed && CouchCoopMod.EngineAvailable)
        {
            _log("static-bg screen probe disarmed");
        }

        _screenProbeArmed = false;
        var subscription = _screenProbeSubscription;
        _screenProbeSubscription = null;
        try
        {
            subscription?.Dispose();
        }
        catch (Exception exception)
        {
            _log($"static-bg screen probe unsubscribe failed: {exception.GetType().Name}: {exception.Message}");
        }

        _staticBgTracker?.CancelFollowUps();
        _staticBgTracker?.SetCharacterSelectProbeDesired(false);
    }

    // The shipped subscription: the game's "the screen on top may have changed" event, through spirectl's total
    // seam (null, never a throw, when the event cannot be resolved). Only inside a real game process — the seam
    // resolves a game type by reflection, which a test host must never reach.
    private static IDisposable? SubscribeGameScreenUpdated(Action handler)
        => GameScreenContext.SubscribeUpdated(handler);

    // Self-streaming hosts render through the same provider as the background route.
    private Task<CouchCoopStaticBackgroundResult> RenderSeatStillAsync(CouchCoopStaticBackgroundState state)
    {
        if (envelopeFactory is null || CouchCoopStaticBackgroundTracker.TryResolveVariantTarget(state) is not { } target)
            return Task.FromResult(CouchCoopStaticBackgroundResult.Failure(
                new CouchCoopAssetHttpError("unavailable", "No still provider.")));
        return StaticBackgroundProvider(envelopeFactory).GetImageAsync(target.Family, target.Id,
            state.Digest, state.Digest is null ? null : state.LayerPaths, eventFrame: state.EventFrame);
    }

    /// <summary>
    /// WARM-AT-PUBLISH (the tracker's <c>warmVariant</c> callback): render the just-published QUALIFIED variant
    /// now, so its immutable URL is backed by bytes before any client asks for it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// WHY: the route may only RENDER the digest/frame the tracker is CURRENTLY publishing, and the host keeps no
    /// digest→layers history, so a fetch that arrives one publish late is not slow — it is a permanent
    /// <c>unknown-background-variant</c> 404 for that URL. Worse, it used to be self-sustaining: the client
    /// fail-opened on that 404, which folded <c>staticBg:false</c> onto the wire, which re-armed a deferred probe
    /// that could publish a different digest and lose the race again. Rendering at publish time takes the race off the
    /// table: the bytes land in the memory map and on disk, and the currency rule then only ever adjudicates
    /// whether to render, never whether to SERVE.
    /// </para>
    /// <para>
    /// COST: one render per room entry that publishes a qualified variant, even if nobody fetches it — measured
    /// on the live host at ~282 ms wall / ~111 ms of it blocking the game's main thread, 280 KB (see
    /// <c>/perf/bg.json</c>). Bounded three ways: only a qualified variant warms
    /// (<see cref="CouchCoopStaticBackgroundTracker.IsWarmableVariant"/>), only while somebody is actually showing
    /// a still — streaming, or watching from a seat through a gated host socket (<see cref="HasStaticBgViewer(int, int, int)"/>)
    /// — and only through the SHARED
    /// <see cref="CouchCoopAssetExtractionGate"/>, so it can never overlap a spine bake.
    /// </para>
    /// <para>
    /// THREADING: called from the tracker's publish, which runs on the GODOT MAIN THREAD. Everything here must
    /// return immediately — hence the <c>Task.Run</c>; the render itself marshals back to the main thread inside
    /// the provider and would deadlock if awaited here. The three counts are read WITHOUT <c>_observerGate</c> on
    /// purpose: blocking the game's main thread on a lock that observer start/stop holds is not worth a warm
    /// heuristic, and a stale read costs at most one render that nobody needed (or skips one somebody did).
    /// </para>
    /// </remarks>
    private void WarmPublishedStaticBackground(CouchCoopStaticBackgroundState state)
    {
        if (_isHeadlessClient || envelopeFactory is null)
        {
            return; // a seat process cannot render; asset HTTP goes to the host origin anyway
        }

        if (!HasAnyStaticBgViewer)
        {
            return;
        }

        if (CouchCoopStaticBackgroundTracker.TryResolveVariantTarget(state) is not { } target)
        {
            return;
        }

        var provider = StaticBackgroundProvider(envelopeFactory);
        var (family, id) = target;
        // The digest and the frame are mutually exclusive by family (the provider throws on a mismatch), and the
        // layer set is only meaningful alongside a digest — pass the published state through unchanged so the
        // warmed key is byte-identical to the one the advertised URL parses back to.
        var layerPaths = state.Digest is null ? null : state.LayerPaths;
        _ = Task.Run(async () =>
        {
            try
            {
                var image = await provider
                    .GetImageAsync(family, id, state.Digest, layerPaths, allowRender: true, CancellationToken.None, state.EventFrame)
                    .ConfigureAwait(false);
                if (image.Error is not null)
                {
                    _log($"static-bg-warm failed id={id} family={family} detail={image.Error.Code}");
                    return;
                }

                _log($"static-bg-warm {image.CacheStatus} id={id} family={family} bytes={image.Bytes?.Length ?? 0}");
            }
            catch (Exception exception)
            {
                _log($"static-bg-warm failed id={id} family={family} detail={exception.GetType().Name}: {exception.Message}");
            }
        });
    }

    // The one static-background provider instance, shared by the /bg/ route and the warm-at-publish path (which
    // reach it from different threads, hence the CAS rather than the route's old `??=`).
    private CouchCoopStaticBackgroundProvider StaticBackgroundProvider(BrowserStateEnvelopeFactory factory)
    {
        var existing = _staticBackgrounds;
        if (existing is not null)
        {
            return existing;
        }

        var created = new CouchCoopStaticBackgroundProvider(
            factory.RuntimeHost.Assets,
            new SpirectlAssetBinaryCache(resourceCacheRoot),
            _log,
            _isHeadlessClient);
        return Interlocked.CompareExchange(ref _staticBackgrounds, created, null) ?? created;
    }

    // One connection's staticBg declaration flipped via the `settings` message — a streaming viewer's (the skip
    // unanimity, Stage B) or a GATED one's (a seat viewer's host socket: the warm gate and the screen-event probe).
    // Recompute under the same gate every other transition uses; RefreshBgSkipLocked re-derives all three counts.
    private void OnConnectionStaticBgChanged(bool wantsStaticBg)
    {
        _ = wantsStaticBg; // the aggregate recomputes from the live connection set
        lock (_observerGate)
        {
            RefreshBgSkipLocked();
        }
    }

    /// <summary>Test seam: the current (streaming, bg-needed, skip-desired) aggregate, read under the gate.</summary>
    internal (int StreamingMirrorConnections, int BgStreamNeeded, bool BgSkipDesired) BgSkipStateForTest()
    {
        lock (_observerGate)
        {
            return (_streamingMirrorConnectionCount, _bgStreamNeededCount, _bgSkipDesired);
        }
    }

    /// <summary>Test seam: the tracker, if anything has created it yet (never creates one).</summary>
    internal CouchCoopStaticBackgroundTracker? StaticBgTrackerForTest => Volatile.Read(ref _staticBgTracker);

    /// <summary>
    /// Test seam: the warm-gate side of the same aggregate — the gated static-bg viewer count, the warm verdict,
    /// and whether the screen-event probe is armed — read under the gate.
    /// </summary>
    internal (int GatedStaticBgViewers, bool HasStaticBgViewer, bool ScreenProbeArmed) StaticBgViewerStateForTest()
    {
        lock (_observerGate)
        {
            return (
                _gatedStaticBgViewerCount,
                HasAnyStaticBgViewer,
                _screenProbeArmed);
        }
    }
}
