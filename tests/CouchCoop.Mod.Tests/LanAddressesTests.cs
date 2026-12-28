using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using CouchCoop.Mod.HostUi;

// The shared host library's address list against the mod's own (LanAddressRanking): the library's published cases,
// and the mDNS responder's per-interface pick. CompareThisPc is the console mode `host-addresses`; what it reads
// depends on the machine, so it is not part of the suite.
internal static class LanAddressesTests
{
    public static void Run()
    {
        HostLibraryTests.RequireBuiltLibrary();
        SharedCasesAgree();
        foreach (var setting in new[] { null, "off" })
        {
            WithLibrary(setting, () => MdnsPick(setting ?? "library"));
        }
        Console.WriteLine("LanAddressesTests: ok");
    }

    // Prints the mod's own list and the library's side by side; true when they are the same, line for line.
    public static bool CompareThisPc(TextWriter output)
    {
        var library = new HostLibrary(AppContext.BaseDirectory,
            Environment.GetEnvironmentVariable(HostLibrary.EnvironmentVariable), output.WriteLine);
        using var scope = HostLibrary.UseForTest(library);
        try
        {
            if (!library.Available)
            {
                output.WriteLine("host-addresses: there is no library list to compare");
                return false;
            }

            var old = Lines(LanAddressRanking.Rank(LanAddressRanking.GatherFromOs(output.WriteLine)));
            var updated = Lines(LanAddresses.Ranked(output.WriteLine));
            for (var index = 0; index < Math.Max(old.Length, updated.Length); index++)
            {
                var left = index < old.Length ? old[index] : "(none)";
                var right = index < updated.Length ? updated[index] : "(none)";
                output.WriteLine($"{(left == right ? "same  " : "DIFFER")} rank={index}");
                output.WriteLine($"  old {left}");
                output.WriteLine($"  new {right}");
            }

            var same = old.SequenceEqual(updated);
            output.WriteLine($"host-addresses: {(same ? "equal" : "DIFFERENT")} old={old.Length} new={updated.Length}");
            return same;
        }
        finally { library.Release(); }
    }

    // The library's cases through `rank` and through the old code: the same order, scores and log lines.
    private static void SharedCasesAgree()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "host-vectors", "adapters.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var cases = document.RootElement.GetProperty("cases").EnumerateObject().ToArray();
        Expect(cases.Length > 0, "the shared cases are there");

        WithLibrary(null, () =>
        {
            foreach (var shared in cases)
            {
                LanAddressCandidate[] candidates = [.. shared.Value.GetProperty("adapters").EnumerateArray().Select(Candidate)];
                var request = LanAddresses.RankRequest(candidates);
                Expect(HostLibrary.Current.TryCall(request, out var response), "the library answers");

                using var answer = JsonDocument.Parse(response);
                var scores = answer.RootElement.GetProperty("addresses").EnumerateArray()
                    .Select(entry => entry.GetProperty("score").GetInt32()).ToArray();
                var old = LanAddressRanking.Rank(candidates);
                var updated = LanAddresses.Rank(candidates);
                var expected = shared.Value.GetProperty("expected").EnumerateArray()
                    .Select(entry => entry.GetProperty("address").GetString()).ToArray();

                Expect(updated.Select(candidate => candidate.Address.ToString()).SequenceEqual(expected),
                    $"{shared.Name}: the case's own order");
                Expect(scores.SequenceEqual(old.Select(LanAddressRanking.ScoreOf)),
                    $"{shared.Name}: the library's scores {string.Join(",", scores)} are the old ones "
                        + string.Join(",", old.Select(LanAddressRanking.ScoreOf)));
                Expect(Lines(old).SequenceEqual(Lines(updated)),
                    $"{shared.Name}: the same log lines\nold {string.Join("\n    ", Lines(old))}"
                        + $"\nnew {string.Join("\n    ", Lines(updated))}");
            }
        });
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

    private static void WithLibrary(string? setting, Action body)
    {
        var logs = new List<string>();
        var library = new HostLibrary(AppContext.BaseDirectory, setting, logs.Add);
        using var scope = HostLibrary.UseForTest(library);
        try
        {
            Expect(library.Available == (setting is null), $"setting={setting}: {string.Join(" | ", logs)}");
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

    private static string[] Lines(IReadOnlyList<LanAddressCandidate> ranked)
        => [.. ranked.Select(LanAddressRanking.Describe)];

    private static void Expect(bool condition, string because)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"LanAddressesTests failed: {because}");
        }
    }
}
