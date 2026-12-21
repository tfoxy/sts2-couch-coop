using CouchCoop.Mod.Runtime;
using Godot;

namespace CouchCoop.Mod.Session;

// Register the same neutral still as the browser mirror. Capture consumes the mirrored width on
// each outgoing picture and keeps the item's own modulate, so no game shader or node is modified.
internal static class RenderStreamCardGlow
{
    internal const string Resource = "CouchCoop.Mod.CardRipple.png";
    internal const string NodeType = "NCardHighlight";
    private const string Parameter = "width";
    private const float HiddenBelow = 0.005f;
    private const float FullWidth = 0.075f;
    private const int Width = 759;
    private const int Height = 951;
    private const string Method = "set_static_texture";
    private static ImageTexture? _texture;
    private static readonly CardGlowBindings Bindings = new(GameNextFrame.Schedule);

    private static bool Matches(string? shader) =>
        shader is "res://shaders/card_ripple.gdshader" or "uid://bikvsfwlbp43n";

    internal static bool Enabled(string? shaderMode, Func<bool> supported) =>
        shaderMode == "parametersOnly" && supported();

    internal static void Enter(ulong id) => Bindings.Enter(id);

    internal static void Exit(Node node)
    {
        if (node.GetType().Name == NodeType && GodotObject.IsInstanceValid(node))
            Bindings.Exit(node.GetInstanceId());
    }

    internal static void Arm(GodotObject capture, string? shaderMode)
    {
        Disarm();
        if (!Enabled(shaderMode, () => capture.HasMethod(Method))) return;
        _texture = LoadStill();
        Bindings.Start(id => Register(capture, id), id =>
        {
            if (GodotObject.IsInstanceValid(capture))
                capture.Call(Method, new Godot.Collections.Dictionary { ["object_id"] = unchecked((long)id) });
        });
    }

    // Capture clears its own registry before delivering disarmed. Avoid calling back into it then.
    internal static void Disarm(bool captureCleared = false)
    {
        Bindings.Stop(captureCleared);
        _texture?.Dispose();
        _texture = null;
    }

    internal static void Detach()
    {
        Disarm();
        Bindings.Clear();
    }

    private static GlowRegistration Register(GodotObject capture, ulong id)
    {
        if (!GodotObject.IsInstanceValid(capture)
            || GodotObject.InstanceFromId(id) is not CanvasItem { Material: ShaderMaterial material } item
            || !item.IsInsideTree() || item.IsQueuedForDeletion() || item.UseParentMaterial) return GlowRegistration.Rejected;
        var values = Registration(item.GetType().Name, material.Shader?.ResourcePath, id,
            material.GetInstanceId(), _texture?.GetInstanceId());
        if (values is null) return GlowRegistration.Rejected;
        using var options = GodotRenderStreamCapture.ToGodotDictionary(values);
        return capture.Call(Method, options).AsInt32() switch
        {
            0 => GlowRegistration.Accepted,
            44 => GlowRegistration.Full,
            _ => GlowRegistration.Rejected,
        };
    }

    internal static IReadOnlyDictionary<string, object>? Registration(string type, string? shader,
        ulong id, ulong materialId, ulong? textureId)
    {
        if (type != NodeType || !Matches(shader)) return null;
        // An unavailable still explicitly suppresses the distance field, which isn't a displayable image.
        return new Dictionary<string, object>
        {
            ["object_id"] = id, ["material_id"] = materialId, ["texture_id"] = textureId ?? 0,
            ["x"] = 0, ["y"] = 0, ["width"] = Width, ["height"] = Height,
            ["opacity_param"] = Parameter, ["opacity_min"] = (double)HiddenBelow, ["opacity_full"] = (double)FullWidth,
        };
    }

    private static ImageTexture? LoadStill()
    {
        try
        {
            using var stream = typeof(RenderStreamCardGlow).Assembly.GetManifestResourceStream(Resource);
            if (stream is null) return null;
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            using var image = new Image();
            if (image.LoadPngFromBuffer(bytes.ToArray()) != Error.Ok
                || image.GetWidth() != Width || image.GetHeight() != Height) return null;
            return ImageTexture.CreateFromImage(image);
        }
        catch (Exception exception)
        {
            CouchCoopLog.Info($"[rs-tag] card still unavailable: {exception.GetType().Name}");
            return null;
        }
    }
}

internal enum GlowRegistration { Accepted, Full, Rejected }

// A headless seat may arm repeatedly without losing its tree observer. Retain only candidate IDs
// between arms. Resolve materials after tree entry and Ready, once per batch of scene changes.
internal sealed class CardGlowBindings(Action<Action> schedule)
{
    private readonly HashSet<ulong> _candidates = [];
    private readonly HashSet<ulong> _registered = [];
    private readonly HashSet<ulong> _waiting = [];
    private HashSet<ulong>? _pending;
    private Func<ulong, GlowRegistration>? _register;
    private Action<ulong>? _remove;

    internal void Enter(ulong id)
    {
        if (_candidates.Add(id) && _register is not null) Queue(id);
    }

    internal void Exit(ulong id)
    {
        _candidates.Remove(id);
        _pending?.Remove(id);
        _waiting.Remove(id);
        if (!_registered.Remove(id)) return;
        _remove!(id);
        // Only a released slot can make a full registry accept a deferred highlight.
        foreach (var candidate in _waiting) Queue(candidate);
        _waiting.Clear();
    }

    internal void Start(Func<ulong, GlowRegistration> register, Action<ulong> remove)
    {
        _register = register;
        _remove = remove;
        foreach (var id in _candidates) Queue(id);
    }

    private void Queue(ulong id)
    {
        if (_pending is { } batch)
        {
            batch.Add(id);
            return;
        }
        var pending = _pending = new HashSet<ulong> { id };
        schedule(() =>
        {
            if (_pending != pending || _register is null) return;
            _pending = null;
            foreach (var candidate in pending)
            {
                var result = _register(candidate);
                if (result == GlowRegistration.Accepted) _registered.Add(candidate);
                else if (result == GlowRegistration.Full) _waiting.Add(candidate);
            }
        });
    }

    internal void Stop(bool captureCleared = false)
    {
        _pending = null;
        if (!captureCleared)
            foreach (var id in _registered) _remove!(id);
        _waiting.Clear();
        _registered.Clear();
        _register = null;
        _remove = null;
    }

    internal void Clear() => _candidates.Clear();
}
