using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;

internal sealed partial class BrowserServerRouteTests
{
    private static async Task CheckEndingAsync(ClientWebSocket socket, CancellationToken token, Action<bool, string> check)
    {
        var ending = await UninterruptedResultAsync(socket, "ending", token);
        using var vectors = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "host-vectors", "aspect.json")));
        var text = vectors.RootElement.GetProperty("ending-presentation").EnumerateArray()
            .Select(step => step.GetProperty("input"))
            .Where(input => input.TryGetProperty("event", out _))
            .Select(input => input.GetProperty("event"))
            .Single(e => e.TryGetProperty("text", out var record) && record.GetString()!.Contains("\"ending\""))
            .GetProperty("text").GetString();
        check(JsonElement.DeepEquals(ending, JsonSerializer.Deserialize<JsonElement>(text!)),
            "ending matches the presentation vector, including the attempt generation");
    }

    private static async Task ReplacementAsync(CancellationToken token, Action<bool, string> check)
    {
        var host = new SessionHost();
        await WithSessionServerAsync(host, async (server, runtime, access) =>
        {
            var shaped = await ConnectSessionAsync(server, token);
            using var first = shaped.Socket;
            await SendControlAsync(first, AspectJoin("2"));
            _ = await NextSettingsAsync(first);
            var old = await ConnectSessionAsync(server, token);
            using var plain = old.Socket;
            await SendControlAsync(plain, SessionJoinText[..^1] + ",\"minor\":1}");
            _ = await NextSettingsAsync(plain);
            host.Replace();
            await CheckEndingAsync(first, token, check);
            check(await SessionWire.ReadAsync(plain, token) is null, "a viewer without a shape gets only the usual close");
            await old.Done.WaitAsync(token);
            check(!shaped.Done.IsCompleted, "an equal-size replacement waits for the negotiated viewer");
            await SendControlAsync(first, """{"type":"input","viewGeneration":1,"sequence":1,"requestId":1,"displayedRevision":5,"action":{"kind":"key","key":"Space","pressed":true}}""");
            await first.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
            check(await SessionWire.ReadAsync(first, token) is null && runtime.LastActionRequest is null,
                "late input cannot execute or elicit a reply after ending");
            await shaped.Done.WaitAsync(token);
        });
    }

    private static async Task DragResizeAsync(bool release, CancellationToken token, Action<bool, string> check)
    {
        var changes = Channel.CreateUnbounded<double?>();
        var host = new SessionHost { ShapeRequested = value => changes.Writer.TryWrite(value) };
        await WithSessionServerAsync(host, async (server, runtime, access) =>
        {
            var link = await ConnectSessionAsync(server, token);
            using var viewer = new InputViewer(link.Socket, link.Done, false);
            await SendControlAsync(link.Socket, AspectJoin("3"));
            _ = await NextSettingsAsync(link.Socket);
            _ = await changes.Reader.ReadAsync(token);
            var initial = host.SessionPublication;
            var peer = await ConnectSessionAsync(server, token);
            using var spectator = peer.Socket;
            await SendControlAsync(spectator, AspectJoin("3"));
            _ = await NextSettingsAsync(spectator);
            _ = await changes.Reader.ReadAsync(token);
            await viewer.EdgeAsync(true, initial, token, check);
            await SendControlAsync(spectator, AspectRequest("2"));
            check(await changes.Reader.ReadAsync(token) == 2, "received a narrower wish during a drag");
            await host.AdvanceShapeAsync(400);
            await host.AdvanceShapeAsync(release ? 1000 : 2999);
            check(host.SessionPublication == initial, "a delivered press holds the picture past the quiet interval");
            if (release) await viewer.SendAsync(viewer.EdgeMessage(false, initial), token);
            else await host.AdvanceShapeAsync(1);
            await CheckEndingAsync(link.Socket, token, check);
            await CheckEndingAsync(spectator, token, check);
            await spectator.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
            await peer.Done.WaitAsync(token);
            check(!host.SessionPublication.Ready && host.Capture!.PresentationSizes.Count == 0,
                "after one close the other viewer still holds the fenced picture");

            var back = await ConnectSessionAsync(server, token);
            using var socket = back.Socket;
            await SendControlAsync(socket, AspectJoin("2").Replace("\"viewGeneration\":1", "\"viewGeneration\":2"));
            check(await changes.Reader.ReadAsync(token) == 2 && !host.SessionPublication.Ready,
                "the first returning attempt waits while its peer still holds the old revision");
            if (release)
                await link.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
            else
            {
                await host.AdvanceShapeAsync(1999);
                check(host.Capture!.PresentationSizes.Count == 0, "a silent viewer gets the close interval");
                await host.AdvanceShapeAsync(1);
                check(host.Capture.PresentationSizes.SequenceEqual([(2160, 1080)]), "capture proceeds at the two second limit");
            }
            check(await SessionWire.ReadAsync(link.Socket, token) is null, "only close follows ending");
            await link.Done.WaitAsync(token);
            check(host.Capture!.PresentationSizes.SequenceEqual([(2160, 1080)]), "exactly one resize follows the drag");

            check(!host.SessionPublication.Ready, "a returned viewer waits for capture to confirm the size");
            await OnGameThread(() => host.Capture.EmitPresentationChanged(2160, "resized"));
            var stream = await UninterruptedResultAsync(socket, "stream", token);
            check(stream.GetProperty("viewGeneration").GetInt32() == 2
                && stream.GetProperty("descriptor").GetProperty("presentation")[0].GetInt32() == 2160
                && stream.GetProperty("presentationRevision").GetInt64() == initial.Revision + 1,
                "the returning attempt gets the new picture on the same capture");
            await SendControlAsync(socket, """{"type":"leave","viewGeneration":2}""");
            await back.Done.WaitAsync(token);
        }, realSwap: true);
    }

    private static async Task DropAndReturnAsync(CancellationToken token, Action<bool, string> check)
    {
        var host = new SessionHost();
        await WithSessionServerAsync(host, async (server, runtime, access) =>
        {
            async Task<InputViewer> Open(string aspect)
            {
                var link = await ConnectSessionAsync(server, token);
                await SendControlAsync(link.Socket, AspectJoin(aspect));
                _ = await NextSettingsAsync(link.Socket);
                return new InputViewer(link.Socket, link.Done, false);
            }
            using var square = await Open("1");
            using var wide = await Open("3");
            var initial = host.SessionPublication;
            await square.LeaveAsync(true, token);
            await host.AdvanceShapeAsync(1999);
            using var back = await Open("1");
            await host.AdvanceShapeAsync(4001);
            check(host.SessionPublication == initial && host.Capture!.PresentationSizes.Count == 0,
                "the returning device replaces its dropped wish without a resize");
            await back.LeaveAsync(true, token);
            await host.AdvanceShapeAsync(2000);
            await host.AdvanceShapeAsync(1999);
            check(host.SessionPublication == initial, "a real drop waits for grace and then the widening delay");
            await host.AdvanceShapeAsync(1);
            await CheckEndingAsync((ClientWebSocket)wide.Socket, token, check);
            await wide.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
            await wide.Done.WaitAsync(token);
            check(host.Capture!.PresentationSizes.SequenceEqual([(2520, 1080)]), "a lasting drop widens the remaining picture");
        }, realSwap: true);
    }

    private static async Task NewcomerPictureAsync(CouchCoopBrowserServer server, SessionHost host,
        (ClientWebSocket Socket, Task Done) first, Func<Task, Task> bothEnds, string? aspect,
        bool relay, bool held, bool leaves, CancellationToken token, Action<bool, string> check)
    {
        var player = (await UninterruptedResultAsync(first.Socket, "seat", token)).GetProperty("playerId").GetString();
        _ = await NextSettingsAsync(first.Socket);
        var initial = host.SessionPublication;
        using var viewer = new InputViewer(first.Socket, first.Done, false);
        if (held) await viewer.EdgeAsync(true, initial, token, check);
        var tried = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.AttachTried = attached => tried.TrySetResult(attached);
        var link = await ConnectSessionAsync(server, token);
        using var socket = link.Socket;
        var join = aspect is null ? SessionJoinText[..^1] + ",\"minor\":1}" : AspectJoin(aspect);
        if (relay) join = join[..^1] + ",\"playerId\":" + JsonSerializer.Serialize(player) + "}";
        await SendControlAsync(socket, join);
        check(!await tried.Task.WaitAsync(token), "the newcomer cannot attach to the old width");
        await host.AdvanceShapeAsync(399);
        check(host.SessionPublication == initial, "the original viewer keeps its picture during the quiet interval");
        if (leaves)
        {
            await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
            while (await SessionWire.ReadAsync(socket, token) is { } record)
                check(record.GetProperty("type").GetString() == "progress", "a departing waiting viewer never gets a picture");
            await bothEnds(link.Done).WaitAsync(token);
        }
        await host.AdvanceShapeAsync(1);
        if (held)
        {
            await host.AdvanceShapeAsync(2999);
            check(host.SessionPublication == initial, "the newcomer waits for the held pointer");
            await viewer.SendAsync(viewer.EdgeMessage(false, initial), token);
        }
        await CheckEndingAsync(first.Socket, token, check);
        await first.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
        check(await SessionWire.ReadAsync(first.Socket, token) is null, "the old viewer gets exactly one ending");
        await first.Done.WaitAsync(token);
        var width = aspect is null ? 1920 : 2160;
        check(host.Capture!.PresentationSizes.SequenceEqual([(width, 1080)]), "only the old viewer holds the resize");
        await OnGameThread(() => host.Capture.EmitPresentationChanged(width, "newcomer"));
        if (leaves) return;

        var stream = await UninterruptedResultAsync(socket, "stream", token);
        check(stream.GetProperty("descriptor").GetProperty("presentation")[0].GetInt32() == width
            && stream.GetProperty("presentationRevision").GetInt64() == initial.Revision + 1,
            "the newcomer's first stream has the new width and revision");
        await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
        while (await SessionWire.ReadAsync(socket, token) is { } record)
            check(record.GetProperty("type").GetString() is not ("stream" or "ending" or "denied"),
                "the newcomer sees only one stream and no ending");
        await bothEnds(link.Done).WaitAsync(token);
    }

    private static async Task NewcomerShapeRoutesAsync(CancellationToken token, Action<bool, string> check)
    {
        foreach (var (aspect, held, leaves) in new (string?, bool, bool)[]
        {
            ("2", false, false), (null, false, false), ("2", true, false), ("2", false, true),
        })
        {
            var host = new SessionHost();
            await WithSessionServerAsync(host, async (server, _, _) =>
            {
                var first = await ConnectSessionAsync(server, token);
                using var socket = first.Socket;
                await SendControlAsync(socket, AspectJoin("3"));
                await NewcomerPictureAsync(server, host, first, task => task, aspect, false, held, leaves, token, check);
            }, realSwap: true);
        }
    }

    private static async Task PendingShapeJoinAsync(bool cancel, bool widen, bool returning,
        CancellationToken token, Action<bool, string> check)
    {
        var requests = Channel.CreateUnbounded<double?>();
        var host = new SessionHost { ShapeRequested = value => requests.Writer.TryWrite(value) };
        await WithSessionServerAsync(host, async (server, _, _) =>
        {
            var first = await ConnectSessionAsync(server, token);
            using var socket = first.Socket;
            await SendControlAsync(socket, AspectJoin(widen ? "2" : "3"));
            _ = await NextSettingsAsync(socket);
            _ = await requests.Reader.ReadAsync(token);
            var initial = host.SessionPublication;
            await SendControlAsync(socket, AspectRequest(widen ? "3" : "2.2"));
            _ = await requests.Reader.ReadAsync(token);
            await host.AdvanceShapeAsync(100);
            if (returning)
            {
                await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
                while (await SessionWire.ReadAsync(socket, token) is not null) { }
                await first.Done.WaitAsync(token);
                await host.AdvanceShapeAsync(100);
            }
            var tried = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.AttachTried = attached => tried.TrySetResult(attached);
            var link = await ConnectSessionAsync(server, token);
            using var newcomer = link.Socket;
            await SendControlAsync(newcomer, AspectJoin(returning ? "2.2" : "3"));
            _ = await requests.Reader.ReadAsync(token);
            check(await tried.Task.WaitAsync(token) == widen,
                widen ? "a widening delay allows the old picture" : "a pending narrowing blocks the newcomer");
            int width;
            if (returning)
            {
                await host.AdvanceShapeAsync(199);
                check(host.SessionPublication == initial, "return retains the existing quiet deadline");
                await host.AdvanceShapeAsync(1);
                width = StreamingSeatLaunch.PresentationWidth(2.2, StreamingSeatLaunch.DefaultMaxPresentationWidth);
                check(host.Capture!.PresentationSizes.SequenceEqual([(width, 1080)]), "return resizes at the original deadline");
                await OnGameThread(() => host.Capture.EmitPresentationChanged(width, "returned"));
            }
            else if (widen || cancel)
            {
                if (cancel)
                {
                    await SendControlAsync(socket, AspectRequest("3"));
                    _ = await requests.Reader.ReadAsync(token);
                }
                width = initial.Width;
            }
            else
            {
                foreach (var aspect in new[] { "2", "1.5" })
                {
                    await SendControlAsync(socket, AspectRequest(aspect));
                    _ = await requests.Reader.ReadAsync(token);
                    await host.AdvanceShapeAsync(399);
                    check(host.SessionPublication == initial, "a changed target settles anew");
                }
                await host.AdvanceShapeAsync(1);
                await CheckEndingAsync(socket, token, check);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
                await first.Done.WaitAsync(token);
                width = 1920;
                check(host.Capture!.PresentationSizes.SequenceEqual([(width, 1080)]), "one resize to the final target");
                await OnGameThread(() => host.Capture.EmitPresentationChanged(width, "final"));
            }
            var stream = await UninterruptedResultAsync(newcomer, "stream", token);
            check(stream.GetProperty("descriptor").GetProperty("presentation")[0].GetInt32() == width,
                "the newcomer attaches to the expected picture");
            await SendControlAsync(newcomer, """{"type":"leave","viewGeneration":1}""");
            while (await SessionWire.ReadAsync(newcomer, token) is { } record)
                check(record.GetProperty("type").GetString() is not ("stream" or "ending" or "denied"),
                    "one stream for the waiting attempt");
            await link.Done.WaitAsync(token);
            if (cancel || widen)
            {
                check(host.SessionPublication == initial, "the original picture remains ready");
                await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
                await first.Done.WaitAsync(token);
            }
        }, realSwap: true);
    }

    private static async Task RelayReturnAsync(CouchCoopBrowserServer server, HeadlessClientManager manager, SessionHost seat,
        (ClientWebSocket Socket, Task Done) first, Func<Task, Task> bothEnds, CancellationToken token, Action<bool, string> check)
    {
        var player = (await UninterruptedResultAsync(first.Socket, "seat", token)).GetProperty("playerId").GetString();
        _ = await NextSettingsAsync(first.Socket);
        var requested = new TaskCompletionSource<double?>(TaskCreationOptions.RunContinuationsAsynchronously);
        seat.ShapeRequested = value => requested.TrySetResult(value);
        await SendControlAsync(first.Socket, AspectRequest("2"));
        check(await requested.Task.WaitAsync(token) == 2, "relay delivered the narrower shape");
        await seat.AdvanceShapeAsync(400);
        await CheckEndingAsync(first.Socket, token, check);
        check(seat.Capture!.PresentationSizes.Count == 0 && !seat.SessionPublication.Ready,
            "a seat waits for the public viewer to close");
        await first.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
        check(await SessionWire.ReadAsync(first.Socket, token) is null, "the relay sends nothing after ending");
        await first.Done.WaitAsync(token);
        check(!manager.SessionSeatFree(1002) && seat.Capture.PresentationSizes.SequenceEqual([(2160, 1080)]),
            "the relay releases the resize and reserves the same player between attempts");
        await OnGameThread(() => seat.Capture.EmitPresentationChanged(2160, "resized"));
        var next = await ConnectSessionAsync(server, token);
        using var socket = next.Socket;
        await SendControlAsync(socket, AspectJoin("2")[..^1] + ",\"playerId\":" + JsonSerializer.Serialize(player) + "}");
        var returned = await UninterruptedResultAsync(socket, "seat", token);
        var stream = await UninterruptedResultAsync(socket, "stream", token);
        check(returned.GetProperty("playerId").GetString() == player
            && returned.GetProperty("seatId").GetString() == seat.RenderStreamSeatRoute
            && stream.GetProperty("descriptor").GetProperty("presentation")[0].GetInt32() == 2160
            && seat.Capture is { ArmCalls: 1, DisarmCalls: 0 }, "the same player rejoins the resized seat");
        await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
        await bothEnds(next.Done).WaitAsync(token);
        check(manager.SessionSeatFree(1002), "ordinary disconnect behaviour resumes after the return");
    }
}
