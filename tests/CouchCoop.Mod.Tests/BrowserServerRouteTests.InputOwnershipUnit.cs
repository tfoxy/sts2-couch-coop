using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.MirrorProtocol.Envelopes;

internal sealed partial class BrowserServerRouteTests
{
    private static void CheckInputOwnership(Action<bool, string> check)
    {
        var prior = GameMainThread.Source;
        using var main = new HopCountingMainThread();
        GameMainThread.Source = main;
        try { CheckInputOwnershipCore(check); }
        finally { GameMainThread.Source = prior; }
    }

    private static void CheckInputOwnershipCore(Action<bool, string> check)
    {
        foreach (var request in new BrowserInputRequestEnvelope[]
        {
            new("input", "edge", "click", CoordX: 2, CoordY: 3, Button: "left"),
            new("input", "edge", "click", CoordX: 2, CoordY: 3, Button: "right"),
            new("input", "edge", "click", CoordX: 2, CoordY: 3, Button: "middle"),
            new("input", "edge", "key", Key: "Enter"),
            new("input", "edge", "pad", Input: "faceSouth"),
        })
        {
            var sink = new RecordingSpirectlRuntime { ActionSucceeds = true };
            using var runtime = sink.NewEnvelopeFactory().RuntimeHost;
            var a = new BrowserInputExecutor(runtime, "a");
            var b = new BrowserInputExecutor(runtime, "b");
            void Edge(BrowserInputExecutor executor, bool? pressed, bool success = true)
                => check((executor.Execute(request with { Pressed = pressed })?.Success == true) == success, $"{request.Kind} edge result");

            Edge(a, true);
            runtime.ReleaseInput("b");
            check(sink.InputCancellations == 0, "another connection cannot cancel a held control");
            Edge(b, false);
            runtime.ReleaseInput("a");
            check(sink.InputCancellations == 0, "a release by another connection removes ownership");
            Edge(a, true);
            Edge(b, null);
            runtime.ReleaseInput("a");
            check(sink.InputCancellations == 0, "a full tap removes ownership");
            Edge(a, true);
            Edge(b, true);
            runtime.ReleaseInput("a");
            check(sink.InputCancellations == 0, "last press owns the control");
            runtime.ReleaseInput("b");
            check(sink.InputCancellations == 1, "last presser releases global input");
            runtime.ReleaseInput("b");
            check(sink.InputCancellations == 1, "successful cancellation clears ownership");

            Edge(a, true);
            sink.ActionSucceeds = false;
            Edge(b, true, success: false);
            runtime.ReleaseInput("b");
            check(sink.InputCancellations == 1, "a failed press does not acquire ownership");
            runtime.ReleaseInput("a");
            check(sink.InputCancellations == 2, "the prior successful press still owns the control");
            check(runtime.LastBrowserInput == "a", "a failed press preserves the last delivered connection");

            sink.ActionSucceeds = true;
            sink.OnAction = () => throw new InvalidOperationException("delivery failed");
            Edge(b, true, success: false);
            check(runtime.LastBrowserInput == "a", "a throwing press preserves the last delivered connection");
            sink.OnAction = () =>
            {
                sink.OnAction = null;
                // Even a nested delivery from the same connection supersedes the outer one.
                Edge(b, false);
                sink.ActionSucceeds = false;
            };
            Edge(b, true, success: false);
            check(runtime.LastBrowserInput == "b", "a failed outer press retains the nested successful delivery");

            sink.ActionSucceeds = true;
            sink.OnAction = runtime.CancelInjectedInput;
            Edge(a, true);
            sink.OnAction = null;
            runtime.ReleaseInput("a");
            check(sink.InputCancellations == 3, "a synchronous cancellation during delivery cannot leave ownership");

            Edge(a, true);
            sink.OnInputCancellation = () => throw new InvalidOperationException("cancel failed");
            try { runtime.ReleaseInput("a"); throw new Exception("expected failed cancellation"); }
            catch (InvalidOperationException) { }
            sink.OnInputCancellation = null;
            Edge(b, false);
            Edge(b, true);
            runtime.ReleaseInput("b");
            check(sink.InputCancellations == 4, "reported success during failed cancellation cannot change ownership");
            runtime.ReleaseInput("a");
            check(sink.InputCancellations == 5, "the original owner can retry a failed cancellation");
            runtime.ReleaseInput("a");
            check(sink.InputCancellations == 5, "retry clears ownership");
        }

        var keys = new RecordingSpirectlRuntime { ActionSucceeds = true };
        using var keyRuntime = keys.NewEnvelopeFactory().RuntimeHost;
        var first = new BrowserInputExecutor(keyRuntime, "a");
        var second = new BrowserInputExecutor(keyRuntime, "b");
        first.Execute(new("input", "enter", "key", Key: "Enter", Pressed: true));
        second.Execute(new("input", "numpad", "key", Key: "NumpadEnter", Pressed: false));
        keyRuntime.ReleaseInput("a");
        check(keys.InputCancellations == 0, "both Enter tokens address the same game key");
        first.Execute(new("input", "mouse", "click", CoordX: 2, CoordY: 3, Pressed: true));
        second.Execute(new("input", "wheel", "click", CoordX: 2, CoordY: 3, Button: "wheel-up"));
        keyRuntime.ReleaseInput("b");
        check(keys.InputCancellations == 0, "a wheel tick acquires no control");
        keyRuntime.ReleaseInput("a");
        check(keys.InputCancellations == 1, "wheel ticks preserve held mouse ownership");

        first.Execute(new("input", "key", "key", Key: "Enter", Pressed: true));
        second.Execute(new("input", "button", "click", CoordX: 2, CoordY: 3, Pressed: true));
        keyRuntime.ReleaseInput("a");
        check(keys.InputCancellations == 2, "one departing owner cancels the shared input state");
        keyRuntime.ReleaseInput("b");
        check(keys.InputCancellations == 2, "global cancellation also clears the other owner's controls");

        second.Execute(new("input", "pad", "pad", Input: "faceSouth", Pressed: true));
        keyRuntime.CancelInjectedInput();
        keyRuntime.ReleaseInput("b");
        check(keys.InputCancellations == 3, "a whole-screen cancellation clears device ownership");
    }
}
