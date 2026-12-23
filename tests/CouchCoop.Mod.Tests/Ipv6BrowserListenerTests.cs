using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;

internal static class Ipv6BrowserListenerTests
{
    // Browser hosts own process-wide subscriptions. Keep this transport fixture separate from
    // the full runner's assertions about which game observers are currently attached.
    public static async Task RunInFreshProcessAsync()
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add(typeof(Ipv6BrowserListenerTests).Assembly.Location);
        start.ArgumentList.Add("ipv6");
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start IPv6 tests.");
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45)); }
        catch
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            throw;
        }
        Expect(child.ExitCode == 0, "IPv6 tests pass in a separate managed process");
    }

    public static async Task RunAsync()
    {
        if (!Socket.OSSupportsIPv6)
        {
            Console.WriteLine("Ipv6BrowserListenerTests: skipped (OS has no IPv6 support)");
            return;
        }

        foreach (var wildcard in new[] { IPAddress.Any, IPAddress.IPv6Any })
        {
            await GuardAcceptsBothFamilies(wildcard);
            await StandaloneServesBothFamilies(wildcard);
            await HotHostServesBothFamilies(wildcard);
        }
        await ExplicitBindingsStayInTheirAddressFamily();
        Console.WriteLine("Ipv6BrowserListenerTests: ok");
    }

    private static async Task GuardAcceptsBothFamilies(IPAddress wildcard)
    {
        using var listener = HeadlessSeatPortGuard.Bind(wildcard, 0, false, CancellationToken.None);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            var accept = listener.AcceptTcpClientAsync();
            using var client = new TcpClient(address.AddressFamily);
            await client.ConnectAsync(address, port).WaitAsync(TimeSpan.FromSeconds(5));
            using var accepted = await accept.WaitAsync(TimeSpan.FromSeconds(5));
            Expect(accepted.Connected, "the direct-seat listener accepts both loopback families");
        }

        try
        {
            using var conflicting = HeadlessSeatPortGuard.Bind(wildcard, port, true, CancellationToken.None);
            throw new InvalidOperationException("An occupied exact seat port must fail.");
        }
        catch (SeatPortUnavailableException) { }
    }

    private static async Task StandaloneServesBothFamilies(IPAddress wildcard)
    {
        using var root = new TempRoot();
        var source = new BrowserServerRouteTests.RecordingSpirectlRuntime();
        using var runtime = RuntimeFor(source);
        await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
            new SpirectlAssetHttpAdapter(source.Assets, runtime), bindAddress: wildcard,
            preferredPort: 0, resourceCacheRoot: root.Path, log: _ => { });
        var uri = await server.StartAsync();
        await AssertHttp(uri.Port);
    }

    private static async Task HotHostServesBothFamilies(IPAddress wildcard)
    {
        using var root = new TempRoot();
        using var runtime = RuntimeFor(new BrowserServerRouteTests.RecordingSpirectlRuntime());
        await using var host = new HotReloadableBrowserServerHost(runtime, root.Path, wildcard,
            TestPorts.ReserveEphemeralPort(), resourceCacheRoot: root.Path, log: _ => { });
        var uri = await host.StartAsync();
        await AssertHttp(uri.Port);
    }

    private static async Task ExplicitBindingsStayInTheirAddressFamily()
    {
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            using var listener = BrowserTcpListener.Create(address, 0);
            listener.Start();
            Expect(((IPEndPoint)listener.LocalEndpoint).Address.Equals(address),
                "an explicit binding retains its address");
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
                Expect(!listener.Server.DualMode, "explicit IPv6 bindings do not enable IPv4");
        }

        using var root = new TempRoot();
        var source = new BrowserServerRouteTests.RecordingSpirectlRuntime();
        using var runtime = RuntimeFor(source);
        await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
            new SpirectlAssetHttpAdapter(source.Assets, runtime), bindAddress: IPAddress.IPv6Loopback,
            preferredPort: 0, resourceCacheRoot: root.Path, log: _ => { });
        var uri = await server.StartAsync();
        Expect(uri.AbsoluteUri.StartsWith("http://[::1]:", StringComparison.Ordinal),
            "an explicit IPv6 BaseUri has a bracketed authority");
        using var client = HttpClient();
        Expect(await client.GetStringAsync(uri) == "ipv6-browser-test", "explicit IPv6 serves HTTP");
    }

    private static CouchCoopRuntimeHost RuntimeFor(BrowserServerRouteTests.RecordingSpirectlRuntime source)
        => new(new CouchCoopRuntimeDependencies(source, source, source, source, source, source, source, source, source),
            _ => { });

    private static HttpClient HttpClient()
        => new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };

    private static async Task AssertHttp(int port)
    {
        using var client = HttpClient();
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            var uri = new UriBuilder("http", address.ToString(), port).Uri;
            Expect(await client.GetStringAsync(uri) == "ipv6-browser-test",
                "the same browser port serves HTTP over IPv4 and IPv6");
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class TempRoot : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "couchcoop-ipv6-" + Guid.NewGuid().ToString("N"));
        public TempRoot()
        {
            Directory.CreateDirectory(Path);
            File.WriteAllText(System.IO.Path.Combine(Path, "index.html"), "ipv6-browser-test");
        }
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
