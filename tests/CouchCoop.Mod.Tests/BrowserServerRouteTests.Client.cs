using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Protocol;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    // On connect the server sends exactly one `session` reply and nothing else.
    private static async Task<JsonElement> DrainConnectAsync(ClientWebSocket socket)
    {
        using var session = JsonDocument.Parse(await ReadWsMessageAsync(socket));
        return session.RootElement.Clone();
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(25);
        }

        return condition();
    }

    /// <summary>
    /// Assert that NO `scene-delta` reaches this socket — the central invariant.
    /// <para>
    /// Deliberately not a timed-out read: cancelling <c>ClientWebSocket.ReceiveAsync</c> ABORTS the connection, so
    /// that technique can only ever be the last thing done to a socket. Instead: settle (anything the server meant
    /// to send is written by then), then fence with a `ping` and read up to the matching `pong`, failing on any
    /// `scene-delta` seen along the way. Unrelated frames (a re-sent `session`) are skipped, and the socket stays
    /// usable for the rest of the suite.
    /// </para>
    /// </summary>
    private static async Task AssertNoSceneDeltaAsync(ClientWebSocket socket, string label, int settleMs = 400)
    {
        await Task.Delay(settleMs);
        var fence = Environment.TickCount64 % 1_000_000;
        var ping = Encoding.UTF8.GetBytes($"{{\"type\":\"ping\",\"t0\":{fence}}}");
        await socket.SendAsync(ping, WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);

        using var cancellationSource = new CancellationTokenSource(5000);
        while (true)
        {
            using var document = JsonDocument.Parse(await ReadWsMessageAsync(socket, cancellationSource.Token));
            var type = document.RootElement.GetProperty("type").GetString();
            Expect(type != "scene-delta", label);
            if (type == "pong")
            {
                return;
            }
        }
    }

    private static async Task SendWatchAsync(ClientWebSocket socket, bool on)
    {
        var bytes = Encoding.UTF8.GetBytes($"{{\"type\":\"watch\",\"on\":{(on ? "true" : "false")}}}");
        await socket.SendAsync(bytes, WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
    }

    private static async Task SendSceneAckAsync(ClientWebSocket socket)
    {
        var bytes = Encoding.UTF8.GetBytes("{\"type\":\"scene-ack\"}");
        await socket.SendAsync(bytes, WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
    }

    // Poll for the scene observer reaching the expected subscription state (connection teardown and gate flips are
    // both asynchronous on the server side).
    private static Task<bool> WaitForSceneSubscriptionAsync(
        RecordingSpirectlRuntime runtime,
        bool active,
        int timeoutMs = 5000)
        => WaitForAsync(() => runtime.SceneSubscriptionActive == active, timeoutMs);

    private static async Task<JsonElement> SendJoinAsync(ClientWebSocket socket, string requestId, string name, string? playerId = null)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "join", requestId, name, playerId }, BrowserJson.Options));
        await socket.SendAsync(bytes, WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
        // Every connection now streams the scene by default, and the roster observer re-sends `session` envelopes
        // on roster changes, so both a `scene-delta` and an unsolicited `session` (requestId "session") can land
        // between the join request and its reply. Correlate on the REQUEST ID rather than assuming ordering.
        using var document = JsonDocument.Parse(await ReadCorrelatedReplyAsync(socket, requestId));
        return document.RootElement.Clone();
    }

    // A client's CloseAsync completes when the server's close ACK is received, which happens BEFORE the server's
    // receive-loop teardown (`finally`, then the session handle's disposal) releases the identity. So the browser
    // roster is only eventually consistent after a socket closes: a fresh observer connecting immediately can still
    // read the departing player as connected (or a lobby-only identity as present). Poll fresh throwaway observers
    // until the roster settles to the expected shape, so the follow-up connect+assert reads a stable roster
    // deterministically.
    private static async Task WaitForRosterAsync(Uri baseUri, Func<JsonElement, bool> settled, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            using var probe = new ClientWebSocket();
            await probe.ConnectAsync(new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri, CancellationToken.None);
            var session = await DrainConnectAsync(probe);
            await CloseWebSocketSilentlyAsync(probe);

            bool ok;
            try
            {
                ok = settled(session);
            }
            catch (InvalidOperationException)
            {
                // A `.First(...)` roster lookup missed — the player isn't listed yet; treat as not-settled and retry.
                ok = false;
            }

            if (ok)
            {
                return;
            }

            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException("Timed out waiting for the browser roster to settle after a socket close.");
            }

            await Task.Delay(25);
        }
    }

    private static int PlayerConnectionCount(JsonElement state, string name)
        => state.GetProperty("players").EnumerateArray()
            .First(player => player.GetProperty("name").GetString() == name)
            .GetProperty("connectionCount").GetInt32();

    private static bool PlayerDisconnected(JsonElement state, string name)
        => state.GetProperty("players").EnumerateArray()
            .First(player => player.GetProperty("name").GetString() == name)
            .GetProperty("disconnected").GetBoolean();

    private static async Task<HttpProbeResponse> GetAsync(Uri baseUri, string path, params (string Name, string Value)[] extraHeaders)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, baseUri.Port);
        await using var stream = client.GetStream();
        var extra = string.Concat(extraHeaders.Select(header => $"{header.Name}: {header.Value}\r\n"));
        var request = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: 127.0.0.1:{baseUri.Port}\r\n{extra}Connection: close\r\n\r\n");
        await stream.WriteAsync(request);

        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        var text = Encoding.UTF8.GetString(memory.ToArray());
        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var headerText = split >= 0 ? text[..split] : text;
        var body = split >= 0 ? text[(split + 4)..] : string.Empty;
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0)
            {
                headers[line[..colon]] = line[(colon + 1)..].Trim();
            }
        }

        return new HttpProbeResponse(lines.FirstOrDefault() ?? string.Empty, headers, body);
    }

    private static async Task<HttpProbeResponse> PostJsonAsync(Uri baseUri, string path, string body)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, baseUri.Port);
        await using var stream = client.GetStream();
        var bytes = Encoding.UTF8.GetBytes(body);
        var headers = Encoding.ASCII.GetBytes(
            $"POST {path} HTTP/1.1\r\nHost: 127.0.0.1:{baseUri.Port}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(headers);
        await stream.WriteAsync(bytes);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        var text = Encoding.UTF8.GetString(memory.ToArray());
        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var headerText = split >= 0 ? text[..split] : text;
        var responseBody = split >= 0 ? text[(split + 4)..] : string.Empty;
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        return new HttpProbeResponse(lines.FirstOrDefault() ?? string.Empty,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), responseBody);
    }

    private static async Task<HttpRawResponse> GetWebSocketUpgradeRawAsync(Uri baseUri, string path)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, baseUri.Port);
        await using var stream = client.GetStream();
        var request = Encoding.ASCII.GetBytes(
            $"GET {path} HTTP/1.1\r\nHost: 127.0.0.1:{baseUri.Port}\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");
        await stream.WriteAsync(request);

        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        var raw = memory.ToArray();
        var separator = IndexOfHeaderEnd(raw);
        var headerText = Encoding.ASCII.GetString(raw, 0, separator < 0 ? raw.Length : separator);
        var body = separator < 0 ? [] : raw[(separator + 4)..];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0)
            {
                headers[line[..colon]] = line[(colon + 1)..].Trim();
            }
        }

        return new HttpRawResponse(headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty, headers, body);
    }

    private static async Task<HttpRawResponse> GetRawAsync(Uri baseUri, string path, string method = "GET")
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, baseUri.Port);
        await using var stream = client.GetStream();
        var request = Encoding.ASCII.GetBytes($"{method} {path} HTTP/1.1\r\nHost: 127.0.0.1:{baseUri.Port}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(request);

        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        var raw = memory.ToArray();
        var separator = IndexOfHeaderEnd(raw);
        var headerText = Encoding.ASCII.GetString(raw, 0, separator < 0 ? raw.Length : separator);
        var body = separator < 0 ? [] : raw[(separator + 4)..];
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0)
            {
                headers[line[..colon]] = line[(colon + 1)..].Trim();
            }
        }

        return new HttpRawResponse(lines.FirstOrDefault() ?? string.Empty, headers, body);
    }

    private static int IndexOfHeaderEnd(byte[] data)
    {
        for (var i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] == (byte)'\r' && data[i + 1] == (byte)'\n' && data[i + 2] == (byte)'\r' && data[i + 3] == (byte)'\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static Task<string> ReadWsMessageAsync(ClientWebSocket socket)
        => ReadWsMessageAsync(socket, CancellationToken.None);

    private static async Task<string> ReadWsMessageAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var memory = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return Encoding.UTF8.GetString(memory.ToArray());
            }

            memory.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(memory.ToArray());
            }
        }
    }

    private static async Task<string?> TryReadWsMessageAsync(ClientWebSocket socket, int timeoutMs)
    {
        using var cancellationSource = new CancellationTokenSource(timeoutMs);
        try
        {
            return await ReadWsMessageAsync(socket, cancellationSource.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task CloseWebSocketSilentlyAsync(ClientWebSocket socket)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived or WebSocketState.CloseSent)
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (WebSocketException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    // The frame answering ONE request. The host also pushes unsolicited frames on every connection (scene-delta
    // stream, and `session` re-sends carrying requestId "session"), so a reply must be matched by its request id.
    /// <summary>
    /// The TERMINAL reply to <paramref name="requestId"/>, skipping everything else on the socket.
    /// </summary>
    /// <remarks>
    /// Correlating on the request id alone is not enough, and this is not a harness detail: a `join` in flight
    /// also draws `join-progress` frames that echo THE SAME request id (JoinProgressTicker), deliberately — that
    /// id is how the browser attaches the host's running commentary to the join it is still waiting on. The
    /// first one lands before the answer does, so a reader that stops at "the ids match" returns the
    /// commentary and every assertion about the reply reads a frame that was never one. The client itself
    /// branches on `type`, which is why `join-progress` is kept out of `BrowserEnvelope` on the TypeScript side;
    /// this does the same. Harmless for the action replies that also come through here — nothing else on the
    /// wire shares a request id with its own answer.
    /// </remarks>
    private static async Task<string> ReadCorrelatedReplyAsync(ClientWebSocket socket, string requestId, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                throw new TimeoutException($"Timed out waiting for the session reply to '{requestId}'.");
            }

            var message = await TryReadWsMessageAsync(socket, (int)Math.Min(remaining, int.MaxValue)).ConfigureAwait(false)
                ?? throw new TimeoutException($"Timed out waiting for the session reply to '{requestId}'.");

            using var document = JsonDocument.Parse(message);
            if (document.RootElement.TryGetProperty("requestId", out var id)
                && id.GetString() == requestId
                && !IsProgressFrame(document.RootElement))
            {
                return message;
            }
        }

        static bool IsProgressFrame(JsonElement root)
            => root.TryGetProperty("type", out var type) && type.GetString() == "join-progress";
    }

    internal static async Task<string> ReadNextWsMessageOfTypeAsync(ClientWebSocket socket, string type, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                throw new TimeoutException($"Timed out waiting for websocket message type '{type}'.");
            }

            var message = await TryReadWsMessageAsync(socket, (int)Math.Min(remaining, int.MaxValue)).ConfigureAwait(false);
            if (message is null)
            {
                throw new TimeoutException($"Timed out waiting for websocket message type '{type}'.");
            }

            using var document = JsonDocument.Parse(message);
            if (document.RootElement.GetProperty("type").GetString() == type)
            {
                return message;
            }
        }
    }

    private static async Task<string> ReadNextSceneDeltaMatchingAsync(
        ClientWebSocket socket,
        Func<JsonElement, bool> matches,
        int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                throw new TimeoutException("Timed out waiting for matching scene-delta message.");
            }

            var message = await ReadNextWsMessageOfTypeAsync(socket, "scene-delta", (int)Math.Min(remaining, int.MaxValue)).ConfigureAwait(false);
            using var document = JsonDocument.Parse(message);
            if (matches(document.RootElement))
            {
                return message;
            }
        }
    }

    // Defensive read of the first upsert's local transform origin.x, or null when the delta has no such upsert
    // (e.g. an empty keyframe or an unrelated incremental delta). Lets a scene-delta matcher skip non-matching
    // frames instead of throwing KeyNotFoundException on a delta that omits the expected placement.
    private static double? TryReadFirstUpsertOriginX(JsonElement root)
    {
        if (!root.TryGetProperty("upserts", out var upserts)
            || upserts.ValueKind != JsonValueKind.Array
            || upserts.GetArrayLength() == 0)
        {
            return null;
        }

        return upserts[0].TryGetProperty("transform", out var transform)
            && transform.TryGetProperty("origin", out var origin)
            && origin.TryGetProperty("x", out var x)
            && x.ValueKind == JsonValueKind.Number
            ? x.GetDouble()
            : null;
    }

    private static async Task<JsonElement> SendActionAsync(ClientWebSocket socket, object envelope)
    {
        var json = JsonSerializer.Serialize(envelope, BrowserJson.Options);
        string? requestId;
        using (var request = JsonDocument.Parse(json))
        {
            requestId = request.RootElement.TryGetProperty("requestId", out var id) ? id.GetString() : null;
        }

        await socket.SendAsync(
            Encoding.UTF8.GetBytes(json),
            WebSocketMessageType.Text,
            WebSocketMessageFlags.EndOfMessage,
            CancellationToken.None);
        // Every connection streams the scene and receives unsolicited `session` re-sends, so the answer to this
        // request is not reliably the next frame — correlate on the request id.
        var message = requestId is null
            ? await ReadWsMessageAsync(socket)
            : await ReadCorrelatedReplyAsync(socket, requestId);
        using var document = JsonDocument.Parse(message);
        return document.RootElement.Clone();
    }

    private sealed record HttpProbeResponse(string StatusLine, IReadOnlyDictionary<string, string> Headers, string Body);

    private sealed record HttpRawResponse(string StatusLine, IReadOnlyDictionary<string, string> Headers, byte[] Body);
}
