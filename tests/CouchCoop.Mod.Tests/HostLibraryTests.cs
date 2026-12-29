using System.Net;
using System.Net.NetworkInformation;
using CouchCoop.Mod.HostUi;

// Where the host library is looked for, the manual-join fallback, and that the handle is given back. The library is the real one, which this
// project's build puts beside the test assembly.
internal static class HostLibraryTests
{
    // The library this project's build put beside the tests. Every suite that runs on it asks here first.
    public static string RequireBuiltLibrary()
    {
        var built = HostLibrary.LibraryPath(AppContext.BaseDirectory);
        Expect(!OperatingSystem.IsWindows(),
            "this project builds no host library on Windows, so these tests need Linux or macOS");
        Expect(File.Exists(built), $"this project's build put the library at {built}");
        return built;
    }

    public static void Run()
    {
        var built = RequireBuiltLibrary();

        var temp = Directory.CreateTempSubdirectory("couch-host-tests-").FullName;
        var cache = Environment.GetEnvironmentVariable("COUCHCOOP_CACHE_ROOT");
        var mdns = Environment.GetEnvironmentVariable("COUCHCOOP_MDNS_RESPONDER");
        var advertised = Environment.GetEnvironmentVariable(AdvertisedHostOverride.EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("COUCHCOOP_CACHE_ROOT", Path.Combine(temp, "cache"));
            Environment.SetEnvironmentVariable("COUCHCOOP_MDNS_RESPONDER", "0");
            Environment.SetEnvironmentVariable(AdvertisedHostOverride.EnvironmentVariable, null);
            BothLayouts(built, temp);
            UnavailableLibraryKeepsManualJoin(built, temp);
            GivenBackAtShutdown();
        }
        finally
        {
            Environment.SetEnvironmentVariable("COUCHCOOP_CACHE_ROOT", cache);
            Environment.SetEnvironmentVariable("COUCHCOOP_MDNS_RESPONDER", mdns);
            Environment.SetEnvironmentVariable(AdvertisedHostOverride.EnvironmentVariable, advertised);
            try { Directory.Delete(temp, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Windows keeps a loaded library file; the OS clears the temporary folder.
            }
        }

        Console.WriteLine("HostLibraryTests: ok");
    }

    private static void BothLayouts(string built, string temp)
    {
        var root = Path.Combine(temp, "payload");
        Install(built, root);

        foreach (var assemblyDirectory in new[] { root, Path.Combine(root, "lanes", "v0.111.1") })
        {
            var logs = new List<string>();
            var library = new HostLibrary(assemblyDirectory, logs.Add);
            Expect(HostLibrary.LibraryPath(assemblyDirectory) == HostLibrary.LibraryPath(root),
                $"a release lane looks below the payload root: {assemblyDirectory}");
            Expect(library.Available, $"loads from {assemblyDirectory}: {string.Join(" | ", logs)}");
            Expect(library.TryCall("""{"addresses":{}}""", out var response), "and answers");
            Expect(response.StartsWith("""{"addresses":""", StringComparison.Ordinal), $"with addresses: {response}");
            Expect(logs.Count == 1 && logs[0].StartsWith("host-library loaded abi=1 ", StringComparison.Ordinal),
                $"logs the load once: {string.Join(" | ", logs)}");
            library.Release();
        }
    }

    private static void UnavailableLibraryKeepsManualJoin(string built, string temp)
    {
        var empty = Path.Combine(temp, "empty");
        Directory.CreateDirectory(empty);
        ExpectFallback(new HostSetup(empty, 1), "reason=missing");

        var junk = Path.Combine(temp, "junk");
        var junkPath = HostLibrary.LibraryPath(junk);
        Directory.CreateDirectory(Path.GetDirectoryName(junkPath)!);
        File.WriteAllText(junkPath, "this is not a library\n");
        ExpectFallback(new HostSetup(junk, 1), "reason=load-failed");

        var good = Path.Combine(temp, "abi");
        Install(built, good);
        ExpectFallback(new HostSetup(good, 2), "reason=abi-version library=1 mod=2");
    }

    private sealed record HostSetup(string Directory, uint Abi);

    private static void ExpectFallback(HostSetup setup, string reason)
    {
        var logs = new List<string>();
        var library = new HostLibrary(setup.Directory, logs.Add, setup.Abi);
        using var scope = HostLibrary.UseForTest(library);
        Expect(!library.Available, $"{reason}: the library is unavailable");
        Expect(!library.TryCall("""{"addresses":{}}""", out var response) && response.Length == 0,
            $"{reason}: no call reaches a library");
        var candidates = FallbackOrder();
        BrowserServerRouteTests.AssertFallbackHostAsync(candidates, logs.Single()).GetAwaiter().GetResult();
        Console.WriteLine($"HostLibraryTests: {reason} fallback joined");
        library.Release();
        Expect(!library.Available && !library.Holding, $"{reason}: the decision stands");
        Expect(logs.Count == 1 && logs[0].Contains(reason, StringComparison.Ordinal),
            $"{reason}: logged once, got: {string.Join(" | ", logs)}");
    }

    private static IReadOnlyList<LanAddressCandidate> FallbackOrder()
    {
        static LanAddressCandidate Nic(string name, string address, bool gateway,
            NetworkInterfaceType type = NetworkInterfaceType.Ethernet, OperationalStatus status = OperationalStatus.Up,
            bool loopback = false, PrefixOrigin origin = PrefixOrigin.Other)
            => new(name, type, status, loopback, IPAddress.Parse(address), origin, gateway);

        LanAddressCandidate[] candidates =
        [
            Nic("no-gateway", "172.17.1.2", false),
            Nic("wifi", "192.168.1.5", true, NetworkInterfaceType.Wireless80211),
            Nic("wired", "10.0.0.2", true, origin: PrefixOrigin.Dhcp),
            Nic("wifi", "192.168.1.6", true, NetworkInterfaceType.Wireless80211, origin: PrefixOrigin.Dhcp),
            Nic("other", "172.31.0.1", false),
            Nic("public", "8.8.8.8", true),
            Nic("cgnat", "100.64.0.1", true),
            Nic("link-local", "169.254.1.1", true),
            Nic("down", "10.0.0.3", true, status: OperationalStatus.Down),
            Nic("lo", "10.0.0.4", true, loopback: true),
            Nic("loopback-type", "10.0.0.5", true, NetworkInterfaceType.Loopback),
            Nic("loopback-ip", "127.0.0.1", true),
            Nic("ipv6", "fd00::1", true),
            Nic("wildcard", "0.0.0.0", true),
            Nic("outside-private", "172.32.0.1", true),
        ];
        var ranked = LanAddresses.Rank(candidates);
        Expect(ranked.Select(candidate => candidate.Address.ToString()).SequenceEqual(
            ["192.168.1.5", "10.0.0.2", "192.168.1.6", "172.17.1.2", "172.31.0.1"]),
            "only private IPv4 on up, non-loopback adapters, with gateway first and stable ties");
        Expect(ranked.All(candidate => LanAddressFacts.Describe(candidate).Contains("score=0 ", StringComparison.Ordinal)),
            "the fallback gives no ranking score");

        var logs = new List<string>();
        Expect(LanAddresses.GatherFallback(logs.Add, () => throw new NetworkInformationException()).Count == 0
            && logs.Count == 1 && logs[0].StartsWith("lan-address enumeration failed", StringComparison.Ordinal),
            "a failed adapter enumeration is empty and logs once");
        logs.Clear();
        Expect(LanAddresses.GatherFallback(logs.Add, () => [new FailingAdapter()]).Count == 0
            && logs.Count == 1 && logs[0].StartsWith("lan-address interface skipped", StringComparison.Ordinal),
            "a failing adapter is skipped with a log entry");
        var gathered = LanAddresses.Gather();
        Expect(gathered.All(candidate => LanAddressFacts.IsEligible(candidate) && LanAddressFacts.IsRfc1918(candidate.Address)),
            "the actual fallback reading offers only eligible private addresses");
        Expect(gathered.SequenceEqual(gathered.OrderByDescending(candidate => candidate.HasIpv4Gateway)),
            "the actual reading also prefers a gateway");
        return ranked;
    }

    private sealed class FailingAdapter : NetworkInterface
    {
        public override OperationalStatus OperationalStatus => OperationalStatus.Up;
        public override NetworkInterfaceType NetworkInterfaceType => NetworkInterfaceType.Ethernet;
        public override IPInterfaceProperties GetIPProperties() => throw new NetworkInformationException();
    }

    private static void GivenBackAtShutdown()
    {
        var library = new HostLibrary(AppContext.BaseDirectory, _ => { });
        Expect(library.Available && library.Holding, "holds a handle from the first use");
        library.Release();
        Expect(!library.Holding, "release gives it back");
        Expect(library.TryCall("""{"addresses":{}}""", out var response) && response.Length > 0,
            "a later use takes a new handle from the same library");
        library.Release();

        // Shutdown() itself calls into the engine, so it cannot run here: that it releases is read from the source.
        var shutdown = File.ReadAllText(Path.Combine(RepoRoot(), "src", "CouchCoop.Mod", "CouchCoopMod.cs"));
        shutdown = shutdown[shutdown.IndexOf("public static void Shutdown()", StringComparison.Ordinal)..];
        shutdown = shutdown[..shutdown.IndexOf("\n    }", StringComparison.Ordinal)];
        Expect(shutdown.Contains("HostLibrary.Current.Release();", StringComparison.Ordinal),
            "the mod's shutdown gives the handle back");
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CouchCoop.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("HostLibraryTests: no repository root");
    }

    private static void Install(string built, string payloadRoot)
    {
        var path = HostLibrary.LibraryPath(payloadRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(built, path, overwrite: true);
    }

    private static void Expect(bool condition, string because)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"HostLibraryTests failed: {because}");
        }
    }
}
