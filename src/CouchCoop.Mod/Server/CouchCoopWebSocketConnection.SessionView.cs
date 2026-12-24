using System.Runtime.CompilerServices;
using System.Text.Json;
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
    private async Task RunLocalViewAsync(Task<JsonElement?> next, CancellationTokenSource stop)
    {
        var owner = _id.ToString("N");
        var page = RendererPageId;
        if (!HasSelfRenderStream || _rendererSwapHost is not ISessionRenderer host
            || _rendererSwapHost is not IHotRenderStreamRelayHost { SupportsRenderStreamRelay: true } relay
            || !StreamingSeatDescriptor.IsSeatRoute(relay.RenderStreamSeatRoute)
            || PresentationHost is not { } presentation || !host.SessionRenderer.Claim(owner))
        {
            await DenyAsync("The stream relay is unavailable or this seat is busy.").ConfigureAwait(false);
            return;
        }

        var changes = Channel.CreateBounded<bool>(1);
        var access = Channel.CreateBounded<HostBrowserAccessState>(64);
        void Changed() => changes.Writer.TryWrite(true);
        void AccessChanged(HostBrowserAccessState state)
        {
            if (!access.Writer.TryWrite(state)) _socket?.Abort();
            Changed();
        }
        using var subscription = _rendererSwapHost.SubscribeRendererChanged(Changed);
        if (_hostAccess is not null) _hostAccess.Changed += AccessChanged;
        try
        {
            _onHostWatchChanged?.Invoke(true);
            if (AccessState is { Allowed: false, Reason: HostBrowserAccessReasons.Unavailable })
            {
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                startup.CancelAfter(TimeSpan.FromSeconds(5));
                var initial = changes.Reader.ReadAsync(startup.Token).AsTask();
                if (await Task.WhenAny(initial, next).ConfigureAwait(false) == next) return;
                try { await initial.ConfigureAwait(false); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
            }
            if (!AccessState.Allowed)
            {
                await DenyAsync("The host is not sharing this view.").ConfigureAwait(false);
                return;
            }
            presentation.ClaimPresentationPage(page, owner);
            _watchRequested = true;
            _rendererProtocol2 = true;
            _hostRenderStreamRequested = true;
            RequestPageRenderer(true, null);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            while (true)
            {
                var view = host.SessionPublication;
                if (!Owned() || !AccessState.Allowed || view.State == "failed")
                {
                    await DenyAsync("The parameters-only stream is unavailable.").ConfigureAwait(false);
                    return;
                }
                if (view is { State: "armed", Ready: true })
                {
                    var descriptor = StreamingSeatDescriptor.BuildRelayed(view.Snapshot, relay.RenderStreamSeatRoute,
                        RenderStreamInputEcho.Supported);
                    if (view.ShaderMode != "parametersOnly" || view.Revision is < 0 or > uint.MaxValue
                        || descriptor?.Presentation is not [var width, var height] || width != view.Width || height != view.Height
                        || !_rendererSwapHost.WantsRenderStream(page))
                    {
                        await DenyAsync("The seat has no compatible parameters-only relay.").ConfigureAwait(false);
                        return;
                    }
                    if (_profile && _rendererSwapHost is not ISessionFixture && !SessionHandCapture.Ready(view.SessionId))
                    {
                        await DenyAsync("This seat cannot associate controls with captured pictures.").ConfigureAwait(false);
                        return;
                    }
                    var running = await RunningSettingsAsync().ConfigureAwait(false);
                    if (host.SessionPublication != view) return;
                    var generation = _generation;
                    await SendSessionAsync(new { type = "seat", viewGeneration = generation, seatId = relay.RenderStreamSeatRoute },
                        stop.Token).ConfigureAwait(false);
                    var fixture = _rendererSwapHost as ISessionFixture;
                    if (!_isHeadlessClient && fixture?.DelayAttempt != true) await AttemptAsync().ConfigureAwait(false);
                    if (!AccessState.Allowed || !Owned() || host.SessionPublication != view) return;
                    await SendSessionAsync(new { type = "access", viewGeneration = generation, allowed = true }, stop.Token)
                        .ConfigureAwait(false);
                    await SendSessionAsync(new { type = "stream", viewGeneration = generation, descriptor,
                        presentationRevision = view.Revision }, stop.Token).ConfigureAwait(false);
                    // The settings outlive a viewer, so the profile's defaults say nothing about this seat. A client
                    // applies values only with access and an open view: report them after the stream, and before
                    // any change can be answered.
                    if (running is not null && Values(running, _profile) is { } values)
                        await SendSessionAsync(new { type = "settings", viewGeneration = generation, values }, stop.Token)
                            .ConfigureAwait(false);
                    await ControlViewAsync(view, descriptor.InputEcho == true, next, changes.Reader, access.Reader,
                        () => Owned() && host.SessionPublication == view && _rendererSwapHost.WantsRenderStream(page), stop.Token)
                        .ConfigureAwait(false);
                    return;
                }
                var change = changes.Reader.ReadAsync(timeout.Token).AsTask();
                if (await Task.WhenAny(change, next).ConfigureAwait(false) == next) return;
                try { await change.ConfigureAwait(false); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    await DenyAsync("The stream did not become ready.").ConfigureAwait(false);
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
                GameMainThread.Invoke(() =>
                {
                    if (Owned())
                    {
                        try
                        {
                            // Access and presentation transitions already release through their own monitors.
                            if (AccessState.Allowed && (_isHeadlessClient || _hostAccess is not HostBrowserAccessMonitor))
                                _envelopeFactory.RuntimeHost.CancelInjectedInput();
                        }
                        finally { presentation.ReleasePresentationPage(page, owner); }
                    }
                    return true;
                });
            }
            finally
            {
                try { _onHostWatchChanged?.Invoke(false); }
                finally { host.SessionRenderer.Release(owner); }
            }
        }

        bool Owned() => host.SessionRenderer.Owns(owner) && presentation.IsPresentationPageOwner(page, owner);
    }

    private sealed record SessionWork(uint Id, long Access, long Input, BrowserInputRequestEnvelope? Action,
        BrowserSettingsRequestEnvelope? Settings, SessionSelection? Selection, bool Selected, bool Profile, JsonElement FixtureAction);

    private async Task ControlViewAsync(SessionPublication view, bool echo, Task<JsonElement?> next,
        ChannelReader<bool> changes, ChannelReader<HostBrowserAccessState> access, Func<bool> current, CancellationToken token)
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
        var publisher = _profile ? PublishProfileAsync(view, current, lifetime.Token) : idle;
        try
        {
            var changed = changes.ReadAsync(lifetime.Token).AsTask();
            while (current())
            {
                var completed = await Task.WhenAny(worker, changed, next, attempt, publisher).ConfigureAwait(false);
                if (completed == worker || !current()) return;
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
                        if (allowed == state.Allowed) continue;
                        allowed = state.Allowed;
                        if (!allowed)
                        {
                            // Revocation retires the whole grant. IDs continue across grants, so an old
                            // worker finishing later cannot consume a new request's slot.
                            _choices.Clear();
                            pending.Clear();
                            while (queue.Reader.TryRead(out _)) { }
                        }
                        if (!allowed && _hostAccess is not HostBrowserAccessMonitor && current())
                            _envelopeFactory.RuntimeHost.CancelInjectedInput();
                        await SendSessionAsync(new { type = "access", viewGeneration = generation, allowed }, token)
                            .ConfigureAwait(false);
                    }
                    changed = changes.ReadAsync(lifetime.Token).AsTask();
                    continue;
                }
                if (await next.ConfigureAwait(false) is not { } record) return;
                var type = MessageType(record);
                if (type == "leave") return;
                if (type == "firstFrame") Presented(record);
                else if (type == "fallback") Downgrade(record);
                else
                {
                    var inputGeneration = HostInputGeneration;
                    var grant = AccessState;
                    Require(type is "input" or "settings");
                    var selection = _profile && type == "input" ? Selection(record) : null;
                    var action = type == "input" ? Input(record, last, echo, selection) : null;
                    var settings = type == "settings" ? Settings(record, _profile) : null;
                    if (action is not null)
                    {
                        last++;
                        Require(pending.Count < 64 && pending.TryAdd(last, 0));
                    }
                    var work = new SessionWork(last, grant.Generation, inputGeneration, action, settings,
                        selection, selection is null || (allowed && Authorized(selection)), _profile,
                        action is not null && _rendererSwapHost is ISessionFixture ? record.GetProperty("action") : default);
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
            lifetime.Cancel();
            queue.Writer.TryComplete();
            try { await Task.WhenAll(worker, publisher).ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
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

        async Task ExecuteAsync()
        {
            await foreach (var work in queue.Reader.ReadAllAsync(lifetime.Token).ConfigureAwait(false))
            {
                lifetime.Token.ThrowIfCancellationRequested();
                if (_rendererSwapHost is ISessionFixture fixture)
                    await fixture.BeforeExecutionAsync(lifetime.Token).ConfigureAwait(false);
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
                        return _inputExecutor.Execute(input with { PresentationEpoch = view.Epoch });
                    }
                    if (work.Profile != _profile) return AccessDenied("", "settings");
                    ApplySessionSettings(work.Settings!);
                    (_rendererSwapHost as ISessionFixture)?.SettingsApplied(work.Settings!);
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
                else if (result is null && work.Settings is { } settings && work.Profile == _profile)
                    await SendSessionAsync(new { type = "settings", viewGeneration = generation,
                        values = Values(settings, work.Profile) ?? new { } }, lifetime.Token).ConfigureAwait(false);
            }
        }
    }

    private async Task<BrowserSettingsRequestEnvelope?> RunningSettingsAsync()
    {
        if (_rendererSwapHost is ISessionFixture fixture) return fixture.RunningSettings;
        return CouchCoopMod.EngineAvailable ? await RunningSettingsInGodotAsync().ConfigureAwait(false) : null;
    }

    // Its own body, so a process without GodotSharp never resolves the suspender.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<BrowserSettingsRequestEnvelope> RunningSettingsInGodotAsync()
        => new("settings",
            RefreshRate: await CouchCoopHeadlessVisualSuspender.GetEffectiveBaselineMaxFpsAsync().ConfigureAwait(false),
            StreamFreezeSpines: CouchCoopHeadlessVisualSuspender.StreamFreezeSpines);

    private static void ApplySessionSettings(BrowserSettingsRequestEnvelope settings)
    {
        if (!CouchCoopMod.EngineAvailable) return;
        if (settings.RefreshRate is int fps) CouchCoopHeadlessVisualSuspender.ApplyBaselineMaxFps(fps);
        if (settings.StreamFreezeSpines is bool freeze) CouchCoopHeadlessVisualSuspender.SetStreamFreezeSpines(freeze);
    }
}
