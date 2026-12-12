using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using CouchCoop.Mod.Diagnostics;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    /// <summary>
    /// The host-side perf report routes answer the shared `perf-report/1` envelope
    /// (<see cref="PerfReport"/>), so a couch-coop number can be laid straight next to a godot-scene-web one:
    ///
    ///   GET /perf/scene-delta.json?scenario=&amp;label=&amp;windows=5&amp;arm=1&amp;reset=1
    ///       S9 — per-frame scene-delta wire bytes + upsert/removal counts from the live send path.
    ///       `arm=1` turns the recorder on (COUCHCOOP_WIRE_METRICS=1 does the same at startup), `reset=1`
    ///       clears the ring so the next window measures only what follows.
    ///   GET /perf/bg.json?scenario=&amp;label=
    ///       S10 — every /bg/ render this host actually performed (always recorded; a render is seconds-scale).
    ///       Each render carries its PHASE breakdown (Sts2RenderPhaseProfile): which parts held the Godot main
    ///       thread (the stall a player sees) versus parked on frames, the gate queue and disk.
    ///   GET /perf/bg-render.json?id=&amp;sizes=1920x1080,2520x1080&amp;formats=png,webp@0.85,jpg@0.9&amp;repeats=3&amp;warmups=1&amp;dump=1
    ///       S10 — the size and ENCODER comparison: renders at each requested size/codec with BOTH caches
    ///       bypassed. `formats` grammar is codec[@quality][:opaque] (png|webp|jpg; webp without a quality is
    ///       LOSSLESS; jpg is always opaque). `dump=1` also writes each candidate's encoded bytes next to the
    ///       resource cache, which is the only way to pixel-diff a lossy candidate against the PNG reference.
    ///       Gated behind COUCHCOOP_BG_BENCH=1, because it is one of the two routes here that make the game do
    ///       work it would not otherwise do (and at a size/codec the shipped policy never asks for).
    ///   GET /perf/spine.json?scenario=&amp;label=&amp;reset=1
    ///       Every /spines/ bake this host performed — the still bakes the mirror's default spineMode asks for,
    ///       and any animated clip — with the same phase breakdown.
    ///   GET /perf/spine-render.json?key=spine://…&amp;repeats=3&amp;warmups=1
    ///       The bake COMPARISON: re-bakes a spine key with its cache bypassed. Gated behind
    ///       COUCHCOOP_SPINE_BENCH=1.
    /// </summary>
    private async Task HandlePerfReportRequestAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        CancellationToken cancellationToken)
    {
        var scenario = request.QueryValues.TryGetValue("scenario", out var scenarioValue) && scenarioValue.Length > 0
            ? scenarioValue
            : "live-host";
        var label = request.QueryValues.TryGetValue("label", out var labelValue) && labelValue.Length > 0 ? labelValue : null;
        // `host` by default: these numbers come out of a running game on someone's machine, which is exactly
        // what the shared enum's `host` means (and neither `ci` nor `device`). A caller may override it, but
        // only with a value the shared validator accepts — silently emitting anything else would produce a
        // report that fails validation on this one field, whatever the metrics say.
        var envKind = request.QueryValues.TryGetValue("envKind", out var envKindValue) && envKindValue.Length > 0
            ? envKindValue
            : PerfReport.DefaultEnvKind();
        if (!PerfReport.IsValidEnvKind(envKind))
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.BadRequest,
                "invalid-env-kind",
                $"envKind must be one of {string.Join(", ", PerfReport.EnvKinds)} (got '{envKind}').",
                cancellationToken).ConfigureAwait(false);
            return;
        }

#if COUCHCOOP_DEV_PATHS
        if (string.Equals(request.Path, "/perf/scene-delta.json", StringComparison.Ordinal))
        {
            var arm = request.QueryValues.TryGetValue("arm", out var armValue) && armValue is "1" or "true";
            var disarm = request.QueryValues.TryGetValue("arm", out var offValue) && offValue is "0" or "false";
            var reset = request.QueryValues.TryGetValue("reset", out var resetValue) && resetValue is "1" or "true";
            var windows = request.QueryValues.TryGetValue("windows", out var windowsValue)
                && int.TryParse(windowsValue, out var parsedWindows)
                ? parsedWindows
                : 5;

            var samples = SceneDeltaWireMetrics.Snapshot();
            var wasArmed = SceneDeltaWireMetrics.Enabled;
            var report = SceneDeltaWireMetrics.BuildReport(
                scenario,
                samples,
                windows,
                envKind,
                label,
                cpuThrottle: null,
                extraParams: new JsonObject
                {
                    ["source"] = "live-send-path",
                    ["armedBefore"] = wasArmed,
                });

            if (arm)
            {
                SceneDeltaWireMetrics.Enabled = true;
            }
            else if (disarm)
            {
                SceneDeltaWireMetrics.Enabled = false;
            }

            if (reset)
            {
                SceneDeltaWireMetrics.Reset();
            }

            await WritePerfReportAsync(stream, report, cancellationToken).ConfigureAwait(false);
            return;
        }
#endif

        if (string.Equals(request.Path, "/perf/bg.json", StringComparison.Ordinal))
        {
            var reset = request.QueryValues.TryGetValue("reset", out var bgReset) && bgReset is "1" or "true";
            var report = StaticBackgroundRenderMetrics.BuildReport(
                scenario,
                StaticBackgroundRenderMetrics.Snapshot(),
                envKind,
                label,
                warmups: 0,
                extraParams: new JsonObject { ["source"] = "served-renders" });
            if (reset)
            {
                StaticBackgroundRenderMetrics.Reset();
            }

            await WritePerfReportAsync(stream, report, cancellationToken).ConfigureAwait(false);
            return;
        }

#if COUCHCOOP_DEV_PATHS
        if (string.Equals(request.Path, "/perf/bg-render.json", StringComparison.Ordinal))
        {
            await HandleStaticBackgroundBenchAsync(stream, request, scenario, label, envKind, cancellationToken)
                .ConfigureAwait(false);
            return;
        }
#endif

        if (string.Equals(request.Path, "/perf/spine.json", StringComparison.Ordinal))
        {
            var reset = request.QueryValues.TryGetValue("reset", out var spineReset) && spineReset is "1" or "true";
            var report = SpineBakeMetrics.BuildReport(
                scenario,
                SpineBakeMetrics.Snapshot(),
                envKind,
                label,
                warmups: 0,
                extraParams: new JsonObject { ["source"] = "served-bakes" });
            if (reset)
            {
                SpineBakeMetrics.Reset();
            }

            await WritePerfReportAsync(stream, report, cancellationToken).ConfigureAwait(false);
            return;
        }

#if COUCHCOOP_DEV_PATHS
        if (string.Equals(request.Path, "/perf/spine-render.json", StringComparison.Ordinal))
        {
            await HandleSpineBakeBenchAsync(stream, request, scenario, label, envKind, cancellationToken)
                .ConfigureAwait(false);
            return;
        }
#endif

        await HttpResponseWriter.WriteJsonErrorAsync(
            stream,
            HttpStatusCode.NotFound,
            "unknown-perf-report",
#if COUCHCOOP_DEV_PATHS
            "Known perf reports: /perf/scene-delta.json, /perf/bg.json, /perf/bg-render.json, /perf/spine.json, "
            + "/perf/spine-render.json.",
#else
            "Known perf reports: /perf/bg.json, /perf/spine.json.",
#endif
            cancellationToken).ConfigureAwait(false);
    }

#if COUCHCOOP_DEV_PATHS
    // The S10 size comparison. Renders `id` at each requested size `repeats` times (plus `warmups` discarded
    // renders per size, since the first render of a scene pays its resource loads), with the provider's memory
    // and disk caches bypassed in BOTH directions so a non-policy render can never be served to a real client.
    private async Task HandleStaticBackgroundBenchAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        string scenario,
        string? label,
        string envKind,
        CancellationToken cancellationToken)
    {
        if (!StaticBackgroundRenderMetrics.BenchEnabled)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.NotFound,
                "bg-bench-disabled",
                $"The /bg render bench is opt-in: start the host with {StaticBackgroundRenderMetrics.BenchEnvVar}=1.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (envelopeFactory is null)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.ServiceUnavailable,
                "runtime-unavailable",
                "The embedded spirectl runtime is not configured.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var id = request.QueryValues.TryGetValue("id", out var idValue) ? idValue.Trim() : string.Empty;
        // Default: the CURRENT published variant's background, so the bench prices the picture actually on
        // screen. Falls back to an explicit ?id= for a host that is not in a combat room.
        var published = CouchCoopStaticBackgroundTracker.Published;
        if (id.Length == 0 && published is not null)
        {
            id = CouchCoopStaticBackgroundProvider.TryParseBackgroundId(published.ScenePath) ?? string.Empty;
        }

        var sizes = StaticBackgroundRenderMetrics.TryParseSizes(
            request.QueryValues.TryGetValue("sizes", out var sizesValue) ? sizesValue : "1920x1080,2520x1080");
        // The shipped policy is lossless PNG with alpha; a bench may price any `codec[@quality][:opaque]`
        // candidate, because the encode is the biggest segment of every render and "would another encoder be
        // cheaper, and at what fidelity?" should be measured, not guessed.
        var formats = StaticBackgroundRenderMetrics.TryParseFormats(
            request.QueryValues.TryGetValue("formats", out var formatsValue)
                ? formatsValue
                : CouchCoopStaticBackgroundProvider.ShippedCodec.Label);
        if (id.Length == 0 || !CouchCoopStaticBackgroundProvider.IsValidBackgroundId(id) || sizes is null || formats is null)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.BadRequest,
                "invalid-bg-bench-request",
                "Usage: /perf/bg-render.json?id={background}&sizes=1920x1080,2520x1080"
                + "&formats=png,webp,webp@0.85,jpg@0.9,png:opaque&repeats=3&warmups=1&dump=1 "
                + "(formats grammar: codec[@quality][:opaque], codec one of "
                + $"{string.Join('/', StaticBackgroundRenderMetrics.BenchFormats)}, quality in (0,1]; "
                + "id defaults to the currently published background; formats defaults to "
                + CouchCoopStaticBackgroundProvider.ShippedCodec.Label + ", the shipped policy).",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var repeats = request.QueryValues.TryGetValue("repeats", out var repeatsValue)
            && int.TryParse(repeatsValue, out var parsedRepeats)
            ? Math.Clamp(parsedRepeats, 1, 20)
            : 3;
        var warmups = request.QueryValues.TryGetValue("warmups", out var warmupsValue)
            && int.TryParse(warmupsValue, out var parsedWarmups)
            ? Math.Clamp(parsedWarmups, 0, 5)
            : 1;
        var dump = request.QueryValues.TryGetValue("dump", out var dumpValue) && dumpValue is "1" or "true";

        var backgrounds = StaticBackgroundProvider(envelopeFactory);

        // The mounted layer set of the published variant when it is the id being benched — the same input the
        // served render uses, so the bench prices the same picture rather than a discovery-order stand-in.
        var layerPaths = published is not null
            && string.Equals(CouchCoopStaticBackgroundProvider.TryParseBackgroundId(published.ScenePath), id, StringComparison.Ordinal)
            ? published.LayerPaths
            : null;

        // `dump=1` artifacts land beside the resource cache, never inside it — a bench render must not be
        // reachable as a cache entry. The filename is built from values this method already validated (the
        // background id, a parsed size, a parsed codec), never from raw query text. The root comes from the
        // CACHE's own resolved path, not the constructor argument: the host usually passes null there and lets
        // SpirectlAssetBinaryCache resolve COUCHCOOP_CACHE_ROOT / the game data dir itself.
        var dumpRoot = new SpirectlAssetBinaryCache(resourceCacheRoot).RootPath is { Length: > 0 } cacheRoot
            ? Path.Combine(cacheRoot, "..", "bench-dumps")
            : null;
        var measured = new List<StaticBackgroundRenderMetrics.Sample>();
        var dumped = new JsonArray();
        foreach (var (width, height) in sizes)
        {
            foreach (var format in formats)
            {
                for (var i = 0; i < warmups + repeats; i++)
                {
                    // Only the LAST repeat of a candidate dumps: every repeat of the same (size, codec) encodes
                    // the same picture the same way, so writing all of them would just rewrite one file N times.
                    var dumpPath = dump && dumpRoot is not null && i == warmups + repeats - 1
                        ? Path.GetFullPath(Path.Combine(
                            dumpRoot,
                            $"{id}-{width}x{height}-{format.FileLabel}.{format.FileExtension}"))
                        : null;
                    var samples = await backgrounds
                        .MeasureRenderAsync(id, layerPaths, width, height, format, dumpPath, cancellationToken)
                        .ConfigureAwait(false);
                    if (dumpPath is not null)
                    {
                        dumped.Add(dumpPath);
                    }

                    if (i >= warmups)
                    {
                        measured.AddRange(samples);
                    }
                }
            }
        }

        var parameters = new JsonObject
        {
            ["source"] = "bench-render",
            ["id"] = id,
            ["repeats"] = repeats,
            ["sizes"] = new JsonArray([.. sizes.Select(s => (JsonNode)JsonValue.Create(StaticBackgroundRenderMetrics.SizeKey(s.Width, s.Height)))]),
            ["formats"] = new JsonArray([.. formats.Select(format => (JsonNode)JsonValue.Create(format.Label))]),
            ["layerPaths"] = layerPaths?.Count ?? 0,
        };
        if (dump)
        {
            // The paths ARE the evidence for any fidelity claim made from this run, so the report names them
            // rather than leaving the reader to reconstruct where they went.
            parameters["dumps"] = dumped;
        }

        var report = StaticBackgroundRenderMetrics.BuildReport(
            scenario,
            measured,
            envKind,
            label,
            warmups,
            parameters);

        await WritePerfReportAsync(stream, report, cancellationToken).ConfigureAwait(false);
    }

    // The spine-bake bench. Re-bakes ONE spine:// key `repeats` times with its cache bypassed in both
    // directions, so the phase breakdown describes a cold bake rather than a disk read. Same doctrine as the
    // background bench: opt-in, and nothing it produces is served or stored.
    private async Task HandleSpineBakeBenchAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        string scenario,
        string? label,
        string envKind,
        CancellationToken cancellationToken)
    {
        if (!SpineBakeMetrics.BenchEnabled)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.NotFound,
                "spine-bench-disabled",
                $"The /spines bake bench is opt-in: start the host with {SpineBakeMetrics.BenchEnvVar}=1.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (envelopeFactory is null)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.ServiceUnavailable,
                "runtime-unavailable",
                "The embedded spirectl runtime is not configured.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        // Built exactly as the /spines/ route builds it, so a benched bake goes through the same admission
        // budget the served ones do (a bench that skipped it would price a bake nobody can actually get).
        _spineClips ??= new CouchCoopSpineClipProvider(
            envelopeFactory.RuntimeHost.Assets,
            new SpirectlAssetBinaryCache(resourceCacheRoot),
            _log,
            () => SpineBakeBudget.CountGameInstances(
                _headlessManager?.CountLiveSeatProcesses(),
                Environment.GetEnvironmentVariable("COUCHCOOP_HEADLESS_SLOT")));

        var key = request.QueryValues.TryGetValue("key", out var keyValue) ? keyValue.Trim() : string.Empty;
        if (!key.StartsWith("spine://", StringComparison.Ordinal))
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.BadRequest,
                "invalid-spine-bench-request",
                "Usage: /perf/spine-render.json?key=spine://<scene>?node=…&anim=…&…&repeats=3&warmups=1 "
                + "(the key is the same one /spines/ serves; take one from /perf/spine.json).",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var repeats = request.QueryValues.TryGetValue("repeats", out var repeatsValue)
            && int.TryParse(repeatsValue, out var parsedRepeats)
            ? Math.Clamp(parsedRepeats, 1, 20)
            : 3;
        var warmups = request.QueryValues.TryGetValue("warmups", out var warmupsValue)
            && int.TryParse(warmupsValue, out var parsedWarmups)
            ? Math.Clamp(parsedWarmups, 0, 5)
            : 1;

        var measured = new List<SpineBakeMetrics.Sample>();
        for (var i = 0; i < warmups + repeats; i++)
        {
            var samples = await _spineClips.MeasureBakeAsync(key, cancellationToken).ConfigureAwait(false);
            if (i >= warmups)
            {
                measured.AddRange(samples);
            }
        }

        var report = SpineBakeMetrics.BuildReport(
            scenario,
            measured,
            envKind,
            label,
            warmups,
            new JsonObject
            {
                ["source"] = "bench-bake",
                ["key"] = key,
                ["repeats"] = repeats,
            });

        await WritePerfReportAsync(stream, report, cancellationToken).ConfigureAwait(false);
    }
#endif

    private static Task WritePerfReportAsync(Stream stream, JsonObject report, CancellationToken cancellationToken)
        => HttpResponseWriter.WriteBytesAsync(
            stream,
            200,
            "OK",
            Encoding.UTF8.GetBytes(PerfReport.ToJson(report)),
            "application/json",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Cache-Control"] = "no-store" },
            cancellationToken);
}
