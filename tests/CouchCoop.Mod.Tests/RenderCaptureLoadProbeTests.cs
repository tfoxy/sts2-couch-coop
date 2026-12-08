using System.Diagnostics;
using CouchCoop.Mod.Diagnostics;
using CouchCoop.Mod.Session;

internal static class RenderCaptureLoadProbeTests
{
    private const string Extension = "/capture/render_stream_capture.gdextension";
    private const string Descriptor = "[libraries]\nwindows.x86_64 = \"windows/render_stream_capture.dll\"";
    private static int _assertions;

    internal static RenderCaptureLoadProbe NoNativeProbe()
        => new(false, _ => throw new Exception("unexpected native probe"), _ => throw new Exception("unexpected descriptor read"));

    internal static void Run()
    {
        MemoizesEachNativeImage();
        BlocksSeatsOnlyAtLaunch();
        WindowedHostProbesOnlyAtFirstUse();
        NetModuleRefusalKeepsWebSocketStreaming();
        Console.WriteLine($"render-capture load probe: {_assertions} passed.");
    }

    private static void MemoizesEachNativeImage()
    {
        var calls = new List<string>();
        var probe = new RenderCaptureLoadProbe(true, path => { calls.Add(path); return path.EndsWith("blocked.dll") ? 4551 : null; }, _ => Descriptor);
        Parallel.For(0, 20, _ => probe.LibraryRefusal("/capture/blocked.dll"));
        Check(calls.Count == 1, "concurrent failures map the image once");
        Check(probe.LibraryRefusal("/capture/ok.dll") is null && probe.LibraryRefusal("/capture/ok.dll") is null,
            "success is also memoized");
        Check(calls.Count == 2, "each path has its own result");
        Check(probe.LibraryRefusal("/CAPTURE/BLOCKED.DLL")!.Contains("4551", StringComparison.Ordinal)
            && calls.Count == 2, "Windows path casing reuses the cached refusal");
        Check(probe.BlockedReason is null, "an optional image refusal does not block capture");
        var nonWindows = new RenderCaptureLoadProbe(false, _ => throw new Exception(), _ => throw new Exception());
        Check(nonWindows.CaptureRefusal(Extension) is null && nonWindows.LibraryRefusal("unused") is null,
            "non-Windows never reads or maps a native image");
        foreach (var (code, text) in new[] { (4551, "Application Control"), (1260, "group policy"),
                     (577, "signature"), (225, "virus"), (123, "Windows error 123") })
            Check(RenderCaptureLoadProbe.WindowsError(code).Contains(text, StringComparison.Ordinal), "readable Windows error " + code);
    }

    private static void BlocksSeatsOnlyAtLaunch()
    {
        var calls = new List<string>();
        var probe = new RenderCaptureLoadProbe(true, path => { calls.Add(path); return 4551; }, _ => Descriptor);
        var resolved = RenderCaptureAvailability.Resolve(Extension, null, "windows", "x86_64", _ => Descriptor,
            _ => true, _ => ["/capture/abi-table.test-rendering-server"], () => new(1, 2, null));
        Check(resolved.Config is not null && calls.Count == 0, "resolving configuration does not probe");
        using var manager = Manager(resolved.Config!, probe);
        Check(calls.Count == 0 && manager.RenderStreamUnavailableReason is null, "manager construction does not probe");
        var psi = new ProcessStartInfo();
        StreamingSeatLaunch.ClearInherited(psi);
        manager.ApplyStreamingSeatLocked(1, psi, "/unused");
        Check(!psi.Environment.ContainsKey(StreamingSeatRole.EnvironmentVariable), "blocked capture launches a classic seat");
        Check(manager.RenderStreamLanOffer(null) is null, "blocked capture has no offer");
        Check(manager.RenderStreamUnavailableReason == "native-load-blocked", "blocked capture has its own reason code");
        manager.ApplyStreamingSeatLocked(2, new ProcessStartInfo(), "/unused");
        Check(calls.SequenceEqual([Path.GetFullPath("/capture/windows/render_stream_capture.dll")]),
            "probe selects the descriptor's Windows library only once");
        Check(probe.BlockedReason!.Contains("4551", StringComparison.Ordinal), "sticky reason retains the Windows refusal");
    }

    private static void WindowedHostProbesOnlyAtFirstUse()
    {
        var probes = 0;
        var loads = 0;
        var probe = new RenderCaptureLoadProbe(true, _ => { probes++; return 4551; }, _ => Descriptor);
        var outcome = RenderStreamSelf.StartHostCapture(false, false,
            () => new(new(Extension, "/capture/calibration"), null), _ => { },
            _ => { loads++; return new(true, "Ok"); }, probe);
        Check(probes == 0 && loads == 0, "preparing the host does not touch the DLL");
        var failure = outcome.Deferred!.EnsureLoaded();
        Check(failure!.Contains("Application Control", StringComparison.Ordinal), "first use returns the policy reason");
        Check(probes == 1 && loads == 0, "blocked image never reaches LoadExtension");
        Check(outcome.Deferred.EnsureLoaded() == failure && probes == 1, "later uses keep the refusal without another map");
        using var manager = Manager(new(Extension, "/capture/calibration"), probe);
        Check(manager.RenderStreamLanOffer(null) is null && manager.RenderStreamUnavailableReason == "native-load-blocked",
            "host refusal also disables seat offers");
    }

    private static void NetModuleRefusalKeepsWebSocketStreaming()
    {
        var directory = Path.Combine(Path.GetTempPath(), "couch-load-probe-" + Guid.NewGuid().ToString("N"));
        var probes = new List<string>();
        var probe = new RenderCaptureLoadProbe(true, path => { probes.Add(path); return path.EndsWith("net.dll") ? 1260 : null; }, _ => Descriptor);
        using var manager = Manager(new(Extension, "/capture/calibration", NetModule: "/capture/net.dll"), probe);
        manager.StreamingSeatLanContext = () => new([], null, null, null);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var psi = new ProcessStartInfo();
                StreamingSeatLaunch.ClearInherited(psi);
                manager.ApplyStreamingSeatLocked(1, psi, directory);
                Check(psi.Environment[StreamingSeatRole.EnvironmentVariable] == "1", "net refusal keeps the streaming role");
                Check(psi.Environment["GRC_LIVE_CARRIERS"] == "ws" && !psi.Environment.ContainsKey("GRC_LIVE_NET_MODULE"),
                    "net refusal advertises only ws");
            }
            Check(probes.Count == 2, "capture and net module are each mapped once");
            Check(manager.RenderStreamUnavailableReason is null && probe.BlockedReason is null, "net refusal never disables streaming");
            Check(manager.RenderStreamLanOffer(null) == (false, false, true), "offer drops WebTransport after net refusal");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    // Hubs on free ports, not the slots' fixed band ports: a running game may hold those.
    private static HeadlessClientManager Manager(StreamingSeatLaunch.Config config, RenderCaptureLoadProbe probe)
        => new(_ => null, streamingConfig: config, captureLoadProbe: probe, registerProcessExit: false)
        {
            StreamingHubPortForSlot = _ => TestPorts.ReserveEphemeralPort(System.Net.IPAddress.Any),
        };

    private static void Check(bool condition, string message)
    {
        _assertions++;
        if (!condition) throw new Exception(message);
    }
}
