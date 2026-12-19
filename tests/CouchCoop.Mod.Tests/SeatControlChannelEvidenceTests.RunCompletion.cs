using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using CouchCoop.MirrorProtocol.Envelopes;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Patches;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using Spirectl.Sts2.Embedding;

namespace CouchCoop.Mod.Tests;

// Run-completion legs of SeatControlChannelEvidenceTests. They drive the browser-server route fixtures, so only the
// full mod test project compiles this file.
internal static partial class SeatControlChannelEvidenceTests
{
    static partial void AddRunCompletionTests(List<Func<Task>> tests)
    {
        tests.Add(TheFirstNativeDisconnectReportCarriesTheRunOutcome);
        tests.Add(AStalledControlReportStillNotifiesViewersOfRunCompletion);
    }

    private static async Task AStalledControlReportStillNotifiesViewersOfRunCompletion()
    {
        using var root = new TempSpa();
        var path = Path.Combine(root.Path, SeatStatusFile.FileNameFor(2));
        SeatStatusFile.PathOverride = () => path;
        var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        try
        {
            const string token = "run-finished-deadline-token";
            const long generation = 13;
            var endpoint = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/internal/client-status";
            var native = new NativeConnectionSource();
            var fake = new BrowserServerRouteTests.RecordingSpirectlRuntime();
            using var facts = fake.InstallGameFacts();
            using var runtime = new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(
                fake, fake, fake, fake, fake, fake, fake, fake, fake, MultiplayerConnection: native));
            await using var server = new CouchCoopBrowserServer(
                new StaticSpaFileProvider(root.Path), new UnusedAssets(), fake.NewEnvelopeFactory(),
                bindAddress: IPAddress.Loopback, preferredPort: 0, isHeadlessClient: true);
            var baseUri = await server.StartAsync();

            await CaptureAsync(endpoint, token, generation.ToString(), async () =>
            {
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var socket = new ClientWebSocket();
                await socket.ConnectAsync(new UriBuilder(baseUri)
                {
                    Scheme = "ws", Path = "/ws",
                    Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0",
                }.Uri, cancel.Token);
                _ = await BrowserServerRouteTests.ReadNextWsMessageOfTypeAsync(socket, "session");
                HeadlessConnectionReporter.Initialize(runtime, _ => { });
                // Hold an earlier POST open so the run-finished report cannot even begin before exit.
                using var stalled = await silent.AcceptTcpClientAsync(cancel.Token);
                try
                {
                    var stream = stalled.GetStream();
                    var request = await CouchCoopHttpRequest.TryReadAsync(stream, cancel.Token);
                    Assert(request?.Path == "/internal/client-status", "the initial control POST is in flight");
                    var body = new byte[int.Parse(request!.Header("Content-Length")!)];
                    await stream.ReadExactlyAsync(body, cancel.Token);
                    var initial = JsonSerializer.Deserialize<HeadlessConnectionStatus>(body);
                    Assert(initial is { NativePhase: "starting", ErrorCode: null }, "the stalled POST carries an earlier status");

                    var reason = HeadlessDisconnectExitPatch.ClassifyAndStamp(
                        new NetErrorInfo(NetError.QuitGameOver, selfInitiated: false), hasRunEnded: false);
                    native.Disconnect();
                    var reload = BrowserServerRouteTests.ReadNextWsMessageOfTypeAsync(socket, "server-reload");
                    async Task AcknowledgeCloseAsync()
                    {
                        await reload;
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cancel.Token);
                    }
                    var acknowledge = AcknowledgeCloseAsync();
                    string? reloadAtQuit = null;
                    HeadlessConnectionStatus? statusAtQuit = null;
                    var sequence = new HeadlessDisconnectExitSequence(
                        (why, ct) => HeadlessDisconnectExitPatch.NotifyViewersAsync(why, ct, server.StopGenerationAsync),
                        quit: _ =>
                        {
                            reloadAtQuit = reload.IsCompletedSuccessfully ? reload.Result : null;
                            statusAtQuit = SeatStatusFile.Read(path, token, Environment.ProcessId, generation);
                        },
                        schedule: (_, _) => { }, log: _ => { });
                    await sequence.StartAsync(reason);

                    Assert(reloadAtQuit is not null, "the attached viewer receives its reload envelope before quit despite the stalled control POST");
                    using var message = JsonDocument.Parse(reloadAtQuit!);
                    Assert(message.RootElement.GetProperty("reason").GetString() == BrowserServerReloadReasons.RunFinished,
                        "the last-gasp envelope names run completion");
                    Assert(statusAtQuit is { NativePhase: "Disconnected", ErrorCode: HeadlessDisconnectReason.RunFinishedCode },
                        "the authenticated terminal fallback is on disk before quit");
                    await acknowledge.WaitAsync(cancel.Token);

                    // A success for that older POST must not remove the newer terminal fallback.
                    await HttpResponseWriter.WriteJsonAsync(stream, HttpStatusCode.OK, new { shutdown = false }, cancel.Token);
                    using var followUp = await silent.AcceptTcpClientAsync(cancel.Token);
                    Assert(SeatStatusFile.Read(path, token, Environment.ProcessId, generation) == statusAtQuit,
                        "the terminal file survives acceptance of the earlier POST while the follow-up is stalled");
                }
                finally
                {
                    // Let the pending reporter work finish while the test still owns its environment and file.
                    stalled.Dispose();
                    silent.Stop();
                    try { await HeadlessConnectionReporter.FlushAsync(cancel.Token); }
                    finally { HeadlessConnectionReporter.Stop(); }
                }
            });
        }
        finally
        {
            silent.Stop();
            SeatStatusFile.PathOverride = null;
        }
    }

    private static async Task TheFirstNativeDisconnectReportCarriesTheRunOutcome()
    {
        using var root = new TempSpa();
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(root.Path), new UnusedAssets(), envelopeFactory: null,
            bindAddress: IPAddress.Loopback, preferredPort: 0, isHeadlessClient: true);
        var endpoint = new Uri(await server.StartAsync(), "/internal/client-status").ToString();
        const int slot = 101;
        var control = HeadlessConnectionControl.Shared;

        foreach (var (generation, reason, hasRunEnded, runFinished) in new[]
                 {
                     (1L, NetError.Quit, false, false),
                     (2L, NetError.Quit, true, true),
                     (3L, NetError.QuitGameOver, false, true),
                 })
        {
            var token = $"run-outcome-{generation}";
            var native = new NativeConnectionSource();
            var fake = new BrowserServerRouteTests.RecordingSpirectlRuntime();
            using var runtime = new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(
                fake, fake, fake, fake, fake, fake, fake, fake, fake, MultiplayerConnection: native));
            var firstDisconnect = new TaskCompletionSource<HeadlessConnectionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Observe(HeadlessConnectionControlSnapshot snapshot)
            {
                if (snapshot.Slot == slot && snapshot.Generation == generation && snapshot.Status is { NativePhase: "Disconnected" } status)
                    firstDisconnect.TrySetResult(status);
            }

            control.Register(slot, generation, Guid.NewGuid(), token);
            control.StatusChanged += Observe;
            try
            {
                await CaptureAsync(endpoint, token, generation.ToString(), async () =>
                {
                    using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    HeadlessConnectionReporter.Initialize(runtime, _ => { });
                    await HeadlessConnectionReporter.FlushAsync(cancel.Token);
                    HeadlessDisconnectExitPatch.ClassifyAndStamp(new NetErrorInfo(reason, selfInitiated: reason == NetError.Quit), hasRunEnded);
                    // The native callback publishes synchronously, before the asynchronous exit sequence flushes.
                    native.Disconnect();
                    var first = await firstDisconnect.Task.WaitAsync(cancel.Token);
                    var expectedCode = runFinished ? HeadlessDisconnectReason.RunFinishedCode : null;
                    Assert(first.ErrorCode == expectedCode, "the first terminal native status carries the synchronously stamped run outcome");
                    await HeadlessConnectionReporter.FlushAsync(cancel.Token);
                    Assert(control.Snapshot(slot, generation)?.Status?.ErrorCode == expectedCode,
                        "later terminal status reports retain the same outcome");
                    Assert(HeadlessDisconnectExitPatch.ReloadReason(HeadlessDisconnectReason.NativeNetworkErrorCode) ==
                        (runFinished ? BrowserServerReloadReasons.RunFinished : BrowserServerReloadReasons.HeadlessHostDisconnected),
                        "a generic exit already in progress also uses the stamped outcome for its viewer notification");
                });
            }
            finally
            {
                HeadlessConnectionReporter.Stop();
                control.StatusChanged -= Observe;
                control.Unregister(slot, generation);
            }
        }
    }

    // ---- 1. which part of the environment is wrong -------------------------------------------------------------
    //
    // "Not configured" would be true of all four of these and useful for none: the host sets all three variables
    // together, so WHICH one is wrong is the whole diagnosis.

    private sealed class NativeConnectionSource : IRuntimeMultiplayerConnectionSource, IDisposable
    {
        private Action<MultiplayerConnectionSnapshot>? _observer;

        public MultiplayerConnectionSnapshot? GetCurrentMultiplayerConnection() => null;

        public IDisposable SubscribeMultiplayerConnection(Action<MultiplayerConnectionSnapshot> onEvent)
        {
            _observer = onEvent;
            return this;
        }

        public void Disconnect() => _observer!(new(1, DateTimeOffset.UtcNow, MultiplayerConnectionPhase.Disconnected));

        public void Dispose() => _observer = null;
    }
}
