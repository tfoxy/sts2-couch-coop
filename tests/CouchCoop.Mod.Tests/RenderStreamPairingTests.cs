using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using CouchCoop.Mod.Diagnostics;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Session;
using CouchCoop.MirrorProtocol.Envelopes;

// Capture seats launch in standby with isolated environments and a default presentation. Each configured seat
// can arm independently; legacy join renderer/aspect fields remain parseable without choosing a launch role.
// Pure decisions, real ProcessStartInfo environments and the manager over a fake launcher; no engine or game.
internal static class RenderStreamPairingTests
{
    public const string Verb = "render-stream-pairing";

    private const string Extension = "/opt/capture/render_stream_capture.gdextension";
    private const string Calibration = "/opt/capture/calibration.json";
    private static readonly string Token = new('7', 64);

    public static async Task RunAsync()
    {
        DescriptorsAcceptOnlyTheCurrentStreamProtocol();
        ConfigResolvesTheCalibrationBesideTheCapture();
        APackagedCaptureIsTheFallback();
        AllowedOriginsAreTheHostPageAndValidExtras();
        LaunchEnvironmentIsTheAcceptanceTable();
        TheNetModuleAddsWebTransport();
        HostCaptureUsesAPrivateEnvironment();
        HostCaptureFailuresKeepTheMirror();
        HostEnvironmentReachesBothReaders();
        PresentationWidthFollowsTheAspect();
        TheFloat32GuardMatchesGodot();
        TheCapIsTheOperatorsSetting();
        LaunchDefaultsToBasePresentation();
        TheAspectIsReadFromTheWire();
        NoSeatInheritsTheCapture();
        ALaunchUsesTheSlotsBandPortByDefault();
        await EveryConfiguredSeatLoadsTheCaptureAsync();
        await AnUnconfiguredHostNeverStreamsAsync();
        await AnUnavailableHubSkipsOnlyItsCaptureAsync();
        await AnUnavailableEvidenceDirectorySkipsOnlyItsCaptureAsync();
        await AReusedSeatKeepsItsRoleAsync();
        await AJoinsAspectDoesNotSetLaunchWidthAsync();
        DescriptorOnlyForTheStreamingSeatAndAnAllowedOrigin();
        DescriptorNeedsAWellFormedToken();
        DescriptorOffersWebTransportWithItsCertificate();
        DescriptorJsonOmitsAbsentMembers();
        LanPageOriginsAreTheHostsOwnPages();
        LanLaunchListensOnEveryInterface();
        LanPairReachesLaunchWithoutFiles();
        LanReadsTheSecureOriginCertificate();
        await LanReadsTheDirectIpLeafAsync();
        LanDescriptorMatrix();
        LanOfferIsAlwaysMade();
        TheTokenIsNeverLogged();
        HostCaptureVariableIsConfigurationNotAWarning();
        RunItemTaggerTests();
    }

    public static void RunItemTaggerTests()
    {
        ItemTaggerGroupsMatchTheModules();
        ItemTaggerGroupNamesMatchTheSharedTable();
        ItemTaggerReadsParentFactsOnlyForCreatureNames();
        RenderStreamItemTaggerTests.Run();
        Console.WriteLine("render-stream tagger: 3 identity checks passed.");
    }

    private const string Library = "/fake/library.so";
    private const string LinuxRecord = "{\"engine\":{\"platform\":\"linux-x86_64\",\"build_id\":\"aabb\"}}";
    private static string ReadCaptureFile(string path) => path.EndsWith(".gdextension", StringComparison.Ordinal) ? Descriptor : LinuxRecord;
    private const string Descriptor = "[libraries]\nlinux.x86_64 = \"/fake/library.so\"";

    private static RenderCaptureAvailability.PeIdentity? UnexpectedPeIdentity()
        => throw new Exception("Linux must not read PE identity");

    private static void ConfigResolvesTheCalibrationBesideTheCapture()
    {
        var files = new HashSet<string> { Extension, Calibration, "/elsewhere/cal.json" };
        var beside = StreamingSeatLaunch.ResolveConfig(Extension, null, path => path == Library || files.Contains(path), null,
            ReadCaptureFile, "linux", "x86_64",
            directory => files.Where(path => Path.GetDirectoryName(path) == directory), UnexpectedPeIdentity, () => "aabb");
        Assert(beside.Config == new StreamingSeatLaunch.Config(Extension, Calibration),
            "no calibration variable: the calibration record next to the capture");
        var named = StreamingSeatLaunch.ResolveConfig(Extension, " /elsewhere/cal.json ", path => path == Library || files.Contains(path), null,
            ReadCaptureFile, "linux", "x86_64",
            directory => files.Where(path => Path.GetDirectoryName(path) == directory), UnexpectedPeIdentity, () => "aabb");
        Assert(named.Config?.Calibration == "/elsewhere/cal.json", "a calibration variable wins");

        var unset = StreamingSeatLaunch.ResolveConfig(null, null, path => path == Library || files.Contains(path), null,
            ReadCaptureFile, "linux", "x86_64",
            directory => files.Where(path => Path.GetDirectoryName(path) == directory), UnexpectedPeIdentity, () => "aabb");
        Assert(unset.Config is null && unset.Refusal is null, "an unconfigured host is simply off, with nothing to say");
        Assert(StreamingSeatLaunch.ResolveConfig(Extension, "cal.json", path => path == Library || files.Contains(path), null,
            ReadCaptureFile, "linux", "x86_64",
            directory => files.Where(path => Path.GetDirectoryName(path) == directory), UnexpectedPeIdentity, () => "aabb").Refusal is not null,
            "a relative calibration path is refused");
        Assert(StreamingSeatLaunch.ResolveConfig(Extension, "/missing.json", path => path == Library || files.Contains(path), null,
            ReadCaptureFile, "linux", "x86_64",
            directory => files.Where(path => Path.GetDirectoryName(path) == directory), UnexpectedPeIdentity, () => "aabb").Refusal is not null,
            "a missing calibration record is refused");
        Assert(StreamingSeatLaunch.ResolveConfig(Extension, null, path => path is Library or Extension, null,
            ReadCaptureFile, "linux", "x86_64",
            directory => files.Where(path => Path.GetDirectoryName(path) == directory), UnexpectedPeIdentity, () => "aabb").Refusal is not null,
            "a capture without its calibration record is refused");
        Assert(StreamingSeatLaunch.ResolveConfig("capture.gdextension", null, _ => true, null,
            ReadCaptureFile, "linux", "x86_64",
            directory => files.Where(path => Path.GetDirectoryName(path) == directory), UnexpectedPeIdentity, () => "aabb").Refusal is not null,
            "a relative capture path is refused");
    }

    private static void APackagedCaptureIsTheFallback()
    {
        // A released payload: the lane assembly sits one directory below the shared tree that carries render-capture/.
        var root = Path.Combine(Path.GetTempPath(), "cc-payload");
        var packaged = Path.Combine(root, "render-capture", "linux", "render_stream_capture.gdextension");
        var packagedCalibration = Path.Combine(Path.GetDirectoryName(packaged)!, "calibration.stable");
        var files = new HashSet<string> { packaged, packagedCalibration, Extension, Calibration };
        var lane = Path.Combine(root, "lanes", "0.103.0");

        var fromLane = StreamingSeatLaunch.ResolveConfig(null, null, path => path == Library || files.Contains(path), lane,
            ReadCaptureFile, "linux", "x86_64",
            directory => files.Where(path => Path.GetDirectoryName(path) == directory), UnexpectedPeIdentity, () => "aabb");
        Assert(fromLane.Config == new StreamingSeatLaunch.Config(packaged, packagedCalibration),
            $"no variable: the payload's own capture and its extensionless calibration: {fromLane.Refusal}");
        var flat = StreamingSeatLaunch.ResolveConfig(null, null, path => path == Library || files.Contains(path), root,
            ReadCaptureFile, "linux", "x86_64",
            directory => files.Where(path => Path.GetDirectoryName(path) == directory), UnexpectedPeIdentity, () => "aabb");
        Assert(flat.Config?.Extension == packaged, "a flat dev deploy resolves the same directory");
        var operatorWins = StreamingSeatLaunch.ResolveConfig(Extension, null, path => path == Library || files.Contains(path), lane,
            ReadCaptureFile, "linux", "x86_64",
            directory => files.Where(path => Path.GetDirectoryName(path) == directory), UnexpectedPeIdentity, () => "aabb");
        Assert(operatorWins.Config == new StreamingSeatLaunch.Config(Extension, Calibration),
            "an operator's capture wins over the packaged one");
        var none = StreamingSeatLaunch.ResolveConfig(null, null, path => path is Library or Extension, lane,
            ReadCaptureFile, "linux", "x86_64",
            directory => files.Where(path => Path.GetDirectoryName(path) == directory), UnexpectedPeIdentity, () => "aabb");
        Assert(none.Config is null && none.Refusal is null, "a payload without a capture is simply off");
    }

    private static void AllowedOriginsAreTheHostPageAndValidExtras()
    {
        var plain = StreamingSeatLaunch.AllowedOrigins(13337, null);
        Assert(plain is ["http://127.0.0.1:13337", "http://localhost:13337"], "the host's own loopback page, both spellings");

        var extras = StreamingSeatLaunch.AllowedOrigins(13338,
            " http://127.0.0.1:5190 ,https://Example.test:1,http://127.0.0.1:5190/,http://[::1]:5190,ftp:/x,"
            + "http://127.0.0.1:0,http://127.0.0.1:13338,http://lan-box.local:13338");
        Assert(extras is ["http://127.0.0.1:13338", "http://localhost:13338", "http://127.0.0.1:5190",
                "http://[::1]:5190", "http://lan-box.local:13338"],
            $"valid extras appended once, malformed ones dropped (the capture would refuse the whole list): {string.Join(' ', extras)}");
    }

    private static void LaunchEnvironmentIsTheAcceptanceTable()
    {
        var textures = new StreamingSeatLaunch.TextureLaunch(() => "/home/p/couch-coop/cache/textures", null, ProcessorCount: 3, SeatCount: 1);
        var env = StreamingSeatLaunch.Environment(new StreamingSeatLaunch.Config(Extension, Calibration),
            StreamingSeatLaunch.HubPortForSlot(2), "/home/p/couch-coop/render-stream/slot-2",
            StreamingSeatLaunch.AllowedOrigins(13337, null), textures: textures);
        var expected = new Dictionary<string, string>
        {
            ["COUCHCOOP_STREAMING_SEAT"] = "1",
            ["COUCHCOOP_HOST_BROWSER_ORIGIN"] = "",
            ["COUCHCOOP_RENDER_CAPTURE_EXTENSION"] = Extension,
            ["GRC_MODE"] = "standby",
            ["GRC_HEADLESS_TEXTURE_RELEASE"] = "always",
            [StreamingSeatLaunch.MaxPresentationWidthEnvironmentVariable] = "2520",
            ["GRC_CALIBRATION"] = Calibration,
            ["GRC_LIVE_LISTEN"] = "127.0.0.1:13366",
            ["GRC_LIVE_CARRIERS"] = "ws",
            ["GRC_STREAM_VERSION"] = "24",
            ["GRC_RESOURCE_HINTS"] = "integrator",
            ["GRC_RESOURCE_HINT_PATHS"] = CouchCoopStreamPreload.BuildHintPaths(CouchCoopAtlasManifest.Pages),
            ["GRC_LIVE_AUTH"] = "token",
#if COUCHCOOP_DEV_PATHS
            ["GRC_EVIDENCE_DIR"] = "/home/p/couch-coop/render-stream/slot-2",
#endif
            ["GRC_LIVE_ALLOWED_ORIGINS"] = "http://127.0.0.1:13337,http://localhost:13337",
            ["GRC_LIVE_MAX_CONNECTIONS"] = "64",
            ["GRC_LIVE_MAX_TRACKS"] = "64",
            ["GRC_LIVE_HELLO_TIMEOUT_MS"] = "30000",
            ["GRC_LIVE_CODING"] = "zstd-base",
            ["GRC_HOOK_LOG"] = "off",
            ["GRC_ADOPT"] = "arm",
            ["GRC_UNKNOWN_ITEM"] = "skip",
            ["GRC_TEXTURE_DECODE"] = "engine",
            ["GRC_TEXTURE_WORKERS"] = "2",
            ["GRC_TEXTURE_DELIVERY"] = "astc",
            ["GRC_TEXTURE_CACHE_DIR"] = "/home/p/couch-coop/cache/textures",
            ["GRC_TEXTURE_CACHE_MAX_BYTES"] = "1073741824",
            ["GRC_TEXTURE_CACHE_ENCODINGS"] = "astc,opacity",
            ["GRC_TEXTURE_ENCODE_WORKERS"] = "1",
            ["GRC_OPACITY_MAPS"] = "on",
            ["GRC_ROOT_SIZE"] = "presentation:1920x1080",
            ["GRC_MIRROR_MAX_ITEMS"] = "32768",
            ["GRC_MIRROR_MAX_COMMANDS"] = "16384",
            ["GRC_RESOURCE_MAX_PAYLOAD_BYTES"] = "268435456",
            ["GRC_RESOURCE_BUDGET_BYTES"] = "8589934592",
            ["GRC_RESOURCE_FORMATS"] = "L8,LA8,R8,RG8,RGB8,RGBA8,RGBAH,RF,RGF,RGBF,RGBAF",
            ["GRC_RESOURCE_INLINE_MAX_BYTES"] = "4096",
            ["GRC_PERF_TIMELINE_MAX_BYTES"] = "8388608",
            ["GRC_MESH_DYNAMIC"] = "auto",
            ["GRC_ITEM_META"] = "scene,path,script,groups,instance_id,mouse_filter,meta",
        };
        Assert(env.Count == expected.Count && expected.All(kv => env.TryGetValue(kv.Key, out var v) && v == kv.Value),
            "the streaming seat's environment is exactly the acceptance table: "
            + string.Join(' ', env.Where(kv => !expected.TryGetValue(kv.Key, out var v) || v != kv.Value).Select(kv => $"{kv.Key}={kv.Value}")));
        Assert(!env.ContainsKey("GRC_VIEWPORTS"), "viewport surfaces use the capture default");
        Assert(!env.ContainsKey("GRC_CANVAS_TEXTURE_RESOLVE"), "seats do not need pre-load CanvasTexture resolution");
        Assert(!env.ContainsKey("GRC_VALIDATION_LOG"), "the capture uses its default validation logging");
        Assert(!env.ContainsKey("GRC_RESOURCE_STORE_DIR") && !env.ContainsKey("GRC_STREAM_PATCH_OUT"),
            "a live-only seat writes no recording and no store to disk");
        var derived = StreamingSeatLaunch.Environment(
            new StreamingSeatLaunch.Config(Extension, "", AbiTable: "/opt/capture/abi-table.godot-4.5.1-rendering-server"),
            StreamingSeatLaunch.HubPortForSlot(2), "/ev", StreamingSeatLaunch.AllowedOrigins(13337, null), textures: textures);
        Assert(!derived.ContainsKey("GRC_CALIBRATION")
               && derived["GRC_ABI_TABLE"] == "/opt/capture/abi-table.godot-4.5.1-rendering-server"
               && derived.Count == env.Count,
            "a derived calibration hands the capture its ABI table in place of a record");
        Assert(StreamingSeatLaunch.HubPortForSlot(3) == HeadlessClientManager.SlotToPort(3) + 9
               && StreamingSeatLaunch.HubPortForSlot(3) < HeadlessClientManager.SlotToPort(4),
            "the hub port is the last of the slot's own band, stable per slot");
    }

    private static void TheNetModuleAddsWebTransport()
    {
        const string net = "/opt/capture/librender_stream_net.so";
        var files = new HashSet<string> { Extension, Calibration, net };
        var found = StreamingSeatLaunch.ResolveConfig(Extension, null, path => path == Library || files.Contains(path), null,
            ReadCaptureFile, "linux", "x86_64",
            directory => files.Where(path => Path.GetDirectoryName(path) == directory), UnexpectedPeIdentity, () => "aabb");
        Assert(found.Config == new StreamingSeatLaunch.Config(Extension, Calibration, NetModule: net),
            "the net module beside the capture is found");
        var without = StreamingSeatLaunch.ResolveConfig(Extension, null, new HashSet<string> { Extension, Calibration, Library }.Contains, null,
            ReadCaptureFile, "linux", "x86_64", _ => [Calibration], UnexpectedPeIdentity, () => "aabb");
        Assert(without.Config is { NetModule: null }, "no net module beside the capture: none");

        var env = StreamingSeatLaunch.Environment(found.Config!, StreamingSeatLaunch.HubPortForSlot(2), "/ev",
            StreamingSeatLaunch.AllowedOrigins(13337, null));
        Assert(env["GRC_LIVE_CARRIERS"] == "ws,wt" && env["GRC_LIVE_NET_MODULE"] == net
               && env["GRC_LIVE_WT_LISTEN"] == "127.0.0.1:13366" && env["GRC_LIVE_WT_CERT"] == "self",
            "with the module: WebSocket and WebTransport on one port number, the module named, a self-signed certificate");
        Assert(env["GRC_LIVE_LISTEN"] == "127.0.0.1:13366" && !env.ContainsKey("GRC_LIVE_EXPOSE")
               && !env.ContainsKey("GRC_LIVE_TLS_CERT_PEM"),
            "still loopback only, with no consumer certificate");
        var plain = StreamingSeatLaunch.Environment(without.Config!, StreamingSeatLaunch.HubPortForSlot(2), "/ev",
            StreamingSeatLaunch.AllowedOrigins(13337, null));
        Assert(plain["GRC_LIVE_CARRIERS"] == "ws" && !plain.ContainsKey("GRC_LIVE_NET_MODULE") && !plain.ContainsKey("GRC_LIVE_WT_LISTEN"),
            "without it: WebSocket alone (listing wt with no module would refuse the whole listener)");

        var root = Path.Combine(Path.GetTempPath(), "cc-payload");
        var packaged = Path.Combine(root, "render-capture", "linux", "render_stream_capture.gdextension");
        var payload = new HashSet<string> { packaged, Path.Combine(Path.GetDirectoryName(packaged)!, "calibration.stable"),
            Path.Combine(Path.GetDirectoryName(packaged)!, "librender_stream_net.so") };
        Assert(StreamingSeatLaunch.ResolveConfig(null, null, path => path == Library || payload.Contains(path), root,
            ReadCaptureFile, "linux", "x86_64", _ => payload, UnexpectedPeIdentity, () => "aabb").Config?.NetModule
               == Path.Combine(Path.GetDirectoryName(packaged)!, "librender_stream_net.so"),
            "a deployed render-capture/ carries the net module beside the capture");
    }

    private static void PresentationWidthFollowsTheAspect()
    {
        const int cap = StreamingSeatLaunch.DefaultMaxPresentationWidth;
        Assert(cap == 2520, "the default cap is 21:9 at 1080, the old renderer's");
        foreach (var absent in new double?[] { null, double.NaN, double.PositiveInfinity, double.NegativeInfinity, 0, -1.5, 0.2, 5.01, 100 })
        {
            Assert(StreamingSeatLaunch.PresentationWidth(absent, cap) == 1920, $"no usable aspect ({absent}) is the 16:9 base");
        }
        Assert(StreamingSeatLaunch.PresentationWidth(16.0 / 9.0, cap) == 1920, "16:9 is the base");
        Assert(StreamingSeatLaunch.PresentationWidth(4.0 / 3.0, cap) == 1920, "narrower than 16:9 clamps up to the base");
        Assert(StreamingSeatLaunch.PresentationWidth(0.25, cap) == 1920, "a portrait phone (in range) clamps to the base");
        Assert(StreamingSeatLaunch.PresentationWidth(2340.0 / 1080.0, cap) == 2340, "19.5:9 is 2340 (and survives the guard)");
        Assert(StreamingSeatLaunch.PresentationWidth(21.0 / 9.0, cap) == 2520, "21:9 is 2520 (and survives the guard)");
        Assert(StreamingSeatLaunch.PresentationWidth(3.0, cap) == 2520, "wider than the cap is the cap");
        Assert(StreamingSeatLaunch.PresentationWidth(5.0, cap) == 2520, "the widest accepted aspect is the cap too");
        Assert(StreamingSeatLaunch.PresentationWidth(2341.0 / 1080.0, cap) == 2340, "an odd width is made even (down)");
        Assert(StreamingSeatLaunch.PresentationWidth(2000.4 / 1080.0, cap) == 2000, "1080 * aspect is rounded first");
        // The guard steps a width Godot would floor to W-1 down to the next even width it reproduces.
        Assert(StreamingSeatLaunch.PresentationWidth(1940.0 / 1080.0, cap) == 1938, "1940 -> 1938");
        Assert(StreamingSeatLaunch.PresentationWidth(2234.0 / 1080.0, cap) == 2232, "2234 -> 2232");
        Assert(StreamingSeatLaunch.PresentationWidth(2260.0 / 1080.0, cap) == 2258, "2260 -> 2258");
        Assert(StreamingSeatLaunch.PresentationWidth(2382.0 / 1080.0, cap) == 2380, "2382 -> 2380");
        Assert(StreamingSeatLaunch.PresentationWidth(2504.0 / 1080.0, cap) == 2502, "2504 -> 2502");
        Assert(StreamingSeatLaunch.PresentationWidth(2530.0 / 1080.0, 2600) == 2528, "2530 -> 2528 under a wider cap");
        Assert(StreamingSeatLaunch.PresentationWidth(2600.0 / 1080.0, 2600) == 2600, "a wider cap is honoured");
        Assert(StreamingSeatLaunch.PresentationWidth(3.0, 1000) == 1920, "a cap below the base is the base");
        for (var aspect = 0.25; aspect <= 5.0; aspect += 0.0137)
        {
            var w = StreamingSeatLaunch.PresentationWidth(aspect, 5400);
            Assert(w >= 1920 && w <= 5400 && w % 2 == 0 && StreamingSeatLaunch.SurvivesExpandStretch(w),
                $"every width is even, in range and reproduced by Godot (aspect {aspect}: {w})");
        }
    }

    private static void TheFloat32GuardMatchesGodot()
    {
        // Measured against Godot 4.5.1 Window::_update_viewport_size: the even widths in [1920, 2600] whose visible width
        // floors to W-1 under canvas_items/expand at a 1080 base. 2340 and 2520 are fine.
        int[] measured = [1940, 2234, 2260, 2382, 2504, 2530];
        var failing = Enumerable.Range(0, (2600 - 1920) / 2 + 1).Select(i => 1920 + i * 2)
            .Where(w => !StreamingSeatLaunch.SurvivesExpandStretch(w)).ToArray();
        Assert(failing.SequenceEqual(measured), $"the float32 guard rejects exactly the measured widths: {string.Join(',', failing)}");
        Assert(StreamingSeatLaunch.SurvivesExpandStretch(1920), "the base itself survives");
    }

    private static void TheCapIsTheOperatorsSetting()
    {
        Assert(StreamingSeatLaunch.MaxPresentationWidthEnvironmentVariable == "COUCHCOOP_RENDER_STREAM_MAX_WIDTH",
            "the cap's variable");
        Assert(new StreamingSeatLaunch.Config(Extension, Calibration).MaxPresentationWidth == 2520, "a config defaults to 2520");
        Assert(StreamingSeatLaunch.ParseMaxPresentationWidth(null, out var w0) == 2520 && w0 is null, "unset is 2520, silently");
        Assert(StreamingSeatLaunch.ParseMaxPresentationWidth("  ", out var w1) == 2520 && w1 is null, "blank is 2520, silently");
        Assert(StreamingSeatLaunch.ParseMaxPresentationWidth("wide", out var w2) == 2520 && w2 is not null,
            "not an integer is 2520, with a warning");
        Assert(StreamingSeatLaunch.ParseMaxPresentationWidth(" 3000 ", out _) == 3000, "an integer is the cap");
        Assert(StreamingSeatLaunch.ParseMaxPresentationWidth("2601", out _) == 2600, "made even");
        Assert(StreamingSeatLaunch.ParseMaxPresentationWidth("1000", out _) == 1920, "at least the base");
        Assert(StreamingSeatLaunch.ParseMaxPresentationWidth("99999", out _) == 5400, "at most 5:1 at 1080");
    }

    private static void LaunchDefaultsToBasePresentation()
    {
        var env = StreamingSeatLaunch.Environment(new StreamingSeatLaunch.Config(Extension, Calibration, 2200),
            StreamingSeatLaunch.HubPortForSlot(2), "/ev", StreamingSeatLaunch.AllowedOrigins(13337, null));
        Assert(env["GRC_ROOT_SIZE"] == "presentation:1920x1080", "standby starts at the base presentation");
        Assert(env[StreamingSeatLaunch.MaxPresentationWidthEnvironmentVariable] == "2200",
            "the seat receives the configured cap for per-arm sizing");
        Assert(StreamingSeatLaunch.RootSize(StreamingSeatLaunch.PresentationWidth(2340.0 / 1080.0, 2520))
                == "presentation:2340x1080", "per-arm sizing can still request a wide presentation");
    }

    private static void TheAspectIsReadFromTheWire()
    {
        static double? Aspect(string json)
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return BrowserAspect.Read(document.RootElement.TryGetProperty("aspect", out var value) ? value : null);
        }

        Assert(Aspect("""{"type":"renderer","rendererProtocol":2,"renderer":"stream","aspect":2.1666}""") == 2.1666,
            "a renderer request's numeric aspect is read");
        Assert(Aspect("""{"type":"renderer","rendererProtocol":2,"renderer":"stream"}""") is null,
            "no aspect is null (the base width)");
        foreach (var bad in new[] { "\"wide\"", "null", "true", "[2]", "{}" })
            Assert(Aspect($$"""{"type":"renderer","rendererProtocol":2,"renderer":"stream","aspect":{{bad}}}""") is null,
                $"a malformed aspect ({bad}) is ignored and never fails the request");
    }

    private static void NoSeatInheritsTheCapture()
    {
        // A real ProcessStartInfo: a copy of this process's environment, with an indexer that throws on a missing key.
        var normal = new ProcessStartInfo("true");
        normal.Environment["GRC_HOOK_LOG"] = "on";
        normal.Environment["GRC_CANVAS_TEXTURE_RESOLVE"] = "1";
        normal.Environment["GRC_LIVE_LISTEN"] = "0.0.0.0:1";
        normal.Environment[StreamingSeatRole.EnvironmentVariable] = "1";
        normal.Environment[RenderCaptureExtensionLoader.EnvironmentVariable] = Extension;
        normal.Environment[StreamingSeatLaunch.CalibrationEnvironmentVariable] = Calibration;
        normal.Environment[StreamingSeatLaunch.ExtraOriginsEnvironmentVariable] = "http://127.0.0.1:5190";
        normal.Environment[StreamingSeatLaunch.MaxPresentationWidthEnvironmentVariable] = "3000";
        normal.Environment[StreamingSeatLaunch.PreloadEnvironmentVariable] = "off";
        normal.Environment["GRCX_UNRELATED"] = "kept";
        StreamingSeatLaunch.ClearInherited(normal);
        Assert(!normal.Environment.Keys.Any(k => k.StartsWith("GRC_", StringComparison.Ordinal)), "no GRC_* reaches a seat");
        foreach (var key in new[] { StreamingSeatRole.EnvironmentVariable, RenderCaptureExtensionLoader.EnvironmentVariable,
                     StreamingSeatLaunch.CalibrationEnvironmentVariable, StreamingSeatLaunch.ExtraOriginsEnvironmentVariable,
                     StreamingSeatLaunch.MaxPresentationWidthEnvironmentVariable, StreamingSeatLaunch.PreloadEnvironmentVariable })
        {
            Assert(!normal.Environment.ContainsKey(key), $"{key} does not reach a seat");
        }
        Assert(normal.Environment["GRCX_UNRELATED"] == "kept", "anything else is untouched");

        var streaming = new ProcessStartInfo("true");
        streaming.Environment["GRC_HOOK_LOG"] = "on";
        streaming.Environment["GRC_CANVAS_TEXTURE_RESOLVE"] = "1";
        streaming.Environment["GRC_SABOTAGE"] = "drop-message";
        var table = StreamingSeatLaunch.Environment(new StreamingSeatLaunch.Config(Extension, Calibration), 13366,
            "/tmp/ev", ["http://127.0.0.1:13337"]);
        StreamingSeatLaunch.Apply(streaming, table);
        Assert(streaming.Environment["GRC_HOOK_LOG"] == "off", "the host's table wins over an inherited value");
        Assert(!streaming.Environment.ContainsKey("GRC_SABOTAGE"), "an inherited GRC_* the table does not set is dropped");
        Assert(!streaming.Environment.ContainsKey("GRC_CANVAS_TEXTURE_RESOLVE"), "seats drop the host's pre-load resolver");
        Assert(table.All(kv => streaming.Environment[kv.Key] == kv.Value), "the whole table is applied");

        var launcher = File.ReadAllText(Path.Combine(RepoRoot(), "src", "CouchCoop.Mod", "Session", "HeadlessClientManager.Launch.cs"));
        var clear = launcher.IndexOf("StreamingSeatLaunch.ClearInherited(psi);", StringComparison.Ordinal);
        var apply = launcher.IndexOf("ApplyStreamingSeatLocked(slot, psi,", StringComparison.Ordinal);
        var start = launcher.IndexOf("Process.Start(psi)", StringComparison.Ordinal);
        Assert(clear >= 0 && apply > clear && start > apply,
            "LaunchReal clears the capture from every seat, then applies standby to each configured seat, before starting it");
    }

    private static async Task EveryConfiguredSeatLoadsTheCaptureAsync()
    {
        using var h = new Harness(configured: true);
        foreach (var name in new[] { "Ann", "Bob", "Cat" })
            await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), name, default);
        Assert(h.Launches is [(2, true), (3, true), (4, true)], "every seat loads a capture without a join opt-in");
        for (var i = 0; i < h.Environments.Count; i++)
        {
            var slot = h.Launches[i].Slot;
            var env = h.Environments[i];
            Assert(env["GRC_MODE"] == "standby", $"slot {slot} starts in standby");
            Assert(env["GRC_LIVE_LISTEN"] == $"127.0.0.1:{h.HubPort(slot)}",
                $"slot {slot} gets its own hub port");
            Assert(h.Environments.Count(other => other["GRC_LIVE_LISTEN"] == env["GRC_LIVE_LISTEN"]) == 1,
                $"slot {slot}'s hub port is not shared with another seat");
#if COUCHCOOP_DEV_PATHS
            Assert(env["GRC_EVIDENCE_DIR"] == StreamingSeatLaunch.EvidenceDirectory(h.UserDir, slot),
                $"slot {slot} gets its own evidence directory");
#else
            Assert(!env.ContainsKey("GRC_EVIDENCE_DIR"), $"slot {slot} has no release evidence environment");
#endif
            Assert(env["GRC_TEXTURE_CACHE_DIR"] == CouchCoopCacheRoot.TextureRootFor(CouchCoopCacheRoot.DefaultBaseRoot()!),
                $"slot {slot} uses the host's shared texture cache");
            Assert(env["GRC_TEXTURE_ENCODE_WORKERS"] == (Environment.ProcessorCount > i + 2 ? "1" : "0"),
                $"slot {slot} budgets threads against the host and all seats launched so far");
        }
    }

    // The launch tests below run on free ports through the manager's override; with no override a launch takes the
    // slot's band port. Asked of the manager directly, so no fixed port is bound.
    private static void ALaunchUsesTheSlotsBandPortByDefault()
    {
        using var manager = new HeadlessClientManager(_ => null, registerProcessExit: false,
            streamingConfig: new StreamingSeatLaunch.Config(Extension, Calibration));
        foreach (var slot in new[] { 1, 2, 3, 4 })
            Assert(manager.HubPortForLaunch(slot) == StreamingSeatLaunch.HubPortForSlot(slot),
                $"with no override, slot {slot} launches on its band port");
        manager.StreamingHubPortForSlot = slot => 40000 + slot;
        Assert(manager.HubPortForLaunch(2) == 40002, "the override replaces the band port");
    }

    private static async Task AnUnconfiguredHostNeverStreamsAsync()
    {
        using var h = new Harness(configured: false);
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        Assert(h.Launches is [(2, false)], "with no capture configured, a normal seat launches");
        Assert(!h.Environments[0].Keys.Any(k => k.StartsWith("GRC_", StringComparison.Ordinal)),
            "an unconfigured launch has no capture environment");
    }

    private static async Task AnUnavailableHubSkipsOnlyItsCaptureAsync()
    {
        using var h = new Harness(configured: true);
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Any, h.HubPort(2));
        listener.Start();
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Bob", default);
        Assert(h.Launches is [(2, false), (3, true)], "a taken hub port skips the capture only on that seat");
    }

    private static async Task AnUnavailableEvidenceDirectorySkipsOnlyItsCaptureAsync()
    {
        using var h = new Harness(configured: true);
        var evidence = StreamingSeatLaunch.EvidenceDirectory(h.UserDir, 2);
        Directory.CreateDirectory(Path.GetDirectoryName(evidence)!);
        File.WriteAllText(evidence, "blocked");
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Bob", default);
#if COUCHCOOP_DEV_PATHS
        Assert(h.Launches is [(2, false), (3, true)], "an unavailable evidence directory skips only its seat's capture");
#else
        Assert(h.Launches is [(2, true), (3, true)], "release captures launch even with an unavailable evidence directory");
#endif
    }

    internal static void EvidenceDirectoryFollowsBuild(bool expected)
    {
        using var h = new Harness(configured: true);
        var config = new StreamingSeatLaunch.Config(Extension, Calibration);
        var hostEvidence = StreamingSeatLaunch.EvidenceDirectory(h.UserDir, 0);
        var seatEvidence = StreamingSeatLaunch.EvidenceDirectory(h.UserDir, 2);
        var host = StreamingSeatLaunch.HostEnvironment(config,
            StreamingSeatLaunch.PrepareEvidenceDirectory(h.UserDir, 0), []);
        Assert(host.TryGetValue("GRC_EVIDENCE_DIR", out var hostPath) == expected && hostPath == (expected ? hostEvidence : null),
            "host evidence environment follows the build");
        Assert(Directory.Exists(hostEvidence) == expected, "host evidence directory follows the build");

        // The inherited evidence setting must be replaced or cleared, in both the managed and native environments.
        var native = new Dictionary<string, string?> { ["GRC_EVIDENCE_DIR"] = "/stale/host/evidence" };
        var managed = new Dictionary<string, string?>(native);
        RenderStreamSelf.ApplyHostEnvironment(host, native.Keys, (key, value) => native[key] = value,
            (key, value) => managed[key] = value);
        Assert(native["GRC_EVIDENCE_DIR"] == (expected ? hostEvidence : null)
            && managed["GRC_EVIDENCE_DIR"] == native["GRC_EVIDENCE_DIR"], "host replaces or clears inherited evidence");

        native = new Dictionary<string, string?> { ["grc_evidence_dir"] = "/stale/host/evidence" };
        managed = new Dictionary<string, string?>(native);
        RenderStreamSelf.ApplyHostEnvironment(host, native.Keys, (key, value) => native[key] = value,
            (key, value) => managed[key] = value, isWindows: true);
        Assert(native["grc_evidence_dir"] is null && managed["grc_evidence_dir"] is null,
            "Windows host clears inherited mixed-case evidence in both environments");
        Assert(native.TryGetValue("GRC_EVIDENCE_DIR", out var nativePath) == expected
            && managed.TryGetValue("GRC_EVIDENCE_DIR", out var managedPath) == expected
            && nativePath == (expected ? hostEvidence : null) && managedPath == nativePath,
            "Windows host applies evidence only in development builds");

        var direct = Environment.GetEnvironmentVariable(StreamingSeatDescriptor.DirectEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(StreamingSeatDescriptor.DirectEnvironmentVariable, "1");
            h.Manager.StreamingSeatLanContext = () => new([], null, null, new("direct-ip", "test certificate", "test key"));
            var seat = new ProcessStartInfo();
            seat.Environment["GRC_EVIDENCE_DIR"] = "/stale/seat/evidence";
            h.Manager.ApplyStreamingSeatLocked(2, seat, h.UserDir);
            Assert(seat.Environment.ContainsKey(StreamingSeatRole.EnvironmentVariable), "a configured seat launches in either build");
            Assert(seat.Environment.TryGetValue("GRC_EVIDENCE_DIR", out var seatPath) == expected && seatPath == (expected ? seatEvidence : null),
                "seat evidence environment follows the build");
            Assert(Directory.Exists(seatEvidence) == expected, "seat evidence directory follows the build");
            Assert(Directory.Exists(Path.GetDirectoryName(seatEvidence)!) == expected, "release creates no render-stream directory");

            var nullDirSeat = new ProcessStartInfo();
            nullDirSeat.Environment.Remove(StreamingSeatRole.EnvironmentVariable);
            h.Manager.ApplyStreamingSeatLocked(2, nullDirSeat, hostUserDir: null);
            Assert(nullDirSeat.Environment.ContainsKey(StreamingSeatRole.EnvironmentVariable) == !expected,
                "only release captures launch with an unresolved host user directory");

            Directory.CreateDirectory(seatEvidence);
            var staleToken = Path.Combine(seatEvidence, StreamingSeatLaunch.TokenFileName);
            var staleHash = Path.Combine(seatEvidence, StreamingSeatLaunch.CertificateHashFileName);
            File.WriteAllText(staleToken, "stale token");
            File.WriteAllText(staleHash, "stale hash");
            h.Manager.ApplyStreamingSeatLocked(2, new ProcessStartInfo(), h.UserDir);
            Assert(File.Exists(staleToken) != expected && File.Exists(staleHash) != expected,
                "only development launches remove stale evidence files");
            Assert(seat.Environment["GRC_LIVE_TLS_CERT_PEM"] == "test certificate"
                && seat.Environment["GRC_LIVE_TLS_KEY_PEM"] == "test key", "both builds pass the TLS pair in the environment");
            Assert(Directory.EnumerateFiles(seatEvidence).All(path => path == staleToken || path == staleHash),
                "neither build writes TLS material into an existing evidence directory");
        }
        finally { Environment.SetEnvironmentVariable(StreamingSeatDescriptor.DirectEnvironmentVariable, direct); }
        Console.WriteLine("render-stream dev paths: 13 assertions passed.");
    }

    private static async Task AReusedSeatKeepsItsRoleAsync()
    {
        using var h = new Harness(configured: true);
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        Assert(h.Launches is [(2, true)], "a running capture seat is reused without a relaunch");
        h.Spawned[0].ForceExit();
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), "Ann", default);
        Assert(h.Launches is [(2, true), (2, true)], "a respawn loads a standby capture again");
    }

    private static async Task AJoinsAspectDoesNotSetLaunchWidthAsync()
    {
        using var h = new Harness(configured: true, maxWidth: 2200);
        var join = System.Text.Json.JsonSerializer.Deserialize<BrowserJoinRequestEnvelope>(
            """{"type":"join","requestId":"j","name":"Ann","renderer":"stream","aspect":2.1666}""", BrowserJson.Options)!;
        Assert(join.Name == "Ann" && join.RendererProtocol is null, "a join carrying old renderer hints still parses");
        await h.Manager.EnsureHeadlessAsync(Guid.NewGuid(), join.Name, default);
        var env = h.Environments[0];
        Assert(env["GRC_ROOT_SIZE"] == "presentation:1920x1080", "a join's aspect never fixes the seat's launch width");
        Assert(env[StreamingSeatLaunch.MaxPresentationWidthEnvironmentVariable] == "2200",
            "the configured maximum remains available to the seat");
        var connection = File.ReadAllText(Path.Combine(RepoRoot(), "src", "CouchCoop.Mod", "Server", "CouchCoopWebSocketConnection.Join.cs"));
        Assert(!connection.Contains("wantsStreamingSeat:", StringComparison.Ordinal)
               && !connection.Contains("streamingAspect:", StringComparison.Ordinal), "the join does not select a capture role or width");
    }

    private static (string Listen, string Token, string CertificateHash, string RootSize, int StreamVersion) Snapshot(
        string? token = null, string hash = "", string listen = "127.0.0.1:13366", string rootSize = "1920x1080", int version = StreamingSeatLaunch.StreamVersion)
        => (listen, token ?? Token, hash, rootSize, version);

    private static void DescriptorsAcceptOnlyTheCurrentStreamProtocol()
    {
        var env = SeatEnvironment(auth: "token");
        const string origin = "http://127.0.0.1:13337";
        var route = new string('c', 32);
        var supported = Snapshot(version: 24);
        Assert(StreamingSeatDescriptor.Build(supported, origin, env.GetValueOrDefault) is { Protocol: 24 },
            "direct descriptors accept wire version 24");
        Assert(StreamingSeatDescriptor.BuildRelayed(supported, route) is { Protocol: 24 },
            "relayed descriptors accept wire version 24");
        foreach (var available in new[] { false, true })
        {
            var direct = StreamingSeatDescriptor.Build(supported, origin, env.GetValueOrDefault, inputEcho: available);
            var relayed = StreamingSeatDescriptor.BuildRelayed(supported, route, inputEcho: available);
            foreach (var descriptor in new[] { direct, relayed })
            {
                var json = BrowserJson.Serialize(descriptor);
                Assert(descriptor is not null && (available ? json.Contains("\"inputEcho\":true") : !json.Contains("inputEcho")),
                    "only a capture with input echo support advertises it");
            }
        }

        var unsupported = Snapshot(version: 25);
        Assert(StreamingSeatDescriptor.Build(unsupported, origin, env.GetValueOrDefault) is null,
            "direct descriptors reject unsupported wire version 25");
        Assert(StreamingSeatDescriptor.BuildRelayed(unsupported, route) is null,
            "relayed descriptors reject unsupported wire version 25");
    }

    private static void DescriptorOnlyForTheStreamingSeatAndAnAllowedOrigin()
    {
        var env = SeatEnvironment(auth: "token");
        var ok = StreamingSeatDescriptor.Build(Snapshot(), "http://127.0.0.1:13337", env.GetValueOrDefault);
        Assert(ok is not null && ok.Url == "ws://127.0.0.1:13366/render-stream" && ok.ResourceBase == "http://127.0.0.1:13366"
               && ok.Token == Token && ok.Protocol == StreamingSeatLaunch.StreamVersion && ok.Presentation is [1920, 1080],
            "an armed seat's allowed page gets this arm's descriptor");
        Assert(StreamingSeatDescriptor.Build(Snapshot(), "http://localhost:13337", env.GetValueOrDefault) is not null,
            "the localhost spelling of the host page too");
        foreach (var origin in new string?[] { null, "", "http://192.168.1.20:13337", "https://127.0.0.1:13338",
                     "http://127.0.0.1:13337/", "HTTP://127.0.0.1:13337" })
            Assert(StreamingSeatDescriptor.Build(Snapshot(), origin, env.GetValueOrDefault) is null,
                $"no descriptor for origin '{origin}'");
        Assert(StreamingSeatDescriptor.Build(null, "http://127.0.0.1:13337", env.GetValueOrDefault) is null,
            "no armed snapshot: no descriptor");
        Assert(StreamingSeatDescriptor.Build(Snapshot(listen: "0.0.0.0:13366"), "http://127.0.0.1:13337", env.GetValueOrDefault) is null,
            "a non-loopback listener without LAN exposure is never described");
        var open = SeatEnvironment(auth: "none");
        Assert(StreamingSeatDescriptor.Build(Snapshot(token: ""), "http://127.0.0.1:13337", open.GetValueOrDefault) is { Token: null },
            "a hub without token auth is described with no token");
        var nextToken = new string('8', 64);
        var next = StreamingSeatDescriptor.Build(Snapshot(nextToken, rootSize: "2340x1080", listen: "127.0.0.1:13376"),
            "http://127.0.0.1:13337", env.GetValueOrDefault);
        Assert(next is { Token: var fresh, Presentation: [2340, 1080], Url: "ws://127.0.0.1:13376/render-stream" } && fresh == nextToken,
            "the next arm's token, listen and presentation replace the launch environment's facts");
    }

    private static void DescriptorNeedsAWellFormedToken()
    {
        var env = SeatEnvironment(auth: "token");
        foreach (var bad in new[] { "", new string('A', 64), new string('7', 63), "not hex" })
            Assert(StreamingSeatDescriptor.Build(Snapshot(token: bad), "http://127.0.0.1:13337", env.GetValueOrDefault) is null,
                "a malformed armed token is never handed out");
    }

    private static void DescriptorOffersWebTransportWithItsCertificate()
    {
        var hash = new string('c', 64);
        var env = new Dictionary<string, string>(SeatEnvironment(auth: "token")) { ["GRC_LIVE_CARRIERS"] = "ws,wt" };
        var both = StreamingSeatDescriptor.Build(Snapshot(hash: hash), "http://127.0.0.1:13337", env.GetValueOrDefault);
        Assert(both?.WebTransport is { Url: "https://127.0.0.1:13366/render-stream", CertificateHashes: [var pinned] } && pinned == hash,
            "wt listed: this arm's certificate pins the hub at the armed listen address");
        Assert(both!.Url == "ws://127.0.0.1:13366/render-stream", "the WebSocket url stays as the fallback");
        var nextHash = new string('d', 64);
        Assert(StreamingSeatDescriptor.Build(Snapshot(hash: nextHash), "http://127.0.0.1:13337", env.GetValueOrDefault)
            ?.WebTransport?.CertificateHashes is [var fresh] && fresh == nextHash, "a later arm replaces the certificate hash too");
        foreach (var bad in new[] { "", new string('C', 64), new string('c', 63) })
            Assert(StreamingSeatDescriptor.Build(Snapshot(hash: bad), "http://127.0.0.1:13337", env.GetValueOrDefault)
                is { WebTransport: null }, "a missing or malformed hash offers only WebSocket");
        var wsOnly = new Dictionary<string, string>(env) { ["GRC_LIVE_CARRIERS"] = "ws" };
        Assert(StreamingSeatDescriptor.Build(Snapshot(hash: hash), "http://127.0.0.1:13337", wsOnly.GetValueOrDefault)
            is { WebTransport: null }, "wt not listed: no webTransport");
        var lanWt = new Dictionary<string, string>(env) { ["GRC_LIVE_WT_LISTEN"] = "0.0.0.0:13366" };
        Assert(StreamingSeatDescriptor.Build(Snapshot(hash: hash), "http://127.0.0.1:13337", lanWt.GetValueOrDefault)
            is { WebTransport: null }, "a non-loopback wt listener without LAN exposure is not described");
    }

    private static void DescriptorJsonOmitsAbsentMembers()
    {
        // The client's validator is strict: an unknown key or an explicit null `webTransport` fails the descriptor.
        var plain = BrowserJson.Serialize(new BrowserRenderStreamDto("ws://127.0.0.1:13366/render-stream",
            "http://127.0.0.1:13366", Token, 16, [1920, 1080]));
        Assert(!plain.Contains("webTransport", StringComparison.Ordinal), $"no webTransport member at all: {plain}");
        Assert(!plain.Contains("presentationRevision", StringComparison.Ordinal), "the endpoint omits the renderer revision");
        var wt = BrowserJson.Serialize(new BrowserRenderStreamDto("ws://127.0.0.1:13366/render-stream",
            "http://127.0.0.1:13366", Token, 16, [1920, 1080],
            new BrowserRenderStreamWebTransportDto("https://127.0.0.1:13366/render-stream", [new string('c', 64)])));
        Assert(wt.Contains("\"webTransport\":{\"url\":\"https://127.0.0.1:13366/render-stream\",\"certificateHashes\":[\"", StringComparison.Ordinal),
            $"the client's key names: {wt}");
        Assert(BrowserJson.Serialize(new BrowserRendererStateDto("mirror"))
            == """{"state":"mirror","restoreComplete":true,"presentationEpoch":0,"presentationReady":true,"presentationWidth":1920,"presentationHeight":1080,"presentationRevision":0}""",
            "a restored renderer state publishes the initial revision and omits its absent reason");
        Assert(BrowserJson.Serialize(new BrowserRendererStateDto("mirror", RestoreComplete: false, PresentationRevision: 7))
            == """{"state":"mirror","restoreComplete":false,"presentationEpoch":0,"presentationReady":true,"presentationWidth":1920,"presentationHeight":1080,"presentationRevision":7}""",
            "early fallback publishes the renderer revision and distinguishes pending restoration");
        var unpinned = BrowserJson.Serialize(new BrowserRenderStreamWebTransportDto("https://h:1/render-stream"));
        Assert(unpinned == "{\"url\":\"https://h:1/render-stream\"}", $"no certificateHashes member when unpinned: {unpinned}");
    }

    // ---- Streaming the new renderer to the host's LAN pages -------------------------------------------------------

    private static readonly IPAddress LanAddress = IPAddress.Parse("192.168.1.77");

    private static void LanPageOriginsAreTheHostsOwnPages()
    {
        var context = new StreamingSeatLan.Context(
            [LanAddress, IPAddress.Parse("10.0.0.5"), IPAddress.Loopback, IPAddress.IPv6Loopback], "Worky.local", "my.local-ip.co", null);
        var origins = StreamingSeatLan.PageOrigins(context, 13337);
        string[] expected =
        [
            "http://192.168.1.77:13337", "https://192.168.1.77:13337", "http://10.0.0.5:13337", "https://10.0.0.5:13337",
            "http://worky.local:13337", "https://worky.local:13337",
            "https://192-168-1-77.my.local-ip.co:13337", "https://10-0-0-5.my.local-ip.co:13337",
        ];
        Assert(origins.SequenceEqual(expected), $"http+https per LAN address and the mDNS name, https per secure host: {string.Join(' ', origins)}");
        // Every one survives the capture's exact-origin rule (AllowedOrigins drops anything that would not).
        var kept = StreamingSeatLaunch.AllowedOrigins(13337, string.Join(',', origins));
        Assert(expected.All(kept.Contains), "each LAN origin is a valid scheme://host:port entry");
        Assert(StreamingSeatLan.PageOrigins(new StreamingSeatLan.Context([], null, null, null), 13337).Count == 0,
            "no LAN addresses and no names: no LAN origins");
    }

    private static void LanLaunchListensOnEveryInterface()
    {
        var config = new StreamingSeatLaunch.Config(Extension, Calibration, NetModule: "/opt/capture/librender_stream_net.so");
        var origins = StreamingSeatLaunch.AllowedOrigins(13337, "https://192.168.1.77:13337");
        var env = StreamingSeatLaunch.Environment(config, 13366, "/ev", origins, lan: new StreamingSeatLaunch.LanLaunch("certificate PEM", "key PEM"));
        Assert(env["GRC_LIVE_EXPOSE"] == "lan" && env["GRC_LIVE_LISTEN"] == "0.0.0.0:13366" && env["GRC_LIVE_WT_LISTEN"] == "0.0.0.0:13366",
            "LAN: exposed, the hub on every interface for both carriers");
        Assert(env["GRC_LIVE_AUTH"] == "token" && env["GRC_LIVE_ALLOWED_ORIGINS"].Contains("https://192.168.1.77:13337", StringComparison.Ordinal),
            "with the token and the LAN origins godot-scene-web requires for lan");
        Assert(env["GRC_LIVE_TLS_CERT_PEM"] == "certificate PEM" && env["GRC_LIVE_TLS_KEY_PEM"] == "key PEM" && env["GRC_LIVE_WT_CERT"] == "self",
            "wss through the host's pair; WebTransport keeps its pinned self-signed certificate");
        Assert(env[StreamingSeatDescriptor.LanPlaintextEnvironmentVariable] == "allow",
            "with a pair, plain ws is still served to the host's http LAN pages");
        var noTls = StreamingSeatLaunch.Environment(config, 13366, "/ev", origins, lan: new StreamingSeatLaunch.LanLaunch());
        Assert(noTls["GRC_LIVE_EXPOSE"] == "lan" && !noTls.ContainsKey("GRC_LIVE_TLS_CERT_PEM") && !noTls.ContainsKey("GRC_LIVE_TLS_KEY_PEM")
               && !noTls.ContainsKey(StreamingSeatDescriptor.LanPlaintextEnvironmentVariable),
            "no host certificate: LAN without wss (plain ws, F6, needs no option)");
        var off = StreamingSeatLaunch.Environment(config, 13366, "/ev", origins);
        Assert(off["GRC_LIVE_LISTEN"] == "127.0.0.1:13366" && !off.ContainsKey("GRC_LIVE_EXPOSE") && !off.ContainsKey("GRC_LIVE_TLS_CERT_PEM"),
            "no LAN launch: loopback exactly as before");
    }

    private static void LanPairReachesLaunchWithoutFiles()
    {
        const string certificate = "-----BEGIN CERTIFICATE-----\nX\n-----END CERTIFICATE-----\n"
            + "-----BEGIN CERTIFICATE-----\nY\n-----END CERTIFICATE-----\n";
        const string key = "-----BEGIN PRIVATE KEY-----\nSECRET-KEY\n-----END PRIVATE KEY-----\n";
        using var lanHarness = new Harness(configured: true);
        lanHarness.Manager.StreamingSeatLanContext = () => new StreamingSeatLan.Context([LanAddress], null, null,
            new StreamingSeatLan.TlsPair("direct-ip", certificate, key));
        IReadOnlyList<string> origins = ["http://127.0.0.1:13337"];
        var (lan, kind) = lanHarness.Manager.PrepareStreamingSeatLanLocked(13337, ref origins);
        Assert(lan.TlsCertificatePem == certificate && lan.TlsKeyPem == key && kind == "direct-ip",
            "LAN preparation supplies the PEM chain and key, with the kind for the log");
        Assert(origins.Contains("https://192.168.1.77:13337") && origins[0] == "http://127.0.0.1:13337",
            $"the LAN origins appended after the loopback ones: {string.Join(' ', origins)}");

        var direct = Environment.GetEnvironmentVariable(StreamingSeatDescriptor.DirectEnvironmentVariable);
        var previousError = Console.Error;
        var previousOut = Console.Out;
        using var output = new StringWriter();
        try
        {
            Environment.SetEnvironmentVariable(StreamingSeatDescriptor.DirectEnvironmentVariable, "1");
            Console.SetError(output);
            Console.SetOut(output);
            var seat = new ProcessStartInfo();
            seat.Environment["GRC_LIVE_TLS_CERT"] = "/stale/c.pem";
            seat.Environment["GRC_LIVE_TLS_KEY"] = "/stale/k.pem";
            lanHarness.Manager.ApplyStreamingSeatLocked(2, seat, lanHarness.UserDir);
            Assert(seat.Environment["GRC_LIVE_TLS_CERT_PEM"] == certificate && seat.Environment["GRC_LIVE_TLS_KEY_PEM"] == key,
                "the launch environment carries the entire pair as PEM text");
            Assert(!seat.Environment.ContainsKey("GRC_LIVE_TLS_CERT") && !seat.Environment.ContainsKey("GRC_LIVE_TLS_KEY"),
                "the launch never inherits or sets TLS paths");
            var evidence = StreamingSeatLaunch.EvidenceDirectory(lanHarness.UserDir, 2);
            Assert(!Directory.Exists(evidence) || !Directory.EnumerateFiles(evidence).Any(),
                "the launch writes no TLS files");

            lanHarness.Manager.StreamingSeatLanContext = () => new StreamingSeatLan.Context([LanAddress], null, null, null);
            lanHarness.Manager.ApplyStreamingSeatLocked(2, seat, lanHarness.UserDir);
            Assert(!seat.Environment.ContainsKey("GRC_LIVE_TLS_CERT_PEM") && !seat.Environment.ContainsKey("GRC_LIVE_TLS_KEY_PEM"),
                "a launch without TLS removes the previous pair from the environment");
        }
        finally
        {
            Console.SetError(previousError);
            Console.SetOut(previousOut);
            Environment.SetEnvironmentVariable(StreamingSeatDescriptor.DirectEnvironmentVariable, direct);
        }

        var log = output.ToString();
        Assert(log.Contains("tls=direct-ip", StringComparison.Ordinal) && log.Contains("tls=none", StringComparison.Ordinal),
            "both launch lines record the certificate kind");
        Assert(!log.Contains("SECRET-KEY", StringComparison.Ordinal) && !log.Contains("BEGIN PRIVATE KEY", StringComparison.Ordinal),
            "launch output, including any environment dump, never contains the key");
    }

    private static void LanReadsTheSecureOriginCertificate()
    {
        var dir = Directory.CreateTempSubdirectory("cc-secure-cert").FullName;
        try
        {
            void Write(string dns, DateTimeOffset notBefore, DateTimeOffset notAfter)
            {
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var request = new CertificateRequest("CN=" + dns, key, HashAlgorithmName.SHA256);
                var san = new SubjectAlternativeNameBuilder();
                san.AddDnsName(dns);
                request.CertificateExtensions.Add(san.Build());
                using var certificate = request.CreateSelfSigned(notBefore, notAfter);
                File.WriteAllText(Path.Combine(dir, "server.pem"), certificate.ExportCertificatePem());
                File.WriteAllText(Path.Combine(dir, "server.key"), key.ExportPkcs8PrivateKeyPem());
            }

            var now = DateTimeOffset.UtcNow;
            Write("*.my.local-ip.co", now.AddDays(-1), now.AddDays(30));
            File.WriteAllText(Path.Combine(dir, "intermediates.pem"), "-----BEGIN CERTIFICATE-----\nAA==\n-----END CERTIFICATE-----\n");
            var read = StreamingSeatLan.ReadSecureOrigin(dir, now);
            Assert(read is { Domain: "my.local-ip.co" } && read.Value.Pair.Kind == "secure-origin"
                   && read.Value.Pair.CertificatePem.Contains("AA==", StringComparison.Ordinal),
                "a valid cached wildcard: its domain, and the leaf followed by the intermediates");
            Assert(StreamingSeatLan.ReadSecureOrigin(dir, now.AddDays(31)) is null, "an expired one is not used");
            Write("host.example", now.AddDays(-1), now.AddDays(30));
            Assert(StreamingSeatLan.ReadSecureOrigin(dir, now) is null, "a certificate with no single-label wildcard is not a secure origin");
            Assert(StreamingSeatLan.ReadSecureOrigin(Path.Combine(dir, "missing"), now) is null, "no cache: none");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task LanReadsTheDirectIpLeafAsync()
    {
        var dir = Directory.CreateTempSubdirectory("cc-direct-ip").FullName;
        try
        {
            using var authority = new DirectIpCertificates(dir);
            using var material = await authority.PrepareAsync([LanAddress]);
            authority.SaveSeatMaterial(material);
            var pair = StreamingSeatLan.ReadDirectIp(Path.Combine(dir, "seat-leaves"), [IPAddress.Parse("10.9.9.9"), LanAddress]);
            Assert(pair is { Kind: "direct-ip" }, "the leaf the host published for its seats is found for a LAN address it covers");
            using var reloaded = X509Certificate2.CreateFromPem(pair!.CertificatePem, pair.KeyPem);
            Assert(reloaded.MatchesHostname("192.168.1.77", allowWildcards: false, allowCommonName: false) && reloaded.HasPrivateKey,
                "its PEM pair is the IP-SAN leaf and its key");
            Assert(StreamingSeatLan.ReadDirectIp(Path.Combine(dir, "seat-leaves"), [IPAddress.Parse("10.9.9.9")]) is null,
                "a leaf that names none of this host's addresses is not used");
            Assert(StreamingSeatLan.ReadDirectIp(Path.Combine(dir, "nope"), [LanAddress]) is null, "no seat material: none");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void LanDescriptorMatrix()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=lan", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(LanAddress);
        request.CertificateExtensions.Add(san.Build());
        using var leaf = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var chain = leaf.ExportCertificatePem() + "\n" + leaf.ExportCertificatePem() + "\n";
        Assert(!StreamingSeatDescriptor.CertificateCovers("invalid PEM", "192.168.1.77"), "invalid PEM names no host");
        var env = new Dictionary<string, string>(SeatEnvironment(auth: "token"))
        {
            ["GRC_LIVE_EXPOSE"] = "lan",
            ["GRC_LIVE_LISTEN"] = "0.0.0.0:13366",
            ["GRC_LIVE_WT_LISTEN"] = "0.0.0.0:13366",
            ["GRC_LIVE_CARRIERS"] = "ws,wt",
            ["GRC_LIVE_TLS_CERT_PEM"] = chain,
            ["GRC_LIVE_ALLOWED_ORIGINS"] = "http://127.0.0.1:13337,http://localhost:13337,http://192.168.1.77:13337,"
                + "https://192.168.1.77:13337,https://192-168-1-77.my.local-ip.co:13337",
        };
        // The pair is the Direct-IP leaf: it names the IP, not the secure-origin host name.
        BrowserRenderStreamDto? D(IDictionary<string, string> e, string origin, string certificateHash = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc")
            => StreamingSeatDescriptor.Build(Snapshot(hash: certificateHash, listen: e["GRC_LIVE_LISTEN"]), origin,
                k => e.TryGetValue(k, out var v) ? v : null, StreamingSeatDescriptor.CertificateCovers);

        var loop = D(env, "http://127.0.0.1:13337");
        Assert(loop is { Url: "ws://127.0.0.1:13366/render-stream", ResourceBase: "http://127.0.0.1:13366" }
               && loop.WebTransport?.Url == "https://127.0.0.1:13366/render-stream",
            "the loopback page under LAN: the hub on loopback, as before, plus WebTransport");

        var httpsIp = D(env, "https://192.168.1.77:13337");
        Assert(httpsIp is { Url: "wss://192.168.1.77:13366/render-stream", ResourceBase: "https://192.168.1.77:13366" }
               && httpsIp.WebTransport?.Url == "https://192.168.1.77:13366/render-stream" && httpsIp.Token == Token,
            "an https LAN page the certificate names: wss and WebTransport at the page's host, with the token");

        var httpsName = D(env, "https://192-168-1-77.my.local-ip.co:13337");
        Assert(httpsName?.WebTransport?.Url == "https://192-168-1-77.my.local-ip.co:13366/render-stream",
            "an https page the certificate does not name: WebTransport (pinned by hash, any host name)");
        Assert(D(env, "https://192-168-1-77.my.local-ip.co:13337", "") is null,
            "... and with no WebTransport either, nothing it could use: no descriptor");

        var httpIp = D(env, "http://192.168.1.77:13337");
        Assert(httpIp is { Url: "wss://192.168.1.77:13366/render-stream", WebTransport: null },
            "a plain-http LAN page on a hub that refuses LAN plaintext: no WebTransport (not a secure context); wss");
        var both = new Dictionary<string, string>(env) { [StreamingSeatDescriptor.LanPlaintextEnvironmentVariable] = "allow" };
        Assert(D(both, "http://192.168.1.77:13337") is
               { Url: "ws://192.168.1.77:13366/render-stream", ResourceBase: "http://192.168.1.77:13366", WebTransport: null },
            "a hub serving LAN plaintext beside wss: the plain-http page gets plain ws, no certificate to trust");
        Assert(D(both, "http://192-168-1-77.my.local-ip.co:13337") is null, "... still only for an origin the host allowed");
        Assert(D(both, "https://192.168.1.77:13337") is { Url: "wss://192.168.1.77:13366/render-stream" },
            "... and an https page keeps wss");

        var plain = new Dictionary<string, string>(env);
        plain.Remove("GRC_LIVE_TLS_CERT_PEM");
        var httpPlain = D(plain, "http://192.168.1.77:13337");
        Assert(httpPlain is { Url: "ws://192.168.1.77:13366/render-stream", ResourceBase: "http://192.168.1.77:13366", WebTransport: null },
            "no host certificate: a plain-http LAN page gets plain ws (F6)");
        var httpsPlain = D(plain, "https://192.168.1.77:13337");
        Assert(httpsPlain?.WebTransport is not null && httpsPlain.Url.StartsWith("ws://", StringComparison.Ordinal),
            "no host certificate, an https page: WebTransport (its ws fallback is mixed content and cannot help)");
        Assert(D(plain, "https://192.168.1.77:13337", "") is null, "... and without WebTransport: no descriptor");

        var nameOnly = new Dictionary<string, string>(env) { ["GRC_LIVE_CARRIERS"] = "ws" };
        Assert(D(nameOnly, "http://192-168-1-77.my.local-ip.co:13337") is null, "an origin the host did not allow: none");

        var loopbackHub = new Dictionary<string, string>(env) { ["GRC_LIVE_LISTEN"] = "127.0.0.1:13366" };
        loopbackHub.Remove("GRC_LIVE_EXPOSE");
        Assert(D(loopbackHub, "https://192.168.1.77:13337") is null, "a LAN page on a loopback-only hub (no lan exposure): none");
        var lanListenNoExpose = new Dictionary<string, string>(env);
        lanListenNoExpose.Remove("GRC_LIVE_EXPOSE");
        Assert(D(lanListenNoExpose, "http://127.0.0.1:13337") is null, "0.0.0.0 without lan exposure is not this host's launch");
    }

    private static void LanOfferIsAlwaysMade()
    {
        using var unconfigured = new Harness(configured: false);
        Assert(unconfigured.Manager.RenderStreamLanOffer("https://192.168.1.77:13337") is null, "no capture: no offer");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=wild", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("*.my.local-ip.co");
        request.CertificateExtensions.Add(san.Build());
        using var leaf = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(9));
        using var lan = new Harness(configured: true);
        lan.Manager.StreamingSeatLanContext = () => new StreamingSeatLan.Context([LanAddress], null, "my.local-ip.co",
            new StreamingSeatLan.TlsPair("secure-origin", leaf.ExportCertificatePem(), "k"));
        Assert(lan.Manager.RenderStreamLanOffer("https://192-168-1-77.my.local-ip.co:13337") is (false, true, true),
            "no net module, a certificate naming this page's host: tls, and plain ws (served beside it)");
        Assert(lan.Manager.RenderStreamLanOffer("http://192.168.1.77:13337") is (false, false, true),
            "the same certificate does not name an IP page: no tls for it, but plain ws for its plain-http page");
        Assert(lan.Manager.RenderStreamLanOffer(null) is (false, false, true), "no Origin: no certificate it could name");
        using var plain = new Harness(configured: true);
        plain.Manager.StreamingSeatLanContext = () => new StreamingSeatLan.Context([LanAddress], null, null, null);
        Assert(plain.Manager.RenderStreamLanOffer("http://192.168.1.77:13337") is (false, false, true),
            "no certificate at all: plain ws for a plain-http LAN page (CAR9)");
        var json = BrowserJson.Serialize(new BrowserRenderStreamLanDto(true, false, true));
        Assert(json == "{\"webTransport\":true,\"tls\":false,\"ws\":true}", $"the wire shape: {json}");
    }

    private static void TheTokenIsNeverLogged()
    {
        var root = RepoRoot();
        foreach (var file in new[] { Path.Combine("Protocol", "StreamingSeatDescriptor.cs"), Path.Combine("Session", "StreamingSeatLaunch.cs") })
        {
            var source = File.ReadAllText(Path.Combine(root, "src", "CouchCoop.Mod", file));
            foreach (var call in new[] { "CouchCoopLog", "Console.", "HeadlessLog", "Stderr", "Debug.", "Trace." })
            {
                Assert(!source.Contains(call, StringComparison.Ordinal), $"{file} logs nothing ({call})");
            }
        }

        var connection = File.ReadAllText(Path.Combine(root, "src", "CouchCoop.Mod", "Server", "CouchCoopWebSocketConnection.Send.cs"));
        var at = connection.IndexOf("private BrowserEnvelope WithRenderStream(", StringComparison.Ordinal);
        Assert(at >= 0, "the connection attaches the descriptor in one place");
        var body = connection[at..connection.IndexOf("\n    }\n", at, StringComparison.Ordinal)];
        Assert(!body.Contains("Log", StringComparison.Ordinal), "attaching the descriptor logs nothing");
        Assert(body.Contains("if (_isHeadlessClient && descriptor is not null\n            && Audio.Seat.GrcAudioCue.CredentialFor(", StringComparison.Ordinal),
            "only a streaming seat obtains the audio credential for its descriptor");

        // The host's launch line names the hub and the evidence dir; the token does not exist yet on the host.
        var launcher = File.ReadAllText(Path.Combine(root, "src", "CouchCoop.Mod", "Session", "HeadlessClientManager.Launch.cs"));
        var apply = launcher.IndexOf("internal void ApplyStreamingSeatLocked(", StringComparison.Ordinal);
        var applyBody = launcher[apply..launcher.IndexOf("\n    }\n", apply, StringComparison.Ordinal)];
        Assert(!applyBody.Contains("live-token\"", StringComparison.Ordinal) && !applyBody.Contains("ReadAllText", StringComparison.Ordinal)
            && !applyBody.Contains("GrcAudioCue.CredentialFor", StringComparison.Ordinal),
            "the host never reads the token");
    }

    private static void HostCaptureUsesAPrivateEnvironment()
    {
        var config = new StreamingSeatLaunch.Config(Extension, Calibration, NetModule: "/capture/net.so");
        var evidence = StreamingSeatLaunch.EvidenceDirectory("/host/user", 0);
        var origins = StreamingSeatLaunch.AllowedOrigins(HeadlessClientManager.HostPort, "http://127.0.0.1:5190");
        var environment = StreamingSeatLaunch.HostEnvironment(config, evidence, origins);
        Assert(environment["GRC_LIVE_LISTEN"] == "127.0.0.1:13346", "host uses its own loopback band");
        Assert(environment["GRC_LIVE_CARRIERS"] == "ws", "host capture has only the relay's carrier");
        Assert(environment["GRC_HEADLESS_TEXTURE_RELEASE"] == "off", "host preserves mirror asset pixels");
        Assert(!environment.ContainsKey("GRC_CANVAS_TEXTURE_RESOLVE"), "headless hosts do not need pre-load CanvasTexture resolution");
        Assert(environment["GRC_LIVE_MAX_CONNECTIONS"] == "64", "several browsers can watch the host");
        Assert(!environment.ContainsKey(StreamingSeatRole.EnvironmentVariable), "a host is not a streaming seat");
        Assert(!environment.Keys.Any(key => key is "GRC_LIVE_EXPOSE" or "GRC_LIVE_NET_MODULE"
            || key.StartsWith("GRC_LIVE_TLS_", StringComparison.Ordinal)
            || key.StartsWith("GRC_LIVE_WT_", StringComparison.Ordinal)
            || key == StreamingSeatDescriptor.LanPlaintextEnvironmentVariable), "host has no LAN, TLS or WT settings");
        Assert(!environment.Keys.Any(key => key is "GRC_HEADLESS_CANVAS_TEXTURE" or "GRC_HEADLESS_PARTICLES"
            or "GRC_PREDRAW_PUMP"), "host omits shims that refuse a rendered display");
        Assert(environment["GRC_STREAM_VERSION"] == "24", "host uses the same wire version as the seat");
        Assert(environment["GRC_RESOURCE_HINTS"] == "integrator"
            && environment["GRC_RESOURCE_HINT_PATHS"] == CouchCoopStreamPreload.BuildHintPaths(CouchCoopAtlasManifest.Pages),
            "host hints the same curated paths as a seat");
        Assert(!environment.ContainsKey("GRC_VIEWPORTS"), "host uses viewport surfaces by default");
        Assert(environment["GRC_MODE"] == "standby" && environment["GRC_CALIBRATION"] == Calibration,
            "host starts in standby with the configured calibration");
#if COUCHCOOP_DEV_PATHS
        Assert(environment["GRC_EVIDENCE_DIR"] == evidence && evidence.EndsWith("slot-0", StringComparison.Ordinal),
            "host evidence is isolated from seats");
#else
        Assert(!environment.ContainsKey("GRC_EVIDENCE_DIR"), "release host has no evidence environment");
#endif
        Assert(environment["GRC_LIVE_ALLOWED_ORIGINS"] == string.Join(',', origins)
            && origins.Contains("http://127.0.0.1:5190"), "host includes loopback and dev origins");
        var derived = StreamingSeatLaunch.HostEnvironment(config with { AbiTable = "/capture/abi" }, evidence, origins);
        Assert(derived["GRC_ABI_TABLE"] == "/capture/abi" && !derived.ContainsKey("GRC_CALIBRATION"),
            "host can derive calibration from the ABI table");
        var windowed = StreamingSeatLaunch.HostEnvironment(config, evidence, origins, windowedHost: true);
        Assert(windowed["GRC_MODE"] == "detached", "windowed host starts lean detached at first couch use");
        Assert(windowed.TryGetValue("GRC_CANVAS_TEXTURE_RESOLVE", out var resolve) && resolve == "1",
            "windowed host resolves CanvasTextures created before capture loaded");
        Assert(environment.All(kv => kv.Key == "GRC_MODE" || windowed[kv.Key] == kv.Value),
            "windowed host preserves other headless host settings");
        var seatEnvironment = StreamingSeatLaunch.Environment(config, StreamingSeatLaunch.HubPortForSlot(2), "/seat/evidence", origins);
        Assert(environment.All(kv => kv.Key is "GRC_LIVE_LISTEN" or "GRC_HEADLESS_TEXTURE_RELEASE" or "GRC_LIVE_CARRIERS"
            or "GRC_EVIDENCE_DIR" || seatEnvironment[kv.Key] == kv.Value),
            "all other capture settings match the seat table");
        var psi = new ProcessStartInfo();
        foreach (var (key, value) in environment) psi.Environment[key] = value;
        psi.Environment["GRC_HOST_INHERITED"] = "host-only";
        StreamingSeatLaunch.ClearInherited(psi);
        Assert(!psi.Environment.Keys.Any(key => key.StartsWith("GRC_", StringComparison.Ordinal)),
            "seat launches strip the host's capture environment including unknown GRC keys");
        Console.WriteLine("host capture environment: 20 assertions passed.");
    }

    private static void HostCaptureFailuresKeepTheMirror()
    {
        var config = new StreamingSeatLaunch.Config(Extension, Calibration);
        var probe = RenderCaptureLoadProbeTests.NoNativeProbe();
        var prepares = 0;
        var loads = 0;
        StreamingSeatLaunch.ConfigResult Resolve() => new(config, null);
        void Prepare(StreamingSeatLaunch.Config value) { Assert(value == config, "prepare receives resolved config"); prepares++; }
        RenderCaptureExtensionLoader.LoadResult Load(string path) { Assert(path == Extension, "load uses resolved extension"); loads++; return new(true, "Ok"); }
        var windowed = RenderStreamSelf.StartHostCapture(false, false, Resolve, Prepare, Load, probe);
        Assert(windowed.Kind == RenderStreamSelf.HostCaptureOutcomeKind.Prepared && prepares == 1 && loads == 0,
            "configured windowed host prepares without loading or an opt-in gate");
        Assert(windowed.Deferred is not null && windowed.Deferred.EnsureLoaded() is null && loads == 1,
            "first windowed use loads the prepared extension");
        Assert(windowed.Deferred!.EnsureLoaded() is null && loads == 1, "later requests reuse the loaded extension");
        foreach (var headless in new[] { false, true })
        {
            var seat = RenderStreamSelf.StartHostCapture(true, headless, () => throw new Exception(), Prepare, Load, probe);
            Assert(seat.Kind == RenderStreamSelf.HostCaptureOutcomeKind.Off, "host load path excludes clients");
            var unresolved = RenderStreamSelf.StartHostCapture(false, headless, () => new(null, "missing capture"), Prepare, Load, probe);
            Assert(unresolved.Kind == RenderStreamSelf.HostCaptureOutcomeKind.Unavailable && loads == 1,
                "invalid configuration never loads capture");
            var unconfigured = RenderStreamSelf.StartHostCapture(false, headless, () => new(null, null), Prepare, Load, probe);
            Assert(unconfigured.Kind == RenderStreamSelf.HostCaptureOutcomeKind.Off, "unconfigured host stays off");
            var thrown = RenderStreamSelf.StartHostCapture(false, headless, Resolve,
                _ => throw new IOException("evidence unavailable"), Load, probe);
            Assert(thrown.Kind == RenderStreamSelf.HostCaptureOutcomeKind.Unavailable && loads == 1,
                "preparation exceptions also keep the host running");
        }
        var loaded = RenderStreamSelf.StartHostCapture(false, true, Resolve, Prepare, Load, probe);
        Assert(loaded.Kind == RenderStreamSelf.HostCaptureOutcomeKind.Loaded && prepares == 2 && loads == 2,
            "configured headless host prepares and loads immediately");
        var failed = RenderStreamSelf.StartHostCapture(false, true, Resolve, Prepare, _ => new(false, "Failed"), probe);
        Assert(failed.Kind == RenderStreamSelf.HostCaptureOutcomeKind.Unavailable && failed.Message!.Contains("Failed"),
            "a headless host load failure is reported without refusing process startup");
        var deferredFailure = RenderStreamSelf.StartHostCapture(false, false, Resolve, Prepare, _ => new(false, "Failed"), probe);
        Assert(deferredFailure.Kind == RenderStreamSelf.HostCaptureOutcomeKind.Prepared
            && deferredFailure.Deferred!.EnsureLoaded() == "load-failed:Failed",
            "windowed load failure is deferred until a page requests capture");
        Assert(!StreamingSeatLaunch.HostEnvironment(config, "/host/evidence", []).ContainsKey(StreamingSeatRole.EnvironmentVariable),
            "host capture never assigns the seat role");
        Console.WriteLine("host capture outcomes: 21 assertions passed.");
    }

    private static void HostEnvironmentReachesBothReaders()
    {
        var native = new Dictionary<string, string?> { ["GRC_LIVE_EXPOSE"] = "lan" };
        var managed = new Dictionary<string, string?>(native);
        var environment = StreamingSeatLaunch.HostEnvironment(new(Extension, Calibration), "/host/evidence", ["http://127.0.0.1:13337"], windowedHost: true);
        RenderStreamSelf.ApplyHostEnvironment(environment, native.Keys, (key, value) => native[key] = value,
            (key, value) => managed[key] = value);
        Assert(native["GRC_LIVE_EXPOSE"] is null && managed["GRC_LIVE_EXPOSE"] is null,
            "stale capture overrides are cleared from native and managed environments");
        Assert(environment.All(kv => native[kv.Key] == kv.Value && managed[kv.Key] == kv.Value),
            "native capture and managed relay receive every environment value");
        Console.WriteLine("host capture environment applier: 2 assertions passed.");
    }

    private static void HostCaptureVariableIsConfigurationNotAWarning()
    {
        var host = StreamingSeatRole.StartCapture(false, Extension, _ => true, _ => throw new InvalidOperationException(),
            isHeadlessClient: false);
        Assert(host.Kind == StreamingSeatRole.CaptureOutcomeKind.Off && host.Message is null,
            "on the host the capture variable configures its streaming seat: nothing loads and nothing warns");
        var seat = StreamingSeatRole.StartCapture(false, Extension, _ => true, _ => throw new InvalidOperationException(),
            isHeadlessClient: true);
        Assert(seat.Kind == StreamingSeatRole.CaptureOutcomeKind.IgnoredExtension, "a normal seat still warns");
        Assert(StreamingSeatRole.EnvironmentVariable == "COUCHCOOP_STREAMING_SEAT", "the launch role flag stays compatible");
    }

    private static void ItemTaggerGroupsMatchTheModules()
    {
        RenderStreamItemTagger.ItemTagFacts F(string name, string type, string? parentName = null,
            string? parentScene = null, bool rewardAncestor = false)
            => new(name, type, parentName, parentScene, rewardAncestor);

        var groups = (RenderStreamItemTagger.ItemTagFacts f) => RenderStreamItemTagger.GroupsFor(f);
        Assert(groups(F("Tips", "NHoverTipSet")).SequenceEqual(new[] { RenderStreamItemTagger.HoverTipGroup }),
            "a hover-tip root has its own role group");
        RenderStreamHoverTipOwnerTests.Run();
        Assert(groups(F("NHandCardHolder-CARD", "NHandCardHolder")).Contains(RenderStreamItemTagger.HandHolderGroup),
            "a hand card holder is tagged a holder");
        Assert(groups(F("NPlayerHand", "NPlayerHand")).Contains(RenderStreamItemTagger.HandRootGroup),
            "the hand root is tagged");
        Assert(groups(F("CardHolderContainer", "Godot.Control")).Contains(RenderStreamItemTagger.HandContainerGroup),
            "the hand container is tagged by name");
        Assert(groups(F("Arrow", "NTargetingArrow")).Contains(RenderStreamItemTagger.TargetingArrowGroup),
            "a targeting arrow is tagged");
        Assert(groups(F("Screen", "NChooseACardSelectionScreen")).Contains(RenderStreamItemTagger.HandChoiceGroup)
            && groups(F("SelectModeBackstop", "Godot.ColorRect")).Contains(RenderStreamItemTagger.HandChoiceGroup),
            "both hand-choice hosts are tagged");
        Assert(groups(F("HealthBar", "Godot.Control", parentName: "Creature",
            parentScene: "res://scenes/combat/creature.tscn")).Contains(RenderStreamItemTagger.CreatureHudGroup),
            "a creature HealthBar group is tagged");
        Assert(groups(F("Intents", "Godot.Control", parentName: "Creature",
            parentScene: "res://scenes/combat/creature.tscn")).Contains(RenderStreamItemTagger.CreatureHudGroup),
            "a creature Intents group is tagged");
        Assert(groups(F("SelectionReticle", "Godot.Control", parentName: "Creature",
            parentScene: "res://scenes/combat/creature.tscn")).Contains(RenderStreamItemTagger.CreatureReticleGroup),
            "a creature reticle is tagged");
        Assert(groups(F("PowerContainer", "Godot.Control", parentName: "HealthBar",
            parentScene: "res://scenes/combat/creature_state_display.tscn")).Contains(RenderStreamItemTagger.CreaturePowerGroup),
            "a creature power container is tagged under its state display");
        Assert(groups(F("PowerContainer", "Godot.Control", parentName: "HealthBar",
            parentScene: "res://scenes/combat/creature.tscn")).Count == 0,
            "a power container requires a state-display parent scene");
        Assert(groups(F("PowerContainer", "Godot.Control", parentName: "Elsewhere",
            parentScene: "res://scenes/combat/creature_state_display.tscn")).Count == 0,
            "a power container requires a HealthBar parent name");
        // The same names outside a creature are NOT tagged (a creature's own inner HealthBar must not move alone).
        Assert(groups(F("HealthBar", "Godot.Control", parentName: "Elsewhere",
            parentScene: "res://scenes/combat/creature_state_display.tscn")).Count == 0,
            "a non-creature HealthBar is not a HUD group");
        Assert(groups(F("CardReward", "NCardRewardSelectionScreen")).Contains(RenderStreamItemTagger.CardRewardRootGroup),
            "the card-reward screen root is tagged");
        var coverScreens = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
            File.ReadAllText(Path.Combine(RepoRoot(), "tests", "fixtures", "render-stream", "hand-cover-screens.json")))!;
        Assert(coverScreens["deck-view"] == "NDeckViewScreen", "the deck-view root is a hand-cover regression case");
        foreach (var (label, screen) in coverScreens)
        {
            Assert(groups(F("Screen", screen)).Contains(RenderStreamItemTagger.HandCoverGroup),
                $"{label} ({screen}) covers hand chrome regardless of its input filter or drawn bounds");
        }
        Assert(!groups(F("Screen", "NPlayerHand")).Contains(RenderStreamItemTagger.HandCoverGroup)
            && !groups(F("Screen", "Godot.Control")).Contains(RenderStreamItemTagger.HandCoverGroup)
            && !groups(F("Screen", "NChooseACardSelectionScreen")).Contains(RenderStreamItemTagger.HandCoverGroup)
            && !groups(F("SelectModeBackstop", "Godot.ColorRect")).Contains(RenderStreamItemTagger.HandCoverGroup),
            "hand chrome cover tags belong only to the recognised overlay screens");
        Assert(groups(F("Card", "NCard", rewardAncestor: true)).Contains(RenderStreamItemTagger.CardRewardCardGroup)
            && groups(F("Card", "NCard")).Count == 0,
            "an NCard is tagged only under a card-reward screen");
        Assert(groups(F("Relic", "NTreasureRoomRelicHolder")).Contains(RenderStreamItemTagger.TreasureRelicGroup),
            "the treasure relic holder is tagged");
        Assert(groups(F("Option", "NEventOptionButton")).Contains(RenderStreamItemTagger.EventOptionGroup),
            "an event option button is tagged");
        Assert(groups(F("ScryMask", "NCrystalSphereMask")).Contains(RenderStreamItemTagger.OpaqueShaderFallbackGroup)
            && !groups(F("ScryMask", "ColorRect")).Contains(RenderStreamItemTagger.OpaqueShaderFallbackGroup),
            "only the reveal mask requests opaque shader fallback");
        Assert(groups(F("Rest", "NRestSiteButton")).Contains(RenderStreamItemTagger.RestSiteGroup),
            "a rest-site choice is tagged");
        foreach (var shop in new[] { "NMerchantRelic", "NMerchantPotion", "NMerchantCard", "NMerchantCardRemoval", "NBlitzMerchantSlot" })
        {
            Assert(groups(F("Item", shop)).Contains(RenderStreamItemTagger.ShopItemGroup),
                $"a merchant inventory item ({shop}) is tagged a shop item");
        }
        Assert(groups(F("Else", "NCard")).Count == 0, "an ordinary widget is not confirm-tagged");

    }

    // TWO-SIDED LOCKSTEP (C# side): the tagger's `<Role>Group` consts equal tests/fixtures/render-stream/item-groups.json,
    // keyed by role (`HandHolderGroup` ↔ `hand_holder`). The frontend's stream-ext/__tests__/groups.spec.ts asserts its
    // `RS_GROUP_<ROLE>` exports equal the same table, so a name renamed on one side only fails a test.
    private static void ItemTaggerGroupNamesMatchTheSharedTable()
    {
        var path = Path.Combine(RepoRoot(), "tests", "fixtures", "render-stream", "item-groups.json");
        var table = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!
            .Where(entry => !entry.Key.StartsWith('_'))
            .ToDictionary(entry => entry.Key, entry => entry.Value);

        var consts = typeof(RenderStreamItemTagger)
            .GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.NonPublic)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string) && field.Name.EndsWith("Group", StringComparison.Ordinal))
            .ToDictionary(field => RoleKey(field.Name[..^"Group".Length]), field => (string)field.GetRawConstantValue()!);

        Assert(table.Count == 17, $"the shared table lists the 17 groups (got {table.Count})");
        Assert(consts.Count == table.Count && consts.All(entry => table.TryGetValue(entry.Key, out var name) && name == entry.Value),
            "the tagger's group consts equal the shared table: "
            + string.Join(", ", consts.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key}={entry.Value}")));

        static string RoleKey(string pascal) =>
            string.Concat(pascal.Select((c, i) => char.IsUpper(c) && i > 0 ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
    }

    // BuildFacts runs for every node on the streaming seat, so the parent's facts are read only for names a creature
    // HUD rule keys on. Every rule that reads ParentName/ParentSceneFile must key on one of those names.
    private static void ItemTaggerReadsParentFactsOnlyForCreatureNames()
    {
        foreach (var name in new[] { "HealthBar", "Intents", "SelectionReticle", "PowerContainer" })
        {
            Assert(RenderStreamItemTagger.NeedsParentFacts(name), $"{name} reads its parent's facts");
        }

        foreach (var name in new[] { "Card", "CardHolderContainer", "SelectModeBackstop", "Creature", "healthbar" })
        {
            Assert(!RenderStreamItemTagger.NeedsParentFacts(name), $"{name} does not read its parent's facts");
        }

        // Any other name groups the same whatever its parent is: the facts BuildFacts leaves null cannot matter.
        const string creature = "res://scenes/combat/creature.tscn";
        foreach (var (name, type) in new[] { ("Arrow", "NTargetingArrow"), ("Relic", "NTreasureRoomRelicHolder"), ("Else", "Godot.Control") })
        {
            var bare = RenderStreamItemTagger.GroupsFor(new(name, type, null, null, false));
            var withParent = RenderStreamItemTagger.GroupsFor(new(name, type, "HealthBar", creature, false));
            Assert(bare.SequenceEqual(withParent), $"{name}'s groups do not depend on its parent");
        }
    }

    private static Dictionary<string, string> SeatEnvironment(string auth) => new()
    {
        ["GRC_LIVE_ALLOWED_ORIGINS"] = "http://127.0.0.1:13337, http://localhost:13337",
        ["GRC_LIVE_LISTEN"] = "127.0.0.1:13366",
        ["GRC_STREAM_VERSION"] = "24",
        ["GRC_LIVE_AUTH"] = auth,
        ["GRC_EVIDENCE_DIR"] = "/home/p/ev",
        ["GRC_ROOT_SIZE"] = "presentation:1920x1080",
    };

    // The real environment preparation over a fake process launch, with no game or capture loaded.
    private sealed class Harness : IDisposable
    {
        public readonly List<(int Slot, bool Streaming)> Launches = [];
        public readonly List<Dictionary<string, string?>> Environments = [];
        public readonly List<FakeProcess> Spawned = [];
        public readonly HeadlessClientManager Manager;
        public readonly string UserDir = Path.Combine(RepoRoot(), ".local", "stream-pairing-" + Guid.NewGuid().ToString("N"));

        public Harness(bool configured, int maxWidth = StreamingSeatLaunch.DefaultMaxPresentationWidth)
        {
            HeadlessClientManager? manager = null;
            Manager = manager = new HeadlessClientManager(
                launcher: slot =>
                {
                    var psi = new ProcessStartInfo();
                    StreamingSeatLaunch.ClearInherited(psi);
                    manager!.ApplyStreamingSeatLocked(slot, psi, UserDir);
                    Environments.Add(new Dictionary<string, string?>(psi.Environment));
                    Launches.Add((slot, psi.Environment.ContainsKey(StreamingSeatRole.EnvironmentVariable)));
                    var process = new FakeProcess(slot);
                    Spawned.Add(process);
                    return process;
                },
                readinessProbe: (_, _) => Task.FromResult(true),
                streamingConfig: configured ? new StreamingSeatLaunch.Config(Extension, Calibration, maxWidth) : null, registerProcessExit: false,
                captureLoadProbe: RenderCaptureLoadProbeTests.NoNativeProbe());
            Manager.StreamingSeatLanContext = () => new StreamingSeatLan.Context([], null, null, null);
            // Each slot's hub on a free ephemeral port, not its fixed band port (a running game may hold that one);
            // the band mapping itself is checked against HeadlessClientManager.SlotToPort above.
            Manager.StreamingHubPortForSlot = HubPort;
        }

        private readonly Dictionary<int, int> _hubPorts = [];

        /// <summary>The hub port this harness's manager hands <paramref name="slot"/>, stable for the harness's life.</summary>
        public int HubPort(int slot)
        {
            lock (_hubPorts)
            {
                if (!_hubPorts.TryGetValue(slot, out var port))
                {
                    // Each probe is released before the next, so the OS may hand out a port again: never two slots one.
                    do port = TestPorts.ReserveEphemeralPort(IPAddress.Any);
                    while (_hubPorts.ContainsValue(port));
                    _hubPorts[slot] = port;
                }
                return port;
            }
        }

        public void Dispose()
        {
            Manager.Dispose();
            if (Directory.Exists(UserDir)) Directory.Delete(UserDir, recursive: true);
        }
    }

    private sealed class FakeProcess(int slot) : IHeadlessProcess
    {
        private bool _exited;
        public int Id => 30000 + slot;
        public bool HasExited => _exited;
        public int ExitCode => 0;
        public void ForceExit() => _exited = true;
        public bool RequestGracefulStop() { _exited = true; return true; }
        public void Kill() => _exited = true;
        public void Dispose() { }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CouchCoop.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new Exception("[RenderStreamPairingTests] could not locate the repo root.");
    }

    private static void Assert(bool condition, string label)
    {
        if (!condition) throw new Exception($"[RenderStreamPairingTests] FAILED: {label}");
    }
}
