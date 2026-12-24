using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Server;

internal sealed partial class BrowserServerRouteTests
{
    // The seat's half of a direct stream connection: what it tells the host, to whom, and for how long.
    private static async Task AssertSeatRenderAdmissionAsync(RenderRelayFixture fixture)
    {
        var host = fixture.Host;
        host.State = "armed";
        host.ListenOverride = null;
        var route = host.RenderStreamSeatRoute!;
        Task<SeatRenderAdmission?> AdmitAsync(string seatRoute)
            => SeatBrowserPipe.AdmitRenderAsync(fixture.PipeName, fixture.PipeToken, IPAddress.Loopback, seatRoute, CancellationToken.None);

        await using (var admission = await AdmitAsync(route))
        {
            RelayExpect(admission is { Refusal: 0, Hub: { } hub }
                && hub == new SeatRenderHub($"127.0.0.1:{host.Port}", "http://127.0.0.1:13337"), "the seat tells the host where its capture listens");
            RelayExpect(await admission!.IsCurrentAsync(CancellationToken.None) == SeatRenderArm.Current, "the admitted arm is current");
            var token = host.Token;
            host.Token = new string('f', 64);
            RelayExpect(await admission.IsCurrentAsync(CancellationToken.None) == SeatRenderArm.Changed, "a replaced arm is not current");
            host.Token = token;
            host.State = "arming";
            RelayExpect(await admission.IsCurrentAsync(CancellationToken.None) == SeatRenderArm.Changed, "a disarmed capture is not current");
            host.State = "armed";
        }

        async Task RefusedAsync(string seatRoute, int status, string label)
        {
            await using var admission = await AdmitAsync(seatRoute);
            RelayExpect(admission is { Hub: null } && admission.Refusal == status
                && Encoding.ASCII.GetString(admission.RefusalResponse.Span).StartsWith($"HTTP/1.1 {status} ", StringComparison.Ordinal), label);
        }
        await RefusedAsync(new string('b', 32), 410, "another seat's route is refused");
        host.State = "arming";
        await RefusedAsync(route, 410, "an unarmed capture is refused");
        host.State = "armed";
        host.ListenOverride = "192.0.2.1:80";
        await RefusedAsync(route, 502, "a capture that does not listen on loopback is refused");
        host.ListenOverride = null;

        string Ask(string? token, string extra = "", string method = "GET", bool upgrade = true)
            => $"{method} /internal/render-hub?route={route} HTTP/1.1\r\nHost: localhost\r\n"
                + (upgrade ? "Connection: Upgrade\r\nUpgrade: websocket\r\n" : "Connection: close\r\n")
                + (token is null ? "" : $"X-CouchCoop-Pipe-Token: {token}\r\n") + extra + "\r\n";
        void Hidden(string response, string label)
            => RelayExpect(response.StartsWith("HTTP/1.1 404", StringComparison.Ordinal) && !response.Contains("listen", StringComparison.Ordinal), label);
        async Task<string> PipeAsync(string name, string request) => await RenderHubExchangeAsync(name, fixture.PipeToken, request);
        Hidden(await PipeAsync(fixture.PipeName, Ask(null)), "a missing token is not answered");
        Hidden(await PipeAsync(fixture.PipeName, Ask(new string('0', fixture.PipeToken.Length))), "a wrong token is not answered");
        Hidden(await PipeAsync(fixture.PipeName, Ask(fixture.PipeToken[..^1])), "a shortened token is not answered");
        Hidden(await PipeAsync(fixture.PipeName, Ask(fixture.PipeToken, "Origin: http://127.0.0.1:13337\r\n")), "a browser origin is not answered");
        Hidden(await PipeAsync(fixture.PipeName, Ask(fixture.PipeToken, upgrade: false)), "a request that takes no slot is not answered");
        Hidden(await PipeAsync(fixture.PipeName, Ask(fixture.PipeToken, method: "POST")), "only GET is answered");
        using (var direct = new TcpClient())
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await direct.ConnectAsync(IPAddress.Loopback, fixture.Server.BaseUri!.Port, deadline.Token);
            await direct.GetStream().WriteAsync(Encoding.ASCII.GetBytes(Ask(fixture.PipeToken)), deadline.Token);
            using var output = new MemoryStream();
            await direct.GetStream().CopyToAsync(output, deadline.Token);
            Hidden(Encoding.ASCII.GetString(output.ToArray()), "a connection that did not come through the pipe is not answered");
        }
        var hostPipeName = TestPipeName();
        await using (SeatBrowserPipe.Start(hostPipeName, fixture.PipeToken, fixture.PublicServer.ServeAsync))
            Hidden(await PipeAsync(hostPipeName, Ask(fixture.PipeToken)), "a server that is not a seat does not answer");

        foreach (var path in new[] { $"/internal/render-hub?route={route}", "/internal/render-hub" })
        {
            Hidden(Encoding.ASCII.GetString(await fixture.GetAsync(path, "OPTIONS")), "a preflight does not reveal the route");
            Hidden(Encoding.ASCII.GetString(await fixture.GetAsync(path, "OPTIONS", directSeat: true)),
                "a seat's own port does not reveal the route either");
        }
        Hidden(await PipeAsync(fixture.PipeName, Ask(fixture.PipeToken, method: "OPTIONS")), "a preflight through the pipe is not answered");
        foreach (var directSeat in new[] { false, true })
            RelayExpect(Encoding.ASCII.GetString(await fixture.GetAsync("/internal/audio-link", "OPTIONS", directSeat: directSeat))
                .StartsWith("HTTP/1.1 204 ", StringComparison.Ordinal), "another route's preflight is answered as before");

        await AssertSeatRenderSlotsAsync(fixture, () => AdmitAsync(route));
        await AssertUnusableSeatAnswersAsync();
    }

    // Each admission holds one of the seat's WebSocket slots until the host closes it.
    private static async Task AssertSeatRenderSlotsAsync(RenderRelayFixture fixture,
        Func<Task<SeatRenderAdmission?>> admitAsync)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await fixture.SeatSessions.EndedAsync(0, deadline.Token);
        var sessions = fixture.SeatSessions = new();
        var held = new List<SeatRenderAdmission>();
        try
        {
            SeatRenderAdmission? full = null;
            while (held.Count < 256)
            {
                var next = await admitAsync();
                if (next is not { Refusal: 0 }) { full = next; break; }
                held.Add(next);
            }
            RelayExpect(held.Count >= 32 && full?.Refusal == 503
                && Encoding.UTF8.GetString(full.RefusalResponse.Span).Contains("\"websocket-capacity\"", StringComparison.Ordinal),
                "a seat with no WebSocket slot left refuses with its capacity response");
            // Closing one ends its connection in the seat; the refused attempt's has ended too.
            await held[^1].DisposeAsync();
            held.RemoveAt(held.Count - 1);
            using var freed = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await sessions.LeftAsync(2, freed.Token);
            var again = await admitAsync();
            RelayExpect(again is { Refusal: 0 }, "closing an admission frees its slot");
            held.Add(again!);
            RelayExpect((await admitAsync())?.Refusal == 503, "the other admissions still hold their slots");
        }
        finally
        {
            foreach (var admission in held) await admission.DisposeAsync();
        }
    }

    // What an older or stuck seat may say. None of it is an admission or a refusal, and none of it takes long.
    private static async Task AssertUnusableSeatAnswersAsync()
    {
        const string ok = "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n";
        const string hub = "{\"listen\":\"127.0.0.1:1\",\"origin\":\"http://127.0.0.1:2\"}\n";
        var token = new string('a', 64);
        var viewer = IPAddress.Parse("192.0.2.7");

        async Task<SeatRenderAdmission?> AskAsync(string? answer, bool stayOpen, IPAddress? expected = null)
        {
            var name = TestPipeName();
            IPAddress? seen = null;
            await using var pipe = SeatBrowserPipe.Start(name, token, async (stream, _, remote, stop) =>
            {
                seen = remote;
                var buffer = new byte[2048];
                var count = 0;
                while (!Encoding.ASCII.GetString(buffer, 0, count).Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(count), stop);
                    if (read == 0) return;
                    count += read;
                }
                if (answer is not null) await stream.WriteAsync(Encoding.ASCII.GetBytes(answer), stop);
                if (stayOpen) await Task.Delay(Timeout.Infinite, stop);
            });
            var waited = System.Diagnostics.Stopwatch.StartNew();
            var admission = await SeatBrowserPipe.AdmitRenderAsync(name, token, viewer, new string('c', 32), CancellationToken.None);
            RelayExpect(waited.Elapsed < TimeSpan.FromSeconds(3), "an admission is decided within 3 s");
            RelayExpect(viewer.Equals(seen), "the seat sees the viewer's own address");
            if (admission is { Refusal: 0 })
                RelayExpect(await admission.IsCurrentAsync(CancellationToken.None) == SeatRenderArm.Unavailable
                    && waited.Elapsed < TimeSpan.FromSeconds(5), "a seat that does not answer the question is unavailable");
            // Released before the pipe stops, so that a silent seat's session can end.
            if (admission is not null) await admission.DisposeAsync();
            return admission;
        }

        RelayExpect(await AskAsync("HTTP/1.1 200 OK\r\nContent-Type: text/html\r\n\r\n<!doctype html>\n<html></html>", false) is null, "a page is not an admission");
        RelayExpect(await AskAsync(null, false) is null, "a seat that closes is unavailable");
        RelayExpect(await AskAsync(null, true) is null, "a silent seat is unavailable");
        RelayExpect(await AskAsync(ok, true) is null, "a header without its line is unavailable");
        RelayExpect(await AskAsync(ok + new string(' ', 4096) + hub, true) is null, "an answer over 4 KiB is unavailable");
        RelayExpect(await AskAsync(ok + "{}\n", false) is null, "a line without the hub is unavailable");
        RelayExpect(await AskAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n", false) is null, "a seat without the route is unavailable");
        RelayExpect(await AskAsync("HTTP/1.1 101 Switching Protocols\r\n\r\n", true) is null, "any other status is unavailable");
        RelayExpect(await AskAsync("HTTP/1.1 410 Gone\r\n\r\n" + new string(' ', 4096), false) is null, "an oversized refusal is unavailable");
        RelayExpect(await AskAsync("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 9\r\n\r\nabc", false) is null,
            "a truncated refusal is unavailable");
        RelayExpect(await AskAsync("HTTP/1.1 410 Gone\r\nContent-Length: 0\r\n\r\nabc", false) is null,
            "a refusal longer than it declares is unavailable");
        RelayExpect(await AskAsync("HTTP/1.1 200 OK\r\nmalformed\r\n\r\n" + hub, true) is null,
            "a malformed header is not an admission");
        RelayExpect(await AskAsync(ok + hub, false) is { Refusal: 0 }, "an admission whose pipe is then lost is reported as such");
        RelayExpect(await AskAsync(ok + hub, true) is { Refusal: 0 }, "an admission that then goes silent is reported as such");
        RelayExpect(await SeatBrowserPipe.AdmitRenderAsync(TestPipeName(), token, viewer, new string('c', 32), CancellationToken.None) is null,
            "a seat with no pipe is unavailable");
    }

    private static string TestPipeName() => "cc-render-" + Guid.NewGuid().ToString("N")[..16];

    private static async Task<string> RenderHubExchangeAsync(string name, string preludeToken, string request)
    {
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await pipe.ConnectAsync(deadline.Token);
        var prelude = JsonSerializer.SerializeToUtf8Bytes(new { Token = preludeToken, RemoteAddress = "127.0.0.1", IsSecure = false });
        var size = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, prelude.Length);
        await pipe.WriteAsync(size, deadline.Token);
        await pipe.WriteAsync(prelude, deadline.Token);
        await pipe.WriteAsync(Encoding.ASCII.GetBytes(request), deadline.Token);
        using var output = new MemoryStream();
        await pipe.CopyToAsync(output, deadline.Token);
        return Encoding.ASCII.GetString(output.ToArray());
    }
}
