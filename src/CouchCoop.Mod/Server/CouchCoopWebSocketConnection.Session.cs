using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Connections;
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
}

public sealed partial class CouchCoopWebSocketConnection
{
    private sealed record SessionJoin(string Attempt, bool Direct, string? Path, string? Rejection);
    private bool _layered;
    private uint _generation;
    private CancellationToken _sessionToken;
    private SessionJoin? _sessionJoin;
    private bool _presented;
    private bool _denied;
    private Task<JsonElement?>? _sessionRead;

    private Task<JsonElement?> ReadControlAsync() => _sessionRead = ReadAsync(_socket!, _sessionToken);

    private async Task SendSessionAsync(object message, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, BrowserJson.Options);
        Require(bytes.Length <= Limit);
        await _sendGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(HttpResponseWriter.NetworkWriteTimeout);
            await _socket!.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, deadline.Token).ConfigureAwait(false);
        }
        finally { _sendGate.Release(); }
    }

    private Task DenyAsync(string text)
    {
        _denied = true;
        return SendSessionAsync(new { type = "denied", viewGeneration = _generation, text }, _sessionToken);
    }

    private Task AttemptAsync() => SendSessionAsync(new
    {
        type = "attempt", viewGeneration = _generation, attemptId = _sessionJoin!.Attempt,
    }, _sessionToken);

    private void Presented(JsonElement record)
    {
        Exact(record, "type", "viewGeneration", "attemptId");
        Require(_sessionJoin is not null && record.GetProperty("attemptId").GetString() == _sessionJoin.Attempt);
        if (_presented) return;
        _presented = true;
        if (ConnectionRegistry.Shared.Presented(_session!.Id, _sessionJoin!.Attempt))
            (_rendererSwapHost as ISessionFixture)?.Presented();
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
            var name = Join(join);
            await SendSessionAsync(new { type = "progress", viewGeneration = _generation, text = "Joining" }, stop.Token)
                .ConfigureAwait(false);
            // Keep reading through cold launch. A leave or a broken link must cancel the actual allocation
            // and drain its callbacks before AcceptCore releases the slot.
            var next = ReadControlAsync();
            if (!_isHeadlessClient)
            {
                _headlessManager?.BeginSessionClaim(session.Id);
                var joining = RunJoinAsync(session, new("join", "session", name, RendererProtocol: 2), stop.Token);
                if (await Task.WhenAny(next, joining).ConfigureAwait(false) == next)
                {
                    stop.Cancel();
                    try { await joining.ConfigureAwait(false); } catch (OperationCanceledException) { }
                    return;
                }
                await joining.ConfigureAwait(false);
                if (_sessionJoin is not { Rejection: null, Attempt.Length: > 0 } route)
                {
                    await DenyAsync("The host could not assign this seat.").ConfigureAwait(false);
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
                await DenyAsync("Invalid session request or unavailable view.").ConfigureAwait(false);
        }
        finally
        {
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
            await DenyAsync("The seat stream relay is unavailable.").ConfigureAwait(false);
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
            await DenyAsync("The seat control relay is unavailable.").ConfigureAwait(false);
            return;
        }
        using (seat)
        {
            if (!Current()) return;
            await Forward(join).ConfigureAwait(false);
            var reply = ReadAsync(seat, stop.Token);
            bool streaming = false;
            while (Current())
            {
                if (await Task.WhenAny(reply, next).ConfigureAwait(false) == reply)
                {
                    if (await reply.ConfigureAwait(false) is not { } message || !Current()) return;
                    var type = MessageType(message);
                    if (type == "stream")
                    {
                        Require(!streaming && message.GetProperty("descriptor").GetProperty("resourceBase").GetString()
                            == "/render-stream/" + route);
                        streaming = true;
                    }
                    await SendSessionAsync(message, stop.Token).ConfigureAwait(false);
                    if (type == "denied") { _denied = true; return; }
                    if (type == "stream") await AttemptAsync().ConfigureAwait(false);
                    reply = ReadAsync(seat, stop.Token);
                }
                else
                {
                    if (await next.ConfigureAwait(false) is not { } record || !Current()) return;
                    var type = MessageType(record);
                    if (type == "firstFrame")
                    {
                        Require(streaming);
                        Presented(record);
                    }
                    else
                    {
                        Require(type is "leave" or "settings" or "input");
                        await Forward(record).ConfigureAwait(false);
                        if (type == "leave") return;
                    }
                    next = ReadControlAsync();
                }
            }
        }

        Task Forward(JsonElement record) => seat.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(record.GetRawText())),
            WebSocketMessageType.Text, true, stop.Token);
    }
}
