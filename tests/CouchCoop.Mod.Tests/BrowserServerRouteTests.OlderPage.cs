using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Session;
using System.Net.WebSockets;
using System.Text.Json;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    // Recorded from the v0.7.4 page with the new renderer stored as its choice, on a 2340x1080 phone.
    private const string OlderWatch = """{"type":"watch","on":true,"renderer":"stream","rendererProtocol":2}""";
    private const string OlderStreamRequest =
        """{"type":"renderer","rendererProtocol":2,"renderer":"stream","aspect":2.1666666666666665}""";
    private const string OlderMirrorRequest = """{"type":"renderer","rendererProtocol":2,"renderer":"mirror"}""";
    // Its stream's still background, in the shape that page sends it.
    // The members a tap of that page's stream view added, naming the thing it pointed at. Nothing reads them: the
    // tap runs where it was made.
    private const string OlderPointerTarget = """ "targetScene":"res://scenes/ui/end_turn_button.tscn","targetPath":".","targetInstance":"28773455","localX":12.5,"localY":8""";
    private const string OlderStillSettings = """{"type":"settings","requestId":"settings:1","streamStaticBg":true,"streamStaticBgSource":"/bg/glory?v=1","streamStaticBgSourceFor":"seat:1:/bg/glory?v=1","streamStaticBgReady":"/bg/glory?v=1"}""";

    // Its stream's own settings, with the keys that page's code sends.
    private const string OlderStreamSettings = """{"type":"settings","requestId":"settings:2","streamFreezeSpines":true,"streamStaticParticles":true,"streamClientDecor":false,"streamClientTweens":false,"streamClientFlipbooks":true}""";

    // That page asks for the stream only when a session offers it, so no session does. A page that holds an offer
    // from before the host was updated still asks, and is refused until it draws with its own renderer.
    internal static async Task RunOlderPageAsync()
    {
        // A host with a capture loaded, which is one that used to make the offer.
        var capture = RenderStreamSelf.Enabled;
        RenderStreamSelf.MarkLoaded();
        try { await RunOlderPagesAsync(); }
        finally
        {
            typeof(RenderStreamSelf).GetProperty(nameof(RenderStreamSelf.Enabled))!.SetValue(null, capture);
        }
        await RunSavedSeatJoinsAsync();
        Console.WriteLine("older page: ok");
    }

    // The host's screen admits input that names no presentation. A session client on that screen cannot use that way:
    // its socket takes its own input records only, so an old page's record neither runs nor passes a check.
    private static async Task RunSessionInputWithoutPresentationAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var host = new SessionHost();
        await WithSessionServerAsync(host, async (server, runtime, access) =>
        {
            var (socket, done) = await ConnectSessionAsync(server, token, origin: null);
            using (socket)
            {
                await SendControlAsync(socket, SessionHostShadersJoinText);
                while (await SessionWire.ReadAsync(socket, token) is { } record
                    && record.GetProperty("type").GetString() != "stream") { }
                runtime.ResetActionProbe();
                await SendControlAsync(socket,
                    """{"type":"input","requestId":"old-record","kind":"key","key":"Space","pressed":true,"ack":true}""");
                while (await SessionWire.ReadAsync(socket, token) is { } record)
                    Expect(record.GetProperty("type").GetString() != "input-result", "a session socket answers no old record");
                await done.WaitAsync(token);
                Expect(runtime.LastActionRequest is null, "a session client's record without a presentation never runs");
                Expect(runtime.SceneSubscribeCount == 0, "a session viewer of the host's screen starts no whole-scene watcher");
            }
        }, realSwap: true);
    }

    private static async Task RunOlderPagesAsync()
    {
        await RunSessionInputWithoutPresentationAsync();
        foreach (var seat in new[] { true, false })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var token = deadline.Token;
            var screen = seat ? "a seat" : "the host's screen";
            var host = new SessionHost();
            await WithSessionServerAsync(host, async (server, runtime, access) =>
            {
                var (socket, done) = await ConnectSessionAsync(server, token, origin: null, path: "/ws?" + StreamingQuery);
                using (socket)
                {
                    // A seat's page needs the presentation facts; on the host's screen they would read as an offer.
                    long? Offered(JsonDocument session, string? refusal)
                    {
                        var root = session.RootElement;
                        Expect(!root.TryGetProperty("renderStream", out var _) && !root.TryGetProperty("renderStreamLan", out var _)
                            && !root.TryGetProperty("renderStreamUnavailableReason", out var _), $"{screen}: no stream offer");
                        var present = root.TryGetProperty("rendererState", out var state);
                        Expect(present == (seat || refusal is not null), $"{screen}: renderer state only where it is needed");
                        if (!present) return null;
                        Expect(state.GetProperty("state").GetString() == (refusal is null ? "mirror" : "failed")
                            && (state.TryGetProperty("reason", out var reason) ? reason.GetString() : null) == refusal,
                            $"{screen}: renderer state {state.GetRawText()}");
                        return state.GetProperty("presentationEpoch").GetInt64();
                    }

                    async Task<long?> RefreshedAsync(string requestId, string? refusal)
                    {
                        await SendControlAsync(socket, "{\"type\":\"session-refresh\",\"requestId\":\"" + requestId + "\"}");
                        using var session = await ReadSessionAsync(socket, requestId);
                        return Offered(session, refusal);
                    }

                    async Task<JsonElement> PressAsync(string id, long? epoch)
                    {
                        runtime.ResetActionProbe();
                        await SendControlAsync(socket, "{\"type\":\"input\",\"requestId\":\"" + id
                            + "\",\"kind\":\"key\",\"key\":\"Space\",\"pressed\":true,\"ack\":true"
                            + (epoch is null ? "" : ",\"presentationEpoch\":" + epoch) + "}");
                        using var result = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "input-result"));
                        return result.RootElement.Clone();
                    }

                    var declared = false;

                    async Task RefusedAsync(string id, long? epoch, string why)
                    {
                        var result = await PressAsync(id, epoch);
                        Expect(result.TryGetProperty("code", out var code) && code.GetString() == "host-access-denied"
                            && runtime.LastActionRequest is null, $"{screen}: {why} ({result.GetRawText()})");
                    }

                    // The page draws the scene and its input lands, naming the epoch the session gave it, if any.
                    async Task PlaysAsync(string id, long? epoch)
                    {
                        await SendControlAsync(socket, """{"type":"scene-ack"}""");
                        runtime.PushSceneDelta(BuildSampleSceneDelta());
                        _ = await ReadNextWsMessageOfTypeAsync(socket, "scene-delta");
                        // Only a page that was told no presentation may name none, and no page may name another one.
                        if (epoch is { } current)
                        {
                            // A seat's socket that has not declared the renderer protocol yet reads as an old tab,
                            // which an unnamed input reloads.
                            if (declared)
                                await RefusedAsync(id + "-unnamed", null, "a page that holds a presentation must name it");
                            await RefusedAsync(id + "-stale", current + 1, "another presentation is refused");
                        }
                        else await RefusedAsync(id + "-stale", 999, "a presentation the screen does not have is refused");
                        var result = await PressAsync(id, epoch);
                        Expect(result.TryGetProperty("success", out var success) && success.GetBoolean()
                            && runtime.LastActionRequest?.RequestId == id,
                            $"{screen}: the old renderer's input lands ({result.GetRawText()})");

                        runtime.ResetActionProbe();
                        await SendControlAsync(socket, "{\"type\":\"input\",\"requestId\":\"" + id
                            + "-tap\",\"kind\":\"click\",\"coordX\":100,\"coordY\":200," + OlderPointerTarget
                            + (epoch is null ? "" : ",\"presentationEpoch\":" + epoch) + "}");
                        using var tap = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "input-result"));
                        Expect(tap.RootElement.TryGetProperty("success", out var tapped) && tapped.GetBoolean()
                            && runtime.LastActionRequest is { MouseX: 100, MouseY: 200 },
                            $"{screen}: a tap that still names a target runs where it was made ({tap.RootElement.GetRawText()})");
                    }

                    using (var hello = await ReadSessionAsync(socket)) Offered(hello, null);
                    await SendControlAsync(socket, OlderWatch);
                    var unseen = await RefreshedAsync("before-the-scene", null);
                    await RefusedAsync("before-the-scene", unseen, "no input lands before the page has the whole scene");
                    await PlaysAsync("stored-choice", await RefreshedAsync("watching", null));
                    // Naming no presentation gives the host's screen no way past the watch itself.
                    if (!seat)
                    {
                        await SendControlAsync(socket, """{"type":"watch","on":false}""");
                        await RefusedAsync("unwatched", null, "input from a page that stopped watching is refused");
                        await SendControlAsync(socket, OlderWatch);
                        await PlaysAsync("watching-again", await RefreshedAsync("rewatched", null));
                    }

                    await SendControlAsync(socket, OlderStreamRequest);
                    declared = true;
                    using (var refused = await ReadRendererAsync(socket, "failed")) Offered(refused, "no-capture");
                    // It waits for a new session before it shows its own picture again.
                    await SendControlAsync(socket, OlderMirrorRequest);
                    using (var again = await ReadRendererAsync(socket, "failed")) Offered(again, "no-capture");
                    await PlaysAsync("after-refusal", await RefreshedAsync("fallen-back", "no-capture"));
                    Expect(host.Capture!.ArmCalls == 0 && host.Pages.Length == 1
                        && !host.WantsRenderStream(host.Pages[0].Page), $"{screen}: the refused request arms nothing");

                    var stills = server.StaticBgViewerStateForTest();
                    await SendControlAsync(socket, OlderStillSettings);
                    await PlaysAsync("after-still-settings", await RefreshedAsync("stills", "no-capture"));
                    Expect(server.StaticBgViewerStateForTest() == stills,
                        $"{screen}: an older page's still settings change nothing");

                    var particles = CouchCoopStreamStaticParticles.StillParticles;
                    await SendControlAsync(socket, OlderStreamSettings);
                    await SendControlAsync(socket, """{"type":"session-refresh","requestId":"stream-settings"}""");
                    while (true)
                    {
                        using var answer = JsonDocument.Parse(await ReadWsMessageAsync(socket, token));
                        var type = answer.RootElement.GetProperty("type").GetString();
                        Expect(type != "action-result", $"{screen}: an older page's stream settings get no error");
                        if (type == "session" && answer.RootElement.GetProperty("requestId").GetString() == "stream-settings")
                            break;
                    }
                    Expect(CouchCoopStreamStaticParticles.StillParticles == particles && !server.StreamEffectsDesiredForTest,
                        $"{screen}: an older page's stream settings ask the capture for nothing");
                    await PlaysAsync("after-stream-settings", await RefreshedAsync("streamed", "no-capture"));

                    host.Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    socket.Abort();
                    await done.WaitAsync(token);
                    await host.Released.Task.WaitAsync(token);
                }
            }, seat: seat, realSwap: true);
        }
    }
}
