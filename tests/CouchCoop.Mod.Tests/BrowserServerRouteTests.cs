using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Tests;
using CouchCoop.Mod.Diagnostics;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Loader;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.MirrorProtocol.Envelopes;
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Core.Artifacts;
using Spirectl.Sts2.Core.Models;
using Spirectl.Sts2.Core.Perspective;
using Spirectl.Sts2.Core.Protocol;
using Spirectl.Sts2.Core.Reference;
using Spirectl.Sts2.Core.SceneInspection;
using Spirectl.Sts2.Embedding;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private const string LobbyScreenId = "Screens.CharacterSelect.NCharacterSelectScreen";
    private const string HoverTipSceneId = "ui/hover_tip";

    public async Task RunAsync()
    {
        await SeatDirectoryIsLiveOnTheConnectionPathWithoutStartAsync();
        await AssertStaticFileContainmentAsync();
        await AssertRetiredNativeApkRouteAsync();

        using var root = new TempStaticRoot();
        using var cacheRoot = new TempResourceCacheRoot();
        var assets = new CapturingAssetAdapter();
        var runtime = new RecordingSpirectlRuntime();
        using var gameFacts = runtime.InstallGameFacts();
        var envelopeFactory = runtime.NewEnvelopeFactory();
        var streamingDemand = new StreamingViewerDemand();
        var streamingReporter = streamingDemand.CreateReporter();
        var observerGate = typeof(CouchCoopBrowserServer).GetField(
            "_observerGate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var callbacksInsideObserverGate = 0;
        CouchCoopBrowserServer? serverForCallback = null;
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(root.Path), assets, envelopeFactory, resourceCacheRoot: cacheRoot.Path,
            onSceneStreamingDemandChanged: (count, generation) =>
            {
                if (System.Threading.Monitor.IsEntered(observerGate.GetValue(serverForCallback!)!))
                {
                    Interlocked.Increment(ref callbacksInsideObserverGate);
                }
                streamingReporter(count, generation);
            }, hostBrowserAccess: new TestHostBrowserAccess());
        serverForCallback = server;
        var baseUri = await server.StartAsync();
        Expect(baseUri.Host == "127.0.0.1", "server binds to loopback");
        Expect(baseUri.Port >= 13337, "server uses default port range");

        var rootResponse = await GetAsync(baseUri, "/");
        Expect(rootResponse.StatusLine.Contains("200 OK", StringComparison.Ordinal), "root serves index");
        Expect(rootResponse.Body.Contains("spa-index", StringComparison.Ordinal), "root body is index");
        Expect(!rootResponse.Body.Contains("couchcoop-lifecycle", StringComparison.Ordinal),
            "ordinary hosting does not expose the synthetic lifecycle channel");
        Expect(!rootResponse.Body.Contains("couchcoop-synthetic-seat", StringComparison.Ordinal),
            "ordinary hosting does not expose a synthetic seat redirect");
        var inertLifecycle = await PostJsonAsync(baseUri, BrowserLifecycleDiagnostics.Route, "{}");
        Expect(inertLifecycle.StatusLine.Contains("404 NotFound", StringComparison.Ordinal),
            "the lifecycle POST route is absent unless a validated diagnostics directory enabled it");

        var fallback = await GetAsync(baseUri, "/players/alice");
        Expect(fallback.StatusLine.Contains("200 OK", StringComparison.Ordinal), "SPA route falls back");
        Expect(fallback.Body.Contains("spa-index", StringComparison.Ordinal), "SPA fallback body is index");

        // The hosted client's install manifest needs the manifest content type.
        var manifest = await GetAsync(baseUri, "/manifest.webmanifest");
        Expect(manifest.StatusLine.Contains("200 OK", StringComparison.Ordinal), "manifest route serves the static file (not the SPA fallback)");
        Expect(manifest.Headers.TryGetValue("Content-Type", out var manifestContentType) && manifestContentType == "application/manifest+json; charset=utf-8", "webmanifest content type is application/manifest+json");
        Expect(manifest.Body.Contains("couchcoop-manifest", StringComparison.Ordinal), "manifest route serves the manifest body, not index");

        // `/app-boot.json` is a route, served from the extensionless on-disk `app-boot` file and re-emitted
        // field by field with the origin verdict. A `*.json` on disk would trip STS2's mod-manifest scan.
        var bootManifest = await GetAsync(baseUri, "/app-boot.json");
        Expect(bootManifest.StatusLine.Contains("200 OK", StringComparison.Ordinal), "boot manifest route serves the extensionless app-boot file");
        Expect(bootManifest.Headers.TryGetValue("Content-Type", out var bootContentType) && bootContentType == "application/json; charset=utf-8", "boot manifest is served as application/json");
        Expect(bootManifest.Body.Contains("/legacy/app/index-testhash1.js", StringComparison.Ordinal), "boot manifest body carries the on-disk entry field");
        Expect(bootManifest.Body.Contains("originAllowed", StringComparison.Ordinal), "boot manifest route adds the origin verdict");

        var reservedWs = await GetAsync(baseUri, "/ws");
        Expect(reservedWs.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "/ws is reserved from SPA fallback");
        Expect(reservedWs.Body.Contains("invalid-websocket-upgrade", StringComparison.Ordinal), "/ws requires upgrade");
        await AssertWebSocketContractAsync(baseUri);

        var missingNestedAsset = await GetAsync(baseUri, "/assets/card:strike_r:image");
        Expect(missingNestedAsset.StatusLine.Contains("404 NotFound", StringComparison.Ordinal), "a missing nested asset-like path is a static 404");
        Expect(!missingNestedAsset.Body.Contains("spa-index", StringComparison.Ordinal), "a missing nested asset-like path never receives the SPA shell");

        var missingImage = await GetAsync(baseUri, "/missing-image.png");
        Expect(missingImage.StatusLine.Contains("404 NotFound", StringComparison.Ordinal), "a missing asset-shaped path is a static 404");
        Expect(!missingImage.Body.Contains("spa-index", StringComparison.Ordinal), "a missing asset-shaped path never receives the SPA shell");

        var favicon = await GetAsync(baseUri, "/favicon.ico");
        Expect(favicon.StatusLine.Contains("200 OK", StringComparison.Ordinal), "favicon route succeeds");
        Expect(favicon.Headers.TryGetValue("Content-Type", out var faviconContentType) && faviconContentType == "image/x-icon", "favicon content type is forwarded");
        Expect(favicon.Headers.TryGetValue("Cache-Control", out var faviconCache) && faviconCache == "public, max-age=31536000, immutable", "favicon immutable cache header is set");
        Expect(assets.LastKey == "res://images/icon.ico", "favicon route forwards the game icon resource");

        // The home-screen icons are RENDERED from the game's 1024px app icon rather than served from the
        // shipped placeholders, so an installed PWA shows the game's art. Each route asks the seam for the
        // same source key at its own square size — that resize is the whole reason the asset seam grew a
        // render-size argument, so assert the size actually travels rather than just that bytes came back.
        var icon192 = await GetAsync(baseUri, "/icons/icon-192.png");
        Expect(icon192.StatusLine.Contains("200 OK", StringComparison.Ordinal), "icon route succeeds");
        Expect(assets.LastKey == CouchCoopAppIcons.SourceResourcePath, "icon route renders the game's own app icon");
        Expect(assets.LastFormat == CouchCoopResourceFormat.Png, "icon route asks for a raster");
        Expect(assets.LastRenderSize == new CouchCoopAssetRenderSize(192, 192), "icon route asks for the route's own size");
        Expect(icon192.Headers.TryGetValue("X-Icon-Source", out var icon192Source) && icon192Source == "game", "icon route reports which branch answered");
        Expect(icon192.Headers.TryGetValue("Cache-Control", out var icon192Cache) && icon192Cache == "no-cache", "hosted icons are revalidated");

        // The hosted page revalidates its icons. Its ETag carries the asset-cache schema version.
        Expect(icon192.Headers.TryGetValue("ETag", out var icon192ETag) && icon192ETag.Contains(SpirectlAssetBinaryCache.SchemaVersion, StringComparison.Ordinal), "icon ETag carries the asset-cache schema version");
        var icon192Revalidated = await GetAsync(baseUri, "/icons/icon-192.png", ("If-None-Match", icon192ETag!));
        Expect(icon192Revalidated.StatusLine.Contains("304", StringComparison.Ordinal), "an unchanged icon revalidates to 304");

        var icon512 = await GetAsync(baseUri, "/icons/icon-512.png");
        Expect(icon512.StatusLine.Contains("200 OK", StringComparison.Ordinal), "the 512 icon route succeeds");
        Expect(assets.LastRenderSize == new CouchCoopAssetRenderSize(512, 512), "each icon route asks for its own size");

        // The SPA fallback must not shadow an icon: without the reservation a miss would answer index.html
        // with a 200, and the browser would cache HTML as the app icon.
        var iconUnknown = await GetAsync(baseUri, "/icons/icon-999.png");
        Expect(!iconUnknown.Body.Contains("spa-index", StringComparison.Ordinal), "an unlisted icon path does not fall through to the SPA index");

        // The asset routes carry the resource path readably and mint the scheme themselves; anything
        // that embeds its own scheme (http://…, the legacy escaped res:// form, model:// keys) is
        // rejected before reaching the seam.
        var invalidResource = await GetAsync(baseUri, "/res/http%3A%2F%2Fevil%2Fsteal");
        Expect(invalidResource.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "/res rejects keys that embed their own scheme");
        Expect(invalidResource.Body.Contains("invalid-resource-route", StringComparison.Ordinal), "/res rejection is structured");

        var legacyEscapedResource = await GetAsync(baseUri, "/res/res%3A%2F%2Fimages%2Fopaque.png");
        Expect(legacyEscapedResource.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "/res rejects the legacy escaped scheme-prefixed form");
        Expect(legacyEscapedResource.Body.Contains("invalid-resource-route", StringComparison.Ordinal), "legacy escaped form rejection is structured");

        var legacyModelResource = await GetAsync(baseUri, "/res/model%3A%2F%2Fcharacters%2Fironclad%2Ficon");
        Expect(legacyModelResource.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "/res no longer serves model:// keys (use /models/{path})");

        var seamKeyBeforeInvalidPaths = assets.LastKey;
        foreach (var invalidPath in new[]
                 {
                     "/res/%2e%2e/outside.json",
                     "/res/images/%2e%2e/outside.json",
                     "/res/C%3A%2FWindows%2Fwin.ini",
                     "/res/images%5Coutside.json",
                     "/res/images/file%00.json",
                     "/res/shaders/subresource_fixture.tres%3A%3AShader_ok%3A%3Aextra",
                 })
        {
            var rejected = await GetAsync(baseUri, invalidPath);
            Expect(rejected.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), $"unsafe resource path is rejected: {invalidPath}");
            Expect(assets.LastKey == seamKeyBeforeInvalidPaths, $"unsafe resource path never reaches extraction: {invalidPath}");
        }

        var missingResource = await GetAsync(baseUri, "/res/missing");
        Expect(missingResource.StatusLine.Contains("404 NotFound", StringComparison.Ordinal), "missing resource returns 404");
        Expect(missingResource.Body.Contains("missing-asset", StringComparison.Ordinal), "missing resource is structured");
        Expect(missingResource.Body.Contains("field", StringComparison.Ordinal), "missing resource preserves structured fields");

        var resource = await GetAsync(baseUri, "/res/images/opaque.png");
        Expect(resource.StatusLine.Contains("200 OK", StringComparison.Ordinal), "resource route succeeds");
        Expect(resource.Headers.TryGetValue("Content-Type", out var contentType) && contentType == "image/png", "resource content type is forwarded");
        Expect(resource.Headers.TryGetValue("Cache-Control", out var cache) && cache == "public, max-age=31536000, immutable", "resource immutable cache header is set");
        Expect(assets.LastKey == "res://images/opaque.png", "res resource path is decoded and minted into a res:// key");
        // Godot-native-first: /res defaults to the raw resource format.
        Expect(assets.LastFormat == CouchCoopResourceFormat.Raw, "/res defaults to the raw resource format with no ?format flag");

        var jsonResource = await GetAsync(baseUri, "/res/images/opaque.png?format=json");
        Expect(jsonResource.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "retired ?format=json is rejected");
        Expect(jsonResource.Body.Contains("invalid-resource-format", StringComparison.Ordinal), "retired JSON format rejection is structured");

        var otherFormat = await GetAsync(baseUri, "/res/images/opaque.png?format=xml");
        Expect(otherFormat.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "an unknown ?format value is rejected");
        Expect(otherFormat.Body.Contains("invalid-resource-format", StringComparison.Ordinal), "unknown format rejection is structured");

        // `?format=png` is the explicit raster ask (an AtlasTexture `.tres` particle texture
        // rasterizes via spirectl's cropped-region PNG path instead of serving `[gd_resource]` text).
        var pngResource = await GetAsync(baseUri, "/res/images/atlases/intent_atlas.sprites/attack/intent_attack_3.tres?format=png");
        Expect(pngResource.StatusLine.Contains("200 OK", StringComparison.Ordinal), "resource route succeeds with ?format=png");
        Expect(assets.LastFormat == CouchCoopResourceFormat.Png, "?format=png selects the raster resource variant");
        Expect(assets.LastKey == "res://images/atlases/intent_atlas.sprites/attack/intent_attack_3.tres", "the ?format=png query is not folded into the res:// key");

        // Scenes are no longer intercepted by a host serializer — a .tscn path flows through the
        // /res route to the spirectl asset seam like any other res:// key (the seam returns
        // GodotSceneState JSON in the live game; the test stub returns its generic payload).
        var sceneResource = await GetAsync(baseUri, "/res/scenes/screens/character_select_screen.tscn");
        Expect(sceneResource.StatusLine.Contains("200 OK", StringComparison.Ordinal), "scene res path succeeds via the asset seam");
        Expect(assets.LastKey == "res://scenes/screens/character_select_screen.tscn", "scene res path is forwarded to the asset seam");

        // Both shader text and texture pixels are resolved by the shared extractor from a qualified key.
        var subResource = await GetAsync(baseUri, "/res/shaders/subresource_fixture.tres%3A%3AShader_aaaaa");
        Expect(subResource.StatusLine.Contains("200 OK", StringComparison.Ordinal), "a ::-qualified sub-resource is served");
        Expect(assets.LastKey == "res://shaders/subresource_fixture.tres::Shader_aaaaa", "the qualified key reaches the seam");
        Expect(assets.LastFormat == CouchCoopResourceFormat.Raw, "the default sub-resource format is raw");
        Expect(subResource.Body.Contains("uniform float a", StringComparison.Ordinal), "the named block's own source comes back");
        Expect(!subResource.Body.Contains("uniform float b", StringComparison.Ordinal), "and only that block");
        Expect(subResource.Headers.TryGetValue("Content-Type", out var subType) && subType.StartsWith("text/plain", StringComparison.Ordinal), "shader source is served as text");
        Expect(subResource.Headers.TryGetValue("Cache-Control", out var subCache) && subCache == "public, max-age=31536000, immutable", "a sub-resource carries the same immutable cache policy as any other asset");

        var embeddedTexture = await GetRawAsync(baseUri, "/res/scenes/cards/card_grid.tscn%3A%3AGradientTexture2D_pcr5u?b=cc-test");
        Expect(embeddedTexture.StatusLine.Contains("200 OK", StringComparison.Ordinal), "a scene-embedded texture is served");
        Expect(assets.LastKey == "res://scenes/cards/card_grid.tscn::GradientTexture2D_pcr5u", "the build token is not part of the asset key");
        Expect(embeddedTexture.Headers.TryGetValue("Content-Type", out var textureType) && textureType == "image/png", "the texture has a PNG content type");
        Expect(embeddedTexture.Body.Take(8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a }), "the texture response contains PNG bytes");

        // A second sub-resource is addressed independently.
        var otherSub = await GetAsync(baseUri, "/res/shaders/subresource_fixture.tres%3A%3AShader_bbbbb");
        Expect(otherSub.StatusLine.Contains("200 OK", StringComparison.Ordinal), "an unreferenced sub-resource is served too");
        Expect(otherSub.Body.Contains("uniform float b", StringComparison.Ordinal), "…and it is the right one");

        // The parent exists and has no such block: a genuine miss, and a DIFFERENT fact from "no such resource".
        var missingSub = await GetAsync(baseUri, "/res/shaders/subresource_fixture.tres%3A%3AShader_zzzzz");
        Expect(missingSub.StatusLine.Contains("404 NotFound", StringComparison.Ordinal), "an unknown sub-resource id is a 404");
        Expect(missingSub.Body.Contains("missing-subresource", StringComparison.Ordinal), "…named separately from a missing asset");

        var emptySub = await GetAsync(baseUri, "/res/shaders/subresource_fixture.tres%3A%3A");
        Expect(emptySub.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "a `::` with nothing after it is a bad request");

        var invalidSub = await GetAsync(baseUri, "/res/shaders/subresource_fixture.tres%3A%3AShader%5Cescape");
        Expect(invalidSub.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "a sub-resource id containing a backslash is rejected");

        // `?format` selects how the PARENT is rendered, a question with no meaning for the block inside it.
        var formattedSub = await GetAsync(baseUri, "/res/shaders/subresource_fixture.tres%3A%3AShader_aaaaa?format=json");
        Expect(formattedSub.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "?format on a sub-resource is refused, not ignored");

        // The scheme guard is the SAME guard, applied to the parent half: a `::` request cannot smuggle one in.
        var schemeSub = await GetAsync(baseUri, "/res/http%3A%2F%2Fevil%2Fsteal%3A%3AShader_aaaaa");
        Expect(schemeSub.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "a ::-qualified request still rejects an embedded scheme");

        // And a MISSING parent keeps the ordinary asset error, rather than being reported as a missing block.
        var missingParentSub = await GetAsync(baseUri, "/res/missing.tres%3A%3AShader_aaaaa");
        Expect(missingParentSub.StatusLine.Contains("404 NotFound", StringComparison.Ordinal), "a missing parent is still a 404");
        Expect(missingParentSub.Body.Contains("missing-asset", StringComparison.Ordinal), "…and it is reported as a missing ASSET, not a missing sub-resource");

        await AssertModelAssetRoutesAsync(baseUri, assets);
        AssertSpineClipWire();
        await AssertSpineClipProviderAsync();
        await AssertSpinePrerenderAsync();
        await AssertSpineClipRoutesAsync(baseUri, runtime);
        await AssertAssetBinaryCacheAsync();
        // Raster format mapping. Position is historical: it was hoisted above a suite that used to
        // abort the process, and the sequence now runs to completion either way.
        await AssertRasterResourceFormatAsync();

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new UriBuilder(baseUri)
        {
            Scheme = "ws",
            Path = "/ws",
            Query = "watch=1&staticBg=1&cardFlight=1&handTween=1&trailDrive=1"
        }.Uri, CancellationToken.None);
        // On connect: a one-time anonymous `session` reply, and nothing else — the mirror carries no state
        // keyframe (the scene arrives as `scene-delta` frames).
        using (var connectSession = JsonDocument.Parse(await ReadWsMessageAsync(ws)))
        {
            AssertAnonymousConnectSession(connectSession.RootElement);
        }
        // Identity is established by an explicit join (no `?name=` on the URL).
        var joined = await SendJoinAsync(ws, "browser:req:join-alice", "  Alice  ");
        AssertJoinedRunSession(joined);
        await AssertActionExecutionProbesAsync(ws, runtime);
        await AssertSessionLifecycleProbesAsync(baseUri, ws, runtime);
        // Last connect-based assert: pushing a scene caches it, so a later DrainConnectAsync (fixed
        // session+state frames) would also receive a trailing `scene` frame. Keep this after the others.
        await AssertSceneBroadcastAsync(baseUri, runtime);
        // Stream gate. Runs after the scene broadcast (it depends on the same pushed-delta plumbing) and
        // before the server-reload teardown.
        await AssertSceneStreamGateAsync(baseUri, runtime, streamingDemand);
        await AssertStaticBgWalkSkipAggregateAsync(server, baseUri, runtime);
        await AssertInboundWebSocketLimitsAsync(baseUri, runtime);
        // The client-vitals census, over a REAL socket: the receipt branch, the parse, and the report fact. The
        // unit legs cover the rendering and the registry; only this one covers the wiring between them.
        await AssertClientVitalsReceiptAsync(baseUri);
        await AssertServerReloadClosesWebSocketAsync(server, baseUri, streamingDemand);

        await server.StopAsync();
        Expect(Volatile.Read(ref callbacksInsideObserverGate) == 0,
            "streaming-demand callbacks run outside the observer gate on watch, disconnect and server teardown");

        await InternalServerErrorReportTests.RunAsync();
        await AssertInternalServerErrorsAreStructuredAsync(root.Path);
        await AssertAppIconFailsOpenAsync(root.Path);
        // Prerequisite, on a DEDICATED server so no stateful connection can mask it.
        await AssertMirrorOnlyHostKeepsSessionsLiveAsync(root.Path);
        // …and the server's reaction to what the roster observer reads: re-sends, the reap rule, stale reads.
        await AssertRosterObserverDrivesTheServerAsync(root.Path);
        // …and what a `session` envelope costs to build: one roster read, no snapshot, one read per fan-out.
        await RunSessionEnvelopeReadRoutesAsync();
        // The /bg/ route and the session envelope's static-background descriptor run on dedicated
        // servers (the tracker's published slot is process-wide and the env valve is scoped per assert).
        await AssertStaticBackgroundRoutesAsync(root.Path);
        // …and the host-authority half: a gated seat viewer keeps the host's publish live and warm.
        await AssertGatedStaticBgViewerKeepsHostPublishLiveAsync(root.Path);
        await AssertStaticBackgroundEnvelopeAsync();
        await AssertStaticBackgroundEnvelopeAsync();
        // Performance report routes (same reason for a dedicated server: both recorders are process-wide).
        await AssertPerfReportRoutesAsync(root.Path);
        await AssertPortFallbackAsync(root.Path);
        await AssertHostUiServicesAsync(root.Path);
        // The idle-host contract: with nobody connected, the mod must cost a player nothing. The lobby-screen
        // registry that replaced the 4 Hz whole-tree walk, the mount patch's game seams, and the host-UI
        // deferral that keeps the LAN/WAN services off the network until a host lobby is on screen. Runs
        // beside AssertHostUiServicesAsync because it stands up a host UI of its own on a loopback port.
        await IdleHostCostTests.RunAsync(root.Path);
        await AssertHotReloadableServerHostSwapAsync(root.Path);
        // The WebSocket admission the listener really uses reads the lobby's cap without a state snapshot.
        AssertUpgradeAdmissionReadsNoStateSnapshot(root.Path);
        // Host connectivity log, viewer channel. Dedicated server for the same reason as the neighbours
        // above: the log is a process-global ring, so this leg resets it and must not share one with a
        // connection another assert left open.
        AssertQrGeneration();
        AssertAssignmentDtos();
        AssertJoinRejectionDetailPlumbing();
        await AssertJoinFaultReachesTheViewerAsync(root.Path);
        await AssertJoinDoesNotWaitForDeviceLabelAsync(root.Path);
        await AssertJoinReadsTheGameOnceAndBuildsNoStateSnapshotAsync(root.Path);
        AssertRuntimeHostCallsCapabilitiesFirst();
        await AssertSpirectlAssetAdapterAsync();
        await HotReloadProtocolAssertions();
    }

    private static void AssertQrGeneration()
    {
        var qrCode = OfflineQrCode.EncodeJoinUrl(new Uri("http://127.0.0.1:13337/"));

        Expect(qrCode.Payload == "http://127.0.0.1:13337/", "QR payload is the hosted browser base URL");
        Expect(qrCode.Size > qrCode.QuietZone * 2, "QR matrix has encoded modules beyond the quiet zone");
        Expect(qrCode.Width == qrCode.Height, "QR matrix is square");
        Expect(Enumerable.Range(0, qrCode.Size).Any(y => Enumerable.Range(0, qrCode.Size).Any(x => qrCode.IsDark(x, y))), "QR matrix has dark modules");

        for (var i = 0; i < qrCode.Size; i++)
        {
            Expect(!qrCode.IsDark(i, 0), "QR top quiet zone is clear");
            Expect(!qrCode.IsDark(i, qrCode.Size - 1), "QR bottom quiet zone is clear");
            Expect(!qrCode.IsDark(0, i), "QR left quiet zone is clear");
            Expect(!qrCode.IsDark(qrCode.Size - 1, i), "QR right quiet zone is clear");
        }

        var normalized = OfflineQrCode.EncodeJoinUrl(new Uri("http://127.0.0.1:13337/?name=Alice#token"));
        Expect(normalized.Payload == "http://127.0.0.1:13337/", "QR payload omits browser identity query and fragments");

        var repeat = OfflineQrCode.EncodeJoinUrl(new Uri("http://127.0.0.1:13337/"));
        Expect(repeat.Size == qrCode.Size, "QR generation is deterministic in size");
        Expect(Enumerable.Range(0, qrCode.Size).All(y => Enumerable.Range(0, qrCode.Size).All(x => repeat.IsDark(x, y) == qrCode.IsDark(x, y))), "QR generation is deterministic in modules");

        AssertQuietZoneIsAlreadyEmbedded();
    }

    /// <summary>
    /// The shipped layout passes <c>quietZoneModules: 0</c>. That is only correct because QRCoder's
    /// own <c>ModuleMatrix</c> already carries the spec-mandated 4-module quiet zone, so this pins
    /// the assumption: with zero added modules the code must still have exactly four clear rings.
    /// </summary>
    private static void AssertQuietZoneIsAlreadyEmbedded()
    {
        var bare = OfflineQrCode.EncodeJoinUrl(new Uri("http://192.168.1.77:13337/"), quietZoneModules: 0);
        Expect(bare.QuietZone == 0, "the bare QR adds no quiet zone of its own");

        var clearRings = 0;
        while (clearRings < bare.Size / 2 && RingIsClear(bare, clearRings))
        {
            clearRings++;
        }

        Expect(clearRings == 4, $"QRCoder embeds the spec's 4-module quiet zone (measured {clearRings})");
        Expect(bare.Size == 37, $"the join URL encodes as a 37-module matrix (measured {bare.Size})");

        // Adding a quiet zone on top of the embedded one is what made the old overlay look padded:
        // the same payload occupies a strictly smaller share of the same on-screen extent.
        var padded = OfflineQrCode.EncodeJoinUrl(new Uri("http://192.168.1.77:13337/"), quietZoneModules: 4);
        Expect(padded.Size == bare.Size + 8, "a non-zero quiet zone double-pads the embedded one");

        static bool RingIsClear(OfflineQrCode code, int ring)
        {
            for (var i = ring; i < code.Size - ring; i++)
            {
                if (code.IsDark(i, ring) || code.IsDark(i, code.Size - 1 - ring)
                    || code.IsDark(ring, i) || code.IsDark(code.Size - 1 - ring, i))
                {
                    return false;
                }
            }

            return true;
        }
    }

    // The /models ASSET route (3+ segments): /models/{path} mints model://{path} and the seam resolves it
    // directly — including camelCase kinds and 4-segment layer keys. This is the route the mirror join picker's
    // seat character icons ride (joinModel.seatCharacterIconUrl).
    private static async Task AssertModelAssetRoutesAsync(Uri baseUri, CapturingAssetAdapter assets)
    {
        var icon = await GetAsync(baseUri, "/models/characters/ironclad/icon");
        Expect(icon.StatusLine.Contains("200 OK", StringComparison.Ordinal), "model icon route succeeds");
        Expect(icon.Headers.TryGetValue("Content-Type", out var iconContentType) && iconContentType == "image/png", "model icon content type is forwarded");
        Expect(assets.LastKey == "model://characters/ironclad/icon", "model asset path is minted into a model:// key for the seam");

        var layer = await GetAsync(baseUri, "/models/acts/act1/backgroundLayer/sky");
        Expect(layer.StatusLine.Contains("200 OK", StringComparison.Ordinal), "deep model asset path succeeds");
        Expect(assets.LastKey == "model://acts/act1/backgroundLayer/sky", "deep model asset path is forwarded whole to the seam");

        var legacyEscapedModel = await GetAsync(baseUri, "/models/model%3A%2F%2Fcharacters%2Fironclad%2Ficon");
        Expect(legacyEscapedModel.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), "/models rejects scheme-prefixed keys");
        Expect(legacyEscapedModel.Body.Contains("invalid-model-route", StringComparison.Ordinal), "/models rejection is structured");

        var before = assets.LastKey;
        foreach (var path in new[] { "/models/%2e%2e/secret", "/models/C%3A%2FWindows%2Fwin.ini", "/models/a%5Cb/c" })
        {
            var rejected = await GetAsync(baseUri, path);
            Expect(rejected.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), $"unsafe model path is rejected: {path}");
            Expect(assets.LastKey == before, $"unsafe model path never reaches extraction: {path}");
        }
    }

    internal static async Task AssertStaticFileContainmentAsync()
    {
        var parent = Path.Combine(Path.GetTempPath(), "couchcoop-static-boundary-" + Guid.NewGuid().ToString("N"));
        var realRoot = Path.Combine(parent, "frontend");
        var sibling = Path.Combine(parent, "frontend-secret");
        var configuredRoot = Path.Combine(parent, "configured-root");
        try
        {
            Directory.CreateDirectory(realRoot);
            Directory.CreateDirectory(sibling);
            await File.WriteAllTextAsync(Path.Combine(realRoot, "index.html"), "safe-index");
            await File.WriteAllBytesAsync(Path.Combine(realRoot, "rust_prototype_bg.wasm"), [0, 97, 115, 109]);
            await File.WriteAllTextAsync(Path.Combine(sibling, "secret.txt"), "sibling-secret");
            Directory.CreateSymbolicLink(configuredRoot, realRoot);
            File.CreateSymbolicLink(Path.Combine(realRoot, "escape.txt"), Path.Combine(sibling, "secret.txt"));
            Directory.CreateSymbolicLink(Path.Combine(realRoot, "escape-dir"), sibling);
            Directory.CreateSymbolicLink(Path.Combine(realRoot, "redirected-parent"), sibling);
            File.CreateSymbolicLink(
                Path.Combine(realRoot, "chained-escape.txt"),
                Path.Combine(realRoot, "redirected-parent", "secret.txt"));

            var provider = new StaticSpaFileProvider(configuredRoot);
            Expect((await provider.TryOpenAsync("/index.html"))?.Bytes is { Length: > 0 }, "a configured root symlink remains supported");
            var wasm = await provider.TryOpenAsync("/rust_prototype_bg.wasm");
            Expect(wasm?.ContentType == "application/wasm", "Rust Wasm is served with the browser's streaming MIME type");
            Expect(wasm?.Bytes.SequenceEqual(new byte[] { 0, 97, 115, 109 }) == true, "Rust Wasm is served unchanged");
            Expect(await provider.TryOpenAsync("/missing-rust.wasm") is null, "missing Wasm never receives the SPA fallback");
            Expect(await provider.TryReadExactAsync("/../frontend-secret/secret.txt") is null, "a similarly-prefixed sibling is outside the static root");
            Expect(await provider.TryReadExactAsync("/escape.txt") is null, "a descendant symlink cannot escape the static root");
            Expect(await provider.TryReadExactAsync("/escape-dir/secret.txt") is null, "an exact read cannot escape through a descendant directory symlink");
            Expect(await provider.TryOpenAsync("/escape-dir/secret.txt") is null, "a SPA read cannot escape through a descendant directory symlink");
            Expect(await provider.TryReadExactAsync("/chained-escape.txt") is null, "an in-root file symlink target cannot escape through a second symlinked parent");
            Expect(await provider.TryOpenAsync("/chained-escape.txt") is null, "the SPA path rejects a chained parent-symlink escape too");

            var nestedRealParent = Path.Combine(parent, "nested-real");
            var nestedRoot = Path.Combine(nestedRealParent, "frontend");
            Directory.CreateDirectory(nestedRoot);
            await File.WriteAllTextAsync(Path.Combine(nestedRoot, "index.html"), "nested-safe-index");
            var nestedParentLink = Path.Combine(parent, "nested-parent-link");
            Directory.CreateSymbolicLink(nestedParentLink, nestedRealParent);
            var nestedProvider = new StaticSpaFileProvider(Path.Combine(nestedParentLink, "frontend"));
            Expect((await nestedProvider.TryOpenAsync("/index.html"))?.Bytes is { Length: > 0 }, "a configured root beneath a symlinked parent remains supported");

            // A mod manager's link farm (Vortex symlink deployment, issue #11): real directories in the install,
            // every file a symlink into the manager's staging copy of the same layout.
            var staging = Path.Combine(parent, "staging", "couchcoop", "frontend");
            Directory.CreateDirectory(Path.Combine(staging, "app"));
            await File.WriteAllTextAsync(Path.Combine(staging, "index.html"), "farm-index");
            await File.WriteAllTextAsync(Path.Combine(staging, "app", "main.js"), "farm-main");
            var farm = Path.Combine(parent, "install", "frontend");
            Directory.CreateDirectory(Path.Combine(farm, "app"));
            File.CreateSymbolicLink(Path.Combine(farm, "index.html"), Path.Combine(staging, "index.html"));
            File.CreateSymbolicLink(Path.Combine(farm, "app", "main.js"), Path.Combine(staging, "app", "main.js"));
            File.CreateSymbolicLink(Path.Combine(farm, "escape.txt"), Path.Combine(sibling, "secret.txt"));
            var farmProvider = new StaticSpaFileProvider(farm);
            Expect(await farmProvider.TryOpenAsync("/") is { } farmIndex && Encoding.UTF8.GetString(farmIndex.Bytes) == "farm-index",
                "a link-farm install serves its index");
            Expect(await farmProvider.TryOpenAsync("/app/main.js") is { } farmMain && Encoding.UTF8.GetString(farmMain.Bytes) == "farm-main",
                "a link-farm install serves its nested assets");
            Expect(await farmProvider.TryOpenAsync("/join") is { } farmRoute && Encoding.UTF8.GetString(farmRoute.Bytes) == "farm-index",
                "a link-farm install keeps the SPA fallback");
            Expect(await farmProvider.TryReadExactAsync("/escape.txt") is null, "a link-farm file cannot escape the staging layout");

            // An index linked into a directory that does not mirror the shipped layout earns no trust at all.
            var stray = Path.Combine(parent, "stray");
            Directory.CreateDirectory(stray);
            await File.WriteAllTextAsync(Path.Combine(stray, "index.html"), "stray-index");
            await File.WriteAllTextAsync(Path.Combine(stray, "secret.txt"), "stray-secret");
            var strayFarm = Path.Combine(parent, "stray-install", "frontend");
            Directory.CreateDirectory(strayFarm);
            File.CreateSymbolicLink(Path.Combine(strayFarm, "index.html"), Path.Combine(stray, "index.html"));
            File.CreateSymbolicLink(Path.Combine(strayFarm, "secret.txt"), Path.Combine(stray, "secret.txt"));
            var strayProvider = new StaticSpaFileProvider(strayFarm);
            Expect(await strayProvider.TryReadExactAsync("/secret.txt") is null, "an index linked outside the shipped layout trusts nothing beside it");
        }
        finally
        {
            try { Directory.Delete(parent, recursive: true); } catch (IOException) { }
        }
    }

    private static void AssertRuntimeHostCallsCapabilitiesFirst()
    {
        AssertRuntimeCallOrder(host => host.GetModels(new ModelCatalogRequestSnapshot("characters", ["ironclad"])), "GetModels");
        AssertRuntimeCallOrder(host => host.ExecuteAction(new EmbeddableActionRequest("request:test", SemanticActionKind.EndTurn)), "ExecuteAction");
        AssertRuntimeCallOrder(host => host.Assets.GetAsset(new EmbeddableAssetRequest("asset:key")), "Assets.GetAsset");
    }

    private static void AssertRuntimeCallOrder(Action<CouchCoopRuntimeHost> invoke, string expectedCall)
    {
        var fake = new RecordingSpirectlRuntime();
        var logs = new List<string>();
        var host = new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(fake, fake, fake, fake, fake, fake, fake, fake, fake), logs.Add);

        invoke(host);

        Expect(fake.Calls.Count >= 2, $"{expectedCall} records capability discovery and downstream call");
        Expect(fake.Calls[0] == "GetCapabilities", $"{expectedCall} observes capabilities first");
        Expect(fake.Calls[1] == expectedCall, $"{expectedCall} invokes downstream runtime second");
        Expect(fake.Calls.Count(call => call == "GetCapabilities") == 1, $"{expectedCall} caches capabilities");
    }

    // A `.tres` request under the raster format must return PNG magic bytes, not `[gd_` text. The
    // recording runtime emulates spirectl's format contract for `.tres` keys (format "png" → cropped-region PNG
    // bytes, structure-family formats → the raw `[gd_resource]` text — the real routing is covered by spirectl's
    // own suites); this asserts the ADAPTER maps CouchCoopResourceFormat.Png to the embeddable "png" ask and
    // passes the raster bytes through untouched.
    private static async Task AssertRasterResourceFormatAsync()
    {
        var runtime = new RecordingSpirectlRuntime();
        var adapter = new SpirectlAssetHttpAdapter(runtime.Assets, new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime)));
        const string tresKey = "res://images/atlases/intent_atlas.sprites/attack/intent_attack_3.tres";

        var raster = await adapter.TryGetAssetAsync(tresKey, CouchCoopResourceFormat.Png);
        Expect(runtime.LastAssetRequest?.Format == "png", "a Png-format .tres request reaches the embeddable seam as format=png");
        Expect(raster.Error is null && raster.Bytes is { Length: >= 8 }, "raster .tres request returns bytes");
        Expect(raster.Bytes![0] == 0x89 && raster.Bytes[1] == (byte)'P' && raster.Bytes[2] == (byte)'N' && raster.Bytes[3] == (byte)'G',
            "raster .tres request returns PNG magic bytes");
        Expect(raster.ContentType == "image/png", "raster .tres request carries the image/png content type");

        var raw = await adapter.TryGetAssetAsync(tresKey, CouchCoopResourceFormat.Raw);
        Expect(runtime.LastAssetRequest?.Format == "raw", "a Raw-format .tres request reaches the embeddable seam as format=raw");
        Expect(raw.Bytes is not null && Encoding.UTF8.GetString(raw.Bytes).StartsWith("[gd_", StringComparison.Ordinal),
            "raw .tres request still returns the [gd_resource] text (Godot-native-first default unchanged)");
    }

    private static async Task AssertSpirectlAssetAdapterAsync()
    {
        var runtime = new RecordingSpirectlRuntime();
        var adapter = new SpirectlAssetHttpAdapter(runtime.Assets, new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime)));

        var asset = await adapter.TryGetAssetAsync("asset:key%2Fopaque");
        Expect(asset.Error is null, "spirectl asset adapter succeeds when runtime returns bytes");
        Expect(asset.ContentType == "image/webp", "spirectl asset adapter forwards payload content type");
        Expect(asset.Bytes is [9, 8, 7], "spirectl asset adapter forwards payload bytes");
        Expect(runtime.LastAssetRequest?.Key == "asset:key%2Fopaque", "spirectl asset adapter preserves asset key");
        Expect(runtime.LastAssetRequest?.RequestId == "http-asset", "spirectl asset adapter preserves request id");

        // model:// is texture ART: request a raster format so scene-backed art (e.g. a character's
        // spine-still background) renders to PNG instead of GodotSceneState JSON (which the renderer
        // can't paint). res:// defaults to "raw" (Godot-native-first): the native client re-hydrates the
        // game's own .tscn/.tres/PNG bytes; consumers that need a raster request ?format=png explicitly.
        await adapter.TryGetAssetAsync("model://characters/ironclad/characterSelectBgSpineStill");
        Expect(runtime.LastAssetRequest?.Format == "png", "model:// art is requested as a rendered PNG");
        await adapter.TryGetAssetAsync("res://scenes/screens/character_select_screen.tscn");
        Expect(runtime.LastAssetRequest?.Format == "raw", "res:// keys default to raw (Godot-native-first)");

        var missing = await adapter.TryGetAssetAsync("missing:key");
        Expect(missing.Error?.Code == "missing-asset", "spirectl asset adapter forwards missing asset code");
        Expect(missing.Error?.Notices?.Count == 1, "spirectl asset adapter exposes asset error notices");

        var unsupportedRuntime = new RecordingSpirectlRuntime { AssetExtractionSupported = false };
        var unsupported = await new SpirectlAssetHttpAdapter(unsupportedRuntime.Assets, new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(unsupportedRuntime, unsupportedRuntime, unsupportedRuntime, unsupportedRuntime, unsupportedRuntime, unsupportedRuntime, unsupportedRuntime, unsupportedRuntime, unsupportedRuntime))).TryGetAssetAsync("asset:key");
        Expect(unsupported.Error?.Code == CouchCoopRuntimeHost.AssetExtractionCapability, "unsupported asset capability is structured");
        Expect(unsupported.Error?.Notices?.Count > 0, "unsupported asset capability exposes runtime notices");
    }

    private static async Task AssertPortFallbackAsync(string rootPath)
    {
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var preferred = ((IPEndPoint)occupied.LocalEndpoint).Port;
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(rootPath),
            new CapturingAssetAdapter(),
            new RecordingSpirectlRuntime().NewEnvelopeFactory(),
            preferredPort: preferred, hostBrowserAccess: new TestHostBrowserAccess());
        var baseUri = await server.StartAsync();
        Expect(baseUri.Port > preferred, "server advances when preferred port is unavailable");
        await server.StopAsync();
    }


    private static async Task AssertHostUiServicesAsync(string rootPath)
    {
        var logs = new List<string>();
        var preferred = TestPorts.ReserveEphemeralPort();
        // Check for the expected host connectivity entries by containment. The detached secure-origin task may
        // write its entries at different times depending on the network.
        Uri? advertised = null;
        await using (var services = new CouchCoopHostUiServices(
                         new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime()), logs.Add),
                         rootPath,
                         IPAddress.Loopback,
                         preferredPort: preferred,
                         logs.Add))
        {
            var snapshot = await services.StartAsync();
            advertised = snapshot.JoinBaseUri;
            Expect(snapshot.Available, "host UI service reports available server");
            Expect(snapshot.JoinBaseUri is not null, "host UI service reports join base URI");
            Expect(snapshot.ListenerBaseUri is not null, "host UI service preserves listener base URI");
            Expect(snapshot.JoinBaseUri!.Host == "127.0.0.1", "host UI service advertises loopback test host");
            Expect(snapshot.JoinBaseUri.Query == string.Empty, "host UI join base URI omits name query");
            Expect(snapshot.JoinBaseUri.AbsolutePath == "/", "host UI join base URI is unaffiliated root");
            Expect(logs.Any(log => log.Contains("browser server available", StringComparison.Ordinal)
                                   && log.Contains(snapshot.JoinBaseUri.ToString(), StringComparison.Ordinal)
                                   && !log.Contains("?name=", StringComparison.Ordinal)), "host UI service logs selected URL without name query");
        }

        var failureLogs = new List<string>();
        await using var unavailable = new CouchCoopHostUiServices(
            new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime()), failureLogs.Add),
            rootPath,
            IPAddress.Loopback,
            preferredPort: ushort.MaxValue + 1,
            failureLogs.Add);
        var failed = await unavailable.StartAsync();
        Expect(!failed.Available, "host UI service reports unavailable server after startup failure");
        Expect(failed.JoinBaseUri is null, "host UI service omits join URI when startup fails");
        Expect(failed.Diagnostics.Any(diagnostic => diagnostic.Code == CouchCoopHostUiServices.BrowserServerUnavailableCode), "host UI service records structured startup diagnostic");
        Expect(failureLogs.Any(log => log.Contains(CouchCoopHostUiServices.BrowserServerUnavailableCode, StringComparison.Ordinal)), "host UI service logs diagnostic code");

        // A stale Direct ports preference must not make the host walk away from its QR/firewall port.
        const string legacyRoutePrefsVariable = "COUCHCOOP_SEAT_ROUTE_PREFS";
        var priorRoutePrefs = Environment.GetEnvironmentVariable(legacyRoutePrefsVariable);
        var routePrefsPath = Path.Combine(Path.GetTempPath(), "couchcoop-route-bind-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(routePrefsPath, "{\"mode\":\"direct\"}");
            Environment.SetEnvironmentVariable(legacyRoutePrefsVariable, routePrefsPath);
            using var occupied = new TcpListener(IPAddress.Loopback, 0);
            occupied.Start();
            var occupiedPort = ((IPEndPoint)occupied.LocalEndpoint).Port;
            await using var exactHost = new CouchCoopHostUiServices(
                new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime(), new RecordingSpirectlRuntime())),
                rootPath, IPAddress.Loopback, preferredPort: occupiedPort);
            var exactFailure = await exactHost.StartAsync();
            Expect(!exactFailure.Available && exactFailure.ListenerBaseUri is null,
                "host refuses its occupied configured port despite a stale Direct ports preference");
            Expect(ConnectionRegistry.Shared.Snapshot().Rows.Any(row => row.Issue?.Code == "host-browser-port-occupied"),
                "occupied shared host port creates a specific host error");
        }
        finally
        {
            ConnectionRegistry.Shared.Clear();
            Environment.SetEnvironmentVariable(legacyRoutePrefsVariable, priorRoutePrefs);
            try { File.Delete(routePrefsPath); } catch (IOException) { }
        }
    }

    internal static async Task AssertRetiredNativeApkRouteAsync()
    {
        using var root = new TempStaticRoot();
        var frontend = Path.Combine(root.Path, "frontend");
        Directory.CreateDirectory(frontend);
        File.WriteAllText(Path.Combine(frontend, "index.html"), "<!doctype html><div>spa-index</div>");
        var runtime = new RecordingSpirectlRuntime();
        using var facts = runtime.InstallGameFacts();
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(frontend),
            new CapturingAssetAdapter(),
            runtime.NewEnvelopeFactory(),
            hostBrowserAccess: new TestHostBrowserAccess());
        var baseUri = await server.StartAsync();

        await AssertMissingApkAsync();
        var apkDirectory = Path.Combine(root.Path, "apk");
        Directory.CreateDirectory(apkDirectory);
        File.WriteAllText(Path.Combine(apkDirectory, "couchcoop-client.apk"), "stale-native-apk");
        await AssertMissingApkAsync();

        using var socket = new ClientWebSocket();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await socket.ConnectAsync(new UriBuilder(baseUri)
        {
            Scheme = "ws",
            Path = "/ws",
            Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0"
        }.Uri, deadline.Token);
        using var session = JsonDocument.Parse(await ReadWsMessageAsync(socket, deadline.Token));
        Expect(session.RootElement.GetProperty("type").GetString() == "session", "APK retirement fixture receives a session");
        Expect(!session.RootElement.TryGetProperty("androidApkUrl", out _),
            "sessions omit the retired APK URL even when an old APK remains installed");
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", deadline.Token);

        async Task AssertMissingApkAsync()
        {
            var response = await GetAsync(baseUri, "/couchcoop-client.apk");
            Expect(response.StatusLine.Contains("404 NotFound", StringComparison.Ordinal),
                "the retired native APK URL returns the static missing-file 404");
            using var error = JsonDocument.Parse(response.Body);
            Expect(error.RootElement.GetProperty("code").GetString() == "not-found",
                "the retired APK route uses the ordinary missing-file response");
            Expect(!response.Body.Contains("spa-index", StringComparison.Ordinal)
                   && !response.Body.Contains("stale-native-apk", StringComparison.Ordinal),
                "the retired APK URL serves neither the SPA fallback nor a stale APK");
        }
    }

    private static void AssertAnonymousConnectSession(JsonElement root)
    {
        Expect(root.GetProperty("type").GetString() == "session", "connect emits a one-time session reply");
        Expect(root.GetProperty("session").GetProperty("joined").GetBoolean() == false, "connect session is anonymous until an explicit join");
        Expect(root.GetProperty("session").GetProperty("connectionCount").GetInt32() == 0,
            "an anonymous session has no assigned-player connection count");
        Expect(root.GetProperty("capabilities").GetProperty("capabilities").GetArrayLength() >= 4, "session includes runtime capabilities");
        var browserActions = root.GetProperty("capabilities").GetProperty("supportedActions")
            .EnumerateArray().Select(action => (SemanticActionKind)action.GetProperty("kind").GetInt32()).ToArray();
        Expect(browserActions.Contains(SemanticActionKind.SelectMapNode) && browserActions.Contains(SemanticActionKind.SetScrollOffset),
            "session advertises the browser's active semantic actions");
        Expect(!browserActions.Contains(SemanticActionKind.ClaimReward), "session does not advertise reward claiming through a semantic action");
        Expect(root.GetProperty("notices")[0].GetProperty("capabilityId").GetString() == CouchCoopRuntimeHost.StateCapability, "session includes structured notices");
        Expect(root.GetProperty("screen").GetProperty("kind").GetString() == "run", "session classifies the current screen");
        Expect(!root.TryGetProperty("lobbyState", out _), "session message omits the redundant lobbyState re-encoding");
        Expect(!root.TryGetProperty("androidApkUrl", out _), "session message omits the retired native APK URL");
    }

    private static void AssertJoinedRunSession(JsonElement root)
    {
        Expect(root.GetProperty("type").GetString() == "session", "join emits an updated session reply");
        Expect(!root.TryGetProperty("androidApkUrl", out _), "joined sessions omit the retired native APK URL");
        Expect(root.GetProperty("session").GetProperty("name").GetString() == "Alice", "session exposes trimmed public browser name");
        Expect(root.GetProperty("session").GetProperty("playerId").GetString() == "Alice", "session exposes assigned internal player id");
        Expect(root.GetProperty("screen").GetProperty("kind").GetString() == "run", "run state is classified");
        Expect(root.GetProperty("assignmentNotices")[0].GetProperty("code").GetString() == "host-in-run", "run state emits structured notice");
        Expect(root.GetProperty("players").EnumerateArray().Count(player => player.GetProperty("name").GetString() == "Alice") == 1, "duplicate public names are collapsed");
        Expect(root.GetProperty("players").EnumerateArray().Any(player => player.GetProperty("name").GetString() == "Bob" && player.GetProperty("disconnected").GetBoolean()), "uncontrolled run players are marked disconnected");
        var publicIdentityFields = new[]
        {
            root.GetProperty("session"),
            root.GetProperty("players")
        };
        Expect(!publicIdentityFields.Any(element => ContainsPublicIdentityField(element, "slot")), "session does not expose public slot fields");
        Expect(!publicIdentityFields.Any(element => ContainsPublicIdentityField(element, "peer")), "session does not expose public peer fields");
        Expect(!publicIdentityFields.Any(element => ContainsPublicIdentityField(element, "index")), "session does not expose public index fields");
    }

    // The live scene-tree mirror: one pushed delta reaches the mirror client as a `scene-delta` frame carrying
    // the node's live local transform and node-local box.
    private static async Task AssertSceneBroadcastAsync(Uri baseUri, RecordingSpirectlRuntime runtime)
    {
        runtime.Mode = RuntimeStateMode.MultiplayerRun;
        using var mirror = new ClientWebSocket();
        await mirror.ConnectAsync(new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=1&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri, CancellationToken.None);
        using (var mirrorSession = JsonDocument.Parse(await ReadWsMessageAsync(mirror)))
        {
            AssertAnonymousConnectSession(mirrorSession.RootElement);
        }

        Expect(await WaitForSceneSubscriptionAsync(runtime, active: true),
            "the scene observer is registered before the test publishes its first delta");
        runtime.PushSceneDelta(BuildSampleSceneDelta());

        using var mirrorScene = JsonDocument.Parse(await ReadNextSceneDeltaMatchingAsync(
            mirror,
            // Placement rides in the node's local `transform` (origin = position), not the dropped legacy `rect`.
            // Match defensively so any unrelated delta (e.g. an empty on-connect keyframe) is skipped, not thrown on.
            root => TryReadFirstUpsertOriginX(root) == 100));
        Expect(mirrorScene.RootElement.GetProperty("type").GetString() == "scene-delta", "the mirror client receives scene-delta frames");
        Expect(mirrorScene.RootElement.GetProperty("full").GetBoolean(), "the keyframe delta is flagged full");
        Expect(mirrorScene.RootElement.GetProperty("screenType").GetString() == "run", "the scene delta carries the live screen type");
        Expect(mirrorScene.RootElement.GetProperty("upserts").GetArrayLength() == 1, "the scene delta carries the live node upserts");
        var placement = mirrorScene.RootElement.GetProperty("upserts")[0];
        Expect(placement.GetProperty("transform").GetProperty("origin").GetProperty("x").GetDouble() == 100, "scene node carries its local transform origin for the mirror");
        Expect(placement.GetProperty("localRect").GetProperty("size").GetProperty("x").GetDouble() == 320, "scene node carries its node-local box size for the mirror");

        await CloseWebSocketSilentlyAsync(mirror);
    }

    // STREAM GATE, end to end against the real hosted server.
    //
    // Product rule: a viewer connecting to a host that is on a MULTIPLAYER screen (lobby / saved game / mp run)
    // must NOT have the host's game streamed — and therefore rendered — behind its join picker. The gate is per
    // connection and CLIENT-driven (only the client computes the join mode), so what the host owes is: honour
    // `?watch=0` from the very first byte, honour the live `watch` message both ways, re-seed correctly on
    // re-enable, and — the actual CPU win — stop the scene producer once no viewer is watching.
    //
    // Every "the gated socket received nothing" assertion below is made while a SECOND, watching mirror is being
    // served frames from the same broadcast, so it proves the per-connection predicate rather than an idle host.
    private static async Task AssertSceneStreamGateAsync(
        Uri baseUri, RecordingSpirectlRuntime runtime, StreamingViewerDemand streamingDemand)
    {
        runtime.Mode = RuntimeStateMode.MultiplayerRun;

        // The previous suite's mirror socket is closing asynchronously; wait for its observer generation to end so
        // the accounting assertions below start from a known state.
        Expect(
            await WaitForSceneSubscriptionAsync(runtime, active: false),
            "the scene observer stops once the previous suite's last mirror client disconnects");
        Expect(await WaitForAsync(() => !streamingDemand.HasViewers),
            "the visual-freeze root walks park with that last viewer");

        // ---- 1. a GATED connection never starts the producer -----------------------------------------------
        using var gated = new ClientWebSocket();
        await gated.ConnectAsync(
            new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri,
            CancellationToken.None);
        using (var session = JsonDocument.Parse(await ReadWsMessageAsync(gated)))
        {
            AssertAnonymousConnectSession(session.RootElement);
        }

        await Task.Delay(150);
        Expect(
            !runtime.SceneSubscriptionActive,
            "a `watch=0` mirror connection does not start the scene observer (no producer walk while every viewer is on the picker)");
        Expect(!streamingDemand.HasViewers, "a gated socket does not start visual-freeze root walks");

        // The orphaned observer from the previous generation still drives the server's fan-out, so this exercises
        // the real per-connection predicate rather than merely an absent producer.
        runtime.PushSceneDelta(BuildSampleSceneDelta());
        await AssertNoSceneDeltaAsync(gated, "a gated connection receives ZERO scene bytes");

        // ---- 2. an explicitly watching current-contract connection restarts it ------------------------------
        using var watcher = new ClientWebSocket();
        await watcher.ConnectAsync(
            new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=1&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri,
            CancellationToken.None);
        using (var session = JsonDocument.Parse(await ReadWsMessageAsync(watcher)))
        {
            AssertAnonymousConnectSession(session.RootElement);
        }

        Expect(
            await WaitForSceneSubscriptionAsync(runtime, active: true),
            "a mirror connection with `watch=1` streams and starts the scene observer");
        Expect(await WaitForAsync(() => streamingDemand.HasViewers),
            "watch on resumes periodic visual-freeze scans");

        // A keyframe both clients' hosts can be measured against: node 1001 at originX 100.
        runtime.PushSceneDelta(BuildSampleSceneDelta());
        using (var frame = JsonDocument.Parse(await ReadNextSceneDeltaMatchingAsync(
            watcher, root => TryReadFirstUpsertOriginX(root) == 100)))
        {
            Expect(frame.RootElement.GetProperty("full").GetBoolean(), "the watching client receives the keyframe");
        }

        await AssertNoSceneDeltaAsync(
            gated,
            "the gated connection still receives nothing while the very same delta is served to a watching one");

        // ---- 3. `watch:on` re-seeds with a FRESH FULL keyframe ------------------------------------------------
        await SendWatchAsync(gated, true);
        using (var keyframe = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(gated, "scene-delta")))
        {
            var root = keyframe.RootElement;
            Expect(root.GetProperty("full").GetBoolean(), "re-enabling the stream sends a FULL keyframe, not an incremental delta");
            Expect(TryReadFirstUpsertOriginX(root) == 100, "the re-enable keyframe carries the host's CURRENT retained scene");
            Expect(
                root.GetProperty("orderedIds").EnumerateArray().Select(id => id.GetString()).SequenceEqual(["1001"]),
                "the re-enable keyframe carries the whole draw order");
        }

        // ---- 4. the order baseline is reset: the first structural send after the gap is a FULL array ----------
        await SendSceneAckAsync(watcher);
        runtime.PushSceneDelta(BuildSampleSceneDelta(id: "1002", originX: 250, full: false, orderedIds: ["1001", "1002"]));
        using (var incremental = JsonDocument.Parse(await ReadNextSceneDeltaMatchingAsync(
            gated, root => TryReadFirstUpsertOriginX(root) == 250)))
        {
            var root = incremental.RootElement;
            Expect(!root.GetProperty("full").GetBoolean(), "the post-keyframe send is incremental");
            Expect(
                !root.TryGetProperty("orderPatch", out _),
                "no order PATCH after a gap — the pre-gap baseline was dropped, so there is nothing to diff against");
            Expect(
                root.GetProperty("orderedIds").EnumerateArray().Select(id => id.GetString()).SequenceEqual(["1001", "1002"]),
                "the first structural send after a gap ships the FULL order array (a patch here would scramble the client's tree)");
        }

        // ---- 5. `watch:off` stops the bytes again -------------------------------------------------------------
        await SendWatchAsync(gated, false);
        await Task.Delay(150);
        await SendSceneAckAsync(watcher);
        runtime.PushSceneDelta(BuildSampleSceneDelta(id: "1003", originX: 400, full: false, orderedIds: ["1001", "1002", "1003"]));
        using (var served = JsonDocument.Parse(await ReadNextSceneDeltaMatchingAsync(
            watcher, root => TryReadFirstUpsertOriginX(root) == 400)))
        {
            Expect(served.RootElement.GetProperty("type").GetString() == "scene-delta", "the watching client keeps streaming");
        }

        await AssertNoSceneDeltaAsync(gated, "gating back off stops the bytes again");
        Expect(runtime.SceneSubscriptionActive, "the producer stays up while ANY viewer is still watching");

        // ---- 6. a re-enable after a connection HAS streamed drops the pre-gap order baseline ------------------
        // Unlike step 4 (a first-ever enable, whose baseline is null anyway), this connection has already been sent
        // a structural delta — so an un-reset coalescer WOULD now diff the next order against a pre-gap array the
        // client no longer holds. That renders as a subtly scrambled tree rather than an obvious failure, which is
        // exactly why it is asserted on the wire and not only in the coalescer unit test.
        await SendWatchAsync(gated, true);
        using (var keyframe = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(gated, "scene-delta")))
        {
            Expect(keyframe.RootElement.GetProperty("full").GetBoolean(), "re-enabling after a gap sends a FULL keyframe again");
            Expect(
                keyframe.RootElement.GetProperty("orderedIds").EnumerateArray().Select(id => id.GetString())
                    .SequenceEqual(["1001", "1002", "1003"]),
                "the second re-enable keyframe carries everything that changed while the connection was gated");
        }

        await SendSceneAckAsync(watcher);
        runtime.PushSceneDelta(BuildSampleSceneDelta(id: "1004", originX: 550, full: false, orderedIds: ["1001", "1002", "1003", "1004"]));
        using (var incremental = JsonDocument.Parse(await ReadNextSceneDeltaMatchingAsync(
            gated, root => TryReadFirstUpsertOriginX(root) == 550)))
        {
            var root = incremental.RootElement;
            Expect(
                !root.TryGetProperty("orderPatch", out _),
                "after a stream GAP the order baseline is dropped, so no patch is diffed against the pre-gap order");
            Expect(
                root.GetProperty("orderedIds").EnumerateArray().Select(id => id.GetString())
                    .SequenceEqual(["1001", "1002", "1003", "1004"]),
                "the first structural send after a gap ships the FULL order array");
        }

        // ---- 7. the STREAMING count — not the connection count — drives the producer ---------------------------
        await SendWatchAsync(gated, false);
        await CloseWebSocketSilentlyAsync(watcher);
        Expect(
            await WaitForSceneSubscriptionAsync(runtime, active: false),
            "the scene observer stops when the last WATCHING viewer leaves, even though a (gated) mirror client is still connected");
        Expect(await WaitForAsync(() => !streamingDemand.HasViewers),
            "the last watcher parks visual-freeze scans even with a gated socket connected");

        await SendWatchAsync(gated, true);
        Expect(
            await WaitForSceneSubscriptionAsync(runtime, active: true),
            "a gate flip alone restarts the scene observer (the streaming count is maintained across flips, not just connects)");
        Expect(await WaitForAsync(() => streamingDemand.HasViewers),
            "watch on after a gap resumes periodic visual-freeze scans");

        await CloseWebSocketSilentlyAsync(gated);
        Expect(
            await WaitForSceneSubscriptionAsync(runtime, active: false),
            "disconnecting a STREAMING connection gives its streaming count back (teardown reports the final gate state)");
        Expect(await WaitForAsync(() => !streamingDemand.HasViewers),
            "a streaming disconnect parks visual-freeze scans");
    }

    private static bool ContainsPublicIdentityField(JsonElement element, string fragment)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (ContainsPublicIdentityField(property.Value, fragment))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (ContainsPublicIdentityField(item, fragment))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static async Task AssertActionExecutionProbesAsync(ClientWebSocket ws, RecordingSpirectlRuntime runtime)
    {
        runtime.ResetActionProbe();
        var renderRef = await SendActionAsync(ws, new
        {
            type = "action",
            requestId = "browser:req:render",
            actionRefId = "render:end-turn",
            snapshotId = "snapshot:test",
            viewerId = "Alice",
            screenType = "combat"
        });
        Expect(renderRef.GetProperty("type").GetString() == "action-result", "render ref action returns result envelope");
        Expect(renderRef.GetProperty("requestId").GetString() == "browser:req:render", "render ref action preserves browser request id");
        Expect(renderRef.GetProperty("code").GetString() == BrowserActionErrorCodes.StaleActionRef, "render refs are rejected structurally in S9");

        // MAP TRAVEL FROM THE MIRROR. The mirror taps a map point it can only address by SCENE NODE
        // (`elementId`), and mirror actions always use the served process's local player, so two things must hold: the arg lands on
        // the NAMED ElementId field (spirectl's select-map-node validation reads MapNodeId-or-ElementId, not Values),
        // and the executor dispatches with the empty process-local perspective.
        runtime.ResetActionProbe();
        var mirrorTravelRequest = new BrowserActionRequestEnvelope(
            "action",
            "browser:req:map-node",
            SemanticActionId: "select-map-node",
            ScreenType: "run",
            Args: new Dictionary<string, JsonElement>
            {
                ["elementId"] = JsonSerializer.SerializeToElement("669410934510")
            });
        var mirrorTravel = await new BrowserActionExecutor(new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime))).ExecuteAsync(
            mirrorTravelRequest);
        Expect(mirrorTravel.Code is null, "a mirror connection may act without a bound viewer id");
        Expect(runtime.LastActionRequest?.Kind == SemanticActionKind.SelectMapNode, "select-map-node resolves to the SelectMapNode kind");
        Expect(runtime.LastActionRequest?.ElementId == "669410934510", "select-map-node maps args.elementId onto the named ElementId");
        Expect(string.IsNullOrEmpty(runtime.LastActionRequest?.PlayerId), "a mirror action with no bound seat acts with an empty (process-local) perspective");

        // Exercise every tooling enum member through the real LAN WebSocket boundary. New members
        // default to denied, and both viewer fields are request data rather than authority.
        foreach (var kind in Enum.GetValues<SemanticActionKind>())
        {
            var token = System.Text.RegularExpressions.Regex.Replace(kind.ToString(), "([a-z0-9])([A-Z])", "$1-$2").ToLowerInvariant();
            runtime.ResetActionProbe();
            var reply = await SendActionAsync(ws, new
            {
                type = "action",
                requestId = "browser:req:allowlist:" + token,
                semanticActionId = token,
                viewerId = "forged-player",
                viewerPlayerId = "p:1002",
                args = new { elementId = "42", mapNodeId = "map-node:1:2", offsetY = -1800, playerId = "p:1003" }
            });
            if (kind is SemanticActionKind.SelectMapNode or SemanticActionKind.SetScrollOffset)
            {
                Expect(runtime.LastActionRequest?.Kind == kind, "the product action reaches the runtime: " + token);
                Expect(string.IsNullOrEmpty(runtime.LastActionRequest?.PlayerId), "a mirror action uses process-local identity: " + token);
                Expect(runtime.LastActionRequest?.Values?.ContainsKey("playerId") != true, "generic arguments cannot override player scope");
                Expect(runtime.LastActionRequest?.ElementId == "42", "element addressing remains available");
                Expect(reply.GetProperty("result").GetProperty("error").GetProperty("code").GetString() == BrowserActionErrorCodes.InternalFailure, "upstream failure retains a stable code");
                Expect(!reply.GetRawText().Contains("semantic upstream failure", StringComparison.Ordinal), "upstream diagnostic text stays off the wire");
                Expect(reply.GetProperty("result").GetProperty("error").GetProperty("message").GetString() == "The game could not complete the action.", "the browser receives a generic failure");
                if (kind == SemanticActionKind.SetScrollOffset)
                {
                    Expect(runtime.LastActionRequest?.Values?["offsetY"] == "-1800", "scroll offset survives the boundary");
                }
            }
            else
            {
                Expect(reply.GetProperty("code").GetString() == BrowserActionErrorCodes.DisabledAction, "tooling action is refused: " + token);
                Expect(runtime.LastActionRequest is null, "refused action never reaches runtime: " + token);
            }
        }

        foreach (var actionId in new[] { "action:p:1002:disconnect-client", "debug-start-run", "future-tool-action", "disconnect-client:select-map-node:x", "action:set-scroll-offset" })
        {
            runtime.ResetActionProbe();
            var reply = await SendActionAsync(ws, new { type = "action", requestId = "browser:req:forged", semanticActionId = actionId, viewerPlayerId = "p:1002" });
            Expect(reply.GetProperty("code").GetString() == BrowserActionErrorCodes.DisabledAction, "qualified, debug and unknown commands are refused");
            Expect(runtime.LastActionRequest is null, "an alternate action-id spelling cannot reach runtime");
        }

        var previousConsole = HostOnlyInputGuard.ConsoleVisible;
        try
        {
            foreach (var visible in new[] { true, false })
            {
                HostOnlyInputGuard.ConsoleVisible = () => visible;
                foreach (var (actionId, kind) in new[] { ("select-map-node", SemanticActionKind.SelectMapNode), ("set-scroll-offset", SemanticActionKind.SetScrollOffset) })
                {
                    runtime.ResetActionProbe();
                    var reply = await SendActionAsync(ws, new { type = "action", requestId = "browser:req:console", semanticActionId = actionId, args = new { elementId = "42", offsetY = 50 } });
                    if (visible)
                        Expect(reply.GetProperty("code").GetString() == "host-only-ui" && runtime.LastActionRequest is null, "console blocks " + actionId);
                    else
                        Expect(runtime.LastActionRequest?.Kind == kind, "closed console allows " + actionId);
                }
            }
        }
        finally { HostOnlyInputGuard.ConsoleVisible = previousConsole; }

        var inputFailure = new BrowserInputExecutor(new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime))).Execute(
            new BrowserInputRequestEnvelope("input", "input-private-error", BrowserInputKinds.Key, Key: "KeyA"));
        Expect(inputFailure?.Code == BrowserActionErrorCodes.InternalFailure
            && inputFailure.Message == "The game could not apply the input.",
            "raw input failures retain stable codes and keep runtime diagnostics off the wire");

        var executor = new BrowserActionExecutor(new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime)));
        runtime.ResetActionProbe();
        await executor.ExecuteAsync(mirrorTravelRequest with { ViewerId = "forged", ViewerPlayerId = "p:1002" });
        Expect(string.IsNullOrEmpty(runtime.LastActionRequest?.PlayerId), "forged browser identity fields cannot override the process-local perspective");
    }

    private static async Task AssertSessionLifecycleProbesAsync(Uri baseUri, ClientWebSocket alicePrimary, RecordingSpirectlRuntime runtime)
    {
        using var aliceSecond = new ClientWebSocket();
        await aliceSecond.ConnectAsync(new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri, CancellationToken.None);
        await DrainConnectAsync(aliceSecond);
        var aliceSecondJoined = await SendJoinAsync(aliceSecond, "browser:req:join-alice-2", "Alice");
        Expect(aliceSecondJoined.GetProperty("session").GetProperty("connectionCount").GetInt32() == 2, "second socket increments same-name connection count");
        Expect(PlayerConnectionCount(aliceSecondJoined, "Alice") == 2, "same-name run player reports both sockets");

        using var bob = new ClientWebSocket();
        await bob.ConnectAsync(new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri, CancellationToken.None);
        await DrainConnectAsync(bob);
        var bobJoined = await SendJoinAsync(bob, "browser:req:join-bob", "Bob");
        Expect(bobJoined.GetProperty("session").GetProperty("name").GetString() == "Bob", "run picker can join an existing run player");
        Expect(PlayerConnectionCount(bobJoined, "Bob") == 1, "joining controlled run player does not require exclusive ownership");

        var semanticFallback = await SendActionAsync(alicePrimary, new
        {
            type = "action",
            requestId = "browser:req:fallback-viewer",
            semanticActionId = "select-map-node",
            args = new { elementId = "42" },
            screenType = "run"
        });
        Expect(semanticFallback.GetProperty("result").GetProperty("error").GetProperty("code").GetString() == BrowserActionErrorCodes.InternalFailure, "an allowed action reaches the runtime after joining");
        Expect(string.IsNullOrEmpty(runtime.LastActionRequest?.PlayerId), "mirror actions retain process-local scope after joining");

        await aliceSecond.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        await alicePrimary.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        await bob.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);

        // Roster is eventually consistent after a close (server teardown runs after the close ACK); wait for the
        // disconnects to land before the observing connect below reads the roster.
        await WaitForRosterAsync(baseUri, session => PlayerDisconnected(session, "Alice") && PlayerDisconnected(session, "Bob"));

        using var runObserver = new ClientWebSocket();
        await runObserver.ConnectAsync(new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri, CancellationToken.None);
        var runObserverSession = await DrainConnectAsync(runObserver);
        Expect(PlayerDisconnected(runObserverSession, "Alice"), "run player remains visible and disconnected after last socket closes");
        Expect(PlayerDisconnected(runObserverSession, "Bob"), "joined run player remains visible and disconnected after last socket closes");

        runtime.Mode = RuntimeStateMode.Lobby;
        var lobbyState = await SendJoinAsync(runObserver, "browser:req:join-charlie", "Charlie");
        Expect(lobbyState.GetProperty("session").GetProperty("name").GetString() == "Charlie", "new lobby name creates lobby-only identity");
        Expect(lobbyState.GetProperty("players").EnumerateArray().Any(player => player.GetProperty("name").GetString() == "Charlie"), "lobby-only identity appears while connected");
        await runObserver.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);

        // Same eventual consistency: wait for Charlie's lobby-only identity to be reaped after its last socket closes.
        await WaitForRosterAsync(baseUri, session => !session.GetProperty("players").EnumerateArray()
            .Any(player => player.GetProperty("name").GetString() == "Charlie"));

        using var lobbyObserver = new ClientWebSocket();
        await lobbyObserver.ConnectAsync(new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri, CancellationToken.None);
        var lobbyObserverSession = await DrainConnectAsync(lobbyObserver);
        Expect(!lobbyObserverSession.GetProperty("players").EnumerateArray().Any(player => player.GetProperty("name").GetString() == "Charlie"), "lobby-only identity is removed after last close");
        await lobbyObserver.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    // Binary-safe GET: the body is kept as raw bytes (GetAsync UTF-8 decodes it, which corrupts a clip
    // stream). Used to assert the /spines/ SpineClipWire body byte-for-byte.
    private static async Task AssertWebSocketContractAsync(Uri baseUri)
    {
        const string canonical = "watch=1&staticBg=0&cardFlight=1&handTween=1&trailDrive=0";
        foreach (var query in new[]
                 {
                     "watch=1&staticBg=0&cardFlight=1&handTween=1",
                     "watch=true&staticBg=0&cardFlight=1&handTween=1&trailDrive=0",
                     "watch=1&staticBg=on&cardFlight=1&handTween=1&trailDrive=0",
                     "watch=1&staticBg=0&cardFlight=off&handTween=1&trailDrive=0",
                     "watch=1&staticBg=0&cardFlight=1&handTween=1&trailDrive=yes",
                 })
        {
            var rejected = await GetWebSocketUpgradeRawAsync(baseUri, "/ws?" + query);
            Expect(rejected.StatusLine.Contains("400 BadRequest", StringComparison.Ordinal), $"non-canonical websocket query is rejected at admission: {query}");
            Expect(Encoding.UTF8.GetString(rejected.Body).Contains("invalid-websocket-contract", StringComparison.Ordinal), $"websocket contract rejection is structured: {query}");
        }

        using var accepted = new ClientWebSocket();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await accepted.ConnectAsync(
            new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = canonical }.Uri,
            deadline.Token);
        Expect(accepted.State == WebSocketState.Open, "the canonical websocket contract is admitted");
        using (var session = JsonDocument.Parse(await ReadWsMessageAsync(accepted, deadline.Token)))
        {
            Expect(session.RootElement.GetProperty("type").GetString() == "session",
                "the canonical websocket contract receives its session envelope");
        }

        await accepted.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", deadline.Token);
    }

    private static async Task AssertServerReloadClosesWebSocketAsync(
        CouchCoopBrowserServer server,
        Uri baseUri,
        StreamingViewerDemand streamingDemand)
    {
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws", Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri, CancellationToken.None);
        _ = await DrainConnectAsync(socket);
        var readReload = ReadNextWsMessageOfTypeAsync(socket, "server-reload");
        var stop = server.StopGenerationAsync("server-reload");
        var message = await readReload;
        await CloseWebSocketSilentlyAsync(socket);
        await stop;
        Expect(await WaitForAsync(() => !streamingDemand.HasViewers),
            "server reload releases all visual-freeze scan demand");
        // Model an already-dispatched old-generation WS reaching registration after StopGenerationAsync took
        // its connection snapshot. Its local version would be newer than teardown's without the stop guard.
        typeof(CouchCoopBrowserServer).GetMethod(
            "RegisterSceneStreaming", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(server, [true]);
        Expect(!streamingDemand.HasViewers && server.BgSkipStateForTest().StreamingMirrorConnections == 0,
            "a late old-generation stream registration cannot revive zero-viewer scans");
        // The same stopped-generation check is at WebSocket admission: a request dispatched by the old
        // generation after its connection snapshot must terminate, not linger open without scene updates.
        using (var late = new ClientWebSocket())
        {
            try
            {
                await late.ConnectAsync(new UriBuilder(baseUri)
                {
                    Scheme = "ws", Path = "/ws",
                    Query = "watch=1&staticBg=0&cardFlight=1&handTween=1&trailDrive=0"
                }.Uri, CancellationToken.None);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var first = await ReadWsMessageAsync(late, deadline.Token);
                var second = first.Length == 0 ? first : await ReadWsMessageAsync(late, deadline.Token);
                Expect(second.Length == 0, "an old-generation socket closes after its reload admission check");
            }
            catch (WebSocketException)
            {
                // Closing before ClientWebSocket completes its handshake is the same rejected admission.
            }
        }
        Expect(!streamingDemand.HasViewers,
            "the rejected old-generation socket cannot resume visual-freeze scans");
        using var document = JsonDocument.Parse(message);
        Expect(document.RootElement.GetProperty("type").GetString() == "server-reload", "server reload sends a structured WebSocket reload signal");
        Expect(document.RootElement.GetProperty("reason").GetString() == "server-reload", "server reload signal carries reload reason");
    }

    // The per-seat status and the join gate were completely inert on a
    // real host: HotReloadableBrowserServerHost owns the TCP listener and hands each accepted socket straight to a
    // generation's HandleClientAsync, so StartAsync — where the seat directory used to be built — never ran. Every
    // connection therefore got the null "no opinion" directory, which reports EVERY seat ready and refuses no join,
    // no matter what MirrorSeatDirectory would have decided. Every other test in this file calls StartAsync, which
    // is precisely why the suite never saw it; this one deliberately does not.
    private static async Task SeatDirectoryIsLiveOnTheConnectionPathWithoutStartAsync()
    {
        using var root = new TempStaticRoot();
        var envelopeFactory = new RecordingSpirectlRuntime().NewEnvelopeFactory();
        using var manager = new HeadlessClientManager(launcher: _ => null, registerProcessExit: false);
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(root.Path),
            new CapturingAssetAdapter(),
            envelopeFactory,
            headlessManager: manager,
            isHeadlessClient: false, hostBrowserAccess: new TestHostBrowserAccess());

        // Deliberately NO StartAsync: this is the shipped hot-reload generation's lifecycle.
        var statuses = server.MirrorSeats().Evaluate(new HashSet<ulong>(), MirrorSeatDirectory.RunMirrorMode);
        Expect(statuses.Count > 0, "the connection path's seat directory has a real seat table without StartAsync");
        Expect(
            statuses.Values.All(status => status.Status == MirrorSeatStatuses.Offline),
            "…and it actually judges — mid-run, seats with no instance read offline instead of the null "
            + "directory's blanket ready");
    }

    private async Task AssertAssetBinaryCacheAsync()
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "couchcoop-asset-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var inner = new CountingAssetAdapter([7, 8, 9], "image/png");
            var cache = new SpirectlAssetBinaryCache(root);
            Expect(cache.IsEnabled, "asset binary cache is enabled for an explicit root");
            var cached = new CachedSpirectlAssetHttpAdapter(inner, cache);
            const string key = "model://characters/ironclad/characterSelectBgSpineStill";

            var miss = await cached.TryGetAssetAsync(key);
            Expect(miss.Error is null && miss.Bytes is { Length: 3 }, "first asset request returns bytes");
            Expect(miss.Headers.TryGetValue("X-Cache", out var missStatus) && missStatus == "MISS", "first asset request is a cache MISS");
            Expect(inner.Calls == 1, "first asset request hits the inner seam");

            var hit = await cached.TryGetAssetAsync(key);
            Expect(hit.Error is null && hit.Bytes is { Length: 3 } && hit.Bytes[0] == 7, "cached asset request returns the stored bytes");
            Expect(hit.ContentType == "image/png", "cached asset request preserves the content type");
            Expect(hit.Headers.TryGetValue("X-Cache", out var hitStatus) && hitStatus == "HIT", "second asset request is a cache HIT");
            Expect(inner.Calls == 1, "cache HIT does not re-hit the inner seam");

            // Format-aware cache key: raster bytes are a separate entry from the raw resource. The prior two calls
            // used the default raw format.
            const string resKey = "res://images/atlases/card_atlas.sprites/status/slimed.tres";
            var rawResMiss = await cached.TryGetAssetAsync(resKey, CouchCoopResourceFormat.Raw);
            Expect(rawResMiss.Headers.TryGetValue("X-Cache", out var rawResStatus) && rawResStatus == "MISS", "raw .tres request is a cache MISS");
            Expect(inner.Calls == 2, "raw .tres request hits the inner seam");

            var rawResHit = await cached.TryGetAssetAsync(resKey, CouchCoopResourceFormat.Raw);
            Expect(rawResHit.Headers.TryGetValue("X-Cache", out var rawResHitStatus) && rawResHitStatus == "HIT", "raw .tres request caches under the bare key");
            Expect(inner.Calls == 2, "raw .tres HIT does not re-hit the inner seam");

            // The raster (`png`) variant is an independent cache entry — a raw `[gd_resource]`
            // text hit must never be served for a raster request (that is exactly the white-quads bug).
            var pngResMiss = await cached.TryGetAssetAsync(resKey, CouchCoopResourceFormat.Png);
            Expect(pngResMiss.Headers.TryGetValue("X-Cache", out var pngResStatus) && pngResStatus == "MISS", "png .tres variant is a SEPARATE cache MISS (format-qualified key)");
            Expect(inner.Calls == 3, "png .tres variant hits the inner seam independently of raw");

            var pngResHit = await cached.TryGetAssetAsync(resKey, CouchCoopResourceFormat.Png);
            Expect(pngResHit.Headers.TryGetValue("X-Cache", out var pngResHitStatus) && pngResHitStatus == "HIT", "png .tres variant caches under its own key");
            Expect(inner.Calls == 3, "png .tres HIT does not re-hit the inner seam");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
