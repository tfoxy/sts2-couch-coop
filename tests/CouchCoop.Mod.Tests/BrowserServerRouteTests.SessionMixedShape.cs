using System.Net.WebSockets;
using CouchCoop.Mod.Protocol;

internal sealed partial class BrowserServerRouteTests
{
    // The old renderer beside a shaped session viewer: it keeps the screen at 16:9 while it watches, and the
    // session's decor and tween wishes read the same before, during and after.
    private static async Task MixedShapeAsync(CancellationToken token, Action<bool, string> check)
    {
        var host = new SessionHost();
        await WithSessionServerAsync(host, async (server, _, _) =>
        {
            var capture = host.Capture!;
            InputViewer? session = null;
            async Task JoinAsync(int expected)
            {
                var link = await ConnectSessionAsync(server, token);
                session = new(link.Socket, link.Done, false);
                await SendControlAsync(link.Socket, AspectJoin("3").Replace("parametersOnly", "host"));
                var stream = await UninterruptedResultAsync(link.Socket, "stream", token);
                _ = await NextSettingsAsync(link.Socket);
                check(stream.GetProperty("descriptor").GetProperty("presentation")[0].GetInt32() == expected,
                    $"the shaped viewer joins the shared picture at {expected}");
            }

            async Task ChangedAsync(int delay, int width)
            {
                var prior = host.SessionPublication;
                var count = capture.PresentationSizes.Count;
                await host.AdvanceShapeAsync(delay - 1);
                check(prior.Ready && host.SessionPublication == prior && capture.PresentationSizes.Count == count,
                    $"the old picture stays ready until {delay} ms");
                await host.AdvanceShapeAsync(1);
                var socket = (ClientWebSocket)session!.Socket;
                await CheckEndingAsync(socket, token, check);
                check(!host.SessionPublication.Ready && capture.PresentationSizes.Count == count,
                    "the old pages cannot bypass the session close barrier");
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
                check(await SessionWire.ReadAsync(socket, token) is null, "only close follows the shared change");
                await session.Done.WaitAsync(token);
                session.Dispose();
                check(capture.PresentationSizes.Count == count + 1 && capture.PresentationSizes[^1] == (width, 1080),
                    $"one resize to {width} after the shaped viewer closes");
                await OnGameThread(() => capture.EmitPresentationChanged(width, "resized"));
                await JoinAsync(width);
            }

            async Task SessionWishesAsync(string when) => check(await WaitForAsync(() =>
                server.StreamEffectsDesiredForTest), "the session's decor and tween wishes hold " + when);

            try
            {
                await JoinAsync(2520);
                await SessionWishesAsync("before the old renderer watches");

                var old = await ConnectSessionAsync(server, token, origin: null, path: "/ws?" + StreamingQuery);
                using (await ReadSessionAsync(old.Socket)) { }
                await SendRendererAsync(old.Socket, "mirror");
                // A correlated reply fences the renderer request even when it didn't change the picture.
                await SendControlAsync(old.Socket, """{"type":"session-refresh","requestId":"chosen"}""");
                using (var reply = await ReadSessionAsync(old.Socket, "chosen"))
                    check(!reply.RootElement.TryGetProperty("renderStream", out _), "the old page is watching with mirror");
                using var page = new InputViewer(old.Socket, old.Done, true);

                await ChangedAsync(400, 1920);
                check(host.SessionPublication is { Ready: true, Width: 1920 }, "a mirror watcher counts as 16:9");
                await SessionWishesAsync("while the old renderer watches");
                await page.LeaveAsync(true, token);
                await host.AdvanceShapeAsync(2000);
                await ChangedAsync(2000, 2520);
                await SessionWishesAsync("after the old renderer left");
                await session!.LeaveAsync(false, token);
                check(await WaitForAsync(() => !server.StreamEffectsDesiredForTest),
                    "the decor and tween wishes go with the last session viewer");
                check(capture.ArmCalls == 1 && capture.DisarmCalls == 0, "the old renderer never restarted capture");
            }
            finally { session?.Dispose(); }
        }, realSwap: true);
    }
}
