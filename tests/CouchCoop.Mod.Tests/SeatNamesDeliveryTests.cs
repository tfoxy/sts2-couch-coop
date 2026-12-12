using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Tests;

internal static class SeatNamesDeliveryTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly string Token = new('A', 64);

    public static async Task RunAsync()
    {
        await EachSeatHasItsOwnPipe();
        await DeadPipeFailsCleanly();
        await SenderKeepsLatestQueuedRoster();
        await HeartbeatsRepairFailedDelivery();
        await OversizeKeepsTheLongestMergePrefix();
        await AllocationUpdatesTheRelayReadySeat();
        Console.WriteLine("SeatNamesDeliveryTests: ok (6 cases)");
    }

    private static async Task EachSeatHasItsOwnPipe()
    {
        var first = NewPipeName();
        var second = NewPipeName();
        var firstBodies = new ConcurrentQueue<string>();
        var secondBodies = new ConcurrentQueue<string>();
        await using var firstPipe = Listen(first, Token, body => Receive(firstBodies, body));
        await using var secondPipe = Listen(second, Token, body => Receive(secondBodies, body));
        var a = Roster("Ann");
        var b = Roster("Bea");

        Assert(await SeatBrowserPipe.PushNamesAsync(first, Token, 2, a.Body), "first seat accepts its push");
        Assert(await SeatBrowserPipe.PushNamesAsync(second, Token, 1, b.Body), "second seat accepts its push");
        Assert(!await SeatBrowserPipe.PushNamesAsync(second, new string('B', 64), 2, a.Body), "wrong token is refused");
        Assert(!await SeatBrowserPipe.PushNamesAsync(first, Token, 1, b.Body), "a late older frame is refused");
        Assert(firstBodies.SequenceEqual(["Ann"]) && secondBodies.SequenceEqual(["Bea"]),
            "a push only reaches the seat owning its pipe");
    }

    private static async Task DeadPipeFailsCleanly()
    {
        var endpoint = NewPipeName();
        await Listen(endpoint, Token, _ => true).DisposeAsync();
        Assert(!await SeatBrowserPipe.PushNamesAsync(endpoint, Token, 1, Roster("Ann").Body),
            "a closed pipe returns a failed delivery");
    }

    private static async Task SenderKeepsLatestQueuedRoster()
    {
        var endpoint = NewPipeName();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var bodies = new ConcurrentQueue<string>();
        await using var pipe = Listen(endpoint, Token, body =>
        {
            if (bodies.IsEmpty)
            {
                entered.TrySetResult();
                if (!release.Wait(Deadline)) return false;
            }
            return Receive(bodies, body);
        });
        var publisher = new SeatNamesPublisher();
        publisher.Register(2, 1, endpoint, Token);
        publisher.Publish(Roster("first"));

        var work = publisher.Observe(Snapshot(Status(1)));
        try
        {
            await entered.Task.WaitAsync(Deadline);
            publisher.Publish(Roster("second"));
            publisher.Publish(Roster("latest"));
            Assert(publisher.Observe(Snapshot(Status(2))) is null,
                "a stale heartbeat does not enqueue an extra push while one is in flight");
        }
        finally { release.Set(); }
        await work!.WaitAsync(Deadline);
        Assert(bodies.SequenceEqual(["first", "latest"]), "the two pushes arrive serially and the newest wins");
    }

    private static async Task HeartbeatsRepairFailedDelivery()
    {
        var endpoint = NewPipeName();
        var logs = new ConcurrentQueue<string>();
        var attempts = 0;
        await using var pipe = Listen(endpoint, Token, _ => Interlocked.Increment(ref attempts) >= 3);
        var publisher = new SeatNamesPublisher(logs.Enqueue);
        var control = new HeadlessConnectionControl();
        publisher.Register(2, 1, endpoint, Token);
        control.Register(2, 1, Guid.NewGuid(), Token);
        Task? work = null;
        control.StatusChanged += snapshot => work = publisher.Observe(snapshot);
        var roster = Roster("tess");
        publisher.Publish(roster);

        Task? Report(HeadlessConnectionStatus status)
        {
            Assert(control.Observe(Token, 1, status).Accepted, "the status is authenticated and observed");
            return work;
        }

        await Report(Status(1))!.WaitAsync(Deadline);
        Assert(attempts == 1, "the first relay-ready status sends the initial roster");
        await Report(Status(2) with { NativePhase = "Connecting" })!.WaitAsync(Deadline);
        await Report(Status(3) with { NativePhase = "Connecting" })!.WaitAsync(Deadline);
        Assert(attempts == 3 && logs.Count == 1, "stale heartbeats retry the unchanged roster and log failure once");
        Assert(Report(Status(4) with { NamesHash = roster.Hash }) is null, "an applied roster needs no retry");

        Assert(Report(Status(5) with { NamesUnavailable = true }) is null, "unavailable names stop heartbeat retries");
        publisher.Publish(Roster("updated"));
        Assert(Report(Status(6)) is null && attempts == 3, "unavailability lasts for the seat generation");
    }

    private static async Task OversizeKeepsTheLongestMergePrefix()
    {
        var history = Enumerable.Range(3000, 3000).ToDictionary(id => (ulong)id, _ => "past player 😺");
        var merged = HeadlessClientManager.BuildMultiplayerNameEntries(
            1003, "joiner", [(1002UL, "claim")], new Dictionary<ulong, string> { [1] = "host" }, history);
        var roster = SeatNamesRoster.Create(merged);
        Assert(roster.Truncated && roster.Body.Length <= SeatBrowserPipe.MaxNamesBytes, "the wire roster is bounded");
        var kept = JsonSerializer.Deserialize<HeadlessClientManager.MultiplayerNameEntry[]>(roster.Body)!;
        Assert(kept.Take(3).Select(entry => entry.name).SequenceEqual(["joiner", "claim", "host"]),
            "the active names survive ahead of history");
        Assert(roster.Body.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(merged.Take(kept.Length)))
            && JsonSerializer.SerializeToUtf8Bytes(merged.Take(kept.Length + 1)).Length > SeatBrowserPipe.MaxNamesBytes,
            "every retained row is in merge order and the first omitted row cannot fit");

        var endpoint = NewPipeName();
        var logs = new ConcurrentQueue<string>();
        var attempts = 0;
        await using var pipe = Listen(endpoint, Token, body =>
        {
            Interlocked.Increment(ref attempts);
            return body.Span.SequenceEqual(roster.Body);
        });
        var publisher = new SeatNamesPublisher(logs.Enqueue);
        publisher.Register(2, 1, endpoint, Token);
        publisher.Publish(roster);
        await publisher.Observe(Snapshot(Status(1)))!.WaitAsync(Deadline);
        await publisher.Observe(Snapshot(Status(2)))!.WaitAsync(Deadline);
        Assert(attempts == 2 && logs.Count == 1 && logs.Single().Contains("cut to fit"),
            "each delivery uses the bounded prefix and the truncation is logged once per seat");
    }

    private static async Task AllocationUpdatesTheRelayReadySeat()
    {
        var rosterListeners = CouchCoopRosterSignals.ListenerCount;
        using var stop = new CancellationTokenSource(Deadline);
        var firstId = HeadlessConnectionLifecycleTests.BeginAttempt();
        var secondId = HeadlessConnectionLifecycleTests.BeginAttempt();
        var launched = Channel.CreateUnbounded<int>();
        var received = Channel.CreateUnbounded<List<HeadlessClientManager.MultiplayerNameEntry>>();
        var manager = new HeadlessClientManager(slot =>
        {
            launched.Writer.TryWrite(slot);
            return new HeadlessConnectionLifecycleTests.FakeProcess(800 + slot);
        }, readinessProbe: null, sharedRelay: true, registerProcessExit: false);
        manager.ConfigureConnectionMonitoring(_ => false, () => 12345);

        // Keep both joins pending so cleanup can await their readiness observers.
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RosterRead = () => PlayerNameRosterTests.Lobby(),
        };
        try
        {
            await CouchCoopGameFactsTests.WithSourceAsync(facts, async () =>
            {
                var joins = new List<Task<int?>>();
                try
                {
                    var firstJoin = manager.EnsureHeadlessAsync(firstId, "Ann", stop.Token);
                    joins.Add(firstJoin);
                    var firstSlot = await launched.Reader.ReadAsync(stop.Token);
                    var firstPort = HeadlessClientManager.SlotToPort(firstSlot);
                    var route = manager.SharedMirrorPathForPort(firstPort)?.Split('=').Last() ?? "";
                    Assert(manager.TryResolveSeatRelay(route, out var endpoint, out var token), "the manager owns the first relay");
                    var control = HeadlessConnectionControl.Shared.Snapshot().Single(entry => entry.SourceSessionId == firstId);
                    await using var pipe = Listen(endpoint, token, body => received.Writer.TryWrite(
                        JsonSerializer.Deserialize<List<HeadlessClientManager.MultiplayerNameEntry>>(body.Span)!));
                    var relayReady = Status(1) with { NativePhase = "Connecting" };
                    Assert(HeadlessConnectionControl.Shared.Observe(token, control.Generation, relayReady).Accepted,
                        "the ready report for the first seat is accepted");
                    var initial = await received.Reader.ReadAsync(stop.Token);
                    Assert(initial.Select(entry => entry.name).SequenceEqual(["Ann"]), "the seat gets its initial roster");
                    Assert(!firstJoin.IsCompleted, "name delivery starts before the seat joins the lobby");

                    joins.Add(manager.EnsureHeadlessAsync(secondId, "Bea", stop.Token));
                    var secondSlot = await launched.Reader.ReadAsync(stop.Token);
                    var updated = await received.Reader.ReadAsync(stop.Token);
                    Assert(updated.Select(entry => (entry.net_id, entry.name)).SequenceEqual(
                        [(HeadlessClientManager.SlotToNetId(secondSlot), "Bea"),
                            (HeadlessClientManager.SlotToNetId(firstSlot), "Ann")]),
                        "the first seat learns the second seat's name from allocation before the second reports readiness");

                    manager.PublishRosterNames([(1, "Host")]);
                    var published = await received.Reader.ReadAsync(stop.Token);
                    Assert(published.Any(entry => entry.net_id == 1 && entry.name == "Host"),
                        "a published name follows the same merge and delivery path");
                }
                finally
                {
                    stop.Cancel();
                    try { await Task.WhenAll(joins); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
            });
        }
        finally
        {
            manager.Dispose();
            HeadlessConnectionLifecycleTests.CleanupControl(firstId);
            HeadlessConnectionLifecycleTests.CleanupControl(secondId);
            ConnectionRegistry.Shared.Clear();
        }
        Assert(CouchCoopRosterSignals.ListenerCount == rosterListeners,
            "the allocation test releases all roster listeners");
    }

    private static bool Receive(ConcurrentQueue<string> names, ReadOnlyMemory<byte> body)
    {
        var entries = JsonSerializer.Deserialize<HeadlessClientManager.MultiplayerNameEntry[]>(body.Span)!;
        names.Enqueue(entries.Single().name);
        return true;
    }

    private static SeatBrowserPipe Listen(string endpoint, string token, Func<ReadOnlyMemory<byte>, bool> receive)
        => SeatBrowserPipe.Start(endpoint, token,
            (_, _, _, _) => throw new InvalidOperationException("names reached the browser handler"), receive);

    private static string NewPipeName() => SeatBrowserPipe.EndpointFor("CCSeat" + Guid.NewGuid().ToString("N"));

    private static SeatNamesRoster Roster(string name)
        => SeatNamesRoster.Create([new() { net_id = 1002, name = name }]);

    private static HeadlessConnectionStatus Status(int sequence)
        => new(sequence, "starting", null, null, 0, CloudSaveIsolated: true, RelayReady: true);

    private static HeadlessConnectionControlSnapshot Snapshot(HeadlessConnectionStatus status)
        => new(2, 1, Guid.Empty, status, null, null, false);

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("SeatNamesDeliveryTests: " + message);
    }
}
