using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private static async Task AssertHttpPredictionDeniedAsync(WebSocket socket, CancellationToken token)
    {
        var join = ProfileJoinText.Replace("\"B\"", "\"A\"");
        await socket.SendAsync(Encoding.UTF8.GetBytes(join).AsMemory(), WebSocketMessageType.Text, true, token);
        var response = await SessionWire.ReadAsync(socket, token);
        Expect(response is { } first && first.GetProperty("type").GetString() == "denied"
            && first.GetProperty("text").GetString() == "Prediction requires HTTPS.",
            "HTTP prediction refused before joining");
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
    }

    private static async Task SessionHttpAsync(CancellationToken token, Action<bool, string> check)
    {
        const string client = "https://client.example";
        const string offer = "/client/session/offer.json";
        const string predictor = "/client/session/predictor.wasm";
        const string local = "192.168.1.5:13337";
        var host = new SessionHost();
        await WithSessionServerAsync(host, async (server, _, _) =>
        {
            async Task<string> Request(string path = offer, string? origin = client, string? authority = local,
                string peer = "::ffff:10.0.0.2", bool secure = false, string method = "GET")
            {
                var request = $"{method} {path} HTTP/1.1\r\n"
                    + (authority is null ? "" : $"Host: {authority}\r\n")
                    + (origin is null ? "" : $"Origin: {origin}\r\n") + "\r\n";
                using var bytes = new MemoryStream();
                bytes.Write(Encoding.ASCII.GetBytes(request));
                bytes.Position = 0;
                await server.ServeAsync(bytes, secure, IPAddress.Parse(peer), token);
                return Encoding.Latin1.GetString(bytes.ToArray().AsSpan(request.Length));
            }

            var response = await Request();
            check(response.StartsWith("HTTP/1.1 200") && response.Contains($"Access-Control-Allow-Origin: {client}\r\n")
                && response.Contains("\"layer\":\"B\"") && !response.Contains("\"layer\":\"A\"") && !response.Contains("prediction"),
                "HTTP offer includes B without A or its feature");
            check((await Request("/client/session/profile.json")).StartsWith("HTTP/1.1 200"), "HTTP profile");
            check((await Request(predictor)).StartsWith("HTTP/1.1 404"), "HTTP predictor unavailable");
            check((await Request(SessionWire.Control, "null")).StartsWith("HTTP/1.1 403"), "opaque control refused");
            check((await Request("/render-stream/unknown/ws", peer: "203.0.113.7")).StartsWith("HTTP/1.1 403"),
                "HTTP client relay refuses public peers before route lookup");

            check(host.Requests == "session requests offer=1 profile=1 predictor=1 control=1 relay=1",
                "fixture counts all routes including refused requests");
            check((await Request(predictor, origin: "null")).StartsWith("HTTP/1.1 403")
                && host.Requests == "session requests offer=1 profile=1 predictor=2 control=1 relay=1",
                "fixture counts a predictor refusal before origin admission");

            check((await Request("/render-stream/unknown/ws", origin: null, authority: "game.example",
                peer: "203.0.113.7")).StartsWith("HTTP/1.1 410"), "absent relay origin still reaches route validation");
            var tls = await Request(authority: "game.example", peer: "203.0.113.7", secure: true);
            check(tls.StartsWith("HTTP/1.1 200") && tls.Contains("\"layer\":\"A\"") == (SessionProfile.Predictor is not null),
                "HTTPS offer keeps predictor availability");
            check((await Request(predictor, secure: true)).StartsWith(SessionProfile.Predictor is null
                ? "HTTP/1.1 404" : "HTTP/1.1 200"), "HTTPS predictor follows the build");
            check((await Request(method: "OPTIONS")).StartsWith("HTTP/1.1 204"), "dedicated HTTP preflight");
            foreach (var authority in new[] { "10.0.0.1:1", "172.16.0.1", "172.31.255.254:65535", "169.254.3.4", "127.0.0.1", "game.local" })
                check((await Request(authority: authority, peer: "172.20.1.1")).StartsWith("HTTP/1.1 200"), authority);
            foreach (var authority in new[] { null, "game.local.example", "localhost", "192.168.1.5.example", "10.evil.example:13337",
                "203.0.113.9", "100.64.0.1", "172.15.255.255", "172.32.0.1", "127.0.0.2", "192.168.01.5", "192.168.1",
                "3232235781", "0xc0.0xa8.1.5", "[::1]", "[::ffff:192.168.1.5]", "10.0.0.1:0", "10.0.0.1:65536",
                "10.0.0.1:", "10.0.0.1:+80", "10.0.0.1/path", "user@10.0.0.1", "10.0.0.1?x" })
                check((await Request(authority: authority, origin: null)).StartsWith("HTTP/1.1 403"), $"refuse Host {authority}");
            foreach (var peer in new[] { "203.0.113.9", "::ffff:203.0.113.9", "100.64.0.1" })
                check((await Request(peer: peer)).StartsWith("HTTP/1.1 403"), $"refuse peer {peer}");
            foreach (var origin in new[] { CouchCoopWebOrigin.Resolve(), "null", "", client + "/", client + ".invalid" })
                check((await Request(origin: origin)).StartsWith("HTTP/1.1 403"), $"refuse Origin {origin}");

            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, null);
            try
            {
                check((await Request()).StartsWith("HTTP/1.1 403"), "no default dedicated origin");
                check((await Request("/render-stream/unknown/ws")).StartsWith("HTTP/1.1 403"),
                    "no default dedicated relay origin");
                check((await Request(origin: null)).StartsWith("HTTP/1.1 200"), "native HTTP without client origin");
                var link = await ConnectSessionAsync(server, token, secure: false, origin: null);
                using var socket = link.Socket;
                await SendControlAsync(socket, ProfileJoinText);
                using var stream = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "stream"));
                check(stream.RootElement.GetProperty("descriptor").GetProperty("resourceBase").GetString()
                    == "/render-stream/" + host.RenderStreamSeatRoute, "native HTTP B join streams");
                await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
                await link.Done.WaitAsync(token);
            }
            finally { Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, client); }
        });
    }
}
