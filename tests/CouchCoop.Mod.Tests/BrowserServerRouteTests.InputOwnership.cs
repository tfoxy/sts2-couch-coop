using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    internal static async Task RunSeatInputOwnershipAsync()
    {
        var origin = Environment.GetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable);
        Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, "https://client.example");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var count = 0;
            await SharedInputOwnershipAsync(true, deadline.Token, (ok, label) => { Expect(ok, label); count++; });
            Console.WriteLine($"Seat input ownership: {count} assertions");
        }
        finally { Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, origin); }
    }

    private sealed class InputViewer(WebSocket socket, Task done, bool legacy) : IDisposable
    {
        private int _sequence;
        public WebSocket Socket { get; } = socket;
        public Task Done { get; } = done;

        public Task SendAsync(string text, CancellationToken token)
            => Socket.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(), WebSocketMessageType.Text, true, token).AsTask();

        public async Task<JsonElement> ReadAsync(string type, CancellationToken token)
        {
            if (legacy)
            {
                while (true)
                {
                    using var record = JsonDocument.Parse(await ReadWsMessageAsync((ClientWebSocket)Socket, token));
                    if (record.RootElement.GetProperty("type").GetString() == type) return record.RootElement.Clone();
                }
            }
            while (await SessionWire.ReadAsync(Socket, token) is { } record)
            {
                if (record.GetProperty("type").GetString() == type) return record;
            }
            throw new InvalidOperationException($"Viewer closed before {type}.");
        }

        public string EdgeMessage(bool pressed, SessionPublication view)
        {
            var id = ++_sequence;
            return legacy
                ? JsonSerializer.Serialize(new { type = "input", requestId = id.ToString(), kind = "click",
                    coordX = 2, coordY = 3, button = "left", pressed, ack = true,
                    presentationEpoch = view.Epoch, presentationRevision = view.Revision })
                : JsonSerializer.Serialize(new { type = "input", viewGeneration = 1,
                    requestId = id, sequence = id, displayedRevision = view.Revision,
                    action = new { kind = "button", x = 2, y = 3, button = "left", pressed } });
        }

        public async Task EdgeAsync(bool pressed, SessionPublication view, CancellationToken token, Action<bool, string> check)
        {
            await SendAsync(EdgeMessage(pressed, view), token);
            var reply = await ReadAsync(legacy ? "input-result" : "result", token);
            check(legacy ? reply.GetProperty("success").GetBoolean() : reply.GetProperty("outcome").GetString() == "ok",
                "shared pointer edge executes");
        }

        public async Task LeaveAsync(bool lost, CancellationToken token)
        {
            if (lost) Socket.Abort();
            else if (legacy) await Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "leave", token);
            else await SendAsync("""{"type":"leave","viewGeneration":1}""", token);
            if (!legacy && !lost)
                while (await SessionWire.ReadAsync(Socket, token) is not null) { }
            await Done.WaitAsync(token);
        }

        public void Dispose() => Socket.Dispose();
    }

    private static async Task SharedInputOwnershipAsync(bool seat, CancellationToken token, Action<bool, string> check)
    {
        var prior = SessionRenderer.SharingEnabled;
        var capture = RenderStreamSelf.Enabled;
        SessionRenderer.SharingEnabled = true;
        RenderStreamSelf.MarkLoaded();
        try
        {
            foreach (var (legacyA, legacyB) in new[] { (false, false), (true, false), (false, true) })
            foreach (var (ownDrag, crossRelease, lost) in new[]
            {
                (false, false, false), (true, false, false), (false, true, false), (false, false, true),
                (true, false, true),
            })
            {
                await OwnershipViewAsync(seat, legacyA || legacyB, token, async (host, runtime, open) =>
                {
                    using var leaving = await open(legacyA, null);
                    using var staying = await open(legacyB, null);
                    var baseline = runtime.InputCancellations;
                    if (crossRelease)
                    {
                        await leaving.EdgeAsync(true, host.SessionPublication, token, check);
                        await staying.EdgeAsync(false, host.SessionPublication, token, check);
                    }
                    await (ownDrag ? leaving : staying).EdgeAsync(true, host.SessionPublication, token, check);
                    await leaving.LeaveAsync(lost, token);
                    check(runtime.InputCancellations == baseline + (ownDrag ? 1 : 0),
                        $"a departure cancels only its own held control (seat={seat}, legacyA={legacyA}, legacyB={legacyB}, ownDrag={ownDrag}, crossRelease={crossRelease}, lost={lost})");
                    await staying.EdgeAsync(false, host.SessionPublication, token, check);
                    await staying.LeaveAsync(false, token);
                    check(runtime.InputCancellations == baseline + (ownDrag ? 1 : 0), "a released control causes no further cancellation");
                });
            }

            // Watch-off on the old page retains a seat's stream, but ends host-view input. Replacing a
            // page always ends the former socket's input, before the replacement sends any input.
            foreach (var replace in new[] { false, true })
            {
                await OwnershipViewAsync(seat, realSwap: true, token, async (host, runtime, open) =>
                {
                    using var other = await open(false, null);
                    var page = new string('a', 32);
                    using var old = await open(true, page);
                    var baseline = runtime.InputCancellations;
                    await old.EdgeAsync(true, host.SessionPublication, token, check);
                    if (replace)
                    {
                        // With the game thread held, the new page claims first and the old page's
                        // accepted input is queued behind that claim. The old input must be refused.
                        var main = (HopCountingMainThread)GameMainThread.Source;
                        using var entered = new ManualResetEventSlim();
                        using var resume = new ManualResetEventSlim();
                        var blocked = Task.Run(() => main.Invoke(() => { entered.Set(); resume.Wait(); return true; }));
                        Task<InputViewer> opening;
                        try
                        {
                            check(entered.Wait(TimeSpan.FromSeconds(5)), "replacement test holds the game thread");
                            var hops = main.Hops;
                            opening = open(true, page);
                            check(await WaitForAsync(() => main.Hops > hops), "replacement claim queues before old input");
                            hops = main.Hops;
                            await old.SendAsync(old.EdgeMessage(true, host.SessionPublication), token);
                            check(await WaitForAsync(() => main.Hops > hops), "old input waits behind replacement claim");
                        }
                        finally { resume.Set(); await blocked; }
                        using var replacement = await opening.WaitAsync(token);
                        var refused = await old.ReadAsync("input-result", token);
                        check(refused.GetProperty("code").GetString() == "host-access-denied"
                            && runtime.LastActionRequest?.RequestId == "1", "replaced page's queued input never executes");
                        check(runtime.InputCancellations == baseline + 1, "replacement releases the old page immediately");
                        await replacement.EdgeAsync(true, host.SessionPublication, token, check);
                        await old.LeaveAsync(true, token);
                        check(runtime.InputCancellations == baseline + 1, "old socket cannot release replacement input");
                        await replacement.EdgeAsync(false, host.SessionPublication, token, check);
                        await replacement.LeaveAsync(false, token);
                    }
                    else
                    {
                        if (seat)
                        {
                            await old.SendAsync("""{"type":"watch","on":false}""", token);
                            await old.ReadAsync("host-access", token);
                        }
                        else
                        {
                            var main = (HopCountingMainThread)GameMainThread.Source;
                            using var entered = new ManualResetEventSlim();
                            using var resume = new ManualResetEventSlim();
                            var blocked = Task.Run(() => main.Invoke(() => { entered.Set(); resume.Wait(); return true; }));
                            try
                            {
                                check(entered.Wait(TimeSpan.FromSeconds(5)), "watch-off test holds the game thread");
                                var hops = main.Hops;
                                await old.SendAsync(old.EdgeMessage(true, host.SessionPublication), token);
                                check(await WaitForAsync(() => main.Hops > hops), "old input queues on the game thread");
                                hops = main.Hops;
                                await old.SendAsync("""{"type":"watch","on":false}""", token);
                                check(await WaitForAsync(() => main.Hops > hops), "watch-off fences queued input before release");
                            }
                            finally { resume.Set(); await blocked; }
                            // The result and access update have separate senders.
                            var refused = false;
                            var status = false;
                            while (!refused || !status)
                            {
                                using var record = JsonDocument.Parse(await ReadWsMessageAsync((ClientWebSocket)old.Socket, token));
                                if (record.RootElement.GetProperty("type").GetString() == "input-result")
                                    refused = record.RootElement.GetProperty("code").GetString() == "host-access-denied";
                                if (record.RootElement.GetProperty("type").GetString() == "host-access") status = true;
                            }
                            check(runtime.LastActionRequest?.RequestId == "1", "watch-off queued input never executes");
                        }
                        check(runtime.InputCancellations == baseline + (seat ? 0 : 1),
                            "watch-off ends only the host's old-page input");
                        if (seat) await old.EdgeAsync(false, host.SessionPublication, token, check);
                        await old.LeaveAsync(false, token);
                    }
                    await other.LeaveAsync(false, token);
                    check(runtime.InputCancellations == baseline + (replace || !seat ? 1 : 0),
                        "ending the retired views does not cancel again");
                });
            }
            if (seat)
            {
                await MirrorSeatWatchOffAsync(token, check);
                await SeatRendererRouteLossAsync(token, check);
            }
        }
        finally
        {
            SessionRenderer.SharingEnabled = prior;
            typeof(RenderStreamSelf).GetProperty(nameof(RenderStreamSelf.Enabled), BindingFlags.Public | BindingFlags.Static)!
                .SetValue(null, capture);
        }
    }

    private static Task MirrorSeatWatchOffAsync(CancellationToken token, Action<bool, string> check)
    {
        var host = new SessionHost();
        return WithSessionServerAsync(host, async (server, runtime, _) =>
        {
            var link = await ConnectSessionAsync(server, token, origin: null, path: "/ws?" + StreamingQuery);
            using var viewer = new InputViewer(link.Socket, link.Done, true);
            using (await ReadSessionAsync(link.Socket)) { }
            await ReadAccessStatusAsync(link.Socket, true);
            check(await WaitForSceneSubscriptionAsync(runtime, true), "mirror-only seat subscribes to the scene");
            runtime.PushSceneDelta(BuildSampleSceneDelta());
            await ReadNextSceneDeltaMatchingAsync(link.Socket, n => n.GetProperty("full").GetBoolean());
            // The scene sender records delivery after its socket write. A correlated response through
            // the same send gate establishes that the full presentation is admitted before input.
            await SendControlAsync(link.Socket, """{"type":"session-refresh","requestId":"mirror-full-delivered"}""");
            using (await ReadSessionAsync(link.Socket, "mirror-full-delivered")) { }
            var page = host.Pages.Single();
            var view = host.SessionPublication;
            check(view is { State: "mirror", Ready: true, Width: 1920, Height: 1080 }
                && !host.WantsRenderStream(page.Page), "seat page is a mirror-only controller");
            var baseline = runtime.InputCancellations;
            await viewer.EdgeAsync(true, view, token, check);

            await SendWatchAsync(link.Socket, false);
            await SendControlAsync(link.Socket, """{"type":"session-refresh","requestId":"mirror-watch-off"}""");
            using (await ReadSessionAsync(link.Socket, "mirror-watch-off")) { }
            check(runtime.InputCancellations == baseline + 1, "mirror-only seat watch-off cancels its held press");
            check(!link.Done.IsCompleted && link.Socket.State == WebSocketState.Open
                && host.IsPresentationPageOwner(page.Page, page.Owner) && host.SessionPublication == view,
                "mirror watch-off retains the socket and presentation lease");

            await viewer.SendAsync(viewer.EdgeMessage(false, view), token);
            var refused = await viewer.ReadAsync("input-result", token);
            check(refused.GetProperty("code").GetString() == "host-access-denied"
                && runtime.LastActionRequest?.RequestId == "1", "retired mirror release never reaches the game");
            await viewer.LeaveAsync(false, token);
            check(runtime.InputCancellations == baseline + 1, "closing the retired mirror does not cancel twice");
        }, seat: true, realSwap: true);
    }

    private static Task SeatRendererRouteLossAsync(CancellationToken token, Action<bool, string> check)
    {
        var host = new SessionHost();
        return WithSessionServerAsync(host, async (server, runtime, access) =>
        {
            var firstPage = new string('a', 32);
            var secondPage = new string('b', 32);
            async Task<InputViewer> Open(string page)
            {
                var link = await ConnectSessionAsync(server, token, origin: null,
                    path: "/ws?" + StreamingQuery + "&rendererPage=" + page);
                using (await ReadSessionAsync(link.Socket)) { }
                await SendRendererAsync(link.Socket, "stream", "1.7777777777777777");
                while (true)
                {
                    using var armed = await ReadRendererAsync(link.Socket, "armed");
                    if (armed.RootElement.TryGetProperty("renderStream", out _)) break;
                }
                return new InputViewer(link.Socket, link.Done, true);
            }
            using var first = await Open(firstPage);
            using var second = await Open(secondPage);
            var socket = (ClientWebSocket)first.Socket;
            var view = host.SessionPublication;
            var baseline = runtime.InputCancellations;
            await first.EdgeAsync(true, view, token, check);
            await SendWatchAsync(socket, false);
            await SendControlAsync(socket, """{"type":"session-refresh","requestId":"stream-watch-off"}""");
            using (await ReadSessionAsync(socket, "stream-watch-off")) { }
            check(runtime.InputCancellations == baseline && host.WantsRenderStream(firstPage),
                "seat stream still controls with mirror watch off");

            // Keep the input worker at its first result while the next edge is queued. Renderer requests do
            // not need the send gate, so both route changes can finish before this queued edge is drained.
            var owner = host.Pages.Single(p => p.Page == firstPage).Owner;
            var connections = (ConcurrentDictionary<Guid, CouchCoopWebSocketConnection>)typeof(CouchCoopBrowserServer)
                .GetField("_connections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
            var connection = connections[Guid.ParseExact(owner, "N")];
            var sendGate = (SemaphoreSlim)typeof(CouchCoopWebSocketConnection)
                .GetField("_sendGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
            var queue = typeof(CouchCoopWebSocketConnection).GetField("_inputQueue", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
            var capacity = (SemaphoreSlim)queue.GetType().GetField("_capacity", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(queue)!;
            await sendGate.WaitAsync(token);
            try
            {
                await first.SendAsync(first.EdgeMessage(true, view), token);
                check(await WaitForAsync(() => runtime.LastActionRequest?.RequestId == "2"), "first input holds the result sender");
                var available = capacity.CurrentCount;
                await first.SendAsync(first.EdgeMessage(true, view), token);
                check(await WaitForAsync(() => capacity.CurrentCount < available), "next input waits in the legacy queue");
                await SendRendererAsync(socket, "mirror");
                check(await WaitForAsync(() => !host.WantsRenderStream(firstPage)), "first page loses its last input route");
                GameMainThread.Invoke(() => true);
                check(host.SessionPublication == view && host.WantsRenderStream(secondPage) && socket.State == WebSocketState.Open,
                    "second page keeps the same presentation and first socket stays open");
                check(runtime.InputCancellations == baseline + 1, "renderer switch releases the unwatched seat's held input");
                await SendRendererAsync(socket, "stream", "1.7777777777777777");
                check(await WaitForAsync(() => host.WantsRenderStream(firstPage)), "first page regains the stream route");
                GameMainThread.Invoke(() => true);
            }
            finally { sendGate.Release(); }
            var applied = await first.ReadAsync("input-result", token);
            var retired = await first.ReadAsync("input-result", token);
            check(applied.GetProperty("success").GetBoolean() && retired.GetProperty("code").GetString() == "host-access-denied"
                && runtime.LastActionRequest?.RequestId == "2", "regaining the stream cannot revive queued input");
            await first.EdgeAsync(true, view, token, check);
            await first.EdgeAsync(false, view, token, check);
            await first.LeaveAsync(false, token);
            await second.LeaveAsync(false, token);
            check(runtime.InputCancellations == baseline + 1, "retired input is released only once");
        }, seat: true, realSwap: true);
    }

    private static async Task QueuedSessionInputLeaveAsync(CancellationToken token)
    {
        var priorSharing = SessionRenderer.SharingEnabled;
        SessionRenderer.SharingEnabled = true;
        try
        {
            foreach (var seat in new[] { false, true })
            foreach (var lost in new[] { false, true })
            {
                await OwnershipViewAsync(seat, realSwap: false, token, async (host, runtime, open) =>
                {
                    using var leaving = await open(false, null);
                    using var staying = await open(false, null);
                    await leaving.EdgeAsync(true, host.SessionPublication, token, Expect);
                    host.Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    await leaving.SendAsync(leaving.EdgeMessage(false, host.SessionPublication), token);
                    await host.Queued.Task.WaitAsync(token);
                    await leaving.LeaveAsync(lost, token);
                    Expect(runtime.InputCancellations == 1 && runtime.LastActionRequest?.RequestId == "1",
                        "a leaving session cancels its held press without executing its queued release");
                    host.Resume.TrySetResult();
                    await staying.EdgeAsync(true, host.SessionPublication, token, Expect);
                    await staying.EdgeAsync(false, host.SessionPublication, token, Expect);
                    await staying.LeaveAsync(false, token);
                    Expect(runtime.InputCancellations == 1, "remaining session continues after the departure");
                });
            }
            Console.WriteLine("Queued input on session leave: 20 assertions");
        }
        finally { SessionRenderer.SharingEnabled = priorSharing; }
    }

    private static Task OwnershipViewAsync(bool seat, bool realSwap, CancellationToken token,
        Func<SessionHost, RecordingSpirectlRuntime, Func<bool, string?, Task<InputViewer>>, Task> body,
        string legacyAspect = "1.7777777777777777")
    {
        var host = new SessionHost();
        return WithSessionServerAsync(host, async (server, runtime, access) =>
        {
            var endpoint = SeatBrowserPipe.EndpointFor(Guid.NewGuid().ToString("N"));
            var credential = new string('b', 64);
            var sessions = Channel.CreateUnbounded<Task>();
            await using var pipe = seat ? SeatBrowserPipe.Start(endpoint, credential, (stream, secure, address, stop) =>
            {
                var serving = server.ServeAsync(stream, secure, address, stop);
                sessions.Writer.TryWrite(serving);
                return serving;
            }) : null;

            async Task<InputViewer> OpenAsync(bool legacy, string? page)
            {
                if (legacy)
                {
                    var path = "/ws?" + StreamingQuery + (page is null ? "" : "&rendererPage=" + page);
                    var connection = await ConnectSessionAsync(server, token, origin: null, path: path);
                    using (await ReadSessionAsync(connection.Socket)) { }
                    await SendRendererAsync(connection.Socket, "stream", legacyAspect);
                    while (true)
                    {
                        using var armed = await ReadRendererAsync(connection.Socket, "armed");
                        if (armed.RootElement.TryGetProperty("renderStream", out _)) break;
                    }
                    return new InputViewer(connection.Socket, connection.Done, true);
                }
                var viewer = seat
                    ? new InputViewer(await SeatBrowserPipe.ConnectSessionAsync(endpoint, credential, true, token),
                        await sessions.Reader.ReadAsync(token), false)
                    : await OpenHostAsync();
                await viewer.SendAsync(realSwap ? SessionHostShadersJoinText : SessionJoinText, token);
                await viewer.ReadAsync("stream", token);
                return viewer;

                async Task<InputViewer> OpenHostAsync()
                {
                    var connection = await ConnectSessionAsync(server, token);
                    return new InputViewer(connection.Socket, connection.Done, false);
                }
            }

            await body(host, runtime, OpenAsync);
        }, seat: seat, realSwap: realSwap);
    }
}
