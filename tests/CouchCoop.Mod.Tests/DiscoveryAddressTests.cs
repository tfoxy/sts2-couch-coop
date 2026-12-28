using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using CouchCoop.MirrorProtocol.Discovery;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Runtime;
using CouchHost;

internal static class DiscoveryAddressTests
{
    private const string First = "192.168.1.5";
    private const string Second = "10.0.0.3";
    private const string Fallback = CouchCoopHostUiServices.DiscoveryFallbackHost;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(2);

    public static async Task RunAsync()
    {
        var previous = Environment.GetEnvironmentVariable(LanAddressRanking.AdvertisedHostEnvironmentVariable);
        var cacheRoot = Environment.GetEnvironmentVariable("COUCHCOOP_CACHE_ROOT");
        var root = Directory.CreateTempSubdirectory("couch-discovery-address-").FullName;
        try
        {
            if (cacheRoot is null)
                Environment.SetEnvironmentVariable("COUCHCOOP_CACHE_ROOT", Path.Combine(root, "cache"));
            Environment.SetEnvironmentVariable(LanAddressRanking.AdvertisedHostEnvironmentVariable, null);
            foreach (var setting in new[] { null, "off" })
            {
                var library = new HostLibrary(AppContext.BaseDirectory, setting, _ => { });
                using var scope = HostLibrary.UseForTest(library);
                try
                {
                    Expect(library.Available == (setting is null), "the intended reply path is used");
                    if (library.Available) DelayedAnnouncerDoesNotLeaveRepliesStale(root);
                    await WildcardRefreshes(root);
                    await WildcardStartsWithoutAnAddress(root);
                    await FixedAddressNeverReads(root, IPAddress.Loopback, Fallback);
                    Environment.SetEnvironmentVariable(LanAddressRanking.AdvertisedHostEnvironmentVariable, First);
                    await FixedAddressNeverReads(root, IPAddress.Any, First);
                    await FixedAddressNeverReads(root, IPAddress.Loopback, First);
                    Environment.SetEnvironmentVariable(LanAddressRanking.AdvertisedHostEnvironmentVariable, null);
                }
                finally { library.Release(); }
            }
            await ConcurrentRequestsShareReading();
        }
        finally
        {
            Environment.SetEnvironmentVariable(LanAddressRanking.AdvertisedHostEnvironmentVariable, previous);
            Environment.SetEnvironmentVariable("COUCHCOOP_CACHE_ROOT", cacheRoot);
            Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("DiscoveryAddressTests: ok (library and mod reply paths)");
    }

    private static async Task WildcardRefreshes(string root)
    {
        var fixture = new Fixture(root, IPAddress.Any);
        await using var services = fixture.Services;
        fixture.Candidates = [Candidate(First), Candidate(Second)];
        // The game calls StartAsync synchronously from its own thread. Even the seed reading runs off it.
        var snapshot = await Task.Factory.StartNew(() =>
        {
            var caller = Environment.CurrentManagedThreadId;
            var started = services.StartAsync().GetAwaiter().GetResult();
            Expect(fixture.LastReaderThreadId != caller, "startup reads off the calling thread");
            return started;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Expect(snapshot.JoinBaseUri?.Host == First && fixture.Reads == 1, "startup picks the first ranked address");
        fixture.ExpectLogs(RankLog(0, First), RankLog(1, Second));

        fixture.Candidates = [Candidate(Second), Candidate(First)];
        services.StartDiscoveryServices();
        await fixture.Probe(First);
        fixture.Time.Advance(TimeSpan.FromMilliseconds(1999));
        for (var index = 0; index < 32; index++) await fixture.Probe(First);
        Expect(fixture.Reads == 1, "all probes inside two seconds reuse the startup reading");
        fixture.ExpectLogs(RankLog(0, First), RankLog(1, Second));

        fixture.Time.Advance(TimeSpan.FromMilliseconds(1));
        await fixture.Probe(Second);
        Expect(fixture.Reads == 2 && fixture.LastReaderThread == "couchcoop-udp-receive",
            "an expired reading is refreshed on the UDP thread");
        fixture.ExpectLogs(RankLog(0, First), RankLog(1, Second), RankLog(0, Second), RankLog(1, First));

        fixture.Candidates = [Candidate(Second)];
        fixture.Time.Advance(Lifetime);
        await fixture.Probe(Second);
        Expect(fixture.Reads == 3, "an unchanged choice still refreshes after two seconds");
        fixture.ExpectLogs(RankLog(0, First), RankLog(1, Second), RankLog(0, Second), RankLog(1, First));

        fixture.Candidates = [];
        fixture.Time.Advance(Lifetime);
        await fixture.Probe(Fallback);
        fixture.ExpectLogs(RankLog(0, First), RankLog(1, Second), RankLog(0, Second), RankLog(1, First),
            "lan-address none found");
        fixture.Time.Advance(Lifetime);
        await fixture.Probe(Fallback);
        Expect(fixture.Reads == 5, "empty readings expire too");
        fixture.ExpectLogs(RankLog(0, First), RankLog(1, Second), RankLog(0, Second), RankLog(1, First),
            "lan-address none found");
    }

    private static async Task WildcardStartsWithoutAnAddress(string root)
    {
        var fixture = new Fixture(root, IPAddress.Any);
        await using var services = fixture.Services;
        var snapshot = await services.StartAsync();
        Expect(snapshot.JoinBaseUri is null && fixture.Reads == 1, "startup without an address has no join URI");
        fixture.ExpectLogs("lan-address none found");
        fixture.Time.Advance(Lifetime);
        services.StartDiscoveryServices();
        Expect(fixture.Reads == 1, "deferred discovery startup does not refresh on its caller's thread");
        await fixture.Probe(Fallback);

        fixture.Candidates = [Candidate(First)];
        fixture.Time.Advance(Lifetime);
        await fixture.Probe(First);
        fixture.ExpectLogs("lan-address none found", RankLog(0, First));

        fixture.Failed = true;
        fixture.Time.Advance(Lifetime);
        await fixture.Probe(Fallback);
        fixture.ExpectLogs("lan-address none found", RankLog(0, First),
            "lan-address enumeration failed detail=NetworkInformationException", "lan-address none found");
        await fixture.Probe(Fallback);
        Expect(fixture.Reads == 4, "another probe reuses a failed reading");
        fixture.Time.Advance(Lifetime);
        await fixture.Probe(Fallback);
        Expect(fixture.Reads == 5, "a failure expires after two seconds just like an empty reading");
        fixture.ExpectLogs("lan-address none found", RankLog(0, First),
            "lan-address enumeration failed detail=NetworkInformationException", "lan-address none found");
    }

    private static async Task FixedAddressNeverReads(string root, IPAddress bindAddress, string expected)
    {
        var fixture = new Fixture(root, bindAddress);
        await using var services = fixture.Services;
        fixture.Candidates = [Candidate(Second)];
        Expect((await services.StartAsync()).JoinBaseUri?.Host == expected, "startup uses the fixed address");
        fixture.Time.Advance(Lifetime);
        services.StartDiscoveryServices();
        await fixture.Probe(expected);
        fixture.Time.Advance(Lifetime);
        await fixture.Probe(expected);
        Expect(fixture.Reads == 0, "neither startup nor expired probes read adapters for a fixed address");
        if (expected == First)
            fixture.ExpectLogs($"advertised-host override host={First} source={LanAddressRanking.AdvertisedHostEnvironmentVariable}");
        else
            fixture.ExpectLogs();
    }

    private static async Task ConcurrentRequestsShareReading()
    {
        var time = new FakeTime();
        var reads = 0;
        var host = First;
        var address = new DiscoveryAddress(new Uri("http://0.0.0.0:13337/"), null, _ =>
        {
            Interlocked.Increment(ref reads);
            return [Candidate(host)];
        }, time, _ => { });
        Expect(address.JoinBaseUri()?.Host == First && reads == 1, "concurrent case has a startup reading");
        time.Advance(Lifetime);
        host = Second;
        using var barrier = new Barrier(2);
        Task<HostDiscoveryReply> Ask() => Task.Factory.StartNew(() =>
        {
            Expect(barrier.SignalAndWait(TimeSpan.FromSeconds(5)), "both callers reached the expired cache");
            return address.Reply();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var replies = await Task.WhenAll(Ask(), Ask());
        Expect(replies.All(reply => reply.Host == Second) && reads == 2, "two callers share one new reading");
    }

    private static void DelayedAnnouncerDoesNotLeaveRepliesStale(string root)
    {
        var time = new FakeTime();
        var host = First;
        var address = new DiscoveryAddress(new Uri("http://0.0.0.0:13337/"), null,
            _ => [Candidate(host)], time, _ => { });
        var staleConfigure = HostDiscoveryResponder.ConfigureRequest(address.Reply(), root);
        using var announcer = HostAnnouncer.FromLibrary()!;

        time.Advance(Lifetime);
        host = Second;
        HostDiscoveryReply? Probe() => HostDiscovery.TryDecodeReply(
            HostDiscoveryResponder.CreateReply(HostDiscovery.EncodeProbe(), address.Reply, root)!);
        Expect(Probe()?.Host == Second, "the probe tells the library the new address");
        Expect(announcer.Configure(staleConfigure, out _) == Status.Ok, "the delayed announcer configures the old facts");
        Expect(Probe()?.Host == Second, "the next probe restores the current facts before replying");
    }

    private static LanAddressCandidate Candidate(string host) => new("test-adapter", NetworkInterfaceType.Ethernet,
        OperationalStatus.Up, false, IPAddress.Parse(host), PrefixOrigin.Dhcp, true);

    private static string RankLog(int rank, string host) => $"lan-address candidate rank={rank} {LanAddressRanking.Describe(Candidate(host))}";

    private sealed class Fixture
    {
        private readonly ConcurrentQueue<string> _logs = new();
        private int _reads;
        private readonly int _port;
        public volatile IReadOnlyList<LanAddressCandidate> Candidates = [];
        public volatile bool Failed;
        public volatile string? LastReaderThread;
        public volatile int LastReaderThreadId;
        public int Reads => Volatile.Read(ref _reads);
        public FakeTime Time { get; } = new();
        public CouchCoopHostUiServices Services { get; }

        public Fixture(string root, IPAddress bindAddress)
        {
            _port = TestPorts.ReserveEphemeralPort(bindAddress);
            var stub = new AssetCacheTokenEnvelopeTests.StubRuntime("discovery-address-test");
            var runtime = new CouchCoopRuntimeHost(new CouchCoopRuntimeDependencies(
                stub, stub, stub, stub, stub, stub, stub, stub, stub), _ => { });
            Services = new CouchCoopHostUiServices(runtime, root, bindAddress, _port, _logs.Enqueue,
                deferDiscoveryServices: true)
            {
                LanRtcEnabled = false,
                ReadRankedAddresses = _ =>
                {
                    Interlocked.Increment(ref _reads);
                    LastReaderThread = Thread.CurrentThread.Name;
                    LastReaderThreadId = Environment.CurrentManagedThreadId;
                    if (Failed) throw new NetworkInformationException();
                    return Candidates;
                },
                AddressTime = Time,
            };
        }

        public async Task Probe(string expected)
        {
            using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            await client.SendAsync(HostDiscovery.EncodeProbe(), new IPEndPoint(IPAddress.Loopback, _port));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await client.ReceiveAsync(timeout.Token);
            var reply = HostDiscovery.TryDecodeReply(response.Buffer);
            Expect(reply?.Host == expected && reply.Port == _port && reply.Url == $"http://{expected}:{_port}/",
                $"probe names {expected} in both host and URL, got {reply}");
        }

        public void ExpectLogs(params string[] expected)
        {
            var actual = _logs.Where(message => message.StartsWith("lan-address ", StringComparison.Ordinal)
                || message.StartsWith("advertised-host ", StringComparison.Ordinal)).ToArray();
            Expect(actual.SequenceEqual(expected), $"address logs: {string.Join(" | ", actual)}");
        }
    }

    private sealed class FakeTime : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public void Advance(TimeSpan delta) => Interlocked.Add(ref _timestamp, delta.Ticks);
    }

    private static void Expect(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException($"DiscoveryAddressTests failed: {label}");
    }
}
