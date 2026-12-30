using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    internal static async Task RunSharedLegacyAsync(bool seat, Action<bool, string>? check = null)
    {
        var previousCapture = RenderStreamSelf.Enabled;
        var previousOrigin = Environment.GetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable);
        var previousProfile = Environment.GetEnvironmentVariable("COUCHCOOP_SESSION_B");
        var previousPrediction = Environment.GetEnvironmentVariable("COUCHCOOP_SESSION_A");
        var count = 0;
        void Check(bool condition, string message)
        {
            (check ?? Expect)(condition, message);
            count++;
        }
        try
        {
            RenderStreamSelf.MarkLoaded();
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, "https://client.example");
            Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_B", null);
            Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_A", null);
            var joins = new List<string> { ProfileJoinText };
#if EXPECT_CLIENT_PREDICTOR
            joins.Add(ProfileJoinText.Replace("\"B\"", "\"A\""));
#endif
            foreach (var join in joins)
            foreach (var legacyFirst in new[] { true, false })
            foreach (var legacyLeaves in new[] { true, false })
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await WithSessionServerAsync(new SessionHost(), async (_, _, _) =>
                    await MixedLegacyAsync(seat, join.Replace("parametersOnly", "host"), legacyFirst, legacyLeaves,
                        deadline.Token, Check));
            }
            foreach (var legacyFirst in new[] { true, false })
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await WithSessionServerAsync(new SessionHost(), async (_, _, _) =>
                    await MixedLegacyAsync(seat, ProfileJoinText, legacyFirst, legacyLeaves: false,
                        deadline.Token, Check, incompatible: true));
            }
            if (seat)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await SessionDropBeforeTakeoverAsync(changeMode: false, deadline.Token, Check);
                await SessionDropBeforeTakeoverAsync(changeMode: true, deadline.Token, Check);
                await SharedBrowserSettingsAsync(true, deadline.Token, Check);
            }
            Console.WriteLine($"shared legacy {(seat ? "seat" : "host")}: {count} assertions");
        }
        finally
        {
            typeof(RenderStreamSelf).GetProperty(nameof(RenderStreamSelf.Enabled), BindingFlags.Public | BindingFlags.Static)!
                .SetValue(null, previousCapture);
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, previousOrigin);
            Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_B", previousProfile);
            Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_A", previousPrediction);
        }
    }

    private static async Task WithSharedBrowserSeatAsync(CouchCoopBrowserServer view, SessionHost renderer,
        CancellationToken token, Func<CouchCoopBrowserServer, Func<Task>, Func<Task<string>>, Task> body)
    {
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RunRead = () => false,
            CapRead = () => 4,
            RosterRead = () => PlayerNameRosterTests.Lobby(new RosterLobbySeat("p:1002", "Alex", null, true)),
        };
        await CouchCoopGameFactsTests.WithSourceAsync(facts, async () =>
        {
            using var root = new TempStaticRoot();
            var launches = Channel.CreateUnbounded<int>();
            using var manager = new HeadlessClientManager(slot =>
            {
                launches.Writer.TryWrite(slot);
                return new HeadlessConnectionLifecycleTests.FakeProcess(41000 + slot);
            }, readinessProbe: null, sharedRelay: true, registerProcessExit: false,
                streamingConfig: new("extension", "calibration"), captureLoadProbe: RenderCaptureLoadProbeTests.NoNativeProbe());
            manager.ConfigureConnectionMonitoring(_ => true, () => 12345);
            using var access = new TestHostBrowserAccess();
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
                isHeadlessClient: false, rendererSwapHost: new SessionHost(), headlessManager: manager,
                hostBrowserAccess: access);
            await server.StartAsync();
            SeatBrowserPipe? pipe = null;
            (ClientWebSocket Socket, Task Done)? coordinator = null;

            async Task StartSeatAsync()
            {
                if (pipe is not null) return;
                var slot = await launches.Reader.ReadAsync(token);
                var port = HeadlessClientManager.SlotToPort(slot);
                var route = manager.SharedMirrorPathForPort(port)!.Split('=').Last();
                Expect(manager.TryResolveSeatRelay(route, out var endpoint, out var credential), "shared settings seat has its relay");
                renderer.RenderStreamSeatRoute = route;
                var control = HeadlessConnectionControl.Shared.Snapshot().Single(entry => entry.Slot == slot);
                pipe = SeatBrowserPipe.Start(endpoint, credential, view.ServeAsync);
                Expect(HeadlessConnectionControl.Shared.Observe(credential, control.Generation,
                    new HeadlessConnectionStatus(1, "Connecting", null, null, 1, port,
                        CloudSaveIsolated: true, RelayReady: true)).Accepted, "shared settings seat reports relay readiness");
            }

            async Task<string> BrowserPathAsync()
            {
                coordinator = await ConnectSessionAsync(server, token, origin: null, path: "/ws?" + GatedQuery);
                using (await ReadSessionAsync(coordinator.Value.Socket)) { }
                var joining = SendJoinAsync(coordinator.Value.Socket, "legacy-join", "Alex");
                await StartSeatAsync();
                var reply = await joining;
                return reply.GetProperty("headlessMirrorPath").GetString() + "&" + StreamingQuery;
            }

            try { await body(server, StartSeatAsync, BrowserPathAsync); }
            finally
            {
                if (coordinator is { } link)
                {
                    link.Socket.Abort();
                    link.Socket.Dispose();
                    await link.Done.WaitAsync(token);
                }
                if (pipe is not null) await pipe.DisposeAsync();
            }
        });
    }

    private static async Task<JsonElement> PickLegacySeatAsync(CouchCoopBrowserServer server, string name,
        CancellationToken token)
    {
        var (socket, done) = await ConnectSessionAsync(server, token, origin: null, path: "/ws?" + GatedQuery);
        using (socket)
        {
            using (await ReadSessionAsync(socket)) { }
            var reply = await SendJoinAsync(socket, "pick", name, "p:1002");
            socket.Abort();
            await done.WaitAsync(token);
            return reply;
        }
    }

    private static async Task MixedLegacyAsync(bool seat, string join, bool legacyFirst, bool legacyLeaves,
        CancellationToken token, Action<bool, string> check, bool incompatible = false)
    {
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RunRead = () => false,
            CapRead = () => 4,
            RosterRead = () => PlayerNameRosterTests.Lobby(new RosterLobbySeat("p:1002", "Alex", null, true)),
        };
        await CouchCoopGameFactsTests.WithSourceAsync(facts, async () =>
        {
            using var root = new TempStaticRoot();
            var launches = Channel.CreateUnbounded<int>();
            using var manager = seat ? new HeadlessClientManager(slot =>
            {
                launches.Writer.TryWrite(slot);
                return new HeadlessConnectionLifecycleTests.FakeProcess(41000 + slot);
            }, readinessProbe: null, sharedRelay: true, registerProcessExit: false) : null;
            manager?.ConfigureConnectionMonitoring(_ => true, () => 12345);
            var renderer = new SessionHost();
            var runtime = new RecordingSpirectlRuntime { ActionSucceeds = true };
            var envelope = runtime.NewEnvelopeFactory();
            await using var real = renderer.UseRealSwap(envelope.RuntimeHost, root.Path);
            using var access = new TestHostBrowserAccess();
            await using var view = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), envelope, preferredPort: 0, isHeadlessClient: seat,
                rendererSwapHost: renderer, hostBrowserAccess: access, headlessManagerFactory: () => null);
            await view.StartAsync();
            await using var allocating = seat ? new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
                isHeadlessClient: false, rendererSwapHost: new SessionHost(), headlessManager: manager,
                hostBrowserAccess: access) : null;
            if (allocating is not null) await allocating.StartAsync();
            var server = allocating ?? view;
            SeatBrowserPipe? pipe = null;
            (ClientWebSocket Socket, Task Done)? coordinator = null;
            (ClientWebSocket Socket, Task Done) legacy = (null!, null!), layered = (null!, null!);
            async Task StartSeatAsync()
            {
                if (manager is null || pipe is not null) return;
                var slot = await launches.Reader.ReadAsync(token);
                var port = HeadlessClientManager.SlotToPort(slot);
                var route = manager.SharedMirrorPathForPort(port)!.Split('=').Last();
                check(manager.TryResolveSeatRelay(route, out var endpoint, out var credential), "shared legacy seat has its relay");
                renderer.RenderStreamSeatRoute = route;
                var control = HeadlessConnectionControl.Shared.Snapshot().Single(entry => entry.Slot == slot);
                pipe = SeatBrowserPipe.Start(endpoint, credential, view.ServeAsync);
                check(HeadlessConnectionControl.Shared.Observe(credential, control.Generation,
                    new HeadlessConnectionStatus(1, "Connecting", null, null, 1, port,
                        CloudSaveIsolated: true, RelayReady: true)).Accepted, "shared legacy seat reports relay readiness");
            }

            async Task<JsonElement> OpenLegacyAsync()
            {
                var path = "/ws?" + StreamingQuery;
                if (seat)
                {
                    coordinator = await ConnectSessionAsync(server, token, origin: null, path: "/ws?" + GatedQuery);
                    using (await ReadSessionAsync(coordinator.Value.Socket)) { }
                    var joining = SendJoinAsync(coordinator.Value.Socket, "legacy-join", "Alex");
                    await StartSeatAsync();
                    var reply = await joining;
                    path = reply.GetProperty("headlessMirrorPath").GetString() + "&" + StreamingQuery;
                }
                legacy = await ConnectSessionAsync(server, token, origin: null, path: path);
                using (await ReadSessionAsync(legacy.Socket)) { }
                await SendRendererAsync(legacy.Socket, "stream", "2.1666666666666665");
                if (incompatible && !legacyFirst)
                {
                    using var refused = await ReadRendererAsync(legacy.Socket, "failed");
                    check(refused.RootElement.GetProperty("rendererState").GetProperty("reason").GetString() == EffectsRefusal,
                        "legacy shader refusal explains how to join");
                    check(!refused.RootElement.TryGetProperty("renderStream", out _), "legacy shader mismatch receives no descriptor");
                    check(!refused.RootElement.TryGetProperty("freezeParticles", out _)
                        && !refused.RootElement.TryGetProperty("freezeSpines", out _)
                        && !refused.RootElement.TryGetProperty("freezeDecor", out _),
                        "a shader refusal omits the other device's effective freezes");
                    return default;
                }
                while (true)
                {
                    using var armed = await ReadRendererAsync(legacy.Socket, "armed");
                    if (armed.RootElement.TryGetProperty("renderStream", out var stream)) return stream.Clone();
                }
            }

            async Task<JsonElement> OpenLayeredAsync()
            {
                layered = await ConnectSessionAsync(server, token);
                await SendControlAsync(layered.Socket, join);
                await StartSeatAsync();
                if (incompatible && legacyFirst)
                {
                    check(await DenialAsync(layered.Socket) == EffectsRefusal, "session shader refusal beside a legacy page");
                    await layered.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
                    await layered.Done.WaitAsync(token);
                    return default;
                }
                using var record = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(layered.Socket, "stream"));
                _ = await NextSettingsAsync(layered.Socket);
                return record.RootElement.GetProperty("descriptor").Clone();
            }

            async Task LegacyInputAsync(string id)
            {
                var viewState = renderer.SessionPublication;
                foreach (var (kind, pressed) in new (string, bool?)[] { ("click", null), ("click", true), ("click", false), ("key", true) })
                {
                    runtime.ResetActionProbe();
                    await SendControlAsync(legacy.Socket, JsonSerializer.Serialize(new { type = "input", requestId = id,
                        kind, key = "Space", coordX = 2, coordY = 3, button = "left", pressed, ack = true,
                        presentationEpoch = viewState.Epoch, presentationRevision = viewState.Revision }));
                    var result = await UninterruptedResultAsync(legacy.Socket, "input-result", token);
                    check(runtime.LastActionRequest?.RequestId == id && result.GetProperty("success").GetBoolean(),
                        "legacy ordinary input reaches the shared view");
                }
            }

            var sequence = 1;
            async Task LayeredInputAsync()
            {
                foreach (var action in new object[] { new { kind = "button", x = 2, y = 3, button = "left", pressed = true },
                    new { kind = "button", x = 2, y = 3, button = "left", pressed = false }, new { kind = "key", key = "Enter", pressed = true } })
                {
                    runtime.ResetActionProbe();
                    await SendControlAsync(layered.Socket, JsonSerializer.Serialize(new { type = "input", viewGeneration = 1,
                        requestId = sequence, sequence, displayedRevision = renderer.SessionPublication.Revision, action }));
                    var result = await UninterruptedResultAsync(layered.Socket, "result", token);
                    check(result.GetProperty("outcome").GetString() == "ok"
                        && runtime.LastActionRequest?.RequestId == sequence.ToString(), "session ordinary input reaches the shared view");
                    sequence++;
                }
            }

            async Task CloseLegacyAsync()
            {
                renderer.Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
                legacy.Socket.Abort();
                await legacy.Done.WaitAsync(token);
                if (coordinator is { } held)
                {
                    held.Socket.Abort();
                    await held.Done.WaitAsync(token);
                }
                await renderer.Released.Task.WaitAsync(token);
            }

            async Task CloseLayeredAsync()
            {
                renderer.Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await SendControlAsync(layered.Socket, """{"type":"leave","viewGeneration":1}""");
                await Task.WhenAll(layered.Done, renderer.Released.Task).WaitAsync(token);
            }

            try
            {
                var first = legacyFirst ? await OpenLegacyAsync() : await OpenLayeredAsync();
                GameMainThread.Invoke(() => { renderer.Capture!.EmitClientConnected(1); return true; });
                var firstPublication = renderer.SessionPublication;
                if (manager is not null && !incompatible)
                {
                    var holder = legacyFirst ? "browser" : "session";
                    var shared = await PickLegacySeatAsync(server, "Bea", token);
                    check(shared.GetProperty("headlessMirrorPath").GetString() == "/ws?seat=" + renderer.RenderStreamSeatRoute,
                        $"a browser with a different name shares the {holder} holder's place");
                    check(!manager.SessionSeatFree(1002) && manager.CanReturnToSessionSeat(1002, "Alex")
                        && !manager.CanReturnToSessionSeat(1002, "Bea"), $"the {holder} holder keeps the place");
                    if (legacyFirst) await LegacyInputAsync("legacy-after-share");
                    else await LayeredInputAsync();
                    var accepted = await PickLegacySeatAsync(server, "Alex", token);
                    check(accepted.GetProperty("headlessMirrorPath").GetString() == "/ws?seat=" + renderer.RenderStreamSeatRoute,
                        $"a browser using the {holder} holder's name joins the same place");
                }
                var second = legacyFirst ? await OpenLayeredAsync() : await OpenLegacyAsync();
                if (incompatible)
                {
                    check(renderer.Pages.Count(p => renderer.WantsRenderStream(p.Page)) == 1
                        && renderer.SessionPublication == firstPublication && renderer.Capture!.ArmCalls == 1
                        && renderer.Capture.DisarmCalls == 0, "shader mismatch leaves the first stream and presentation intact");
                    if (legacyFirst)
                    {
                        check(renderer.Claims == 1, "the incompatible session is refused before its page claim");
                        await LegacyInputAsync("legacy-after-refusal");
                        await CloseLegacyAsync();
                    }
                    else
                    {
                        await CloseLegacyAsync();
                        await LayeredInputAsync();
                        await CloseLayeredAsync();
                    }
                    return;
                }
                GameMainThread.Invoke(() => { renderer.Capture!.EmitClientConnected(2); return true; });
                (int Width, int Height)[] joinSizes = legacyFirst ? [(1920, 1080)] : [];
                check(first.GetProperty("url").GetString() == second.GetProperty("url").GetString()
                    && first.GetProperty("token").GetString() == second.GetProperty("token").GetString()
                    && first.GetProperty("presentation")[0].GetInt32() == (legacyFirst ? 2340 : 1920)
                    && second.GetProperty("presentation")[0].GetInt32() == 1920
                    && renderer.SessionPublication is { Ready: true, Width: 1920 }
                    && renderer.Capture!.ArmCalls == 1 && renderer.Capture.DisarmCalls == 0
                    && renderer.Capture.PresentationSizes.SequenceEqual(joinSizes),
                    "legacy and session pages share one capture and presentation");
                check(renderer.Capture!.Options!.GetValueOrDefault("GRC_CAPTURE_FRAMES") == "1", "first arm includes frame records");
                check(renderer.Pages.Length == 2 && renderer.Pages.All(p => renderer.WantsRenderStream(p.Page)),
                    "both pages retain stream demand");
                if (manager is not null)
                    check(manager.CountLiveSeatProcesses() == 1 && !launches.Reader.TryPeek(out _)
                        && !manager.SessionSeatFree(1002), "mixed viewers share one occupied seat");
                await LegacyInputAsync("legacy-before");
                await LayeredInputAsync();
                var publication = renderer.SessionPublication;
                if (legacyLeaves) await CloseLegacyAsync();
                else
                {
                    await CloseLayeredAsync();
                    check(renderer.Capture.PresentationSizes.SequenceEqual(joinSizes.Append((2340, 1080)))
                        && !renderer.SessionPublication.Ready, "the last session leaving requests the legacy aspect again");
                    GameMainThread.Invoke(() => { renderer.Capture.EmitPresentationChanged(2340, "arm"); return true; });
                }
                GameMainThread.Invoke(() => { renderer.Capture!.EmitClientLeft(1); return true; });
                check(renderer.Pages.Length == 1 && renderer.WantsRenderStream(renderer.Pages[0].Page)
                    && (legacyLeaves ? renderer.SessionPublication == publication
                        : renderer.SessionPublication is { Ready: true, Width: 2340 }
                            && renderer.SessionPublication.Revision > publication.Revision
                            && renderer.SessionPublication.SessionId == publication.SessionId)
                    && renderer.Capture.ArmCalls == 1 && renderer.Capture.DisarmCalls == 0,
                    "either departure preserves the survivor's page and stream");
                if (manager is not null)
                    check(!manager.DescribeSeats().Single(s => s.NetId == 1002).Detached,
                        "the first departure does not start seat grace");
                if (legacyLeaves)
                {
                    await LayeredInputAsync();
                    await CloseLayeredAsync();
                }
                else
                {
                    await LegacyInputAsync("legacy-after");
                    await CloseLegacyAsync();
                }
                check(renderer.Pages.Length == 0, "the final departure releases the last page");
                if (manager is not null)
                    check(manager.DescribeSeats().Single(s => s.NetId == 1002).Detached,
                        "the last departure starts seat grace");
            }
            finally
            {
                legacy.Socket?.Dispose();
                layered.Socket?.Dispose();
                coordinator?.Socket.Dispose();
                if (pipe is not null) await pipe.DisposeAsync();
            }
        });
    }
}
