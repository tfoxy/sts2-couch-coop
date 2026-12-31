using System.Text.Json;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Server.LanRtc;
using Transport = LanRtcTunnelTests.FakeTransport;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    internal static async Task RunLanRtcRelayRoutesAsync()
    {
        var oldOrigins = Environment.GetEnvironmentVariable("GRC_LIVE_ALLOWED_ORIGINS");
        Environment.SetEnvironmentVariable("GRC_LIVE_ALLOWED_ORIGINS", "http://127.0.0.1:13337");
        try
        {
            await CouchCoopGameFactsTests.WithSourceAsync(new CouchCoopGameFactsTests.FakeFacts(), async () =>
            {
                await using var fixture = await RenderRelayFixture.StartAsync();
                var transport = new Transport();
                await using (var tunnel = new LanRtcTunnel(transport, fixture.PublicServer, LanRtcWebSocketTests.Candidate))
                {
                    transport.WebSocketRequest($"/ws?seat={fixture.Host.RenderStreamSeatRoute}&{GatedQuery}");
                    LanRtcWebSocketTests.ExpectUpgrade(await transport.ReadMessageAsync(), null);
                    LanRtcWebSocketTests.EmitMessage(transport, 1, "{\"type\":\"ping\",\"t0\":123}"u8.ToArray());
                    var pong = false;
                    for (var index = 0; index < 32; index++)
                    {
                        var message = await LanRtcWebSocketTests.ReadLogicalAsync(transport);
                        using var json = JsonDocument.Parse(message.Data);
                        if (json.RootElement.GetProperty("type").GetString() == "pong")
                        { pong = json.RootElement.GetProperty("t0").GetInt32() == 123; break; }
                    }
                    Expect(pong, "seat WebSocket relay answers a ping through the tunnel");
                    transport.Emit(new(LanRtcEventKind.Closed, 1, 1));
                    await transport.ResponseAsync();
                }
                // The tunnel is the Website's way in and sends its origin. The older page it serves does not stream,
                // so the stream routes refuse it and nothing reaches the capture.
                var lastRequest = fixture.LastRequest;
                transport = new Transport();
                await using (var tunnel = new LanRtcTunnel(transport, fixture.PublicServer, LanRtcWebSocketTests.Candidate))
                {
                    transport.WebSocketRequest($"/render-stream/{fixture.Host.RenderStreamSeatRoute}/ws", ["render-stream.24"],
                        [["Authorization", "Bearer test-token"]]);
                    var response = await transport.ResponseAsync();
                    using var head = JsonDocument.Parse(response[0].Data);
                    Expect(head.RootElement.GetProperty("s").GetInt32() == 403 && ReferenceEquals(lastRequest, fixture.LastRequest),
                        "the Website's tunnel gets no stream");
                }
            });
        }
        finally { Environment.SetEnvironmentVariable("GRC_LIVE_ALLOWED_ORIGINS", oldOrigins); }
    }
}
