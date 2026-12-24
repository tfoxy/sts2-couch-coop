using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CouchCoop.Mod.Server;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    // The host connecting a seat's viewer to the seat's capture itself. The reference for every answer is the pipe
    // path: the same request relayed through the seat.
    private static async Task AssertSeatStreamDirectAsync(RenderRelayFixture fixture)
    {
        var host = fixture.Host;
        var armToken = host.Token;
        void Reset()
        {
            host.OnStatusRead = null;
            host.State = "armed";
            host.ListenOverride = null;
            host.Token = armToken;
            fixture.OnRequest = null;
            fixture.HubOverride = null;
            fixture.HubEof = null;
            fixture.WebSocketEchoes = 1;
            fixture.Response = "websocket";
            fixture.Body = [];
            host.Arrivals.Clear();
            fixture.HubConnections = fixture.HubRequests = 0;
        }
        void OnRead(int read, Action change)
        {
            host.StatusReads = 0;
            host.OnStatusRead = count => { if (count == read) change(); };
        }
        void ReplaceArm() => host.Token = new string('f', 64);
        // The stream requests that reached the seat's pipe.
        int Relayed() => host.Arrivals.Count(path => path.StartsWith("/render-stream/", StringComparison.Ordinal));
        var route = host.RenderStreamSeatRoute!;
        var origins = new[] { CouchCoopWebOrigin.DefaultOrigin, null };

        // One request both ways, each from the same starting state.
        async Task<string> SameAsync(string label, string status, Action? arrange = null, int hubRequests = 0)
        {
            var answer = "";
            foreach (var origin in origins)
            {
                var request = StreamRequest(route, origin);
                Reset();
                arrange?.Invoke();
                var direct = Encoding.ASCII.GetString(await ViewerExchangeAsync(fixture, request));
                RelayExpect(Relayed() == 0, $"{label}: no stream request reaches the seat's pipe");
                RelayExpect(fixture.HubRequests == hubRequests, $"{label}: the hub got {fixture.HubRequests} requests");
                Reset();
                arrange?.Invoke();
                var piped = Encoding.ASCII.GetString(await PipePathAsync(fixture, request));
                RelayExpect(direct == piped, $"{label}, origin {origin ?? "none"}: direct\n{direct}\npipe\n{piped}");
                RelayExpect(direct.StartsWith($"HTTP/1.1 {status} ", StringComparison.Ordinal), $"{label}: {status}, got {direct}");
                answer = direct;
            }
            return answer;
        }

        // A stream: what the hub is sent and what the viewer gets back, with a frame sent along with the request.
        byte[] payload = [1, 255, 2];
        foreach (var origin in origins)
        {
            var request = StreamRequest(route, origin, "Authorization: Bearer test-token\r\n"
                + "Sec-WebSocket-Protocol: render-stream.24\r\nX-Viewer: kept\r\n");
            Reset();
            var direct = await ViewerExchangeAsync(fixture, request, MaskedFrame(payload));
            var directRequest = fixture.LastRequest!;
            RelayExpect(Relayed() == 0 && fixture.HubRequests == 1, "a seat stream goes straight to the hub");
            Reset();
            var piped = await PipePathAsync(fixture, request, MaskedFrame(payload));
            var pipedRequest = fixture.LastRequest!;
            RelayExpect(Relayed() == 1, "the reference went through the seat's pipe");
            RelayExpect(direct.AsSpan().SequenceEqual(piped), "the viewer gets the bytes of the pipe path");
            RelayExpect(Encoding.Latin1.GetString(direct).StartsWith("HTTP/1.1 101 ", StringComparison.Ordinal)
                && direct.AsSpan(direct.Length - 5).SequenceEqual(new byte[] { 0x82, 3, 1, 255, 2 }),
                "the frame sent with the request comes back");
            RelayExpect(directRequest.Method == pipedRequest.Method && directRequest.Target == pipedRequest.Target
                && directRequest.Headers.SequenceEqual(pipedRequest.Headers), "the hub is sent what the pipe path sends it");
            RelayExpect(directRequest.Target == "/render-stream" && directRequest.Header("Host") == $"127.0.0.1:{host.Port}"
                && directRequest.Header("Origin") == "http://127.0.0.1:13337"
                && directRequest.Header("Authorization") == "Bearer test-token"
                && directRequest.Header("Sec-WebSocket-Protocol") == "render-stream.24", "the private request");
        }

        // Resources stay on the pipe.
        Reset();
        fixture.Response = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n";
        var resource = Encoding.ASCII.GetString(await fixture.GetAsync($"/render-stream/{route}/resources/sha256/{new string('a', 64)}"));
        RelayExpect(resource.StartsWith("HTTP/1.1 200 ", StringComparison.Ordinal) && Relayed() == 1, "a resource uses the pipe");

        // A seat that does not answer the new path, as an older one does not.
        Reset();
        var pipeToken = Environment.GetEnvironmentVariable(SeatBrowserPipe.TokenEnvironmentVariable);
        Environment.SetEnvironmentVariable(SeatBrowserPipe.TokenEnvironmentVariable, null);
        try { await fixture.AssertWebSocketAsync(CouchCoopWebOrigin.DefaultOrigin); }
        finally { Environment.SetEnvironmentVariable(SeatBrowserPipe.TokenEnvironmentVariable, pipeToken); }
        RelayExpect(Relayed() == 1, "a seat without the route is relayed through its pipe");

        // Every answer before and after the hub's header.
        await SameAsync("unarmed", "410", () => host.State = "arming");
        await SameAsync("a capture that does not listen on loopback", "502", () => host.ListenOverride = "192.0.2.1:80");
        await SameAsync("an arm replaced before forwarding", "410", () => OnRead(1, ReplaceArm));
        await SameAsync("an arm replaced after the hub's header", "502", () => fixture.OnRequest = ReplaceArm, hubRequests: 1);
        var closedPort = ClosedPort();
        await SameAsync("a refused hub port", "502", () => host.ListenOverride = $"127.0.0.1:{closedPort}");
        await SameAsync("a malformed upgrade", "502",
            () => fixture.Response = "HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: invalid\r\n\r\n",
            hubRequests: 1);
        await SameAsync("a malformed response", "502", () => fixture.Response = "not-http\r\n\r\n", hubRequests: 1);
        var refusal = await SameAsync("a hub refusal", "401", () =>
        {
            fixture.Response = "HTTP/1.1 401 Unauthorized\r\nContent-Length: 3\r\nCache-Control: public\r\n\r\n";
            fixture.Body = "bad"u8.ToArray();
        }, hubRequests: 1);
        RelayExpect(refusal.EndsWith("\r\n\r\nbad", StringComparison.Ordinal), "a hub refusal keeps its body");

        // The pipe path's host reads the rewritten header under the header limit. A direct answer keeps to it too.
        foreach (var origin in origins)
        {
            var request = StreamRequest(route, origin);
            void Padded(int length)
            {
                Reset();
                fixture.Response = $"HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nX-Info: {new string('x', length)}\r\n\r\n";
            }
            Padded(1);
            var longest = CouchCoopHttpRequest.MaxHeaderBytes - (await PipePathAsync(fixture, request)).Length + 1;
            foreach (var (length, status) in new[] { (longest, "401"), (longest + 1, "502") })
            {
                Padded(length);
                var direct = Encoding.ASCII.GetString(await ViewerExchangeAsync(fixture, request));
                RelayExpect(Relayed() == 0 && fixture.HubRequests == 1, "a long header is answered directly");
                Padded(length);
                var piped = Encoding.ASCII.GetString(await PipePathAsync(fixture, request));
                RelayExpect(direct == piped && direct.StartsWith($"HTTP/1.1 {status} ", StringComparison.Ordinal)
                    && (status != "401" || direct.Length == CouchCoopHttpRequest.MaxHeaderBytes),
                    $"a rewritten header of the limit{(status == "401" ? "" : " and one byte")}, origin {origin ?? "none"}: "
                    + $"direct {direct.Length} bytes, pipe {piped.Length} bytes");
            }
        }

        Reset();
        int slots;
        await using (var all = await HoldSeatSlotsAsync(fixture))
        {
            slots = all.Count;
            var full = await SameAsync("no WebSocket slot", "503");
            RelayExpect(full.Contains("\"websocket-capacity\"", StringComparison.Ordinal), "the capacity body reaches the viewer");
        }
        await ExpectFreeSeatSlotsAsync(fixture, slots);

        // The viewer's address has used up its HTTP limit on the seat, which then answers nothing.
        using (var release = new CancellationTokenSource())
        {
            var waiting = Enumerable.Range(0, CouchCoop.Mod.Contracts.NetworkAdmissionLimiter.MaxHttpConnectionsPerAddress)
                .Select(_ => fixture.Server.ServeAsync(new ReadStream(async (_, stop) =>
                {
                    await Task.Delay(Timeout.Infinite, stop);
                    return 0;
                }), false, IPAddress.Loopback, release.Token)).ToArray();
            await SameAsync("a used-up HTTP limit", "502");
            release.Cancel();
            await Task.WhenAll(waiting);
        }

        // What a viewer of a route nobody holds is told, as for a seat that has exited.
        var gone = new Dictionary<string, string>();
        foreach (var origin in origins)
            gone[origin ?? ""] = Encoding.ASCII.GetString(await ViewerExchangeAsync(fixture,
                StreamRequest(new string('b', 32), origin)));

        foreach (var origin in origins)
        {
            // The new arm's hub must hear nothing: no second admission through the pipe.
            Reset();
            host.ListenOverride = $"127.0.0.1:{closedPort}";
            OnRead(1, () => { host.ListenOverride = null; ReplaceArm(); });
            var failed = Encoding.ASCII.GetString(await ViewerExchangeAsync(fixture, StreamRequest(route, origin)));
            RelayExpect(failed.StartsWith("HTTP/1.1 502 ", StringComparison.Ordinal) && Relayed() == 0
                && fixture.HubRequests == 0, "an arm replaced during a failed connect is an error, not a fallback");

            Reset();
            OnRead(2, () => throw new IOException("the seat's connection ends"));
            var lost = Encoding.ASCII.GetString(await ViewerExchangeAsync(fixture, StreamRequest(route, origin)));
            RelayExpect(lost == gone[origin ?? ""] && Relayed() == 0 && fixture.HubRequests == 0,
                $"a lost first question is an exited seat's answer: {lost}");
        }

        await AssertSilentHubAsync(fixture, Reset, Relayed, route);
        await AssertMalformedAdmissionFallbackAsync(fixture, Reset, Relayed);
        await AssertLyingSeatAsync(fixture, Reset);
        await AssertOneUpstreamAttemptAsync(fixture, Reset, route);
        await AssertSeatStreamReleaseAsync(fixture, Reset, OnRead, route, slots);
        Reset();
    }

    private static async Task AssertExitedSeatStreamAsync(RenderRelayFixture fixture)
    {
        fixture.Host.Arrivals.Clear();
        foreach (var origin in new[] { CouchCoopWebOrigin.DefaultOrigin, null })
        {
            var exited = Encoding.ASCII.GetString(await ViewerExchangeAsync(fixture,
                StreamRequest(fixture.Host.RenderStreamSeatRoute!, origin)));
            var unknown = Encoding.ASCII.GetString(await ViewerExchangeAsync(fixture, StreamRequest(new string('b', 32), origin)));
            RelayExpect(exited.StartsWith("HTTP/1.1 410 ", StringComparison.Ordinal) && exited == unknown
                && fixture.Host.Arrivals.IsEmpty, "an exited seat's stream is gone before anything is asked of it");
        }
    }

    // A hub that never answers. On the pipe path the host's response deadline starts before the seat's and is the one
    // that fires, so the viewer gets the host's own 504. Each exchange takes that deadline, so all four overlap.
    private static async Task AssertSilentHubAsync(RenderRelayFixture fixture, Action reset, Func<int> relayed,
        string route)
    {
        reset();
        var asked = new SemaphoreSlim(0);
        fixture.HubOverride = async peer =>
        {
            var bytes = new byte[1024];
            var first = true;
            while (await peer.GetStream().ReadAsync(bytes) > 0)
            {
                if (first) asked.Release();
                first = false;
            }
        };
        var limit = RenderStreamRelay.ResponseTimeout + TimeSpan.FromSeconds(15);
        var origins = new[] { CouchCoopWebOrigin.DefaultOrigin, null };
        var directly = origins.Select(origin => ViewerExchangeAsync(fixture, StreamRequest(route, origin), limit: limit))
            .ToArray();
        foreach (var _ in origins)
            RelayExpect(await asked.WaitAsync(TimeSpan.FromSeconds(5)), "a direct request reaches the silent hub");
        // The seat reads its status before it connects: this starts its deadline well after the host's. Only the
        // reference requests read it from here on, so no direct admission runs against its 2 s with a blocked thread.
        fixture.Host.OnStatusRead = _ => Thread.Sleep(500);
        var throughPipe = origins.Select(origin => PipePathAsync(fixture, StreamRequest(route, origin), limit: limit))
            .ToArray();
        for (var index = 0; index < origins.Length; index++)
        {
            var direct = Encoding.ASCII.GetString(await directly[index]);
            var piped = Encoding.ASCII.GetString(await throughPipe[index]);
            RelayExpect(direct == piped && direct.StartsWith("HTTP/1.1 504 ", StringComparison.Ordinal)
                && (origins[index] is not null
                    || direct.Contains("Access-Control-Allow-Origin: *", StringComparison.Ordinal)),
                $"a silent hub, origin {origins[index] ?? "none"}: direct\n{direct}\npipe\n{piped}");
        }
        RelayExpect(relayed() == 2 && fixture.HubConnections == 4,
            $"only the reference requests went through the seat's pipe: {relayed()} relayed, {fixture.HubConnections} hub connections");
    }

    // An answer that is not well formed is no answer: the viewer is served through the pipe, once.
    private static async Task AssertMalformedAdmissionFallbackAsync(RenderRelayFixture fixture, Action reset, Func<int> relayed)
    {
        var hub = $"{{\"listen\":\"127.0.0.1:{fixture.Host.Port}\",\"origin\":\"http://127.0.0.1:13337\"}}\n";
        foreach (var bad in new[]
        {
            "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 9\r\n\r\nabc",
            "HTTP/1.1 200 OK\r\nmalformed\r\n\r\n" + hub,
            "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n" + hub,
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n" + hub,
            "HTTP/1.1 200 OK\r\n\r\n" + hub + "more",
        })
        {
            reset();
            var connections = 0;
            await fixture.ReplaceSeatPipeAsync(async (stream, secure, address, stop) =>
            {
                if (Interlocked.Increment(ref connections) > 1)
                {
                    await fixture.Server.ServeAsync(stream, secure, address, stop);
                    return;
                }
                using var request = await CouchCoopHttpRequest.TryReadWithPrefixAsync(stream, stop);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(bad), stop);
            });
            try
            {
                await fixture.AssertWebSocketAsync(CouchCoopWebOrigin.DefaultOrigin);
                RelayExpect(connections == 2 && relayed() == 1 && fixture.HubRequests == 1,
                    $"a malformed admission falls back to the pipe once: {connections} connections, {relayed()} relayed");
            }
            finally { await fixture.ReplaceSeatPipeAsync(); }
        }
    }

    // The host checks where a seat says its capture listens before it connects there.
    private static async Task AssertLyingSeatAsync(RenderRelayFixture fixture, Action reset)
    {
        foreach (var (listen, origin) in new[]
        {
            ("192.0.2.1:80", "http://127.0.0.1:13337"),
            ($"localhost:{fixture.Host.Port}", "http://127.0.0.1:13337"),
            ("127.0.0.1:65536", "http://127.0.0.1:13337"),
            ($"127.0.0.1:{fixture.Host.Port}", "http://foreign.invalid:80"),
            ($"127.0.0.1:{fixture.Host.Port}", "http://127.0.0.1:65536"),
        })
        {
            reset();
            var connections = 0;
            await fixture.ReplaceSeatPipeAsync(async (stream, _, _, stop) =>
            {
                Interlocked.Increment(ref connections);
                using var request = await CouchCoopHttpRequest.TryReadWithPrefixAsync(stream, stop);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n"
                    + $"{{\"listen\":\"{listen}\",\"origin\":\"{origin}\"}}\n"), stop);
                _ = await stream.ReadAsync(new byte[1], stop);
            });
            try
            {
                var answer = Encoding.ASCII.GetString(await ViewerExchangeAsync(fixture,
                    StreamRequest(fixture.Host.RenderStreamSeatRoute!, CouchCoopWebOrigin.DefaultOrigin)));
                RelayExpect(answer.StartsWith("HTTP/1.1 502 ", StringComparison.Ordinal) && connections == 1
                    && fixture.HubConnections == 0, $"the host does not connect to {listen} as {origin}: {answer}");
            }
            finally { await fixture.ReplaceSeatPipeAsync(); }
        }
    }

    // A connection to the hub that dies while the request is being sent is the only one made.
    private static async Task AssertOneUpstreamAttemptAsync(RenderRelayFixture fixture, Action reset, string route)
    {
        reset();
        fixture.HubOverride = async peer =>
        {
            await peer.GetStream().ReadExactlyAsync(new byte[16]);
            peer.Client.LingerState = new LingerOption(true, 0);
        };
        var answer = Encoding.ASCII.GetString(await ViewerExchangeAsync(fixture,
            StreamRequest(route, CouchCoopWebOrigin.DefaultOrigin, $"X-Long: {new string('x', 20_000)}\r\n")));
        RelayExpect(answer.StartsWith("HTTP/1.1 502 ", StringComparison.Ordinal) && fixture.HubConnections == 1
            && !fixture.Host.Arrivals.Any(path => path.StartsWith("/render-stream/", StringComparison.Ordinal)),
            $"a hub that drops the request is not tried again: {answer}");

        var raw = Encoding.ASCII.GetBytes(StreamRequest(route, null));
        using var input = new MemoryStream(raw);
        var request = (await CouchCoopHttpRequest.TryReadAsync(input))!;
        var partial = new PartialWriteStream();
        var statuses = new List<int>();
        await RenderStreamRelay.ForwardAsync(new ReadStream((_, _) => Task.FromResult(0), partial),
            new ReadStream((_, _) => Task.FromResult(0)), request, raw, CancellationToken.None,
            writeError: (status, _) => { statuses.Add(status); return Task.CompletedTask; });
        RelayExpect(partial.Delivered.Length > 0 && partial.Delivered.Length < raw.Length
            && raw.AsSpan().StartsWith(partial.Delivered), "the hub got a part of the request");
        RelayExpect(partial.Writes == 1 && statuses is [502], "a write that fails part-way is one attempt and one answer");
    }

    // Takes the first half of a write, then fails.
    private sealed class PartialWriteStream : MemoryStream
    {
        internal int Writes;
        internal byte[] Delivered = [];
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Writes++;
            Delivered = [.. Delivered, .. buffer[..(buffer.Length / 2)]];
            throw new IOException("reset part-way through a write");
        }
    }

    // However a stream or a stalled admission ends, the viewer, the hub socket, the pipe and the seat's slot go.
    // One 5 s deadline, started no later than the close that ends it, covers all of them.
    private static async Task AssertSeatStreamReleaseAsync(RenderRelayFixture fixture, Action reset,
        Action<int, Action> onRead, string route, int slots)
    {
        var request = Encoding.ASCII.GetBytes(StreamRequest(route, CouchCoopWebOrigin.DefaultOrigin));
        var limit = TimeSpan.FromSeconds(5);

        // Runs the host's handler for one viewer and waits for everything the case opened to end.
        async Task ReleasedAsync(string label, Func<NetworkStream, CancellationTokenSource, Task> during, bool closes,
            int seatSessions, int hubSessions, Action? unstall = null)
        {
            var seat = fixture.SeatSessions = new();
            var hub = fixture.HubSessions = new();
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var overall = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var peer = new TcpClient();
            await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, overall.Token);
            var accepted = await listener.AcceptTcpClientAsync(overall.Token);
            async Task ServeAsync()
            {
                using (accepted)
                    await fixture.PublicServer.ServeAsync(accepted.GetStream(), false, IPAddress.Loopback, overall.Token);
            }
            var handler = ServeAsync();
            await peer.GetStream().WriteAsync(request, overall.Token);
            using var released = new CancellationTokenSource();
            try
            {
                await during(peer.GetStream(), released);
                if (closes)
                {
                    released.CancelAfter(limit);
                    peer.Close();
                }
                await handler.WaitAsync(released.Token);
            }
            finally { unstall?.Invoke(); }
            await seat.EndedAsync(seatSessions, released.Token);
            await hub.EndedAsync(hubSessions, released.Token);
            reset();
            await ExpectFreeSeatSlotsAsync(fixture, slots);
            RelayExpect(!released.IsCancellationRequested, $"{label}: everything is released within 5 s");
        }

        async Task FrameAsync(NetworkStream viewer)
        {
            using var deadline = new CancellationTokenSource(limit);
            await viewer.WriteAsync(MaskedFrame([9]), deadline.Token);
            var seen = new List<byte>();
            var buffer = new byte[1024];
            while (!(seen.Count >= 3 && seen[^3] == 0x82 && seen[^2] == 1 && seen[^1] == 9))
            {
                var read = await viewer.ReadAsync(buffer, deadline.Token);
                Expect(read > 0, "the stream ended before its echo");
                seen.AddRange(buffer.AsSpan(0, read).ToArray());
            }
        }

        static async Task<string> RestAsync(NetworkStream viewer, CancellationToken token)
        {
            using var rest = new MemoryStream();
            await viewer.CopyToAsync(rest, token);
            return Encoding.Latin1.GetString(rest.ToArray());
        }

        reset();
        await ReleasedAsync("the hub closes during the stream", async (viewer, released) =>
        {
            // The frame makes the hub close.
            released.CancelAfter(limit);
            await FrameAsync(viewer);
            await RestAsync(viewer, released.Token);
        }, closes: false, seatSessions: 1, hubSessions: 1);

        reset();
        var eof = fixture.HubEof = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await ReleasedAsync("the viewer closes during the stream", (viewer, _) => FrameAsync(viewer), closes: true,
            seatSessions: 1, hubSessions: 1);
        RelayExpect(eof.Task is { IsCompletedSuccessfully: true, Result: true }, "the hub sees the viewer's close");

        // The viewer closes while the seat has not answered: the admission itself, then the first question. A
        // stalled admission falls back to the pipe, which reaches the hub; a stalled question sends it nothing.
        foreach (var (stalled, seatSessions, hubRequests) in new[] { (1, 2, 1), (2, 1, 0) })
        {
            reset();
            using var gate = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requests = -1;
            onRead(stalled, () => { entered.TrySetResult(); gate.Wait(TimeSpan.FromSeconds(10)); });
            await ReleasedAsync($"the viewer closes during stall {stalled}", (_, _) => entered.Task.WaitAsync(limit),
                closes: true, seatSessions, hubSessions: 1, unstall: () => { requests = fixture.HubRequests; gate.Set(); });
            // The fallback's request may still be on its way when the host lets go, so only its absence is exact.
            if (hubRequests == 0) RelayExpect(requests == 0, "a viewer that left is not sent to the hub");
        }

        reset();
        using (var gate = new ManualResetEventSlim())
        {
            fixture.HubOverride = _ => Task.CompletedTask;
            onRead(2, () => gate.Wait(TimeSpan.FromSeconds(10)));
            await ReleasedAsync("the hub closes during a stalled question", async (viewer, released) =>
            {
                // The hub closes as soon as the host connects.
                released.CancelAfter(limit);
                RelayExpect((await RestAsync(viewer, released.Token)).StartsWith("HTTP/1.1 410 ", StringComparison.Ordinal),
                    "an unanswered question is an exited seat's answer");
            }, closes: false, seatSessions: 1, hubSessions: 1, unstall: gate.Set);
        }
    }

    // Takes every WebSocket slot the seat has left.
    private static async Task<HeldSeatSlots> HoldSeatSlotsAsync(RenderRelayFixture fixture)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        // Earlier connections first: each holds its slot until the seat has let it go.
        await fixture.SeatSessions.EndedAsync(0, deadline.Token);
        var sessions = fixture.SeatSessions = new();
        var held = new List<SeatRenderAdmission>();
        while (held.Count < 256 && await SeatBrowserPipe.AdmitRenderAsync(fixture.PipeName, fixture.PipeToken,
            IPAddress.Loopback, fixture.Host.RenderStreamSeatRoute!, CancellationToken.None) is { Refusal: 0 } admission)
            held.Add(admission);
        fixture.SeatSessions = new();
        return new(held, sessions);
    }

    // Disposing returns once the seat has let every slot go.
    private sealed class HeldSeatSlots(List<SeatRenderAdmission> held, SessionLog sessions) : IAsyncDisposable
    {
        internal int Count => held.Count;
        public async ValueTask DisposeAsync()
        {
            foreach (var admission in held) await admission.DisposeAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            // One more connection than it holds: the attempt the seat refused.
            await sessions.EndedAsync(held.Count + 1, deadline.Token);
        }
    }

    private static async Task ExpectFreeSeatSlotsAsync(RenderRelayFixture fixture, int slots)
    {
        await using var free = await HoldSeatSlotsAsync(fixture);
        RelayExpect(free.Count == slots, $"the seat has all its slots again: {free.Count} of {slots}");
    }

    private static string StreamRequest(string route, string? origin, string extra = "")
        => $"GET /render-stream/{route}/ws HTTP/1.1\r\nHost: relay.test:13337\r\n"
            + (origin is null ? "" : $"Origin: {origin}\r\n")
            + "Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n"
            + extra + "\r\n";

    // A client's binary frame, under 126 bytes.
    private static byte[] MaskedFrame(byte[] payload)
    {
        byte[] mask = [3, 5, 7, 11];
        return [0x82, (byte)(0x80 | payload.Length), .. mask, .. payload.Select((value, index) => (byte)(value ^ mask[index % 4]))];
    }

    // Everything a viewer of the host receives for one request, sent in one write with what follows it.
    private static async Task<byte[]> ViewerExchangeAsync(RenderRelayFixture fixture, string request, byte[]? trailing = null,
        TimeSpan? limit = null)
    {
        using var peer = new TcpClient();
        using var deadline = new CancellationTokenSource(limit ?? TimeSpan.FromSeconds(10));
        await peer.ConnectAsync(IPAddress.Loopback, fixture.PublicUri.Port, deadline.Token);
        byte[] sent = [.. Encoding.ASCII.GetBytes(request), .. trailing ?? []];
        await peer.GetStream().WriteAsync(sent, deadline.Token);
        using var output = new MemoryStream();
        await peer.GetStream().CopyToAsync(output, deadline.Token);
        return output.ToArray();
    }

    // The same request as the host relays it through the seat's pipe.
    private static async Task<byte[]> PipePathAsync(RenderRelayFixture fixture, string request, byte[]? trailing = null,
        TimeSpan? limit = null)
    {
        var raw = Encoding.ASCII.GetBytes(request);
        using var input = new MemoryStream(raw);
        var parsed = (await CouchCoopHttpRequest.TryReadAsync(input))!;
        var received = new MemoryStream();
        var pending = trailing;
        using var viewer = new ReadStream(async (buffer, stop) =>
        {
            if (pending is { } bytes)
            {
                pending = null;
                bytes.CopyTo(buffer);
                return bytes.Length;
            }
            await Task.Delay(Timeout.Infinite, stop);
            return 0;
        }, received);
        using var deadline = new CancellationTokenSource(limit ?? TimeSpan.FromSeconds(10));
        await SeatBrowserPipe.RelayRenderAsync(fixture.PipeName, fixture.PipeToken, viewer, parsed, raw,
            IPAddress.Loopback, false, deadline.Token);
        return received.ToArray();
    }

    private static int ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
