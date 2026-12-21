using CouchCoop.MirrorProtocol.Envelopes;
using Godot;
using Spirectl.Sts2.Embedding;

namespace CouchCoop.Mod.Session;

/// <summary>Capture calls and signal delivery are main-thread only.</summary>
internal interface IRenderStreamCapture
{
    bool HasSingleton { get; }
    bool SupportsParametersOnly => false;
    bool SupportsCaptureFrames => false;
    string State();
    string AttachmentState { get; }
    int Clients { get; }
    int Attach();
    int Detach();
    int Arm(IReadOnlyDictionary<string, string> options);
    int SetPresentation(int width, int height);
    int Disarm(string reason, int lingerMs);
    IDisposable Subscribe(RenderStreamCaptureSignals signals);
    void ConnectOneShot(string signal, Action callback);
}

/// <summary>Facts from this arm's signal, never from the capture's on-disk evidence.</summary>
internal sealed record RenderStreamSnapshot(
    string Listen, string Token, string CertificateHash, string RootSize, int StreamVersion, string? SessionId = null, string? ShaderMode = null)
{
    public override string ToString() => $"RenderStreamSnapshot {{ RootSize = {RootSize}, StreamVersion = {StreamVersion} }}";
}

internal sealed record RenderStreamCaptureSignals(
    Action<RenderStreamSnapshot> Armed,
    Action<string, string?> PresentationChanged,
    Action Disarmed,
    Action<string> ArmFailed,
    Action<string> StreamEnded,
    Action<long> ClientConnected,
    Action<long, string> ClientLeft);

internal readonly record struct RenderStreamTweenEndpoint(TweenValueKind Kind, IReadOnlyList<double> Components);

internal interface IRenderStreamTweenCapture
{
    void TweenBegin(IReadOnlyDictionary<string, object> schedule);
    void TweenCancel(long tweenId);
    IReadOnlyDictionary<string, object>? TweenCounters();
}

internal readonly record struct RenderStreamFlipbookFrame<TTexture>(TTexture Texture, Rect2 Rect);

internal readonly record struct RenderStreamFlipbook<TFrame>(
    long Id, ulong ObjectId, IReadOnlyList<RenderStreamFlipbookFrame<TFrame>> Frames, double Fps, bool Loop);

// The server can read this capability off-thread. Resolve it once on the game thread when binding capture.
public static class RenderStreamInputEcho
{
    private const string Method = "mark_input_applied";
    private static volatile bool _supported;
    public static bool Supported => _supported;
    internal static void Bind(GodotObject capture) => _supported = capture.HasMethod(Method);

    // Called synchronously on the game thread so only a subsequent snapshot can include this delivery.
    public static void MarkInputApplied(InputEchoTag tag, bool verified)
    {
        if (!Supported || !CouchCoopMod.EngineAvailable) return;
        GodotRenderStreamCapture.Singleton().Call(Method, new Godot.Collections.Dictionary
        {
            ["stream_id"] = tag.StreamId,
            ["run"] = tag.Run,
            ["seq"] = tag.Seq,
            ["verified"] = verified,
        });
    }
}

internal sealed class GodotRenderStreamCapture : IRenderStreamCapture, IRenderStreamTweenCapture
{
    private const string SingletonName = "RenderStreamCapture";

    public bool HasSingleton => CouchCoopMod.EngineAvailable && Engine.HasSingleton(SingletonName);

    public bool SupportsCaptureFrames => Singleton().HasSignal("capture_sample") && Singleton().HasSignal("capture_selected");

    public bool SupportsParametersOnly => Singleton().Call("state").AsGodotDictionary()
        .TryGetValue("supports_parameters_only", out var value) && value.VariantType == Variant.Type.Bool && value.AsBool();

    public string State() => Singleton().Call("state").AsGodotDictionary()["state"].AsString();

    public string AttachmentState => Singleton().Call("state").AsGodotDictionary()["attachment_state"].AsString();

    public int Attach() => Singleton().Call("attach", new Godot.Collections.Dictionary()).AsInt32();

    public int Detach() => Singleton().Call("detach", new Godot.Collections.Dictionary()).AsInt32();

    public int Clients => Singleton().Call("state").AsGodotDictionary()["clients"].AsInt32();

    public int Arm(IReadOnlyDictionary<string, string> options)
    {
        var values = new Godot.Collections.Dictionary();
        foreach (var (key, value) in options) values[key] = value;
        return Singleton().Call("arm", values).AsInt32();
    }

    public int Disarm(string reason, int lingerMs) => Singleton().Call(
        "disarm", new Godot.Collections.Dictionary { ["reason"] = reason, ["linger_ms"] = lingerMs }).AsInt32();

    public int SetPresentation(int width, int height)
        => Singleton() is { } capture && capture.HasMethod("set_presentation")
            ? capture.Call("set_presentation", new Godot.Collections.Dictionary { ["width"] = width, ["height"] = height }).AsInt32()
            : -1;

    public void TweenBegin(IReadOnlyDictionary<string, object> schedule)
        => Singleton().Call("tween_begin", ToGodotDictionary(schedule));

    public void TweenCancel(long tweenId) => Singleton().Call("tween_cancel", tweenId);

    internal bool HasFlipbooks => HasSingleton && Singleton() is { } capture
        && capture.HasMethod("flipbook_begin") && capture.HasMethod("flipbook_cancel");

    internal void FlipbookBegin(RenderStreamFlipbook<Texture2D> flipbook)
    {
        var frames = new Godot.Collections.Array<Godot.Collections.Dictionary>();
        foreach (var frame in flipbook.Frames)
        {
            frames.Add(new Godot.Collections.Dictionary { ["texture"] = frame.Texture, ["rect"] = frame.Rect });
        }
        Singleton().Call("flipbook_begin", new Godot.Collections.Dictionary
        {
            ["flipbook_id"] = flipbook.Id,
            ["object_id"] = unchecked((long)flipbook.ObjectId),
            ["frames"] = frames,
            ["fps"] = flipbook.Fps,
            ["loop"] = flipbook.Loop,
        });
    }

    internal void FlipbookCancel(long id)
    {
        if (HasSingleton) Singleton().Call("flipbook_cancel", id);
    }

    public IReadOnlyDictionary<string, object>? TweenCounters()
    {
        if (!HasSingleton) return null;
        var state = Singleton().Call("state").AsGodotDictionary();
        return state.TryGetValue("client_tweens", out var counters) && counters.VariantType == Variant.Type.Dictionary
            ? CounterValues(counters.AsGodotDictionary()) : null;
    }

    private static IReadOnlyDictionary<string, object> CounterValues(Godot.Collections.Dictionary source)
    {
        var result = new Dictionary<string, object>();
        foreach (var (key, value) in source)
            result[key.AsString()] = value.VariantType switch
            {
                Variant.Type.Int => value.AsInt64(),
                Variant.Type.Dictionary => CounterValues(value.AsGodotDictionary()),
                _ => throw new ArgumentException("Unsupported capture tween counter value.")
            };
        return result;
    }

    internal static Godot.Collections.Dictionary ToGodotDictionary(IReadOnlyDictionary<string, object> source)
    {
        var result = new Godot.Collections.Dictionary();
        foreach (var (key, value) in source)
            result[key] = value switch
            {
                long number => Variant.From(number),
                ulong number => Variant.From(unchecked((long)number)),
                int number => Variant.From(number),
                double number => Variant.From(number),
                string text => Variant.From(text),
                RenderStreamTweenEndpoint endpoint => Endpoint(endpoint),
                IReadOnlyList<IReadOnlyDictionary<string, object>> steps => Variant.From(
                    new Godot.Collections.Array(steps.Select(step => Variant.From(ToGodotDictionary(step))))),
                _ => throw new ArgumentException($"Unsupported tween value for {key}.")
            };
        return result;
    }

    private static Variant Endpoint(RenderStreamTweenEndpoint endpoint) => EndpointValue(endpoint) switch
    {
        double number => Variant.From(number),
        Vector2 vector => Variant.From(vector),
        Vector3 vector => Variant.From(vector),
        Vector4 vector => Variant.From(vector),
        Color color => Variant.From(color),
        _ => default
    };

    internal static object? EndpointValue(RenderStreamTweenEndpoint endpoint)
    {
        var c = endpoint.Components;
        return endpoint.Kind switch
        {
            TweenValueKind.Float or TweenValueKind.Int => c[0],
            TweenValueKind.Vector2 => new Vector2((float)c[0], (float)c[1]),
            TweenValueKind.Vector3 => new Vector3((float)c[0], (float)c[1], (float)c[2]),
            TweenValueKind.Vector4 => new Vector4((float)c[0], (float)c[1], (float)c[2], (float)c[3]),
            TweenValueKind.Color => new Color((float)c[0], (float)c[1], (float)c[2], (float)c[3]),
            _ => c.Count switch
            {
                1 => c[0],
                2 => new Vector2((float)c[0], (float)c[1]),
                4 => new Color((float)c[0], (float)c[1], (float)c[2], (float)c[3]),
                _ => null
            }
        };
    }

    public IDisposable Subscribe(RenderStreamCaptureSignals signals)
    {
        var capture = Singleton();
        RenderStreamInputEcho.Bind(capture);
        var subscription = new SignalSubscription(capture);
        try
        {
            if (SupportsCaptureFrames)
            {
                subscription.Add("capture_sample", Callable.From<Variant>(info => SessionHandCapture.Sample(info.AsGodotDictionary())));
                subscription.Add("capture_selected", Callable.From<Variant>(info => SessionHandCapture.Selected(info.AsGodotDictionary())));
            }
            subscription.Add("armed", Callable.From<Variant>(info =>
            {
                var values = info.AsGodotDictionary();
                SessionHandCapture.Arm(values.TryGetValue("capture_frames", out var enabled) && enabled.AsBool()
                    && values.ContainsKey("session_id") ? values["session_id"].AsString() : null);
                Audio.Seat.GrcAudioCue.Armed(values["token"].AsString());
                var shaderMode = values.ContainsKey("shader_mode") ? values["shader_mode"].AsString() : null;
                RenderStreamCardGlow.Arm(capture, shaderMode);
                signals.Armed(new RenderStreamSnapshot(
                    values["listen"].AsString(), values["token"].AsString(), values["wt_cert_hash"].AsString(),
                    values["root_size"].AsString(), values["stream_version"].AsInt32(),
                    values.ContainsKey("session_id") ? values["session_id"].AsString() : null,
                    shaderMode));
            }));
            if (capture.HasSignal("presentation_changed"))
                subscription.Add("presentation_changed", Callable.From<Variant>(info =>
                {
                    var values = info.AsGodotDictionary();
                    var session = values.ContainsKey("session_id") ? values["session_id"].AsString() : null;
                    SessionHandCapture.PresentationChanged(session);
                    signals.PresentationChanged(values["root_size"].AsString(), session);
                }));
            subscription.Add("disarmed", Callable.From<Variant>(_ =>
            {
                RenderStreamCardGlow.Disarm(captureCleared: true);
                SessionHandCapture.Arm(null);
                Audio.Seat.GrcAudioCue.Disarmed();
                signals.Disarmed();
            }));
            subscription.Add("arm_failed", Callable.From<string>(reason =>
            {
                RenderStreamCardGlow.Disarm(captureCleared: true);
                SessionHandCapture.Arm(null);
                Audio.Seat.GrcAudioCue.Disarmed();
                signals.ArmFailed(reason);
            }));
            subscription.Add("stream_ended", Callable.From<string>(reason =>
            {
                RenderStreamCardGlow.Disarm(captureCleared: true);
                SessionHandCapture.Arm(null);
                Audio.Seat.GrcAudioCue.Disarmed();
                signals.StreamEnded(reason);
            }));
            subscription.Add("client_connected", Callable.From<long, Variant>((connection, _) =>
            {
                SessionHandCapture.Connected(connection);
                signals.ClientConnected(connection);
            }));
            subscription.Add("client_left", Callable.From<long, string>((connection, reason) =>
            {
                SessionHandCapture.Left(connection);
                signals.ClientLeft(connection, reason);
            }));
            return subscription;
        }
        catch
        {
            subscription.Dispose();
            throw;
        }
    }

    public void ConnectOneShot(string signal, Action callback)
    {
        // The disarmed signal carries one info dictionary argument.
        var result = Singleton().Connect(
            signal, Callable.From<Variant>(_ => callback()), (uint)GodotObject.ConnectFlags.OneShot);
        if (result != Error.Ok) throw new InvalidOperationException($"Cannot connect render-stream {signal}: {result}.");
    }

    internal static GodotObject Singleton() => Engine.GetSingleton(SingletonName);

    private sealed class SignalSubscription(GodotObject singleton) : IDisposable
    {
        private readonly List<(string Signal, Callable Callback)> _connections = [];

        internal void Add(string signal, Callable callback)
        {
            var result = singleton.Connect(signal, callback);
            if (result != Error.Ok) throw new InvalidOperationException($"Cannot connect render-stream {signal}: {result}.");
            _connections.Add((signal, callback));
        }

        public void Dispose()
        {
            RenderStreamCardGlow.Disarm();
            SessionHandCapture.Arm(null);
            foreach (var (signal, callback) in _connections)
            {
                if (GodotObject.IsInstanceValid(singleton) && singleton.IsConnected(signal, callback))
                    singleton.Disconnect(signal, callback);
            }
            _connections.Clear();
        }
    }
}
