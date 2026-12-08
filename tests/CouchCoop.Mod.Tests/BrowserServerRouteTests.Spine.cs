using CouchCoop.Mod;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using Spirectl.Sts2.Core.Artifacts;
using Spirectl.Sts2.Core.Protocol;
using Spirectl.Sts2.Embedding;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    // The SpineClipWire binary format round-trips: header (magic/version/canvas/duration) + ascending
    // length-prefixed PNG frames carrying their placement (offset within the shared canvas). The frontend
    // reader (mirror/spineClip.ts) must mirror exactly what this writes.
    private static void AssertSpineClipWire()
    {
        var frames = new List<SpineClipFrame>
        {
            new(1, 3, 4, 2, 2, 33, [0xD, 0xE]),
            new(0, -1, 2, 5, 6, 33, [0xA, 0xB, 0xC]),
        };
        var blob = SpineClipWire.Serialize(frames, canvasWidth: 8, canvasHeight: 9, totalDurationMs: 66, localX: -1.5, localY: 2.25, localWidth: 8, localHeight: 9);
        Expect(blob.Length == SpineClipWire.HeaderSize + (SpineClipWire.FrameHeaderSize + 3) + (SpineClipWire.FrameHeaderSize + 2), "serialized clip length is header + per-frame (header + png)");
        Expect(blob[0] == (byte)'S' && blob[1] == (byte)'P' && blob[2] == (byte)'C' && blob[3] == (byte)'L', "clip starts with the SPCL magic");
        Expect(blob[4] == SpineClipWire.Version, "clip carries the wire version");

        var clip = SpineClipWire.Deserialize(blob);
        Expect(clip.CanvasWidth == 8 && clip.CanvasHeight == 9, "clip preserves the shared canvas size");
        Expect(clip.TotalDurationMs == 66, "clip preserves the total duration");
        Expect(Math.Abs(clip.LocalX - (-1.5)) < 1e-4 && Math.Abs(clip.LocalY - 2.25) < 1e-4, "clip preserves the node-local placement origin");
        Expect(Math.Abs(clip.LocalWidth - 8) < 1e-4 && Math.Abs(clip.LocalHeight - 9) < 1e-4, "clip preserves the node-local placement size");
        Expect(clip.Frames.Count == 2, "clip preserves the frame count");
        Expect(clip.Frames[0].Index == 0 && clip.Frames[1].Index == 1, "frames are ordered by ascending index");
        Expect(clip.Frames[0].OffsetX == -1 && clip.Frames[0].OffsetY == 2, "first frame preserves its signed placement offset");
        Expect(clip.Frames[0].Width == 5 && clip.Frames[0].Height == 6, "first frame preserves its cropped size");
        Expect(clip.Frames[0].EncodedImage is [0xA, 0xB, 0xC], "first frame preserves its encoded image bytes");
        Expect(clip.Frames[1].EncodedImage is [0xD, 0xE], "second frame preserves its encoded image bytes");

        var empty = SpineClipWire.Deserialize(SpineClipWire.Serialize([], 0, 0, 0));
        Expect(empty.Frames.Count == 0, "an empty clip round-trips to zero frames");

        var malformed = false;
        try
        {
            SpineClipWire.Deserialize([0x00, 0x01, 0x02, 0x03]);
        }
        catch (FormatException)
        {
            malformed = true;
        }

        Expect(malformed, "a stream without the SPCL header is rejected");
    }

    // The in-process clip producer: single-flight (concurrent requests for one key share ONE extraction),
    // write-through disk cache (the next request HITs), and a structured error for a frameless clip.
    private static async Task AssertSpineClipProviderAsync()
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "couchcoop-spine-clip-" + Guid.NewGuid().ToString("N"));
        try
        {
            var fake = new GatedSpineAssetProvider();
            var provider = new CouchCoopSpineClipProvider(fake, new SpirectlAssetBinaryCache(root));
            const string key = "spine://characters/ironclad/ironclad_visuals.tscn?anim=idle_loop";

            // Five concurrent requests for an uncached key. The extraction blocks until released, so all
            // five are in flight together — single-flight must collapse them onto ONE extraction.
            var concurrent = Enumerable.Range(0, 5).Select(_ => provider.GetClipAsync(key)).ToArray();
            Expect(await Task.Run(fake.WaitUntilEntered), "the shared extraction starts");
            Expect(fake.Calls == 1, "single-flight runs one extraction for five concurrent requests");
            fake.Release();
            var results = await Task.WhenAll(concurrent);
            Expect(fake.Calls == 1, "single-flight is still one extraction after all requests settle");
            Expect(results.All(result => result.Error is null && result.Blob is not null), "all concurrent clip requests succeed");
            Expect(results.All(result => result.CacheStatus == "MISS"), "concurrent uncached clip requests are served from the one MISS extraction");

            var rendered = SpineClipWire.Deserialize(results[0].Blob!);
            Expect(rendered.Frames.Count == 2, "the rendered clip carries the extracted frames");
            Expect(rendered.CanvasWidth == 8 && rendered.CanvasHeight == 8, "the rendered clip carries the shared canvas from the frame metadata");
            Expect(rendered.Frames[0].OffsetX == 1 && rendered.Frames[0].OffsetY == 2, "the rendered clip preserves per-frame placement through the embeddable seam");
            Expect(Math.Abs(rendered.LocalX - (-100)) < 1e-3 && Math.Abs(rendered.LocalWidth - 8) < 1e-3, "the rendered clip carries the node-local canvas placement from the payload");

            var hit = await provider.GetClipAsync(key);
            Expect(hit.Error is null && hit.CacheStatus == "HIT", "the cached clip is a HIT");
            Expect(hit.Blob!.SequenceEqual(results[0].Blob!), "the cached clip bytes match the rendered clip");
            Expect(fake.Calls == 1, "a cache HIT does not re-extract");

            var empty = await provider.GetClipAsync("spine://x/y.tscn?anim=empty");
            Expect(empty.Error?.Code == "empty-spine-clip", "a frameless clip is a structured empty-spine-clip error");
            Expect(empty.Blob is null, "a failed clip carries no body");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static async Task AssertSpinePrerenderAsync()
    {
        Expect(CouchCoopMod.IsSpinePrerenderRequested(["game", "--prerender-spines"]), "the exact spine prerender argument is detected");
        Expect(!CouchCoopMod.IsSpinePrerenderRequested(["--prerender-spines=true"]), "a similarly named argument is not detected");
        Expect(CouchCoopMod.IsSpinePrerenderEnvRequested("1"), "COUCHCOOP_PRERENDER_SPINES=1 triggers the warmup");
        Expect(!CouchCoopMod.IsSpinePrerenderEnvRequested(null), "an unset COUCHCOOP_PRERENDER_SPINES does not trigger the warmup");
        Expect(!CouchCoopMod.IsSpinePrerenderEnvRequested("0") && !CouchCoopMod.IsSpinePrerenderEnvRequested("true"), "only the exact value 1 triggers the warmup");

        var root = Path.Combine(Path.GetTempPath(), "couchcoop-spine-prerender-" + Guid.NewGuid().ToString("N"));
        try
        {
            var runtime = new RecordingSpirectlRuntime
            {
                SpineCatalog = SpineCatalogOperationResult.Success(
                    DataSourceKind.Live,
                    provisional: false,
                    scannedSceneCount: 3,
                    spineNodeCount: 2,
                    entries:
                    [
                        new SpineCatalogEntrySnapshot("res://scenes/a.tscn", "Visuals/Spine", "idle"),
                        new SpineCatalogEntrySnapshot("res://scenes/b.tscn", null, "broken")
                    ],
                    failures: [new SpineCatalogFailureSnapshot("res://scenes/bad.tscn", "scene-load-failed", "malformed")],
                    notes: [])
            };
            var logs = new List<string>();
            var host = new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime));
            var provider = new CouchCoopSpineClipProvider(host.Assets, new SpirectlAssetBinaryCache(root));
            var first = await new CouchCoopSpinePrerenderJob(host, provider, logs.Add).RunAsync();

            Expect(first.TotalClips == 2, "prerender summary counts catalog clips");
            Expect(first.SpineNodes == 2, "prerender summary counts distinct Spine nodes");
            Expect(first.CacheHits == 0 && first.RenderedClips == 1, "prerender renders one still per renderable entry");
            Expect(first.Failures == 2, "prerender continues after the discovery and still-render failures");
            Expect(logs.Any(log => log.StartsWith("COUCHCOOP_SPINE_PRERENDER ", StringComparison.Ordinal)), "prerender emits a final JSON summary");
            Expect(
                logs.Any(line => line.Contains("pass=Stills status=rendered", StringComparison.Ordinal))
                    && !logs.Any(line => line.Contains("pass=Clips", StringComparison.Ordinal)),
                "only the still pass reports progress");

            var second = await new CouchCoopSpinePrerenderJob(host, provider, logs.Add).RunAsync();
            Expect(second.CacheHits == 1 && second.RenderedClips == 0, "a second prerender skips the cached still");
            Expect(runtime.Calls.Count(call => call == "Assets.GetAsset") == 3, "cached prerender items avoid the second renderer call");

            // An independent cache root proves the one-pass contract from a cold cache.
            var staticLogs = new List<string>();
            {
                var stillsOnlyProvider = new CouchCoopSpineClipProvider(
                    host.Assets,
                    new SpirectlAssetBinaryCache(Path.Combine(root, "static-belt")));
                var stillsOnly = await new CouchCoopSpinePrerenderJob(host, stillsOnlyProvider, staticLogs.Add).RunAsync();
                Expect(stillsOnly.Status == "complete", "the default (stills-only) prerender completes");
                Expect(stillsOnly.TotalClips == 2, "the default run still discovers the whole catalog");
                Expect(
                    stillsOnly.RenderedClips == 1 && stillsOnly.CacheHits == 0,
                    "the default run bakes ONE still per renderable entry and no animated clip");
                Expect(
                    stillsOnly.Failures == 2,
                    "the broken entry fails ONCE under the default (one pass), plus the discovery failure");
                Expect(
                    staticLogs.Any(line => line.Contains("pass=Stills status=rendered", StringComparison.Ordinal)),
                    "the default run reports its stills pass");
                Expect(
                    !staticLogs.Any(line => line.Contains("pass=Clips", StringComparison.Ordinal)),
                    "the default run never enters the Clips pass at all");
            }

            // Cancelled: a run whose token is already cancelled winds down as "cancelled" but still emits its
            // final JSON summary line (captured via the ctor log Action).
            var cancelledLogs = new List<string>();
            var cancelled = await new CouchCoopSpinePrerenderJob(host, provider, cancelledLogs.Add)
                .RunAsync(new CancellationToken(canceled: true));
            Expect(cancelled.Status == "cancelled", "a pre-cancelled prerender run reports cancelled");
            Expect(
                cancelledLogs.Any(line => line.StartsWith("COUCHCOOP_SPINE_PRERENDER ", StringComparison.Ordinal)),
                "a cancelled run still emits its final JSON summary");

            // Failed: an exception thrown while scanning the Spine catalog aborts the whole run before any clip
            // is rendered, so the summary is "failed" with a single failure tallied.
            var failedRuntime = new RecordingSpirectlRuntime
            {
                SpineCatalogException = new InvalidOperationException("catalog probe failed")
            };
            var failedHost = new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(failedRuntime, failedRuntime, failedRuntime, failedRuntime, failedRuntime, failedRuntime, failedRuntime, failedRuntime, failedRuntime));
            var failedProvider = new CouchCoopSpineClipProvider(failedHost.Assets, new SpirectlAssetBinaryCache(root));
            var failed = await new CouchCoopSpinePrerenderJob(failedHost, failedProvider, new List<string>().Add).RunAsync();
            Expect(failed.Status == "failed", "a catalog scan exception yields a failed summary");
            Expect(failed.Failures == 1, "a catalog scan exception counts as a single failure");

            // Rendered-cache-write-failed: point the cache at a namespace root whose parent is a regular FILE, so
            // TryWriteAsync's Directory.CreateDirectory throws IOException (returning false). The clip still
            // renders, so it counts as rendered AND as a cache-write failure, and logs the distinct status.
            Directory.CreateDirectory(root);
            var blockingFile = Path.Combine(root, "cache-blocking-file-" + Guid.NewGuid().ToString("N"));
            await File.WriteAllTextAsync(blockingFile, "regular file where a cache directory would go");
            var writeFailRuntime = new RecordingSpirectlRuntime
            {
                SpineCatalog = SpineCatalogOperationResult.Success(
                    DataSourceKind.Live,
                    provisional: false,
                    scannedSceneCount: 1,
                    spineNodeCount: 1,
                    entries: [new SpineCatalogEntrySnapshot("res://scenes/a.tscn", null, "idle")],
                    failures: [],
                    notes: [])
            };
            var writeFailHost = new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(writeFailRuntime, writeFailRuntime, writeFailRuntime, writeFailRuntime, writeFailRuntime, writeFailRuntime, writeFailRuntime, writeFailRuntime, writeFailRuntime));
            var writeFailProvider = new CouchCoopSpineClipProvider(writeFailHost.Assets, new SpirectlAssetBinaryCache(blockingFile));
            var writeFailLogs = new List<string>();
            var writeFail = await new CouchCoopSpinePrerenderJob(writeFailHost, writeFailProvider, writeFailLogs.Add).RunAsync();
            Expect(writeFail.RenderedClips == 1, "an entry whose cache write fails still counts as rendered");
            Expect(writeFail.CacheWriteFailures == 1, "a failed cache write is tallied separately");
            Expect(
                writeFailLogs.Any(line => line.Contains("status=rendered-cache-write-failed", StringComparison.Ordinal)),
                "a cache-write failure is logged with the rendered-cache-write-failed status");

            AssertBuildSpineKeyEdges();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    // Direct edge coverage for the canonical spine:// key builder shared by the /spines route and the warmup job.
    private static void AssertBuildSpineKeyEdges()
    {
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, "idle")
                == "spine://scenes/a.tscn?anim=idle&codec=webp&fps=15&q=85",
            "BuildSpineKey strips res:// and emits the no-node anim+policy key exactly");
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("  /scenes/a.tscn/  ", null, "  idle  ")
                == "spine://scenes/a.tscn?anim=idle&codec=webp&fps=15&q=85",
            "BuildSpineKey trims surrounding whitespace and slashes from the scene and anim");
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", "Visuals/Spine", "idle")
                == "spine://scenes/a.tscn?node=Visuals/Spine&anim=idle&codec=webp&fps=15&q=85",
            "BuildSpineKey emits node before anim before the size policy");
        // #14: the still tail is `&still=1&sf=<policy>` — `still=1` is the producer's selector, `sf` an OPAQUE
        // discriminator the producer ignores and the disk cache keys on, so bumping the STILL-FRAME policy (mid /
        // terminal-last sampling) invalidates stills alone and leaves every cached full clip valid.
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, null, still: true)
                == "spine://scenes/a.tscn?codec=webp&fps=15&q=85&still=1&sf=1",
            "BuildSpineKey permits a null anim for a still and appends the still tail");
        Expect(
            CouchCoopSpineClipProvider.StillSelector.StartsWith("&still=1", StringComparison.Ordinal),
            "the still tail still opens with the producer's own &still=1 selector");

        // WS-spine wire contract: absent skin/skel/v yield a BYTE-IDENTICAL key to the pre-contract form (zero
        // clip-cache invalidation) — the default-arg overload and an explicit-nulls call must match the base key.
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", "Visuals/Spine", "idle", still: false, skin: null, skel: null, retry: false)
                == "spine://scenes/a.tscn?node=Visuals/Spine&anim=idle&codec=webp&fps=15&q=85",
            "BuildSpineKey with null skin/skel/v is byte-identical to the base key (no invalidation)");
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", "Visuals/Spine", "idle", retry: false)
                == "spine://scenes/a.tscn?node=Visuals/Spine&anim=idle&codec=webp&fps=15&q=85",
            "BuildSpineKey omits retry when false (implicit v1 = the base key)");

        // #8 material discriminator: the shaded standalone-skeleton bake depends on runtime uniform values that are
        // NOT part of the (scene, node, anim, skin, skel) address, so `mat` must widen the key — and stay absent
        // (byte-identical) for the overwhelming majority of nodes, which carry no shader material at all.
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", "Visuals/Spine", "idle", mat: null)
                == "spine://scenes/a.tscn?node=Visuals/Spine&anim=idle&codec=webp&fps=15&q=85",
            "BuildSpineKey with a null mat is byte-identical to the base key (no invalidation)");
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, "idle", mat: "0123456789abcdef")
                != CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, "idle", mat: "fedcba9876543210"),
            "BuildSpineKey discriminates two different material signatures (the re-tint must re-bake)");

        // Selector ORDER (contract, FIXED): node → anim → skin → mat → skel → policy → v.
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, "idle", skin: "poisoned")
                == "spine://scenes/a.tscn?anim=idle&skin=poisoned&codec=webp&fps=15&q=85",
            "BuildSpineKey appends skin after anim, before the size policy");
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, "idle", skel: "res://x/y.tres")
                == "spine://scenes/a.tscn?anim=idle&skel=res://x/y.tres&codec=webp&fps=15&q=85",
            "BuildSpineKey appends skel after anim, before the size policy");
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, "idle", retry: true)
                == "spine://scenes/a.tscn?anim=idle&codec=webp&fps=15&q=85&retry=1",
            "BuildSpineKey appends v (>1) AFTER the size policy");
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, "idle", mat: "0123456789abcdef")
                == "spine://scenes/a.tscn?anim=idle&mat=0123456789abcdef&codec=webp&fps=15&q=85",
            "BuildSpineKey appends mat after skin, before skel and the size policy");
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", "Visuals/Spine", "idle", still: false, skin: "poisoned", skel: "res://x/y.tres", retry: true, mat: "0123456789abcdef")
                == "spine://scenes/a.tscn?node=Visuals/Spine&anim=idle&skin=poisoned&mat=0123456789abcdef&skel=res://x/y.tres&codec=webp&fps=15&q=85&retry=1",
            "BuildSpineKey emits the full node→anim→skin→mat→skel→policy→v order");

        // PAUSED-STILL TIME (`&t=`). Only a still carries it, only when the client pinned one, and it is
        // quantized to 2 decimals so a millisecond of drift can't mint a fresh bake per request. The closed
        // treasure chest is the case: the game freezes its "animation" clip at t=0, and without the pin the host's
        // mid-frame still heuristic renders a HALF-OPEN lid on a chest nobody has touched.
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/rooms/treasure_room.tscn", "Chest/ChestVisual", "animation", still: true, stillTimeSeconds: 0)
                == "spine://scenes/rooms/treasure_room.tscn?node=Chest/ChestVisual&anim=animation&codec=webp&fps=15&q=85&still=1&sf=1&t=0.00",
            "BuildSpineKey appends the paused-still time at the very end of the still tail");
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, "idle", still: true, stillTimeSeconds: null)
                == CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, "idle", still: true),
            "BuildSpineKey with no paused-still time is byte-identical to the pre-R10 still key (no invalidation)");
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, "idle", still: false, stillTimeSeconds: 1.5)
                == "spine://scenes/a.tscn?anim=idle&codec=webp&fps=15&q=85",
            "BuildSpineKey ignores a still time on an ANIMATED clip (only a collapsed still samples one time)");
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, "idle", still: true, stillTimeSeconds: 1.2301)
                == CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, "idle", still: true, stillTimeSeconds: 1.2344),
            "BuildSpineKey quantizes the paused-still time to 2 decimals (one cache entry, not one per millisecond)");
        Expect(
            CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, "idle", still: true, stillTimeSeconds: 0)
                != CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, "idle", still: true, stillTimeSeconds: 0.5),
            "BuildSpineKey discriminates two different paused times (the chest's closed vs open pose)");
        Expect(
            CouchCoopSpineClipProvider.FormatStillTime(0) == "0.00"
                && CouchCoopSpineClipProvider.FormatStillTime(1.239) == "1.24"
                && CouchCoopSpineClipProvider.FormatStillTime(null) is null
                && CouchCoopSpineClipProvider.FormatStillTime(-0.1) is null
                && CouchCoopSpineClipProvider.FormatStillTime(double.NaN) is null
                && CouchCoopSpineClipProvider.FormatStillTime(double.PositiveInfinity) is null
                && CouchCoopSpineClipProvider.FormatStillTime(10_000) is null,
            "FormatStillTime quantizes a sane value and rejects null/negative/NaN/infinite/out-of-range");

        Expect(
            ThrowsArgumentException(() => CouchCoopSpineClipProvider.BuildSpineKey("res://http://x", null, "idle")),
            "BuildSpineKey rejects a scene that still embeds a scheme after res:// is stripped");
        Expect(
            ThrowsArgumentException(() => CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, null, still: false)),
            "BuildSpineKey rejects a null anim when not a still");
        Expect(
            ThrowsArgumentException(() => CouchCoopSpineClipProvider.BuildSpineKey("res://scenes/a.tscn", null, "   ", still: false)),
            "BuildSpineKey rejects a whitespace anim when not a still");
    }

    private static bool ThrowsArgumentException(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    // The /spines/ route always mints the current still key from the readable path + selectors.
    private static async Task AssertSpineClipRoutesAsync(Uri baseUri, RecordingSpirectlRuntime runtime)
    {
        await AssertStaticSpineBeltRoutesAsync(baseUri, runtime);
    }

    // STATIC-SPINE BELT (the default). The host refuses to bake animated clips: every /spines request is minted as
    // the canonical STILL key instead. It is a degrade, not a rejection — a stale tab or the recon
    // view keeps getting a usable single frame — and it lands on exactly the key the prerender job bakes and the
    // still-first client already asks for, so one cache entry serves all of them.
    private static async Task AssertStaticSpineBeltRoutesAsync(Uri baseUri, RecordingSpirectlRuntime runtime)
    {

        const string stillKey =
            "spine://characters/ironclad/ironclad_visuals.tscn?anim=idle_loop&codec=webp&fps=15&q=85&still=1&sf=1";

        var animated = await GetRawAsync(baseUri, "/spines/characters/ironclad/ironclad_visuals.tscn?anim=idle_loop");
        Expect(animated.StatusLine.Contains("200 OK", StringComparison.Ordinal), "an animated spine request still succeeds under the belt");
        Expect(runtime.LastAssetRequest?.Key == stillKey, "the belt mints the STILL key for a request that asked for the animation");
        Expect(
            animated.Headers.TryGetValue("X-Cache", out var animatedCache) && animatedCache == "MISS",
            "the first belt request renders (cold cache)");

        // …and it is the SAME entry an explicit `&still=1` addresses, so the still-first client and a legacy
        // animated client share one bake rather than each getting their own.
        var explicitStill = await GetRawAsync(baseUri, "/spines/characters/ironclad/ironclad_visuals.tscn?anim=idle_loop&still=1");
        Expect(
            explicitStill.Headers.TryGetValue("X-Cache", out var stillCache) && stillCache == "HIT",
            "an explicit &still=1 request HITs the entry the degraded animated request just populated");
        Expect(explicitStill.Body.SequenceEqual(animated.Body), "…and streams byte-identical frames");

        // anim becomes OPTIONAL under the belt: `still` is forced BEFORE the anim check, so the request the old
        // code answered with a 400 now serves the extractor's default preview frame.
        var noAnim = await GetRawAsync(baseUri, "/spines/characters/ironclad/ironclad_visuals.tscn");
        Expect(noAnim.StatusLine.Contains("200 OK", StringComparison.Ordinal), "an anim-less request degrades to a still instead of a 400");
        Expect(
            runtime.LastAssetRequest?.Key
                == "spine://characters/ironclad/ironclad_visuals.tscn?codec=webp&fps=15&q=85&still=1&sf=1",
            "the anim-less still key omits anim and carries the still tail");

        // The belt only changes the still flag — a structurally invalid path is still a 400.
        var embeddedScheme = await GetRawAsync(baseUri, "/spines/spine%3A%2F%2Fx%2Fy.tscn?anim=idle_loop");
        Expect(
            embeddedScheme.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal),
            "the belt does not excuse a /spines path that embeds its own scheme");
    }

    // A SpineSprite clip asset seam whose extraction blocks on a gate, so a single-flight test can prove
    // that N concurrent requests collapse onto ONE extraction while it is genuinely in flight.
    private sealed class GatedSpineAssetProvider : ISpirectlAssetProvider
    {
        private readonly ManualResetEventSlim _entered = new(initialState: false);
        private readonly ManualResetEventSlim _release = new(initialState: false);
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public bool WaitUntilEntered() => _entered.Wait(TimeSpan.FromSeconds(5));

        public void Release() => _release.Set();

        public EmbeddableAssetResult GetAsset(EmbeddableAssetRequest request)
        {
            Interlocked.Increment(ref _calls);
            _entered.Set();
            _release.Wait(TimeSpan.FromSeconds(5));
            return BuildSpineClipResult(request);
        }

        public EmbeddableAssetBatchResult GetAssets(EmbeddableAssetBatchRequest request)
            => new("ok", [GetAsset(request.Requests[0])]);
    }

    // A two-frame Spine clip Timeline payload (frames carry their placement through the embeddable seam);
    // anim=empty yields a frameless timeline and anim=broken yields a structured extraction failure.
    private static EmbeddableAssetResult BuildSpineClipResult(EmbeddableAssetRequest request)
    {
        if (request.Key.Contains("anim=broken", StringComparison.Ordinal))
        {
            return new EmbeddableAssetResult(
                false,
                null,
                new EmbeddableAssetError(
                    "render-failed",
                    "Spine clip render failed.",
                    "key",
                    request.Key,
                    [new EmbeddableAssetNotice("render-failed", "error", "Spine clip render failed.")]));
        }

        var provenance = new EmbeddableAssetProvenance("spine", request.Key, request.Key, "spine_scene", "live");
        EmbeddableAssetFrame[] frames = request.Key.Contains("anim=empty", StringComparison.Ordinal)
            ? []
            :
            [
                new EmbeddableAssetFrame(0, "png", "image/png", 2, 2, [0xA, 0xB, 0xC], 33, OffsetX: 1, OffsetY: 2, CanvasWidth: 8, CanvasHeight: 8),
                new EmbeddableAssetFrame(1, "png", "image/png", 2, 2, [0xD, 0xE], 33, OffsetX: 3, OffsetY: 4, CanvasWidth: 8, CanvasHeight: 8),
            ];

        return new EmbeddableAssetResult(
            true,
            new EmbeddableAssetPayload(
                request.RequestId ?? string.Empty,
                request.Key,
                "timeline",
                "png",
                "application/json",
                8,
                8,
                [],
                frames,
                provenance,
                [])
            {
                DurationMs = 66,
                ClipLocalX = -100,
                ClipLocalY = -200,
                ClipLocalWidth = 8,
                ClipLocalHeight = 8,
            },
            null);
    }
}
