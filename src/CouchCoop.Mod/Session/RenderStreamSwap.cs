using CouchCoop.Mod.Extensions;
using CouchCoop.Mod.Runtime;
using System.Globalization;
using Godot;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Owns a seat's capture demand. Requests, releases, signals and scheduled callbacks run on the main thread.
/// Capture state is read only on those events; the grace deadline never probes the capture.
/// </summary>
internal sealed class RenderStreamSwap : IDisposable
{
    internal const int MaxRetainedPages = 128;
    internal static readonly TimeSpan GracePeriod = TimeSpan.FromSeconds(90);

    private enum Phase { Mirror, Arming, Armed, Disarming }

    private readonly IRenderStreamCapture _capture;
    private readonly Func<TimeSpan, Action, IDisposable> _schedule;
    private readonly Action<bool> _setSuspenderEnabled;
    private readonly Action<bool> _setStreamSpinesArmed;
    private readonly Action _requestTrim;
    private readonly Action _onChanged;
    private readonly Action<int> _setPresentationWidth;
    private readonly Func<int, bool>? _trySetPresentationWidth;
    private readonly Func<bool>? _tryRestorePresentation;
    private readonly bool _windowedHost;
    private readonly Func<string?> _ensureCaptureLoaded;
    private readonly Action<string> _log;
    private readonly Action<bool> _setCaptureAttached;
    private Action? _unsubscribeViewport;
    private readonly Action<Action> _deferSignal;
    private readonly Action<Action> _deferPresentation;
    private readonly SessionShape _shape;
    private IDisposable? _shapeTimer;
    private int _shapeGeneration;
    private readonly HashSet<string> _attached = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ending = new(StringComparer.Ordinal);
    private IDisposable? _endingTimer;
    private Action? _afterEnding;
    private sealed record Page(bool? Stream, bool Watch, double? Aspect, long Order, bool Connected = true, long ReleasedOrder = 0);
    private long _requestOrder;
    private long _releaseOrder;
    private readonly Dictionary<string, Page> _pages = new(StringComparer.Ordinal);
    private bool _dormant;
    private int _armedWidth = 1920;
    private int? _pendingResizeWidth;
    private long _settleGeneration;
    internal long PresentationEpoch { get; private set; }
    internal long PresentationRevision { get; private set; }
    internal bool PresentationReady { get; private set; } = true;
    internal int PresentationWidth { get; private set; } = 1920;
    private Phase _phase;
    private IDisposable? _signals;
    private IDisposable? _grace;
    private int _graceGeneration;
    private int _armGeneration;
    private bool _disposed;
    private readonly HostEvents? _events;
    private readonly bool _isSeat;
    private readonly TimeProvider _time;
    private bool _stopAnnounced;

    internal string[] WantingPages => _pages.Where(p => p.Value.Stream == true && p.Value.Connected).Select(p => p.Key).ToArray();

    internal bool MirrorRestoreComplete { get; private set; } = true;
    internal string State { get; private set; } = "mirror";
    internal string? Reason { get; private set; }
    internal RenderStreamSnapshot? Snapshot { get; private set; }
    internal string? StreamSessionId => Snapshot?.SessionId;

    internal RenderStreamSwap(
        IRenderStreamCapture capture,
        Func<TimeSpan, Action, IDisposable> schedule,
        Action<bool> setSuspenderEnabled,
        Action requestTrim,
        Action onChanged,
        Action<int> setPresentationWidth,
        int maxWidth = StreamingSeatLaunch.DefaultMaxPresentationWidth,
        Action<Action>? deferSignal = null, Action<Action>? deferPresentation = null, Func<int, bool>? trySetPresentationWidth = null,
        Action<bool>? setStreamSpinesArmed = null, Func<bool>? tryRestorePresentation = null,
        bool windowedHost = false, Func<string?>? ensureCaptureLoaded = null, Action<string>? log = null,
        Action<bool>? setCaptureAttached = null, TimeProvider? time = null, HostEvents? events = null, bool isSeat = false)
    {
        _events = events;
        _isSeat = isSeat;
        _time = time ?? TimeProvider.System;
        _capture = capture;
        _schedule = schedule;
        _setSuspenderEnabled = setSuspenderEnabled;
        _setStreamSpinesArmed = setStreamSpinesArmed ?? (_ => { });
        _requestTrim = requestTrim;
        _onChanged = onChanged;
        _setPresentationWidth = setPresentationWidth;
        _deferSignal = deferSignal ?? (callback => callback());
        _deferPresentation = deferPresentation ?? (callback => callback());
        _trySetPresentationWidth = trySetPresentationWidth;
        _tryRestorePresentation = tryRestorePresentation;
        _windowedHost = windowedHost;
        _ensureCaptureLoaded = ensureCaptureLoaded ?? (() => null);
        _log = log ?? CouchCoopLog.Info;
        _setCaptureAttached = setCaptureAttached ?? (_ => { });
        _shape = new(maxWidth, time);
    }

    internal void Request(string pageId, bool wantsStream, double? aspect = null)
        => UpdatePage(pageId, wantsStream, true, aspect, explicitRequest: true);

    internal void UpdatePage(string pageId, bool? wantsStream, bool watching, double? aspect, bool explicitRequest = false)
    {
        if (_disposed) return;
        _pages.TryGetValue(pageId, out var prior);
        var stream = wantsStream ?? prior?.Stream;
        var order = stream == true && prior?.Stream != true ? ++_requestOrder : prior?.Order ?? 0;
        var page = new Page(stream, watching, wantsStream is null ? prior?.Aspect : aspect, order);
        _pages[pageId] = page;
        if (page.Stream == true)
            _shape.UpdateViewer(pageId, page.Aspect is double ratio && SessionShape.IsValidAspect(ratio) ? ratio : null,
                SessionRenderer.IsSessionPage(pageId));
        else if (page.Stream == false && page.Watch)
            _shape.UpdateViewer(pageId, null, session: false);
        else
            _shape.RemoveViewer(pageId);
        ScheduleShape();
        if (explicitRequest || watching) _dormant = false;
        Recompute(explicitMirror: explicitRequest && wantsStream == false);
    }

    internal void Release(string pageId)
    {
        if (_disposed) return;
        if (_pages.TryGetValue(pageId, out var page))
        {
            _pages[pageId] = page with { Connected = false, Watch = false, ReleasedOrder = ++_releaseOrder };
            _attached.Remove(pageId);
            _shape.DropViewer(pageId);
            ScheduleShape();
            var retired = _pages.Where(p => !p.Value.Connected).OrderByDescending(p => p.Value.ReleasedOrder)
                .Skip(MaxRetainedPages).Select(p => p.Key).ToArray();
            foreach (var id in retired) _pages.Remove(id);
        }
        Recompute();
        if (_ending.Remove(pageId) && _ending.Count == 0) FinishEnding();
    }

    // Keep the current picture ready for attached viewers during the quiet/hold interval.
    // A fresh session waits on the renderer signal until a pending narrowing settles or is cancelled.
    private bool Narrowing => _shape.TargetWidth < _shape.Width;

    internal bool TryAttachSessionView(string pageId, long revision)
    {
        if (_disposed || Narrowing || !PresentationReady || _phase != Phase.Armed || revision != PresentationRevision
            || !_pages.TryGetValue(pageId, out var page) || !page.Connected || page.Stream != true) return false;
        return _attached.Add(pageId);
    }

    internal void UpdateHolds(Func<string, bool> held)
    {
        if (_disposed || _attached.Count == 0) return;
        var previous = _shape.Width;
        var wasNarrowing = Narrowing;
        _shape.UpdateHolds(_attached, held);
        ScheduleShape();
        if (previous != _shape.Width || wasNarrowing != Narrowing) Recompute();
    }

    private void ScheduleShape()
    {
        var generation = ++_shapeGeneration;
        _shapeTimer?.Dispose();
        _shapeTimer = _shape.NextDelay is { } delay ? _schedule(delay, () =>
        {
            if (_disposed || generation != _shapeGeneration) return;
            _shapeTimer = null;
            _shape.Refresh();
            ScheduleShape();
            Recompute();
        }) : null;
    }

    private bool HasStream => _pages.Values.Any(p => p.Stream == true && p.Connected);
    private bool HasMirrorWatcher => _pages.Values.Any(p => p.Stream == false && p.Watch && p.Connected);
    // Share the squarest connected stream viewer's width. Mirror watchers require 16:9.
    private int TargetWidth => _shape.Width;

    private void Recompute(bool explicitMirror = false)
    {
        if (_phase == Phase.Disarming || _endingTimer is not null) { _onChanged(); return; }
        if (_phase is Phase.Arming or Phase.Armed)
        {
            var width = TargetWidth;
            if (HasStream)
            {
                // A capture retained for reconnect can outlive its last viewer. Re-arm only
                // once no connected page still relies on the previous policy.
                if (RequiresParametersOnly != _parametersOnly && !_pages.Any(pair =>
                    pair.Value is { Connected: true, Stream: true }
                    && SessionRenderer.RequiresParametersOnly(pair.Key) == _parametersOnly))
                {
                    Disarm("shader-policy");
                    return;
                }
                if (_phase == Phase.Armed && _pendingResizeWidth is null && width != _armedWidth) Resize(width);
                else _onChanged();
            }
            else if (explicitMirror || (HasMirrorWatcher && width != _armedWidth)) Disarm("mirror");
            else _onChanged();
            return;
        }
        if (!HasStream || _dormant) { Change(State == "failed" && !explicitMirror ? "failed" : "mirror", explicitMirror ? null : Reason); return; }
        if (!_windowedHost && !_capture.HasSingleton) { Change("failed", "no-capture"); return; }
        Arm();
    }

    private void BeginTransition()
    {
        PresentationEpoch++;
        BeginPresentationChange();
    }

    private void BeginPresentationChange()
    {
        PresentationRevision++;
        _settleGeneration++;
        _afterEnding = null;
        PresentationReady = false;
        MirrorRestoreComplete = false;
        // Publish the fence before changing capture. Only attempts attached to this
        // revision can delay it. A fresh join waits on Ready with the rest of startup.
        if (_attached.Count != 0)
        {
            foreach (var page in _attached)
                if (_pages[page].Aspect.HasValue) _ending.Add(page);
            // Publishing the fence cancels input after these attempts have left _attached.
            // Retire their holds now, even if release arrives after the close deadline.
            _shape.UpdateHolds(_attached, _ => false);
            _attached.Clear();
            ScheduleShape();
        }
        if (_ending.Count != 0 && _endingTimer is null)
        {
            IDisposable? timer = null;
            _endingTimer = timer = _schedule(SessionShape.CloseLimit, () =>
            {
                if (!_disposed && timer == _endingTimer) FinishEnding();
            });
        }
        _onChanged();
    }

    private void AfterEnding(Action change)
    {
        if (_endingTimer is null) change();
        else _afterEnding = change;
    }

    private void FinishEnding()
    {
        _endingTimer?.Dispose();
        _endingTimer = null;
        _ending.Clear();
        var change = _afterEnding;
        _afterEnding = null;
        change?.Invoke();
    }

    private bool ApplyPresentation(int width)
    {
        if (_trySetPresentationWidth is { } apply) return apply(width);
        _setPresentationWidth(width);
        return true;
    }

    private bool RestorePresentation()
        => _tryRestorePresentation?.Invoke() ?? ApplyPresentation(StreamingSeatLaunch.PresentationBaseWidth);

    private void InvalidatePresentation()
    {
        if (_disposed) return;
        if (_phase == Phase.Armed)
        {
            if (_pendingResizeWidth is null) BeginPresentationChange();
        }
        else if (PresentationReady) BeginTransition();
        else _settleGeneration++;
    }

    private void ReassertedPresentation(bool success)
    {
        if (_disposed || _phase == Phase.Disarming || _pendingResizeWidth is not null) return;
        if (success) AfterEnding(ApplyApprovedWidth);
        else
        {
            InvalidatePresentation();
            Change("failed", "presentation-unavailable");
        }
    }

    private void Settle(int width)
    {
        PresentationWidth = width;
        var epoch = PresentationEpoch;
        var generation = ++_settleGeneration;
        _deferPresentation(() =>
        {
            if (_disposed || epoch != PresentationEpoch || generation != _settleGeneration
                || PresentationWidth != width || _phase == Phase.Disarming) return;
            PresentationReady = true;
            MirrorRestoreComplete = width == 1920;
            _onChanged();
        });
    }

    private bool RequiresParametersOnly => _pages.Any(pair => pair.Value is { Connected: true, Stream: true }
        && SessionRenderer.RequiresParametersOnly(pair.Key));
    private bool RequiresFrames => _pages.Any(pair => pair.Value is { Connected: true, Stream: true }
        && pair.Key.StartsWith(SessionRenderer.ProfilePagePrefix, StringComparison.Ordinal));
    private bool _parametersOnly;

    private void Arm()
    {
        if (_disposed) return;
        _armGeneration++;
        _phase = Phase.Arming;
        if (_windowedHost)
        {
            try
            {
                var failure = _ensureCaptureLoaded();
                if (failure is null && !_capture.HasSingleton) failure = "no-capture";
                if (failure is null && _capture.AttachmentState != "attached")
                {
                    var attachResult = _capture.Attach();
                    if (attachResult != 0) failure = $"attach-refused:{attachResult.ToString(CultureInfo.InvariantCulture)}";
                }
                if (failure is not null)
                {
                    _log($"host render-capture {failure}; keeping the old renderer");
                    ArmFailed(failure);
                    return;
                }
                _setCaptureAttached(true);
            }
            catch (Exception exception)
            {
                var failure = $"attach-failed:{exception.GetType().Name}: {exception.Message}";
                _log($"host render-capture {failure}; keeping the old renderer");
                ArmFailed(failure);
                return;
            }
        }
        _parametersOnly = RequiresParametersOnly;
        // A later viewer may need frame association. Negotiate it on the first arm
        // whenever available, even if that viewer only needs the stream.
        var captureFrames = _capture.SupportsCaptureFrames;
        if (RequiresFrames && !captureFrames)
        {
            ArmFailed("capture-frames-unavailable");
            return;
        }
        if (_parametersOnly && !_capture.SupportsParametersOnly)
        {
            ArmFailed("parameters-only-unavailable");
            return;
        }
        _signals ??= _capture.Subscribe(new RenderStreamCaptureSignals(
            Armed, (size, sessionId) => DeferSignal(() => PresentationChanged(size, sessionId)),
            () => DeferSignal(Disarmed), reason => DeferSignal(() => ArmFailed(reason)),
            StreamEnded, _ => CancelGrace(), (_, _) => ClientLeft()));
        if (PresentationReady) BeginTransition();
        _setSuspenderEnabled(false);
        Change("arming");
        _armedWidth = TargetWidth;
        if (!ApplyPresentation(_armedWidth))
        {
            ArmFailed("presentation-unavailable");
            return;
        }
        Settle(_armedWidth);
        var options = new Dictionary<string, string>
        {
            ["GRC_ROOT_SIZE"] = _windowedHost ? "observe"
                : $"presentation:{_armedWidth.ToString(CultureInfo.InvariantCulture)}x1080",
        };
        if (_parametersOnly) options["GRC_SHADER_POLICY"] = "parametersOnly";
        if (captureFrames) options["GRC_CAPTURE_FRAMES"] = "1";
        var result = _capture.Arm(options);
        if (result != 0) ArmFailed($"arm-refused:{result.ToString(CultureInfo.InvariantCulture)}");
    }

    private void Armed(RenderStreamSnapshot snapshot)
    {
        if (_disposed || _phase != Phase.Arming) return;
        if (_parametersOnly && snapshot.ShaderMode != "parametersOnly")
        {
            StreamEnded("parameters-only-unconfirmed");
            return;
        }
        if (!_parametersOnly && snapshot.ShaderMode is not null) snapshot = snapshot with { ShaderMode = null };
        _phase = Phase.Armed;
        _setStreamSpinesArmed(true);
        Snapshot = snapshot;
        State = "armed";
        Reason = null;
        _stopAnnounced = false;
        if (_capture.Clients == 0) StartGrace();
        Recompute();
    }

    private void Resize(int width)
    {
        _pendingResizeWidth = width;
        BeginPresentationChange();
        AfterEnding(ApplyApprovedWidth);
    }

    private void ApplyApprovedWidth()
    {
        // Rejoins and shape deadlines can change the approved width while old views close.
        // Complete the replacement or resize under the same revision.
        if (_phase == Phase.Armed && _shape.CancelResizeIfCurrent(_armedWidth)) ScheduleShape();
        var width = TargetWidth;
        if (_phase != Phase.Armed || width == _armedWidth)
        {
            _pendingResizeWidth = null;
            Settle(PresentationWidth);
            return;
        }
        _pendingResizeWidth = width;
        // Headless capture must lower the window minimum before shrinking. Observe mode reads the
        // logical viewport, so a windowed host has to apply the presentation first.
        var result = 0;
        var applied = _windowedHost
            ? ApplyPresentation(width) && (result = _capture.SetPresentation(width, 1080)) == 0
            : (result = _capture.SetPresentation(width, 1080)) == 0 && ApplyPresentation(width);
        if (applied) return;
        _log(result != 0
            ? $"render-capture set_presentation refused: {result.ToString(CultureInfo.InvariantCulture)}"
            : $"render-capture presentation unavailable at width {width.ToString(CultureInfo.InvariantCulture)}");
        Disarm("mirror");
    }

    private void PresentationChanged(string rootSize, string? sessionId)
    {
        if (_phase != Phase.Armed || _pendingResizeWidth is null) return;
        var separator = rootSize.IndexOf('x');
        if (separator < 0 || !int.TryParse(rootSize.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var width)
            || width < StreamingSeatLaunch.PresentationBaseWidth)
        {
            _log("render-capture returned an invalid presentation size");
            Disarm("mirror");
            return;
        }
        _pendingResizeWidth = null;
        _armedWidth = width;
        if (Snapshot is { } snapshot)
            Snapshot = snapshot with { RootSize = rootSize, SessionId = sessionId ?? snapshot.SessionId };
        var target = TargetWidth;
        if (target != width)
        {
            if (HasStream) { Resize(target); return; }
            if (HasMirrorWatcher) { Disarm("mirror"); return; }
        }
        Settle(width);
        _onChanged();
    }

    private void ArmFailed(string reason)
    {
        if (_disposed || _phase != Phase.Arming) return;
        BeginTransition();
        _setStreamSpinesArmed(false);
        _phase = Phase.Mirror;
        Snapshot = null;
        var restored = RestorePresentation();
        if (restored) _setSuspenderEnabled(true);
        if (restored) Settle(1920);
        _dormant = true;
        DetachWhenIdle();
        Change("failed", reason);
    }

    private void StreamEnded(string reason)
    {
        if (_disposed || _phase is not (Phase.Arming or Phase.Armed)) return;
        _dormant = true;
        // The capture bounds disarm reasons to 64 characters; keep the full failure for the page.
        Disarm("stream-ended", reason);
    }

    private void Disarm(string reason, string? failure = null)
    {
        CancelGrace();
        _pendingResizeWidth = null;
        BeginTransition();
        _setStreamSpinesArmed(false);
        _phase = Phase.Disarming;
        Snapshot = null;
        Change(failure is null ? "disarming" : "failed", failure);
        AfterEnding(() => StartDisarm(reason));
    }

    private void StartDisarm(string reason)
    {
        var result = _capture.Disarm(reason, lingerMs: 1500);
        if (result == 3) Disarmed();
        else if (result is not (0 or 44))
        {
            Change("failed", $"disarm-refused:{result.ToString(CultureInfo.InvariantCulture)}");
        }
    }

    private void Disarmed()
    {
        if (_disposed || _phase == Phase.Mirror) return;
        // A capture can stop while a resize is waiting. Its old width must never
        // be applied to a stopped or subsequently re-armed capture.
        if (_phase != Phase.Disarming && _attached.Count != 0) BeginTransition();
        AfterEnding(CompleteDisarm);
    }

    private void CompleteDisarm()
    {
        var rearm = _phase == Phase.Disarming && HasStream && !_dormant;
        CancelGrace();
        _pendingResizeWidth = null;
        _setStreamSpinesArmed(false);
        _phase = Phase.Mirror;
        Snapshot = null;
        var restored = RestorePresentation();
        if (restored) _setSuspenderEnabled(true);
        if (restored) Settle(1920);
        _requestTrim();
        if (State != "failed") Change("mirror");
        else _onChanged();
        if (rearm) Arm();
        else DetachWhenIdle();
    }

    private void DetachWhenIdle()
    {
        if (!_windowedHost || _disposed || _phase != Phase.Mirror || (HasStream && !_dormant)) return;
        try
        {
            if (!_capture.HasSingleton || _capture.AttachmentState != "attached") return;
            var result = _capture.Detach();
            if (result != 0) _log($"host render-capture detach-refused:{result.ToString(CultureInfo.InvariantCulture)}; capture remains attached");
            else _setCaptureAttached(false);
        }
        catch (Exception exception)
        {
            _log($"host render-capture detach failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private void ClientLeft()
    {
        if (!_disposed && _phase == Phase.Armed && _capture.Clients == 0) StartGrace();
    }

    private void StartGrace()
    {
        CancelGrace();
        var generation = _graceGeneration;
        _grace = _schedule(GracePeriod, () =>
        {
            if (_disposed || _phase != Phase.Armed || generation != _graceGeneration) return;
            _dormant = true;
            Disarm("grace");
        });
    }

    private void CancelGrace()
    {
        _graceGeneration++;
        _grace?.Dispose();
        _grace = null;
    }

    private void DeferSignal(Action callback)
    {
        var generation = _armGeneration;
        _deferSignal(() =>
        {
            if (!_disposed && generation == _armGeneration) callback();
        });
    }

    private void Change(string state, string? reason = null)
    {
        State = state;
        Reason = reason;
        if (state == "failed" && !_stopAnnounced)
        {
            _stopAnnounced = true;
            _events?.Raise(new StreamStopped(_time.GetUtcNow(), _isSeat, StopCode(reason)));
        }
        _onChanged();
    }

    // A reason can end in an exception's or the capture's own words, which may hold an address: only the
    // leading code goes into the event.
    private static string StopCode(string? reason)
    {
        var code = reason?.Split(':', 2)[0] ?? "";
        return code.Length is > 0 and <= 64 && code.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or ' ')
            ? code : "stream-failed";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shapeTimer?.Dispose();
        _endingTimer?.Dispose();
        _setStreamSpinesArmed(false);
        CancelGrace();
        _signals?.Dispose();
        _unsubscribeViewport?.Invoke();
        if (_windowedHost) RestorePresentation();
    }

    internal static RenderStreamSwap CreateForSeat(Action onChanged)
    {
        if (Engine.GetMainLoop() is not SceneTree tree) throw new InvalidOperationException("No SceneTree for capture swap.");
        void Defer(Action callback) => GameDeferred.Register(() => tree.Connect(SceneTree.SignalName.ProcessFrame, Callable.From(callback), (uint)GodotObject.ConnectFlags.OneShot));
        var swap = new RenderStreamSwap(
            new GodotRenderStreamCapture(), ScheduleOnMainThread,
            CouchCoopHeadlessVisualSuspender.SetEnabled, HeadlessMallocTrim.Trim, onChanged,
            HeadlessViewportConfigurator.SetStreamPresentationWidth,
            StreamingSeatLaunch.ParseMaxPresentationWidth(
                System.Environment.GetEnvironmentVariable(StreamingSeatLaunch.MaxPresentationWidthEnvironmentVariable), out _),
            // Restore outside the capture signal, before resuming the mirror's visual suspender.
            deferSignal: Defer, deferPresentation: Defer,
            trySetPresentationWidth: HeadlessViewportConfigurator.TrySetStreamPresentationWidth,
            setStreamSpinesArmed: armed =>
            {
                CouchCoopStreamSpineStills.SetArmed(armed);
                CouchCoopStreamStaticParticles.SetArmed(armed);
                CouchCoopStreamDecorFreeze.SetArmed(armed);
                CouchCoopStreamTweenAnnouncer.SetArmed(armed);
                StreamParticleReport.SetArmed(armed);
            },
            tryRestorePresentation: HeadlessViewportConfigurator.TryRestoreMirrorPresentation,
            windowedHost: HeadlessViewportConfigurator.WindowedHostPresentation,
            ensureCaptureLoaded: RenderStreamSelf.EnsureLoaded,
            setCaptureAttached: RenderStreamSelf.SetCaptureAttached,
            events: HostEvents.Shared, isSeat: CouchCoopMod.IsHeadlessClient);
        HeadlessViewportConfigurator.PresentationInvalidated += swap.InvalidatePresentation;
        HeadlessViewportConfigurator.PresentationReasserted += swap.ReassertedPresentation;
        swap._unsubscribeViewport = () =>
        {
            HeadlessViewportConfigurator.PresentationInvalidated -= swap.InvalidatePresentation;
            HeadlessViewportConfigurator.PresentationReasserted -= swap.ReassertedPresentation;
        };
        return swap;
    }

    private static IDisposable ScheduleOnMainThread(TimeSpan delay, Action callback)
    {
        if (Engine.GetMainLoop() is not SceneTree tree) throw new InvalidOperationException("No SceneTree for capture grace.");
        return GameDeferred.Delay(tree, delay.TotalSeconds, callback);
    }


}
