using System.Net;
using System.Text.Json;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Runtime;
using MegaCrit.Sts2.Core.Saves;
using CouchCoop.Mod.Audio.Host;
using CouchCoop.Mod.Audio.Seat;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private static void TraceSessionInput(RecordingSpirectlRuntime sink, CouchCoopRuntimeHost runtime)
    {
        sink.OnAction = () =>
        {
            var input = sink.LastActionRequest!;
            var edge = JsonSerializer.Serialize(new
            {
                kind = input.Kind.ToString(),
                control = input.MouseButton?.ToString().ToLowerInvariant() ?? input.Key ?? input.ControllerInput,
                pressed = input.MousePressed ?? input.KeyPressed,
                x = input.MouseX, y = input.MouseY,
            });
            Console.WriteLine($"session input {runtime.LastBrowserInput} {edge}");
        };
        sink.OnInputCancellation = () => Console.WriteLine("session release-all");
    }

    // A single game in this process. The manager still allocates it by name, and its control,
    // capture and audio connections all enter through the public host and the private seat pipe.
    private static async Task WithStandaloneSeatAsync(SessionHost host, SessionHost screen, IPAddress? address,
        string name, string audioToken, ListeningModule sound,
        Func<CouchCoopBrowserServer, RecordingSpirectlRuntime, TestHostBrowserAccess, Task> run)
    {
        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RunRead = () => false,
            CapRead = () => 2,
            RosterRead = () => PlayerNameRosterTests.Lobby(new RosterLobbySeat("p:1002", name, null, true)),
        };
        var launched = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new HeadlessClientManager(slot =>
            launched.TrySetResult(slot) ? new HeadlessConnectionLifecycleTests.FakeProcess(41000 + slot) : null,
            readinessProbe: null, sharedRelay: true, registerProcessExit: false,
            streamingConfig: new("extension", "calibration"), captureLoadProbe: RenderCaptureLoadProbeTests.NoNativeProbe());
        manager.ConfigureConnectionMonitoring(_ => true, () => 12345);

        // Stand in for the native endpoints only. The capture supplies its audio credential
        // when armed, then accepts the seat link. The host module counts actual opens and closes.
        using var armed = GrcAudioCueTests.ArmedSeat(screen.Token, audioToken);
        Expect(GrcAudioCue.CredentialFor(screen.Token) == audioToken, "the seat needs a distinct audio credential");
        GrcAudioCue.SwapForTest(GrcAudioHostTests.Capture());
        GrcFmodModule.SetPackageForTest(typeof(ListeningModule).Assembly.Location);
        GrcStreamAudio.SetModuleForTest(sound);
        var priorSound = SeatGameSound.Current;
        var levels = new SettingsSave { VolumeMaster = 1, VolumeBgm = 1, VolumeSfx = 1, VolumeAmbience = 1 };
        SeatGameSound.Current = new(() => levels, value => SeatGameSound.RaiseApplied(GameVolume.Master, value),
            value => SeatGameSound.RaiseApplied(GameVolume.Music, value), value => SeatGameSound.RaiseApplied(GameVolume.Effects, value),
            value => SeatGameSound.RaiseApplied(GameVolume.Ambience, value), _ => { }, _ => { });
        var prior = Environment.GetEnvironmentVariable(SeatBrowserPipe.TokenEnvironmentVariable);
        try
        {
            await WithSessionServerAsync(host, async (server, _, access) =>
            {
                using var root = new TempStaticRoot();
                var sink = new RecordingSpirectlRuntime { ActionSucceeds = true };
                var envelope = sink.NewEnvelopeFactory();
                TraceSessionInput(sink, envelope.RuntimeHost);
                screen.Touch = new TouchModControl(seat: true, _ => { });
                await OnGameThread(() => screen.Touch.DecideNothing("test"));
                // A browser page on the seat meets the same renderer swap a real seat has.
                await using var real = host.HostedRoot is not null ? screen.UseRealSwap(envelope.RuntimeHost, root.Path) : null;
                await using var seat = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                    new CapturingAssetAdapter(), envelope, preferredPort: 0, isHeadlessClient: true,
                    rendererSwapHost: screen, hostBrowserAccess: access);
                await seat.StartAsync();
                Task beat = Task.CompletedTask;
                async Task<SeatBrowserPipe?> StartPipeAsync()
                {
                    var slot = await launched.Task;
                    if (slot == 0) return null;
                    var started = (await StartSessionPipeAsync(manager, slot, screen, seat, withAudio: true)).Pipe;
                    beat = BeatAsync(slot);
                    return started;
                }
                // A device may join long after the first one, and the manager trusts only a recent heartbeat.
                using var beating = new CancellationTokenSource();
                async Task BeatAsync(int slot)
                {
                    var port = HeadlessClientManager.SlotToPort(slot);
                    var route = manager.SharedMirrorPathForPort(port)?.Split('=').Last() ?? "";
                    var generation = HeadlessConnectionControl.Shared.Snapshot().Single(entry => entry.Slot == slot).Generation;
                    for (var sequence = 2L; manager.TryResolveSeatRelay(route, out var endpoint, out var credential); sequence++)
                    {
                        HeadlessConnectionControl.Shared.Observe(credential, generation, new(sequence, "Connecting", null, null, 1,
                            port, CloudSaveIsolated: true, RelayReady: true));
                        try { await Task.Delay(TimeSpan.FromSeconds(2), beating.Token); }
                        catch (OperationCanceledException) { return; }
                    }
                }
                var opening = StartPipeAsync();
                try { await run(server, sink, access); }
                finally
                {
                    beating.Cancel();
                    launched.TrySetResult(0); // Also allow stopping before the first join.
                    if (await opening is { } pipe) await pipe.DisposeAsync();
                    await beat;
                }
            }, address, manager: manager, facts: facts, realSwap: host.HostedRoot is not null);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SeatBrowserPipe.TokenEnvironmentVariable, prior);
            SeatGameSound.Current = priorSound;
            GrcStreamAudio.SetModuleForTest(null);
            GrcFmodModule.SetPackageForTest(null);
        }
    }
}
