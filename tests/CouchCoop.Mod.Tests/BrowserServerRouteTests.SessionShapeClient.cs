using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Tests;

internal sealed partial class BrowserServerRouteTests
{
    private static async Task ShapeClientAsync(CancellationToken token, Action<bool, string> check)
    {
        using var hub = new TcpListener(IPAddress.Loopback, 0);
        hub.Start();
        var shapes = Channel.CreateUnbounded<double?>();
        var host = new SessionHost
        {
            Port = ((IPEndPoint)hub.LocalEndpoint).Port,
            ShapeRequested = aspect => shapes.Writer.TryWrite(aspect),
        };
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RosterRead = () => PlayerNameRosterTests.Lobby(new RosterLobbySeat("p:1", "Host", null, true)),
        };
        var previous = Environment.GetEnvironmentVariable("GRC_LIVE_ALLOWED_ORIGINS");
        Environment.SetEnvironmentVariable("GRC_LIVE_ALLOWED_ORIGINS", AllowedPageOrigin);
        try
        {
            await WithSessionServerAsync(host, async (server, _, _) =>
            {
                using var log = new StringWriter();
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
                var client = new SessionShapeClient(log).RunAsync(
                    [server.BaseUri!.ToString(), "Host", "3@50", "2@1000"], lifetime.Token);
                try
                {
                    var capture = ServeAsync();
                    await Task.WhenAny(client, capture).Unwrap();
                    await capture;
                }
                finally { lifetime.Cancel(); }

                var lines = log.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
                check(lines.Select(line => line.Split(" ms  ")[1]).Take(6).SequenceEqual([
                    "join 1 aspect 3", "size 2520x1080", "aspect 2", "ending 1 presentation",
                    "rejoin 2 aspect 2", "size 2160x1080"]), "the scripted client reports both sizes and the return in order");
                check(lines[^1].Split("longest picture gap ") is [_, var gap]
                    && double.Parse(gap.Split(' ')[0], CultureInfo.InvariantCulture) >= 50
                    && gap.EndsWith("across 2 pictures") && host.Receipts == 2,
                    "the gap spans the timed change and counts only transactions across the two connections");

                async Task ServeAsync()
                {
                    var stop = lifetime.Token;
                    check(await shapes.Reader.ReadAsync(stop) == 3, "script starts with the first shape");
                    using var first = await hub.AcceptTcpClientAsync(stop);
                    using var initial = await OpenCaptureAsync(first, stop);
                    await PictureAsync(initial, 2520, stop);
                    check(await shapes.Reader.ReadAsync(stop) == 2, "script sends the timed aspect");
                    await host.AdvanceShapeAsync(400);
                    await host.Released.Task.WaitAsync(stop);
                    initial.Abort();
                    check(host.Capture!.PresentationSizes.SequenceEqual([(2160, 1080)]), "ending released the old view");
                    await OnGameThread(() => host.Capture.EmitPresentationChanged(2160, "next"));
                    check(await shapes.Reader.ReadAsync(stop) == 2, "script rejoins with its latest shape");
                    using var second = await hub.AcceptTcpClientAsync(stop);
                    using var resized = await OpenCaptureAsync(second, stop);
                    await PictureAsync(resized, 2160, stop);
                    await client;
                }
            }, IPAddress.Loopback, realSwap: true, facts: facts);
        }
        finally { Environment.SetEnvironmentVariable("GRC_LIVE_ALLOWED_ORIGINS", previous); }

        async Task PictureAsync(WebSocket socket, int width, CancellationToken stop)
        {
            async Task<JsonElement> ReceiveAsync()
            {
                var buffer = new byte[4096];
                var part = await socket.ReceiveAsync(buffer, stop);
                check(part.EndOfMessage && part.MessageType == WebSocketMessageType.Text, "capture gets one control record");
                return JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, part.Count));
            }
            Task RecordAsync(object record, bool session = false)
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(record);
                using var bytes = new MemoryStream();
                using var writer = new BinaryWriter(bytes);
                if (session) writer.Write("GRSO\r\n\u001a\n"u8);
                writer.Write(8 + json.Length);
                writer.Write(json.Length);
                writer.Write(json);
                writer.Write(0);
                return socket.SendAsync(bytes.ToArray(), WebSocketMessageType.Binary, true, stop);
            }

            var hello = await ReceiveAsync();
            check(hello.GetProperty("token").GetString() == host.Token && hello.GetProperty("presentation_css_w").GetInt32() == width,
                "receiver uses the host descriptor");
            var id = Guid.NewGuid().ToString("N");
            await RecordAsync(new { type = "session", protocol = "render-stream/24", stream = new { stream_id = id } }, true);
            await RecordAsync(new { type = "resource" });
            await RecordAsync(new { type = "transaction", seq = 1 });
            var ack = await ReceiveAsync();
            check(ack.GetProperty("type").GetString() == "ack" && ack.GetProperty("seq").GetInt32() == 1
                && ack.GetProperty("stream_id").GetString() == id, "receiver returns credit on the current stream");
        }
    }
}
