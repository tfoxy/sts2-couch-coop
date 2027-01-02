using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;
using CouchCoop.MirrorProtocol.Envelopes;
using static CouchCoop.Mod.Protocol.SessionWire;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopWebSocketConnection
{
    internal static bool ScreenAccessOff(HostBrowserAccessState state)
        => !state.Allowed && state.Reason is not (HostBrowserAccessReasons.Unavailable or HostBrowserAccessReasons.Transition);

    private async Task RunLocalViewAsync(Task<JsonElement?> next, CancellationTokenSource stop)
    {
        var owner = _id.ToString("N");
        var page = RendererPageId;
        if (!HasSelfRenderStream || _rendererSwapHost is not ISessionRenderer host
            || _rendererSwapHost is not IHotRenderStreamRelayHost { SupportsRenderStreamRelay: true } relay
            || !StreamingSeatDescriptor.IsSeatRoute(relay.RenderStreamSeatRoute)
            || PresentationHost is not { } presentation
            || !GenerationAcceptsInput)
        {
            await DenyAsync("refusal_picture", PictureUnsupported).ConfigureAwait(false);
            return;
        }
        string? Claim() => GameMainThread.Invoke(() => !GenerationAcceptsInput ? "refusal_picture"
            : host.SessionRenderer.Claim(owner, !_hostShaders) ? null : "refusal_effects");

        // The host can free a place before the departing view has released its shader mode.
        var refusal = Claim();
        var deadline = Environment.TickCount64 + 1000;
        while (refusal == "refusal_effects")
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) break;
            var retry = Task.Delay((int)Math.Min(100, remaining), stop.Token);
            await Task.WhenAny(next, retry).ConfigureAwait(false);
            if (next.IsCompleted || stop.IsCancellationRequested || !GenerationAcceptsInput) return;
            refusal = Claim();
        }
        if (refusal is not null)
        {
            await DenyAsync(refusal).ConfigureAwait(false);
            return;
        }

        var changes = Channel.CreateBounded<bool>(1);
        var access = Channel.CreateBounded<HostBrowserAccessState>(64);
        using var touchViewer = new HostTouchViewer(() => !_minor1 && AccessState.Allowed);
        void Changed() => changes.Writer.TryWrite(true);
        void AccessChanged(HostBrowserAccessState state)
        {
            if (!state.Allowed && _hostAccess is not HostBrowserAccessMonitor && GenerationAcceptsInput)
                _cancelFixtureAccessInput?.Invoke(state);
            touchViewer.Sync();
            if (!access.Writer.TryWrite(state)) _socket?.Abort();
            Changed();
        }
        using var subscription = _rendererSwapHost.SubscribeRendererChanged(Changed);
        if (_hostAccess is not null) _hostAccess.Changed += AccessChanged;
        touchViewer.Sync();
        // This process shows the view, so it holds the view's mod session. A fallback keeps it.
        TouchSession? touch = null;
        SessionSettingsFeed? feed = null;
        SessionPublication? attached = null;
        try
        {
            _onHostWatchChanged?.Invoke(true);
            if (AccessState is { Allowed: false, Reason: HostBrowserAccessReasons.Unavailable })
            {
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                startup.CancelAfter(TimeSpan.FromSeconds(5));
                // Renderer changes share this signal with access changes. Only a known
                // access state (or the existing startup deadline) can finish this wait.
                while (AccessState is { Allowed: false, Reason: HostBrowserAccessReasons.Unavailable })
                {
                    var initial = changes.Reader.ReadAsync(startup.Token).AsTask();
                    if (await Task.WhenAny(next, initial).ConfigureAwait(false) == next)
                    {
                        startup.Cancel();
                        return;
                    }
                    try { await initial.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!stop.IsCancellationRequested) { break; }
                }
                if (next.IsCompleted) return;
            }
            if (AccessState is { Allowed: false } denied)
            {
                await DenyAsync("refusal_access",
                    ScreenAccessOff(denied) ? AccessOff : null).ConfigureAwait(false);
                return;
            }
            if (!GenerationAcceptsInput || !GameMainThread.Invoke(() =>
            {
                if (!GenerationAcceptsInput) return false;
                presentation.ClaimPresentationPage(page, owner);
                return true;
            })) return;
            _watchRequested = true;
            _rendererProtocol2 = true;
            _hostRenderStreamRequested = true;
            RequestPageRenderer(true, _sessionAspect);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            while (true)
            {
                var view = host.SessionPublication;
                var state = AccessState;
                if (!Owned() || !state.Allowed || view.State == "failed")
                {
                    await DenyAsync("refusal_picture", view.State == "failed" ? PictureUnsupported
                        : ScreenAccessOff(state) ? AccessOff : null).ConfigureAwait(false);
                    return;
                }
                // A fence can land between reading the publication and attaching on the
                // game thread. Wait on the same renderer signal as a cold join in that case.
                if (view is { State: "armed", Ready: true } && host.TryAttachSessionView(page, view.Revision))
                {
                    var descriptor = StreamingSeatDescriptor.BuildRelayed(view.Snapshot, relay.RenderStreamSeatRoute,
                        RenderStreamInputEcho.Supported);
                    if (view.ShaderMode != (_hostShaders ? null : "parametersOnly") || view.Revision is < 0 or > uint.MaxValue
                        || descriptor?.Presentation is not [var width, var height] || width != view.Width || height != view.Height
                        || !_rendererSwapHost.WantsRenderStream(page))
                    {
                        await DenyAsync("refusal_picture").ConfigureAwait(false);
                        return;
                    }
                    if (_profile && _rendererSwapHost is not ISessionFixture { CapturePictures: false }
                        && !SessionHandCapture.Ready(view.SessionId))
                    {
                        await DenyAsync("refusal_picture").ConfigureAwait(false);
                        return;
                    }
                    attached = view;
                    var generation = _generation;
                    var fixture = _rendererSwapHost as ISessionFixture;
                    if (_minor1)
                    {
                        void Feed(TouchSession session) => feed = new(session, !_isHeadlessClient, HeldSettings,
                            () => _envelopeFactory.RuntimeHost.LastBrowserInput == owner);
                        touch = fixture?.ModSession(Feed) ?? SessionTouch.ModSession(Feed);
                    }
                    else
                        feed = new(null, !_isHeadlessClient, () => RunningSettings() ?? new("settings"), observeSettings: fixture is null
                            ? SessionTouch.ObserveSettings : fixture.ObserveSettings, minor1: false);
                    await SendSessionAsync(new
                    {
                        type = "seat", viewGeneration = generation, seatId = relay.RenderStreamSeatRoute, playerId = _sessionPlayerId,
                    }, stop.Token).ConfigureAwait(false);
                    if (!_isHeadlessClient && fixture?.DelayAttempt != true) await AttemptAsync().ConfigureAwait(false);
                    var initialGrant = AccessState;
                    if (!initialGrant.Allowed || !Owned() || host.SessionPublication != view) return;
                    await SendSessionAsync(new { type = "access", viewGeneration = generation, allowed = true }, stop.Token)
                        .ConfigureAwait(false);
                    // Only a fixture stands in for the manager on a view the host serves itself.
                    var hubPort = _isHeadlessClient ? null : fixture?.WebTransportHubPort;
                    var heard = WithOwnAudio(descriptor, view.Snapshot?.Token);
                    if (heard.Audio is not null && touch is not null) feed?.GiveTrack();
                    object record = new { type = "stream", viewGeneration = generation,
                        descriptor = WithOwnWebTransport(heard, view.Snapshot, hubPort),
                        presentationRevision = view.Revision };
                    if (hubPort is not null)
                        record = HostedStream(JsonSerializer.SerializeToElement(record, BrowserJson.Options),
                            relay.RenderStreamSeatRoute!, hubPort, () => true);
                    // The receiver can select the only picture the game draws as soon as it
                    // gets this descriptor. Its history must already be listening.
                    using var pictures = _profile ? new ProfilePictures(view.SessionId, _streamIdentity, _dragContinuity,
                        () => _prediction, fixture is not { CapturePictures: false }, (host.SessionRenderer, owner)) : null;
                    pictures?.Refresh(AccessState);
                    if (!AccessState.Allowed || !Owned() || host.SessionPublication != view) return;
                    await SendSessionAsync(record, stop.Token).ConfigureAwait(false);
                    bool Current() => GenerationAcceptsInput && Owned() && host.SessionPublication == view && _rendererSwapHost.WantsRenderStream(page);
                    // The settings outlive a viewer, so the profile's defaults say nothing about this seat. A client
                    // applies values only with access and an open view: report them after the stream, and before
                    // any change can be answered.
                    if (_minor1)
                        await SendSettingsAsync(feed!, () => _profile ? feed!.Full(generation) : feed!.Plain(generation, HeldSettings()),
                            Current, stop.Token).ConfigureAwait(false);
                    else
                        await SendSettingsAsync(feed!, () =>
                        {
                            var running = RunningSettings();
                            return running is not null && Values(running, _profile) is not null
                                ? feed!.Plain(generation, running, _profile) : null;
                        }, Current, stop.Token).ConfigureAwait(false);
                    await ControlViewAsync(view, descriptor.InputEcho == true, next, changes.Reader, access.Reader,
                        initialGrant.Generation, touch, feed, pictures, Current, stop.Token).ConfigureAwait(false);
                    return;
                }
                var change = changes.Reader.ReadAsync(timeout.Token).AsTask();
                if (await Task.WhenAny(change, next).ConfigureAwait(false) == next) return;
                try { await change.ConfigureAwait(false); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    await DenyAsync("refusal_picture").ConfigureAwait(false);
                    return;
                }
            }
        }
        finally
        {
            if (_hostAccess is not null) _hostAccess.Changed -= AccessChanged;
            _watchRequested = false;
            try
            {
                if (attached is not null && _sessionAspect.HasValue && host.SessionPublication.Revision != attached.Revision
                    && !stop.IsCancellationRequested && Owned() && _socket?.State == WebSocketState.Open)
                    await EndPresentationAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    // Retire this watch first: the last host watcher stops the monitor and cancels all input.
                    _onHostWatchChanged?.Invoke(false);
                    if (_generationActive() || Owned())
                        GameMainThread.Invoke(() =>
                        {
                            try { ReleaseInput(); }
                            finally { if (Owned()) presentation.ReleasePresentationPage(page, owner); }
                            return true;
                        });
                }
                finally
                {
                    // After the input cancel above, which the mod still has to see.
                    touch?.Dispose();
                    feed?.Dispose();
                    host.SessionRenderer.Release(owner);
                }
            }
        }

        bool Owned() => host.SessionRenderer.Owns(owner) && presentation.IsPresentationPageOwner(page, owner);
    }

    // A seat states its capture's audio credential when the join asks. A view the main host serves itself has no
    // audio track.
    private BrowserRenderStreamDto WithOwnAudio(BrowserRenderStreamDto descriptor, string? viewToken)
        => _asksAudio && _isHeadlessClient && Audio.Seat.GrcAudioCue.CredentialFor(viewToken) is { } token
            ? descriptor with { Audio = new(token) } : descriptor;

    // A seat states what its own capture serves whenever the join asks, and the allocating host decides what its
    // client is told, so the seat does not read the host's choice. A view the main host serves itself names none: the
    // host can neither forward to its own capture nor vouch for its listener's reach. A fixture that gives such a
    // view a hub port describes it as a seat would.
    private object WithOwnWebTransport(BrowserRenderStreamDto descriptor,
        (string Listen, string Token, string CertificateHash, string RootSize, int StreamVersion)? snapshot,
        int? fixtureHubPort)
    {
        if ((!_isHeadlessClient && fixtureHubPort is null) || !_asksWebTransport
            || StreamingSeatDescriptor.SessionWebTransportFor(snapshot, fixtureHubPort is null
                ? Environment.GetEnvironmentVariable
                : name => name == "GRC_LIVE_CARRIERS" ? "ws,wt" : null) is not { } own) return descriptor;
        var described = JsonSerializer.SerializeToNode(descriptor, BrowserJson.Options)!.AsObject();
        described["webTransport"] = JsonSerializer.SerializeToNode(own, BrowserJson.Options);
        return described;
    }

    private sealed record SessionWork(uint Id, long Access, long Input, BrowserInputRequestEnvelope? Action,
        BrowserSettingsRequestEnvelope? Settings, Dictionary<string, bool>? Touch, SessionSelection? Selection, bool Selected,
        bool Profile, JsonElement FixtureAction, Dictionary<Audio.Seat.GameVolume, int>? Volumes);

    // On the game thread.
    private BrowserSettingsRequestEnvelope HeldSettings()
        => (_rendererSwapHost as ISessionFixture)?.RunningSettings ?? HeldSettingsInGodot();

    // Its own body, for the same reason as the one below.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static BrowserSettingsRequestEnvelope HeldSettingsInGodot()
        => new("settings", RefreshRate: CouchCoopHeadlessVisualSuspender.ReadBaselineMaxFps(),
            StreamFreezeSpines: CouchCoopHeadlessVisualSuspender.StreamFreezeSpines,
            StreamStaticParticles: CouchCoopStreamStaticParticles.StillParticles);

    private async Task SendSettingsAsync(SessionSettingsFeed feed, Func<Dictionary<string, object>?> compose,
        Func<bool> current, CancellationToken token)
    {
        await feed.Order.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var profile = false;
            var grant = 0L;
            var record = await GameMainThread.InvokeAsync(() =>
            {
                profile = _profile;
                grant = AccessState.Generation;
                return Task.FromResult(current() ? compose() : null);
            }).ConfigureAwait(false);
            if (record is null) return;
            if (_rendererSwapHost is ISessionFixture fixture) await fixture.SettingsWrittenAsync(token).ConfigureAwait(false);
            await SendSessionBytesAsync(JsonSerializer.SerializeToUtf8Bytes(record, BrowserJson.Options), Limit, token,
                () => current() && SettingsMayLeave(feed, record, profile, grant, unsolicited: true)).ConfigureAwait(false);
        }
        finally { feed.Order.Release(); }
    }

    // Asked under the send gate, and true means the record is sent. A record is written for one layer. One of the
    // profile also holds for one grant of access only: after a loss it may say what no longer holds, even with
    // access back.
    private bool SettingsMayLeave(SessionSettingsFeed? feed, object record, bool profile, long grant, bool unsolicited = false)
    {
        if (profile != _profile)
        {
            feed?.SettingsChanged();
            return false;
        }
        if ((profile || unsolicited) && feed is not null)
        {
            if (AccessState.Generation != grant)
            {
                // The feed counts it as told, and no loss of access may have been seen to make up for it.
                feed.Retell();
                return false;
            }
            if (!(feed.Open && AccessState.Allowed)) return false;
        }
        feed?.Leaving(record);
        return true;
    }

    private async Task ControlViewAsync(SessionPublication view, bool echo, Task<JsonElement?> next,
        ChannelReader<bool> changes, ChannelReader<HostBrowserAccessState> access, long initialGrantGeneration,
        TouchSession? touch, SessionSettingsFeed? feed, ProfilePictures? pictures, Func<bool> current, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var queue = Channel.CreateBounded<SessionWork>(64);
        var generation = _generation;
        uint last = 0;
        var pending = new System.Collections.Concurrent.ConcurrentDictionary<uint, byte>();
        var idle = Task.Delay(Timeout.Infinite, lifetime.Token);
        var attempt = !_isHeadlessClient && _rendererSwapHost is ISessionFixture { DelayAttempt: true } delayed
            ? delayed.WaitForAttemptAsync(lifetime.Token) : idle;
        bool allowed = true;
        var worker = Task.Run(ExecuteAsync);
        var publisher = pictures is not null ? PublishProfileAsync(pictures, current, lifetime.Token) : idle;
        var teller = feed is not null ? TellSettingsAsync() : idle;
        try
        {
            var changed = changes.ReadAsync(lifetime.Token).AsTask();
            while (current())
            {
                var completed = await Task.WhenAny(worker, changed, next, attempt, publisher, teller).ConfigureAwait(false);
                if (completed == worker || !current()) return;
                if (completed == teller)
                {
                    await teller.ConfigureAwait(false);
                    teller = idle;
                    continue;
                }
                if (completed == publisher)
                {
                    await publisher.ConfigureAwait(false);
                    publisher = idle;
                    continue;
                }
                if (completed == attempt)
                {
                    await attempt.ConfigureAwait(false);
                    await AttemptAsync().ConfigureAwait(false);
                    attempt = idle;
                    continue;
                }
                if (completed == changed)
                {
                    await changed.ConfigureAwait(false);
                    while (access.TryRead(out var state))
                    {
                        // The initial grant already represents these startup states. Keep later revocations.
                        if (state.Generation <= initialGrantGeneration) continue;
                        // A receiver can open a replacement stream as soon as access returns.
                        // Capture its first picture even if the publisher has not woken yet.
                        pictures?.Refresh(state);
                        if (allowed == state.Allowed) continue;
                        allowed = state.Allowed;
                        if (!allowed)
                        {
                            // Before the access record, so that no settings record follows it.
                            feed?.Close();
                            // Revocation retires the whole grant. IDs continue across grants, so an old
                            // worker finishing later cannot consume a new request's slot.
                            _choices.Clear();
                            pending.Clear();
                            while (queue.Reader.TryRead(out _)) { }
                        }
                        await SendSessionAsync(new { type = "access", viewGeneration = generation, allowed }, token)
                            .ConfigureAwait(false);
                        if (allowed) feed?.Reopen();
                    }
                    changed = changes.ReadAsync(lifetime.Token).AsTask();
                    continue;
                }
                if (await next.ConfigureAwait(false) is not { } record) return;
                var type = MessageType(record);
                if (type == "leave") return;
                if (type == "firstFrame")
                {
                    if (Presented(record) is { } streamId) BindPicture(streamId);
                }
                else if (type == "picture")
                {
                    // The seat's session endpoint is reached only through the authenticated pipe.
                    Require(_isHeadlessClient && _streamIdentity);
                    Exact(record, "type", "viewGeneration", "streamId");
                    var streamId = StreamId(record);
                    if (_profile) BindPicture(streamId);
                }
                else if (type == "fallback")
                {
                    if (_rendererSwapHost is ISessionFixture arrived)
                        await arrived.FallbackArrivedAsync(token).ConfigureAwait(false);
                    Downgrade(record);
                    if (!_profile) pictures?.Dispose();
                }
                else if (type == "audio" && _asksAudio && !_isHeadlessClient)
                {
                    // The main host's own view has no track.
                    var state = Listening(record) ? "unavailable" : "off";
                    await SendSessionAsync(new { type = "audio", viewGeneration = generation, state }, token)
                        .ConfigureAwait(false);
                }
                else if (type == "aspect")
                {
                    var aspect = Aspect(record, _minor1);
                    if (_sessionAspect != aspect)
                    {
                        _sessionAspect = aspect;
                        GameMainThread.Invoke(() => current() && RequestPageRenderer(true, aspect));
                    }
                }
                else
                {
                    var inputGeneration = HostInputGeneration;
                    var grant = AccessState;
                    Require(type is "input" or "settings");
                    var selection = _profile && type == "input" ? Selection(record) : null;
                    var action = type == "input" ? Input(record, last, echo, selection, feed?.Marks == true) : null;
                    var touched = type == "settings" && _minor1 && _profile ? new Dictionary<string, bool>() : null;
                    var volumes = touched is null ? null : new Dictionary<Audio.Seat.GameVolume, int>();
                    var settings = type == "settings"
                        ? Settings(record, _profile, touched is null ? null : touch?.Keys, touched, volumes, minor1: _minor1) : null;
                    if (action is not null)
                    {
                        last++;
                        Require(pending.Count < 64 && pending.TryAdd(last, 0));
                    }
                    var work = new SessionWork(last, grant.Generation, inputGeneration, action, settings, touched,
                        selection, selection is null || (allowed && Authorized(selection)), _profile,
                        action is not null && _rendererSwapHost is ISessionFixture ? record.GetProperty("action") : default,
                        volumes);
                    if (!allowed || !Admitted(work))
                    {
                        if (action is not null) await ResultAsync(last, "accessDenied", null).ConfigureAwait(false);
                    }
                    else
                    {
                        Require(queue.Writer.TryWrite(work));
                        if (pending.Count == 64) (_rendererSwapHost as ISessionFixture)?.QueueFull();
                    }
                }
                next = ReadControlAsync();
            }
        }
        finally
        {
            // Let sends already queued by the worker finish before cancelling its
            // lifetime. The presentation fence has already stopped input admission.
            if (_sessionAspect.HasValue && Presentation.Revision != view.Revision
                && await _sendGate.WaitAsync(SessionShape.CloseLimit).ConfigureAwait(false))
                _sendGate.Release();
            lifetime.Cancel();
            queue.Writer.TryComplete();
            try { await Task.WhenAll(worker, publisher, teller).ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }

        void BindPicture(string streamId)
        {
            pictures?.Bind(streamId);
            (_rendererSwapHost as ISessionFixture)?.PictureBound(_id, streamId);
        }

        bool Admitted(SessionWork work) => !lifetime.IsCancellationRequested && !_closing && !CouchCoopMod.HostExiting
            && generation == _generation && current() && AccessState is { Allowed: true } state
            && state.Generation == work.Access && HostInputGeneration == work.Input
            && (work.Action is null || work.Action.PresentationRevision == view.Revision);

        async Task ResultAsync(uint id, string outcome, long? frame)
        {
            if (!pending.TryRemove(id, out _)) return;
            await SendSessionAsync(new { type = "result", viewGeneration = generation, requestId = id, outcome,
                hostFrame = frame is >= 0 and <= uint.MaxValue ? (uint)frame.Value : uint.MaxValue }, lifetime.Token)
                .ConfigureAwait(false);
        }

        async Task TellSettingsAsync()
        {
            while (true)
            {
                await feed!.Due.ReadAsync(lifetime.Token).ConfigureAwait(false);
                await SendSettingsAsync(feed, () => feed.Open ? feed.News(generation, _profile) : null, current,
                    lifetime.Token).ConfigureAwait(false);
            }
        }

        async Task ExecuteAsync()
        {
            await foreach (var work in queue.Reader.ReadAllAsync(lifetime.Token).ConfigureAwait(false))
            {
                lifetime.Token.ThrowIfCancellationRequested();
                if (_rendererSwapHost is ISessionFixture fixture)
                    await fixture.BeforeExecutionAsync(lifetime.Token).ConfigureAwait(false);
                var order = work.Settings is null ? null : feed?.Order;
                if (order is not null) await order.WaitAsync(lifetime.Token).ConfigureAwait(false);
                try
                {
                    object? answer = null;
                    var result = GameMainThread.Invoke(() =>
                    {
                        if (!Admitted(work)) return AccessDenied("", "input-result");
                        if (work.Selection is { } selection)
                        {
                            if (!work.Selected || !Authorized(selection))
                                return new BrowserActionResultEnvelope("input-result", work.Action!.RequestId, Success: false);
                            if (selection.Kind == "seat")
                                return new BrowserActionResultEnvelope("input-result", work.Action!.RequestId, Success: true);
                        }
                        if (work.Action is { } input)
                        {
                            if (input.CoordX is double x && input.CoordY is double y
                                && (x < 0 || y < 0 || x >= view.Width || y >= view.Height))
                                return new BrowserActionResultEnvelope("input-result", input.RequestId, Success: false);
                            // Here, not at receipt: the marks count as the game is when the input runs.
                            var marked = Marked(input, touch);
                            return _inputExecutor.Execute(marked with { PresentationEpoch = view.Epoch });
                        }
                        if (work.Profile != _profile) return AccessDenied("", "settings");
                        var settings = work.Settings!;
                        ApplySessionSettings(settings);
                        foreach (var (key, value) in work.Touch ?? [])
                            touch?.Set(key, value);
                        if (feed?.HasTrack == true)
                            foreach (var (volume, percent) in work.Volumes ?? [])
                                touch!.SetVolume(volume, percent);
                        (_rendererSwapHost as ISessionFixture)?.SettingsApplied(settings, session: true);
                        if (settings.RefreshRate is not null || settings.StreamFreezeSpines is not null
                            || settings.StreamStaticParticles is not null)
                        {
                            if (touch is not null) touch.NotifySettingsChanged();
                            else if (_rendererSwapHost is ISessionFixture screen) screen.NotifySettingsChanged();
                            else SessionTouch.NotifySettingsChanged();
                        }
                        answer = feed is not null
                            ? work.Profile && touch is not null ? feed.Answer(generation, settings, work.Touch!.Keys, work.Volumes!.Keys)
                                : feed.Plain(generation, settings, work.Profile)
                            : new { type = "settings", viewGeneration = generation,
                                values = Values(settings, work.Profile, _minor1) ?? new { } };
                        return null;
                    });
                    if (work.Action is not null)
                    {
                        if (_rendererSwapHost is ISessionFixture observed && result is { Success: true })
                            observed.Delivered(work.FixtureAction);
                        await ResultAsync(work.Id, result?.Code == "host-access-denied" ? "accessDenied"
                            : result is null or { Success: true } ? "ok" : "refused", result?.Frame).ConfigureAwait(false);
                        if (!_isHeadlessClient && work.Selection?.Kind == "seat" && result?.Success == true) return;
                    }
                    else if (answer is not null)
                    {
                        if (_rendererSwapHost is ISessionFixture written)
                            await written.SettingsWrittenAsync(lifetime.Token).ConfigureAwait(false);
                        await SendSessionBytesAsync(JsonSerializer.SerializeToUtf8Bytes(answer, BrowserJson.Options), Limit,
                            lifetime.Token, () => SettingsMayLeave(feed, answer, work.Profile, work.Access))
                            .ConfigureAwait(false);
                    }
                }
                finally { order?.Release(); }
            }
        }
    }

    // An input's pointer marks as the game takes them now, on the game thread. Without a session nothing reads
    // them, and a cancelled release is a normal one unless the mod puts the dragged target back.
    private static BrowserInputRequestEnvelope Marked(BrowserInputRequestEnvelope input, TouchSession? touch)
    {
        if (input.PointerDevice is null) return input;
        if (touch is not { ReadsMarks: true }) return input with { PointerDevice = null, PointerCanceled = false };
        return input.PointerCanceled && !touch.ReturnsCanceled ? input with { PointerCanceled = false } : input;
    }

    // Read after the feed has subscribed, on the game thread that applies changes.
    private BrowserSettingsRequestEnvelope? RunningSettings()
    {
        if (_rendererSwapHost is ISessionFixture fixture) return fixture.RunningSettings;
        return CouchCoopMod.EngineAvailable ? HeldSettingsInGodot() : null;
    }

    private void ApplyFrameCap(int fps)
    {
        if (_isHeadlessClient)
        {
            if (CouchCoopMod.EngineAvailable) CouchCoopHeadlessVisualSuspender.ApplyBaselineMaxFps(fps);
            return;
        }
        var cap = (_rendererSwapHost as ISessionFixture)?.HostFrameCap
            ?? (CouchCoopMod.EngineAvailable ? HostViewFrameCap.Process : null);
        cap?.Set(fps);
    }

    private void ApplySessionSettings(BrowserSettingsRequestEnvelope settings)
    {
        if (settings.RefreshRate is int fps) ApplyFrameCap(fps);
        if (!CouchCoopMod.EngineAvailable) return;
        if (settings.StreamFreezeSpines is bool freeze) CouchCoopHeadlessVisualSuspender.SetStreamFreezeSpines(freeze);
        if (settings.StreamStaticParticles is bool particles)
        {
            CouchCoopStreamStaticParticles.SetStillParticles(particles);
            CouchCoopStreamStaticParticles.LogMeasurement();
        }
    }
}
