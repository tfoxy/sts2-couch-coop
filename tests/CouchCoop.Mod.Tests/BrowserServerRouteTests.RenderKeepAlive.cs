using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Server;

internal sealed partial class BrowserServerRouteTests
{
    internal static async Task RunRenderKeepAliveAsync()
    {
        _relayAssertions = 0;
        using var origins = new EnvScope("GRC_LIVE_ALLOWED_ORIGINS", "http://127.0.0.1:13337");
        using var client = new EnvScope("COUCHCOOP_CLIENT_ORIGIN", "https://client.example");
        using var check = new EnvScope(CouchCoopWebOrigin.OriginCheckEnvironmentVariable, null);
        await CouchCoopGameFactsTests.WithSourceAsync(new CouchCoopGameFactsTests.FakeFacts(), async () =>
        {
            await using var fixture = await RenderRelayFixture.StartAsync();
            await AssertRenderKeepAliveAsync(fixture, seat: false);
            await AssertRenderKeepAliveAsync(fixture, seat: true);
            Console.WriteLine($"render-stream keepalive: {_relayAssertions} assertions passed.");
        });
    }

    private sealed class ResourceClock : TimeProvider
    {
        private readonly HeadlessClientManagerTests.ReconnectClock _clock = new();
        internal readonly TaskCompletionSource Armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _clock.CreateTimer(callback, state, dueTime, period);
            Armed.TrySetResult();
            return timer;
        }
        internal int ActiveCount => _clock.ActiveCount;
        internal void Advance(TimeSpan elapsed) => _clock.Advance(elapsed);
    }

    private static async Task AssertRenderKeepAliveAsync(RenderRelayFixture fixture, bool seat)
    {
        using var files = new TempStaticRoot();
        var admission = new NetworkAdmissionLimiter();
        var clock = new ResourceClock();
        await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(files.Path),
            new CapturingAssetAdapter(), fixture.Runtime.NewEnvelopeFactory(), isHeadlessClient: false,
            admission: admission, headlessManager: fixture.Manager, hostBrowserAccess: fixture.Access,
            rendererSwapHost: fixture.SelfHost)
            { ResourceIdleClock = clock };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var renderer = seat ? fixture.Host : fixture.SelfHost;
        var route = renderer.RenderStreamSeatRoute!;
        static string FilePath(string? target, int index) => $"/render-stream/{target}/resources/sha256/{index:x64}";
        string Get(int index, string extra = "", string? origin = null, string? target = null)
            => $"GET {FilePath(target ?? route, index)} HTTP/1.1\r\nHost: localhost\r\n"
                + $"Origin: {origin ?? CouchCoopWebOrigin.ClientOrigin()}\r\nAuthorization: Bearer {index}\r\n{extra}\r\n";
        Task Send(Stream stream, string text) => stream.WriteAsync(Encoding.ASCII.GetBytes(text), token).AsTask();

        async Task Answer(StreamReader input, string body, string connection = "keep-alive", int status = 200,
            string? origin = null)
        {
            var first = await input.ReadLineAsync(token);
            RelayExpect(first?.StartsWith($"HTTP/1.1 {status} ") == true, $"expected {status}, got {first ?? "EOF"}");
            var headers = new List<string>();
            while (await input.ReadLineAsync(token) is { Length: > 0 } line) headers.Add(line);
            RelayExpect(headers.Contains("Connection: " + connection), $"expected Connection: {connection}");
            RelayExpect(headers.Where(h => h.StartsWith("Access-Control-Allow-Origin:")).SequenceEqual(
                ["Access-Control-Allow-Origin: " + (origin ?? CouchCoopWebOrigin.ClientOrigin())])
                && headers.Contains("Vary: Origin, Accept-Encoding"), "reflect only this request's origin");
            if (body.Length > 0)
            {
                var received = new char[body.Length];
                RelayExpect(await input.ReadBlockAsync(received, token) == body.Length
                    && new string(received) == body, $"expected resource {body}");
            }
        }

        async Task Exchange(Func<Stream, StreamReader, Task> run, bool tls = false)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var peer = new TcpClient { NoDelay = true };
            await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            using var accepted = await listener.AcceptTcpClientAsync(token);
            async Task ServeTlsAsync()
            {
                using var key = ECDsa.Create();
                var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
                using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
                await using var stream = new SslStream(accepted.GetStream());
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
                await server.ServeAsync(stream, true, IPAddress.Loopback, token);
            }
            var serving = tls ? ServeTlsAsync() : server.HandleClientAsync(accepted, token);
            using var secure = tls ? new SslStream(peer.GetStream(), false, (_, _, _, _) => true) : null;
            if (secure is not null)
                await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, token);
            Stream stream = (Stream?)secure ?? peer.GetStream();
            using var input = new StreamReader(stream, Encoding.Latin1);
            await run(stream, input);
            RelayExpect(await input.ReadToEndAsync(token) == "", "connection ends without another response");
            await serving.WaitAsync(token);
        }

        void ServeFile()
        {
            var request = fixture.LastRequest!;
            fixture.Body = Encoding.ASCII.GetBytes(request.Path[^4..] + " " + request.Header("Authorization"));
            fixture.Response = $"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {fixture.Body.Length}\r\n"
                + "Access-Control-Allow-Origin: http://127.0.0.1:13337\r\n\r\n";
        }
        fixture.OnRequest = ServeFile;
        static string Body(int index) => $"{index:x4} Bearer {index}";
        await Exchange(async (stream, input) =>
        {
            await Send(stream, Get(1));
            await Answer(input, Body(1));
            await clock.Armed.Task.WaitAsync(token);
            clock.Advance(TimeSpan.FromSeconds(9));
            RelayExpect(clock.ActiveCount == 1, "idle below ten seconds");
            clock.Advance(TimeSpan.FromSeconds(1));
            RelayExpect(clock.ActiveCount == 0 && await input.ReadLineAsync(token) is null,
                "idle at ten seconds closes silently");
        });
        if (seat) await fixture.SeatSessions.EndedAsync(1, token);
        foreach (var tls in new[] { false, true })
        {
            var sessions = fixture.SeatSessions.Count;
            await Exchange(async (stream, input) =>
            {
                for (var index = 1; index <= 20; index++)
                {
                    var origin = index % 2 != 0 ? CouchCoopWebOrigin.ClientOrigin() : tls ? "https://localhost" : "http://localhost";
                    await Send(stream, Get(index, origin: origin));
                    await Answer(input, Body(index), origin: origin);
                }
                await Send(stream, Get(21) + Get(22, "Connection: keep-alive, Close\r\n"));
                await Answer(input, Body(21));
                await Answer(input, Body(22), "close");
            }, tls);
            if (seat)
            {
                await fixture.SeatSessions.EndedAsync(1, token);
                RelayExpect(fixture.SeatSessions.Count == sessions + 1, "one pipe serves all 22 files");
            }
        }
        await Exchange(async (stream, input) =>
        {
            await Send(stream, Get(1));
            await Answer(input, Body(1));
            renderer.Token = new string('f', 64);
            await Send(stream, Get(2, "Connection: close\r\n"));
            await Answer(input, "", "close", 410);
        });
        async Task SwitchRoute(RelayRendererHost other)
        {
            var sessions = fixture.SeatSessions = new();
            fixture.Host.Arrivals.Clear();
            const string origin = "http://localhost";
            await Exchange(async (stream, input) =>
            {
                await Send(stream, Get(1));
                await Answer(input, Body(1));
                await Send(stream, Get(2, origin: origin, target: other.RenderStreamSeatRoute));
                await Answer(input, Body(2), "close", origin: origin);
            });
            await sessions.EndedAsync(1, token);
            RelayExpect(fixture.Host.Arrivals.SequenceEqual([FilePath(fixture.Host.RenderStreamSeatRoute, seat ? 1 : 2)]),
                "the first seat receives only its own request and its pipe ends");
        }
        await SwitchRoute(seat ? fixture.SelfHost : fixture.Host);
        await Exchange(async (stream, input) =>
        {
            await Send(stream, Get(1) + Get(2, target: new string('b', 32)));
            await Answer(input, Body(1));
            await Answer(input, "", "close", 410);
        });
        if (seat)
        {
            var second = new RelayRendererHost { Port = fixture.Host.Port };
            await using var secondServer = new CouchCoopBrowserServer(new StaticSpaFileProvider(files.Path),
                new CapturingAssetAdapter(), fixture.Runtime.NewEnvelopeFactory(), isHeadlessClient: true, rendererSwapHost: second);
            await using var pipe = await fixture.StartSecondSeatAsync(second, secondServer, token);
            await SwitchRoute(second);
            RelayExpect(second.Arrivals.SequenceEqual([FilePath(second.RenderStreamSeatRoute, 2)]),
                "only the second pipe gets the second file");
        }
        else
        {
            await Exchange(async (stream, input) =>
            {
                await Send(stream, Get(1));
                await Answer(input, Body(1));
                fixture.Access.Regrant();
                await Send(stream, Get(2));
                await Answer(input, Body(2));
                fixture.Access.Set(false);
                await Send(stream, Get(3));
                await Answer(input, "", "close", 410);
            });
            fixture.Access.Set(true);
            await Exchange(async (stream, input) =>
            {
                await Send(stream, Get(1));
                await Answer(input, Body(1));
                fixture.Access.Set(false);
                fixture.Access.Set(true);
                fixture.HubOverride = async peer =>
                {
                    var hub = peer.GetStream();
                    await CouchCoopHttpRequest.TryReadAsync(hub, token);
                    await Send(hub, "HTTP/1.1 200 OK\r\nContent-Length: 8\r\n\r\nabc");
                    await hub.CopyToAsync(Stream.Null, token);
                };
                try
                {
                    await Send(stream, Get(2));
                    await Answer(input, "abc");
                    fixture.Access.Set(false);
                    RelayExpect(await input.ReadLineAsync(token) is null, "revocation ends the second response mid-body");
                }
                finally
                {
                    fixture.HubOverride = null;
                    fixture.Access.Set(true);
                }
            });
        }
        await Exchange(async (stream, input) =>
        {
            await Send(stream, Get(1) + Get(2, origin: "https://foreign.invalid"));
            await Answer(input, Body(1));
            await Answer(input, "", "close", 403, HttpResponseWriter.CorsAllowOrigin);
        });
        await Exchange(async (stream, input) =>
        {
            await Send(stream, Get(1) + Get(2, "Content-Length: 1\r\n") + "x");
            await Answer(input, Body(1));
            await Answer(input, "", "close", 405);
        });
        await Exchange(async (stream, input) =>
        {
            await Send(stream, string.Concat(Enumerable.Range(1, 256).Select(i => Get(i))));
            for (var i = 1; i <= 256; i++) await Answer(input, Body(i), i == 256 ? "close" : "keep-alive");
        });

        await Exchange(async (stream, input) =>
        {
            await Send(stream, Get(1) + "GET /app.js HTTP/1.1\r\nHost: localhost\r\n\r\n" + Get(2));
            await Answer(input, Body(1));
            var other = await input.ReadToEndAsync(token);
            RelayExpect(other.Contains("Connection: close") && other.EndsWith("console.log('app');"),
                "a different route still gives its usual answer and closes");
        });
        var holds = new List<NetworkAdmissionLimiter.Lease>();
        try
        {
            if (seat)
            {
                for (var i = 1; i < NetworkAdmissionLimiter.MaxHttpConnectionsPerAddress / 2; i++)
                    holds.Add(fixture.SeatAdmission.TryAcquireHttp(IPAddress.Loopback)!);
                await Exchange(async (stream, input) =>
                {
                    await Send(stream, Get(1) + Get(2));
                    await Answer(input, Body(1), "close");
                });
                foreach (var hold in holds) hold.Dispose();
                holds.Clear();
            }
            for (var i = 1; i < NetworkAdmissionLimiter.MaxHttpConnections / 2; i++)
                holds.Add(admission.TryAcquireHttp(IPAddress.Parse($"192.0.2.{i}"))!);
            await Exchange(async (stream, input) =>
            {
                await Send(stream, Get(1));
                await Answer(input, Body(1), "close");
            });
        }
        finally
        {
            foreach (var hold in holds) hold.Dispose();
        }

        // Count real concurrent peers held in the header reader, including the connection serving files.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var peers = new List<TcpClient>();
        var serving = new List<Task>();
        async Task HoldPeer()
        {
            var peer = new TcpClient();
            peers.Add(peer);
            await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            serving.Add(server.HandleClientAsync(await listener.AcceptTcpClientAsync(token), token));
        }
        try
        {
            for (var i = 0; i < NetworkAdmissionLimiter.MaxHttpConnectionsPerAddress / 2 - 2; i++) await HoldPeer();
            await Exchange(async (stream, input) =>
            {
                await Send(stream, Get(1));
                await Answer(input, Body(1));
                await HoldPeer();
                await Send(stream, Get(2));
                await Answer(input, Body(2), "close");
            });
        }
        finally
        {
            foreach (var peer in peers) peer.Dispose();
            await Task.WhenAll(serving).WaitAsync(token);
        }

        fixture.OnRequest = null;
        fixture.Response = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n";
        const string chunks = "3\r\nabc\r\n0\r\n\r\n";
        fixture.Body = Encoding.ASCII.GetBytes(chunks);
        await Exchange(async (stream, input) =>
        {
            // Hold back the first body until the next GET has been sent during the response.
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.HubOverride = async peer =>
            {
                var hub = peer.GetStream();
                await CouchCoopHttpRequest.TryReadAsync(hub, token);
                await Send(hub, fixture.Response);
                await release.Task.WaitAsync(token);
                await Send(hub, chunks);
            };
            await Send(stream, Get(1));
            await Answer(input, "");
            fixture.HubOverride = null;
            await Send(stream, Get(2, "Connection: close\r\n"));
            release.SetResult();
            var received = new char[chunks.Length];
            await input.ReadBlockAsync(received, token);
            RelayExpect(new string(received) == chunks, "complete chunks before the pipelined answer");
            await Answer(input, chunks, "close");
        }, tls: true);

        async Task EndsAfterFirst(string header, string connection)
        {
            fixture.Response = header;
            fixture.Body = "abc"u8.ToArray();
            await Exchange(async (stream, input) =>
            {
                await Send(stream, Get(1) + Get(2));
                await Answer(input, "abc", connection);
            });
        }
        await EndsAfterFirst("HTTP/1.1 200 OK\r\nContent-Length: 8\r\n\r\n", "keep-alive");
        await EndsAfterFirst("HTTP/1.1 200 OK\r\n\r\n", "close");
        await EndsAfterFirst("HTTP/1.1 200 OK\r\nConnection: Content-Length\r\nContent-Length: 3\r\n\r\n", "close");
        fixture.Response = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n";
        fixture.Body = "3\r\nabc\r\n0\r\n"u8.ToArray();
        await Exchange(async (stream, input) =>
        {
            await Send(stream, Get(1) + Get(2));
            await Answer(input, "3\r\nabc\r\n0\r\n");
        });
        fixture.Response = "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\n\r\n";
        fixture.Body = [];
        await Exchange(async (stream, input) =>
        {
            await Send(stream, Get(1) + Get(2));
            await Answer(input, "", "close", 401);
        });
        fixture.OnRequest = ServeFile;
        await Exchange(async (stream, input) =>
        {
            await Send(stream, Get(1));
            await Answer(input, Body(1));
            await (seat ? fixture.Server : server).StopGenerationAsync(cancellationToken: token);
            await Send(stream, Get(2));
            await Answer(input, Body(2), "close");
        });
        fixture.OnRequest = null;
        if (seat)
        {
            await fixture.Server.StartAsync(token);
            fixture.Response = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n";
            fixture.Body = [];
            await Exchange(async (stream, input) =>
            {
                await Send(stream, Get(1));
                await Answer(input, "");
                fixture.ExitSeat();
                await Send(stream, Get(2));
                await Answer(input, "", "close", 410);
            });
        }
    }
}
