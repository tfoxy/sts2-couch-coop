using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;

// Unit checks for the per-connection input coalescer: consecutive hovers collapse to the latest, but discrete
// events (press/release/click/key) are never dropped and keep their order relative to hovers — the logic that
// stops a continuous cursor/drag stream from backing up the game-thread injection and delaying the next click.
internal static class InputCoalescerTests
{
    public static void Run()
    {
        ConsecutiveHoversCoalesceToLatest();
        AckedHoverSurvivesLaterHovers();
        AckedHoverReplacesUnmarkedTail();
        DiscreteEventBreaksCoalescing();
        DragSequenceKeepsPressAndRelease();
        NonHoverNeverDrops();
        EmptyTakeIsNull();
        GenerationsAndWatchEpochsNeverCoalesce();
        foreach (var sample in new[] { Hover(1), Wheel("wheel-down") })
        {
            var epochs = new InputCoalescer();
            epochs.Enqueue(sample with { PresentationEpoch = 1 });
            Assert(!epochs.WouldCoalesce(sample with { PresentationEpoch = 2 }), "presentation epochs cannot merge");
            epochs.Enqueue(sample with { PresentationEpoch = 2 });
            Assert(epochs.Count == 2, "displayed epochs stay distinct");
            var revisions = new InputCoalescer();
            revisions.Enqueue(sample with { PresentationEpoch = 1, PresentationRevision = 1 });
            Assert(!revisions.WouldCoalesce(sample with { PresentationEpoch = 1, PresentationRevision = 2 }),
                "different revisions of the same epoch cannot merge");
            revisions.Enqueue(sample with { PresentationEpoch = 1, PresentationRevision = 2 });
            Assert(revisions.Count == 2, "old input cannot be merged into the current revision");
        }
        // Coalesced wheel runs.
        AdjacentSameDirectionWheelTicksMerge();
        AckedWheelTickKeepsItsRequestId();
        OppositeWheelDirectionsNeverMerge();
        AnythingBetweenTicksBreaksTheRun();
        WheelPressReleaseEdgesNeverMerge();
        WheelRunStopsAtTheHostClamp();
    }

    private static void GenerationsAndWatchEpochsNeverCoalesce()
    {
        foreach (var sample in new[] { Hover(1), Wheel("wheel-down") })
        {
            var queue = new InputCoalescer();
            queue.Enqueue(sample with { AccessGeneration = 1, WatchEpoch = 1 });
            Assert(!queue.WouldCoalesce(sample with { AccessGeneration = 1, WatchEpoch = 2 }), "watch epochs cannot merge");
            queue.Enqueue(sample with { AccessGeneration = 1, WatchEpoch = 2 });
            Assert(!queue.WouldCoalesce(sample with { AccessGeneration = 2, WatchEpoch = 2 }), "access generations cannot merge");
            queue.Enqueue(sample with { AccessGeneration = 2, WatchEpoch = 2 });
            Assert(!queue.WouldCoalesce(sample with { AccessGeneration = 2, WatchEpoch = 2, InputGeneration = 1 }),
                "input generations cannot merge even when access and watch are unchanged");
            queue.Enqueue(sample with { AccessGeneration = 2, WatchEpoch = 2, InputGeneration = 1 });
            Assert(queue.Count == 4, "each input lifetime remains distinct");
        }
        var forged = System.Text.Json.JsonSerializer.Deserialize<BrowserInputRequestEnvelope>(
            "{\"type\":\"input\",\"requestId\":\"forge\",\"kind\":\"hover\",\"accessGeneration\":17,\"watchEpoch\":19,\"inputGeneration\":23}",
            CouchCoop.Mod.Protocol.BrowserJson.Options)!;
        Assert(forged.AccessGeneration == 0 && forged.WatchEpoch == 0 && forged.InputGeneration == 0,
            "wire cannot stamp server-only input lifetime");
    }

    private static BrowserInputRequestEnvelope Wheel(string button, int? count = null, bool? pressed = null) =>
        new("input", "r", BrowserInputKinds.Click, Button: button, Pressed: pressed, Count: count);

    private static BrowserInputRequestEnvelope Hover(double x) =>
        new("input", "r", BrowserInputKinds.Hover, CoordX: x, CoordY: 0);

    private static BrowserInputRequestEnvelope Click(bool? pressed) =>
        new("input", "r", BrowserInputKinds.Click, Button: "left", Pressed: pressed);

    private static void ConsecutiveHoversCoalesceToLatest()
    {
        var c = new InputCoalescer();
        c.Enqueue(Hover(1));
        c.Enqueue(Hover(2));
        c.Enqueue(Hover(3));
        var first = c.Take();
        Assert(first is { Kind: BrowserInputKinds.Hover, CoordX: 3 }, "three consecutive hovers coalesce to the latest position");
        Assert(c.Take() is null, "no other inputs remain after coalescing");
    }

    private static void AckedHoverSurvivesLaterHovers()
    {
        var c = new InputCoalescer();
        c.Enqueue(Hover(1) with { Ack = true });
        Assert(!c.WouldCoalesce(Hover(2)) && c.Enqueue(Hover(2)), "an unmarked hover appends after a marked one");
        Assert(c.WouldCoalesce(Hover(3)) && !c.Enqueue(Hover(3)), "later hovers still coalesce into the unmarked tail");
        Assert(c.Take() is { CoordX: 1, Ack: true }, "the marked position survives");
        Assert(c.Take() is { CoordX: 3, Ack: null } && c.Take() is null, "only the latest unmarked position follows");
    }

    private static void AckedHoverReplacesUnmarkedTail()
    {
        var c = new InputCoalescer();
        var acked = Hover(2) with { Ack = true };
        c.Enqueue(Hover(1) with { Ack = false });
        Assert(c.WouldCoalesce(acked) && !c.Enqueue(acked), "a marked hover can replace an unmarked tail");
        Assert(c.Take() == acked && c.Take() is null, "the marked hover is the only input left");
    }

    private static void DiscreteEventBreaksCoalescing()
    {
        var c = new InputCoalescer();
        c.Enqueue(Hover(1));
        c.Enqueue(Click(true));
        c.Enqueue(Hover(2));
        Assert(c.Take() is { Kind: BrowserInputKinds.Hover, CoordX: 1 }, "hover before a click is preserved");
        Assert(c.Take() is { Kind: BrowserInputKinds.Click }, "click is preserved in order");
        Assert(c.Take() is { Kind: BrowserInputKinds.Hover, CoordX: 2 }, "hover after a click does not coalesce into the earlier one");
        Assert(c.Take() is null, "queue drained");
    }

    private static void DragSequenceKeepsPressAndRelease()
    {
        var c = new InputCoalescer();
        c.Enqueue(Click(true));   // press
        c.Enqueue(Hover(1));      // drag-motion
        c.Enqueue(Hover(2));      // drag-motion (coalesces with the previous)
        c.Enqueue(Click(false));  // release
        Assert(c.Take() is { Kind: BrowserInputKinds.Click, Pressed: true }, "press first");
        Assert(c.Take() is { Kind: BrowserInputKinds.Hover, CoordX: 2 }, "drag motion coalesced to the latest point");
        Assert(c.Take() is { Kind: BrowserInputKinds.Click, Pressed: false }, "release after the latest drag point");
        Assert(c.Take() is null, "drag gesture fully drained");
    }

    private static void NonHoverNeverDrops()
    {
        var c = new InputCoalescer();
        c.Enqueue(Click(true));
        c.Enqueue(Click(false));
        c.Enqueue(Click(null));
        Assert(c.Take() is { Pressed: true }, "first click kept");
        Assert(c.Take() is { Pressed: false }, "second click kept");
        Assert(c.Take() is { Pressed: null }, "third click kept");
    }

    private static void EmptyTakeIsNull()
    {
        var c = new InputCoalescer();
        Assert(!c.HasPending, "empty has nothing pending");
        Assert(c.Take() is null, "take on empty is null");
    }

    // A wheel notch is a QUANTITY: N adjacent same-direction ticks are one tick repeated N times, and the host
    // injects strictly one queued message per game-thread turn — so a fast scroll used to arrive as a trickle.
    private static void AdjacentSameDirectionWheelTicksMerge()
    {
        var c = new InputCoalescer();
        c.Enqueue(Wheel("wheel-down"));
        c.Enqueue(Wheel("wheel-down"));
        c.Enqueue(Wheel("wheel-down", count: 3));
        Assert(c.Take() is { Kind: BrowserInputKinds.Click, Button: "wheel-down", Count: 5 }, "five notches merge into one message");
        Assert(c.Take() is null, "the run left nothing behind");
    }

    private static void OppositeWheelDirectionsNeverMerge()
    {
        var c = new InputCoalescer();
        c.Enqueue(Wheel("wheel-down"));
        c.Enqueue(Wheel("wheel-up"));
        Assert(c.Take() is { Button: "wheel-down", Count: null }, "the down tick stays its own message");
        Assert(c.Take() is { Button: "wheel-up", Count: null }, "the up tick stays its own message");
    }

    private static void AckedWheelTickKeepsItsRequestId()
    {
        var c = new InputCoalescer();
        var acked = Wheel("wheel-down") with { RequestId = "ack", Ack = true };
        c.Enqueue(acked);
        var next = Wheel("wheel-down");
        Assert(!c.WouldCoalesce(next) && c.Enqueue(next), "wheel coalescing also preserves marked inputs");
        Assert(c.Take() == acked && c.Take() == next, "each wheel tick keeps its request id");
    }

    // ADJACENCY is the safety argument: anything else in the stream appends its own node, so a run can only form
    // out of ticks with nothing between them — which means the cursor provably did not move between them.
    private static void AnythingBetweenTicksBreaksTheRun()
    {
        var c = new InputCoalescer();
        c.Enqueue(Wheel("wheel-down"));
        c.Enqueue(Hover(7));
        c.Enqueue(Wheel("wheel-down"));
        Assert(c.Take() is { Button: "wheel-down", Count: null }, "first tick alone");
        Assert(c.Take() is { Kind: BrowserInputKinds.Hover, CoordX: 7 }, "the hover keeps its place");
        Assert(c.Take() is { Button: "wheel-down", Count: null }, "the tick after the hover is its own message");
    }

    private static void WheelPressReleaseEdgesNeverMerge()
    {
        var c = new InputCoalescer();
        c.Enqueue(Wheel("wheel-down", pressed: true));
        c.Enqueue(Wheel("wheel-down", pressed: true));
        Assert(c.Take() is { Pressed: true, Count: null }, "a wheel PRESS edge is not a quantity");
        Assert(c.Take() is { Pressed: true, Count: null }, "…and neither is the next one");
    }

    private static void WheelRunStopsAtTheHostClamp()
    {
        var c = new InputCoalescer();
        c.Enqueue(Wheel("wheel-down", count: InputCoalescer.MaxWheelCount));
        c.Enqueue(Wheel("wheel-down"));
        Assert(c.Take() is { Count: InputCoalescer.MaxWheelCount }, "a full run is not grown past the host clamp");
        Assert(c.Take() is { Count: null }, "the overflow tick starts a new run rather than being dropped");
    }

    private static void Assert(bool condition, string label)
    {
        if (!condition)
        {
            throw new Exception($"InputCoalescerTests failed: {label}.");
        }
    }
}
