using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private static async Task SessionProcessAsync(bool seat, CancellationToken token, Action<bool, string> check)
    {
        using var files = new TempStaticRoot();
        string Write(string name, string content)
        {
            var path = Path.Combine(files.Path, name);
            File.WriteAllText(path, content);
            return path;
        }
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var hostHub = new TcpListener(IPAddress.Loopback, 0);
        using var seatHub = new TcpListener(IPAddress.Loopback, 0);
        hostHub.Start();
        seatHub.Start();
        static string Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port.ToString();
        var hostToken = new string('a', 64);
        var seatToken = new string('b', 64);
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { typeof(BrowserServerRouteTests).Assembly.Location, "session-host",
                Write("server.pem", certificate.ExportCertificatePem()), Write("server.key", key.ExportPkcs8PrivateKeyPem()),
                Port(hostHub), Write("host.token", hostToken), "1920", "1080" },
        };
        if (seat)
        {
            foreach (var arg in new[] { "seat", "Alex", Port(seatHub), Write("seat.token", seatToken), Write("audio.token", SeatAudioToken) })
                start.ArgumentList.Add(arg);
        }
        else start.ArgumentList.Add("shared");
        start.Environment["COUCHCOOP_SESSION_HOST_BIND"] = "127.0.0.1";
        start.Environment["GRC_LIVE_ALLOWED_ORIGINS"] = AllowedPageOrigin;
        start.Environment["COUCHCOOP_SESSION_B"] = "1";
        start.Environment["COUCHCOOP_SAVE_BACKUPS"] = "off";
        start.Environment.Remove("COUCHCOOP_AUDIO");
        start.Environment.Remove(SessionWebTransport.EnvironmentVariable);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start session-host.");
        var lines = new List<string>();
        Task Command(string command) => child.StandardInput.WriteLineAsync(command);
        async Task<string> Until(string prefix)
        {
            while (await child.StandardOutput.ReadLineAsync(token) is { } line)
            {
                lines.Add(line);
                if (line.StartsWith(prefix, StringComparison.Ordinal)) return line;
            }
            throw new InvalidOperationException($"session-host ended before {prefix}");
        }

        try
        {
            var port = (await Until("session ready ")).Split(' ')[2];
            var origin = $"127.0.0.1:{port}";
            using var http = new HttpClient();
            using var offer = JsonDocument.Parse(await http.GetStringAsync($"http://{origin}/client/session/offer.json?minor=1", token));
            check(offer.RootElement.GetProperty("autoSeat").GetBoolean()
                && offer.RootElement.TryGetProperty("audio", out var audio) == seat && (!seat || audio.GetBoolean()),
                "the process offers a playable screen and sound on the seat alone");

            var pictures = new Dictionary<ClientWebSocket, uint>();
            async Task<JsonElement> Next(ClientWebSocket socket, string type)
            {
                while (await SessionWire.ReadAsync(socket, token, true) is { } message)
                {
                    var kind = message.GetProperty("type").GetString();
                    if (kind == "denied") throw new InvalidOperationException(message.GetProperty("text").GetString());
                    if (kind == "objects")
                        Expect(pictures.TryGetValue(socket, out var frame) && message.GetProperty("frame").GetUInt32() == frame
                            && message.GetProperty("objects").EnumerateArray().ToArray() is [var row]
                            && row.GetProperty("instanceId").GetString() == $"{frame}01", "only this device's picture");
                    if (kind == type) return message;
                }
                throw new InvalidOperationException($"session-host closed before {type}");
            }

            string? route = null;
            async Task Join(ClientWebSocket socket, uint frame, string streamId)
            {
                await socket.ConnectAsync(new Uri($"ws://{origin}{SessionWire.Control}"), token);
                await SendControlAsync(socket, IdentityJoinText[..^1] + ",\"audio\":true}");
                var attempt = seat ? default : await Next(socket, "attempt");
                var stream = await Next(socket, "stream");
                if (seat) attempt = await Next(socket, "attempt");
                var descriptor = stream.GetProperty("descriptor");
                route ??= descriptor.GetProperty("url").GetString();
                check(descriptor.GetProperty("url").GetString() == route
                    && descriptor.GetProperty("token").GetString() == (seat ? seatToken : hostToken)
                    && descriptor.TryGetProperty("audio", out var track) == seat
                    && (!seat || track.GetProperty("token").GetString() == SeatAudioToken),
                    "same route and the chosen capture's credentials");
                pictures.Add(socket, frame);
                await Command($"picture {frame} {frame}01 {streamId}");
                // Wait for the child to select the picture before its receipt can arrive over the socket.
                await Command("requests");
                await Until("session requests ");
                await SendControlAsync(socket, JsonSerializer.Serialize(new { type = "firstFrame", viewGeneration = 1,
                    attemptId = attempt.GetProperty("attemptId").GetString(), streamId }));
                await Next(socket, "objects");
            }
            async Task Edge(ClientWebSocket socket, int id, string button, bool pressed)
            {
                await SendControlAsync(socket, JsonSerializer.Serialize(new { type = "input", viewGeneration = 1,
                    requestId = id, sequence = id, displayedRevision = 5,
                    action = new { kind = "button", x = 2, y = 3, button, pressed } }));
                check((await Next(socket, "result")).GetProperty("outcome").GetString() == "ok", "process accepted input");
            }
            async Task Listen(ClientWebSocket socket, bool on)
            {
                await ListenAsync(socket, on);
                check((await Next(socket, "audio")).GetProperty("state").GetString() == (on ? "on" : "off"),
                    "the listener's own audio state");
            }
            async Task Leave(ClientWebSocket socket, string streamId, int releases)
            {
                await Command("left " + streamId);
                await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
                while (await SessionWire.ReadAsync(socket, token, true) is not null) { }
                await Until($"session release {releases}");
            }

            using var first = new ClientWebSocket();
            using var second = new ClientWebSocket();
            using var returned = new ClientWebSocket();
            string a = new('a', 32), b = new('b', 32), c = new('c', 32);
            await Join(first, 1, a);
            await Join(second, 2, b);
            await CheckCaptureRouteAsync(new Uri($"ws://{origin}{route}"), seat ? seatHub : hostHub, token);
            await Edge(first, 1, "left", true);
            await Edge(second, 1, "right", true);
            await Edge(second, 2, "right", false);
            if (seat)
            {
                await Listen(first, true);
                await Listen(second, true);
                await Listen(first, false);
                await Command("sound");
                check(await Until("session sound ") == "session sound opens=1 closes=0", "muting one keeps the link");
            }
            await Leave(first, a, 1);
            await Join(returned, 3, c);
            await Edge(returned, 1, "middle", true);
            await Edge(returned, 2, "middle", false);
            await Next(second, "objects");
            await Next(returned, "objects");
            if (seat)
            {
                await Listen(second, false);
                await Command("sound");
                check(await Until("session sound ") == "session sound opens=1 closes=1", "the last mute closes the link");
            }
            await Leave(second, b, 2);
            await Leave(returned, c, 3);
            await Command("stop");
            await Until("session pack requests ");
            await child.WaitForExitAsync(token);
            check(child.ExitCode == 0, "session-host ended normally");
            var bindings = lines.Where(line => line.StartsWith("session bound ")).Select(line => line.Split(' ')).ToArray();
            check(bindings.Select(parts => parts[3]).SequenceEqual([a, b, c])
                && bindings.Select(parts => parts[2]).Distinct().Count() == 3, "each receipt identifies the current connection");
            var inputs = lines.Where(line => line.StartsWith("session input ")).Select(line =>
            {
                var parts = line.Split(' ', 4);
                using var action = JsonDocument.Parse(parts[3]);
                return (parts[2], action.RootElement.GetProperty("control").GetString(), action.RootElement.GetProperty("pressed").GetBoolean());
            });
            check(inputs.SequenceEqual([(bindings[0][2], "left", true), (bindings[1][2], "right", true),
                (bindings[1][2], "right", false), (bindings[2][2], "middle", true), (bindings[2][2], "middle", false)]),
                "one execution per edge with its picture's device");
            check(lines.Count(line => line == "session release-all") == 1, "only the departure holding a button releases all");
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
    }

    private static async Task CheckCaptureRouteAsync(Uri url, TcpListener hub, CancellationToken token)
    {
        using var viewer = new ClientWebSocket();
        viewer.Options.AddSubProtocol("render-stream.24");
        var connecting = viewer.ConnectAsync(url, token);
        using var peer = await hub.AcceptTcpClientAsync(token);
        using var capture = await OpenCaptureAsync(peer, token);
        await connecting;
        await capture.SendAsync("frame"u8.ToArray(), WebSocketMessageType.Binary, true, token);
        var bytes = new byte[5];
        var received = await viewer.ReceiveAsync(bytes, token);
        Expect(received.EndOfMessage && bytes.AsSpan().SequenceEqual("frame"u8), "the capture answers through the public relay");
    }

    private static async Task<WebSocket> OpenCaptureAsync(TcpClient peer, CancellationToken token)
    {
        var stream = peer.GetStream();
        var request = await CouchCoopHttpRequest.TryReadAsync(stream, token);
        Expect(request is { IsWebSocketUpgrade: true, Path: "/render-stream" }, "the public relay reaches the expected capture");
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(
            request!.Header("Sec-WebSocket-Key") + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: {accept}\r\nSec-WebSocket-Protocol: render-stream.24\r\n\r\n"), token);
        return WebSocket.CreateFromStream(stream, true, "render-stream.24", TimeSpan.FromSeconds(30));
    }
}
