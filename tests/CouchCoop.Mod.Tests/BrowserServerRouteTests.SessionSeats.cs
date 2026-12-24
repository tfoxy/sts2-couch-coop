using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    // Only the game processes are stand-ins. The viewer always talks to the public host, which
    // allocates each seat, connects its private pipe and retains the first-frame receipt.
    private static async Task SessionSeatsAsync(CancellationToken token, bool profile = false, bool secure = true,
        bool minor1 = false)
    {
        var join = profile ? ProfileJoinText : SessionJoinText;
        // The seat parses the relayed join itself, so its stream shows that it accepted `minor`.
        if (minor1) join = join[..^1] + ",\"minor\":1}";
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RunRead = () => false,
            CapRead = () => 4,
            RosterRead = () => PlayerNameRosterTests.Lobby(
                new("p:1002", "Alex", null, true), new("p:1003", "Bea", null, true)),
        };
        await CouchCoopGameFactsTests.WithSourceAsync(facts, async () =>
        {
            using var root = new TempStaticRoot();
            var launched = Channel.CreateUnbounded<int>();
            using var manager = new HeadlessClientManager(slot =>
            {
                launched.Writer.TryWrite(slot);
                return new HeadlessConnectionLifecycleTests.FakeProcess(41000 + slot);
            }, readinessProbe: null, sharedRelay: true, registerProcessExit: false);
            manager.ConfigureConnectionMonitoring(_ => true, () => 12345);
            var host = new SessionHost();
            var runtime = new RecordingSpirectlRuntime { ActionSucceeds = true };
            using var access = new TestHostBrowserAccess();
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), runtime.NewEnvelopeFactory(), preferredPort: 0,
                isHeadlessClient: false, headlessManager: manager, hostBrowserAccess: access, rendererSwapHost: host);
            await server.StartAsync();

            async Task<(SeatBrowserPipe Pipe, Guid Id)> StartPipeAsync(SessionHost renderer, CouchCoopBrowserServer seat)
            {
                var slot = await launched.Reader.ReadAsync(token);
                var port = HeadlessClientManager.SlotToPort(slot);
                var route = manager.SharedMirrorPathForPort(port)?.Split('=').Last() ?? "";
                Expect(manager.TryResolveSeatRelay(route, out var endpoint, out var credential), "manager owns the session relay");
                renderer.RenderStreamSeatRoute = route;
                var control = HeadlessConnectionControl.Shared.Snapshot().Single(entry => entry.Slot == slot);
                var pipe = SeatBrowserPipe.Start(endpoint, credential, seat.ServeAsync);
                try
                {
                    var status = new HeadlessConnectionStatus(1, "Connecting", null, null, 1, port,
                        CloudSaveIsolated: true, RelayReady: true);
                    Expect(HeadlessConnectionControl.Shared.Observe(credential, control.Generation, status).Accepted,
                        "manager accepts the launched seat's heartbeat");
                    return (pipe, control.SourceSessionId);
                }
                catch
                {
                    await pipe.DisposeAsync();
                    throw;
                }
            }

            async Task PresentAsync(ClientWebSocket socket, Guid id, SessionHost renderer)
            {
                using var stream = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "stream"));
                Expect(stream.RootElement.GetProperty("descriptor").GetProperty("resourceBase").GetString()
                    == "/render-stream/" + renderer.RenderStreamSeatRoute, "public stream is bound to the assigned seat");
                using var attempt = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "attempt"));
                using var running = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "settings"));
                Expect(running.RootElement.GetProperty("values").GetRawText() == (profile
                        ? """{"refresh_rate":60,"stream_freeze_spines":false}"""
                        : """{"refreshRate":60,"streamFreezeSpines":false}"""),
                    "a joining viewer is told what its seat runs at");
                var attemptId = attempt.RootElement.GetProperty("attemptId").GetString();
                Expect(attemptId == ConnectionRegistry.Shared.AttemptId(id), "public host owns the relayed attempt");
                var receipt = JsonSerializer.Serialize(new { type = "firstFrame", viewGeneration = 1, attemptId });
                await SendControlAsync(socket, receipt);
                await SendControlAsync(socket, receipt);
                // A round trip through the same ordered socket fences both receipts.
                await SendControlAsync(socket, profile
                    ? """{"type":"settings","viewGeneration":1,"values":{"refresh_rate":30}}"""
                    : """{"type":"settings","viewGeneration":1,"values":{"refreshRate":30}}""");
                _ = await ReadNextWsMessageOfTypeAsync(socket, "settings");
                Expect(ConnectionRegistry.Shared.Snapshot().Rows.Single(row => row.Id == id).Stage == ConnectionStage.Complete,
                    "the public host completed the matching attempt");
            }

            CouchCoopBrowserServer Seat(SessionHost renderer, RecordingSpirectlRuntime sink) =>
                new(new StaticSpaFileProvider(root.Path), new CapturingAssetAdapter(), sink.NewEnvelopeFactory(),
                    preferredPort: 0, isHeadlessClient: true, rendererSwapHost: renderer);
            var first = new SessionHost();
            var second = new SessionHost();
            var firstSink = new RecordingSpirectlRuntime { ActionSucceeds = true };
            var secondSink = new RecordingSpirectlRuntime { ActionSucceeds = true };
            await using var seatA = Seat(first, firstSink);
            await using var seatB = Seat(second, secondSink);
            await seatA.StartAsync();
            await seatB.StartAsync();
            if (!secure)
            {
                var attempt = await ConnectSessionAsync(server, token, secure);
                using var socket = attempt.Socket;
                await AssertHttpPredictionDeniedAsync(socket, token);
                await attempt.Done.WaitAsync(token);
                Expect(!launched.Reader.TryPeek(out _), "HTTP A join is refused before launching a seat");
            }
            var a = await ConnectSessionAsync(server, token, secure);
            using var viewerA = a.Socket;
            await SendControlAsync(viewerA, join);
            var launchA = await StartPipeAsync(first, seatA);
            await using var pipeA = launchA.Pipe;
            await PresentAsync(viewerA, launchA.Id, first);

            var b = await ConnectSessionAsync(server, token, secure);
            using var viewerB = b.Socket;
            await SendControlAsync(viewerB, (profile ? join[..^1] + ",\"seatId\":\"seat-3\"}" : join).Replace("Alex", "Bea"));
            var launchB = await StartPipeAsync(second, seatB);
            await using var pipeB = launchB.Pipe;
            await PresentAsync(viewerB, launchB.Id, second);
            Expect(host.Receipts == 2 && first.Receipts == 0 && second.Receipts == 0,
                "only the public host records one receipt per seat");
            Expect(manager.OwnsSessionRoute(launchA.Id, first.RenderStreamSeatRoute)
                && manager.OwnsSessionRoute(launchB.Id, second.RenderStreamSeatRoute)
                && !manager.OwnsSessionRoute(launchA.Id, second.RenderStreamSeatRoute)
                && !manager.OwnsSessionRoute(launchB.Id, first.RenderStreamSeatRoute), "seat routes are not interchangeable");

            // Each presentation above sent a settings record as its fence.
            first.Applied.Clear();
            second.Applied.Clear();
            await SendControlAsync(viewerA, profile
                ? """{"type":"settings","viewGeneration":1,"values":{"refresh_rate":12,"stream_freeze_spines":true}}"""
                : """{"type":"settings","viewGeneration":1,"values":{"refreshRate":12,"streamFreezeSpines":true}}""");
            _ = await ReadNextWsMessageOfTypeAsync(viewerA, "settings");
            bool OnlyFirstSeatChanged() => first.Applied.ToArray() is [{ RefreshRate: 12, StreamFreezeSpines: true }]
                && second.Applied.IsEmpty && host.Applied.IsEmpty;
            Expect(OnlyFirstSeatChanged(), "a settings change applies once, on the changing seat alone");

            if (profile)
            {
                using var seats = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(viewerB, "choices"));
                var options = seats.RootElement.GetProperty("seats").EnumerateArray().Select(item => item.GetString()).ToArray();
                Expect(options.Contains("seat-4") && !options.Contains("seat-2") && !options.Contains("seat-3"),
                    "the allocating host excludes both occupied seats");
            }
            var duplicate = await ConnectSessionAsync(server, token, secure);
            using var rival = duplicate.Socket;
            await SendControlAsync(rival, join);
            _ = await ReadNextWsMessageOfTypeAsync(rival, "denied");
            await duplicate.Done.WaitAsync(token);
            Expect(manager.OwnsSessionRoute(launchA.Id, first.RenderStreamSeatRoute) && !launched.Reader.TryPeek(out _),
                "a competing claim cannot replace the owner or launch another seat");

            const string leave = """{"type":"leave","viewGeneration":1}""";
            await SendControlAsync(viewerA, leave);
            await Task.WhenAll(a.Done, first.Released.Task).WaitAsync(token);
            Expect(!manager.OwnsSessionRoute(launchA.Id, first.RenderStreamSeatRoute) && first.Releases == 1
                && manager.OwnsSessionRoute(launchB.Id, second.RenderStreamSeatRoute) && second.Releases == 0,
                "leave releases only the departing seat");
            await SendControlAsync(viewerB, """
                {"type":"input","viewGeneration":1,"requestId":1,"sequence":1,"displayedRevision":5,
                 "action":{"kind":"key","key":"Space","pressed":true}}
                """);
            using var result = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(viewerB, "result"));
            Expect(result.RootElement.GetProperty("outcome").GetString() == "ok"
                && secondSink.LastActionRequest?.RequestId == "1" && firstSink.LastActionRequest is null,
                "the remaining seat still receives its own input");
            if (profile)
            {
                using var fresh = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(viewerB, "choices"));
                var revision = fresh.RootElement.GetProperty("revision").GetUInt32();
                await SendControlAsync(viewerB, JsonSerializer.Serialize(new { type = "input", viewGeneration = 1,
                    sequence = 2, requestId = 2, displayedRevision = 5, action = new { kind = "seat", id = "seat-4", revision } }));
                using var picked = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(viewerB, "result"));
                Expect(picked.RootElement.GetProperty("outcome").GetString() == "ok"
                    && secondSink.LastActionRequest?.RequestId == "1", "seat pick ends the attempt without game input");
            }
            else await SendControlAsync(viewerB, leave);
            await Task.WhenAll(b.Done, second.Released.Task).WaitAsync(token);
            Expect(!manager.OwnsSessionRoute(launchB.Id, second.RenderStreamSeatRoute) && second.Releases == 1,
                "the second seat releases once");
            Expect(OnlyFirstSeatChanged(), "nothing reaches the other seat or the host later");
        });
    }
}
