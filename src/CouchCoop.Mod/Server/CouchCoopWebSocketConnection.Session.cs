using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CouchCoop.Mod.Audio.Host;
using CouchCoop.Mod.Connections;
using CouchCoop.MirrorProtocol.Envelopes;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Session;
using static CouchCoop.Mod.Protocol.SessionWire;

namespace CouchCoop.Mod.Server;

internal interface ISessionFixture
{
    bool DelayAttempt { get; }
    Task WaitForAttemptAsync(CancellationToken token);
    Task BeforeExecutionAsync(CancellationToken token);
    void Presented();
    void QueueFull();
    void PackRequested();
    void RequestArrived(string path);
    bool CapturePictures => false;
    void PictureReceived(string? streamId) { }
    Task PicturesPausedAsync(CancellationToken token) => Task.CompletedTask;
    void PictureBound(Guid device, string streamId) { }
    void Delivered(JsonElement action) { }
    BrowserSettingsRequestEnvelope? RunningSettings => null;
    HostViewFrameCap? HostFrameCap => null;
    void SettingsApplied(BrowserSettingsRequestEnvelope settings, bool session = false) { }
    /// <summary>Between the writing of a settings record and its sending.</summary>
    Task SettingsWrittenAsync(CancellationToken token) => Task.CompletedTask;
    /// <summary>Before a view in this process acts on a fallback it has read.</summary>
    Task FallbackArrivedAsync(CancellationToken token) => Task.CompletedTask;
    /// <summary>Stands in for the touch mod of a process of its own.</summary>
    TouchSession? ModSession(Action<TouchSession> listen) => null;
    IDisposable ObserveSettings(Action listener) => SessionTouch.ObserveSettings(listener);
    void NotifySettingsChanged() => SessionTouch.NotifySettingsChanged();
    bool HasSessionViewers => SessionTouch.HasSessionViewers;
    IDisposable ObserveBrowserSettings(Action listener) => SessionTouch.ObserveBrowserSettings(listener);
    /// <summary>
    /// Stands in for the host's manager on a view the host serves itself: the UDP hub port given to that view.
    /// Null, as in the product, keeps WebTransport out of such a view.
    /// </summary>
    int? WebTransportHubPort => null;
    /// <summary>Offer and describe WebTransport with no UDP socket to reach it, as behind a blocked UDP port.</summary>
    bool WebTransportUdpClosed => false;
}

public sealed partial class CouchCoopWebSocketConnection
{

    private sealed record SessionJoin(string Attempt, bool Direct, string? Path, string? Rejection);
    private bool _layered;
    private bool _minor1;
    private SessionLanguage _sessionLanguage = SessionLanguage.English;
    private bool _asksWebTransport;
    private bool _asksAudio;
    private double? _sessionAspect;
    private Func<SessionWebTransportMode>? _offeredWebTransport;
    private Func<string, int, IPAddress, (int Port, IDisposable? Entry)?>? _forwardWebTransport;
    private IPAddress _remoteAddress = IPAddress.None;
    // This connection's admission to its seat's UDP port. It ends with the connection.
    private IDisposable? _webTransportEntry;
    private uint _generation;
    private CancellationToken _sessionToken;
    private SessionJoin? _sessionJoin;
    private string? _sessionPlayerId;
    private bool _presented;
    private bool _streamIdentity;
    private string? _receiptStream;
    private bool _denied;
    private bool _presentationEnding;
    private Task<JsonElement?>? _sessionRead;

    private Task<JsonElement?> ReadControlAsync() => _sessionRead = ReadAsync(_socket!, _sessionToken);

    private Task SendSessionAsync(object message, CancellationToken token)
        => SendSessionBytesAsync(JsonSerializer.SerializeToUtf8Bytes(message, BrowserJson.Options), Limit, token);

    private async Task SendSessionBytesAsync(byte[] bytes, int limit, CancellationToken token, Func<bool>? allowed = null,
        bool ending = false)
    {
        Require(bytes.Length <= limit);
        await _sendGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_presentationEnding || (allowed is not null && !allowed())) return;
            // Serialize the last record with all producers, including relay-local audio.
            if (ending) _presentationEnding = true;
            // Cancelling a send aborts the whole socket: the viewer would get neither a denial's reason nor a close.
            // A record that has started leaving gets a short time to finish after the view has ended.
            token.ThrowIfCancellationRequested();
            using var deadline = new CancellationTokenSource(HttpResponseWriter.NetworkWriteTimeout);
            using var ended = token.UnsafeRegister(static state =>
                ((CancellationTokenSource)state!).CancelAfter(TimeSpan.FromSeconds(2)), deadline);
            await _socket!.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, deadline.Token).ConfigureAwait(false);
        }
        finally { _sendGate.Release(); }
    }

    private async Task EndPresentationAsync()
    {
        await SendSessionBytesAsync(JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "ending", viewGeneration = _generation, reason = "presentation",
        }), Limit, _sessionToken, ending: true).ConfigureAwait(false);

        // Reuse the one outstanding receive. Ignore in-flight input, which is neither
        // a close nor a reason to restart the deadline.
        var timeout = Task.Delay(SessionShape.CloseLimit, _sessionToken);
        while (_sessionRead is { } read)
        {
            if (await Task.WhenAny(timeout, read).ConfigureAwait(false) == timeout
                || await read.ConfigureAwait(false) is null) return;
            _ = ReadControlAsync();
        }
    }

    private Task DenyAsync(string key, string? code = null)
    {
        _denied = true;
        var reason = _minor1 ? RefusalText(code, _sessionLanguage) : null;
        if (reason is null) code = null;
        var text = reason ?? _sessionLanguage.Text(key);
        return SendSessionAsync(new { type = "denied", viewGeneration = _generation, text, code }, _sessionToken);
    }

    private Task AttemptAsync() => SendSessionAsync(new
    {
        type = "attempt", viewGeneration = _generation, attemptId = _sessionJoin!.Attempt,
    }, _sessionToken);

    // The attempt belongs to the public host, but its picture can move to another stream.
    private string? Presented(JsonElement record)
    {
        var named = record.TryGetProperty("streamId", out _);
        Exact(record, named ? ["type", "viewGeneration", "attemptId", "streamId"]
            : ["type", "viewGeneration", "attemptId"]);
        Require(!_isHeadlessClient && _sessionJoin is not null
            && record.GetProperty("attemptId").GetString() == _sessionJoin.Attempt);
        Require(named ? _streamIdentity : !_streamIdentity || !_profile);
        var streamId = named ? StreamId(record) : null;
        var fixture = _rendererSwapHost as ISessionFixture;
        if (!_presented)
        {
            _presented = true;
            if (ConnectionRegistry.Shared.Presented(_session!.Id, _sessionJoin!.Attempt))
                fixture?.Presented();
            if (streamId is null) fixture?.PictureReceived(null);
        }
        if (streamId is null || streamId == _receiptStream) return null;
        _receiptStream = streamId;
        fixture?.PictureReceived(streamId);
        return _profile ? streamId : null;
    }

    private string MessageType(JsonElement record)
    {
        Require(Counter(record, "viewGeneration") == _generation);
        var type = record.GetProperty("type").GetString()!;
        if (type == "leave") Exact(record, "type", "viewGeneration");
        return type;
    }

    private async Task RunSessionAsync(WebSocket socket, BrowserSessionHandle session, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _sessionToken = stop.Token;
        try
        {
            if (await ReadAsync(socket, stop.Token).ConfigureAwait(false) is not { } join) return;
            _generation = Counter(join, "viewGeneration");
            if (join.TryGetProperty("minor", out var minor) && minor.ValueKind == JsonValueKind.Number
                && minor.TryGetInt32(out var requestedMinor) && requestedMinor == 1
                && join.TryGetProperty("lang", out var lang) && lang.ValueKind == JsonValueKind.String)
                _sessionLanguage = SessionLanguage.Select(lang.GetString());
            if (!_isSecure && join.GetProperty("layer").GetString() == "A")
            {
                _ = ReadControlAsync();
                await DenyAsync("refusal_https").ConfigureAwait(false);
                return;
            }
            var name = Join(join);
            _minor1 = join.TryGetProperty("minor", out _);
            _sessionAspect = join.TryGetProperty("aspect", out var aspect) ? aspect.GetDouble() : null;
            _asksWebTransport = join.TryGetProperty("webTransport", out _);
            _asksAudio = join.TryGetProperty("audio", out _);
            _dragContinuity = join.TryGetProperty("dragContinuity", out _);
            _streamIdentity = join.TryGetProperty("streamIdentity", out _);
            _prediction = join.GetProperty("layer").GetString() == "A";
            _profile = _prediction || join.GetProperty("layer").GetString() == "B";
            _hostShaders = join.GetProperty("shaderMode").GetString() == HostShaders;
            _presentationPageId = (_profile ? SessionRenderer.ProfilePagePrefix : SessionRenderer.PagePrefix) + _id.ToString("N")
                + (_hostShaders ? SessionRenderer.HostShadersSuffix : "");
            // A seat's game already runs, and the host passes this record on after its own: only the picture is
            // left, so the viewer's steps do not go back.
            await SendSessionAsync(SessionProgress("progress_start", _isHeadlessClient
                    ? BrowserJoinProgressStages.LoadingView : BrowserJoinProgressStages.Connecting), stop.Token)
                .ConfigureAwait(false);
            // Keep reading through cold launch. A leave or a broken link must cancel the actual allocation
            // and drain its callbacks before AcceptCore releases the slot.
            var next = ReadControlAsync();
            if (_minor1)
            {
                var deciding = SessionTouch.WaitForDecisionAsync(stop.Token);
                if (!deciding.IsCompleted && await Task.WhenAny(next, deciding).ConfigureAwait(false) == next)
                {
                    stop.Cancel();
                    try { await deciding.ConfigureAwait(false); } catch (OperationCanceledException) { }
                    return;
                }
                if (!await deciding.ConfigureAwait(false))
                {
                    await DenyAsync("refusal_starting").ConfigureAwait(false);
                    return;
                }
            }
            if (!_isHeadlessClient)
            {
                _headlessManager?.BeginSessionClaim(session.Id);
                var pickedSeat = join.TryGetProperty("seatId", out var requested)
                    ? MirrorSeatNetIds.ToPlayerId(SessionProfile.Seats[requested.GetString()!]) : null;
                var joining = RunJoinAsync(session, new("join", "session", name, PlayerId: pickedSeat,
                    RendererProtocol: 2), stop.Token, join.TryGetProperty("playerId", out var player) ? player.GetString() : null);
                if (await Task.WhenAny(next, joining).ConfigureAwait(false) == next)
                {
                    stop.Cancel();
                    try { await joining.ConfigureAwait(false); } catch (OperationCanceledException) { }
                    return;
                }
                await joining.ConfigureAwait(false);
                if (_sessionJoin is not { Rejection: null, Attempt.Length: > 0 } route)
                {
                    await DenyAsync("refusal_place",
                        _sessionJoin?.Rejection).ConfigureAwait(false);
                    return;
                }
                if (!route.Direct)
                {
                    await RelaySessionAsync(route.Path, join, next, stop).ConfigureAwait(false);
                    return;
                }
            }
            await RunLocalViewAsync(next, stop).ConfigureAwait(false);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            if (_generation != 0 && !stop.IsCancellationRequested && socket.State == WebSocketState.Open)
                await DenyAsync("refusal_invalid").ConfigureAwait(false);
        }
        finally
        {
            _webTransportEntry?.Dispose();
            // Godot discards pending packets if it reads a close frame in the same poll.
            // Let a denied viewer close first, reusing the one outstanding receive.
            if (_denied && _sessionRead is { IsCompleted: false } read && socket.State == WebSocketState.Open)
                await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(2), stop.Token)).ConfigureAwait(false);
            if (!stop.IsCancellationRequested && socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await CloseBoundedAsync(socket, WebSocketCloseStatus.NormalClosure, "closed", token).ConfigureAwait(false);
            }
            stop.Cancel();
        }
    }

    // The host retains the join and its receipt. The owning seat accepts the same control protocol
    // through the existing private transport and alone performs the game-thread work.
    private async Task RelaySessionAsync(string? path, JsonElement join, Task<JsonElement?> next, CancellationTokenSource stop)
    {
        const string prefix = "/ws?seat=";
        if (_headlessManager is not { } manager || path?.StartsWith(prefix, StringComparison.Ordinal) != true
            || !manager.TryResolveSeatRelay(path[prefix.Length..], out var pipe, out var credential))
        {
            await DenyAsync("refusal_picture").ConfigureAwait(false);
            return;
        }
        var route = path[prefix.Length..];
        bool Current() => manager.OwnsSessionRoute(_session!.Id, route);
        Require(Current());
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        WebSocket seat;
        try { seat = await SeatBrowserPipe.ConnectSessionAsync(pipe, credential, _isSecure, deadline.Token).ConfigureAwait(false); }
        catch (Exception e) when (!stop.IsCancellationRequested && e is IOException or TimeoutException or OperationCanceledException)
        {
            await DenyAsync("refusal_picture").ConfigureAwait(false);
            return;
        }
        using (seat)
        {
            if (!Current()) return;
            // The relay uses the same selected language, without forwarding an unrecognized tag.
            if (join.TryGetProperty("lang", out _))
            {
                var seatJoin = JsonObject.Create(join)!;
                seatJoin["lang"] = _sessionLanguage.Tag;
                await Send(JsonSerializer.SerializeToUtf8Bytes(seatJoin)).ConfigureAwait(false);
            }
            else await Forward(join).ConfigureAwait(false);
            var reply = ReadAsync(seat, stop.Token, _profile);
            bool streaming = false, allowed = false, track = false;
            // The host's demand for the seat's sound. It ends with this relay, whatever ends it; access does not.
            await using var listening = _asksAudio
                ? new SessionListening(this, token => track
                    ? GrcStreamAudio.SubscribeAsync(route,
                        connect => SeatBrowserPipe.ConnectAudioLinkAsync(pipe, credential, connect), token)
                    : null, stop.Token)
                : null;
            var picks = new Dictionary<uint, (SessionSelection Pick, bool Authorized)>();
            var seatSettings = new SeatSettingsRelay();
            while (Current())
            {
                if (await Task.WhenAny(reply, next).ConfigureAwait(false) == reply)
                {
                    if (await reply.ConfigureAwait(false) is not { } message || !Current()) return;
                    var type = MessageType(message);
                    if (type == "ending")
                    {
                        Require(_sessionAspect.HasValue && message.GetProperty("reason").GetString() == "presentation");
                        manager.ReservePresentationReturn(_session!.Id, route);
                        await EndPresentationAsync().ConfigureAwait(false);
                        await CloseBoundedAsync(seat, WebSocketCloseStatus.NormalClosure, "closed", stop.Token).ConfigureAwait(false);
                        return;
                    }
                    if (type == "stream")
                    {
                        Require(!streaming && message.GetProperty("descriptor").GetProperty("resourceBase").GetString()
                            == "/render-stream/" + route);
                        streaming = true;
                        track = message.GetProperty("descriptor").TryGetProperty("audio", out _);
                    }
                    var end = false;
                    if (type == "access")
                    {
                        allowed = message.GetProperty("allowed").GetBoolean();
                        if (!allowed) { _choices.Clear(); picks.Clear(); seatSettings.Forget(); }
                    }
                    if (type == "choices")
                    {
                        if (_profile && allowed)
                        {
                            var grant = _choices.Publish(_generation, AvailableSessionSeats(), Environment.TickCount64,
                                Counter(message, "revision"));
                            await SendSessionAsync(grant, stop.Token).ConfigureAwait(false);
                        }
                    }
                    else if (type == "seat" && _minor1)
                    {
                        // Only the public host owns the picker. A relaunched seat has a new
                        // route and still belongs to the same player.
                        var record = JsonObject.Create(message)!;
                        record["playerId"] = _sessionPlayerId;
                        await SendSessionAsync(record, stop.Token).ConfigureAwait(false);
                    }
                    else if (type == "objects")
                    {
                        if (_profile && allowed)
                            await SendSessionBytesAsync(Encoding.UTF8.GetBytes(message.GetRawText()), ObjectLimit, stop.Token)
                                .ConfigureAwait(false);
                    }
                    else if (type == "result" && picks.Remove(Counter(message, "requestId"), out var pending))
                    {
                        end = allowed && pending.Authorized && Authorized(pending.Pick)
                            && message.GetProperty("outcome").GetString() == "ok";
                        await SendSessionAsync(new { type = "result", viewGeneration = _generation,
                            requestId = Counter(message, "requestId"), outcome = end ? "ok" : "refused",
                            hostFrame = uint.MaxValue }, stop.Token).ConfigureAwait(false);
                    }
                    else if (type == "settings")
                    {
                        if (seatSettings.Told(message, _profile, _minor1) is { } told)
                            await SendSessionAsync(told, stop.Token).ConfigureAwait(false);
                        foreach (var request in seatSettings.Waiting()) await Send(request).ConfigureAwait(false);
                    }
                    else await SendSessionAsync(type == "stream"
                            ? HostedStream(message, route, manager.SeatHubPort(route),
                                () => manager.SeatExposesWebTransport(route))
                            : message, stop.Token).ConfigureAwait(false);
                    if (end) return;
                    if (type == "denied") { _denied = true; return; }
                    if (type == "stream") await AttemptAsync().ConfigureAwait(false);
                    reply = ReadAsync(seat, stop.Token, _profile);
                }
                else
                {
                    if (await next.ConfigureAwait(false) is not { } record || !Current()) return;
                    var type = MessageType(record);
                    if (type == "firstFrame")
                    {
                        Require(streaming);
                        if (Presented(record) is { } streamId)
                            await Send(JsonSerializer.SerializeToUtf8Bytes(new
                            {
                                type = "picture", viewGeneration = _generation, streamId,
                            })).ConfigureAwait(false);
                    }
                    else if (type == "audio" && listening is not null)
                    {
                        Require(streaming);
                        listening.Ask(Listening(record));
                    }
                    else if (type == "aspect")
                    {
                        Require(streaming);
                        _sessionAspect = Aspect(record, _minor1);
                        await Forward(record).ConfigureAwait(false);
                    }
                    else
                    {
                        Require(type is "leave" or "settings" or "input" or "fallback");
                        if (type == "fallback")
                        {
                            Downgrade(record);
                            if (!_profile) seatSettings.Forget();
                        }
                        if (_profile && type == "input" && Selection(record) is { Kind: "seat" } pick)
                            Require(picks.Count < 64 && picks.TryAdd(Counter(record, "requestId"),
                                (pick, allowed && Authorized(pick))));
                        if (type == "settings" && _minor1 && _profile)
                        {
                            // The seat's process may declare more than the profile this viewer was given.
                            _ = Settings(record, profile: true, SessionTouch.SettingKeys, [], [], minor1: true);
                            if (seatSettings.Request(record) is { } request) await Send(request).ConfigureAwait(false);
                        }
                        else await Forward(record).ConfigureAwait(false);
                        if (type == "leave") return;
                    }
                    next = ReadControlAsync();
                }
            }
        }

        Task Forward(JsonElement record) => Send(Encoding.UTF8.GetBytes(record.GetRawText()));
        Task Send(byte[] bytes) => seat.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, stop.Token);
    }

    // The host's word on a stream record's webTransport member. The seat's certificate hash is trusted, its port is
    // not: forwarding goes only to the port the host gave the seat.
    private object HostedStream(JsonElement message, string route, int? hubPort, Func<bool> exposed)
    {
        if (!message.GetProperty("descriptor").TryGetProperty("webTransport", out var member)) return message;
        var mode = _asksWebTransport ? _offeredWebTransport?.Invoke() : null;
        if (mode == SessionWebTransportMode.Seat && exposed()) return message;
        var record = JsonObject.Create(message)!;
        var described = record["descriptor"]!.AsObject();
        if (mode == SessionWebTransportMode.Shared && hubPort is { } port
            && member.GetProperty("port").TryGetInt32(out var stated) && stated == port
            && _forwardWebTransport?.Invoke(route, port, _remoteAddress) is { } forwarded)
        {
            _webTransportEntry = forwarded.Entry;
            described["webTransport"]!["port"] = forwarded.Port;
        }
        else described.Remove("webTransport");
        return record;
    }
}
