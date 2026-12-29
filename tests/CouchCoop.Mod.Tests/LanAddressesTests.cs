using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using CouchCoop.Mod.HostUi;

// The library's published address cases, the machine's actual list, and the mDNS per-interface pick.
internal static class LanAddressesTests
{
    public static void Run()
    {
        HostLibraryTests.RequireBuiltLibrary();
        WithLibrary(1, () =>
        {
            SharedCasesAgree();
            PrintRealMachineRanking();
            VirtualAdapterTierAndDescription();
        });
        WithLibrary(1, () => MdnsPick("library"));
        WithLibrary(2, () => MdnsPick("unavailable"));
        Console.WriteLine("LanAddressesTests: ok");
    }

    private static void SharedCasesAgree()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "host-vectors", "adapters.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var cases = document.RootElement.GetProperty("cases").EnumerateObject().ToArray();
        Expect(cases.Length > 0, "the shared cases are there");

        foreach (var shared in cases)
        {
            LanAddressCandidate[] candidates = [.. shared.Value.GetProperty("adapters").EnumerateArray().Select(Candidate)];
            var updated = LanAddresses.Rank(candidates);
            var expected = shared.Value.GetProperty("expected").EnumerateArray().ToArray();
            Expect(updated.Select(candidate => candidate.Address.ToString())
                    .SequenceEqual(expected.Select(entry => entry.GetProperty("address").GetString())),
                $"{shared.Name}: the case's own order");
            Expect(updated.Select(candidate => candidate.Score)
                    .SequenceEqual(expected.Select(entry => (int?)entry.GetProperty("score").GetInt32())),
                $"{shared.Name}: the case's own scores");
            Expect(updated.Select(candidate => candidate.InterfaceName)
                    .SequenceEqual(expected.Select(entry => entry.GetProperty("adapter").GetString())),
                $"{shared.Name}: the case's adapters");
            for (var i = 0; i < updated.Count; i++)
            {
                var candidate = updated[i];
                var entry = expected[i];
                Expect(LanAddressFacts.IsEligible(candidate), $"{shared.Name}: eligible");
                Expect(LanAddressFacts.IsRfc1918(candidate.Address) == entry.GetProperty("private").GetBoolean(),
                    $"{shared.Name}: private address");
                Expect(LanAddressFacts.Describe(candidate).Contains($"score={entry.GetProperty("score").GetInt32()} ",
                    StringComparison.Ordinal), $"{shared.Name}: the log carries the library score");
            }
        }
    }

    private static void PrintRealMachineRanking()
    {
        var gathered = LanAddresses.Gather(Console.WriteLine);
        var ranked = LanAddresses.Rank(gathered);
        var reversed = LanAddresses.Rank(gathered.Reverse().ToArray());
        Console.WriteLine("  LAN address ranking on this machine:");
        for (var i = 0; i < ranked.Count; i++)
            Console.WriteLine($"    #{i} {LanAddressFacts.Describe(ranked[i])}");
        Expect(ranked.Count == gathered.Count && reversed.Count == gathered.Count, "reranking keeps all eligible addresses");
        Expect(gathered.FirstOrDefault()?.Score == ranked.FirstOrDefault()?.Score &&
            ranked.FirstOrDefault()?.Score == reversed.FirstOrDefault()?.Score,
            "the best score survives reversing enumeration order");
    }

    private static void VirtualAdapterTierAndDescription()
    {
        var vpn = new LanAddressCandidate("vpn", NetworkInterfaceType.Ethernet, OperationalStatus.Up,
            false, IPAddress.Parse("192.168.193.165"), PrefixOrigin.Manual, true, VirtualAdapterSignal.Description);
        var wifi = new LanAddressCandidate("wifi", NetworkInterfaceType.Wireless80211, OperationalStatus.Up,
            false, IPAddress.Parse("192.168.1.17"), PrefixOrigin.Dhcp, true);
        var ranked = LanAddresses.Rank([vpn, wifi]);
        Expect(ranked[0].InterfaceName == "wifi", "a gatewayed virtual adapter loses to Wi-Fi");
        Expect(LanAddressFacts.TierOf(ranked[1]) == 0, "a virtual adapter is tier 0 whatever type it reports");
        Expect(LanAddressFacts.Describe(ranked[1]).EndsWith("virtual=desc", StringComparison.Ordinal), "the log says why");
        Expect(LanAddressFacts.Describe(ranked[0]).EndsWith("virtual=0", StringComparison.Ordinal), "a real NIC logs virtual=0");
    }

    private static void MdnsPick(string code)
    {
        static LanAddressCandidate Nic(string address, PrefixOrigin origin, bool loopback = false)
            => new("eth0", loopback ? NetworkInterfaceType.Loopback : NetworkInterfaceType.Ethernet,
                OperationalStatus.Up, loopback, IPAddress.Parse(address), origin, HasIpv4Gateway: !loopback);

        var fixedFirst = MdnsResponder.PickInterfaceAddress(
            [Nic("192.168.1.10", PrefixOrigin.Manual), Nic("192.168.1.11", PrefixOrigin.Dhcp)]);
        Expect(fixedFirst?.Address.ToString() == "192.168.1.10", $"{code}: DHCP gives no advantage, got {fixedFirst}");

        var better = MdnsResponder.PickInterfaceAddress(
            [Nic("172.17.0.1", PrefixOrigin.Other), Nic("192.168.1.10", PrefixOrigin.Other)]);
        Expect(better?.Address.ToString() == "192.168.1.10", $"{code}: the better address still wins, got {better}");

        var loopback = MdnsResponder.PickInterfaceAddress([Nic("127.0.0.1", PrefixOrigin.Other, loopback: true)]);
        Expect(loopback is { IsLoopbackInterface: true } && IPAddress.IsLoopback(loopback.Address),
            $"{code}: the loopback interface keeps its address, got {loopback}");
        // An alias on the loopback interface is scored like any other address, which the library's `rank` cannot do.
        var alias = MdnsResponder.PickInterfaceAddress(
            [Nic("127.0.0.1", PrefixOrigin.Other, loopback: true), Nic("192.168.1.20", PrefixOrigin.Other, loopback: true)]);
        Expect(alias is { IsLoopbackInterface: true } && alias.Address.ToString() == "192.168.1.20",
            $"{code}: the better loopback alias wins, got {alias}");
        Expect(MdnsResponder.PickInterfaceAddress([]) is null, $"{code}: no address, no pick");
    }

    private static void WithLibrary(uint version, Action body)
    {
        var logs = new List<string>();
        var library = new HostLibrary(AppContext.BaseDirectory, logs.Add, version);
        using var scope = HostLibrary.UseForTest(library);
        try
        {
            Expect(library.Available == (version == 1), $"ABI={version}: {string.Join(" | ", logs)}");
            body();
        }
        finally { library.Release(); }
    }

    private static LanAddressCandidate Candidate(JsonElement adapter)
        => new(
            adapter.GetProperty("name").GetString()!,
            Enum.Parse<NetworkInterfaceType>(adapter.GetProperty("type").GetString()!),
            adapter.GetProperty("up").GetBoolean() ? OperationalStatus.Up : OperationalStatus.Down,
            adapter.GetProperty("loopback").GetBoolean(),
            IPAddress.Parse(adapter.GetProperty("address").GetString()!),
            Enum.Parse<PrefixOrigin>(adapter.GetProperty("origin").GetString()!),
            adapter.GetProperty("gateway").GetBoolean(),
            adapter.GetProperty("virtual").GetString() switch
            {
                "os" => VirtualAdapterSignal.OsFlags,
                "name" => VirtualAdapterSignal.Description,
                _ => VirtualAdapterSignal.None,
            });

    private static void Expect(bool condition, string because)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"LanAddressesTests failed: {because}");
        }
    }
}
