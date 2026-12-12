using System.Text.Json;
using CouchCoop.Mod.Diagnostics;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using Spirectl.Sts2.Core.SceneInspection;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    internal static async Task RunPerfReportRoutesAsync()
    {
        using var root = new TempStaticRoot();
        await AssertPerfReportRoutesAsync(root.Path);
    }

    // Performance report routes. What is checkable WITHOUT a live game is everything except the wall time of a
    // real Godot render: that the routes answer the shared perf-report/1 envelope, that arming the wire
    // recorder makes the live send path record real frames, that the /bg measurement route is opt-in, and —
    // the one that actually matters for a 1920-vs-2520 comparison — that the requested size reaches the
    // embeddable render seam and that the measurement bypasses BOTH caches (a non-policy render must never be
    // served or stored under a policy key). The render TIME itself needs a running host; see /perf/bg.json.
    private static async Task AssertPerfReportRoutesAsync(string staticRoot)
    {
        CouchCoopStaticBackgroundTracker.ResetForTest();
#if COUCHCOOP_DEV_PATHS
        SceneDeltaWireMetrics.Enabled = false;
        SceneDeltaWireMetrics.Reset();
#endif
        StaticBackgroundRenderMetrics.Reset();
        try
        {
            using var cacheRoot = new TempResourceCacheRoot();
            var resourceCache = Path.Combine(cacheRoot.Path, "resources");
            var dumps = Path.Combine(resourceCache, "bench-dumps");
            var runtime = new RecordingSpirectlRuntime();
            var envelopeFactory = runtime.NewEnvelopeFactory();
            await using var server = new CouchCoopBrowserServer(
                new StaticSpaFileProvider(staticRoot),
                new CapturingAssetAdapter(),
                envelopeFactory,
                resourceCacheRoot: resourceCache, hostBrowserAccess: new TestHostBrowserAccess());
            var baseUri = await server.StartAsync();

            var unknown = await GetAsync(baseUri, "/perf/nope.json");
            Expect(unknown.StatusLine.Contains("404 NotFound", StringComparison.Ordinal), "an unknown perf report is a 404");
            Expect(unknown.Body.Contains("unknown-perf-report", StringComparison.Ordinal), "the unknown-report failure is structured");

#if COUCHCOOP_DEV_PATHS
            // ---- Wire report: arm, serialize real deltas through the real send path, report ---------------------------
            var armed = await GetAsync(baseUri, "/perf/scene-delta.json?arm=1&reset=1&scenario=route-test");
            Expect(armed.StatusLine.Contains("200 OK", StringComparison.Ordinal), "the scene-delta report answers 200");
            Expect(SceneDeltaWireMetrics.Enabled, "?arm=1 arms the wire recorder");
            using (var armedDoc = JsonDocument.Parse(armed.Body))
            {
                var root = armedDoc.RootElement;
                Expect(root.GetProperty("schema").GetString() == "perf-report/1", "the report carries the shared schema");
                Expect(root.GetProperty("profile").GetString() == "wire-payload", "the scene-delta report is the wire-payload profile");
                Expect(root.GetProperty("repo").GetString() == "sts2-couch-coop", "the report names this repo");
                Expect(root.GetProperty("scenario").GetString() == "route-test", "?scenario rides the envelope");
            }

            // Three frames through the REAL serializer (this is the instrumented path, not a stub).
            var node = new RuntimeSceneNodeDelta(
                Id: "n1", ParentId: null, Name: "Root", NodeType: "Control", Rect: null,
                Visible: true, Opacity: 1, ZIndex: null, Rotation: 0, Texture: null, NinePatch: false, Text: null);
            var bytes = 0;
            for (var i = 0; i < 3; i++)
            {
                bytes = BrowserSceneDeltaMessage
                    .Serialize(new RuntimeSceneDelta(false, "run", "screen:run:live", [node], [], ["n1"]))
                    .Length;
            }

            var measured = await GetAsync(baseUri, "/perf/scene-delta.json?windows=1&arm=0");
            using (var measuredDoc = JsonDocument.Parse(measured.Body))
            {
                var metrics = measuredDoc.RootElement.GetProperty("metrics");
                Expect(metrics.GetProperty("frames").GetInt32() == 3, "every serialized frame was recorded");
                Expect(
                    metrics.GetProperty("wireBytes").GetProperty("p50").GetInt32() == bytes,
                    "the reported wire bytes ARE the produced message length");
                Expect(metrics.GetProperty("upsertCount").GetProperty("p50").GetInt32() == 1, "upserts per frame");
                Expect(
                    metrics.GetProperty("orderedIdsBytes").GetProperty("p50").GetInt32() > 0,
                    "the order array's byte share is attributed");
                Expect(measuredDoc.RootElement.GetProperty("runs").GetArrayLength() >= 1, "runs is never empty");
            }

            Expect(!SceneDeltaWireMetrics.Enabled, "?arm=0 disarms the recorder again");

            // ---- The /bg render report + the opt-in size comparison --------------------------------------
            var benchOff = await GetAsync(baseUri, "/perf/bg-render.json?id=underdocks");
            Expect(benchOff.StatusLine.Contains("404 NotFound", StringComparison.Ordinal), "the bg render bench is OFF by default");
            Expect(benchOff.Body.Contains("bg-bench-disabled", StringComparison.Ordinal), "the disabled bench says how to enable itself");

            Environment.SetEnvironmentVariable(StaticBackgroundRenderMetrics.BenchEnvVar, "1");
            try
            {
                var malformed = await GetAsync(baseUri, "/perf/bg-render.json?id=underdocks&sizes=1920");
                Expect(malformed.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "a malformed size list is rejected, not silently dropped");

                StaticBackgroundRenderMetrics.Reset();
                var callsBefore = runtime.Calls.Count(call => call == "Assets.GetAsset");
                var bench = await GetAsync(
                    baseUri,
                    "/perf/bg-render.json?id=underdocks&sizes=1920x1080,2520x1080&repeats=2&warmups=1&scenario=static-background-render");
                Expect(bench.StatusLine.Contains("200 OK", StringComparison.Ordinal), "the bg render bench answers 200");
                var calls = runtime.Calls.Count(call => call == "Assets.GetAsset") - callsBefore;
                Expect(calls == 6, $"2 sizes x (1 warmup + 2 repeats) renders reached the seam, cache bypassed both ways (got {calls})");

                using var benchDoc = JsonDocument.Parse(bench.Body);
                var benchRoot = benchDoc.RootElement;
                Expect(benchRoot.GetProperty("profile").GetString() == "asset-render", "the bg report is the asset-render profile");
                Expect(benchRoot.GetProperty("scenario").GetString() == "static-background-render", "?scenario rides the envelope");
                Expect(benchRoot.GetProperty("warmups").GetInt32() == 1, "warmups are reported, not folded into the repeats");
                var benchMetrics = benchRoot.GetProperty("metrics");
                Expect(benchMetrics.TryGetProperty("1920x1080", out _), "the report has a metric block per requested size");
                Expect(benchMetrics.TryGetProperty("2520x1080", out _), "…including the shipped policy size");
                Expect(
                    benchMetrics.GetProperty("1920x1080").GetProperty("renders").GetInt32() == 2,
                    "the warmup render is excluded from the reported repeats");
                Expect(benchRoot.GetProperty("runs").GetArrayLength() == 4, "runs carries every measured render");
                Expect(
                    benchRoot.GetProperty("params").GetProperty("policyWidthPx").GetInt32() == CouchCoopStaticBackgroundProvider.RenderWidthPx,
                    "the envelope records the shipped policy size the comparison is against");

                // The point of the whole exercise: the requested size actually reached the render seam.
                Expect(runtime.LastAssetRequest is { RenderWidth: 2520, RenderHeight: 1080 }, "the last benched size reached the embeddable seam");

                // ---- The codec[@quality][:opaque] candidate grammar --------------------------------------
                var badCodec = await GetAsync(baseUri, "/perf/bg-render.json?id=underdocks&sizes=1920x1080&formats=avif");
                Expect(badCodec.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "an unsupported codec is rejected, not silently rendered as png");
                var badQuality = await GetAsync(baseUri, "/perf/bg-render.json?id=underdocks&sizes=1920x1080&formats=webp@85");
                Expect(badQuality.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "a quality outside (0,1] is rejected rather than quietly measured as lossless");

                StaticBackgroundRenderMetrics.Reset();
                var shippedLabel = CouchCoopStaticBackgroundProvider.ShippedCodec.Label;
                var codecBench = await GetAsync(
                    baseUri,
                    $"/perf/bg-render.json?id=underdocks&sizes=1920x1080&formats={shippedLabel},png,webp@0.85:opaque&repeats=1&warmups=0&dump=1");
                Expect(codecBench.StatusLine.Contains("200 OK", StringComparison.Ordinal), "a codec matrix answers 200");
                // The encode knobs must reach the SEAM, not just the report: a bench that labels a row
                // "webp@0.85" while rendering lossless png is a table of fiction.
                Expect(
                    runtime.LastAssetRequest is { Format: "webp", ImageOpaque: true }
                    && runtime.LastAssetRequest.ImageQuality is { } benchedQuality
                    && Math.Abs(benchedQuality - 0.85f) < 1e-6,
                    "the codec, quality and opacity all reached the embeddable seam");

                using (var codecDoc = JsonDocument.Parse(codecBench.Body))
                {
                    var codecMetrics = codecDoc.RootElement.GetProperty("metrics");
                    Expect(codecMetrics.TryGetProperty("1920x1080", out _), "the shipped-policy candidate keeps the bare size key");
                    Expect(
                        codecMetrics.TryGetProperty("1920x1080:png", out _),
                        "…png is now an ordinary candidate and gets its own block");
                    Expect(
                        codecMetrics.TryGetProperty("1920x1080:webp@0.85:opaque", out _),
                        "…and the lossy candidate gets its own labelled block instead of averaging in");
                    Expect(Directory.GetFiles(dumps).Length == 3, "dump=1 writes one file per encode candidate");
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(StaticBackgroundRenderMetrics.BenchEnvVar, null);
            }
#else
            string[] switches = ["COUCHCOOP_BG_BENCH", "COUCHCOOP_SPINE_BENCH", "COUCHCOOP_WIRE_METRICS"];
            var previous = switches.Select(Environment.GetEnvironmentVariable).ToArray();
            try
            {
                foreach (var name in switches) Environment.SetEnvironmentVariable(name, "1");
                foreach (var path in new[]
                {
                    "/perf/bg-render.json?id=underdocks&sizes=1920x1080&repeats=1&warmups=0&dump=1",
                    "/perf/spine-render.json?key=spine://scenes/x.tscn?anim=idle&repeats=1&warmups=0",
                    "/perf/scene-delta.json?arm=1&reset=1",
                })
                {
                    var response = await GetAsync(baseUri, path);
                    Expect(response.StatusLine == unknown.StatusLine && response.Body == unknown.Body,
                        $"release treats {path} as an unknown report");
                }

                Expect(!SceneDeltaWireMetrics.Enabled, "the release wire recorder cannot be armed");
                Expect(runtime.LastAssetRequest is null && !Directory.Exists(dumps),
                    "release bench requests never render, bake or dump assets");
                Expect(typeof(CouchCoopSpineClipProvider).GetMethod("MeasureBakeAsync") is null,
                    "the cache-bypassing bake entry point is absent in release");
            }
            finally
            {
                for (var i = 0; i < switches.Length; i++)
                    Environment.SetEnvironmentVariable(switches[i], previous[i]);
            }
#endif

            // …and nothing the bench rendered may be served afterwards: the /bg route still renders its own.
            var served = await GetRawAsync(baseUri, "/bg/underdocks?v=1");
            Expect(served.StatusLine.Contains("200 OK", StringComparison.Ordinal), "the real /bg route still serves");
            Expect(
                served.Headers.TryGetValue("X-Cache", out var servedStatus) && servedStatus == "miss",
                "the bench populated NO cache entry — the served render is still a fresh miss");
            Expect(runtime.LastAssetRequest is { RenderWidth: 2520, RenderHeight: 1080 }, "the served render is still the fixed policy size");

            var bgReport = await GetAsync(baseUri, "/perf/bg.json?scenario=served-renders");
            using (var bgDoc = JsonDocument.Parse(bgReport.Body))
            {
                var bgRoot = bgDoc.RootElement;
                Expect(bgRoot.GetProperty("profile").GetString() == "asset-render", "the served-render report is the asset-render profile");
                Expect(bgRoot.GetProperty("runs").GetArrayLength() > 0, "the served renders are reported");
                Expect(
                    bgRoot.GetProperty("env").GetProperty("cpuThrottle").ValueKind == JsonValueKind.Null,
                    "a host-side report has no cpu throttle (null is legal for the non-browser profiles)");
                Expect(
                    bgRoot.GetProperty("params").TryGetProperty("phasedRenders", out _),
                    "the report says how many renders carry a phase breakdown, so an unphased one is visible as such");
            }

#if COUCHCOOP_DEV_PATHS
            // ---- the /spines bake report + its opt-in bench -----------------------------------------------
            var spineBenchOff = await GetAsync(baseUri, "/perf/spine-render.json?key=spine://scenes/x.tscn?anim=idle");
            Expect(spineBenchOff.StatusLine.Contains("404 NotFound", StringComparison.Ordinal), "the spine bake bench is OFF by default");
            Expect(spineBenchOff.Body.Contains("spine-bench-disabled", StringComparison.Ordinal), "the disabled bench says how to enable itself");

            Environment.SetEnvironmentVariable(SpineBakeMetrics.BenchEnvVar, "1");
            try
            {
                var notAKey = await GetAsync(baseUri, "/perf/spine-render.json?key=res://scenes/x.tscn");
                Expect(notAKey.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "a non-spine:// key is rejected rather than baked");

                const string spineKey = "spine://scenes/x.tscn?anim=idle";
                var callsBefore = runtime.Calls.Count(call => call == "Assets.GetAsset");
                var spineBench = await GetAsync(baseUri, $"/perf/spine-render.json?key={Uri.EscapeDataString(spineKey)}&repeats=2&warmups=0");
                Expect(spineBench.StatusLine.Contains("200 OK", StringComparison.Ordinal), "the spine bake bench answers 200");
                Expect(runtime.LastAssetRequest?.Key == spineKey &&
                    runtime.Calls.Count(call => call == "Assets.GetAsset") == callsBefore + 2,
                    "both spine bench bakes reach the asset renderer");
            }
            finally
            {
                Environment.SetEnvironmentVariable(SpineBakeMetrics.BenchEnvVar, null);
            }
#endif

            var spineReport = await GetAsync(baseUri, "/perf/spine.json?scenario=served-bakes");
            using (var spineDoc = JsonDocument.Parse(spineReport.Body))
            {
                var spineRoot = spineDoc.RootElement;
                Expect(spineRoot.GetProperty("profile").GetString() == "asset-render", "the bake report shares the background report's profile");
                Expect(spineRoot.GetProperty("scenario").GetString() == "served-bakes", "?scenario rides the envelope");
                Expect(spineRoot.GetProperty("metrics").TryGetProperty("failedBakes", out _), "failures are always reported, even with no bakes yet");
            }

            var unknownReport = await GetAsync(baseUri, "/perf/nope.json");
            Expect(unknownReport.Body.Contains("/perf/spine.json", StringComparison.Ordinal), "the route list names the new reports");
        }
        finally
        {
#if COUCHCOOP_DEV_PATHS
            SceneDeltaWireMetrics.Enabled = false;
            SceneDeltaWireMetrics.Reset();
#endif
            StaticBackgroundRenderMetrics.Reset();
            SpineBakeMetrics.Reset();
            CouchCoopStaticBackgroundTracker.ResetForTest();
        }
    }
}
