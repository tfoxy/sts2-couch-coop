#if COUCHCOOP_DEV_PATHS
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using Godot;
using Environment = System.Environment;
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Embedding;

namespace CouchCoop.Mod.Diagnostics;

internal sealed record SeatLatRow(
    string Stage, long StopwatchUs, string? Id = null, long? Frame = null, long? GodotTicksUs = null,
    string? CoalescedInto = null, string? EventType = null, bool? Pressed = null, long? Button = null);

internal sealed class SeatLatProbe(Action<SeatLatRow> write, Func<long> frame, Func<long> godotTicksUs)
{
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("COUCHCOOP_LAT_PROBE") == "1";
    private static volatile SeatLatProbe? _current;
    internal static SeatLatProbe? Current => _current;

    private const long CalibrationIntervalUs = 2_000_000;
    private long _lastCalibrationUs;
    private Delivery? _delivery;

    internal static long MonoUs() => (long)(Stopwatch.GetTimestamp() * (1_000_000d / Stopwatch.Frequency));

    internal static SeatLatProbe? CreateIfEnabled(bool enabled, Func<SeatLatProbe> attach) => enabled ? attach() : null;

    internal static void Install()
    {
        if (Current is not null) return;
        _current = CreateIfEnabled(Enabled, Attach);
    }

    private static SeatLatProbe Attach()
    {
        if (Engine.GetMainLoop() is not SceneTree tree)
            throw new InvalidOperationException("SceneTree is unavailable.");

        var slot = CouchCoopMod.IsHeadlessClient
            && int.TryParse(Environment.GetEnvironmentVariable("COUCHCOOP_HEADLESS_SLOT"), out var number)
            ? number.ToString(CultureInfo.InvariantCulture) : "host";
        var path = CouchCoopUserFile.TryResolve($"lat-probe/{slot}-{Environment.ProcessId}.jsonl")
            ?? throw new InvalidOperationException("Godot user directory is unavailable.");
        const string source = """
            extends Node
            signal stamped(event_type: String, ticks: int, frame: int, button: int, pressed: bool)
            func _input(event: InputEvent) -> void:
                if event.device != 0:
                    return
                var ticks := Time.get_ticks_usec()
                var frame := Engine.get_process_frames()
                var button := 0
                if event is InputEventMouseButton:
                    button = event.button_index
                stamped.emit(event.get_class(), ticks, frame, button, event.is_pressed())
            """;
        using var script = new GDScript { SourceCode = source };
        if (script.Reload() != Error.Ok || !script.CanInstantiate())
            throw new InvalidOperationException("The latency probe input script could not be loaded.");
        var node = new Node { Name = "CouchCoopLatencyProbe", ProcessMode = Node.ProcessModeEnum.Always };
        node.SetScript(script);

        var recorder = new JsonlWriter(path);
        var probe = new SeatLatProbe(recorder.Record, () => (long)Engine.GetProcessFrames(), () => (long)Time.GetTicksUsec());
        if (node.Connect("stamped", Callable.From<string, long, long, long, bool>(probe.GodotInput)) != Error.Ok)
        {
            node.Free();
            throw new InvalidOperationException("The latency probe input signal could not be connected.");
        }
        // Run ahead of ordinary root children in Godot's reverse input traversal.
        tree.Root.AddChild(node, @internal: Node.InternalMode.Back);
        tree.ProcessFrame += probe.ProcessFrame;
        recorder.Start();
        probe.Calibrate();
        CouchCoopLog.Info($"latency probe: {path}");
        return probe;
    }

    internal void Received(string? id, long receivedUs)
    {
        if (!string.IsNullOrEmpty(id)) write(new("ws_recv", receivedUs, id));
    }

    internal void Enqueued(BrowserInputRequestEnvelope input, BrowserInputRequestEnvelope? replaced = null)
    {
        var now = MonoUs();
        if (input.RequestId is { Length: > 0 } id) write(new("enqueued", now, id));
        if (replaced?.RequestId is { Length: > 0 } absorbed)
            write(new("coalesced_into", now, absorbed, CoalescedInto: input.RequestId));
    }

    internal void DrainStart(string? id)
    {
        if (!string.IsNullOrEmpty(id)) write(new("drain_start", MonoUs(), id));
    }

    internal void MainStart(string id) => write(new("main_start", MonoUs(), id, frame()));

    internal void ExecDone(string id) => write(new("exec_done", MonoUs(), id, frame()));

    internal void BeginDelivery(EmbeddableActionRequest request)
    {
        _delivery = new Delivery(request);
    }

    internal void EndDelivery() => _delivery = null;

    internal void GodotInput(string eventType, long ticks, long processFrame, long button, bool pressed)
    {
        if (_delivery is { } delivery && delivery.Matches(eventType, button, pressed))
            write(new("godot_input", MonoUs(), delivery.Id, processFrame, ticks, EventType: eventType,
                Pressed: eventType == "InputEventMouseMotion" ? null : pressed, Button: button == 0 ? null : button));
    }

    internal void ProcessFrame()
    {
        var now = MonoUs();
        if (now - _lastCalibrationUs >= CalibrationIntervalUs) Calibrate();
        write(new("process_frame", now, Frame: frame()));
    }

    internal void Calibrate()
    {
        var before = MonoUs();
        var ticks = godotTicksUs();
        var after = MonoUs();
        _lastCalibrationUs = before + (after - before) / 2;
        write(new("calibration", _lastCalibrationUs, GodotTicksUs: ticks));
    }

    // The existing action flush drains delivery before ExecuteAction returns. Limit matches to the
    // injected event types and edges in that call, so emulation and activity outside it stay unlabelled.
    private sealed class Delivery(EmbeddableActionRequest request)
    {
        internal string Id => request.RequestId;

        private bool _motionSeen;
        private int _edges;
        private readonly MouseButton _button = request.MouseButton switch
        {
            RawMouseButtonKind.Right => MouseButton.Right,
            RawMouseButtonKind.Middle => MouseButton.Middle,
            RawMouseButtonKind.WheelUp => MouseButton.WheelUp,
            RawMouseButtonKind.WheelDown => MouseButton.WheelDown,
            _ => MouseButton.Left
        };
        private readonly int _clickCount = request.Values?.TryGetValue("count", out var count) == true
            && int.TryParse(count, out var n) ? Math.Clamp(n, 1, InputCoalescer.MaxWheelCount) : 1;

        internal bool Matches(string type, long button, bool pressed)
        {
            if (type == "InputEventMouseMotion" && request.Kind is SemanticActionKind.HoverElement or SemanticActionKind.MouseClick)
            {
                if (_motionSeen || _edges != 0) return false;
                return _motionSeen = true;
            }

            var matchesKind = request.Kind switch
            {
                SemanticActionKind.MouseClick => type == "InputEventMouseButton" && button == (long)_button,
                SemanticActionKind.KeyInput => type == "InputEventKey",
                SemanticActionKind.ControllerInput => type == "InputEventAction",
                _ => false
            };
            if (!matchesKind) return false;
            var edge = request.Kind == SemanticActionKind.MouseClick ? request.MousePressed : request.KeyPressed;
            var limit = edge.HasValue ? 1 : _clickCount * 2;
            if (_edges >= limit || pressed != (edge ?? (_edges % 2 == 0))) return false;
            _edges++;
            return true;
        }
    }

    private sealed class JsonlWriter(string path)
    {
        private const int Capacity = 8192;
        private readonly Channel<SeatLatRow> _rows = Channel.CreateUnbounded<SeatLatRow>(new() { SingleReader = true });
        private int _queued;
        private int _dropped;

        internal void Start()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => _rows.Writer.TryComplete();
            _ = Task.Run(WriteAsync);
        }

        internal void Record(SeatLatRow row)
        {
            if (Interlocked.Increment(ref _queued) <= Capacity && _rows.Writer.TryWrite(row)) return;
            Interlocked.Decrement(ref _queued);
            Interlocked.Increment(ref _dropped);
        }

        private async Task WriteAsync()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using var output = new StreamWriter(new FileStream(
                    path, FileMode.Create, System.IO.FileAccess.Write, FileShare.Read, 4096, FileOptions.Asynchronous));
                while (await _rows.Reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    for (var i = 0; i < 256 && _rows.Reader.TryRead(out var row); i++)
                    {
                        Interlocked.Decrement(ref _queued);
                        await output.WriteLineAsync(BrowserJson.Serialize(row)).ConfigureAwait(false);
                    }
                    var dropped = Interlocked.Exchange(ref _dropped, 0);
                    if (dropped > 0)
                        await output.WriteLineAsync(BrowserJson.Serialize(new { Stage = "dropped", Count = dropped })).ConfigureAwait(false);
                    await output.FlushAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _rows.Writer.TryComplete();
                CouchCoopLog.Warn($"latency probe could not write {path}: {ex.Message}");
            }
        }
    }
}
#else
using CouchCoop.Mod.Protocol;
using Spirectl.Sts2.Embedding;

namespace CouchCoop.Mod.Diagnostics;

internal sealed class SeatLatProbe
{
    private SeatLatProbe() { }

    internal static bool Enabled => false;
    internal static SeatLatProbe? Current => null;
    internal static long MonoUs() => 0;
    internal void Received(string? id, long receivedUs) { }
    internal void Enqueued(BrowserInputRequestEnvelope input, BrowserInputRequestEnvelope? replaced = null) { }
    internal void DrainStart(string? id) { }
    internal void MainStart(string id) { }
    internal void ExecDone(string id) { }
    internal void BeginDelivery(EmbeddableActionRequest request) { }
    internal void EndDelivery() { }
}
#endif
