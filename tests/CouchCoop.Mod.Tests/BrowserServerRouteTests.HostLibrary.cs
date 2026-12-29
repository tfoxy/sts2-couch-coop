using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using CouchCoop.MirrorProtocol.Discovery;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Runtime;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    internal static async Task AssertFallbackHostAsync(IReadOnlyList<LanAddressCandidate> candidates, string reason)
    {
        using var root = new TempStaticRoot();
        var runtime = new RecordingSpirectlRuntime();
        using var facts = runtime.InstallGameFacts();
        var registry = ConnectionRegistry.Shared;
        var port = TestPorts.ReserveEphemeralPort(IPAddress.Any);
        var host = new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(runtime, runtime, runtime,
            runtime, runtime, runtime, runtime, runtime, runtime), _ => { });
        await using var services = new CouchCoopHostUiServices(host, root.Path, IPAddress.Any, port, _ => { },
            deferDiscoveryServices: true, announceToPlayers: true)
        {
            LanRtcEnabled = false,
            ReadRankedAddresses = _ => candidates,
        };
        Guid? issueId = null;
        ConnectionStatusRow[] Warnings() => [.. registry.Snapshot().Rows.Where(row => row.Issue?.Code == HostLibrary.UnavailableCode)];
        try
        {
            var started = await services.StartAsync();
            Expect(started.Available && started.JoinBaseUri?.Host == candidates[0].Address.ToString(),
                "the browser server starts and advertises the first fallback address");
            Expect(Warnings().Length == 0, "the warning waits for discovery startup");
            services.StartDiscoveryServices();
            await services.DiscoveryServicesReady;
            var warning = Warnings().Single();
            issueId = warning.Id;
            Expect(warning.Issue is { Outcome: ConnectionIssueOutcome.Degraded, IsWarning: true } && warning.Issue.Detail == reason,
                "one standing warning records the same reason as the log");
            Expect(registry.BuildReport(warning.Id)!.Contains(ConnectionReportFormatter.Sanitize(reason), StringComparison.Ordinal),
                "the copyable report includes the reason");
            Expect(services.Announcer is { } announcer && announcer.Join(TimeSpan.FromSeconds(5)),
                "the announcer exits without announcing");
            Expect(services.BrowserPortUdpSocket is { IsListening: true }, "session UDP remains bound");
            using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                await probe.SendAsync(HostDiscovery.EncodeProbe(), new IPEndPoint(IPAddress.Loopback, port));
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                try
                {
                    await probe.ReceiveAsync(timeout.Token);
                    throw new InvalidOperationException("the unavailable library must not answer discovery");
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            }

            var options = QrHostOptions.Build("box", null, candidates, port, null, null, 0, null,
                joinLink: LanAddresses.JoinLinks());
            var rows = options.Where(option => option.Kind == QrHostOptionKind.Interface).ToArray();
            Expect(rows.Select(option => option.Host).SequenceEqual(["192.168.1.5", "10.0.0.2", "172.17.1.2", "172.31.0.1"]),
                "QR groups retain the fallback order and the first address per adapter");
            Expect(OfflineQrCode.EncodeJoinUrl(rows[0].ToUri()).Payload == $"http://192.168.1.5:{port}/",
                "the default QR carries a private address and the listening port");

            // The addresses above are synthetic; drive the real listener over loopback with the host's own player.
            var browserUri = new Uri($"http://127.0.0.1:{port}/");
            Expect((await GetAsync(browserUri, "/")).StatusLine.Contains("200 OK", StringComparison.Ordinal),
                "a browser can load the hosted page");
            using (var socket = new ClientWebSocket())
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await socket.ConnectAsync(new UriBuilder(browserUri) { Scheme = "ws", Path = "/ws", Query = GatedQuery }.Uri, timeout.Token);
                _ = await ReadWsMessageAsync(socket, timeout.Token);
                var joined = await SendJoinAsync(socket, "fallback-join", "Alice").WaitAsync(timeout.Token);
                Expect(joined.GetProperty("session").GetProperty("playerId").GetString() == "Alice"
                    && !joined.TryGetProperty("joinRejection", out _), "the hosted browser join succeeds");
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
            }

            await services.StopDiscoveryServicesAsync();
            services.StartDiscoveryServices();
            await services.DiscoveryServicesReady;
            Expect(Warnings().Single().Id == warning.Id, "restarting discovery does not add a warning");
            Expect(registry.Dismiss(warning.Id), "the warning can be dismissed");
            await services.StopDiscoveryServicesAsync();
            services.StartDiscoveryServices();
            await services.DiscoveryServicesReady;
            Expect(Warnings().Length == 0, "a dismissed warning never returns");
        }
        finally
        {
            if (issueId is { } id) registry.Dismiss(id);
        }
    }
}
