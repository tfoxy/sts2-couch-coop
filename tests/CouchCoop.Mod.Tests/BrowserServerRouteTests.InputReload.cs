using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using CouchCoop.Mod;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Loader;
using CouchCoop.MirrorProtocol.Envelopes;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    // Delay real generation operations at the listener boundary. Requests still enter the source-linked
    // server, with the same runtime, monitor and presentation host that the shipped listener uses.
    private sealed class OverlappingGeneration(ICouchCoopHotGeneration inner) : ICouchCoopHotGeneration
    {
        internal readonly TaskCompletionSource LateDispatched = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FinishHandshake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FinishStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource InitialDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource LateDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool HoldNext;
        internal bool HoldStop;

        public async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
        {
            var late = HoldNext;
            try
            {
                if (late)
                {
                    HoldNext = false;
                    LateDispatched.TrySetResult();
                    await FinishHandshake.Task.WaitAsync(cancellationToken);
                }
                await inner.HandleClientAsync(client, cancellationToken);
            }
            finally { (late ? LateDone : InitialDone).TrySetResult(); }
        }

        public string DescribeOverlayLayoutJson() => inner.DescribeOverlayLayoutJson();
        public async Task StopAsync(HotReloadShutdownContext context, CancellationToken cancellationToken)
        {
            Stopping.TrySetResult();
            if (HoldStop) await FinishStop.Task.WaitAsync(cancellationToken);
            await inner.StopAsync(context, cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    internal static async Task RunLoaderInputReloadAsync()
    {
        using var root = new TempStaticRoot();
        using var artifact = new TempHotReloadRoot();
        using var main = new HopCountingMainThread();
        var priorThread = GameMainThread.Source;
        var priorEnqueue = GameDeferred.Enqueue;
        var priorSource = HostBrowserAccessMonitor.SourceFactoryOverride;
        var priorCapture = RenderStreamSelf.Enabled;
        var captureEnabled = typeof(RenderStreamSelf).GetProperty(nameof(RenderStreamSelf.Enabled), BindingFlags.Public | BindingFlags.Static)!;
        var deferred = new ConcurrentQueue<Action>();
        var modUi = typeof(CouchCoopMod).GetField("_hostUi", BindingFlags.Static | BindingFlags.NonPublic)!;
        var browser = typeof(CouchCoopHostUiServices).GetField("_browserServer", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var priorUi = modUi.GetValue(null);
        var checks = 0;
        void Check(bool condition, string label) { Expect(condition, label); checks++; }
        try
        {
            GameMainThread.Source = main;
            GameDeferred.Enqueue = deferred.Enqueue;
            captureEnabled.SetValue(null, false);
            HostBrowserAccessMonitor.SourceFactoryOverride = () => new HostBrowserAccessMonitor.Source(
                _ => new NoopCancellation(),
                () => new HostBrowserAccessFacts(new GateFacts(true, null, NetTypeNames.Host), true, false, false),
                (work, _) => work(), () => CouchPlayMode.Off);
            CouchCoopHotReloadProtocol.Initialize(artifact.Path);
            await CouchCoopGameFactsTests.WithSourceAsync(new CouchCoopGameFactsTests.FakeFacts(), async () =>
            {
                var sink = new RecordingSpirectlRuntime { ActionSucceeds = true };
                using var runtime = sink.NewEnvelopeFactory().RuntimeHost;
                await using var ui = new CouchCoopHostUiServices(runtime, root.Path, IPAddress.Loopback,
                    preferredPort: 0, deferDiscoveryServices: true);
                var host = new HotReloadableBrowserServerHost(runtime, root.Path, IPAddress.Loopback, TestPorts.ReserveEphemeralPort());
                browser.SetValue(ui, host);
                modUi.SetValue(null, ui);
                var uri = await host.StartAsync();
                var oldInput = new BrowserInputExecutor(runtime, "old");
                var edge = new BrowserInputRequestEnvelope("input", "press", "click", Button: "left", CoordX: 2, CoordY: 3, Pressed: true);
                Check(main.Invoke(() => oldInput.Execute(edge)?.Success == true), "old input is held before loader reload");
                var baseline = sink.InputCancellations;
                using var entered = new ManualResetEventSlim();
                using var resume = new ManualResetEventSlim();
                var readLocks = false;
                var blocked = Task.Run(() => main.Invoke(() =>
                {
                    entered.Set();
                    resume.Wait();
                    if (!readLocks) return false;
                    _ = CouchCoopMod.HostUiSnapshot;
                    _ = CouchCoopHotReloadProtocol.GetOverlayLayoutJson();
                    return true;
                }));
                Task<System.Text.Json.JsonElement>? reload = null;
                try
                {
                    Check(entered.Wait(TimeSpan.FromSeconds(5)), "loader regression holds the game thread");
                    reload = Task.Run(() => RequestHotReloadAsync(artifact.ArtifactPath, expectedContractVersion: 1));
                    // Under the loader and mod locks this must finish even though the game thread cannot drain.
                    Check(await Task.WhenAny(reload, Task.Delay(TimeSpan.FromSeconds(5))) == reload,
                        "loader reload returns without waiting for the blocked game thread");
                    Check((await reload).GetProperty("accepted").GetBoolean(), "loader activates the new generation");
                    Check(sink.InputCancellations == baseline, "reload has only scheduled the cancellation");
                    readLocks = true;
                }
                finally
                {
                    resume.Set();
                    await blocked;
                    if (reload is not null) await reload;
                }
                Check(await blocked, "game thread can read the host UI and loader layout after activation");
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var socket = new ClientWebSocket();
                await socket.ConnectAsync(new UriBuilder(uri) { Scheme = "ws", Path = "/ws", Query = StreamingQuery }.Uri, deadline.Token);
                using (await ReadSessionAsync(socket)) { }
                await ReadAccessStatusAsync(socket, true);
                using var newViewer = new InputViewer(socket, Task.CompletedTask, true);
                // If the first attempt fails the debt remains, and the press cannot reach the game.
                sink.OnInputCancellation = () => throw new InvalidOperationException("test reload cancellation failure");
                await newViewer.SendAsync(newViewer.EdgeMessage(true, host.SessionPublication), deadline.Token);
                var refused = await newViewer.ReadAsync("input-result", deadline.Token);
                Check(refused.GetProperty("code").GetString() == BrowserActionErrorCodes.InternalFailure && sink.LastActionRequest?.RequestId == "press"
                    && sink.InputCancellations == baseline + 1, "failed owed cancellation prevents the new press");
                sink.OnInputCancellation = null;
                sink.OnAction = () => Check(sink.InputCancellations == baseline + 2, "owed cancel precedes new generation input");
                await newViewer.EdgeAsync(true, host.SessionPublication, deadline.Token, Check);
                sink.OnAction = null;
                main.Invoke(() =>
                {
                    while (deferred.TryDequeue(out var work)) work();
                    return true;
                });
                Check(sink.InputCancellations == baseline + 2, "deferred cancellation is already paid by the input");
                await newViewer.EdgeAsync(false, host.SessionPublication, deadline.Token, Check);
            });
        }
        finally
        {
            modUi.SetValue(null, priorUi);
            HostBrowserAccessMonitor.SourceFactoryOverride = priorSource;
            captureEnabled.SetValue(null, priorCapture);
            GameDeferred.Enqueue = priorEnqueue;
            GameMainThread.Source = priorThread;
        }
        Console.WriteLine($"Loader input reload: {checks} assertions passed.");
    }

    internal static async Task RunOverlappingInputReloadAsync()
    {
        using var root = new TempStaticRoot();
        using var main = new HopCountingMainThread();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var sharing = SessionRenderer.SharingEnabled;
        var priorCapture = RenderStreamSelf.Enabled;
        var priorThread = GameMainThread.Source;
        var priorSource = HostBrowserAccessMonitor.SourceFactoryOverride;
        SessionRenderer.SharingEnabled = true;
        RenderStreamSelf.MarkLoaded();
        GameMainThread.Source = main;
        HostBrowserAccessMonitor.SourceFactoryOverride = () => new HostBrowserAccessMonitor.Source(
            _ => new NoopCancellation(),
            () => new HostBrowserAccessFacts(new GateFacts(true, null, NetTypeNames.Host), true, false, false),
            (work, _) => work(), () => CouchPlayMode.Off);
        var checks = 0;
        void Check(bool condition, string label) { Expect(condition, label); checks++; }
        try
        {
            await CouchCoopGameFactsTests.WithSourceAsync(new CouchCoopGameFactsTests.FakeFacts(), async () =>
            {
                var runtime = new RecordingSpirectlRuntime { ActionSucceeds = true };
                var game = runtime.NewEnvelopeFactory().RuntimeHost;
                await using var host = new HotReloadableBrowserServerHost(game, root.Path, IPAddress.Loopback,
                    TestPorts.ReserveEphemeralPort())
                {
                    CaptureFirstUse = () => { }
                };
                var capture = new RenderStreamSwapTests.FakeCapture([]) { SupportsParametersOnly = true, SupportsCaptureFrames = true };
                host.CreateRendererSwap = changed => new RenderStreamSwap(capture, (_, _) => new NoopCancellation(),
                    _ => { }, () => { }, changed, _ => { });

                var artifact = Path.Combine(AppContext.BaseDirectory, "CouchCoop.Mod.HotReload.dll");
                var type = Assembly.LoadFrom(artifact).GetType("CouchCoop.Mod.HotReload.CouchCoopHotServerGeneration", true)!;
                ICouchCoopHotGeneration Create(int generation) => (ICouchCoopHotGeneration)Activator.CreateInstance(type,
                    host, new HotReloadActivationContext(generation, root.Path, artifact))!;
                var first = new OverlappingGeneration(Create(1));
                await host.ReplaceGenerationAsync(first, 1, token);
                var uri = await host.StartAsync(token);
                var page = new string('d', 32);
                var socketUri = new UriBuilder(uri) { Scheme = "ws", Path = "/ws", Query = StreamingQuery + "&rendererPage=" + page }.Uri;
                using var a = new ClientWebSocket();
                using var late = new ClientWebSocket();
                using var b = new ClientWebSocket();
                Task? swapping = null;
                try
                {
                    async Task Open(ClientWebSocket socket)
                    {
                        await socket.ConnectAsync(socketUri, token);
                        using (await ReadSessionAsync(socket)) { }
                        await ReadAccessStatusAsync(socket, true);
                    }
                    async Task Stream(ClientWebSocket socket)
                    {
                        await SendRendererAsync(socket, "stream", "1.7777777777777777");
                        if (capture.CurrentState != "armed")
                        {
                            using (await ReadRendererAsync(socket, "arming")) { }
                            main.Invoke(() =>
                            {
                                capture.EmitArmed(new("127.0.0.1:13366", new string('e', 64), "",
                                    "1920x1080", 24, "reload-arm"));
                                return true;
                            });
                        }
                        while (true)
                        {
                            using var armed = await ReadRendererAsync(socket, "armed");
                            if (armed.RootElement.TryGetProperty("renderStream", out _)) break;
                        }
                    }
                    var presentation = typeof(HotReloadableBrowserServerHost).GetField("_presentationPages",
                        BindingFlags.Instance | BindingFlags.NonPublic)!;
                    string Owner()
                    {
                        var pages = (IDictionary)presentation.GetValue(host)!;
                        var entry = pages[page]!;
                        return (string)entry.GetType().GetProperty("Owner")!.GetValue(entry)!;
                    }

                    await Open(a);
                    await Stream(a);
                    using var oldViewer = new InputViewer(a, first.InitialDone.Task, true);
                    var oldOwner = Owner();
                    await oldViewer.EdgeAsync(true, host.SessionPublication, token, Check);
                    var baseline = runtime.InputCancellations;

                    first.HoldNext = true;
                    var lateOpening = late.ConnectAsync(socketUri, token);
                    await first.LateDispatched.Task.WaitAsync(token);
                    var second = Create(2);
                    first.HoldStop = true;
                    swapping = Task.Run(() => host.ReplaceGenerationAsync(second, 2, token));
                    await first.Stopping.Task.WaitAsync(token);
                    main.Invoke(() => true); // the posted cancellation is ahead of this barrier
                    Check(!swapping.IsCompleted && runtime.InputCancellations == baseline + 1,
                        "reload cancels the old generation before its stop completes");

                    await Open(b);
                    await Stream(b);
                    using var newViewer = new InputViewer(b, Task.CompletedTask, true);
                    var owner = Owner();
                    Check(owner != oldOwner && host.SessionRenderer.Owns("legacy:" + page),
                        "new generation claims the same renderer page while the old one stops");
                    await newViewer.EdgeAsync(true, host.SessionPublication, token, Check);
                    Check(runtime.InputCancellations == baseline + 1, "replacement press survives the swap");

                    // The old generation had accepted the TCP client but had not read its WebSocket handshake.
                    first.FinishHandshake.TrySetResult();
                    await lateOpening;
                    using (await ReadSessionAsync(late)) { }
                    Check(host.IsPresentationPageOwner(page, owner), "late old handshake cannot replace the new owner");
                    using var lateViewer = new InputViewer(late, first.LateDone.Task, true);
                    await lateViewer.SendAsync(lateViewer.EdgeMessage(true, host.SessionPublication), token);
                    var rejected = await lateViewer.ReadAsync("input-result", token);
                    Check(rejected.GetProperty("code").GetString() == "host-access-denied",
                        "late old generation cannot execute input");

                    first.FinishStop.TrySetResult();
                    // Let the old monitor shut down and then complete both old sockets.
                    a.Abort();
                    late.Abort();
                    await swapping.WaitAsync(token);
                    await Task.WhenAll(first.InitialDone.Task, first.LateDone.Task).WaitAsync(token);
                    Check(runtime.InputCancellations == baseline + 1,
                        "old monitor stop and both late disconnects preserve the new press");
                    Check(host.IsPresentationPageOwner(page, owner) && host.SessionRenderer.Owns("legacy:" + page),
                        "old teardown leaves the new page and renderer owner intact");
                    await newViewer.EdgeAsync(false, host.SessionPublication, token, Check);
                }
                finally
                {
                    first.FinishHandshake.TrySetResult();
                    first.FinishStop.TrySetResult();
                    a.Abort();
                    late.Abort();
                    b.Abort();
                    if (swapping is not null) await swapping.WaitAsync(token);
                }
            });
        }
        finally
        {
            HostBrowserAccessMonitor.SourceFactoryOverride = priorSource;
            GameMainThread.Source = priorThread;
            SessionRenderer.SharingEnabled = sharing;
            typeof(RenderStreamSelf).GetProperty(nameof(RenderStreamSelf.Enabled), BindingFlags.Public | BindingFlags.Static)!
                .SetValue(null, priorCapture);
        }
        Console.WriteLine($"Overlapping input reload: {checks} assertions passed.");
    }
}
