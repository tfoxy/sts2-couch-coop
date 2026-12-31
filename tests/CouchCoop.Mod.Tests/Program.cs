using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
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

// The whole program, children included, keeps the host's app connection choice at a throwaway path: suites that start a
// host or a server read the store, and none of them may see or change the developer's own saved choice.
Environment.SetEnvironmentVariable(CouchCoopStorage.SessionWebTransportPathEnvironmentVariable,
    Path.Combine(Path.GetTempPath(), $"couchcoop-tests-app-connection-{Environment.ProcessId}", "app-connection.json"));

if (args is [MultiplayerNameStoreTests.ReadChildVerb, ..])
{
    MultiplayerNameStoreTests.RunReadChild();
    return;
}

if (args is [HostAnnouncerTests.RealLibraryChildVerb, ..])
{
    await HostAnnouncerTests.RunRealLibraryAsync();
    return;
}

if (args is ["host-announcer", ..])
{
    await HostAnnouncerTests.RunAsync();
    return;
}

if (args is ["host-firewall", ..])
{
    HostFirewallTests.Run(requireLibrary: true);
    return;
}

if (args is ["host-trouble", ..])
{
    await HostTroubleTests.RunAsync();
    return;
}

if (args is ["connection-control-routes", ..])
{
    await ConnectionControlRouteTests.RunAsync();
    Console.WriteLine("connection control routes: ok");
    return;
}

if (args is ["internal-server-error", ..])
{
    await InternalServerErrorReportTests.RunAsync();
    await BrowserServerRouteTests.RunInternalServerErrorsAsync();
    Console.WriteLine("internal server error routes: ok (5 cases)");
    return;
}

if (args is ["player-names", ..])
{
    MultiplayerNameStoreTests.Run();
    MirrorSeatRosterTests.Run();
    PlayerNameRosterTests.Run();
    Console.WriteLine("player names: ok");
    return;
}

if (args is ["host-performance", ..])
{
    HostPerformanceEnvelopeTests.Run();
    Console.WriteLine("host performance: ok (11 cases)");
    return;
}

if (args is ["stream-spine", ..])
{
    HeadlessSpineFreezeTests.Run();
    StreamSpineStillsTests.Run();
    return;
}

if (args is ["render-stream-warmup", ..])
{
    await RenderStreamWarmupTests.RunAsync();
    RenderStreamWarmupInventoryTests.Run();
    if (args.Length > 1) RenderStreamWarmupInventoryTests.Report(args[1]);
    return;
}

if (args is ["stream-tweens", ..])
{
    StreamTweenAnnouncerTests.Run();
    await BrowserServerRouteTests.RunStreamClientDecorAsync();
    return;
}

if (args is ["stream-decor", ..])
{
    StreamDecorFreezeTests.Run();
    StreamIntentAnnouncerTests.Run();
    await BrowserServerRouteTests.RunStreamClientDecorAsync();
    return;
}

if (args is ["stream-static-particles", ..])
{
    StreamStaticParticlesTests.Run();
    await BrowserServerRouteTests.RunStreamStaticParticlesAsync();
    return;
}

if (args is ["suspender-enable", ..])
{
    HeadlessSuspenderEnableTests.Run();
    return;
}

if (args is ["headless-loading", ..])
{
    await HeadlessAssetLoadingActivityTests.RunAsync();
    Console.WriteLine("headless loading: ok");
    return;
}

if (args is ["direct-ip-host", ..])
{
    await DirectIpHttpsHostServiceTests.RunAsync();
    return;
}

if (args is ["host-access-routes", ..])
{
    await BrowserServerRouteTests.RunCouchPlayJoinRoutesAsync();
    await BrowserServerRouteTests.RunHostAccessRoutesAsync();
    return;
}

if (args is ["input-coalescer", ..])
{
    InputCoalescerTests.Run();
    Console.WriteLine("input coalescer: 16 cases passed");
    return;
}

if (args is ["asset-single-flight", ..])
{
    await AssetSingleFlightTests.RunAsync();
    HeadlessAssetExtractionGuardTests.Run();
    Console.WriteLine("asset single-flight: ok");
    return;
}

if (args is ["audio-tmpsfx", ..])
{
    await AudioTmpSfxRouteTests.RunAsync();
    Console.WriteLine("audio tmpsfx: ok");
    return;
}

if (args is [ReleaseDevPathsTests.ChildVerb, ..])
{
    await ReleaseDevPathsTests.RunChildAsync();
    return;
}

if (args is [ReleaseDevPathsTests.Verb, ..])
{
    await ReleaseDevPathsTests.RunAsync();
    return;
}

if (args is ["perf-reports", ..])
{
#if COUCHCOOP_DEV_PATHS
    SceneDeltaWireMetricsTests.Run();
#endif
    StaticBackgroundRenderMetricsTests.Run();
    SpineBakeMetricsTests.Run();
    await BrowserServerRouteTests.RunPerfReportRoutesAsync();
    Console.WriteLine("perf reports: ok");
    return;
}

if (args is ["geoclip-refusal", ..])
{
    GeoclipBakeMetricsTests.Run();
    await GeoclipRouteTests.AssertRefusalHeaderAsync();
    Console.WriteLine("geoclip refusal: ok");
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- mdns-harness [seconds] [name]` runs ONLY the mDNS
// responder, so it can be probed with a real resolver (`dig @224.0.0.251 -p 5353 <name> A`) alongside a live
// avahi. It is a manual verification path — the suite below never opens port 5353. See MdnsResponderHarness.
if (args is [MdnsResponderHarness.Verb, ..])
{
    await MdnsResponderHarness.RunAsync(args);
    return;
}

// Offline wire report: `dotnet run --project tests/CouchCoop.Mod.Tests -- wire-report <recording.ndjson>` replays a
// recorded mirror stream through the live wire recorder's aggregator and prints the shared perf-report/1
// envelope. Like the mDNS harness this is a measurement path, not a suite — it runs alone and exits.
#if COUCHCOOP_DEV_PATHS
if (args is [WireReportHarness.Verb, ..])
{
    Environment.Exit(await WireReportHarness.RunAsync(args));
}
#endif

// `dotnet run --project tests/CouchCoop.Mod.Tests -- secure-origin-harness` checks that the
// published-private-key provider is STILL alive — real fetch, real listener, real system-trust-store
// handshake. Needs internet, so it is a manual/pre-release path rather than a suite. See the file header.
if (args is [SecureOriginHarness.Verb, ..])
{
    Environment.Exit(await SecureOriginHarness.RunAsync(args));
}

// Join-failure live check: `dotnet run --project tests/CouchCoop.Mod.Tests -- join-fault-harness <staticRoot>
// [port]` serves the REAL browser server with a HeadlessClientManager whose launcher throws, so a real browser
// pointed at it takes the `joinRejection: "join-failed"` path end to end and renders the picker's failure copy.
// A manual path like the harnesses above: it holds a port and never exits on its own. Same spirit as the
// harness's `--assets-stall` — inject the fault at the seam where the real one lived, rather than mocking the UI.
if (args is [BrowserServerRouteTests.JoinFaultVerb, ..])
{
    Environment.Exit(await BrowserServerRouteTests.ServeJoinFaultAsync(args));
}

// `-- secure-seat-harness` checks, across two real processes, that a seat-shaped
// child (headless flag, isolated data home) brings up its own secure listener from the HOST's handed-down
// certificate cache, and that the host can resolve its port. See the file header.
if (args is [SecureSeatHarness.Verb, ..])
{
    Environment.Exit(await SecureSeatHarness.RunAsync(args));
}

if (args is [ManagedCacheProcessTests.ChildVerb, ..])
{
    Environment.Exit(await ManagedCacheProcessTests.RunChildAsync(args));
}

if (args is ["audio-host-state", ..])
{
    HostMusicStateTests.Run();
    HostAudioMarshallingTests.Run();
    Console.WriteLine("audio host state: ok");
    return;
}

if (args is [SeatBrowserPipeTests.HostUiChildVerb, var namesMode])
{
    Environment.Exit(await SeatBrowserPipeTests.RunHostUiChildAsync(namesMode == "names-available"));
}

if (args is [SeatBrowserPipeTests.RootedChildVerb, ..])
{
    Environment.Exit(await SeatBrowserPipeTests.RunRootedChildAsync());
}

// Runs both halves of the headless seat's pad isolation alone: the joypad InputMap strip (the engine route) and the
// Steam Input patch's targets (the route that never consults the InputMap). Both are pure — type metadata and
// ordinary collections only — so they are safe without an engine and stay independently green of the later
// QR-layout contract.
// The guard that keeps the root window embedding its subwindows when a mod opens its own OS window: planner and
// breaker only, pure.
if (args is ["root-window", ..])
{
    RootWindowEmbeddingGuardTests.Run();
    HeadlessViewportTests.ArmedShrinkKeepsPresentationOwnership();
    Console.WriteLine("Headless viewport armed shrink: 1 passed.");
    return;
}

if (args is ["lat-probe", ..])
{
    await SeatLatProbeTests.RunAsync();
    return;
}

if (args is ["headless-input", ..])
{
    HeadlessJoypadInputMapIsolationTests.Run();
    SeatSteamControllerIsolationTargetsTests.Run();
    Console.WriteLine("headless input: ok");
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- host-guards` runs the hosting guards ALONE: the patch
// TARGET resolution, the composite host's peer routing, and the Harmony ordering + client-cap rules that decide
// how many players can actually connect. They are pure — no IO, no Harmony install, no live game, no port — which
// makes them the one slice of this suite that is safe to run on its own, and the way to verify a hosting change
// when something else in the full run is unhappy. They also run in the normal sequence below.
// `dotnet run --project tests/CouchCoop.Mod.Tests -- fmod-stub` runs the FMOD singleton stub's source generator
// ALONE: the rules that decide whether the no-op GDScript a headless seat swaps in before tearing FMOD down
// actually compiles. Pure strings, no Godot types, no IO. Its own verb so it runs in isolation, and because this
// is the seam that stands between a third-party mod's FMOD call and a native SIGSEGV on the seat.
if (args is ["audio", ..])
{
    AudioNativeLayerTests.Run();
    StreamLaneSubscriptionTests.Run();
    await AudioHostServiceTests.RunAsync();
    await SeatAudioFeedTests.RunAsync();
    await HostAudioReportTests.RunAsync();
    await GrcAudioCueTests.RunAsync();
    await SeatGameSoundTests.RunAsync();
    await GrcAudioHostTests.RunAsync();
    await SeatAudioLaneConnectionTests.RunAsync();
    await BrowserServerRouteTests.RunSessionAudioAsync();
    Console.WriteLine("audio: ok");
    return;
}

if (args is ["fmod-stub", ..])
{
    FmodSingletonStubTests.Run();
    Console.WriteLine("fmod-stub: ok");
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- streaming-seat` runs the streaming seat role ALONE: which
// headless savers an instance installs, whether it loads the render capture or refuses to start, and the source
// pins that mod init and the seat launcher ask the role. Pure, no engine.
if (args is [StreamingSeatRoleTests.Verb, ..])
{
    RenderCaptureExtensionLoaderTests.Run();
    StreamingSeatRoleTests.Run();
    Console.WriteLine("streaming seat: ok");
    return;
}

// `-- pointer-targets`: pointer-target placement alone (pure).
if (args is [PointerTargetPlacementTests.Verb, ..])
{
    PointerTargetPlacementTests.Run();
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- render-stream-pairing` runs the new renderer's host half ALONE:
// every capture seat's standby launch environment and the seat's descriptor (pure), then the
// descriptor over a real seat socket relayed through the seat pipe (a child process that IS the streaming seat).
if (args is [RenderCaptureAvailabilityTests.Verb, ..])
{
    RenderCaptureAvailabilityTests.Run();
    return;
}

if (args is ["render-stream-tagger", ..])
{
    RenderStreamPairingTests.RunItemTaggerTests();
    Console.WriteLine("render-stream tagger: ok");
    return;
}

if (args is ["hand-targets", ..])
{
    HandTargetEnvelopeTests.Run();
    HandTargetReporterTests.Run();
    return;
}

if (args is ["session-host", ..])
{
    await BrowserServerRouteTests.RunSessionHostAsync(args);
    return;
}

if (args is [SessionUdpForwardHarness.Verb, var forwardPort])
{
    await SessionUdpForwardHarness.RunAsync(int.Parse(forwardPort, System.Globalization.CultureInfo.InvariantCulture));
    return;
}

if (args is ["session-leave"])
{
    await BrowserServerRouteTests.RunSessionLeaveAsync();
    return;
}

if (args is ["session-players"])
{
    await BrowserServerRouteTests.RunSessionPlayersAsync();
    return;
}

if (args is ["session-shape-client", .. var shapes])
{
    await new SessionShapeClient(Console.Out).RunAsync(shapes, CancellationToken.None);
    return;
}

if (args is ["session-shape", ..])
{
    SessionShapeTests.Run();
    return;
}

if (args is ["session-languages"])
{
    await BrowserServerRouteTests.RunSessionLanguagesAsync();
    return;
}

if (args is ["session-v1", ..])
{
    await BrowserServerRouteTests.RunSessionRoutesAsync(args.ElementAtOrDefault(1));
    return;
}

if (args is ["render-stream-keepalive", ..])
{
    await BrowserServerRouteTests.RunRenderKeepAliveAsync();
    return;
}

if (args is [RenderStreamPairingTests.Verb, ..])
{
    await RenderStreamPairingTests.RunAsync();
    await BrowserServerRouteTests.RunRenderRelayRoutesAsync();
    await BrowserServerRouteTests.RunSessionRoutesAsync(null);
    await BrowserServerRouteTests.RunRenderStreamDescriptorRoutesAsync();
    Console.WriteLine("render-stream pairing: ok");
    return;
}

if (args is [StreamPreloadTests.Verb, ..])
{
    StreamPreloadTests.Run();
    return;
}

if (args is [BrowserServerRouteTests.RenderStreamSeatChildVerb, ..])
{
    Environment.Exit(await BrowserServerRouteTests.RunRenderStreamSeatChildAsync(args[1..]));
}

if (args is ["host-guards", ..])
{
    NetTransportPatchTargetsTests.Run();
    CommandLineOverrideTests.Run();
    HostPeerRoutingTests.Run();
    HostTransportCapacityTests.Run();
    SavedRunLoadLobbyIdentityTests.PeerCleanupRoutes();
    // The lobby mount patch's RETRY contract — pure, no Harmony install and no game, same standing as the
    // legs above. Registered here as well as in the full sequence: the sequence reaches IdleHostCostTests
    // again, but the regression it guards (one failed patch attempt costing the lobby its QR button for the
    // whole process) is invisible until someone opens a lobby, so it is worth reaching without a full run.
    IdleHostCostTests.MountPlanContract();
    // The gate that decides whether a lobby screen is evaluated at all — same standing (pure, no engine), and
    // the same invisible-until-someone-opens-a-lobby failure mode.
    IdleHostCostTests.LobbyEvaluationContract();
    // The pause menu's mount point. Same standing again, and its failure is invisible until someone pauses a
    // run — later still than opening a lobby, which is why it is worth reaching without a full run.
    IdleHostCostTests.PauseMenuMountTargetsResolve();
    // The lobby-assignment hooks: the QR panel learns of a lobby assignment (and the saved-run screen's host or
    // client role) from these five methods, so a renamed or reshaped one silently costs the saved-run lobby its
    // button. Same standing as the mount points above: pure metadata reflection.
    CouchCoopGameFactsTests.TargetsResolve();
    // The lobby player cap, read without a state snapshot: the front, the admission ceiling, host-start sizing, the
    // saved-run record, the parity oracle, and the one member the reader looks up by name. Pure, no engine.
    LobbyCapReadTests.Run();
    LobbyCapReadTests.LobbyCapMemberResolves();
    // The roster hooks: who is in a lobby or a run is learned from these seven methods, so a renamed or reshaped one
    // silently leaves the join picker stale. Same standing: pure metadata reflection.
    CouchCoopRosterObserverTests.TargetsResolve();
    LobbySupportCheckpointsTests.Run();
    DailyCustomLobbyTests.Run();
    Console.WriteLine("host guards: ok");
    return;
}

if (args is ["blitz-dread-lobby", ..])
{
    BlitzDreadLobbyTests.Run();
    return;
}

if (args is ["renderer-availability", ..])
{
    await BrowserServerRouteTests.RunRendererAvailabilityRoutesAsync();
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- seats` runs the seat allocator ALONE: slot/netId
// allocation and reuse, the lobby-cap-driven slot range (which is what decides whether a fifth-to-eighth player
// gets a seat at all), the reap/detach bookkeeping, the seat launch contract, and the lock-ordering pins that
// keep the cap probe off the manager's lock. Pure in the same sense as host-guards — a fake launcher and an
// instant readiness probe stand in for a real game process and a real HTTP poll — and registered here because
// it is the focused way to verify a change to the seat cap without a full run. (It was once the ONLY way: the
// sequence used to die partway through — see the note above HeadlessAudioMuteTargetsTests — and now does not.)
if (args is [WindowsSeatLifetimeTests.Verb, ..])
{
    WindowsSeatLifetimeTests.Run();
    return;
}

if (args is ["host-exit-entry", var entry])
{
    await HostExitPostTests.RunEntryAsync(entry);
    return;
}

if (args is ["host-exit-posts", ..])
{
    await HostExitPostTests.RunAsync();
    return;
}

if (args is [HostTermExitTests.Verb, ..])
{
    await HostTermExitTests.RunAsync();
    return;
}

if (args is ["headless-disconnect-exit", ..])
{
    await HeadlessDisconnectExitTests.RunAsync();
    return;
}

if (args is ["headless-process-exit", ..])
{
    HeadlessProcessExitTests.Run();
    return;
}

if (args is [HostSeatExitTests.Verb, ..])
{
    await HostSeatExitTests.RunAsync();
    return;
}

if (args is ["seats", ..])
{
    await HostSeatExitTests.RunAsync();
    WindowsSeatLifetimeTests.Run();
    HeadlessProcessExitTests.Run();
    HostExitWaitTests.Run();
    await HeadlessClientManagerTests.RunAsync();
    // Run presence for a browser disconnect and a seat launch: the typed read, its failure semantics, and that a
    // disconnect and a launch refusal cost no state snapshot. Beside the seat manager because it drives one.
    await RunPresenceTests.RunAsync();
    // What the server does with the rosters its observer reads: the re-send, the reap rule (only after the run AND any
    // lobby end) and stale reads, over a real listener and a real seat manager with a fake seat process.
    await BrowserServerRouteTests.RunRosterObserverRoutesAsync();
    await BrowserServerRouteTests.RunSessionEnvelopeReadRoutesAsync();
    await BrowserServerRouteTests.RunJoinRoutesAsync();
    await BrowserServerRouteTests.RunSharedLegacyAsync(seat: true);
    await BrowserServerRouteTests.RunSeatInputOwnershipAsync();
    await JoinFactsTests.RunAsync();
    ConnectionHostingDemandTests.Run();
    ConnectionHostingTrackerStateTests.Run();
    // The seat ROSTER's transition bookkeeping — which seat the picker offers, and the statuses it remembers
    // between evaluations. Registered here for the reason this whole verb exists: it sits late in the full
    // sequence, which used to abort above it (see the note above HeadlessAudioMuteTargetsTests), and a focused
    // home for it is worth keeping now that it does not.
    MirrorSeatRosterTests.Run();
    // The suite logs every seat it starts, so say plainly that it finished — an exit code is easy to lose
    // in that scroll, which is the same reason host-guards prints its own line.
    Console.WriteLine("seats: ok");
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- network` runs the HOST NETWORKING family ALONE: which IPv4
// the host advertises, the option list the QR dialog builds from it, the mDNS responder's wire codec and its
// three-way mode decision, the discovery responder over real UDP loopback, the listener's own hardening, and
// the reachability watch that says when nothing has connected. Registered as its own verb for the reason every
// other verb here exists — the full sequence below is long and used to abort before reaching
// these (see the note above HeadlessAudioMuteTargetsTests), so a networking change is verified here rather
// than only through a full run. They are engine-free: loopback sockets and synthetic NIC descriptors, no
// game, no Godot, and nothing that touches port 5353.
if (args is ["host-transport", ..])
{
    await NetworkHardeningTests.RunAsync();
    BrowserSceneDeltaMessageTests.Run();
    SceneDeltaQuarantineTests.Run();
    await BrowserServerRouteTests.RunInboundWebSocketLimitsAsync();
    Console.WriteLine("host transport: ok");
    return;
}

if (args is ["seat-pipe", ..])
{
    await SeatBrowserPipeTests.RunAsync();
    await SeatNamesDeliveryTests.RunAsync();
    return;
}

if (args is ["static-spa", ..])
{
    await BrowserServerRouteTests.AssertStaticFileContainmentAsync();
    await BrowserServerRouteTests.RunHostedPageRoutesAsync();
    await BrowserServerRouteTests.AssertRetiredNativeApkRouteAsync();
    Console.WriteLine("static SPA: ok");
    return;
}

if (args is ["client-pack", ..])
{
    await BrowserServerRouteTests.RunClientPackRoutesAsync();
    return;
}

if (args is ["direct-ip-certificate-child", var certificateRoot])
{
    await DirectIpCertificatesTests.RunChildAsync(certificateRoot);
    return;
}

if (args is ["lan-rtc-host", ..])
{
    await LanRtcHostTests.RunAsync();
    return;
}

if (args is ["lan-rtc-ws", ..])
{
    await LanRtcWebSocketTests.RunAsync();
    return;
}

if (args is ["lan-rtc-fetch", ..])
{
    await LanRtcTunnelTests.RunAsync();
    return;
}

if (args is ["lan-rtc-module", ..])
{
    await LanRtcModuleTests.RunAsync();
    return;
}

if (args is ["lan-rtc-identity", ..])
{
    LanRtcIdentityTests.Run();
    return;
}

if (args is ["direct-ip-certificates", ..])
{
    await DirectIpCertificatesTests.RunAsync();
    return;
}

if (args is ["host-discovery", ..])
{
    await HostDiscoveryResponderTests.RunAsync();
    return;
}

if (args is ["browser-port-udp", ..])
{
    await BrowserPortUdpSocketTests.RunAsync();
    return;
}

if (args is ["qr-host-options", ..])
{
    QrHostOptionsTests.Run();
    WebOriginTests.Run();
    return;
}

if (args is ["network", ..])
{
    AdvertisedHostOverrideTests.Run();
    QrHostOptionsTests.Run();
    QrSelectionModelTests.Run();
    DirectIpSetupFlowTests.Run();
    DirectIpSetupLayoutTests.Run();
    DirectIpPlatformIconsTests.Run();
    SecureOriginTests.Run();
    await DirectIpCertificatesTests.RunAsync();
    await DirectIpHttpsHostServiceTests.RunAsync();
    QrHoverTipCopyTests.Run();
    SecureHeadlessRedirectTests.RunAsync();
    MdnsResponderTests.Run();
    await HostDiscoveryResponderTests.RunAsync();
    await BrowserPortUdpSocketTests.RunAsync();
    await NetworkHardeningTests.RunAsync();
    HostReachabilityWatchTests.Run();
    HostFirewallTests.Run();
    // The TLS listener over a real loopback handshake. Hoisted in here because it is the one suite that drives
    // an accept loop end to end, and the accept loops are where the reachability watch is notified from — and
    // because it is otherwise registered only in the full sequence below, which does not reach it.
    SecureBrowserListenerTests.RunAsync();
    Console.WriteLine("network: ok");
    return;
}

// Dormant host services over real loopback sockets, without WAN or multicast side effects.
if (args is ["idle-host", ..])
{
    Environment.SetEnvironmentVariable("COUCHCOOP_SECURE_ORIGIN", "0");
    Environment.SetEnvironmentVariable("COUCHCOOP_MDNS_RESPONDER", "0");
    var idleRoot = Path.Combine(Path.GetTempPath(), "couchcoop-idle-host-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(idleRoot);
    try
    {
        await IdleHostCostTests.DeferredHostUiKeepsTheListenerButNotTheNetworkAsync(idleRoot);
        await IdleHostCostTests.DeferredSecureOriginContractsAsync(idleRoot);
        await IdleHostCostTests.PendingDiscoveryCannotPublishAfterStopAsync(idleRoot);
        // With nobody served the roster observer does not exist: no listener, no subscription, no timer.
        CouchCoopRosterObserverTests.RosterIsDormantWithoutDemand();
        Console.WriteLine("idle-host: ok");
    }
    finally { Directory.Delete(idleRoot, recursive: true); }
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- zero-client` runs the WHOLE-HOST zero-client contract ALONE:
// the real host services the mod builds at init, composed over counting doubles for every state and scene entry,
// driven through startup, a hosting lobby, an active run with no viewers, a 0-1-0 viewer cycle and a detached seat,
// plus the rogue-subscriber legs that prove it can fail and the runtime tripwire's own contract. Loopback sockets
// only, no engine, no WAN and no multicast. It also runs in the full sequence below.
if (args is [ZeroClientContractTests.Verb, ..])
{
    await ZeroClientContractTests.RunAsync();
    Console.WriteLine("zero-client: ok");
    return;
}

if (args is ["lifecycle", ..])
{
    CouchCoopFeatureCompatibilityTests.Run();
    CouchCoopModHelperTests.Run();
    BrowserLifecycleDiagnosticsTests.Run();
    Console.WriteLine("lifecycle: ok");
    return;
}

// The browser's resource census: the parse, the refusal rules and the registry-to-report path. The SOCKET half
// rides the route sequence (AssertClientVitalsReceiptAsync) — it cannot be lifted into a verb of its own,
// because a bare server's websocket session build hits an ungated off-engine native call and exits 139. Same
// family as the latched segfault documented in CouchCoopCacheRoot, and not caused by anything here.
if (args is ["client-vitals", ..])
{
    ClientVitalsReceiptTests.Run();
    await BrowserServerRouteTests.RunClientVitalsReceiptAsync();
    Console.WriteLine("client vitals: ok");
    return;
}

if (args is ["connections", ..])
{
    ConnectionRegistryTests.Run();
    // Host-side diagnostics: patch health, host-issue severity and deduplication. Registered in a verb for
    // the reason the note above HeadlessAudioMuteTargetsTests gives — it sat behind an abort for six days.
    HostPatchHealthTests.Run();
    // …and the other host-condition row, which is raised from the networking layer but lands in this panel.
    HostReachabilityWatchTests.Run();
    // …and the local question that row can answer on Windows instead of listing two causes it cannot separate.
    HostFirewallTests.Run();
    ConnectionDeviceLabelTests.Run();
    // The browser's own resource census — the one piece of client evidence that survives the web view being
    // killed, because it is pushed while the page is still alive rather than as it dies.
    ClientVitalsReceiptTests.Run();
    await ConnectionReportFormatterTests.Run();
    await ConnectionAttemptLogsTests.Run();
    await ConnectionControlTests.RunAsync();
    await ConnectionControlRouteTests.RunAsync();
    SeatModBuildTests.Run();
    // "A seat that cannot guarantee Steam Cloud save isolation must not keep running": the pure verdict, the
    // test lever, and the player-facing copy. Registered here because its failure IS a connection issue — the
    // lifecycle legs below assert the host's half of the same rule.
    SeatCloudIsolationGuardTests.Run();
    await SeatControlChannelEvidenceTests.RunAsync();
    await HeadlessConnectionLifecycleTests.RunAsync();
    Console.WriteLine("connections: ok");
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- seat-build` runs the "a seat must run the same copy of
// CouchCoop as its host" rules ALONE: which installed copy a loaded path is, which mod-list row a seat is
// seeded to disable, the settings.save rewrite that does it, and the build comparison the seat refuses on.
// Pure — temp directories and strings, no game, no process, no port — so it stands on its own like
// host-guards above, and it is also registered in `connections` (the guard's failure is a connection issue)
// and in the full sequence below.
if (args is ["host-access-policy", ..])
{
    HostBrowserAccessPolicyTests.Run();
    await GameNextFrameDropTests.RunAsync();
    HostBrowserAccessPolicyTests.AssertHookTargets();
    return;
}

if (args is ["seat-build", ..])
{
    SeatModBuildTests.Run();
    // The other half of "which copy of the mod is this": the shipped manifest's own id, version shape and
    // affects_gameplay flag. It is registered in the full sequence only just BELOW the suite that can take
    // the process down on some machines, so this verb is the reachable way to check it — and both of the
    // scripts that stamp a version into a published copy of the manifest are held to it.
    ModManifestGameplayRelevanceTests.Run();
    Console.WriteLine("seat build: ok");
    return;
}

// Host-only couch play preferences: safe defaults, persisted choices, and change notifications.
if (args is ["couch-play-mode", ..])
{
    CouchPlayModeTests.Run();
    Console.WriteLine("couch play mode: ok (7 tests)");
    return;
}

if (args is ["couch-storage", ..])
{
    CouchCoopStorageTests.Run();
    CouchCoopModStorageTests.Run();
    SessionWebTransportStoreTests.Run();
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- seat-mods` runs HOST-CHOSEN seat mod selection ALONE: which
// mods a host may switch off for its seats (never a gameplay mod, never a library a gameplay mod needs), the
// cascade and what re-enabling brings back, the inventory from the host's mod_list and discovered manifests
// (failing safe on anything unreadable), the explicit-choice store, and the settings.save rewrite that lands the
// result in both of a seat's profiles beside the couchcoop copy pin. Pure — strings and temp directories, no
// game, no engine — so it stands alone like `seat-build` above, and it also runs in the full sequence below. Its
// own verb because the full sequence is long, and this is the focused way to verify a change to what a seat is
// launched with; it runs `seat-build` too, because the copy pin and the host's choices share one rewrite.
if (args is ["seat-mods", ..])
{
    SeatModSelectionTests.Run();
    GameSeatLoadedModsTests.Run();
    SeatModBuildTests.Run();
    Console.WriteLine("seat mods: ok");
    return;
}

if (args is ["seat-mod-source", ..])
{
    GameSeatLoadedModsTests.Run();
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- lanes` runs the LOADER's lane selection ALONE: which
// `lanes/<floor version>/` directory one Workshop payload picks for the running game, and when it refuses to
// pick at all. Pure — temp directories, fabricated release_info.json files, no game and no Steam — because the
// decision is made before any lane assembly is loaded. Registered as its own verb so it runs without the full
// sequence below. See LoaderLaneSelectionTests.
// The `[couchcoop]` log prefix has one owner (CouchCoopLog.Format) and one file allowed to spell it out.
// `dotnet run --project tests/CouchCoop.Mod.Tests -- log-prefix` runs that check ALONE: pure string work and a
// source walk, no Godot types, no IO beyond reading src/. It also runs at the top of the normal sequence below
// — a check that only ran after HeadlessAudioMuteTargetsTests would have gone unrun for the six days the
// sequence aborted there.
if (args is [CouchCoopLogPrefixTests.Verb, ..])
{
    CouchCoopLogPrefixTests.Run();
    Console.WriteLine("log prefix: ok");
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- embedded-boundary` checks the built CouchCoop.Spirectl
// assembly ALONE: reflection over the loaded assembly, no Godot engine and no live game. It also runs in the
// normal sequence below.
if (args is [SpirectlEmbeddedAssemblyBoundaryTests.Verb, ..])
{
    SpirectlEmbeddedAssemblyBoundaryTests.Run();
    Console.WriteLine("embedded-boundary: ok");
    return;
}

// The shared host library's own suites.
if (args is ["host-library", ..])
{
    HostLibraryTests.Run();
    LanAddressesTests.Run();
    QrJoinLinkTests.Run();
    MdnsResponderTests.Run();
    return;
}

if (args is ["lanes", ..])
{
    LoaderLaneSelectionTests.Run();
    Console.WriteLine("lanes: ok");
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- host-ui` runs the pure host-UI decisions ALONE. Same
// rationale as `host-guards` above — no IO, no Harmony, no Godot engine, no live game — and the same
// arrangement: they also run in the normal sequence below. This is the FAST way to verify a host-UI change —
// and it was the only way while a full run aborted partway through (see the note above
// HeadlessAudioMuteTargetsTests).
if (args is ["host-ui", ..])
{
    CouchCoopGameHotkeysTests.Run();
    CouchCoopHostPanelSetupTests.Run();
    HostOnlyInputGuardTests.Run();
    QrHostOptionsTests.Run();
    QrSelectionModelTests.Run();
    DirectIpSetupFlowTests.Run();
    DirectIpSetupLayoutTests.Run();
    DirectIpPlatformIconsTests.Run();
    SecureOriginTests.Run();
    QrHoverTipCopyTests.Run();
    CouchCoopQrLayoutContractTests.Run();
    CouchCoopButtonActivationTests.Run();
    CouchCoopModalFocusTests.Run();
    CouchCoopModalFocusChainTests.Run();
    // The copy affordance under the QR: the generated glyph (which has no other gate but a screenshot)
    // and the row arithmetic that keeps it beside the address instead of on top of it.
    CouchCoopQrCopyAffordanceTests.Run();
    // The two gates that decide where a QR entry point may appear — the lobby button's, and the pause menu
    // row's. Pure predicates over a state snapshot, and deliberately run TOGETHER: the pause-menu suite
    // asserts the two never answer yes at once, which is only meaningful beside the lobby one.
    CouchCoopLobbyHostGateTests.Run();
    CouchCoopPauseMenuGateTests.Run();
    CouchPlayDiscoveryDemandTests.Run();
    // …and what that demand turns on and off: the announcements of this PC.
    await HostAnnouncerTests.RunAsync();
    // …and the rows for the devices that heard them and could not connect.
    await HostTroubleTests.RunAsync();
    // What those gates decide on and when it is read: the typed facts front, the assignment record, and the cache
    // that makes the panel's heartbeat tick reuse the last read instead of asking the game again.
    CouchCoopGameFactsTests.Run();
    // Who is in the lobby or the run: the roster facts, their parity with the retired snapshot read, the front's
    // threading, the observer that reads them once per burst of signals, and the server-side reaction (re-send once
    // per change, reap only after the run and lobby end). All pure: fakes stand where the game and its signals would.
    RosterFactsTests.Run();
    CouchCoopRosterObserverTests.Run();
    // The roster and the lobby cap one `session` envelope is built from, read in one hop.
    HostBrowserAccessPolicyTests.Run();
    SessionFactsTests.Run();
    // The session envelope's classifier over that roster, held to the retired classifier over the snapshot.
    BrowserAssignmentClassifierTests.Run();
    // The QR dialog's seat-mod card: every decision it draws (which mods, locked / held-off / cascade, what a
    // press writes), plus the geometry that makes it the connection card's mirror. Both pure — the card itself
    // is a Godot node this runner cannot construct. The layout half is also in the full contract suite below.
    SeatModPanelModelTests.Run();
    CouchPlayPanelModelTests.Run();
    CouchPlayPanelLayoutContractTests.Run();
    AppConnectionRowTests.Run();
    HostDialogStateTests.Run();
    HostDialogCommandsTests.Run();
    HostDialogSourceTests.Run();
    HostTransportAlertTests.Run();
    Console.WriteLine("host ui: ok");
    return;
}

if (args is ["stream-creature", ..])
{
    StreamCreaturePlacementTests.Run();
    return;
}

if (args is ["stream-combat-background", ..])
{
    StreamCombatBackgroundTests.Run();
    return;
}

if (args is ["stream-energy", ..])
{
    StreamEnergyPlacementTests.Run();
    return;
}

if (args is ["stream-card-reward", ..])
{
    StreamCardRewardPlacementTests.Run();
    return;
}

if (args is ["host-render-scene-demand", ..])
{
    await BrowserServerRouteTests.RunHostRenderSceneDemandAsync();
    return;
}

if (args is ["renderer-swap", ..])
{
    RenderStreamSwapTests.Run();
    await BrowserServerRouteTests.RunHostRenderSceneDemandAsync();
    await BrowserServerRouteTests.RunPresentationFencesAsync();
    await BrowserServerRouteTests.RunPresentationTeardownAsync();
    await BrowserServerRouteTests.RunSharedPresentationCancellationAsync();
    await BrowserServerRouteTests.RunOverlappingInputReloadAsync();
    await BrowserServerRouteTests.RunLoaderInputReloadAsync();
    await BrowserServerRouteTests.RunGameplayActionFencesAsync();
    HeadlessViewportTests.Run();
    StreamDesignPlacementTests.Run();
    StreamMapDrawingToolsTests.Run();
    StreamHandPlacementTests.Run();
    StreamCardRewardPlacementTests.Run();
    StreamCreaturePlacementTests.Run();
    StreamEnergyPlacementTests.Run();
    StreamCombatBackgroundTests.Run();
    return;
}

if (args is ["gameplay-action-dto", ..])
{
    BrowserServerRouteTests.RunGameplayActionDtos();
    return;
}

if (args is [SeatStopEventTests.Verb, ..])
{
    SeatStopEventTests.Run();
    return;
}

if (args is ["capture-quit", ..])
{
    RenderStreamCaptureQuitTests.Run();
    HeadlessTermSignalTests.Run();
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- decor-freeze` runs the decorative-freeze policy ALONE: which
// mechanism each frozen animator type gets, and the ONE type that must never be in the table at all (the star
// counter — freezing it strands the browser's star count at its pre-gain value). Pure metadata reflection over the
// installed STS2 assemblies — no Harmony install, no Godot engine, no live game — so it stands alone like
// host-guards above. Registered here because it sits late in the full sequence, which used to abort above it
// (see the note above HeadlessAudioMuteTargetsTests) and report this suite as neither passed nor failed.
if (args is ["decor-freeze", ..])
{
    HeadlessDecorativeFreezeTests.Run();
    Console.WriteLine("decor freeze: ok");
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- localization` runs the catalog suite ALONE, and it is
// registered here rather than only in the normal sequence for a concrete reason: the sequence below does not
// reach it on some machines, and while it was unreachable nine catalogs shipped with TRANSLATED placeholder
// tokens ({nombre}, {名前}) that never resolve. Two changes then added keys that went unchecked.
// Catalog parity is cheap to check and catches errors in languages contributors may not read.
if (args is ["localization", ..])
{
    CouchCoopLocalizationTests.Run();
    // The activity ring's copy belongs with the catalogs and, like them, the full sequence cannot reach it —
    // it is registered below at a point the SIGSEGV above never gets to, so every assertion in it has been
    // unrunnable on this machine. Same shape as the catalog suite (pure, literal player-facing sentences,
    // no Godot), so it runs here too.
    Console.WriteLine("localization: ok");
    return;
}

if (args is ["stream-textures", ..])
{
    StreamTextureLaunchTests.Run();
    return;
}

if (args is ["phone-texture-prepare-test-child", var childMode, var childPath])
{
    await PhoneTexturePrepareTests.RunFakeChildAsync(childMode, childPath);
    return;
}

if (args is ["phone-texture-prepare", ..])
{
    await PhoneTexturePrepareTests.RunAsync();
    return;
}

if (args is ["phone-texture-button", ..])
{
    PhoneTextureButtonModelTests.Run();
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- cache` runs the branch-scoped cache ALONE, all three parts
// of it: the stamp comparison that decides whether cached bytes are still trustworthy (plus the purge and the
// two-directory cap), the `assetCacheToken` the same identity composes for the CLIENT caches, and the one
// user-dir link that shares the host's warm cache with a headless seat. Filesystem against temp roots — no game,
// no Steam, no Godot, and the identity ladder itself lives in spirectl — which puts it in the same standing as
// host-guards above, and makes it the focused way to verify a change here — it was the only way while the
// full sequence aborted before getting this far (see the note above HeadlessAudioMuteTargetsTests).
if (args is ["cache", ..])
{
    // The envelope leg resolves the machine's default cache root, so point it somewhere disposable first — for
    // the same reason the full sequence does below, and with the same consequence if it is forgotten.
    Environment.SetEnvironmentVariable(
        "COUCHCOOP_CACHE_ROOT",
        Path.Combine(Path.GetTempPath(), "couchcoop-cache-verb-" + Guid.NewGuid().ToString("N")));
    CacheRootPurgeTests.Run();
    AssetCacheTokenEnvelopeTests.Run();
    HeadlessUserDirSeederTests.Run();
    // The host's OWN profile, copied aside before the first seat of a session is spawned — the last line of
    // defence behind SeatCloudSaveIsolationPatch, and the only one that still works when a seat never loads our
    // code at all. It shares the seeder's walk rules and must land OUTSIDE the seeder's seed dirs, so a change
    // to either is a reason to run both; registered here for the same reason the seeder is.
    HostProfileBackupTests.Run();
    // The seeder's other job: pinning which copy of CouchCoop the seeded profile may load. Registered here as
    // well as under `seat-build`, because a change to the seed walk is the way to break it by accident.
    SeatModBuildTests.Run();
    // The other three caches' own contracts. All of them are registered far enough down the full sequence to be
    // unreachable there, so a change to where any of them writes is only verifiable from here.
    AstcTranscodeCacheTests.Run();
    await ManagedCacheQuotaTests.RunAsync();
    await GeoclipStoreTests.RunAsync();
    await AtomicFileTests.RunAsync();
    Console.WriteLine("cache: ok");
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- atomic-file` runs the shared write-temp-then-move helper's
// contract ALONE: round-trip, overwrite, publish-if-absent, and no staging file left after success or failure.
if (args is ["atomic-file", ..])
{
    await AtomicFileTests.RunAsync();
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- atlas` runs the atlas-manifest contract ALONE: how a
// res://images/atlases/ directory listing becomes the loadable page paths a client may ask for, and what the
// session envelope does with the result (including omitting the field when this host never enumerated). Pure
// strings and one envelope build — no engine, no directory, no port — which puts it in the same standing as
// host-guards above. It also runs in the normal sequence below, up with the other engine-free suites.
if (args is ["atlas", ..])
{
    // The envelope leg builds a real session envelope, whose assetCacheToken resolves the machine's default cache
    // root — which without this lands in Godot.ProjectSettings.GlobalizePath and SIGSEGVs a process with no engine
    // (see the long note above the same assignment in the full sequence). Same first line as the `cache` verb, and
    // with the same consequence if it is dropped: an instant exit 139 with not one line of output.
    Environment.SetEnvironmentVariable(
        "COUCHCOOP_CACHE_ROOT",
        Path.Combine(Path.GetTempPath(), "couchcoop-atlas-verb-" + Guid.NewGuid().ToString("N")));
    AtlasManifestEnvelopeTests.Run();
    Console.WriteLine("atlas: ok");
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- seat-timeout` runs the seat READINESS deadline alone: the
// clamp band behind COUCHCOOP_SEAT_READY_TIMEOUT_SECONDS, its relationship to the browser's own join ceiling,
// the one "still loading" progress line, and the early-exit path that must keep failing fast regardless. Same
// standing as host-guards above — pure, no IO, no game executable, nothing to race — and it also runs in the
// normal sequence below. Its two waiting cases take ~2s each against deliberately shortened deadlines.
if (args is ["seat-timeout", ..])
{
    await SeatReadyTimeoutTests.RunAsync();
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- static-bg` runs the whole STATIC BACKGROUND family ALONE:
// the /bg/ image producer, the event and room families, the tracker's mounted-layer probe, warm-at-publish, the
// host-authority probe (scheduler fold + follow-up, frame normalization, the gated seat viewer's warm gate and
// screen-event subscription over real sockets), and walk-skip unanimity. Like `host-guards` and `beta-targets`,
// this group is required. Its suites are registered late in the normal sequence, which
// used to abort before reaching them (see the note above HeadlessAudioMuteTargetsTests). This verb
// is what makes a static-background change cheap to verify on its own.
if (args is ["static-bg", ..])
{
    SeatStillSourceTests.Run();
    SeatStillNodeTests.Run();
    await StaticBackgroundProviderTests.RunAsync();
    await StaticBackgroundEventsTests.RunAsync();
    StaticBackgroundLayerProbeTests.Run();
    StaticBackgroundWarmPublishTests.Run();
    StaticBackgroundHostProbeTests.Run();
    StaticBackgroundRenderMetricsTests.Run();
    WalkSkipUnanimityTests.Run();
    // …and the ROUTE half over a real listener (grammar, digest/frame currency, X-Cache, the codec headers).
    // It lives inside BrowserServerRouteTests' big sequence, which reaches it only after ~40 other route
    // assertions, so it is hoisted out to here as well.
    await BrowserServerRouteTests.RunStaticBackgroundRoutesAsync();
    Console.WriteLine("static bg: ok");
    return;
}

// `dotnet run --project tests/CouchCoop.Mod.Tests -- beta-targets` runs ONLY the Harmony patch-TARGET guards:
// every game member this mod patches or reflects over, resolved against the STS2 assemblies this build was
// compiled with. That is the whole per-GAME-BUILD question, which makes it the one-liner to run after a game
// update or when adding an API lane — point Sts2AssembliesDir at the new build, build, run this. The legs are
// pure metadata reflection (no Harmony install, no live game, no IO), so like host-guards above they are safe
// alone, and this verb answers the per-build question in one short run rather than through the whole sequence
// (which used to abort before most of it — see the note above HeadlessAudioMuteTargetsTests).
//
// Every leg is run even when an earlier one fails, and each is named on its own line: a game update typically
// breaks several members at once, and stopping at the first would hide the rest behind another build+run cycle.

if (args is ["beta-targets", ..])
{
    var failures = new List<string>();
    void Leg(string name, Action body)
        => LegWithResult(name, () =>
        {
            body();
            return "ok";
        });

    void LegWithResult(string name, Func<string> body)
    {
        try
        {
            Console.WriteLine($"  {name}: {body()}");
        }
        catch (Exception exception)
        {
            failures.Add(name);
            // The WHOLE chain, not just the outer message. These legs fail through a static constructor more
            // often than not, and "The type initializer for 'X' threw an exception" names nothing you can act
            // on — the member that actually moved is in the inner exception. Printing only the outer message
            // cost a bisect once; it should never cost a second one.
            var detail = new List<string>();
            for (var current = exception; current is not null; current = current.InnerException)
            {
                detail.Add($"{current.GetType().Name}: {current.Message}");
            }

            Console.WriteLine($"  {name}: FAILED -- {string.Join(" <- ", detail)}");
        }
    }

    // networking/hosting seams, the headless FMOD forwards, the clean-exit popup suppression, and the two
    // lobby-screen mount points — in the same order the full sequence takes them.
    Leg(nameof(RenderStreamHoverTipOwnerTests), RenderStreamHoverTipOwnerTests.Run);
    Leg(nameof(NetTransportPatchTargetsTests), NetTransportPatchTargetsTests.Run);
    Leg("CouchCoopGameHotkeysTests.HotkeyShape", CouchCoopGameHotkeysTests.TargetsResolve);
    LegWithResult("ModStorageAdapter", () => CouchCoopModStorage.Shared.IsAvailable
        ? "ok" : "skipped (type absent on this build)");
    LegWithResult("ModStorageExportAdapter", () =>
    {
        var storage = CouchCoopModStorage.Shared;
        if (!storage.IsAvailable) return "skipped (type absent on this build)";
        if (!storage.HasExportBindings)
            throw new MissingMethodException("ModStorage.WriteBytes(string, byte[]) or ModStorage.ShowFolder()");
        return "ok";
    });
    LegWithResult("ModHelperAdapter", () => CouchCoopModHelper.Shared.CanGetGameVersion
        ? "ok" : "skipped (public static string ModHelper.GetGameVersion() absent on this build)");
    Leg("HostTransportCapacityTests.HostCallTargets", HostTransportCapacityTests.HostCallTargetsResolve);
    Leg("SavedRunLoadLobbyIdentityTests.PeerCleanupRoutes", SavedRunLoadLobbyIdentityTests.PeerCleanupRoutes);
    Leg(nameof(HeadlessAudioMuteTargetsTests), HeadlessAudioMuteTargetsTests.Run);
    Leg(nameof(HeadlessAssetLoadingActivityTests), HeadlessAssetLoadingActivityTests.TargetsResolve);
    Leg(nameof(HeadlessViewportTests), HeadlessViewportTests.TargetsResolve);
    Leg(nameof(StreamStaticParticlesTests), StreamStaticParticlesTests.StartTargetsResolveWithoutTheEngine);
    Leg(nameof(StreamDecorFreezeTests), StreamDecorFreezeTests.TargetsResolve);
    Leg(nameof(StreamDesignPlacementTests), StreamDesignPlacementTests.TargetsResolve);
    Leg(nameof(StreamMapDrawingToolsTests), StreamMapDrawingToolsTests.TargetsResolve);
    Leg(nameof(StreamHandPlacementTests), StreamHandPlacementTests.TargetsResolve);
    Leg(nameof(StreamCardRewardPlacementTests), StreamCardRewardPlacementTests.TargetsResolve);
    Leg(nameof(StreamCreaturePlacementTests), StreamCreaturePlacementTests.TargetsResolve);
    Leg(nameof(StreamEnergyPlacementTests), StreamEnergyPlacementTests.TargetsResolve);
    Leg(nameof(StreamCombatBackgroundTests), StreamCombatBackgroundTests.TargetsResolve);
    Leg(nameof(HostMusicStateTests), HostMusicStateTests.TargetsResolve);
    Leg(nameof(SeatAudioFeedTests), SeatAudioFeedTests.TargetsResolve);
    Leg(nameof(HostAudioReportTests), HostAudioReportTests.TargetsResolve);
    // The seat's Steam-Cloud write paths. Same standing as the FMOD forwards above, and the same consequence if
    // a member moves and nobody notices — except that here the damage lands in the player's own save storage.
    Leg(nameof(SeatCloudSaveIsolationTargetsTests), SeatCloudSaveIsolationTargetsTests.Run);
    // The seat's Steam Input route. A miss here degrades rather than refuses, so without this leg a renamed or
    // reshaped target would surface only as a host pad driving every seat again after a game update.
    Leg(nameof(SeatSteamControllerIsolationTargetsTests), SeatSteamControllerIsolationTargetsTests.Run);
    Leg(nameof(HeadlessDisconnectExitTests), () => HeadlessDisconnectExitTests.RunAsync().GetAwaiter().GetResult());
    Leg("HostSeatExitTests.HostQuitTarget", HostSeatExitTests.PatchTargetResolves);
    Leg("IdleHostCostTests.MountTargets", IdleHostCostTests.MountTargetsResolve);
    // …and the pause menu's mount point, which is the mid-run QR row's only seam.
    Leg("IdleHostCostTests.PauseMenuMountTargets", IdleHostCostTests.PauseMenuMountTargetsResolve);
    // …and the five methods that assign a lobby to a lobby screen: the wake for a lobby assignment, and the only
    // typed way to learn whether the saved-run lobby is a host lobby.
    Leg("CouchCoopGameFactsTests.AssignmentTargets", CouchCoopGameFactsTests.TargetsResolve);
    // …and the start-run lobby's player cap, read by name on the supported lanes.
    Leg("LobbyCapReadTests.LobbyCapMember", LobbyCapReadTests.LobbyCapMemberResolves);
    // …and the seven methods the roster observer is told by: the join and leave callbacks of both lobby screens, both
    // lobby constructors (which also name the host's net service) and the run's clean-up.
    Leg("CouchCoopRosterObserverTests.RosterSignalTargets", CouchCoopRosterObserverTests.TargetsResolve);
    Leg("HostBrowserAccessPolicyTests.HookTargets", HostBrowserAccessPolicyTests.AssertHookTargets);

    Console.WriteLine(failures.Count == 0
        ? "beta-targets: every patch target resolves"
        : $"beta-targets: {failures.Count} leg(s) FAILED: {string.Join(", ", failures)}");
    Environment.Exit(failures.Count == 0 ? 0 : 1);
}

// Point the asset binary cache at a throwaway temp root BEFORE any browser-server / host-UI test constructs a
// SpirectlAssetBinaryCache. Without this, the cache's DefaultRoot() falls through to TryResolveGameDataDir() ->
// Godot.ProjectSettings.GlobalizePath("user://..."), whose static cctor calls native GodotSharp
// (godotsharp_string_name_new_from_string). GodotSharp is LINKED here (via the spirectl bridge) but NO Godot
// engine is running, so that native call segfaults — an uncatchable SIGSEGV the DefaultRoot() try/catch can't
// intercept (it only guards a MANAGED assembly-load failure). Setting COUCHCOOP_CACHE_ROOT makes DefaultRoot()
// return early, so the whole Exe suite runs to completion instead of dying in AssertHostUiServicesAsync.
Environment.SetEnvironmentVariable(
    "COUCHCOOP_CACHE_ROOT",
    Path.Combine(Path.GetTempPath(), "couchcoop-mod-tests-" + Guid.NewGuid().ToString("N")));

// The full run calls every suite below through RunGroup / RunGroupAsync. A suite that throws is reported on stderr
// with its whole exception and named in the summary at the end, and the run carries on to the next suite instead
// of stopping there, so one broken suite no longer hides every suite after it. The process then exits 1. What this
// cannot catch is a native crash (the segfaults described below): that still ends the process where it happens.
var failedGroups = new List<string>();

void RunGroup(Action body, [CallerArgumentExpression(nameof(body))] string name = "")
{
    try
    {
        body();
    }
    catch (Exception exception)
    {
        ReportGroupFailure(name, exception);
    }
}

async Task RunGroupAsync(Func<Task> body, [CallerArgumentExpression(nameof(body))] string name = "")
{
    try
    {
        await body();
    }
    catch (Exception exception)
    {
        ReportGroupFailure(name, exception);
    }
}

void ReportGroupFailure(string name, Exception exception)
{
    failedGroups.Add(name);
    Console.Error.WriteLine($"mod-tests: {name} FAILED, continuing with the next suite");
    Console.Error.WriteLine(exception);
}

await RunGroupAsync(RenderStreamWarmupTests.RunAsync);
RunGroup(RenderStreamWarmupInventoryTests.Run);
RunGroup(HotReloadInteropTests.Run);
RunGroup(CouchCoopFeatureCompatibilityTests.Run);
RunGroup(CouchCoopModHelperTests.Run);
RunGroup(SpirectlEmbeddedAssemblyBoundaryTests.Run);
// The one-owner guard for the `[couchcoop]` log prefix. FIRST among the pure suites on purpose: it is
// the check most likely to be defeated by where it sits — everything from HeadlessAudioMuteTargetsTests down
// was unreachable for six days. Also reachable alone as `-- log-prefix`.
RunGroup(CouchCoopLogPrefixTests.Run);
// A headless seat strips controller bindings from its own InputMap before the game can consume input. This suite
// uses types and ordinary collections only: constructing Godot objects in this runner can segfault.
RunGroup(HeadlessJoypadInputMapIsolationTests.Run);
// The root-window embedding guard's repair planner and breaker: generic over the window handle, so no Godot
// object is ever constructed. Also reachable alone as `-- root-window`.
RunGroup(RootWindowEmbeddingGuardTests.Run);
// The GDScript source generated for the no-op FMOD singleton stub — pure strings, no Godot types, and placed
// this high for the usual reason: everything from HeadlessAudioMuteTargetsTests down was unreachable while
// that stretch aborted. Also reachable alone as `-- fmod-stub`.
RunGroup(FmodSingletonStubTests.Run);
RunGroup(HostAudioMarshallingTests.Run);
RunGroup(AudioHostServiceTests.DiagnosticCountersFollowTheBuild);
await RunGroupAsync(ReleaseDevPathsTests.RunAsync);
// Host patch health: a registry with a fake clock and a recorder, no Godot types — up here with the other
// pure suites, and also reachable alone as `-- connections`.
RunGroup(HostPatchHealthTests.Run);
// Also reachable alone as `-- cache`, and placed up here for the same reason as the host-UI legs below: pure
// filesystem, no Godot types, and everything from HeadlessAudioMuteTargetsTests down was unreachable while
// that stretch aborted.
RunGroup(CacheRootPurgeTests.Run);
await RunGroupAsync(PhoneTexturePrepareTests.RunAsync);
RunGroup(CouchCoopGameHotkeysTests.Run);
RunGroup(CouchCoopGameHotkeysTests.TargetsResolve);
RunGroup(CouchCoopHostPanelSetupTests.Run);
// Steam Deck: the shared gate that decides whether a gui_input event activates a CouchCoop button, which now
// answers to the controller's select action as well as to the mouse. Placed up here deliberately — it is pure
// C# with no Godot types at all, and everything from HeadlessAudioMuteTargetsTests below was unreachable
// while that stretch aborted (see the next comment). Also reachable alone as `-- host-ui`.
RunGroup(CouchCoopButtonActivationTests.Run);
// Steam Deck follow-up: WHERE a modal parks focus, which is what decides whether that gate can ever pass on
// a dialog the player did not open with a mouse. Pure C# for the same reason, and in the same verb.
RunGroup(CouchCoopModalFocusTests.Run);
// ...and WHICH controls a d-pad can walk to inside that modal: the closed chain that makes the QR dialog's
// host-select rows reachable without letting focus escape onto the lobby behind the scrim.
RunGroup(CouchCoopModalFocusChainTests.Run);
RunGroup(HostOnlyInputGuardTests.Run);
// The QR dialog's seat-mod card: what it lists and what a press writes. Pure C# over plain records, so it sits
// up here with the other host-UI decisions. Also reachable alone as `-- host-ui`.
RunGroup(SeatModPanelModelTests.Run);
RunGroup(PhoneTextureButtonModelTests.Run);
RunGroup(CouchPlayPanelModelTests.Run);
RunGroup(CouchPlayPanelLayoutContractTests.Run);
RunGroup(AppConnectionRowTests.Run);
RunGroup(HostDialogStateTests.Run);
RunGroup(HostDialogCommandsTests.Run);
RunGroup(HostDialogSourceTests.Run);
// …and the seat rule that protects the player's SAVES rather than their session: the verdict a failed cloud
// isolation becomes, its test lever and its copy. Pure strings, so it sits up here with the rest, above the
// suite that can take this process down. Also reachable alone as `-- connections`.
RunGroup(SeatCloudIsolationGuardTests.Run);
// Beta round: a seat must load the SAME copy of CouchCoop as its host, and say so loudly when it did not.
// Up here with the other pure suites for the same reason — everything from HeadlessAudioMuteTargetsTests
// below was unreachable while that stretch aborted. Also reachable alone as `-- seat-build`.
RunGroup(SeatModBuildTests.Run);
// Host-chosen seat mod selection: the rule, the inventory, the store and the rewrite that shares the copy pin's
// parser. Pure strings and temp directories, so it sits up here with the rest. Also reachable alone as
// `-- seat-mods`.
RunGroup(SeatModSelectionTests.Run);
RunGroup(GameSeatLoadedModsTests.Run);
// The host-only mode preference, including safe defaults and persistence notifications.
RunGroup(CouchPlayModeTests.Run);
RunGroup(CouchCoopStorageTests.Run);
RunGroup(CouchCoopModStorageTests.Run);
RunGroup(SessionWebTransportStoreTests.Run);
// Workshop single-payload round: which implementation lane the loader picks for the running game build, and
// when it refuses. Pure temp directories, no game — up here with the other pure suites, and also reachable
// alone as `-- lanes`.
RunGroup(LoaderLaneSelectionTests.Run);
// Beta round: which atlas pages this build ships, and how the session envelope carries them — the answer that
// stops a client asking a repacked build for a page it no longer has. Pure strings plus one envelope build, so
// it belongs up here with the rest, and it is also reachable alone as `-- atlas`.
RunGroup(AtlasManifestEnvelopeTests.Run);
RunGroup(StreamPreloadTests.Run);

// Pure suites (no IO) run first so they execute regardless of the network-suite flakiness.
//
// THE RULE THIS SEQUENCE LIVES BY, and the one that cost six days when it was not written down: a test may
// REFLECT over a game type all it likes, but it must not CONSTRUCT one. Reflection reads metadata and is safe
// with no engine — that is all the next three suites do. Construction runs game code, and game code reaches
// GodotSharp entry points that a running engine fills in at startup and that are null in a bare test process:
// the call lands on address 0 and the process dies (exit 139, `segfault at 0 ip 0000000000000000`). It is an
// uncatchable SIGSEGV with no managed stack, and it takes every suite below it down with it. This is the same
// hazard as the COUCHCOOP_CACHE_ROOT note above, reached by a different road.
//
// It was long believed to be THIS suite that died, because a suite's report line is only printed once it has
// PASSED, so a crash anywhere in the silent stretch that starts here looks like it happened at the top of it.
// The real callers were SavedRunEnetHostShapeTests and SavedRunLoadLobbyIdentityTests, thirteen lines down.
// Before believing any attribution in this file, including this one, dump the crashing process:
// `DOTNET_DbgEnableMiniDump=1 DOTNET_DbgMiniDumpType=4 DOTNET_DbgMiniDumpName=/tmp/dump.%d` on the run, then
// `dotnet-dump analyze /tmp/dump.<pid> -c clrstack`. It names the real frame in seconds.
RunGroup(HeadlessAudioMuteTargetsTests.Run);
// The seat's Steam-Cloud write paths, reflected over the same way. Also reachable as `-- beta-targets`, which
// stays the fast way to ask the per-game-build question on its own.
RunGroup(SeatCloudSaveIsolationTargetsTests.Run);
// The seat's Steam Input route (the other half of the joypad strip above), reflected over the same way. Also
// reachable as `-- beta-targets` and `-- headless-input`.
RunGroup(SeatSteamControllerIsolationTargetsTests.Run);
// networking/hosting: every game member the host-transport / CLI-override / host-netId / save-compat patches
// bind to must still resolve, including the two private NetHostGameService seams the composite host rewrites.
RunGroup(NetTransportPatchTargetsTests.Run);
// The env-gated CommandLineHelper override table — EMPTY on a host (so it hosts normally, Steam included),
// fastmp=join + clientId on a headless couch seat launched with no CLI args at all.
RunGroup(CommandLineOverrideTests.Run);
// The render-capture extension path (a malformed one is refused unloaded) and the streaming seat role that loads
// it: unflagged installs both headless savers as before and loads nothing; flagged skips both and needs the capture.
// Also reachable alone as `-- streaming-seat`.
RunGroup(RenderCaptureExtensionLoaderTests.Run);
RunGroup(StreamingSeatRoleTests.Run);
RunGroup(RenderCaptureAvailabilityTests.Run);
RunGroup(StreamTextureLaunchTests.Run);
await RunGroupAsync(RenderStreamPairingTests.RunAsync);
await RunGroupAsync(BrowserServerRouteTests.RunRenderKeepAliveAsync);
await RunGroupAsync(() => BrowserServerRouteTests.RunSessionRoutesAsync(null));
await RunGroupAsync(BrowserServerRouteTests.RunSessionPlayersAsync);
RunGroup(SessionShapeTests.Run);
await RunGroupAsync(BrowserServerRouteTests.RunSessionLeaveAsync);
RunGroup(HandTargetEnvelopeTests.Run);
RunGroup(HandTargetReporterTests.Run);
await RunGroupAsync(BrowserServerRouteTests.RunRenderStreamDescriptorRoutesAsync);
// The composite Steam+ENet host — its shape (a missed override silently makes a message type Steam-only)
// and its peer routing (unknown ids must reach ENet, never Steam, which throws on an unknown peer).
RunGroup(DualNetHostShapeTests.Run);
RunGroup(SavedRunEnetHostShapeTests.Run);
RunGroup(SavedRunLoadLobbyIdentityTests.Run);
RunGroup(HostPeerRoutingTests.Run);
// Host capacity: our StartSteamHost prefix REPLACES the method, so it has to be the last prefix or it cuts
// a multiplayer limit mod's cap raise out of the host start — pinned against Harmony's own patch comparer, since
// the StartSteamHost path needs a real Steam session and is not reachable from automated QA.
RunGroup(HostTransportCapacityTests.Run);
// couchcoop.json must keep affects_gameplay=false or JoinFlow's mod-list comparison locks out every
// vanilla Steam friend — silently, since nothing else in the build would fail.
RunGroup(ModManifestGameplayRelevanceTests.Run);
// Energy orb: the decorative freeze must use the tween-safe mechanism per node type (see the file header).
RunGroup(HeadlessDecorativeFreezeTests.Run);
RunGroup(HeadlessSuspenderEnableTests.Run);
// Phantom potion: the particle freeze must exempt the self-freeing potion-flash VFX (see the file header).
RunGroup(HeadlessParticleFreezeExemptionTests.Run);
// Idle wire: the spine freeze re-asserts on every scan — its dedup set is a reporting set, never the gate
// (a node whose ProcessMode came back used to be skipped forever; see the file header).
RunGroup(HeadlessSpineFreezeTests.Run);
RunGroup(StreamSpineStillsTests.Run);
RunGroup(StreamDecorFreezeTests.Run);
RunGroup(StreamIntentAnnouncerTests.Run);
RunGroup(StreamTweenAnnouncerTests.Run);
await RunGroupAsync(BrowserServerRouteTests.RunStreamClientDecorAsync);
RunGroup(StreamStaticParticlesTests.Run);
await RunGroupAsync(BrowserServerRouteTests.RunStreamStaticParticlesAsync);
await RunGroupAsync(HeadlessAssetLoadingActivityTests.RunAsync);
// Geoclip round: all three freeze walks skip an OFF-SCREEN EXTRACTION subtree (they DFS from SceneTree.Root, so
// they otherwise freeze the detached rig a bake is posing and it returns one pose repeated) — and skip nothing
// else, so a non-marked SubViewport's spine children stay frozen.
RunGroup(HeadlessExtractionExemptionTests.Run);
// Leaking VFX: the five self-free-on-`finished` VFX stay frozen and get a synthesized END-OF-BURST at their
// burst's natural end — the `finished` they await AND the `Emitting` clear that stops the mirror drawing an ended
// burst — plus a cap on the ceremonial beast's unbounded death await (see the file header).
RunGroup(HeadlessParticleFinishNudgeTests.Run);
// Headless clean-exit on a permanent host disconnect — Harmony target resolution (incl. the NErrorPopup.Create
// overload discrimination) + the exit sequence's arm-backstop-first / one-shot contract.
await RunGroupAsync(HeadlessDisconnectExitTests.RunAsync);
await RunGroupAsync(HostSeatExitTests.RunAsync);
await RunGroupAsync(HostTermExitTests.RunAsync);
RunGroup(WindowsSeatLifetimeTests.Run);
RunGroup(HeadlessProcessExitTests.Run);
RunGroup(RenderStreamCaptureQuitTests.Run);
RunGroup(RenderStreamSwapTests.Run);
await RunGroupAsync(BrowserServerRouteTests.RunPresentationTeardownAsync);
await RunGroupAsync(BrowserServerRouteTests.RunSharedPresentationCancellationAsync);
await RunGroupAsync(BrowserServerRouteTests.RunOverlappingInputReloadAsync);
await RunGroupAsync(BrowserServerRouteTests.RunLoaderInputReloadAsync);
await RunGroupAsync(BrowserServerRouteTests.RunGameplayActionFencesAsync);
RunGroup(BrowserServerRouteTests.RunGameplayActionDtos);
RunGroup(HeadlessViewportTests.Run);
RunGroup(StreamDesignPlacementTests.Run);
RunGroup(StreamMapDrawingToolsTests.Run);
RunGroup(StreamHandPlacementTests.Run);
RunGroup(StreamCardRewardPlacementTests.Run);
RunGroup(StreamCreaturePlacementTests.Run);
RunGroup(StreamEnergyPlacementTests.Run);
RunGroup(StreamCombatBackgroundTests.Run);
RunGroup(HeadlessTermSignalTests.Run);
RunGroup(SeatStopEventTests.Run);
RunGroup(ConnectionRegistryTests.Run);
RunGroup(ConnectionDeviceLabelTests.Run);
RunGroup(ClientVitalsReceiptTests.Run);
await RunGroupAsync(ConnectionReportFormatterTests.Run);
await RunGroupAsync(ConnectionAttemptLogsTests.Run);
await RunGroupAsync(ConnectionControlTests.RunAsync);
await RunGroupAsync(ConnectionControlRouteTests.RunAsync);
await RunGroupAsync(SeatControlChannelEvidenceTests.RunAsync);
await RunGroupAsync(HeadlessConnectionLifecycleTests.RunAsync);
RunGroup(InputMappingTests.Run);
await RunGroupAsync(BrowserServerRouteTests.RunInputResultsAsync);
// The host's `when-missed` placement of pointer messages that name a target.
RunGroup(PointerTargetPlacementTests.Run);
// …and the gamepad half of the same translation (`kind: "pad"`): token + edge onto spirectl's controller-input
// action, and — the assertions that matter — nothing else. A pad press addresses no point on screen, so a
// coordinate leaking onto one would be a silently different action.
RunGroup(PadInputMappingTests.Run);
RunGroup(SceneDeltaCoalescerTests.Run);
RunGroup(CouchCoopSceneObserverTests.Run);
RunGroup(BrowserSceneDeltaMessageTests.Run);
// A scene node with numbers JSON cannot carry costs that node, never the frame: sanitize, quarantine, re-queue.
RunGroup(SceneDeltaQuarantineTests.Run);
// Performance instruments: the scene-delta wire recorder (exact bytes, inert when disarmed, order-byte
// attribution) and the /bg render-time recorder, plus the shared perf-report/1 envelope both emit.
#if COUCHCOOP_DEV_PATHS
RunGroup(SceneDeltaWireMetricsTests.Run);
#endif
RunGroup(StaticBackgroundRenderMetricsTests.Run);
// The /spines bake instrument + the phase-table mapping both host renders share (blocking vs parked, and
// "not measured" never rendering as "measured zero").
RunGroup(SpineBakeMetricsTests.Run);
// …and the GEOCLIP half of the same instrument: the producer's `bake.profile` lifted out of the manifest it
// writes (the only copy that crosses the seam), the geoclip's own metric block so it never averages into the
// raster rows it is meant to be compared against, the extraction-gate wait that used to be measured nowhere in
// this lane, and the refusal header that says what a geoclip 404 meant.
RunGroup(GeoclipBakeMetricsTests.Run);
RunGroup(SceneOrderDiffTests.Run);
RunGroup(InputCoalescerTests.Run);
await RunGroupAsync(SeatLatProbeTests.RunAsync);
await RunGroupAsync(NetworkHardeningTests.RunAsync);
// On macOS, an active listener with no successful connections is the only signal a host has when
// the macOS Local Network permission or the application firewall is silently eating inbound connections.
RunGroup(HostReachabilityWatchTests.Run);
RunGroup(HostFirewallTests.Run);
// The live lobby's player cap, and the notice for when it will not read. Unknown is ORDINARY at lobby open
// (issue #2 saw -1 from a healthy macOS host), so the notice has to survive being told that without crying
// wolf, and has to retract when the cap comes back.
RunGroup(LobbyCapNoticeTests.Run);
// …and where that cap now comes from: the current lobby screen through CouchCoop's own reader, not a state snapshot.
RunGroup(LobbyCapReadTests.Run);
RunGroup(LobbyCapReadTests.LobbyCapMemberResolves);
RunGroup(HeadlessUserDirSeederTests.Run);
RunGroup(HostProfileBackupTests.Run);
// Host-discovery responder (real UDP loopback round-trip). Runs before the flaky network suite below.
await RunGroupAsync(HostDiscoveryResponderTests.RunAsync);
await RunGroupAsync(BrowserPortUdpSocketTests.RunAsync);
RunGroup(AssetCacheTokenEnvelopeTests.Run);
// Host-performance truth: the `session` envelope reports the freezes THIS instance actually applies (all off
// on a windowed host, which never installs the suspender), so the mirror panel's checkboxes stop lying.
RunGroup(HostPerformanceEnvelopeTests.Run);
// The GAME's Settings -> Text Effects preference, carried on the same envelope so the mirror's animated rich text
// obeys the switch the player at the keyboard set. Covers the degraded path this runner can reach: unknown OMITS,
// so a Godot-less host never tells a viewer to stop animating.
RunGroup(TextEffectsEnvelopeTests.Run);
// Host hint counters: the `session` envelope carries the embedded producer's per-family emit/decline tallies, so
// a passive `/ws?watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0` read answers "did the host emit hints, and if not which gate ate them".
// FIX 2b: a single-frame &still=1 clip parses (client decoder) to a paintable frame with non-degenerate Local* placement.
RunGroup(SpineStillClipTests.Run);
// The spine bake admission policy — instance count, degrade threshold, degraded-still key derivation.
RunGroup(SpineBakeBudgetTests.Run);
// Tiny-PNG transcode threshold (pure filesystem, no IO beyond a temp dir).
RunGroup(AstcTranscodeCacheTests.Run);
await RunGroupAsync(ManagedCacheQuotaTests.RunAsync);
await RunGroupAsync(ManagedCacheProcessTests.RunAsync);
// The shared write-temp-then-move helper the caches and state files above write through.
await RunGroupAsync(AtomicFileTests.RunAsync);
// Spine geoclip (dev): the /geoclips/ artifact route — its filesystem policy, its two addressing forms, its two
// ORDERED roots (operator override first, managed store second), and the load-bearing DISARMED case
// (no COUCHCOOP_GEOCLIPS_DIR, no store ⇒ 404, nothing created, nothing else on the host changed).
await RunGroupAsync(GeoclipRouteTests.RunAsync);
// …and the managed store behind that second root: layout, the .complete gate, atlas pages shared across poses by
// content hash, the key's opaque `gv` policy version, single-flight, and the unarmed no-bake/no-touch path.
await RunGroupAsync(GeoclipStoreTests.RunAsync);
// …and the --prerender-spine-deltas sweep that fills that store, plus the spirectl bake seam it goes through:
// the trigger's defensive argv union, REFUSED counted apart from FAILED, restart-from-disk after a mid-sweep
// death, the summary's shape, and the per-rig delta-vs-raster table.
await RunGroupAsync(GeoclipPrerenderTests.RunAsync);
// …and the ENCOUNTER-SCOPED twin of that sweep, which bakes only the creatures the loading encounter puts on
// screen: that it is OFF unless COUCHCOOP_PRERENDER_ENCOUNTER_GEOCLIPS=1 (proved through the whole controller,
// not just the env reader), that the roster is the client's own (scene, node, currentAnim) rule, that a
// concurrent browser request for a swept key coalesces onto the sweep's bake instead of starting a second
// main-thread render, and that a refusal is remembered rather than re-decided on every room.
await RunGroupAsync(EncounterGeoclipPrerenderTests.RunAsync);
// Memory round: a headless seat serves assets from disk or errors, and NEVER extracts — the belt that stops an
// evicted (1x1) texture from being written through into the asset cache the host shares.
RunGroup(HeadlessAssetExtractionGuardTests.Run);
await RunGroupAsync(AssetSingleFlightTests.RunAsync);
// Rejoin: per-seat status derivation (grace window + zombie reap) and the mp-load-game saved-run union.
RunGroup(MirrorSeatRosterTests.Run);
// Player names on a seat: what the host publishes (itself + remote Steam players, which a seat cannot resolve),
// how that merges into the durable mp_names.json roster, and how a running seat picks up later joiners.
RunGroup(PlayerNameRosterTests.Run);
RunGroup(MultiplayerNameStoreTests.Run);
// Advertised LAN IPv4 ranking (tunnel/docker/APIPA demotion) + the COUCHCOOP_ADVERTISED_HOST override.
RunGroup(AdvertisedHostOverrideTests.Run);
// The shared host library: unavailable-library fallback, both payload layouts, and shutdown.
RunGroup(HostLibraryTests.Run);
// …and its address list: shared cases, the mDNS pick and this PC.
RunGroup(LanAddressesTests.Run);
// …and the list its join link puts in the picture of a plain address, and nowhere else.
RunGroup(QrJoinLinkTests.Run);
// QR dialog: the option list the dialog offers (adapter x method cross product, tier-first grouping,
// mdns always last, per-adapter link rows, disabled-with-blocker availability, selection restore, .local
// derivation, payload parity).
RunGroup(QrHostOptionsTests.Run);
RunGroup(QrSelectionModelTests.Run);
RunGroup(DirectIpSetupFlowTests.Run);
RunGroup(DirectIpSetupLayoutTests.Run);
RunGroup(DirectIpPlatformIconsTests.Run);
// Secure origin policy covers dashed-host derivation, the HTTPS scheme, the per-adapter secure row
// (enabled or disabled-with-reason), and the persisted selection preference incl. its checkbox-era reads.
RunGroup(SecureOriginTests.Run);
RunGroup(LanRtcIdentityTests.Run);
await RunGroupAsync(LanRtcModuleTests.RunAsync);
await RunGroupAsync(LanRtcTunnelTests.RunAsync);
await RunGroupAsync(LanRtcWebSocketTests.RunAsync);
await RunGroupAsync(LanRtcHostTests.RunAsync);
await RunGroupAsync(DirectIpCertificatesTests.RunAsync);
await RunGroupAsync(DirectIpHttpsHostServiceTests.RunAsync);
// The "web link" option: the public-origin client that reaches this PC by literal IPv4 under the browser's
// Local Network Access permission. The pure half — origin parsing, the per-adapter web row, that the QR
// encodes the PUBLIC origin with the adapter's address in ?h= (and that ?h= survives the payload
// normaliser that strips every other query key), and the WebSocket Origin allow-list that is the real
// access control now that HTTP answers a wildcard CORS grant.
RunGroup(WebOriginTests.Run);
// The hover-tip copy the redesigned dialog shows per option: register (no engine jargon), rich-text safety
// (no '[' — the description lands in a BBCode label), length bounds, and the key-prefix contract for the
// titles merged into the game's loc table.
RunGroup(QrHoverTipCopyTests.Run);
// Native catalogs, locale fallback, structured retained activity and BBCode-safe late resolution.
RunGroup(CouchCoopLocalizationTests.Run);
// The TLS listener over a real loopback handshake with a self-signed certificate covers
// port-walk, no-certificate refusal, bad-handshake isolation, and the PEM->server-certificate step.
RunGroup(SecureBrowserListenerTests.RunAsync);
// A joined seat over the secure origin. The host cannot derive a headless instance's TLS
// port (separate process, own port-walk), so the instance publishes it on /secure-port and the host reads
// it — driven here over real loopback sockets — plus the give-up deadline that lets a join fail closed and
// the certificate-cache hand-down that keeps every seat off the WAN.
RunGroup(SecureHeadlessRedirectTests.RunAsync);
// The mDNS responder's pure DNS wire codec behind the `.local` name the QR dialog defaults to (query parse
// incl. compression pointers, case-insensitive match, multicast/legacy/QU response bytes, TTL-0 goodbye) plus
// the kill-switch. Opens no socket — live multicast behaviour is verified against avahi by hand.
RunGroup(MdnsResponderTests.Run);
// The bounded support-log vocabulary that EXPLAINS the gate below — including `live-host-runtime`, which says
// whether the runtime could answer the gate's question at all. Registered here as well as in `host-guards`:
// until now the full sequence never reached it, so the grammar a support snapshot is allowlisted against was
// only proven by the macOS suite and by an argument nobody passes by default.
RunGroup(LobbySupportCheckpointsTests.Run);
RunGroup(DailyCustomLobbyTests.Run);
RunGroup(BlitzDreadLobbyTests.Run);
// QR dialog: when the "Couch Co-Op QR Code" button exists (and, just as importantly, when it does not).
RunGroup(CouchCoopLobbyHostGateTests.Run);
// …and its mid-run twin, which decides the same thing for the pause menu's row. Beside the lobby gate on
// purpose: it shares those snapshot builders, and it asserts the two gates never answer yes at once.
RunGroup(CouchCoopPauseMenuGateTests.Run);
RunGroup(CouchPlayDiscoveryDemandTests.Run);
await RunGroupAsync(HostAnnouncerTests.RunAsync);
await RunGroupAsync(HostTroubleTests.RunAsync);
// …and what they decide on: the typed gate facts, when they are read, and the assignment hooks' contract.
RunGroup(CouchCoopGameFactsTests.Run);
// Who is in the lobby or the run: the roster facts and their parity with the retired snapshot, the observer that reads
// them once per burst of signals, and the server-side reaction. The route half rides the route sequence below.
RunGroup(RosterFactsTests.Run);
RunGroup(CouchCoopRosterObserverTests.Run);
// Run presence for a browser disconnect and a seat launch (the same typed facts, a different caller).
await RunGroupAsync(RunPresenceTests.RunAsync);
// The browser join's read of the game (context, seat facts) and the seat wait's membership check, from the same facts.
await RunGroupAsync(JoinFactsTests.RunAsync);
// Host connectivity log: the ring, the player-facing copy (asserted literally — it is a QA contract
// shared with the live probe) and the bbcode escaping that keeps a browser-typed display name from
// re-styling the host's television. Runs FIRST of the log-touching suites and resets the process-global
// ring on its way out, since the manager/server suites below append to the same one.
// The wire's screen.mirrorMode kind for each host screen — the ONE decision behind "does this phone get a
// join form, or does it just mirror?". Shares CouchCoopLobbyHostGateTests' snapshot builders, so it runs beside
// it: the QR gate and the mirror kind are two readings of the same lobby shape.
RunGroup(BrowserAssignmentClassifierTests.Run);
// The roster and the lobby cap one `session` envelope is built from, read together in one hop.
RunGroup(HostBrowserAccessPolicyTests.Run);
await RunGroupAsync(GameNextFrameDropTests.RunAsync);
RunGroup(SessionFactsTests.Run);
// …and that classifier over CouchCoop's own roster instead of the snapshot: identical on every fixture, by the retired
// classifier kept as the oracle. Delete both when the last read moves off full snapshots.
// QR dialog: the four-way overlay layout contract (runtime default, hot-reload logic, shell copy,
// validator) plus the constant-extent invariant. Runs BEFORE any hot-reload test so the shell still
// reports its compiled-in default.
RunGroup(CouchCoopQrLayoutContractTests.Run);
// The QR renders at the SAME on-screen size for both real join URLs (37- and 41-module codes), with every
// module an identical whole number of source pixels and the difference absorbed as white quiet zone.
RunGroup(QrRasterTests.Run);
// The Steam-offline modal's pure once-per-mount predicate, including the unmount re-arm and the fact that
// the latch is a value with no storage behind it.
RunGroup(HostTransportAlertTests.Run);
// The /bg/ static-background image producer (grammar, single-flight, fallback chain, headless guard)
// and the tracker's publish/change contract. The route + envelope halves ride BrowserServerRouteTests below.
RunGroup(SeatStillSourceTests.Run);
RunGroup(SeatStillNodeTests.Run);
await RunGroupAsync(StaticBackgroundProviderTests.RunAsync);
// …and the EVENT family (/bg/events/<id>): grammar, the single literal-scene rung on the shared belt, the
// digest-less contract, and the tracker's event-backdrop BFS locate.
await RunGroupAsync(StaticBackgroundEventsTests.RunAsync);
// …and the tracker's MOUNTED-LAYER probe, which decides WHICH variant the render depicts (the placeholder
// containers hide the instanced variant one level down — see the file header).
RunGroup(StaticBackgroundLayerProbeTests.Run);
// …and WARM-AT-PUBLISH: the qualified variant is rendered the moment it is published, which is what stops a
// digest/frame-qualified URL from 404ing forever once the tracker has moved on.
RunGroup(StaticBackgroundWarmPublishTests.Run);
// …and the HOST-AUTHORITY halves: the probe scheduler's fold and bounded follow-up (the game-screen-event trigger
// that keeps the host's publish live for seat viewers) and the host-aspect-safe frame normalization.
RunGroup(StaticBackgroundHostProbeTests.Run);
// Walk skip covers the pure unanimity decision, the `?staticBg=` polarity, the settings-envelope wire twins,
// the tracker's Godot-less desired-skip latch and the retained-map re-admission shape. The live socket half
// (accept parse, live flips, disconnects, valve) rides BrowserServerRouteTests below.
RunGroup(WalkSkipUnanimityTests.Run);
var tests = new BrowserServerRouteTests();
await RunGroupAsync(BrowserServerRouteTests.RunCouchPlayJoinRoutesAsync);
await RunGroupAsync(BrowserServerRouteTests.RunHostAccessRoutesAsync);
await RunGroupAsync(BrowserServerRouteTests.RunHostRenderSceneDemandAsync);
await RunGroupAsync(BrowserServerRouteTests.RunClientPackRoutesAsync);
await RunGroupAsync(BrowserServerRouteTests.RunHostedPageRoutesAsync);
await RunGroupAsync(tests.RunAsync, "BrowserServerRouteTests.RunAsync");
await RunGroupAsync(SeatBrowserPipeTests.RunAsync);
await RunGroupAsync(SeatNamesDeliveryTests.RunAsync);
RunGroup(HostExitWaitTests.Run);
await RunGroupAsync(HeadlessClientManagerTests.RunAsync);
RunGroup(ConnectionHostingDemandTests.Run);
RunGroup(ConnectionHostingTrackerStateTests.Run);
// The whole-host zero-client contract and the tripwire behind it (also reachable alone as `-- zero-client`): the
// named-component suites above pin the parts, this one pins that the parts add up to nothing.
await RunGroupAsync(ZeroClientContractTests.RunAsync);
// The readiness deadline that manager waits on: the clamp band, the progress line, the untouched early exit.
await RunGroupAsync(SeatReadyTimeoutTests.RunAsync);
// Irreversible process latch: this group must run last.
await RunGroupAsync(HostExitPostTests.RunAsync);
if (failedGroups.Count > 0)
{
    Console.WriteLine($"mod-tests: {failedGroups.Count} suite(s) FAILED:");
    foreach (var name in failedGroups)
    {
        Console.WriteLine($"  {name}");
    }

    // Exit rather than fall off the end: a suite that threw part-way may have left a foreground thread or a
    // listener behind, which would otherwise keep the process alive after the summary.
    Environment.Exit(1);
}

Console.WriteLine("""{"ok":true,"hostedServerRoutes":true}""");
