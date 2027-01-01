using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using CouchCoop.MirrorProtocol.Envelopes;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Tests;
using CouchCoop.Mod.Session;
using static TestAssert.InvalidOperation;

// The older page in a saved-run lobby: a join carries only a name, and that name finds the player's saved seat.
internal sealed partial class BrowserServerRouteTests
{
    private static readonly RosterLobbySeat SavedHost = new("p:1", "Host", null, true);
    private static readonly RosterLobbySeat SavedAlex = new("p:1003", "Alex", null, false);

    // A save for two players whose second slot number leaves a gap: it expects netId 1003, above the cap of 2.
    private static readonly RosterFacts SavedRunRoster = new(RosterRootScenes.LoadGame,
        new RosterLobby("host", SavedHost.Id, true, [SavedHost, SavedAlex], [SavedHost.Id, SavedAlex.Id]), null);

    private static readonly RosterFacts NewRunRoster = new(RosterRootScenes.CharacterSelect,
        new RosterLobby("host", SavedHost.Id, false, [SavedHost], []), null);

    private static async Task RunSavedSeatJoinsAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;

        await WithOlderPageLobbyAsync(token, SavedRunRoster, async (join, manager, launched, _) =>
        {
            var missing = await join("Missing");
            Expect(missing.TryGetProperty("joinRejection", out var refusal) && refusal.GetString() == "not-a-session-player",
                "a name that is not in the save is refused: " + JoinAnswer(missing));
            Expect(launched.IsEmpty && !manager.HasNameClaim("Missing"), "…and launches and claims nothing");

            var host = await join("Host");
            Expect(host.TryGetProperty("directView", out var direct) && direct.GetBoolean() && launched.IsEmpty,
                "the host's name watches the host: " + JoinAnswer(host));

            var alex = await join("Alex");
            Expect(JoinedPort(alex) == HeadlessClientManager.SlotToPort(3) && launched.SequenceEqual([3]),
                "a saved player's name takes their own seat, not the lowest free one: " + JoinAnswer(alex));
            var again = await join("Alex");
            Expect(JoinedPort(again) == HeadlessClientManager.SlotToPort(3), "…and does again on a reconnect");
        });

        await WithOlderPageLobbyAsync(token, NewRunRoster, async (join, manager, launched, show) =>
        {
            var first = await join("Alex");
            Expect(JoinedPort(first) == HeadlessClientManager.SlotToPort(2), "a new run gives a new name the lowest seat: " + JoinAnswer(first));
            Expect(manager.NetIdForClaimedName("Alex") == 1002, "the claim outlives the page that made it");

            show(SavedRunRoster);
            var saved = await join("Alex");
            Expect(JoinedPort(saved) == HeadlessClientManager.SlotToPort(3) && launched.SequenceEqual([2, 3]),
                "the saved seat wins over a claim from an earlier lobby: " + JoinAnswer(saved));
        });

        await SeatAboveTheCapIsReapedAsync(token);
        Console.WriteLine("older page saved seats: ok");
    }

    private static int? JoinedPort(JsonElement reply)
        => reply.TryGetProperty("headlessMirrorPort", out var port) && port.ValueKind == JsonValueKind.Number
            ? port.GetInt32() : null;

    private static string JoinAnswer(JsonElement reply)
        => string.Join(",", reply.EnumerateObject()
            .Where(field => field.Name is "joinRejection" or "directView" or "headlessMirrorPort")
            .Select(field => field.Name + "=" + field.Value.GetRawText()));

    // Every join is a new page of the older kind: one socket on /ws, one name, no seat id.
    private static async Task WithOlderPageLobbyAsync(CancellationToken token, RosterFacts first,
        Func<Func<string, Task<JsonElement>>, HeadlessClientManager, ConcurrentQueue<int>, Action<RosterFacts>, Task> body)
    {
        var roster = first;
        var facts = new CouchCoopGameFactsTests.FakeFacts { CapRead = () => 2, RosterRead = () => roster };
        var launched = new ConcurrentQueue<int>();
        using var manager = new HeadlessClientManager(slot =>
        {
            launched.Enqueue(slot);
            return new HostSeatExitTests.Child(slot) { ExitOnSignal = true };
        }, (_, _) => Task.FromResult(true), registerProcessExit: false, maxSeatsProbe: () => 1);

        // The page's session envelopes and its joins read the same lobby.
        await CouchCoopGameFactsTests.WithSourceAsync(facts, async () =>
        {
            using var root = new TempStaticRoot();
            var runtime = new RecordingSpirectlRuntime();
            var envelopes = new BrowserStateEnvelopeFactory(new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(
                runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime)));
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), envelopes, headlessManager: manager, isHeadlessClient: false,
                preferredPort: TestPorts.ReserveEphemeralPort(), hostBrowserAccess: new TestHostBrowserAccess());
            var address = new UriBuilder(await server.StartAsync()) { Scheme = "ws", Path = "/ws", Query = GatedQuery }.Uri;

            var joins = 0;
            async Task<JsonElement> JoinAsync(string name)
            {
                using var socket = new ClientWebSocket();
                await socket.ConnectAsync(address, token);
                _ = await ReadWsMessageAsync(socket); // the anonymous connect session
                var reply = await SendJoinAsync(socket, "saved-" + ++joins, name);
                await CloseWebSocketSilentlyAsync(socket);
                return reply;
            }

            await body(JoinAsync, manager, launched, next => roster = next);
        });
    }

    // The seat table of the older page lists the save's seats, so a stuck one above the cap is still found.
    private static async Task SeatAboveTheCapIsReapedAsync(CancellationToken token)
    {
        using var manager = new HeadlessClientManager(slot => new HostSeatExitTests.Child(slot) { ExitOnSignal = true },
            (_, _) => Task.FromResult(true), registerProcessExit: false, maxSeatsProbe: () => 1);
        var port = await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Alex", token, targetNetId: 1003, isSeatRejoin: true);
        Expect(port == HeadlessClientManager.SlotToPort(3), "the saved seat above the cap has a game");

        var now = DateTimeOffset.UnixEpoch;
        var reaped = new List<ulong>();
        var directory = new MirrorSeatDirectory(describeSeats: manager.DescribeSeats,
            reapSeat: netId => { reaped.Add(netId); manager.ReapSeat(netId); }, clock: () => now);
        string? SeatStatus() => BrowserAssignmentClassifier
            .Classify(SavedRunRoster, new BrowserSessionRegistry(), null, null, directory, maxCouchSeats: 1)
            .Players.Single(player => player.PlayerId == SavedAlex.Id).SeatStatus;

        Expect(SeatStatus() == MirrorSeatStatuses.Ready && reaped.Count == 0, "a game that has not connected yet has its grace");
        now += MirrorSeatDirectory.StuckGrace;
        var stuck = SeatStatus();
        Expect(stuck == MirrorSeatStatuses.Stuck && reaped.SequenceEqual([1003UL]),
            $"after the grace the seat is stuck and reaped (status {stuck}, {reaped.Count} reaps)");
        now += MirrorSeatDirectory.StuckGrace;
        Expect(SeatStatus() == MirrorSeatStatuses.Ready && reaped.Count == 1, "a reaped seat is free again and is not reaped twice");
    }
}
