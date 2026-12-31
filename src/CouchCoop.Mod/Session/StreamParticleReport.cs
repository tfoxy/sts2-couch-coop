using System.Runtime.CompilerServices;
using CouchCoop.Mod.Runtime;
using Godot;
using MegaCrit.Sts2.Core.Runs;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Writes one line about the scene's particles a few seconds after a capture arms and after each room entered while
/// it stays armed. Viewers have been seen without any particles; the line separates a seat that does not simulate
/// them from a capture that does not carry them. Nothing is subscribed, timed or walked while disarmed.
/// </summary>
internal static class StreamParticleReport
{
    // Long enough for a room's intro and for materials that resolve at a frame boundary.
    internal const double SettleSeconds = 5;
    private const int MaxNames = 3;

    private static readonly StreamReportSchedule Schedule = new(ScheduleInEngine, SubscribeRooms, Report);

    internal static void SetArmed(bool armed) => Schedule.SetArmed(armed);

    internal readonly record struct Emitter(string Name, bool Emitting, bool Visible, bool CanProcess, bool Faded);

    internal readonly record struct Facts(bool Paused, int MaxFps, long Frames, bool PreDraw, string? Room,
        long? MaterialsRefused, long? ShadersRefused);

    internal static string Format(string trigger, Facts facts, IReadOnlyList<Emitter> emitters)
    {
        var shown = emitters.Where(e => e is { Emitting: true, Visible: true }).ToArray();
        var stopped = shown.Where(e => !e.CanProcess).ToArray();
        var line = $"[stream-particles] check after {trigger}: emitters={emitters.Count} drawn={shown.Length} "
            + $"processing={shown.Length - stopped.Length} faded={shown.Count(e => e.Faded)} "
            + $"paused={(facts.Paused ? "yes" : "no")} max-fps={facts.MaxFps} frames={facts.Frames} "
            + $"pre-draw={(facts.PreDraw ? "yes" : "no")} materials-refused={Count(facts.MaterialsRefused)} "
            + $"shaders-refused={Count(facts.ShadersRefused)} room={facts.Room ?? "none"}";
        return stopped.Length == 0 ? line
            : $"{line} stopped={string.Join(',', stopped.Take(MaxNames).Select(e => e.Name))}";
    }

    private static string Count(long? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";

    private static IDisposable? ScheduleInEngine(Action report)
        => CouchCoopMod.EngineAvailable ? DelayInEngine(report) : null;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IDisposable? DelayInEngine(Action report)
        => Engine.GetMainLoop() is SceneTree tree ? GameDeferred.Delay(tree, SettleSeconds, report) : null;

    private static IDisposable? SubscribeRooms(Action entered)
        => CouchCoopMod.EngineAvailable ? new RoomSubscription(entered) : null;

    private sealed class RoomSubscription : IDisposable
    {
        private readonly RunManager _manager = RunManager.Instance;
        private readonly Action _entered;

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal RoomSubscription(Action entered) => _manager.RoomEntered += _entered = entered;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Dispose() => _manager.RoomEntered -= _entered;
    }

    // A frame can stop drawing while it still processes, so watch one whole frame before writing the line.
    private static void Report(string trigger)
    {
        if (Engine.GetMainLoop() is not SceneTree tree) return;
        var preDraw = false;
        var drawn = Callable.From(() => { preDraw = true; });
        var first = Engine.GetProcessFrames();
        GameDeferred.Register(() =>
        {
            RenderingServer.Singleton.Connect(RenderingServer.SignalName.FramePreDraw, drawn, (uint)GodotObject.ConnectFlags.OneShot);
            GameDeferred.Delay(tree, 1, () =>
            {
                if (RenderingServer.Singleton.IsConnected(RenderingServer.SignalName.FramePreDraw, drawn))
                    RenderingServer.Singleton.Disconnect(RenderingServer.SignalName.FramePreDraw, drawn);
                if (!Schedule.Armed) return;
                var emitters = new List<Emitter>();
                Collect(tree.Root, 1, emitters);
                var (materials, shaders) = Refused();
                CouchCoopLog.Info(Format(trigger, new Facts(tree.Paused, Engine.MaxFps,
                    (long)(Engine.GetProcessFrames() - first), preDraw,
                    MegaCrit.Sts2.Core.Nodes.NRun.Instance is null ? null : RoomName(), materials, shaders), emitters));
            });
        });
    }

    private static string? RoomName()
        => RunManager.Instance.DebugOnlyGetState()?.CurrentRoom?.GetType().Name;

    private static void Collect(Node node, float alpha, List<Emitter> emitters)
    {
        if (node is CanvasItem item) alpha *= item.Modulate.A;
        if (node is CpuParticles2D particles)
            emitters.Add(new(particles.Name.ToString(), particles.Emitting, particles.IsVisibleInTree(),
                particles.CanProcess() && particles.IsProcessingInternal(),
                alpha * particles.SelfModulate.A < 0.01f));
        for (var index = 0; index < node.GetChildCount(); index++) Collect(node.GetChild(index), alpha, emitters);
    }

    private static (long? Materials, long? Shaders) Refused()
    {
        if (!Engine.HasSingleton("RenderStreamCapture")) return (null, null);
        var state = GodotRenderStreamCapture.Singleton().Call("state").AsGodotDictionary();
        return (Value("materials_refused"), Value("shaders_refused"));

        long? Value(string key) => state.TryGetValue(key, out var value) && value.VariantType == Variant.Type.Int ? value.AsInt64() : null;
    }
}

/// <summary>One pending report at a time: a later room replaces an earlier one, and disarming drops it.</summary>
internal sealed class StreamReportSchedule(
    Func<Action, IDisposable?> schedule, Func<Action, IDisposable?> subscribeRooms, Action<string> report)
{
    private IDisposable? _rooms;
    private IDisposable? _pending;
    private int _generation;

    internal bool Armed { get; private set; }

    internal void SetArmed(bool armed)
    {
        if (Armed == armed) return;
        Armed = armed;
        if (armed)
        {
            _rooms = subscribeRooms(() => Queue("room"));
            Queue("arm");
            return;
        }
        _rooms?.Dispose();
        _rooms = null;
        Cancel();
    }

    private void Queue(string trigger)
    {
        Cancel();
        if (!Armed) return;
        var generation = _generation;
        _pending = schedule(() =>
        {
            if (generation != _generation) return;
            _pending = null;
            report(trigger);
        });
    }

    private void Cancel()
    {
        _generation++;
        _pending?.Dispose();
        _pending = null;
    }
}
