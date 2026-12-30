using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private static async Task SharedFixtureAccessCancellationAsync(CancellationToken token, Action<bool, string> check)
    {
        var sharing = SessionRenderer.SharingEnabled;
        SessionRenderer.SharingEnabled = true;
        try
        {
            var host = new SessionHost();
            await WithSessionServerAsync(host, async (server, runtime, access) =>
            {
                async Task<InputViewer> Open()
                {
                    var link = await ConnectSessionAsync(server, token);
                    var viewer = new InputViewer(link.Socket, link.Done, false);
                    await viewer.SendAsync(SessionJoinText, token);
                    await viewer.ReadAsync("stream", token);
                    return viewer;
                }
                using var a = await Open();
                using var b = await Open();
                await a.EdgeAsync(true, host.SessionPublication, token, check);
                access.Set(false);
                var denied = await Task.WhenAll(a.ReadAsync("access", token), b.ReadAsync("access", token));
                check(denied.All(r => !r.GetProperty("allowed").GetBoolean()), "both shared viewers hear access revocation");
                check(runtime.InputCancellations == 1, "one access revocation cancels shared input once");
                access.Set(true);
                var granted = await Task.WhenAll(a.ReadAsync("access", token), b.ReadAsync("access", token));
                check(granted.All(r => r.GetProperty("allowed").GetBoolean()), "both shared viewers hear regrant");
                foreach (var viewer in new[] { a, b })
                {
                    await viewer.EdgeAsync(true, host.SessionPublication, token, check);
                    await viewer.EdgeAsync(false, host.SessionPublication, token, check);
                    await viewer.LeaveAsync(false, token);
                }
                check(runtime.InputCancellations == 1, "regranted and released controls leave without another cancellation");
            });
        }
        finally { SessionRenderer.SharingEnabled = sharing; }
    }

    private static async Task SharedMonitorAccessCancellationAsync()
    {
        using var root = new TempStaticRoot();
        using var main = new HopCountingMainThread();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var prior = GameMainThread.Source;
        GameMainThread.Source = main;
        var checks = 0;
        void Check(bool condition, string label) { Expect(condition, label); checks++; }
        try
        {
            var hostRuntime = new RecordingSpirectlRuntime { ActionSucceeds = true };
            var seatRuntime = new RecordingSpirectlRuntime { ActionSucceeds = true };
            var envelope = hostRuntime.NewEnvelopeFactory();
            var mode = CouchPlayMode.Off;
            var facts = new HostBrowserAccessFacts(new GateFacts(true, null, NetTypeNames.Host), true, false, false);
            Action<HostBrowserAccessSignal>? wake = null;
            using var monitor = new HostBrowserAccessMonitor(callback =>
            {
                wake = callback;
                return new CallbackCancellation(() => wake = null);
            }, () => facts, (work, _) => work(), envelope.RuntimeHost.CancelInjectedInput, () => mode);
            await using var host = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path), new CapturingAssetAdapter(),
                envelope, preferredPort: 0, isHeadlessClient: false, hostBrowserAccess: monitor, headlessManagerFactory: () => null);
            await using var seat = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path), new CapturingAssetAdapter(),
                seatRuntime.NewEnvelopeFactory(), preferredPort: 0, isHeadlessClient: true, hostBrowserAccess: monitor);
            await host.StartAsync(token);
            await seat.StartAsync(token);

            async Task<InputViewer> Open(CouchCoopBrowserServer server)
            {
                var link = await ConnectSessionAsync(server, token, secure: false, origin: null, path: "/ws?" + StreamingQuery);
                var viewer = new InputViewer(link.Socket, link.Done, true);
                await viewer.ReadAsync("session", token);
                await ReadAccessStatusAsync(link.Socket, true);
                return viewer;
            }
            async Task Key(InputViewer viewer, string id, bool? pressed, RecordingSpirectlRuntime sink, long? epoch = null)
            {
                await viewer.SendAsync(JsonSerializer.Serialize(new { type = "input", requestId = id, kind = "key",
                    key = "KeyA", pressed, presentationEpoch = epoch }), token);
                var result = await viewer.ReadAsync("input-result", token);
                Check(result.GetProperty("success").GetBoolean() && sink.LastActionRequest?.RequestId == id, id + " executes");
            }

            using var a = await Open(host);
            using var b = await Open(host);
            using var player = await Open(seat);
            Check(await WaitForSceneSubscriptionAsync(seatRuntime, true), "seat has its own scene subscription");
            seatRuntime.PushSceneDelta(BuildSampleSceneDelta());
            await ReadNextSceneDeltaMatchingAsync((ClientWebSocket)player.Socket, n => n.GetProperty("full").GetBoolean());
            await Key(a, "host-held", true, hostRuntime);
            await Key(player, "seat-held", true, seatRuntime, 0);
            facts = facts with { ProtectedMenuOpen = true };
            wake!(HostBrowserAccessSignal.ProtectedMenu);
            await Task.WhenAll(ReadAccessStatusAsync((ClientWebSocket)a.Socket, false),
                ReadAccessStatusAsync((ClientWebSocket)b.Socket, false));
            Check(hostRuntime.InputCancellations == 1 && seatRuntime.InputCancellations == 0,
                "host access loss cancels once without touching seat input");
            await Key(player, "seat-release", false, seatRuntime, 0);
            await Key(player, "seat-new-press", true, seatRuntime, 0);
            facts = facts with { ProtectedMenuOpen = false };
            wake!(HostBrowserAccessSignal.Refresh);
            await Task.WhenAll(ReadAccessStatusAsync((ClientWebSocket)a.Socket, true),
                ReadAccessStatusAsync((ClientWebSocket)b.Socket, true));
            await Key(a, "host-a-regranted", null, hostRuntime);
            await Key(b, "host-b-regranted", true, hostRuntime);

            // The same monitor revokes both grants when viewing a solo screen is switched off.
            mode = CouchPlayMode.SoloScreens;
            facts = facts with { Gates = new GateFacts(true, null, NetTypeNames.Singleplayer) };
            wake!(HostBrowserAccessSignal.Refresh);
            mode = CouchPlayMode.Off;
            wake!(HostBrowserAccessSignal.Refresh);
            await Task.WhenAll(ReadAccessStatusAsync((ClientWebSocket)a.Socket, false),
                ReadAccessStatusAsync((ClientWebSocket)b.Socket, false));
            Check(hostRuntime.InputCancellations == 2 && seatRuntime.InputCancellations == 0,
                "switching the host view off cancels all grants once");
            await Key(player, "seat-still-controlling", false, seatRuntime, 0);

            mode = CouchPlayMode.SoloScreens;
            wake!(HostBrowserAccessSignal.Refresh);
            await Task.WhenAll(ReadAccessStatusAsync((ClientWebSocket)a.Socket, true),
                ReadAccessStatusAsync((ClientWebSocket)b.Socket, true));
            await Key(b, "last-watcher-held", true, hostRuntime);
            await a.LeaveAsync(false, token);
            Check(hostRuntime.InputCancellations == 2, "the remaining watcher retains its press");
            await b.LeaveAsync(false, token);
            Check(hostRuntime.InputCancellations == 3 && wake is null, "last watcher stops the monitor and cancels exactly once");
            await player.LeaveAsync(false, token);
            Check(seatRuntime.InputCancellations == 0, "the released seat control never needed cancellation");
        }
        finally { GameMainThread.Source = prior; }
        Console.WriteLine($"Shared host access cancellation: {checks} assertions passed.");
    }

    internal static async Task RunSharedPresentationCancellationAsync()
    {
        var sharing = SessionRenderer.SharingEnabled;
        var capture = RenderStreamSelf.Enabled;
        SessionRenderer.SharingEnabled = true;
        RenderStreamSelf.MarkLoaded();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var checks = 0;
        void Check(bool condition, string label) { Expect(condition, label); checks++; }
        try
        {
            await OwnershipViewAsync(seat: true, realSwap: true, token, async (host, runtime, open) =>
            {
                using var a = await open(true, null);
                using var b = await open(true, null);
                await a.EdgeAsync(true, host.SessionPublication, token, Check);
                var baseline = runtime.InputCancellations;
                var revision = host.SessionPublication.Revision;
                Check(host.SessionPublication.Width == 2340, "both viewers begin with the wider presentation");
                await SendRendererAsync((ClientWebSocket)b.Socket, "stream", "1.7777777777777777");
                await SendControlAsync((ClientWebSocket)b.Socket, """{"type":"session-refresh","requestId":"shared-resize"}""");
                using (await ReadSessionAsync((ClientWebSocket)b.Socket, "shared-resize")) { }
                Check(host.SessionPublication.Revision == revision + 1 && host.SessionPublication.Ready
                    && host.SessionPublication.Width == 1920,
                    "shared seat publishes one new settled presentation revision");
                Check(runtime.InputCancellations == baseline + 1, "a presentation change cancels shared input once");
                await b.EdgeAsync(true, host.SessionPublication, token, Check);
                await b.EdgeAsync(false, host.SessionPublication, token, Check);
                await a.LeaveAsync(false, token);
                await b.LeaveAsync(false, token);
                Check(runtime.InputCancellations == baseline + 1, "retired presentation input does not cancel again on departure");
            }, legacyAspect: "2.1666666666666665");
        }
        finally
        {
            SessionRenderer.SharingEnabled = sharing;
            typeof(RenderStreamSelf).GetProperty(nameof(RenderStreamSelf.Enabled), BindingFlags.Public | BindingFlags.Static)!
                .SetValue(null, capture);
        }
        Console.WriteLine($"Shared presentation cancellation: {checks} assertions passed.");
    }
}
