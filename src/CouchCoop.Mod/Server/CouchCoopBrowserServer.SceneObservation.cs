using CouchCoop.Mod.Contracts;
using Spirectl.Sts2.Core.SceneInspection;
using Spirectl.Sts2.Embedding;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    private void RefreshObserversLocked()
    {
        var access = HostBrowserAccess?.State;
        var presentation = (rendererSwapHost as IHotPresentationHost)?.PresentationStatus;
        var accessGeneration = _isHeadlessClient ? presentation?.Epoch ?? 0 : access?.Generation ?? 0;
        var presentationEpoch = HasSelfRenderStream ? presentation?.Epoch ?? 0 : 0;
        var sceneAllowed = (_isHeadlessClient || access is { Allowed: true })
            && (!HasSelfRenderStream || presentation is null or { Ready: true, Width: 1920, Height: 1080 });
        // Multiple viewers can stop and restart at different times, keeping demand above zero throughout
        // a revoke/resume. Retained scene and hints still belong to the old permission generation.
        if (!sceneAllowed || _sceneAccessGeneration != accessGeneration || _scenePresentationEpoch != presentationEpoch)
        {
            StopSceneObserverLocked();
            StopMirrorHintCollectorLocked();
            _sceneAccessGeneration = accessGeneration;
            _scenePresentationEpoch = presentationEpoch;
        }
        // A GATED mirror viewer is the ONLY thing that keeps the ROSTER observer alive, and it must:
        // the roster observer is what re-sends a `session` when the roster changes, and a re-sent `session` is the ONLY
        // way a viewer sitting on the picker learns the host left the multiplayer screen (its `screen.mirrorMode` is what
        // the client's gate decision reads). Without this the gate would latch shut — the scene observer it used to
        // ride on is exactly the thing the gate just switched off. This is also the fix for the picker's roster
        // going stale on an already-open connection. The observer is woken by game signals and reads nothing on a timer.
        if (GatedMirrorConnectionsLocked > 0)
        {
            StartRosterObserverLocked();
        }
        else
        {
            StopRosterObserverLocked();
        }

        // STREAMING mirror connections — not merely connected ones — drive the scene producer.
        if (_streamingMirrorConnectionCount > 0 && sceneAllowed)
        {
            // Collector BEFORE the scene observer: it must be subscribed — which enables the producer's lite
            // tween capture — before deltas start flowing so hints aren't missed.
            StartMirrorHintCollectorLocked();
            StartSceneObserverLocked();
        }
        else
        {
            StopSceneObserverLocked();
            StopMirrorHintCollectorLocked();
        }

        RefreshBgSkipLocked();
    }

    private void StartMirrorHintCollectorLocked()
    {
        if (envelopeFactory is null || _mirrorHintCollector is not null)
        {
            return;
        }

        var collector = new CouchCoopAnimationHintCollector(envelopeFactory.RuntimeHost, envelopeFactory.RuntimeHost);
        _mirrorHintCollector = collector;
        collector.Start();
    }

    private void StopMirrorHintCollectorLocked()
    {
        var collector = _mirrorHintCollector;
        if (collector is null)
        {
            return;
        }

        _mirrorHintCollector = null;
        collector.Dispose();
    }

    // Subscribe ONCE to the live runtime scene-tree watch and fan every revision out to connected mirror
    // clients as a pure `scene-delta` message. The observer is lazy: it exists only while at least one
    // mirror client is connected.
    private void StartSceneObserverLocked()
    {
        if (envelopeFactory is null || _sceneObserver is not null)
        {
            return;
        }

        var observer = new CouchCoopSceneObserver(envelopeFactory.RuntimeHost);
        var accessGeneration = _sceneAccessGeneration;
        var presentationEpoch = _scenePresentationEpoch;
        observer.SceneDeltaChanged += delta =>
        {
            if (!ReferenceEquals(_sceneObserver, observer)
                || (!_isHeadlessClient && HostBrowserAccess?.IsAllowed(accessGeneration) != true)
                || HasSelfRenderStream && rendererSwapHost is IHotPresentationHost presentation
                    && (presentation.PresentationStatus is not { Ready: true, Width: 1920, Height: 1080 } current
                        || current.Epoch != presentationEpoch)) return;
            BroadcastSceneDelta(delta, accessGeneration);
        };
        _sceneObserver = observer;

        // Rides the observer, and is INERT unless an operator armed it. Started before observer.Start() so it
        // cannot miss the first screen change; its own first-screen rule then treats that as a baseline rather
        // than as an encounter that just loaded.
        var encounterGeoclips = new CouchCoopEncounterGeoclipPrerender(
            observer,
            // THE BROWSER SERVER'S OWN PROVIDER, not a private one. The /geoclips/ route answers from this exact
            // instance, so the sweep and a client request share one store root and one single-flight map by
            // construction rather than by two constructors happening to resolve the same path.
            () => GeoclipProvider(_geoclipStore ??= new CouchCoopGeoclipStore(resourceCacheRoot)) is { } provider
                ? new CouchCoopGeoclipPrerenderJob(
                    envelopeFactory.RuntimeHost,
                    provider,
                    _log,
                    new SpirectlAssetBinaryCache(resourceCacheRoot))
                : null,
            _log);
        _encounterGeoclips = encounterGeoclips;
        encounterGeoclips.Start();

        observer.Start();
    }

    private void StopSceneObserverLocked()
    {
        var observer = _sceneObserver;
        if (observer is null)
        {
            return;
        }

        // Before the observer: it unsubscribes from the observer's event and cancels any sweep still running for
        // the encounter that was on screen. A sweep outliving the last mirror client would be spending
        // main-thread time for nobody.
        _encounterGeoclips?.Dispose();
        _encounterGeoclips = null;

        _sceneObserver = null;
        observer.Dispose();
        // Drop the screen baseline with the generation that produced it: the next generation starts because a
        // client just turned its stream on off a FRESH session, so its first delta needs no announcement.
        Volatile.Write(ref _lastSceneScreenSignature, null);
        // …and the TRACKER's baseline, for the opposite reason: its first delta must PROBE. Without this a stream
        // restarted on the same screen matched the stale signature and never re-probed, so the publish stayed
        // whatever it was when the stream stopped — even if the room changed in between. Not created if absent.
        _staticBgTracker?.ResetScreenBaseline();
    }

    // Hand each connection the raw delta; the connection COALESCES (latest-wins per node, bounded to one
    // in-flight send) and serializes its own coalesced delta in its drain. Coalescing per-connection — rather
    // than one shared pre-serialized frame fired fire-and-forget — is what stops a slow client building an
    // unbounded send backlog (which made a click's resulting delta land ~1s late).
    private void BroadcastSceneDelta(RuntimeSceneDelta delta, long accessGeneration)
    {
        // Drain the tween hints buffered since the last scene emit and ATTACH them to this delta (identical for
        // every mirror connection), so a fire-and-forget decorative tween arrives with the frame that froze/started
        // it and the client can replay it declaratively. Drained once here on the single scene-observer thread;
        // each connection's coalescer accumulates hints across folds. Empty when no tween started this interval.
        var withHints = AttachMirrorHints(delta);
        foreach (var connection in _connections.Values)
        {
            // Stream gate: a mirror viewer that has NOT asked to watch (it is sitting on the join picker,
            // or it is the host socket a joined viewer kept open after its headless redirect) is skipped here —
            // no fold, no queue, no bytes.
            if (connection.WantsSceneStream)
            {
                connection.QueueSceneDelta(withHints, accessGeneration);
            }
        }

        ResendSessionsIfSceneScreenChanged(delta);

        // Static background (Stage A): probe the live bg root on the same screen-signature cadence. The tracker
        // publishes {scenePath, layerSet, digest, url} for the session envelope's descriptor and re-sends sessions
        // (the accessor's callback) when the published value changes, so already-connected viewers learn the new
        // /bg/ URL without waiting for a roster change. Stage B rides the same probe: it re-applies the current
        // walk-skip stamp on the newly located bg root (a fresh room's root is a fresh, unstamped node). This is
        // the STREAMING trigger only; the game's screen event (RefreshScreenProbeLocked) keeps the publish live
        // when nothing streams, and the two fold into one probe when both fire.
        StaticBgTracker.OnSceneDelta(delta);
    }

    // The screen fingerprint last seen on the SCENE path, so a transition re-sends sessions at most once. Null
    // means "no baseline yet" (a fresh observer generation); the first delta then only records the baseline.
    // Touched only from the scene observer's single background thread, and reset when that observer stops.
    private string? _lastSceneScreenSignature;

    // Keep `screen.mirrorMode` LIVE for a mirror-only host. The session envelope is otherwise re-sent solely by the roster
    // reaction (CouchCoopRosterReaction), which needs the ROSTER observer — and that observer does not run for a host
    // whose only clients are streaming mirrors. Without a re-send, a viewer watching the host's stream would never
    // learn the host ENTERED a multiplayer screen, so the stream gate could never close.
    // The scene delta already carries the screen discriminator, so the change is free to detect here; only the
    // (rare) transition pays for the state pull inside ResendSessionAsync. Deliberately NOT calling
    // CouchCoopLobbyParticipation.DescribeMirrorJoinContext per delta — that marshals to the game thread.
    private void ResendSessionsIfSceneScreenChanged(RuntimeSceneDelta delta)
    {
        var signature = delta.ScreenType + "|" + delta.ScreenInstanceId;
        if (string.Equals(signature, _lastSceneScreenSignature, StringComparison.Ordinal))
        {
            return;
        }

        var hadBaseline = _lastSceneScreenSignature is not null;
        _lastSceneScreenSignature = signature;
        if (!hadBaseline)
        {
            return; // first delta of this observer generation — record the baseline, don't announce it
        }

        ResendSessions();
    }

    // Forward the declarative card flights the producer started this tick, keyed to mirror nodes by exact
    // instance id like the tween hints below. Drained from the SAME collector (they ride the tween-hint hub) on the
    // same single scene-observer thread, so the two stay in the order the game produced them.
    private static List<CardFlightHintDelta>? CollectCardFlights(
        IReadOnlyList<TweenAnimationHint> pending)
    {
        List<CardFlightHintDelta>? flights = null;
        foreach (var hint in pending)
        {
            if (hint.CardFlight is not { } flight || hint.TargetInstanceId == 0)
            {
                continue;
            }

            (flights ??= []).Add(new CardFlightHintDelta(
                // Match RuntimeSceneNodeDelta.Id exactly (the watcher builds it as `GetInstanceId().ToString()`).
                TargetId: hint.TargetInstanceId.ToString(),
                TrailId: flight.TrailInstanceId == 0 ? null : flight.TrailInstanceId.ToString(),
                Start: flight.Start,
                End: flight.End,
                Control: flight.Control,
                Basis: flight.Basis,
                Speed0: flight.Speed0,
                Accel: flight.Accel,
                Duration: flight.Duration,
                Scale0: flight.Scale0,
                // The hint's DurationMs IS the producer's suppression window for these nodes (see
                // Sts2CardFlightHooks), i.e. exactly how long the client owns their transforms.
                WindowMs: hint.DurationMs,
                // WHICH flight this is: null = the shuffle sweep, "discard" = the hand→discard fly whose mover is
                // the real card the player just played. Carried verbatim, so a kind added upstream reaches the
                // client without a host change.
                Kind: flight.Kind,
                // The mover's resting on-screen angle, the seed the discard replay turns smoothly out of. Only ever
                // meaningful for a kind that uses it, so a shuffle entry keeps writing NO rot0 key at all — under
                // the wire's omit-when-null policy its bytes stay exactly what an already-deployed client reads.
                Rot0: flight.Kind is null ? null : flight.Rot0));
        }

        return flights;
    }

    private RuntimeSceneDelta AttachMirrorHints(RuntimeSceneDelta delta)
    {
        var pending = _mirrorHintCollector?.DrainPending();
        if (pending is null || pending.Count == 0)
        {
            return delta;
        }

        var cardFlights = CollectCardFlights(pending);

        List<TweenHintDelta>? hints = null;
        foreach (var hint in pending)
        {
            // Flights are carried on their own array (CollectCardFlights above) — they are integrated, not
            // eased, and their synthetic `property` is not a Godot property the client could map.
            if (hint.CardFlight is not null)
            {
                continue;
            }

            // Correlate to a mirror node by exact instance id (the id space RuntimeSceneNodeDelta.Id uses). A hint
            // whose target didn't resolve to a Godot object (id 0) can't be joined, so drop it.
            if (hint.TargetInstanceId == 0)
            {
                continue;
            }

            // Only REPLAYABLE hints (those carrying a declarative endpoint) are useful to the mirror — it ignores
            // timing-only ones — so dropping the rest keeps mirror bandwidth minimal (Part C).
            if (hint.EndTransform is null && hint.EndOpacity is null && hint.CancelTransform is null)
            {
                continue;
            }

            (hints ??= []).Add(new TweenHintDelta(
                // Match RuntimeSceneNodeDelta.Id exactly (the watcher builds it as `GetInstanceId().ToString()`).
                TargetId: hint.TargetInstanceId.ToString(),
                Property: hint.Property,
                To: hint.To,
                DurationMs: hint.DurationMs,
                Trans: hint.Trans,
                Ease: hint.Ease,
                EndTransform: hint.EndTransform,
                EndOpacity: hint.EndOpacity,
                Group: hint.Group,
                StartTransform: hint.StartTransform,
                StartOpacity: hint.StartOpacity,
                CancelTransform: hint.CancelTransform));
        }

        if (hints is null && cardFlights is null)
        {
            return delta;
        }

        return delta with
        {
            Hints = hints ?? delta.Hints,
            CardFlights = cardFlights ?? delta.CardFlights,
        };
    }
}
