using System.Diagnostics;
using System.Text.Json;
using CouchCoop.Mod.HostUi;
using CouchHost;

internal static class HostFirewallTests
{
    public static void Run() => Run(requireLibrary: false);

    public static void Run(bool requireLibrary)
    {
        TheSwitchReaderHandlesUnsetOffAndGarbage();
        TheRealLibraryReadsOnWindows(requireLibrary);
        Console.WriteLine("HostFirewallTests: ok");
    }

    private static void TheSwitchReaderHandlesUnsetOffAndGarbage()
    {
        Expect(HostFirewall.IsEnabled(null), "unset runs the probe");
        Expect(HostFirewall.IsEnabled("  "), "blank runs the probe");
        Expect(!HostFirewall.IsEnabled("off"), "off switches it off");
        Expect(!HostFirewall.IsEnabled("FALSE"), "false switches it off, case-insensitively");
        Expect(!HostFirewall.IsEnabled("no"), "no switches it off");
        Expect(!HostFirewall.IsEnabled("0"), "0 switches it off");
        Expect(!HostFirewall.IsEnabled("-3"), "a negative number switches it off");
        Expect(HostFirewall.IsEnabled("1"), "a positive number leaves it on");

        // Same rule as the watch's own threshold reader: a typo must not silently delete a diagnostic.
        Expect(HostFirewall.IsEnabled("yes please"), "garbage leaves it on rather than switching it off");
    }

    // On Windows, supply the built couch-host/windows/couch_host.dll beside this test assembly.
    // This is a read-only smoke test of the installed Windows firewall query.
    private static void TheRealLibraryReadsOnWindows(bool requireLibrary)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("HostFirewallTests: real firewall reading skipped (Windows only)");
            return;
        }

        var path = HostLibrary.LibraryPath(AppContext.BaseDirectory);
        if (!File.Exists(path))
        {
            Expect(!requireLibrary, $"real library required at {path}");
            Console.WriteLine($"HostFirewallTests: real firewall reading skipped (missing library at {path})");
            return;
        }

        var directory = Directory.CreateTempSubdirectory("couch-host-firewall-");
        var library = new HostLibrary(AppContext.BaseDirectory, Console.WriteLine);
        try
        {
            using var session = library.AcquireOwn() ?? throw new InvalidOperationException("HostFirewallTests: real library required");
            Expect(session.Start() == Status.Ok, "start the library");
            try
            {
                var configure = JsonSerializer.Serialize(new
                {
                    configure = new
                    {
                        name = "firewall test", host = "127.0.0.1", port = 13337,
                        executable = Environment.ProcessPath!, settings_dir = directory.FullName, firewall = true,
                    },
                });
                Expect(session.Call(configure, out _) == Status.Ok, "configure the executable for the read");

                var elapsed = Stopwatch.StartNew();
                Expect(session.Call("""{"firewall":"read"}""", out _) == Status.Ok, "request the reading");
                var limit = TimeSpan.FromSeconds(75);
                while (true)
                {
                    Expect(session.Poll(out _) == Status.Ok, "take the change notification");
                    Expect(session.Call("""{"state":{}}""", out var response) == Status.Ok, "read the state");
                    using var state = JsonDocument.Parse(response);
                    var firewall = state.RootElement.GetProperty("firewall");
                    if (firewall.GetProperty("busy").GetString() == "")
                    {
                        Expect(elapsed.Elapsed < limit, "the reading completes within 75 seconds");
                        var verdict = firewall.GetProperty("verdict").GetString();
                        Expect(verdict is "blocked" or "not_allowed" or "managed" or "allowed", $"known verdict: {verdict}");
                        break;
                    }

                    var remaining = limit - elapsed.Elapsed;
                    Expect(remaining > TimeSpan.Zero, "the reading completes within 75 seconds");
                    Expect(session.Wait((uint)Math.Ceiling(remaining.TotalMilliseconds)) == Status.Ok, "wait for the reading");
                }
            }
            finally { session.Stop(); }
        }
        finally
        {
            library.Release();
            directory.Delete(recursive: true);
        }
    }

    private static void Expect(bool condition, string because)
    {
        if (!condition) throw new InvalidOperationException($"HostFirewallTests failed: {because}");
    }
}
