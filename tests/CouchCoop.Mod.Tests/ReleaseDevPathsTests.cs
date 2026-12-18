using System.Diagnostics;
using System.Reflection;
using CouchCoop.Mod.Audio;
using CouchCoop.Mod.Diagnostics;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using static TestAssert.InvalidOperation;

internal static class ReleaseDevPathsTests
{
    internal const string Verb = "release-dev-paths";
    internal const string ChildVerb = "release-dev-paths-child";

    internal static async Task RunAsync()
    {
        // The startup switches are cached on first use. Give this group its own process
        // so the same assertions also work in the full runner after other mod tests.
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("No test process executable.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(typeof(ReleaseDevPathsTests).Assembly.Location);
        }
        start.ArgumentList.Add(ChildVerb);
        start.Environment["COUCHCOOP_LAT_PROBE"] = "1";
        start.Environment["COUCHCOOP_HEADLESS_PROFILE"] = "1";
        start.Environment["COUCHCOOP_ROSTER_TRACE"] = "1";
        start.Environment["COUCHCOOP_AUDIO_DIAG"] = "1";
        start.Environment["COUCHCOOP_WIRE_METRICS"] = "1";
        start.Environment.Remove("COUCHCOOP_BG_BENCH");
        start.Environment.Remove("COUCHCOOP_SPINE_BENCH");

        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the dev-path test runner.");
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (TimeoutException)
        {
            child.Kill(entireProcessTree: true);
            throw;
        }
        Assert(child.ExitCode == 0, $"The dev-path test runner exited with code {child.ExitCode}.");
    }

    internal static async Task RunChildAsync()
    {
#if COUCHCOOP_DEV_PATHS
        const bool expected = true;
#else
        const bool expected = false;
#endif
        Assert(SeatLatProbe.Enabled == expected, "The latency probe gate follows the build with its switch set.");
        Assert(CouchCoopHeadlessCpuProfiler.Enabled == expected, "The CPU profiler gate follows the build with its switch set.");

        const BindingFlags privateStatic = BindingFlags.Static | BindingFlags.NonPublic;
        var rosterTrace = typeof(CouchCoopRosterObserver).GetField("TraceReads", privateStatic);
        Assert(expected ? rosterTrace?.GetValue(null) is true : rosterTrace is null,
            "Development can arm the roster trace and release omits its gate.");

        Assert(AudioDiagnostics.Enabled == expected && (AudioDiagnostics.ConnectionId() > 0) == expected,
            "The audio recorder follows the build with its switch set.");
        AudioHostServiceTests.DiagnosticCountersFollowTheBuild();
        Assert(SceneDeltaWireMetrics.Enabled == expected, "The wire recorder gate follows the build with its switch set.");

        await BrowserServerRouteTests.RunPerfReportRoutesAsync();
        Assert((typeof(CouchCoopBrowserServer).GetMethod("GeoclipRefusalHeaders", privateStatic) is not null) == expected,
            "The geoclip refusal-header builder is compiled only into the development build.");
        await GeoclipRouteTests.AssertRefusalHeaderAsync();
        RenderStreamPairingTests.EvidenceDirectoryFollowsBuild(expected);
        Console.WriteLine("release dev paths: 5 startup switches, 3 bench routes, the geoclip header and 13 render-stream evidence assertions passed");
    }
}
