using System.Net.WebSockets;
using CouchCoop.Mod.Protocol;

internal sealed partial class BrowserServerRouteTests
{
    private static async Task MixedShapeAsync(bool pagesFirst, bool pagesLeaveFirst, CancellationToken token,
        Action<bool, string> check, bool mirrorFirst = false)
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

            async Task ChooseAsync(ClientWebSocket socket, string renderer, string? aspect)
            {
                await SendRendererAsync(socket, renderer, aspect);
                // A correlated reply fences the renderer request even when it didn't change the picture.
                await SendControlAsync(socket, """{"type":"session-refresh","requestId":"chosen"}""");
                using var reply = await ReadSessionAsync(socket, "chosen");
                check(reply.RootElement.TryGetProperty("renderStream", out _) == (renderer == "stream"),
                    $"the old page is watching with {renderer}");
            }

            async Task<InputViewer> OpenPageAsync(string renderer, string? aspect = null)
            {
                var link = await ConnectSessionAsync(server, token, origin: null, path: "/ws?" + StreamingQuery);
                using (await ReadSessionAsync(link.Socket)) { }
                await ChooseAsync(link.Socket, renderer, aspect);
                return new(link.Socket, link.Done, true);
            }

            try
            {
                if (!pagesFirst) await JoinAsync(2520);
                using var first = mirrorFirst ? await OpenPageAsync("mirror") : await OpenPageAsync("stream", "2");
                var width = mirrorFirst ? 1920 : 2160;
                if (!pagesFirst) await ChangedAsync(400, width);
                check(host.SessionPublication.Ready && host.SessionPublication.Width == width,
                    "the first old page sets the narrower width");
                using var second = mirrorFirst ? await OpenPageAsync("stream", "2") : await OpenPageAsync("mirror");
                if (!pagesFirst && !mirrorFirst) await ChangedAsync(400, 1920);
                check(host.SessionPublication is { Ready: true, Width: 1920 }, "a mirror watcher counts as 16:9");
                if (pagesFirst) await JoinAsync(1920);
                check(host.Pages.Length == 3 && capture.ArmCalls == 1, "all three viewers share one capture");

                if (pagesLeaveFirst)
                {
                    await second.LeaveAsync(true, token);
                    await host.AdvanceShapeAsync(2000);
                    if (mirrorFirst)
                    {
                        await host.AdvanceShapeAsync(2000);
                        check(host.SessionPublication is { Ready: true, Width: 1920 },
                            "the mirror keeps the same picture after the old stream leaves");
                    }
                    else await ChangedAsync(2000, 2160);
                    await first.LeaveAsync(true, token);
                    await host.AdvanceShapeAsync(2000);
                    await ChangedAsync(2000, 2520);
                    await session!.LeaveAsync(false, token);
                }
                else
                {
                    await session!.LeaveAsync(true, token);
                    await host.AdvanceShapeAsync(1000);
                    await second.LeaveAsync(true, token);
                    await host.AdvanceShapeAsync(999);
                    check(host.SessionPublication is { Ready: true, Width: 1920 },
                        "the last shaped viewer's grace still covers the dropped mirror");
                    await host.AdvanceShapeAsync(1);
                    check(capture.PresentationSizes[^1] == (2160, 1080),
                        "the end of session grace restores immediate legacy sizing, including releases");
                    await OnGameThread(() => capture.EmitPresentationChanged(2160, "legacy"));
                    await ChooseAsync((ClientWebSocket)first.Socket, "stream", "3");
                    check(host.SessionPublication is { Ready: true, Width: 2520 },
                        "the remaining old page can resize again without advancing the clock");
                    await first.LeaveAsync(true, token);
                }
                check(capture.ArmCalls == 1 && capture.DisarmCalls == 0, "joining and leaving never restarted capture");
            }
            finally { session?.Dispose(); }
        }, realSwap: true);
    }
}
