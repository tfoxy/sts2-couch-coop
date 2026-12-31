using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Session;

// dotnet run --no-build --project tests/CouchCoop.Mod.Tests -- session-shape-client http://127.0.0.1:13337 Alex 2.3@1000 1.8@3000 2.3@5000
// Each ratio is held for the given milliseconds. Start the schedule on the first picture.
// This sink measures arrival of complete transactions, including across attempts. It does no drawing.
internal sealed class SessionShapeClient(TextWriter output)
{
    private static readonly JsonSerializerOptions JoinJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly Stopwatch _clock = new();
    private TimeSpan? _last;
    private readonly byte[] _buffer = new byte[16 * 1024 * 1024];
    private TimeSpan _longest;
    private TimeSpan _gapStart;
    private int _pictures;

    private void Picture()
    {
        var now = _clock.Elapsed;
        if (_last is { } last && now - last > _longest)
        {
            _longest = now - last;
            _gapStart = last;
        }
        _last = now;
        _pictures++;
    }

    private void Log(string message) => output.WriteLine($"{_clock.ElapsedMilliseconds} ms  {message}");

    private static (double Aspect, int Milliseconds) Shape(string value)
    {
        if (value.Split('@') is [var ratio, var duration]
            && double.TryParse(ratio, NumberStyles.Float, CultureInfo.InvariantCulture, out var aspect)
            && SessionShape.IsValidAspect(aspect) && int.TryParse(duration, out var ms) && ms > 0)
            return (aspect, ms);
        throw new ArgumentException("Expected aspect@milliseconds, with aspect from 0.25 through 5.");
    }

    internal async Task RunAsync(string[] args, CancellationToken token)
    {
        if (args is not [var address, var player, .. var steps] || steps.Length == 0
            || !Uri.TryCreate(address, UriKind.Absolute, out var origin) || origin.Scheme is not ("http" or "https"))
            throw new ArgumentException("Usage: session-shape-client http[s]://HOST:PORT PLAYER-ID-OR-NAME ASPECT@MS [ASPECT@MS ...]");
        var shapes = steps.Select(Shape).ToArray();
        using var http = new HttpClient { BaseAddress = origin };
        var offer = await http.GetFromJsonAsync<JsonElement>("/client/session/offer.json?minor=1", token);
        if (offer.GetProperty("minor").GetInt32() != 1 || !offer.GetProperty("aspect").GetBoolean())
            throw new InvalidOperationException("Host does not offer picture shape.");
        var shaderMode = offer.TryGetProperty("hostShaders", out var host) && host.GetBoolean() ? "host" : "parametersOnly";
        // A name-only join can allocate a place. Make that choice explicit, including on a host with no roster.
        string? playerId = null;
        string? name;
        if (player.StartsWith("name:", StringComparison.Ordinal)) name = player[5..];
        else
        {
            var list = await http.GetFromJsonAsync<JsonElement>(SessionPlayers.Path, token);
            var rows = list.GetProperty("players").EnumerateArray().Where(row =>
                row.GetProperty("id").GetString() == player || row.GetProperty("name").GetString() == player).ToArray();
            if (rows.Length != 1 || !rows[0].GetProperty("joinable").GetBoolean())
                throw new InvalidOperationException("Select one joinable player by id or name, or use name:NAME for a name-only join.");
            name = rows[0].GetProperty("name").GetString();
            playerId = rows[0].GetProperty("id").GetString();
        }
        var ws = new UriBuilder(origin) { Scheme = origin.Scheme == "https" ? "wss" : "ws", Port = origin.Port }.Uri;

        _clock.Start();
        var step = 0;
        Task? hold = null;
        var generation = 1;
        while (await AttemptAsync(generation)) generation++;
        Log(FormattableString.Invariant($"longest picture gap {_longest.TotalMilliseconds:F1} ms at {_gapStart.TotalMilliseconds:F1} ms across {_pictures} pictures"));

        async Task<bool> AttemptAsync(int viewGeneration)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromSeconds(60));
            var stop = attempt.Token;
            using var control = new ClientWebSocket();
            using var stream = new ClientWebSocket();
            using var pictures = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var aspect = shapes[step].Aspect;
            Log(FormattableString.Invariant($"{(viewGeneration == 1 ? "join" : "rejoin")} {viewGeneration} aspect {aspect}"));
            await control.ConnectAsync(new Uri(ws, SessionWire.Control), stop);
            await SendAsync(control, new { type = "join", name, playerId, minor = 1, layer = "C", viewGeneration,
                sessionVersion = 1, streamVersion = 24, shaderMode, aspect }, stop, JoinJson);

            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? receiving = null;
            string? attemptId = null;
            var ready = false;
            var next = SessionWire.ReadAsync(control, stop);
            try
            {
                while (true)
                {
                    var signal = ready ? hold! : attemptId is null ? next : first.Task;
                    await Task.WhenAny(next, signal, receiving ?? next);
                    if (next.IsCompleted)
                    {
                        var record = await next ?? throw new IOException("Control closed without ending.");
                        if (record.GetProperty("viewGeneration").GetInt32() != viewGeneration)
                            throw new IOException("Unexpected view generation.");
                        var type = record.GetProperty("type").GetString();
                        switch (type)
                        {
                            case "denied": throw new IOException(record.GetProperty("text").GetString());
                            case "seat":
                                var selected = record.GetProperty("playerId").GetString();
                                if (playerId is not null && selected != playerId)
                                    throw new IOException("Host selected a different player.");
                                playerId = selected;
                                break;
                            case "attempt":
                                attemptId = record.GetProperty("attemptId").GetString();
                                break;
                            case "stream":
                                receiving = PicturesAsync(stream, ws, record.GetProperty("descriptor"), first, pictures.Token);
                                break;
                            case "ending":
                                var reason = record.GetProperty("reason").GetString();
                                Log($"ending {viewGeneration} {reason}");
                                if (reason != "presentation") throw new IOException("Unexpected ending.");
                                // The host may retire this stream as soon as it sees our control close.
                                pictures.Cancel();
                                attempt.CancelAfter(TimeSpan.FromSeconds(5));
                                await control.CloseAsync(WebSocketCloseStatus.NormalClosure, "received", stop);
                                return true;
                        }
                        next = SessionWire.ReadAsync(control, stop);
                    }
                    else if (receiving is { IsCompleted: true }) await receiving;
                    else if (!ready)
                    {
                        ready = true;
                        attempt.CancelAfter(Timeout.InfiniteTimeSpan);
                        await SendAsync(control, new { type = "firstFrame", viewGeneration, attemptId }, stop);
                        hold ??= Task.Delay(shapes[step].Milliseconds, token);
                    }
                    else if (step + 1 < shapes.Length)
                    {
                        var change = shapes[++step];
                        if (change.Aspect != aspect)
                        {
                            aspect = change.Aspect;
                            Log(FormattableString.Invariant($"aspect {aspect}"));
                            await SendAsync(control, new { type = "aspect", viewGeneration, aspect }, stop);
                        }
                        hold = Task.Delay(change.Milliseconds, token);
                    }
                    else
                    {
                        pictures.Cancel();
                        await SendAsync(control, new { type = "leave", viewGeneration }, stop);
                        attempt.CancelAfter(TimeSpan.FromSeconds(5));
                        while (await next is not null) next = SessionWire.ReadAsync(control, stop);
                        return false;
                    }
                }
            }
            finally
            {
                attempt.Cancel();
                if (receiving is not null)
                {
                    try { await receiving; }
                    catch (OperationCanceledException) when (pictures.IsCancellationRequested) { }
                }
            }
        }
    }

    private static Task SendAsync(ClientWebSocket socket, object message, CancellationToken token, JsonSerializerOptions? options = null)
        => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, options), WebSocketMessageType.Text, true, token);

    private async Task PicturesAsync(ClientWebSocket stream, Uri ws, JsonElement descriptor,
        TaskCompletionSource first, CancellationToken token)
    {
        var size = descriptor.GetProperty("presentation");
        var w = size[0].GetInt32();
        var h = size[1].GetInt32();
        Log($"size {w}x{h}");
        var path = descriptor.GetProperty("url").GetString()!;
        if (descriptor.GetProperty("protocol").GetInt32() != 24 || !path.StartsWith("/render-stream/", StringComparison.Ordinal))
            throw new IOException("Expected a render-stream/24 relay.");
        stream.Options.AddSubProtocol("render-stream.24");
        await stream.ConnectAsync(new Uri(ws, path), token);
        await SendAsync(stream, new
        {
            type = "hello", protocol = "render-stream/24", receiver = "shape-client", receiver_kind = "native",
            credit_stage = "applied", credit_window = 2, inbound_buffer_bytes = _buffer.Length,
            token = descriptor.GetProperty("token").GetString(), manifest_sha256 = (string?)null,
            presentation_backing_w = w, presentation_backing_h = h, presentation_css_w = w, presentation_css_h = h,
            dpr_milli = 1000, texture_encodings = "decoded", gpu_formats = "none",
        }, token);

        string? streamId = null;
        while (true)
        {
            int length = 0;
            ValueWebSocketReceiveResult part;
            do
            {
                part = await stream.ReceiveAsync(_buffer.AsMemory(length), token);
                if (part.MessageType != WebSocketMessageType.Binary) throw new IOException("Picture stream interrupted.");
                length += part.Count;
                if (length == _buffer.Length && !part.EndOfMessage) throw new IOException("Oversized picture.");
            } while (!part.EndOfMessage);
            var message = _buffer.AsMemory(0, length);
            if (streamId is null)
            {
                if (!message.Span.StartsWith("GRSO\r\n\u001a\n"u8)) throw new IOException("Missing stream header.");
                message = message[8..];
            }
            if (BinaryPrimitives.ReadUInt32LittleEndian(message.Span) != message.Length - 4)
                throw new IOException("Unexpected stream record length.");
            var metadata = BinaryPrimitives.ReadInt32LittleEndian(message.Span[4..]);
            using var document = JsonDocument.Parse(message.Slice(8, metadata));
            var record = document.RootElement;
            if (streamId is null)
            {
                if (record.GetProperty("type").GetString() != "session" || record.GetProperty("protocol").GetString() != "render-stream/24")
                    throw new IOException("Expected a render-stream/24 session.");
                streamId = record.GetProperty("stream").GetProperty("stream_id").GetString();
                continue;
            }
            if (record.GetProperty("type").GetString() != "transaction") continue;
            Picture();
            first.TrySetResult();
            var seq = record.GetProperty("seq").GetInt64();
            await SendAsync(stream, new { type = "ack", stream_id = streamId, seq, stage = "applied", t_us = _clock.Elapsed.Ticks / 10 }, token);
        }
    }
}
