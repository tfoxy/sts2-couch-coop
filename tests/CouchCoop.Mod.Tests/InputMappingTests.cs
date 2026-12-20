using CouchCoop.MirrorProtocol.Envelopes;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Embedding;

// Pure mapping checks for the browser input envelope → spirectl EmbeddableActionRequest translation (no live
// game needed). Element id is authoritative: when present, coordinates are dropped so the HOST resolves the
// live rect; empty-space input instead carries a design-space coordinate. Mirrors the harness style of
// BrowserServerRouteTests (assert-or-throw), invoked from the test entry.
internal static class InputMappingTests
{
    public static void Run()
    {
        HoverByElementDropsCoordinatesAndKeepsOffset();
        ClickByElementCarriesButton();
        ClickOnEmptySpaceUsesRoundedCoordinate();
        KeyInputCarriesCodeModifiersAndPressed();
        ClickThreadsPressStateForDrag();
        HoverIgnoresPressState();
        // The coalesced wheel-tick count.
        WheelCountRidesTheValuesBag();
        WheelCountIsOmittedForASingleTick();
        NonWheelButtonsNeverRepeat();
        WheelEdgesNeverRepeat();
        SuccessfulDiscreteInputsAreAcknowledged();
        SuccessfulHoverStaysSilent();
        MarkedInputsReplyWithInjectionFrame();
        InputEchoIsOptionalAndIndependentOfRequestIds();
        InputEchoMarksSuccessfulDeliveryOnce();
        FailureJsonIsUnchanged();
    }

    private static void InputEchoIsOptionalAndIndependentOfRequestIds()
    {
        const string stream = "0123456789abcdef0123456789abcdef";
        var tag = new InputEchoTag(stream, 3, 9_007_199_254_740_991);
        var click = new InputMessage("input:42", "click", Button: "left", CoordX: 10, CoordY: 20);
        var plain = ProtocolJson.Serialize(click);
        Assert(!plain.Contains("inputEcho"), "untagged input omits inputEcho");
        var tagged = ProtocolJson.Serialize(click with { InputEcho = tag });
        Assert(tagged.Contains($$"""{"stream_id":"{{stream}}","run":3,"seq":9007199254740991}"""),
            "the tag preserves render-stream keys and exact integers");
        var request = BrowserJson.Deserialize<BrowserInputRequestEnvelope>(tagged)!;
        Assert(request.TapEcho == tag && request.RequestId == "input:42", "combined click carries both identifiers");
        Assert((request with { Pressed = false }).TapEcho == tag && (request with { Pressed = true }).TapEcho is null
            && (request with { Kind = "hover" }).TapEcho is null, "only combined clicks and releases carry tags");
        var queue = new InputCoalescer();
        var wheel = request with { Button = "wheel-down" };
        queue.Enqueue(wheel);
        Assert(!queue.WouldCoalesce(wheel) && queue.Enqueue(wheel), "wheel coalescing cannot lose an echo");

        var actions = new Actions();
        var executor = new BrowserInputExecutor(actions, () => throw new Exception("no target"), _ => false);
        var badTags = new[]
        {
            "null", "false", "[]", "{}", "42", "\"tag\"",
            $$"""{"stream_id":"{{stream.ToUpperInvariant()}}","run":3,"seq":7}""",
            $$"""{"stream_id":"{{stream}}0","run":3,"seq":7}""",
            $$"""{"stream_id":"{{stream}}","run":0,"seq":7}""",
            $$"""{"stream_id":"{{stream}}","run":"3","seq":7}""",
            $$"""{"stream_id":"{{stream}}","run":3,"seq":0}""",
            $$"""{"stream_id":"{{stream}}","run":3,"seq":1.5}""",
            $$"""{"stream_id":"{{stream}}","run":3,"seq":9007199254740992}"""
        };
        foreach (var bad in badTags)
        {
            var input = BrowserJson.Deserialize<BrowserInputRequestEnvelope>(plain[..^1] + ",\"inputEcho\":" + bad + "}")!;
            Assert(input.InputEcho is null && executor.Execute(input) is { Success: true, RequestId: "input:42" },
                "an invalid tag leaves the click usable");
        }
        Assert(actions.Count == badTags.Length, "all clicks with invalid tags reached injection");
    }

    private static void InputEchoMarksSuccessfulDeliveryOnce()
    {
        var tag = new InputEchoTag("0123456789abcdef0123456789abcdef", 3, 7);
        var click = BrowserJson.Deserialize<BrowserInputRequestEnvelope>(ProtocolJson.Serialize(
            new InputMessage("input:42", "click", Button: "left", CoordX: 10, CoordY: 20, InputEcho: tag)))!;
        var actions = new Actions();
        var thread = Environment.CurrentManagedThreadId;
        var marks = new List<(InputEchoTag Tag, bool Verified, int Delivered, int Thread)>();
        void Mark(InputEchoTag echo, bool verified)
            => marks.Add((echo, verified, actions.Count, Environment.CurrentManagedThreadId));
        var executor = new BrowserInputExecutor(actions, () => throw new Exception("no target"), _ => false,
            frameSource: () => 101, markInputApplied: Mark);
        var result = executor.Execute(click);
        Assert(result is { RequestId: "input:42", Success: true, Frame: null } && marks.SequenceEqual([(tag, false, 1, thread)]),
            "combined click marked once synchronously after injection, with no visual verification or frame ack");

        var next = tag with { Seq = 8 };
        executor.Execute(click with { InputEcho = null });
        executor.Execute(click with { InputEcho = next, Pressed = true });
        executor.Execute(click with { InputEcho = next, Kind = "hover" });
        var release = executor.Execute(click with { InputEcho = next, Pressed = false, Ack = true });
        Assert(release is { Success: true, Frame: 101 }
            && marks.SequenceEqual([(tag, false, 1, thread), (next, false, 5, thread)]),
            "only release adds a mark and its process frame acknowledgement stays independent");

        foreach (var refused in new[] { true, false })
        {
            var failed = new BrowserInputExecutor(new Actions { Success = false }, () => throw new Exception("no target"),
                _ => refused, markInputApplied: Mark);
            Assert(failed.Execute(click) is { Success: null } && marks.Count == 2,
                "neither host refusal nor failed injection marks a tag");
        }
        var unavailable = new BrowserInputExecutor(actions, () => throw new Exception("no target"), _ => false,
            markInputApplied: (_, _) => throw new InvalidOperationException());
        Assert(unavailable.Execute(click) == result, "capture failure preserves the successful input result");
    }

    private static void SuccessfulDiscreteInputsAreAcknowledged()
    {
        var actions = new Actions();
        var executor = new BrowserInputExecutor(actions, () => throw new Exception("no target"), _ => false);
        foreach (var kind in new[] { BrowserInputKinds.Click, BrowserInputKinds.Key, BrowserInputKinds.Pad })
        foreach (var pressed in new bool?[] { true, false, null })
        {
            var request = new BrowserInputRequestEnvelope("input", "discrete", kind,
                CoordX: 10, CoordY: 20, Key: "Enter", Input: "faceSouth", Pressed: pressed);
            var result = executor.Execute(request);
            Assert(result is { Type: "input-result", RequestId: "discrete", Success: true, Code: null },
                $"successful {kind} edge {pressed} is acknowledged");
            Assert(BrowserJson.Serialize(result) == """{"type":"input-result","requestId":"discrete","success":true}""",
                "success includes only the type, request id and success flag");
        }
        Assert(actions.Count == 9, "each acknowledged input reached injection once");
    }

    private static void SuccessfulHoverStaysSilent()
    {
        var actions = new Actions();
        var executor = new BrowserInputExecutor(actions, () => throw new Exception("no target"), _ => false);
        var result = executor.Execute(new BrowserInputRequestEnvelope("input", "hover", BrowserInputKinds.Hover,
            CoordX: 10, CoordY: 20));
        Assert(result is null && actions.Count == 1, "applied pointer motion stays silent");
    }

    private static void FailureJsonIsUnchanged()
    {
        var frameReads = 0;
        var executor = new BrowserInputExecutor(new Actions { Success = false },
            () => throw new Exception("no target"), _ => false,
            () => ++frameReads);
        var result = executor.Execute(new BrowserInputRequestEnvelope("input", "failed", BrowserInputKinds.Key, Key: "Enter"));
        Assert(result is { Success: null }, "failures omit the optional success flag");
        Assert(BrowserJson.Serialize(result) == """{"type":"input-result","requestId":"failed","code":"internal-action-failure","message":"The game could not apply the input."}""",
            "an existing failure envelope stays byte-identical");
        var marked = executor.Execute(new BrowserInputRequestEnvelope("input", "failed", BrowserInputKinds.Key, Key: "Enter", Ack: true));
        Assert(marked == result && frameReads == 0, "marked failures use the same envelope without reading a frame");
    }

    private static void MarkedInputsReplyWithInjectionFrame()
    {
        var actions = new Actions();
        var executor = new BrowserInputExecutor(actions, () => throw new Exception("no target"), _ => false,
            () => 40 + actions.Count);
        var hover = System.Text.Json.JsonSerializer.Deserialize<BrowserInputRequestEnvelope>(
            """{"type":"input","requestId":"hover","kind":"hover","coordX":10,"coordY":20,"ack":true}""",
            BrowserJson.Options)!;
        var hoverResult = executor.Execute(hover);
        Assert(BrowserJson.Serialize(hoverResult) == """{"type":"input-result","requestId":"hover","success":true,"frame":41}""",
            "marked hover includes the frame after injection");
        var clickResult = executor.Execute(hover with { RequestId = "click", Kind = BrowserInputKinds.Click });
        Assert(BrowserJson.Serialize(clickResult) == """{"type":"input-result","requestId":"click","success":true,"frame":42}""",
            "marked click includes the frame after injection");
    }

    private sealed class Actions : ISemanticActionSource
    {
        public bool Success { get; init; } = true;
        public int Count { get; private set; }
        public EmbeddableActionResult ExecuteAction(EmbeddableActionRequest request)
        {
            Count++;
            return new EmbeddableActionResult(Success, null, null);
        }
    }

    // The repeat count rides the scalar Values bag (spirectl's ReadWheelCount reads `count`), so no action-record
    // field had to change and the CLI path is untouched.
    private static void WheelCountRidesTheValuesBag()
    {
        var action = BrowserInputExecutor.BuildPointer(
            "rw1", SemanticActionKind.MouseClick,
            new BrowserInputRequestEnvelope("input", "rw1", BrowserInputKinds.Click, CoordX: 5, CoordY: 6, Button: "wheel-down", Count: 7));
        Assert(action.Values is not null && action.Values["count"] == "7", "a coalesced wheel run carries count=7");
        Assert(action.MouseButton == RawMouseButtonKind.WheelDown, "…on the wheel-down button");
    }

    // A single tick must build the EXACT request it built before the feature existed.
    private static void WheelCountIsOmittedForASingleTick()
    {
        foreach (var count in new int?[] { null, 0, 1 })
        {
            var action = BrowserInputExecutor.BuildPointer(
                "rw2", SemanticActionKind.MouseClick,
                new BrowserInputRequestEnvelope("input", "rw2", BrowserInputKinds.Click, CoordX: 5, CoordY: 6, Button: "wheel-up", Count: count));
            Assert(action.Values is null, $"count {count?.ToString() ?? "absent"} builds no Values bag");
        }
    }

    // A repeat only ever means "N wheel notches" — a malformed or hostile count must never multiply a left click.
    private static void NonWheelButtonsNeverRepeat()
    {
        var action = BrowserInputExecutor.BuildPointer(
            "rw3", SemanticActionKind.MouseClick,
            new BrowserInputRequestEnvelope("input", "rw3", BrowserInputKinds.Click, CoordX: 5, CoordY: 6, Button: "left", Count: 9));
        Assert(action.Values is null, "a left click is never repeated, whatever the count says");
    }

    // A press/release is an EDGE, not a quantity: repeating one would desync the host's held-button state.
    private static void WheelEdgesNeverRepeat()
    {
        var press = BrowserInputExecutor.BuildPointer(
            "rw4", SemanticActionKind.MouseClick,
            new BrowserInputRequestEnvelope("input", "rw4", BrowserInputKinds.Click, CoordX: 5, CoordY: 6, Button: "wheel-down", Pressed: true, Count: 4));
        Assert(press.Values is null, "a wheel press edge carries no repeat count");

        var hover = BrowserInputExecutor.BuildPointer(
            "rw5", SemanticActionKind.HoverElement,
            new BrowserInputRequestEnvelope("input", "rw5", BrowserInputKinds.Hover, CoordX: 5, CoordY: 6, Button: "wheel-down", Count: 4));
        Assert(hover.Values is null, "a hover carries no repeat count");
    }

    private static void ClickThreadsPressStateForDrag()
    {
        var press = BrowserInputExecutor.BuildPointer(
            "r5", SemanticActionKind.MouseClick,
            new BrowserInputRequestEnvelope("input", "r5", BrowserInputKinds.Click, CoordX: 10, CoordY: 20, Button: "left", Pressed: true));
        Assert(press.MousePressed == true, "press threads MousePressed=true (drag hold)");

        var release = BrowserInputExecutor.BuildPointer(
            "r6", SemanticActionKind.MouseClick,
            new BrowserInputRequestEnvelope("input", "r6", BrowserInputKinds.Click, CoordX: 10, CoordY: 20, Button: "left", Pressed: false));
        Assert(release.MousePressed == false, "release threads MousePressed=false");

        var fullClick = BrowserInputExecutor.BuildPointer(
            "r7", SemanticActionKind.MouseClick,
            new BrowserInputRequestEnvelope("input", "r7", BrowserInputKinds.Click, CoordX: 10, CoordY: 20, Button: "left"));
        Assert(fullClick.MousePressed is null, "absent pressed → a full click (MousePressed null)");
    }

    private static void HoverIgnoresPressState()
    {
        // `pressed` is only meaningful for clicks; a hover must never carry it (the producer drives drag-motion
        // from its own held-button state, not the hover message).
        var hover = BrowserInputExecutor.BuildPointer(
            "r8", SemanticActionKind.HoverElement,
            new BrowserInputRequestEnvelope("input", "r8", BrowserInputKinds.Hover, CoordX: 1, CoordY: 2, Pressed: true));
        Assert(hover.MousePressed is null, "hover drops pressed");
    }

    private static void HoverByElementDropsCoordinatesAndKeepsOffset()
    {
        var request = new BrowserInputRequestEnvelope(
            "input", "r1", BrowserInputKinds.Hover,
            ElementId: "12345", OffsetX: 0.25, OffsetY: 0.75,
            CoordX: 999, CoordY: 999);

        var action = BrowserInputExecutor.BuildPointer("r1", SemanticActionKind.HoverElement, request);

        Assert(action.Kind == SemanticActionKind.HoverElement, "hover kind");
        Assert(action.ElementId == "12345", "hover element id");
        Assert(action.OffsetX == 0.25 && action.OffsetY == 0.75, "hover offset passthrough");
        // Element id wins: coordinates must be dropped so spirectl resolves the live rect.
        Assert(action.MouseX is null && action.MouseY is null, "hover drops coordinates when element present");
    }

    private static void ClickByElementCarriesButton()
    {
        var request = new BrowserInputRequestEnvelope(
            "input", "r2", BrowserInputKinds.Click, ElementId: "999", Button: "right");

        var action = BrowserInputExecutor.BuildPointer("r2", SemanticActionKind.MouseClick, request);

        Assert(action.Kind == SemanticActionKind.MouseClick, "click kind");
        Assert(action.ElementId == "999", "click element id");
        Assert(action.MouseButton == RawMouseButtonKind.Right, "click right button");
    }

    private static void ClickOnEmptySpaceUsesRoundedCoordinate()
    {
        var request = new BrowserInputRequestEnvelope(
            "input", "r3", BrowserInputKinds.Click, CoordX: 960.4, CoordY: 540.6, Button: "left");

        var action = BrowserInputExecutor.BuildPointer("r3", SemanticActionKind.MouseClick, request);

        Assert(action.ElementId is null, "empty-space has no element id");
        Assert(action.MouseX == 960 && action.MouseY == 541, "empty-space rounds the design coordinate");
        Assert(action.MouseButton == RawMouseButtonKind.Left, "empty-space left button");
    }

    private static void KeyInputCarriesCodeModifiersAndPressed()
    {
        var request = new BrowserInputRequestEnvelope(
            "input", "r4", BrowserInputKinds.Key, Key: "KeyE", Modifiers: "ctrl,shift", Pressed: true);

        var action = BrowserInputExecutor.BuildKey("r4", request);

        Assert(action.Kind == SemanticActionKind.KeyInput, "key kind");
        Assert(action.Key == "KeyE", "key code");
        Assert(action.KeyModifiers == "ctrl,shift", "key modifiers");
        Assert(action.KeyPressed == true, "key pressed");
    }

    private static void Assert(bool condition, string label)
    {
        if (!condition)
        {
            throw new Exception($"InputMappingTests failed: {label}.");
        }
    }
}
