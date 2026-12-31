using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private static async Task<(SeatBrowserPipe Pipe, Guid Id)> StartSessionPipeAsync(HeadlessClientManager manager,
        int slot, SessionHost renderer, CouchCoopBrowserServer seat, bool withAudio = false,
        ChannelWriter<Task>? seatEnds = null)
    {
        var port = HeadlessClientManager.SlotToPort(slot);
        var route = manager.SharedMirrorPathForPort(port)?.Split('=').Last() ?? "";
        Expect(manager.TryResolveSeatRelay(route, out var endpoint, out var credential), "manager owns the session relay");
        renderer.RenderStreamSeatRoute = route;
        var control = HeadlessConnectionControl.Shared.Snapshot().Single(entry => entry.Slot == slot);
        if (withAudio) Environment.SetEnvironmentVariable(SeatBrowserPipe.TokenEnvironmentVariable, credential);
        var pipe = SeatBrowserPipe.Start(endpoint, credential, seatEnds is null ? seat.ServeAsync : async (stream, secure, address, stop) =>
        {
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            seatEnds.TryWrite(ended.Task);
            try { await seat.ServeAsync(stream, secure, address, stop); }
            finally { ended.TrySetResult(); }
        });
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

    // Only the game processes are stand-ins. The viewer always talks to the public host, which
    // allocates each seat, connects its private pipe and retains the first-frame receipt.
    private static async Task SessionSeatsAsync(CancellationToken token, bool profile = false, bool secure = true,
        bool minor1 = false, Action<SessionHost, SessionHost>? prepare = null, bool audio = false,
        Func<(ClientWebSocket Socket, JsonElement? First), (ClientWebSocket Socket, JsonElement? First), Task>? instead = null,
        (string Request, Action Release)? early = null,
        // Takes over the first viewer once it has its stream and attempt, with the public host and its seat.
        Func<ClientWebSocket, string, SessionHost, SessionHost, Task>? joined = null,
        bool sharedReturns = false, Action<bool, string>? sharedPictures = null,
        Func<ClientWebSocket, JsonElement, SessionHost,
            Func<string, Task<(ClientWebSocket Socket, Task Done, JsonElement First)>>, Task>? sharedSettings = null,
        double? joinAspect = null, Action<bool, string>? presentationReturn = null,
        bool promoteClaim = false, bool reserveMovedSeat = false,
        Func<CouchCoopBrowserServer, SessionHost, (ClientWebSocket Socket, Task Done), Func<Task, Task>, Task>? shapeNewcomer = null)
    {
        var join = profile ? ProfileJoinText : SessionJoinText;
        // The seat parses the relayed join itself, so its stream shows that it accepted `minor`.
        if (minor1) join = join[..^1] + ",\"minor\":1}";
        if (audio) join = join[..^1] + ",\"audio\":true}";
        if (joinAspect is not null) join = join[..^1] + ",\"aspect\":" + JsonSerializer.Serialize(joinAspect) + "}";
        if (sharedPictures is not null) join = IdentityJoinText;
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
            }, readinessProbe: null, sharedRelay: true, registerProcessExit: false,
                streamingConfig: new("extension", "calibration"), captureLoadProbe: RenderCaptureLoadProbeTests.NoNativeProbe());
            manager.ConfigureConnectionMonitoring(_ => true, () => 12345);
            var host = new SessionHost();
            var runtime = new RecordingSpirectlRuntime { ActionSucceeds = true };
            using var access = new TestHostBrowserAccess();
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), runtime.NewEnvelopeFactory(), preferredPort: 0,
                isHeadlessClient: false, headlessManager: manager, hostBrowserAccess: access, rendererSwapHost: host);
            await server.StartAsync();

            var seatEnds = sharedPictures is not null || sharedReturns && minor1 || presentationReturn is not null || shapeNewcomer is not null
                ? Channel.CreateUnbounded<Task>() : null;
            async Task<(SeatBrowserPipe Pipe, Guid Id)> StartPipeAsync(SessionHost renderer, CouchCoopBrowserServer seat)
                => await StartSessionPipeAsync(manager, await launched.Reader.ReadAsync(token), renderer, seat,
                    seatEnds: seatEnds?.Writer);
            // The relay can finish before the seat has released the viewer. Each tracked join waits for its
            // descriptor before opening the next, so the two ends pair in order.
            async Task BothEnds(Task relay)
            {
                if (seatEnds is null) await relay;
                else await Task.WhenAll(relay, await seatEnds.Reader.ReadAsync(token));
            }

            // Returns the first settings record, which no request asked for.
            async Task<JsonElement?> PresentAsync(ClientWebSocket socket, Guid id, SessionHost renderer)
            {
                using var stream = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "stream"));
                Expect(stream.RootElement.GetProperty("descriptor").GetProperty("resourceBase").GetString()
                    == "/render-stream/" + renderer.RenderStreamSeatRoute, "public stream is bound to the assigned seat");
                if (joinAspect is not null)
                    Expect(stream.RootElement.GetProperty("descriptor").GetProperty("presentation").EnumerateArray()
                        .Select(size => size.GetInt32()).SequenceEqual([StreamingSeatLaunch.PresentationWidth(joinAspect,
                            StreamingSeatLaunch.DefaultMaxPresentationWidth), 1080]), "the relayed stream uses the join shape");
                using var attempt = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "attempt"));
                var attemptId = attempt.RootElement.GetProperty("attemptId").GetString();
                if (joined is not null)
                {
                    await joined(socket, attemptId!, host, renderer);
                    return null;
                }
                var receipt = JsonSerializer.Serialize(new { type = "firstFrame", viewGeneration = 1, attemptId });
                if (early is { } sooner)
                {
                    // The host reads in order: its receipt shows that it has the request, before the seat's record.
                    var receipts = host.Receipts;
                    await SendControlAsync(socket, sooner.Request);
                    await SendControlAsync(socket, receipt);
                    for (var waited = Stopwatch.StartNew(); host.Receipts == receipts && waited.ElapsedMilliseconds < 5000;)
                        await Task.Delay(10, token);
                    Expect(host.Receipts == receipts + 1, "the host read the early request");
                    sooner.Release();
                }
                var first = await NextSettingsAsync(socket);
                var values = first.GetProperty("values").GetRawText();
                // Only with a minor and controls does the record go on with the touch mod's settings.
                Expect((minor1 && profile
                        ? values.StartsWith("""{"refresh_rate":60,"stream_freeze_spines":false,"still_particles":true""", StringComparison.Ordinal)
                        : values == (profile ? """{"refresh_rate":60,"stream_freeze_spines":false}"""
                            : """{"refreshRate":60,"streamFreezeSpines":false}"""))
                    && first.TryGetProperty("sharedScreen", out var shared) == minor1 && (!minor1 || !shared.GetBoolean())
                    && first.TryGetProperty("unavailable", out _) == (minor1 && profile),
                    "a joining viewer is told what its seat runs at");
                Expect(attemptId == ConnectionRegistry.Shared.AttemptId(id), "public host owns the relayed attempt");
                await SendControlAsync(socket, receipt);
                await SendControlAsync(socket, receipt);
                // A round trip through the same ordered socket fences both receipts.
                await SendControlAsync(socket, profile
                    ? """{"type":"settings","viewGeneration":1,"values":{"refresh_rate":30}}"""
                    : """{"type":"settings","viewGeneration":1,"values":{"refreshRate":30}}""");
                if (early is not null) _ = await NextSettingsAsync(socket);
                var answer = await NextSettingsAsync(socket);
                Expect(answer.GetProperty("values").GetProperty(profile ? "refresh_rate" : "refreshRate").GetInt32() == 30,
                    "the fence's own answer");
                // Completion also needs the seat monitor's report, which comes from a task of its own.
                ConnectionStage Stage() => ConnectionRegistry.Shared.Snapshot().Rows.Single(row => row.Id == id).Stage;
                for (var waited = Stopwatch.StartNew(); Stage() != ConnectionStage.Complete && waited.ElapsedMilliseconds < 5000;)
                    await Task.Delay(10, token);
                Expect(Stage() == ConnectionStage.Complete, "the public host completed the matching attempt");
                return first;
            }

            CouchCoopBrowserServer Seat(SessionHost renderer, RecordingSpirectlRuntime sink) =>
                new(new StaticSpaFileProvider(root.Path), new CapturingAssetAdapter(), sink.NewEnvelopeFactory(),
                    preferredPort: 0, isHeadlessClient: true, rendererSwapHost: renderer);
            var first = new SessionHost { CapturePictures = sharedPictures is not null, StillParticles = true };
            var second = new SessionHost { StillParticles = true };
            if (sharedReturns && minor1)
            {
                var firstControl = first.Touch = new TouchModControl(seat: true, _ => { });
                var secondControl = second.Touch = new TouchModControl(seat: true, _ => { });
                await OnGameThread(() =>
                {
                    firstControl.DecideNothing("test");
                    secondControl.DecideNothing("test");
                });
            }
            var firstSink = new RecordingSpirectlRuntime { ActionSucceeds = true };
            var secondSink = new RecordingSpirectlRuntime { ActionSucceeds = true };
            await using var real = joinAspect is not null ? first.UseRealSwap(firstSink.NewEnvelopeFactory().RuntimeHost, root.Path) : null;
            await using var seatA = Seat(first, firstSink);
            await using var seatB = Seat(second, secondSink);
            await seatA.StartAsync();
            await seatB.StartAsync();
            (first.Sink, second.Sink) = (firstSink, secondSink);
            prepare?.Invoke(first, second);
            var firstGate = sharedPictures is null ? null : NewPictureGate();
            first.SettingsGate = firstGate ?? first.SettingsGate;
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
            if (sharedPictures is not null)
            {
                async Task<(ClientWebSocket Socket, Task Done)> Open(string request)
                {
                    var link = await ConnectSessionAsync(server, token, secure);
                    await SendControlAsync(link.Socket, request);
                    return (link.Socket, BothEnds(link.Done));
                }
                await SharedIdentityPicturesAsync((a.Socket, BothEnds(a.Done)), Open, host, first, firstGate!,
                    token, sharedPictures);
                Expect(!launched.Reader.TryPeek(out _) && first.Receipts == 0,
                    "all shared picture viewers used the original seat, and only the public host held receipts");
                return;
            }
            a = (a.Socket, BothEnds(a.Done));
            if (shapeNewcomer is not null)
            {
                await shapeNewcomer(server, first, a, BothEnds);
                Expect(!launched.Reader.TryPeek(out _), "the newcomer shares the existing game");
                return;
            }
            if (presentationReturn is not null)
            {
                // The allocating host's screen access is independent of the seat's view.
                access.Set(false, HostBrowserAccessReasons.Unavailable);
                host.Replace();
                await RelayReturnAsync(server, manager, first, a, BothEnds, token, presentationReturn);
                Expect(!launched.Reader.TryPeek(out _), "presentation rejoin keeps the original game");
                return;
            }
            var originalId = promoteClaim
                ? (await UninterruptedResultAsync(viewerA, "seat", token)).GetProperty("playerId").GetString()
                : null;
            var toldA = await PresentAsync(viewerA, launchA.Id, first);
            if (joined is not null) return;

            const string leave = """{"type":"leave","viewGeneration":1}""";
            async Task<(ClientWebSocket Socket, Task Done, JsonElement First)> OpenSharedWithSettingsAsync(string request,
                SessionHost renderer, string? expectedPlayerId = null)
            {
                var link = await ConnectSessionAsync(server, token, secure);
                try
                {
                    await SendControlAsync(link.Socket, request);
                    if (expectedPlayerId is not null)
                    {
                        var answer = UninterruptedResultAsync(link.Socket, "seat", token);
                        var launch = launched.Reader.WaitToReadAsync(token).AsTask();
                        Expect(await Task.WhenAny(answer, launch) == answer && !launched.Reader.TryPeek(out _),
                            "a return to the surviving player does not launch another game");
                        Expect((await answer).GetProperty("playerId").GetString() == expectedPlayerId,
                            "the surviving player's id is unchanged");
                    }
                    var stream = await UninterruptedResultAsync(link.Socket, "stream", token);
                    Expect(stream.GetProperty("descriptor").GetProperty("resourceBase").GetString()
                        == "/render-stream/" + renderer.RenderStreamSeatRoute, "shared join reuses the requested seat stream");
                    var settings = await NextSettingsAsync(link.Socket);
                    return (link.Socket, BothEnds(link.Done), settings);
                }
                catch
                {
                    link.Socket.Dispose();
                    throw;
                }
            }

            async Task<(ClientWebSocket Socket, Task Done)> OpenSharedAsync(string request, SessionHost renderer)
            {
                var link = await OpenSharedWithSettingsAsync(request, renderer);
                return (link.Socket, link.Done);
            }

            async Task LeaveSharedAsync((ClientWebSocket Socket, Task Done) link)
            {
                await SendControlAsync(link.Socket, leave);
                await link.Done.WaitAsync(token);
            }

            if (sharedSettings is not null)
            {
                await sharedSettings(viewerA, toldA!.Value, first, request => OpenSharedWithSettingsAsync(request, first));
                Expect(!launched.Reader.TryPeek(out _), "all settings viewers used the original seat");
                await LeaveSharedAsync(a);
                return;
            }

            if (sharedReturns)
            {
                var shared = await OpenSharedAsync(join, first);
                using var sharedSocket = shared.Socket;
                Expect(!launched.Reader.TryPeek(out _) && first.Pages.Length == 2,
                    "two session pages share the first launched seat");
                using var choices = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(sharedSocket, "choices"));
                Expect(!choices.RootElement.GetProperty("seats").EnumerateArray().Any(item => item.GetString() == "seat-2"),
                    "the occupied seat stays out of the picker");
                await LeaveSharedAsync(shared);
                Expect(manager.OwnsSessionRoute(launchA.Id, first.RenderStreamSeatRoute)
                    && !manager.DescribeSeats().Single(seat => seat.NetId == 1002).Detached,
                    "the moving viewer's leave keeps the original seat owned");
            }

            var b = await ConnectSessionAsync(server, token, secure);
            using var viewerB = b.Socket;
            var secondJoin = profile ? join[..^1] + ",\"seatId\":\"seat-3\"}" : join;
            await SendControlAsync(viewerB, sharedReturns ? secondJoin : secondJoin.Replace("Alex", "Bea"));
            var launchB = await StartPipeAsync(second, seatB);
            await using var pipeB = launchB.Pipe;
            b = (b.Socket, BothEnds(b.Done));
            string? movedId = null;
            if (sharedReturns && minor1)
            {
                var record = await UninterruptedResultAsync(viewerB, "seat", token);
                movedId = record.GetProperty("playerId").GetString();
                var lobby = PlayerNameRosterTests.Lobby(
                    new("p:1002", "Alex", null, true), new("p:1003", "Alex", null, true));
                facts.RosterRead = () => new RosterFacts(RosterRootScenes.LoadGame,
                    lobby.Lobby! with { IsSavedRun = true, SavedRunSeatIds = ["p:1002", "p:1003"] }, null);
                var saved = JsonSerializer.Deserialize<JsonElement>(
                    await SessionArtifactAsync(server, "/client/session/players.json", false, token));
                Expect(saved.GetProperty("players").GetArrayLength() == 1,
                    "the saved picker still displays just one Alex without retiring the moved device's id");
                facts.RosterRead = () => lobby;
            }
            var toldB = await PresentAsync(viewerB, launchB.Id, second);
            if (sharedReturns)
            {
                Expect(manager.NetIdForClaimedName("Alex") == 1002,
                    "the original seat remains the name's claim after the move");
                if (promoteClaim)
                {
                    await LeaveSharedAsync(a);
                    if (reserveMovedSeat)
                    {
                        manager.ReservePresentationReturn(launchB.Id, second.RenderStreamSeatRoute);
                        await LeaveSharedAsync(b);
                        Expect(!manager.SessionSeatFree(1003)
                            && manager.DescribeSeats().Single(seat => seat.NetId == 1003).Devices == 0,
                            "the moved seat has only a presentation return reservation");
                    }
                    var takeover = await OpenSharedAsync(join.Replace("Alex", "Bea")[..^1] + ",\"seatId\":\"seat-2\"}", first);
                    using var takeoverSocket = takeover.Socket;
                    Expect(manager.NetIdForClaimedName("Bea") == 1002 && manager.NetIdForClaimedName("Alex") == 1003,
                        "Bea takes the retained game and Alex's remaining seat takes the name claim");
                    facts.RosterRead = () => PlayerNameRosterTests.Lobby(
                        new("p:1002", "Bea", null, true), new("p:1003", "Alex", null, true));
                    CouchCoopRosterSignals.NoteNameChanged();
                    var plain = await OpenSharedWithSettingsAsync(join, second, movedId!);
                    using var returningSocket = plain.Socket;
                    var stale = await OpenSharedWithSettingsAsync(join[..^1] + ",\"playerId\":\"" + originalId + "\"}", second, movedId!);
                    using var staleSocket = stale.Socket;
                    Expect(manager.DescribeSeats().Single(seat => seat.NetId == 1003).Devices == (reserveMovedSeat ? 2 : 3),
                        "the name-only and stale-id returns both share Alex's surviving game");
                    await LeaveSharedAsync((plain.Socket, plain.Done));
                    await LeaveSharedAsync((stale.Socket, stale.Done));
                    await LeaveSharedAsync(takeover);
                    if (!reserveMovedSeat) await LeaveSharedAsync(b);
                    return;
                }
                if (minor1 && profile)
                {
                    await SendControlAsync(viewerA, SettingsRequest(ParticlesOff));
                    Expect(SameJson(await NextSettingsAsync(viewerA), SettingsRecord(ParticlesOff))
                        && !first.StillParticles && second.StillParticles && !host.StillParticles,
                        "still particles changes only the selected seat");
                }
                await LeaveSharedAsync(a);
                await LeaveSharedAsync(b);
                Expect(manager.DescribeSeats().Where(seat => seat.NetId is 1002 or 1003).All(seat => seat.Detached),
                    "each seat retains its process in grace after its last viewer leaves");
                var movedReturn = await OpenSharedWithSettingsAsync(movedId is null ? secondJoin
                    : join[..^1] + ",\"playerId\":\"" + movedId + "\"}", second);
                using var movedSocket = movedReturn.Socket;
                using var choices = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(movedSocket, "choices"));
                Expect(choices.RootElement.GetProperty("seats").EnumerateArray().Any(item => item.GetString() == "seat-2"),
                    "the picker offers the original seat as soon as its last device leaves");
                var plainReturn = await OpenSharedWithSettingsAsync(join, first);
                using var plainSocket = plainReturn.Socket;
                var originalReturn = await OpenSharedWithSettingsAsync(join[..^1] + ",\"seatId\":\"seat-2\"}", first);
                using var originalSocket = originalReturn.Socket;
                Expect(!launched.Reader.TryPeek(out _) && manager.CountLiveSeatProcesses() == 2
                    && manager.NetIdForClaimedName("Alex") == 1002,
                    "the named return and explicit seat returns reuse both processes and preserve the name claim");
                if (minor1 && profile)
                    Expect(StillParticles(movedReturn.First) && !StillParticles(plainReturn.First)
                        && !plainReturn.First.TryGetProperty("inUse", out _)
                        && !StillParticles(originalReturn.First) && originalReturn.First.GetProperty("inUse").GetBoolean(),
                        "returning alone and sharing the process preserve the seat's changed particle setting");
                await LeaveSharedAsync((plainReturn.Socket, plainReturn.Done));
                Expect(!manager.DescribeSeats().Single(seat => seat.NetId == 1002).Detached,
                    "the first remaining viewer still owns the original seat");
                await LeaveSharedAsync((originalReturn.Socket, originalReturn.Done));
                await LeaveSharedAsync((movedReturn.Socket, movedReturn.Done));
                return;
            }
            Expect(host.Receipts == 2 && first.Receipts == 0 && second.Receipts == 0,
                "only the public host records one receipt per seat");
            Expect(manager.OwnsSessionRoute(launchA.Id, first.RenderStreamSeatRoute)
                && manager.OwnsSessionRoute(launchB.Id, second.RenderStreamSeatRoute)
                && !manager.OwnsSessionRoute(launchA.Id, second.RenderStreamSeatRoute)
                && !manager.OwnsSessionRoute(launchB.Id, first.RenderStreamSeatRoute), "seat routes are not interchangeable");

            if (instead is not null)
            {
                await instead((viewerA, toldA), (viewerB, toldB));
                return;
            }

            // Each presentation above sent a settings record as its fence.
            first.Applied.Clear();
            second.Applied.Clear();
            await SendControlAsync(viewerA, profile
                ? """{"type":"settings","viewGeneration":1,"values":{"refresh_rate":12,"stream_freeze_spines":true}}"""
                : """{"type":"settings","viewGeneration":1,"values":{"refreshRate":12,"streamFreezeSpines":true}}""");
            Expect((await NextSettingsAsync(viewerA)).GetProperty("values").GetRawText() == (profile
                    ? """{"refresh_rate":12,"stream_freeze_spines":true}""" : """{"refreshRate":12,"streamFreezeSpines":true}"""),
                "the change is answered with the values that hold");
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
            var duplicate = await OpenSharedAsync(join, first);
            using var sharedViewer = duplicate.Socket;
            Expect(first.Pages.Length == 2 && manager.OwnsSessionRoute(launchA.Id, first.RenderStreamSeatRoute)
                && !launched.Reader.TryPeek(out _), "another device joins the same seat without replacing its owner");

            await SendControlAsync(viewerA, leave);
            await Task.WhenAll(a.Done, first.Released.Task).WaitAsync(token);
            Expect(!manager.OwnsSessionRoute(launchA.Id, first.RenderStreamSeatRoute) && first.Releases == 1
                && first.Pages.Length == 1 && manager.OwnsSessionRoute(launchB.Id, second.RenderStreamSeatRoute)
                && second.Releases == 0, "leave releases only the departing device");
            first.Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await LeaveSharedAsync(duplicate);
            await first.Released.Task.WaitAsync(token);
            Expect(first.Pages.Length == 0 && first.Releases == 2, "last device releases the remaining page");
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
