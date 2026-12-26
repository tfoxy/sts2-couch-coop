using CouchCoop.Mod.Diagnostics;
using CouchCoop.Mod.Session;

internal static class CaptureRefusalTests
{
    internal static void Run()
    {
        RefusalNamesTheWindowsCauseAfterLoadingFails();
        TerminalReportPrecedesExitEvenWhenReportingFails();
        ForceExitUsesTheWindowsNativeRoute();
        RefusedAudioBindingReportsBeforeExit();
        Console.WriteLine("capture refusal: 4 cases passed.");
    }

    private static void RefusalNamesTheWindowsCauseAfterLoadingFails()
    {
        const string extension = "/capture/render_stream_capture.gdextension";
        var trace = new List<string>();
        var probe = new RenderCaptureLoadProbe(true, _ => { trace.Add("probe"); return 4551; },
            _ => "[libraries]\nwindows.x86_64 = \"render_stream_capture.dll\"");
        var result = StreamingSeatRole.StartCapture(true, extension, _ => true,
            _ => { trace.Add("load"); return new(false, "Failed"); }, captureLoadProbe: probe);
        Check(result.Kind == StreamingSeatRole.CaptureOutcomeKind.Refused, "flagged seat still refuses to start");
        Check(trace.SequenceEqual(["load", "probe"]), "seat probes only after Godot refuses the load");
        Check(result.Message!.Contains("status=Failed") && result.Message.Contains(extension)
            && result.Message.Contains("4551") && result.Message.Contains("Application Control"), "refusal carries status, path, and policy cause");
        var unused = new RenderCaptureLoadProbe(true, _ => throw new Exception(), _ => throw new Exception());
        Check(StreamingSeatRole.StartCapture(true, extension, _ => true, _ => new(true, "Ok"),
            captureLoadProbe: unused).Kind == StreamingSeatRole.CaptureOutcomeKind.Loaded, "successful seat never probes");
    }

    private static void TerminalReportPrecedesExitEvenWhenReportingFails()
    {
        foreach (var fail in new[] { false, true })
        {
            var trace = new List<string>();
            StreamingSeatRole.ReportRefusalAndExit("load status=Failed path=capture", (code, detail, token) =>
            {
                Check(code == "couchcoop-capture-refused", "typed terminal code");
                Check(detail == "load status=Failed path=capture" && token.CanBeCanceled && !token.IsCancellationRequested,
                    "report carries detail and a live deadline");
                trace.Add("report");
                return fail ? Task.FromException<bool>(new IOException("report failed")) : Task.FromResult(true);
            }, () => trace.Add("exit"), _ => trace.Add("stderr"));
            Check(trace.SequenceEqual(fail ? ["report", "stderr", "exit"] : ["report", "exit"]), "report failure never prevents exit");
        }
    }

    private static void ForceExitUsesTheWindowsNativeRoute()
    {
        foreach (var windows in new[] { false, true })
        foreach (var fail in new[] { false, true })
        {
            var trace = new List<string>();
            void Native(string route) { trace.Add(route); if (fail) throw new DllNotFoundException(); }
            HeadlessForceExit.Exit(windows, () => Native("windows"), () => Native("posix"), () => trace.Add("managed"));
            Check(trace.SequenceEqual([windows ? "windows" : "posix", "managed"]), "native route precedes managed fallback");
        }
    }

    private static void RefusedAudioBindingReportsBeforeExit()
    {
        var trace = new List<string>();
        foreach (var grant in new[] { "gsw", "session" })
        {
            Check(StreamingSeatRole.BindSeatAudioOrRefuse(grant, () => trace.Add("bind"), _ => trace.Add("refuse"),
                _ => trace.Add("log")), "bound audio continues");
            Check(trace.SequenceEqual(["bind"]), "bound audio never refuses or logs");
            trace.Clear();
        }

        Check(StreamingSeatRole.BindSeatAudioOrRefuse("session", () => throw new DllNotFoundException("grc_fmod"),
            _ => trace.Add("refuse"), detail =>
            {
                Check(detail.Contains("DllNotFoundException") && detail.Contains("grc_fmod"), "the log names its cause");
                trace.Add("log");
            }), "a seat whose track is for session clients alone goes on");
        Check(trace.SequenceEqual(["log"]), "it logs once and refuses nothing");

        trace.Clear();
        var bound = StreamingSeatRole.BindSeatAudioOrRefuse("gsw", () => throw new DllNotFoundException("grc_fmod"), detail =>
            StreamingSeatRole.ReportRefusalAndExit(detail, (code, reported, _) =>
            {
                Check(code == StreamingSeatRole.CaptureRefusedErrorCode, "refused binding uses the capture-refused code");
                Check(reported.Contains("audio binding refused") && reported.Contains("DllNotFoundException")
                    && reported.Contains("grc_fmod"), "refused binding names its cause");
                trace.Add("report");
                return Task.FromResult(true);
            }, () => trace.Add("exit"), _ => trace.Add("stderr")), _ => trace.Add("log"));
        Check(!bound, "refused binding stops the seat");
        Check(trace.SequenceEqual(["report", "exit"]), "refused binding reports to the host before exiting");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
