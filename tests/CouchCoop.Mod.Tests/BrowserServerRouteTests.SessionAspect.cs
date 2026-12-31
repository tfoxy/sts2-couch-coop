using System.Text;
using System.Text.Json;
using System.Net.WebSockets;
using System.Threading.Channels;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Session;

internal sealed partial class BrowserServerRouteTests
{
    private static string AspectJoin(string value) => SessionJoinText[..^1] + ",\"minor\":1,\"aspect\":" + value + "}";
    private static string AspectRequest(string value, uint generation = 1)
        => $$"""{"type":"aspect","viewGeneration":{{generation}},"aspect":{{value}}}""";

    private static void SessionAspectParserChecks(Action<bool, string> check)
    {
        using var vectors = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "host-vectors", "aspect.json")));
        static JsonElement Parse(string text) => SessionWire.Parse(Encoding.UTF8.GetBytes(text));
        static bool Accepted(Action read)
        {
            try { read(); return true; }
            catch (JsonException) { return false; }
        }

        foreach (var scenario in vectors.RootElement.EnumerateObject())
        {
            foreach (var step in scenario.Value.EnumerateArray())
            {
                var expected = step.GetProperty("expected");
                if (!expected.TryGetProperty("effects", out var effects)) continue;
                foreach (var effect in effects.EnumerateArray())
                {
                    if (!effect.TryGetProperty("message", out var message)) continue;
                    var type = message.GetProperty("type").GetString();
                    if (type == "join" && message.TryGetProperty("aspect", out _))
                    {
                        var layer = message.GetProperty("layer").GetString();
                        // The game-independent vector names its example seat differently.
                        var wire = Parse(message.GetRawText().Replace("\"seat1\"", "\"seat-2\""));
                        var supported = layer == "C" || (layer == "B" && SessionProfile.Enabled)
                            || (layer == "A" && SessionProfile.Predictor is not null);
                        check(Accepted(() => SessionWire.Join(wire)) == supported, $"{scenario.Name}: join shape in layer {layer}");
                    }
                    if (type == "aspect")
                        check(SessionWire.Aspect(Parse(message.GetRawText()), true) == message.GetProperty("aspect").GetDouble(),
                            $"{scenario.Name}: the wire shape is accepted exactly");
                }
            }
        }

        foreach (var name in new[] { "invalid-join-aspect", "invalid-aspect-event" })
        {
            foreach (var step in vectors.RootElement.GetProperty(name).EnumerateArray())
            {
                if (!step.GetProperty("expected").TryGetProperty("error", out var error) || error.GetString() != "invalid_input") continue;
                var value = step.GetProperty("input").GetProperty("event").GetProperty("aspect").GetRawText();
                check(!Accepted(() => SessionWire.Join(Parse(AspectJoin(value)))), $"join refuses {value}");
                check(!Accepted(() => SessionWire.Aspect(Parse(AspectRequest(value)), true)), $"aspect refuses {value}");
            }
        }
        check(!Accepted(() => SessionWire.Join(Parse(SessionJoinText[..^1] + ",\"aspect\":2}"))), "legacy join refuses shape");
        check(!Accepted(() => SessionWire.Aspect(Parse(AspectRequest("2")), false)), "legacy control refuses shape");
        check(!Accepted(() => SessionWire.Aspect(Parse("""{"type":"aspect","viewGeneration":1}"""), true)), "aspect is required");
        check(!Accepted(() => SessionWire.Aspect(Parse(AspectRequest("2")[..^1] + ",\"extra\":true}"), true)), "aspect has exact fields");
        foreach (var minor in new[] { false, true })
        {
            using var offer = JsonDocument.Parse(SessionWire.Offer(true, null, false, minor));
            check(offer.RootElement.TryGetProperty("aspect", out var shape) == minor && (!minor || shape.GetBoolean()),
                "picture shape is offered only with a minor");
        }
    }

    private static async Task SessionAspectRoutesAsync(CancellationToken token, Action<bool, string> check)
    {
        var capture = RenderStreamSelf.Enabled;
        RenderStreamSelf.MarkLoaded();
        try
        {
            foreach (var (join, expected) in new[]
            {
                (SessionJoinText, 1920), (SessionJoinText[..^1] + ",\"minor\":1}", 1920),
                (AspectJoin("0.25"), 1920), (AspectJoin("5"), StreamingSeatLaunch.DefaultMaxPresentationWidth),
            })
            {
                var host = new SessionHost();
                var requests = Channel.CreateUnbounded<double?>();
                host.ShapeRequested = value => requests.Writer.TryWrite(value);
                await WithSessionServerAsync(host, async (server, runtime, access) =>
                {
                    var link = await ConnectSessionAsync(server, token);
                    using var socket = link.Socket;
                    await SendControlAsync(socket, join);
                    var stream = await UninterruptedResultAsync(socket, "stream", token);
                    check(stream.GetProperty("descriptor").GetProperty("presentation").EnumerateArray()
                        .Select(size => size.GetInt32()).SequenceEqual([expected, 1080]), "the first picture has the join width");
                    check(host.Capture!.ArmCalls == 1 && host.Capture.PresentationSizes.Count == 0
                        && host.Capture.Options!["GRC_ROOT_SIZE"] == $"presentation:{expected}x1080", "initial width is set before arming");
                    _ = await requests.Reader.ReadAsync(token);
                    if (join == AspectJoin("5"))
                    {
                        access.Set(false);
                        var revoked = await UninterruptedResultAsync(socket, "access", token);
                        check(!revoked.GetProperty("allowed").GetBoolean(), "shape test has no play access");
                        await SendControlAsync(socket, AspectRequest("5.0"));
                        await SendControlAsync(socket, AspectRequest("4.9"));
                        check(await requests.Reader.ReadAsync(token) == 4.9 && host.Capture.PresentationSizes.Count == 0,
                            "a changed shape without access reaches the capture without changing an equal width");
                        // A request from another attempt is refused without setting a shape.
                        await SendControlAsync(socket, AspectRequest("2", 2));
                        _ = await UninterruptedResultAsync(socket, "denied", token);
                        check(!requests.Reader.TryRead(out _), "a foreign generation changes no shape");
                    }
                    else if (join == SessionJoinText[..^1] + ",\"minor\":1}")
                    {
                        await SendControlAsync(socket, AspectRequest("2"));
                        check(await requests.Reader.ReadAsync(token) == 2, "the first shape may arrive after the stream");
                        await host.AdvanceShapeAsync(1999);
                        check(host.SessionPublication.Ready && host.Capture.PresentationSizes.Count == 0,
                            "the existing picture stays ready during the widening delay");
                        await host.AdvanceShapeAsync(1);
                        await CheckEndingAsync(socket, token, check);
                        check(!host.SessionPublication.Ready && host.Capture.PresentationSizes.Count == 0,
                            "a first shape after stream negotiates ending before capture changes");
                    }
                    else if (join == SessionJoinText)
                    {
                        await SendControlAsync(socket, AspectRequest("2"));
                        _ = await UninterruptedResultAsync(socket, "denied", token);
                        check(!requests.Reader.TryRead(out _), "a legacy control cannot set a shape");
                    }
                    else await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
                    await link.Done.WaitAsync(token);
                    if (join == SessionJoinText[..^1] + ",\"minor\":1}")
                        check(host.Capture.PresentationSizes.SequenceEqual([(2160, 1080)]), "close releases the requested width");
                }, realSwap: true);
            }
            await NewcomerShapeRoutesAsync(token, check);
            await PendingShapeJoinAsync(cancel: false, widen: false, returning: false, token, check);
            await PendingShapeJoinAsync(cancel: true, widen: false, returning: false, token, check);
            await PendingShapeJoinAsync(cancel: false, widen: true, returning: false, token, check);
            await PendingShapeJoinAsync(cancel: false, widen: false, returning: true, token, check);
            await ReplacementAsync(token, check);
            foreach (var release in new[] { true, false })
                await DragResizeAsync(release, token, check);
            await DropAndReturnAsync(token, check);
            foreach (var pagesFirst in new[] { true, false })
            foreach (var pagesLeaveFirst in new[] { true, false })
                await MixedShapeAsync(pagesFirst, pagesLeaveFirst, token, check);
            await MixedShapeAsync(pagesFirst: false, pagesLeaveFirst: true, token, check, mirrorFirst: true);
            await ShapeClientAsync(token, check);
        }
        finally
        {
            typeof(RenderStreamSelf).GetProperty(nameof(RenderStreamSelf.Enabled))!.SetValue(null, capture);
        }
    }

    private static async Task RelayedSessionAspectAsync(CancellationToken token, Action<bool, string> check)
    {
        var capture = RenderStreamSelf.Enabled;
        RenderStreamSelf.MarkLoaded();
        try
        {
            var requests = Channel.CreateUnbounded<double?>();
            await SessionSeatsAsync(token, minor1: true, joinAspect: 5,
                prepare: (seat, _) => seat.ShapeRequested = value => requests.Writer.TryWrite(value),
                joined: async (socket, _, _, seat) =>
                {
                    var seatCapture = seat.Capture!;
                    check(await requests.Reader.ReadAsync(token) == 5 && seatCapture.ArmCalls == 1
                        && seatCapture.PresentationSizes.Count == 0, "the cold seat arms once with the relayed join shape");
                    await SendControlAsync(socket, AspectRequest("4.9"));
                    check(await requests.Reader.ReadAsync(token) == 4.9 && seatCapture.PresentationSizes.Count == 0,
                        "relayed aspect updates reach the seat's renderer");
                    await SendControlAsync(socket, AspectRequest("0"));
                    _ = await UninterruptedResultAsync(socket, "denied", token);
                    check(!requests.Reader.TryRead(out _), "invalid relayed aspect does not reach the renderer");
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
                });
            await SessionSeatsAsync(token, minor1: true, joinAspect: 3, presentationReturn: check);
            foreach (var aspect in new[] { "2", null })
                await SessionSeatsAsync(token, minor1: true, joinAspect: 3,
                    shapeNewcomer: (server, seat, first, bothEnds) =>
                        NewcomerPictureAsync(server, seat, first, bothEnds, aspect, true, false, false, token, check));
        }
        finally
        {
            typeof(RenderStreamSelf).GetProperty(nameof(RenderStreamSelf.Enabled))!.SetValue(null, capture);
        }
    }
}
