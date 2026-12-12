using CouchCoop.MirrorProtocol.Envelopes;
using CouchCoop.Mod.Diagnostics;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Embedding;

namespace CouchCoop.Mod.Tests;

internal static class SeatLatProbeTests
{
    internal static async Task RunAsync()
    {
#if COUCHCOOP_DEV_PATHS
        await DisabledAsync();
        await StampsQueuedInputAsync();
#else
        await Task.CompletedTask;
        Assert(!SeatLatProbe.Enabled && SeatLatProbe.Current is null, "release has no seat probe");
#endif
        Assert(BrowserJson.Serialize(new BrowserPongEnvelope("pong", 1)) == """{"type":"pong","t0":1}""",
            "off pong keeps the original wire bytes");
        Assert(BrowserJson.Serialize(new BrowserPongEnvelope("pong", 1, true, 42))
            == """{"type":"pong","t0":1,"mainThread":true,"seatMonoUs":42}""", "on pong includes the seat clock");
        Console.WriteLine("seat latency probe: 3 cases passed");
    }

#if COUCHCOOP_DEV_PATHS
    private static async Task DisabledAsync()
    {
        var rows = new List<SeatLatRow>();
        var attached = false;
        Func<SeatLatProbe> attach = () =>
        {
            attached = true;
            return new SeatLatProbe(rows.Add, () => 7, () => 20);
        };
        _ = SeatLatProbe.CreateIfEnabled(false, attach);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var probe = SeatLatProbe.CreateIfEnabled(false, attach);
        Assert(GC.GetAllocatedBytesForCurrentThread() == before, "off allocates no probe state");
        Assert(probe is null && !attached, "off never attaches the probe");

        var queue = new BoundedInputQueue();
        await queue.EnqueueAsync(Input("input:1"), CancellationToken.None, probe);
        var action = new SyntheticInput(_ => { });
        new BrowserInputExecutor(action, () => throw new InvalidOperationException(), _ => false)
            .Execute(queue.Take()!, probe);
        Assert(rows.Count == 0 && action.Calls == 1, "off records no rows and still replays input");
    }

    private static async Task StampsQueuedInputAsync()
    {
        var rows = new List<SeatLatRow>();
        var probe = SeatLatProbe.CreateIfEnabled(true, () => new SeatLatProbe(rows.Add, () => 7, () => 20))!;
        probe.Calibrate();
        probe.ProcessFrame();

        var queue = new BoundedInputQueue(2);
        foreach (var input in new[] { Input("input:1"), Input("input:2"), Input("input:3", "click") })
        {
            probe.Received(input.RequestId, SeatLatProbe.MonoUs());
            await queue.EnqueueAsync(input, CancellationToken.None, probe);
        }

        var actions = new SyntheticInput(request =>
        {
            probe.GodotInput("InputEventKey", 21, 7, 0, true);
            probe.GodotInput("InputEventMouseMotion", 22, 7, 0, false);
            probe.GodotInput("InputEventMouseMotion", 23, 7, 0, false);
            if (request.Kind != SemanticActionKind.MouseClick) return;
            probe.GodotInput("InputEventMouseButton", 24, 7, 2, true);
            probe.GodotInput("InputEventMouseButton", 25, 7, 1, true);
            probe.GodotInput("InputEventMouseButton", 26, 7, 1, false);
        });
        var executor = new BrowserInputExecutor(actions, () => throw new InvalidOperationException(), _ => false);
        while (queue.Take() is { } input)
        {
            probe.DrainStart(input.RequestId);
            executor.Execute(input, probe);
        }
        probe.GodotInput("InputEventMouseMotion", 27, 7, 0, false);

        Assert(rows[0] is { Stage: "calibration", GodotTicksUs: 20, StopwatchUs: > 0 }, "paired start clocks");
        Assert(rows[1] is { Stage: "process_frame", Frame: 7 }, "process signal frame");
        var absorbed = rows.Where(row => row.Id == "input:1").ToArray();
        Assert(absorbed.Select(row => row.Stage).SequenceEqual(["ws_recv", "enqueued", "coalesced_into"])
            && absorbed[^1].CoalescedInto == "input:2", "coalesced hover points to the surviving id");
        var hover = rows.Where(row => row.Id == "input:2").ToArray();
        Assert(hover.Select(row => row.Stage).SequenceEqual(
            ["ws_recv", "enqueued", "drain_start", "main_start", "godot_input", "exec_done"]), "surviving hover stages");
        Assert(hover[4] is { GodotTicksUs: 22, Frame: 7, EventType: "InputEventMouseMotion" }, "matched hover delivery");
        var click = rows.Where(row => row.Id == "input:3").ToArray();
        Assert(click.Select(row => row.Stage).SequenceEqual(
            ["ws_recv", "enqueued", "drain_start", "main_start", "godot_input", "godot_input", "godot_input", "exec_done"]),
            "click delivery order");
        Assert(click[3].Frame == 7 && click[7].Frame == 7 && click[5] is { Pressed: true, Button: 1, GodotTicksUs: 25 }
            && click[6] is { Pressed: false, Button: 1, GodotTicksUs: 26 }, "click edges and process frames");
        Assert(actions.Calls == 2, "only surviving input executes");
    }

    private static BrowserInputRequestEnvelope Input(string id, string kind = "hover")
        => new("input", id, kind, CoordX: 12, CoordY: 24);

#endif

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"Seat latency probe: {message}");
    }

#if COUCHCOOP_DEV_PATHS
    private sealed class SyntheticInput(Action<EmbeddableActionRequest> replay) : ISemanticActionSource
    {
        internal int Calls { get; private set; }

        public EmbeddableActionResult ExecuteAction(EmbeddableActionRequest request)
        {
            Calls++;
            replay(request);
            return new(true, null, null);
        }
    }
#endif
}
