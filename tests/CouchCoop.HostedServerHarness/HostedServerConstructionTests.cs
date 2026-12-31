using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;

internal static class HostedServerConstructionTests
{
    public static async Task RunAsync()
    {
        var assertions = 0;
        void AssertGameFree()
        {
            AssertGodotNotLoaded();
            assertions++;
        }

        AssertGameFree();
        // Use the default demand reporter, including overlapping server generations and their zero-demand
        // teardown. Construction, preference changes and lifecycle calls must leave engine state uninitialized.
        var report = RootWindowEmbeddingGuard.CreateBrowserDemandReporter();
        await using (var first = NewServer())
        await using (var second = NewServer())
        {
            AssertGameFree();
            await first.StartAsync();
            await second.StartAsync();
            AssertGameFree();
            report(1, 1);
            SetCapturePreferences(true);
            AssertGameFree();

            // Exercise registration's subscription and observer refresh without needing a game or a socket peer.
            InvokeConnectionLifecycle(first, "RegisterConnection");
            AssertGameFree();
            InvokeConnectionLifecycle(first, "UnregisterConnection");
            AssertGameFree();

            SetCapturePreferences(false);
            report(0, long.MaxValue);
            AssertGameFree();
            await first.StopAsync();
            await second.StopAsync();
            AssertGameFree();
            await first.StartAsync();
            await first.StopAsync();
            AssertGameFree();
        }
        AssertGameFree();
        Console.WriteLine($"hosted server construction: 1 test, {assertions} assertions passed");

        await AssertGameFreeSessionsAsync();
        Console.WriteLine("hosted server WebSocket sessions: 1 test, 3 assertions passed");

        await AssertGameFreePackRoutesAsync();
        Console.WriteLine("hosted server client pack: 1 test, 5 assertions passed");
    }

    private static async Task AssertGameFreePackRoutesAsync()
    {
        var packRoot = Directory.CreateTempSubdirectory("couchcoop-harness-pack-");
        try
        {
            const string manifest = "{\"fixture\":true}";
            var packName = new string('a', 64) + ".pck";
            byte[] pack = [0, 128, 255];
            var oldManifest = Path.Combine(packRoot.FullName, "manifest.json");
            await File.WriteAllTextAsync(oldManifest, manifest);
            await File.WriteAllBytesAsync(Path.Combine(packRoot.FullName, packName), pack);
            await using var server = new CouchCoopBrowserServer(
                new StaticSpaFileProvider(AppContext.BaseDirectory), new FakeAssetAdapter(),
                preferredPort: 0, clientPackRoot: packRoot.FullName);
            using var http = new HttpClient { BaseAddress = await server.StartAsync(), Timeout = TimeSpan.FromSeconds(5) };
            using var oldName = await http.GetAsync("/client-pack/manifest.json");
            if (oldName.StatusCode != HttpStatusCode.NotFound)
                throw new InvalidOperationException("The JSON-suffixed manifest on disk must return 404.");
            File.Delete(oldManifest);
            await File.WriteAllTextAsync(Path.Combine(packRoot.FullName, "manifest"), manifest);
            if (await http.GetStringAsync("/client-pack/manifest.json") != manifest)
                throw new InvalidOperationException("Expected the manifest from the injected client pack directory.");
            using var diskName = await http.GetAsync("/client-pack/manifest");
            if (diskName.StatusCode != HttpStatusCode.NotFound)
                throw new InvalidOperationException("The extensionless manifest URL must return 404.");
            if (!(await http.GetByteArrayAsync("/client-pack/" + packName)).AsSpan().SequenceEqual(pack))
                throw new InvalidOperationException("Expected the pack bytes from the injected client pack directory.");
            AssertGodotNotLoaded();
        }
        finally
        {
            packRoot.Delete(recursive: true);
        }
    }

    private static async Task AssertGameFreeSessionsAsync()
    {
        var hostRuntime = new FakeSpirectlRuntime(HarnessMode.IphoneBurstControl);
        var seatRuntime = new FakeSpirectlRuntime(HarnessMode.IphoneBurst);
        var previousFacts = CouchCoopGameFacts.Source;
        CouchCoopGameFacts.Source = new HarnessGameFacts(hostRuntime);
        try
        {
            await using var host = NewSessionServer(hostRuntime, isSeat: false);
            await using var seat = NewSessionServer(seatRuntime, isSeat: true);
            var hostUri = await host.StartAsync();
            var seatUri = await seat.StartAsync();
            using var hostSocket = new ClientWebSocket();
            using var seatSocket = new ClientWebSocket();
            await AssertInitialSessionAsync(hostSocket, hostUri, "host", watch: false);
            await AssertInitialSessionAsync(seatSocket, seatUri, "seat", watch: true);
            AssertGodotNotLoaded();
        }
        finally
        {
            CouchCoopGameFacts.Source = previousFacts;
        }
    }

    private static CouchCoopBrowserServer NewSessionServer(FakeSpirectlRuntime runtime, bool isSeat)
        => new(new StaticSpaFileProvider(AppContext.BaseDirectory), new FakeAssetAdapter(),
            new BrowserStateEnvelopeFactory(
                new CouchCoopRuntimeHost(new(runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime, runtime)),
                readSessionFacts: runtime.ReadSessionFacts),
            preferredPort: 0, isHeadlessClient: isSeat, hostBrowserAccess: new HarnessHostBrowserAccess(runtime));

    private static async Task AssertInitialSessionAsync(ClientWebSocket socket, Uri baseUri, string role, bool watch)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var uri = new UriBuilder(baseUri)
        {
            Scheme = "ws",
            Path = "/ws",
            Query = $"watch={(watch ? 1 : 0)}&staticBg=1&cardFlight=1&handTween=1&trailDrive=1",
        };
        await socket.ConnectAsync(uri.Uri, timeout.Token);

        using var message = new MemoryStream();
        var buffer = new byte[4096];
        try
        {
            ValueWebSocketReceiveResult frame;
            do
            {
                frame = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token);
                if (frame.MessageType != WebSocketMessageType.Text)
                    throw new InvalidOperationException($"Expected a text session on the {role} socket, got {frame.MessageType}.");
                message.Write(buffer, 0, frame.Count);
            } while (!frame.EndOfMessage);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new InvalidOperationException($"The {role} socket upgraded but never sent its initial session.");
        }

        message.Position = 0;
        using var document = JsonDocument.Parse(message);
        if (document.RootElement.GetProperty("type").GetString() != "session")
            throw new InvalidOperationException($"Expected the {role} socket's initial session.");
    }

    private static void SetCapturePreferences(bool enabled)
    {
        CouchCoopStreamDecorFreeze.SetDesired(enabled, enabled);
        CouchCoopStreamDecorFreeze.SetArmed(enabled);
        CouchCoopStreamStaticParticles.SetStillParticles(enabled);
        CouchCoopStreamStaticParticles.SetArmed(enabled);
        CouchCoopStreamTweenAnnouncer.SetDesired(enabled);
        CouchCoopStreamTweenAnnouncer.SetArmed(enabled);
        CouchCoopStreamSpineStills.SetArmed(enabled);
    }

    private static void InvokeConnectionLifecycle(CouchCoopBrowserServer server, string method)
        => typeof(CouchCoopBrowserServer).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(server, null);

    private static CouchCoopBrowserServer NewServer() => new(
        new StaticSpaFileProvider(AppContext.BaseDirectory), new FakeAssetAdapter(), preferredPort: 0);

    private static void AssertGodotNotLoaded()
    {
        if (AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == "GodotSharp"))
            throw new InvalidOperationException("Game-free server lifecycle must not load GodotSharp.");
    }
}
