using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;

internal sealed partial class BrowserServerRouteTests
{
    private static async Task PresentationReservationAsync(CancellationToken token, Action<bool, string> check)
    {
        var time = new HeadlessClientManagerTests.ReconnectClock();
        var launched = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new HeadlessClientManager(slot =>
            launched.TrySetResult(slot) ? new HostSeatExitTests.Child(slot) { ExitOnSignal = true } : null,
            readinessProbe: null, sharedRelay: true, registerProcessExit: false, browserReconnectTime: time);
        manager.ConfigureConnectionMonitoring(_ => true, () => 12345);
        var inRun = false;
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RunRead = () => inRun,
            RosterRead = () => inRun
                ? PlayerNameRosterTests.Run(PlayerNameRosterTests.RunPlayer("p:1", "Host", true),
                    PlayerNameRosterTests.RunPlayer("p:1002", "Alex", true))
                : PlayerNameRosterTests.Lobby(new("p:1", "Host", null, true), new("p:1002", "Alex", null, true)),
        };
        await CouchCoopGameFactsTests.WithSourceAsync(facts, async () =>
        {
            var port = HeadlessClientManager.SlotToPort(2);
            Task<int?> Join(Guid id)
            {
                manager.BeginSessionClaim(id);
                return manager.EnsureHeadlessAsync(id, "Alex", token, targetNetId: 1002);
            }
            void Leave(Guid id)
            {
                manager.EndSessionClaim(id);
                BrowserDisconnectSeat.Apply(manager, id, () => inRun, _ => throw new Exception("unexpected eviction"), _ => { });
            }

            var first = Guid.NewGuid();
            var opening = Join(first);
            check(await launched.Task.WaitAsync(token) == 2, "the relay owns Alex's seat");
            var route = manager.SharedMirrorPathForPort(port)!.Split('=').Last();
            check(manager.TryResolveSeatRelay(route, out _, out var credential), "the seat has a relay route");
            var generation = HeadlessConnectionControl.Shared.Snapshot().Single(entry => entry.Slot == 2).Generation;
            HeadlessConnectionControl.Shared.Observe(credential, generation,
                new(1, "Connecting", null, null, 1, port, CloudSaveIsolated: true, RelayReady: true));
            check(await opening == port, "Alex joins the seat");

            manager.ReservePresentationReturn(first, route);
            time.Advance(TimeSpan.FromSeconds(1));
            Leave(first);
            check(!manager.DescribeSeats()[0].ReconnectPending, "a reserved lobby place is hidden during the return");
            time.Advance(TimeSpan.FromSeconds(29));
            check(manager.DescribeSeats()[0].ReconnectPending && manager.SessionSeatFree(1002),
                "the reservation expires before the later lobby disconnect deadline");

            var playing = Guid.NewGuid();
            check(await Join(playing) == port, "Alex resumes the lobby seat");
            inRun = true;
            manager.ReservePresentationReturn(playing, route);
            Leave(playing);
            time.Advance(TimeSpan.FromSeconds(1));
            var back = Guid.NewGuid();
            check(!manager.SessionSeatFree(1002) && await Join(back) == port, "Alex returns to the reserved place");
            Leave(back);
            check(manager.SessionSeatFree(1002), "return cleared the reservation before an ordinary disconnect");

            var last = Guid.NewGuid();
            check(await Join(last) == port, "Alex rejoins the same game");
            manager.ReservePresentationReturn(last, route);
            Leave(last);
            time.Advance(TimeSpan.FromMilliseconds(29999));
            check(!manager.SessionSeatFree(1002) && time.ActiveCount == 0, "detached place stays reserved without a timer");
            time.Advance(TimeSpan.FromMilliseconds(1));
            check(manager.SessionSeatFree(1002) && manager.DescribeSeats()[0] is { Detached: true, Devices: 0, ProcessLive: true },
                "at 30 seconds the place is free and the game remains detached");
        });
    }

    private static async Task SparseProfileChoicesAsync(CancellationToken token, Action<bool, string> check)
    {
        var host = new RosterLobbySeat("p:1", "Host", null, true);
        var alex = new RosterLobbySeat("p:1002", "Alex", null, false);
        var bea = new RosterLobbySeat("p:1005", "Bea", null, false);
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            CapRead = () => 3,
            RosterRead = () => new(RosterRootScenes.LoadGame,
                new RosterLobby("host", host.Id, true, [host, alex, bea], [alex.Id, "p:1003", bea.Id]), null),
        };
        var launched = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new HeadlessClientManager(slot =>
        {
            launched.TrySetResult(slot);
            return new HostSeatExitTests.Child(slot) { ExitOnSignal = true };
        }, readinessProbe: null, sharedRelay: true, registerProcessExit: false, maxSeatsProbe: () => 2,
            streamingConfig: new("extension", "calibration"), captureLoadProbe: RenderCaptureLoadProbeTests.NoNativeProbe());
        manager.ConfigureConnectionMonitoring(_ => true, () => 12345);
        await WithSessionServerAsync(new SessionHost(), async (server, _, _) =>
        {
            using var root = new TempStaticRoot();
            var renderer = new SessionHost();
            await using var seat = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
                isHeadlessClient: true, rendererSwapHost: renderer);
            await seat.StartAsync();
            async Task<string?[]> Choices(ClientWebSocket socket)
            {
                var choices = await UninterruptedResultAsync(socket, "choices", token);
                return choices.GetProperty("seats").EnumerateArray().Select(s => s.GetString()).ToArray();
            }

            var plain = await ConnectSessionAsync(server, token);
            using var first = plain.Socket;
            await SendControlAsync(first, ProfileJoinText);
            var slot = await launched.Task.WaitAsync(token);
            check(slot == 2, "Alex joins saved seat 2");
            alex = alex with { IsConnected = true };
            CouchCoopRosterSignals.NoteNameChanged();
            await using var pipe = (await StartSessionPipeAsync(manager, slot, renderer, seat)).Pipe;
            var capped = await Choices(first);
            var minor = await ConnectSessionAsync(server, token);
            using var second = minor.Socket;
            await SendControlAsync(second, ProfileJoinText[..^1] + ",\"minor\":1}");
            var extended = await Choices(second);
            second.Abort();
            await minor.Done.WaitAsync(token);
            first.Abort();
            await plain.Done.WaitAsync(token);
            check(capped is ["seat-3"], $"plain choices stay capped, got {string.Join(", ", capped)}");
            check(extended is ["seat-3", "seat-5"], "minor 1 choices also include Bea's free seat above the cap");
        }, manager: manager, facts: facts);
    }

    private static async Task SavedSeatAsync(CancellationToken token, Action<bool, string> check, bool stalePick, bool minor1)
    {
        var host = new RosterLobbySeat("p:1", "Host", null, true);
        var alex = new RosterLobbySeat("p:1003", "Alex", null, false);
        var bea = new RosterLobbySeat("p:1002", "Bea", null, false);
        var lobby = stalePick
            ? new RosterLobby("host", host.Id, true, [host, bea, alex], [bea.Id, alex.Id])
            : new RosterLobby("host", host.Id, true, [host, alex], [alex.Id]);
        var cap = lobby.Seats.Count;
        RosterFacts? run = PlayerNameRosterTests.Run(PlayerNameRosterTests.RunPlayer(host.Id, "Host", true),
            PlayerNameRosterTests.RunPlayer(alex.Id, "Alex", false));
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            CapRead = () => run is null ? cap : null,
            RosterRead = () => run ?? new(RosterRootScenes.LoadGame, lobby, null),
        };
        var launched = Channel.CreateUnbounded<int>();
        using var manager = new HeadlessClientManager(slot =>
        {
            launched.Writer.TryWrite(slot);
            return new HostSeatExitTests.Child(slot) { ExitOnSignal = true };
        }, readinessProbe: null, sharedRelay: true, registerProcessExit: false, maxSeatsProbe: () => cap - 1,
            streamingConfig: new("extension", "calibration"), captureLoadProbe: RenderCaptureLoadProbeTests.NoNativeProbe());
        manager.ConfigureConnectionMonitoring(_ => true, () => 12345);
        await WithSessionServerAsync(new SessionHost(), async (server, _, _) =>
        {
            async Task<(ClientWebSocket Socket, Task Done)> Open(string join)
            {
                var link = await ConnectSessionAsync(server, token);
                await SendControlAsync(link.Socket, join);
                return link;
            }
            // An older page left its verdict of the run before the host loaded the save.
            var page = await ConnectSessionAsync(server, token, origin: null, path: "/ws?" + GatedQuery);
            using (page.Socket)
            {
                using (await ReadSessionAsync(page.Socket)) { }
                page.Socket.Abort();
                await page.Done.WaitAsync(token);
            }
            check(server.MirrorSeats().RefuseJoin(1003) is not null, "the closed page saw Alex offline in the run");
            run = null;
            var players = JsonSerializer.Deserialize<JsonElement>(
                await SessionArtifactAsync(server, SessionPlayers.Path, false, token));
            var alexRow = PlayerRow(players, "Alex");
            var alexId = alexRow.GetProperty("id").GetString();
            check(players.GetProperty("players").GetArrayLength() == cap && alexRow.GetProperty("joinable").GetBoolean(),
                "Alex is available in the save");
            var join = ProfileJoinText[..^1] + (stalePick ? ",\"seatId\":\"seat-4\"" : "")
                + (minor1 ? ",\"minor\":1" : "");
            var missing = await Open(join.Replace("Alex", "Missing") + "}");
            using (missing.Socket)
            {
                var denial = UninterruptedResultAsync(missing.Socket, "denied", token);
                var started = launched.Reader.WaitToReadAsync(token).AsTask();
                check(await Task.WhenAny(denial, started) == denial && !manager.HasNameClaim("Missing"),
                    "a missing name cannot launch or claim another saved player's seat");
                if (!minor1)
                    check((await denial).GetRawText() == "{\"type\":\"denied\",\"viewGeneration\":1,\"text\":"
                        + "\"The host could not give you a place in the game. Try again. If it keeps happening, restart the game on the host.\"}",
                        "a missing plain name or pick keeps the plain refusal bytes");
                else
                    check((await denial).GetProperty("code").GetString() == "name-unknown", "unknown saved name");
                await missing.Done.WaitAsync(token);
            }

            using var root = new TempStaticRoot();
            var renderer = new SessionHost();
            await using var seat = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
                isHeadlessClient: true, rendererSwapHost: renderer);
            await seat.StartAsync();
            var first = await Open(join + "}");
            using var viewer = first.Socket;
            var answer = UninterruptedResultAsync(viewer, "seat", token);
            var launch = launched.Reader.ReadAsync(token).AsTask();
            check(await Task.WhenAny(launch, answer) == launch && await launch == 3,
                "Alex joins slot 3 by name even with a missing pick or a gap in the save");
            lobby = lobby with { Seats = [.. lobby.Seats.SkipLast(1), alex with { IsConnected = true }] };
            CouchCoopRosterSignals.NoteNameChanged();
            await using var pipe = (await StartSessionPipeAsync(manager, 3, renderer, seat)).Pipe;
            if (!minor1)
            {
                check(!(await answer).TryGetProperty("playerId", out _) && manager.CanReturnToSessionSeat(1003, "Alex")
                    && manager.SessionSeatFree(1002), "a plain join by name takes Alex's own place and omits playerId");
                viewer.Abort();
                await first.Done.WaitAsync(token);
                return;
            }
            check((await answer).GetProperty("playerId").GetString() == alexId, "the saved seat returns its listed id");
            _ = await UninterruptedResultAsync(viewer, "stream", token);
            var pick = join + ",\"playerId\":\"" + alexId + "\"}";
            var seatPick = join.Replace("Alex", "Host") + ",\"seatId\":\"seat-3\"}";
            foreach (var request in new[] { pick.Replace("Alex", "Host"), pick, seatPick })
            {
                var shared = await Open(request);
                using var device = shared.Socket;
                var reply = await UninterruptedResultAsync(device, "seat", token);
                check(reply.GetProperty("playerId").GetString() == alexId
                    && reply.GetProperty("seatId").GetString() == renderer.RenderStreamSeatRoute
                    && !launched.Reader.TryPeek(out _), "a picked saved player or seat shares Alex's screen");
                var current = await ChangedPlayersAsync(server, CouchCoopRosterSignals.NoteNameChanged, token);
                var row = PlayerRow(current, "Alex");
                check(row.GetProperty("id").GetString() == alexId && row.GetProperty("joinable").GetBoolean()
                    && row.GetProperty("devices").GetInt32() == 2, "slot 3 keeps its id and counts both devices");
                device.Abort();
                await shared.Done.WaitAsync(token);
            }
            viewer.Abort();
            await first.Done.WaitAsync(token);
        }, manager: manager, facts: facts);
    }

    private static async Task SessionPlayerReturnsAsync(CancellationToken token, Action<bool, string> check, bool byId)
    {
        var host = new RosterLobbySeat("p:1", "Host", null, true);
        var alex = new RosterLobbySeat("p:1003", "Alex", null, false);
        var saved = new RosterFacts(RosterRootScenes.LoadGame,
            new RosterLobby("host", host.Id, true, [host, new("p:1002", "Bea", null, false), alex],
                ["p:1002", alex.Id, "p:1005"]), null);
        RosterFacts? roster = saved;
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RunRead = () => roster?.Run is not null, CapRead = () => 4, RosterRead = () => roster,
        };
        var clock = new HeadlessClientManagerTests.ReconnectClock();
        var launched = Channel.CreateUnbounded<int>();
        using var manager = new HeadlessClientManager(slot =>
        {
            launched.Writer.TryWrite(slot);
            return new HostSeatExitTests.Child(slot) { ExitOnSignal = true };
        }, readinessProbe: null, sharedRelay: true, registerProcessExit: false, browserReconnectTime: clock, maxSeatsProbe: () => 3,
            streamingConfig: new("extension", "calibration"), captureLoadProbe: RenderCaptureLoadProbeTests.NoNativeProbe());
        manager.ConfigureConnectionMonitoring(_ => true, () => 12345);
        var hostRenderer = new SessionHost();
        await WithSessionServerAsync(hostRenderer, async (server, hostRuntime, access) =>
        {
            using var root = new TempStaticRoot();
            var renderer = new SessionHost();
            var runtime = new RecordingSpirectlRuntime { ActionSucceeds = true };
            await using var seat = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), runtime.NewEnvelopeFactory(), preferredPort: 0,
                isHeadlessClient: true, rendererSwapHost: renderer);
            await seat.StartAsync();
            var ends = Channel.CreateUnbounded<Task>();
            async Task ReadLegacyPage()
            {
                var page = await ConnectSessionAsync(server, token, origin: null, path: "/ws?" + GatedQuery);
                using (page.Socket)
                {
                    using (await ReadSessionAsync(page.Socket)) { }
                    page.Socket.Abort();
                    await page.Done.WaitAsync(token);
                }
            }

            roster = PlayerNameRosterTests.Run(PlayerNameRosterTests.RunPlayer(host.Id, "Host", true),
                PlayerNameRosterTests.RunPlayer(alex.Id, "Alex", false));
            await ReadLegacyPage();
            check(server.MirrorSeats().RefuseJoin(1003) is not null, "the closed page observed Alex offline");
            var offline = await Open(Join("Alex"));
            _ = await UninterruptedResultAsync(offline.Socket, "denied", token);
            await Lose(offline, false);
            check(!launched.Reader.TryPeek(out _), "a run cannot launch an offline player");
            roster = saved;
            var players = JsonSerializer.Deserialize<JsonElement>(
                await SessionArtifactAsync(server, SessionPlayers.Path, false, token));
            var alexRow = PlayerRow(players, "Alex");
            check(alexRow.GetProperty("joinable").GetBoolean(), "saved lobby can launch Alex again");
            var hostId = PlayerRow(players, "Host").GetProperty("id").GetString()!;
            var alexId = alexRow.GetProperty("id").GetString()!;
            static string Join(string name, string? id = null, bool profile = false)
                => (profile ? ProfileJoinText : SessionJoinText).Replace("Alex", name)[..^1]
                + ",\"minor\":1" + (id is null ? "" : ",\"playerId\":\"" + id + "\"") + "}";

            async Task<(ClientWebSocket Socket, Task Done)> Open(string join)
            {
                var link = await ConnectSessionAsync(server, token);
                await SendControlAsync(link.Socket, join);
                return link;
            }
            async Task<string> ReadSeat(ClientWebSocket socket, bool relayed = true)
            {
                var answer = await UninterruptedResultAsync(socket, "seat", token);
                var stream = await UninterruptedResultAsync(socket, "stream", token);
                var route = answer.GetProperty("seatId").GetString();
                check((!relayed || route == renderer.RenderStreamSeatRoute)
                    && stream.GetProperty("descriptor").GetProperty("resourceBase").GetString() == "/render-stream/" + route,
                    "the seat and stream use the same route");
                return answer.GetProperty("playerId").GetString()!;
            }
            // Close viewers in join order so each public socket waits for its matching private pipe.
            async Task Lose((ClientWebSocket Socket, Task Done) link, bool relayed = true)
            {
                link.Socket.Abort();
                link.Socket.Dispose();
                await link.Done.WaitAsync(token);
                if (relayed) await (await ends.Reader.ReadAsync(token)).WaitAsync(token);
            }
            async Task Denied(string id, string code)
            {
                var link = await Open(Join(code == "name-unknown" ? "Missing" : "Alex", id));
                using var socket = link.Socket;
                var denial = await UninterruptedResultAsync(socket, "denied", token);
                check(denial.GetProperty("code").GetString() == code, $"player selection refused with {code}");
                await Lose(link, false);
            }
            async Task<SeatBrowserPipe> Launch()
            {
                var slot = await launched.Reader.ReadAsync(token);
                check(slot == 3, $"Alex owns saved place 3, launched {slot}");
                var connected = alex with { IsConnected = true };
                roster = byId
                    ? saved with { Lobby = saved.Lobby! with { Seats = [host, connected] } }
                    : PlayerNameRosterTests.Lobby(host, connected);
                CouchCoopRosterSignals.NoteNameChanged();
                return (await StartSessionPipeAsync(manager, slot, renderer, seat, seatEnds: ends.Writer)).Pipe;
            }

            var plain = await Open(SessionJoinText.Replace("Alex", "Host"));
            check(await ReadNextWsMessageOfTypeAsync(plain.Socket, "seat")
                == "{\"type\":\"seat\",\"viewGeneration\":1,\"seatId\":\""
                    + hostRenderer.RenderStreamSeatRoute + "\"}", "the plain host seat keeps its bytes");
            await Lose(plain, false);
            var direct = await Open(Join("Host"));
            check(await ReadSeat(direct.Socket, false) == hostId, "joining the host by name returns the host row");
            await Lose(direct, false);
            direct = await Open(Join("Alex", hostId));
            check(await ReadSeat(direct.Socket, false) == hostId, "a host selection overrides a different stored name");
            await Lose(direct, false);
            access.Set(false);
            await Denied(hostId, "access-off");
            access.Set(true);
            await Denied("p:1003", "name-unknown");
            var first = await Open(byId ? Join("Other", alexId, profile: true) : Join("Alex"));
            var firstAnswer = UninterruptedResultAsync(first.Socket, "seat", token);
            var launch = launched.Reader.WaitToReadAsync(token).AsTask();
            check(await Task.WhenAny(launch, firstAnswer) == launch, "saved lobby joins a seat the old page saw offline");
            await using (var pipe = await Launch())
            {
                check((await firstAnswer).GetProperty("playerId").GetString() == alexId, "saved player id");
                _ = await UninterruptedResultAsync(first.Socket, "stream", token);
                if (byId)
                {
                    var choices = await UninterruptedResultAsync(first.Socket, "choices", token);
                    var available = choices.GetProperty("seats").EnumerateArray().Select(s => s.GetString()).ToArray();
                    check(available.Contains("seat-2") && available.Contains("seat-5"),
                        "profile choices include the free saved seats even above the cap");
                    await Lose(first);
                    return;
                }
                // The plain client still uses the legacy directory. Refresh it only after
                // the minor join has succeeded without an open legacy page.
                await ReadLegacyPage();
                var legacy = await Open(SessionJoinText);
                check(await ReadNextWsMessageOfTypeAsync(legacy.Socket, "seat")
                    == "{\"type\":\"seat\",\"viewGeneration\":1,\"seatId\":\""
                        + renderer.RenderStreamSeatRoute + "\"}", "the plain relayed seat keeps its bytes");
                var second = await Open(Join("alex"));
                check(await ReadSeat(second.Socket) == alexId && manager.DescribeSeats()[1].Devices == 3,
                    "devices with and without a minor share the player by name");
                await Lose(first);
                await Lose(legacy);
                await Lose(second);
                clock.Advance(TimeSpan.FromSeconds(29));
                var back = await Open(Join("Other", alexId));
                check(await ReadSeat(back.Socket) == alexId && clock.ActiveCount == 0 && !launched.Reader.TryPeek(out _),
                    "the selected player returns through the same relay within grace");
                await Lose(back);
                clock.Advance(TimeSpan.FromSeconds(31));
                check(!manager.DescribeSeats()[1].ProcessLive, "expiry stopped the lobby process");
            }

            var oldRoute = renderer.RenderStreamSeatRoute;
            roster = PlayerNameRosterTests.Lobby(host);
            CouchCoopRosterSignals.NoteNameChanged();
            var late = await Open(Join("Alex", alexId));
            await using var restarted = await Launch();
            check(await ReadSeat(late.Socket) == alexId && renderer.RenderStreamSeatRoute != oldRoute,
                "after grace the same player returns through a new relay");
            roster = null;
            var gap = await ChangedPlayersAsync(server, CouchCoopRosterSignals.NoteNameChanged, token);
            check(gap.GetProperty("players").GetArrayLength() == 0, "the picker hides an unreadable run");
            roster = new(RosterRootScenes.MainMenu, null, null);
            await ChangedPlayersAsync(server, CouchCoopRosterSignals.NoteNameChanged, token);
            roster = PlayerNameRosterTests.Run(PlayerNameRosterTests.RunPlayer(host.Id, "Host", true),
                PlayerNameRosterTests.RunPlayer(alex.Id, "Alex", false));
            await ChangedPlayersAsync(server, CouchCoopRosterSignals.NoteNameChanged, token);
            await Denied("missing", "name-unknown");
            var running = await Open(Join("Other", alexId));
            check(await ReadSeat(running.Socket) == alexId, "the original id joins the same run player after a roster gap and menu");
            await Lose(late);
            roster = PlayerNameRosterTests.Lobby(host, alex with { IsConnected = true });
            await Lose(running);

            var priorOwner = manager.DescribeSeats()[1];
            var change = ProfileJoinText.Replace("Alex", "Cal")[..^1] + ",\"minor\":1,\"seatId\":\"seat-3\"}";
            var replacement = await Open(change);
            var calId = await ReadSeat(replacement.Socket);
            check(calId != alexId && manager.CanReturnToSessionSeat(1003, "Cal"), "manual pick gets a new owner id");
            var plainPick = await Open(ProfileJoinText.Replace("Alex", "Chris")[..^1] + ",\"seatId\":\"seat-3\"}");
            var plainSeat = await UninterruptedResultAsync(plainPick.Socket, "seat", token);
            check(!plainSeat.TryGetProperty("playerId", out _) && plainSeat.GetProperty("seatId").GetString()
                == renderer.RenderStreamSeatRoute, "a plain profile pick shares the occupied seat");
            _ = await UninterruptedResultAsync(plainPick.Socket, "stream", token);
            var shared = await Open(change.Replace("Cal", "Host"));
            check(await ReadSeat(shared.Socket) == calId && manager.CanReturnToSessionSeat(1003, "Cal"),
                "an occupied profile pick shares the screen without renaming the owner");
            await Lose(replacement);
            await Lose(plainPick);
            await Lose(shared);
            var missing = await Open(change.Replace("Cal", "Host").Replace("seat-3", "seat-9"));
            check(await ReadSeat(missing.Socket, false) == hostId, "a missing profile place falls back to name");
            await Lose(missing, false);
            var racing = Guid.NewGuid();
            manager.BeginSessionClaim(racing);
            try
            {
                var changed = false;
                check(await manager.EnsureHeadlessAsync(racing, "Alex", token, targetNetId: 1003,
                    selectedSeat: priorOwner, onSelectionChanged: () => changed = true) is null && changed,
                    "a takeover at bind signals the host to retry by name");
            }
            finally { manager.EndSessionClaim(racing); }
            check(manager.CanReturnToSessionSeat(1003, "Cal") && !launched.Reader.TryPeek(out _),
                "a stale id cannot take the replacement's free place back within grace");
            var own = await Open(Join("Alex", alexId));
            var ownAnswer = UninterruptedResultAsync(own.Socket, "seat", token);
            var ownLaunch = launched.Reader.ReadAsync(token).AsTask();
            check(await Task.WhenAny(ownLaunch, ownAnswer) == ownLaunch && await ownLaunch == 2,
                "after takeover a stale id gives Alex a new place by name");
            roster = PlayerNameRosterTests.Lobby(host, new("p:1002", "Alex", null, true),
                new("p:1003", "Cal", null, true));
            CouchCoopRosterSignals.NoteNameChanged();
            await using var ownPipe = (await StartSessionPipeAsync(manager, 2, renderer, seat, seatEnds: ends.Writer)).Pipe;
            var newId = (await ownAnswer).GetProperty("playerId").GetString();
            _ = await UninterruptedResultAsync(own.Socket, "stream", token);
            check(newId != alexId && newId != calId && manager.CanReturnToSessionSeat(1002, "Alex")
                && manager.CanReturnToSessionSeat(1003, "Cal"), "neither device gets a third player's place");
            await Lose(own);
        }, manager: manager, facts: facts);
    }
}
