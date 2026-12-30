using System.Runtime.CompilerServices;
using CouchCoop.MirrorProtocol.Envelopes;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Diagnostics;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.HostUi;
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Embedding;

[assembly: InternalsVisibleTo("CouchCoop.Mod.Tests")]

namespace CouchCoop.Mod.Protocol;

// Translates a controlling mirror client's raw-input message into a spirectl input-injection action (single
// controller; injection is global, so no viewer-seat gating — like the existing debug actions). Element clicks
// resolve their coordinate on the HOST (spirectl, against the live tree), so the browser's per-element CSS
// scaling / non-16:9 viewport never has to map to game pixels. Successful discrete inputs receive a result;
// ordinary hovers stay silent to avoid echoing every cursor position. Opt-in acknowledgements include the
// injection frame. Failures always receive an error envelope.
public sealed class BrowserInputExecutor(ISemanticActionSource actions, string? connection = null, Func<bool>? current = null)
{
    private static readonly RateLimitedDiagnosticLog FailureLog = new(CouchCoopLog.Stderr);
    private static readonly RateLimitedDiagnosticLog TargetLog = new(CouchCoopLog.Stderr, TimeSpan.FromSeconds(10));
    private static readonly RateLimitedDiagnosticLog HostOnlyLog = new(CouchCoopLog.Stderr, TimeSpan.Zero);
    private readonly ISemanticActionSource _actions = actions ?? throw new ArgumentNullException(nameof(actions));
    private readonly Func<long> _frameSource = static () => CouchCoopMod.EngineAvailable
        ? (long)Godot.Engine.GetProcessFrames() : uint.MaxValue;
    private readonly Action<InputEchoTag, bool> _markInputApplied = RenderStreamInputEcho.MarkInputApplied;
    // This connection's pointer-target placement and press binding. Built on the first pointer message.
    private PointerTargetPlacement? _placement;
    private readonly Func<PointerTargetPlacement> _createPlacement = CreatePlacement;
    private readonly Func<BrowserInputRequestEnvelope, bool> _hostOnly = request => HostOnlyInputGuard.Refuses(
        request.Kind, request.CoordX, request.CoordY, request.ElementId, request.Key, request.Input);

    internal BrowserInputExecutor(ISemanticActionSource actions, Func<IPointerTargetFinder> finder,
        Func<BrowserInputRequestEnvelope, bool>? hostOnly = null, Func<long>? frameSource = null,
        Func<Godot.Rect2?>? viewportBounds = null, Action<InputEchoTag, bool>? markInputApplied = null) : this(actions)
    {
        _createPlacement = () => new PointerTargetPlacement(finder(), viewportBounds: viewportBounds);
        _hostOnly = hostOnly ?? _hostOnly;
        _frameSource = frameSource ?? _frameSource;
        _markInputApplied = markInputApplied ?? _markInputApplied;
    }

    public BrowserActionResultEnvelope? Execute(BrowserInputRequestEnvelope request)
        => Execute(request, SeatLatProbe.Current);

    internal void ResetPointerBinding() => _placement?.Reset();

    internal BrowserActionResultEnvelope? Execute(BrowserInputRequestEnvelope request, SeatLatProbe? probe)
    {
        if (probe is null || request.RequestId is not { Length: > 0 } id) return ExecuteCore(request, null);
        probe.MainStart(id);
        try { return ExecuteCore(request, probe); }
        finally { probe.ExecDone(id); }
    }

    private BrowserActionResultEnvelope? ExecuteCore(BrowserInputRequestEnvelope request, SeatLatProbe? probe)
    {
        // Any input (hover/click/key/pad) counts as activity — resumes a headless client's idle-suspended spine +
        // particle simulation. Cheap Volatile write; a no-op reader on the host.
        HeadlessIdleActivity.Mark();
        // Restore the idle-throttled frame rate immediately (lower latency than the ~250ms idle-check tick) so the
        // player's first input after idle feels snappy. No-op unless currently fps-throttled; marshals to main thread.
        CouchCoopHeadlessVisualSuspender.NotifyMainThreadActivity();

        var requestId = string.IsNullOrWhiteSpace(request.RequestId) ? Guid.NewGuid().ToString("N") : request.RequestId;

        EmbeddableActionRequest? action;
        try
        {
            if (request.Kind is BrowserInputKinds.Hover or BrowserInputKinds.Click) request = PlaceTarget(request);
            if (_hostOnly(request))
            {
                _placement = null;
                HostOnlyLog.Write("host-only-ui", "input refused code=host-only-ui");
                try { if (_actions is CouchCoopRuntimeHost runtime) runtime.CancelInjectedInput(); }
                catch (Exception ex) { FailureLog.Write("input-cancel-failed", $"input cancellation failed: {ex}"); }
                return Error(requestId, "host-only-ui", "This control is only available at the game machine.");
            }
            action = request.Kind switch
            {
                BrowserInputKinds.Hover => BuildPointer(requestId, SemanticActionKind.HoverElement, request),
                BrowserInputKinds.Click => BuildPointer(requestId, SemanticActionKind.MouseClick, request),
                BrowserInputKinds.Key => BuildKey(requestId, request),
                BrowserInputKinds.Pad => BuildPad(requestId, request),
                _ => null
            };
        }
        catch (Exception ex)
        {
            FailureLog.Write("invalid-input", $"invalid input: {ex}");
            return Error(requestId, BrowserActionErrorCodes.InvalidMessage, "The input message is invalid.");
        }

        if (action is null)
        {
            return Error(requestId, BrowserActionErrorCodes.InvalidMessage, $"Unsupported input kind '{request.Kind}'.");
        }

        EmbeddableActionResult result;
        long? frame = null;
        try
        {
            probe?.BeginDelivery(action);
            result = connection is not null && _actions is CouchCoopRuntimeHost runtime
                ? runtime.ExecuteBrowserInput(connection, action, current)
                : _actions.ExecuteAction(action);
            if (result.Success && request.Ack == true) frame = _frameSource();
        }
        catch (Exception ex)
        {
            FailureLog.Write("input-failed", $"input failed: {ex}");
            return Error(requestId, BrowserActionErrorCodes.InternalFailure, "The game could not apply the input.");
        }
        finally { probe?.EndDelivery(); }

        if (result.Success && request.TapEcho is { } tag)
        {
            // Injection has flushed both edges of a combined click. Delivery alone cannot verify a visual effect.
            try { _markInputApplied(tag, false); }
            catch (Exception) { /* Losing an optional echo must not change the input result. */ }
        }
        if (result.Success) return request.Kind == BrowserInputKinds.Hover && frame is null
            ? null
            : new BrowserActionResultEnvelope("input-result", requestId, Success: true, Frame: frame);
        FailureLog.Write("input-failed", $"input failed: {BrowserJson.Serialize(result)}");
        return Error(requestId, BrowserActionErrorCodes.InternalFailure, "The game could not apply the input.");
    }

    // A hover/click that names a pointer target (or arrives while a press is bound to one) goes where the
    // placement puts it; anything else is returned as is. Runs on the game thread (the connection's drain invokes
    // Execute there), which the placement's node reads need. An element-addressed request is never touched.
    internal BrowserInputRequestEnvelope PlaceTarget(BrowserInputRequestEnvelope request)
    {
        if (!string.IsNullOrWhiteSpace(request.ElementId) || request.CoordX is not { } x || request.CoordY is not { } y
            || !double.IsFinite(x) || !double.IsFinite(y))
        {
            return request;
        }

        var target = PointerTargetRef.From(request);
        if (target is null && _placement is null)
        {
            return request; // the old coordinate path: nothing named, nothing ever bound
        }

        _placement ??= _createPlacement();
        var pressed = request.Kind == BrowserInputKinds.Click ? request.Pressed : null;
        var placed = _placement.Place(new Godot.Vector2((float)x, (float)y), target, pressed, request.Button,
            isHover: request.Kind == BrowserInputKinds.Hover, requestPoint: (x, y));
        if (target is not null)
        {
            TargetLog.Write("pointer-target", $"[pointer-target] {_placement.Stats}");
        }

        return placed.X == (float)x && placed.Y == (float)y
            ? request
            : request with { CoordX = placed.X, CoordY = placed.Y };
    }

    // Creating the viewport delegate resolves GodotSharp, so defer it until pointer placement is needed.
    private static PointerTargetPlacement CreatePlacement()
        => new(new GodotPointerTargetFinder(), viewportBounds: GetViewportBounds);

    private static Godot.Rect2? GetViewportBounds()
        => Godot.Engine.GetMainLoop() is Godot.SceneTree { Root: { } root } && Godot.GodotObject.IsInstanceValid(root)
            ? root.GetVisibleRect() : null;

    // Element id is authoritative — when present, leave the coordinate null so spirectl resolves the live rect.
    // An empty-space/cursor message instead carries a design-space coordinate (== game pixels: gamescope -W/-H).
    internal static EmbeddableActionRequest BuildPointer(string requestId, SemanticActionKind kind, BrowserInputRequestEnvelope request)
    {
        var hasElement = !string.IsNullOrWhiteSpace(request.ElementId);
        return new EmbeddableActionRequest(
            requestId,
            kind,
            MouseX: hasElement ? null : ToPixel(request.CoordX),
            MouseY: hasElement ? null : ToPixel(request.CoordY),
            MouseButton: ParseButton(request.Button),
            // The coalesced wheel-tick count rides the scalar Values bag (spirectl's
            // Sts2ActionHandler.ReadWheelCount reads `count`), so no action-record field had to change. Emitted ONLY
            // when it would mean something — a click-kind message, a wheel button, and a count above 1 — so every
            // other request builds byte-identically to before the feature.
            Values: WheelCountValues(kind, request),
            ElementId: hasElement ? request.ElementId : null,
            OffsetX: hasElement ? request.OffsetX : null,
            OffsetY: hasElement ? request.OffsetY : null,
            // Drag support: press (true) / release (false) / full click (null). Only meaningful for MouseClick;
            // harmless on HoverElement (its handler ignores it — a held button drives drag-motion via handler state).
            MousePressed: kind == SemanticActionKind.MouseClick ? request.Pressed : null)
        { PointerDevice = request.PointerDevice, PointerCanceled = request.PointerCanceled };
    }

    internal static EmbeddableActionRequest BuildKey(string requestId, BrowserInputRequestEnvelope request)
        => new(
            requestId,
            SemanticActionKind.KeyInput,
            Key: request.Key,
            KeyModifiers: request.Modifiers,
            KeyPressed: request.Pressed);

    // Gamepad edge → spirectl's controller-input injection. Deliberately the narrowest request in this file: a
    // token and an edge, and nothing else. No coordinate, button, offset, element or wheel count is set, because
    // a pad press addresses no point on screen — the game's own focus decides what the input applies to, which is
    // the entire reason this is a controller input rather than a synthesized click somewhere.
    //
    // The edge reuses `KeyPressed` (spirectl's own field for it): true = down, false = up, absent = a tap
    // (press+release in one turn). Absent must stay absent — defaulting it to `true` would leave a button latched
    // down with no release ever coming.
    //
    // The token is passed through UNVALIDATED on purpose. spirectl's Sts2BrowserPadMap owns the vocabulary and
    // answers a token against the running game build's registered actions; a couch-side allowlist could only
    // restate a table it cannot see and would start refusing valid tokens the day spirectl adds one.
    internal static EmbeddableActionRequest BuildPad(string requestId, BrowserInputRequestEnvelope request)
        => new(
            requestId,
            SemanticActionKind.ControllerInput,
            ControllerInput: request.Input,
            KeyPressed: request.Pressed);

    private static int? ToPixel(double? value)
        => value is { } v && double.IsFinite(v) ? (int)Math.Round(v) : null;

    // The `{"count": N}` scalar bag for a coalesced WHEEL message, or null (⇒ the pre-feature request).
    // Deliberately narrow — a repeat only ever means "N wheel notches at this point":
    //   * click kind only (a hover carries no button);
    //   * wheel-up / wheel-down only, so a malformed/hostile count can never multiply a left-click;
    //   * a full click only (`Pressed` null) — a press or a release is an edge, and repeating one would desync the
    //     host's held-button state;
    //   * count > 1 only, so the ordinary single tick keeps the exact request shape it had before.
    // The 1..20 clamp itself lives in spirectl (ReadWheelCount) so the CLI path is protected by the same bound.
    internal static IReadOnlyDictionary<string, string>? WheelCountValues(SemanticActionKind kind, BrowserInputRequestEnvelope request)
    {
        if (kind != SemanticActionKind.MouseClick || request.Pressed is not null || request.Count is not { } count || count <= 1)
        {
            return null;
        }

        var button = ParseButton(request.Button);
        if (button != RawMouseButtonKind.WheelUp && button != RawMouseButtonKind.WheelDown)
        {
            return null;
        }

        return new Dictionary<string, string>(1) { ["count"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture) };
    }

    private static RawMouseButtonKind ParseButton(string? button)
        => button?.ToLowerInvariant() switch
        {
            "right" => RawMouseButtonKind.Right,
            "middle" => RawMouseButtonKind.Middle,
            "wheel-up" => RawMouseButtonKind.WheelUp,
            "wheel-down" => RawMouseButtonKind.WheelDown,
            _ => RawMouseButtonKind.Left
        };

    private static BrowserActionResultEnvelope Error(string requestId, string code, string message)
        => new("input-result", requestId, Code: code, Message: message);
}
