using CouchCoop.Mod.HostUi;

internal static class AdvertisedHostOverrideTests
{
    public static void Run()
    {
        OverrideAcceptsIpLiteralAndHostname();
        OverrideRejectsGarbage();
        Console.WriteLine("AdvertisedHostOverrideTests: ok");
    }

    private static void OverrideAcceptsIpLiteralAndHostname()
    {
        Expect(AdvertisedHostOverride.Validate("192.168.1.50") == "192.168.1.50", "an IPv4 literal is accepted");
        Expect(AdvertisedHostOverride.Validate("  192.168.1.50  ") == "192.168.1.50", "surrounding whitespace is trimmed");
        Expect(AdvertisedHostOverride.Validate("couch.local") == "couch.local", "a DNS hostname is accepted");
        Expect(AdvertisedHostOverride.Validate("[fd7a:115c:a1e0::1]") == "fd7a:115c:a1e0::1", "a bracketed IPv6 literal is unwrapped");
        // Deliberately allowed: an operator who WANTS the tunnel's address should be able to pin it.
        Expect(AdvertisedHostOverride.Validate("100.86.76.72") == "100.86.76.72", "the override can pin an address the ranker would demote");

        // The override wins over the ranking — verified through the real env var, restored afterwards.
        var previous = Environment.GetEnvironmentVariable(AdvertisedHostOverride.EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(AdvertisedHostOverride.EnvironmentVariable, "10.9.9.9");
            Expect(AdvertisedHostOverride.Read() == "10.9.9.9", "the env override is read back");
            Environment.SetEnvironmentVariable(AdvertisedHostOverride.EnvironmentVariable, "   ");
            Expect(AdvertisedHostOverride.Read() is null, "a blank env override is treated as unset");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AdvertisedHostOverride.EnvironmentVariable, previous);
        }
    }

    private static void OverrideRejectsGarbage()
    {
        foreach (var garbage in new[] { "0.0.0.0", "::", "http://192.168.1.50:13337/", "192.168.1.50:13337", "not a host", "999.999.999.999", "-leading-dash" })
        {
            var logs = new List<string>();
            var resolved = AdvertisedHostOverride.Validate(garbage, logs.Add);
            Expect(resolved is null, $"garbage override '{garbage}' is rejected (got {resolved ?? "null"})");
            Expect(logs.Count == 1, $"garbage override '{garbage}' logs exactly one line (got {logs.Count})");
        }

        var quietLogs = new List<string>();
        Expect(AdvertisedHostOverride.Validate(null, quietLogs.Add) is null, "an unset override yields null");
        Expect(quietLogs.Count == 0, "an unset override is silent — it is not an error");
    }

    private static void Expect(bool condition, string because)
    {
        if (!condition) throw new InvalidOperationException($"AdvertisedHostOverrideTests failed: {because}");
    }
}
