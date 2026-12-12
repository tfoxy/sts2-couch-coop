using CouchCoop.Mod.Audio;
using CouchCoop.Mod.Audio.Delivery;
using CouchCoop.Mod.Audio.Takes;
using CouchCoop.Mod.Server;
using CouchCoop.MirrorProtocol.Audio;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Net.WebSockets;
using CouchCoop.Mod.Audio.Render;
using CouchCoop.Mod.Audio.Seat;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;

internal static class AudioHostServiceTests
{
    internal static async Task RunAsync()
    {
        KeyAndWaveValidation();
        CacheBoundsAndQuotaFallback();
        DiagnosticCountersFollowTheBuild();
        await RouteHeadersAndRefusals();
        await AudioOffHasNoRoutes();
        await HostAudioEventLaneFollowsAccess();
        await SeatAudioEventLaneStillUsesSeatRoute();
        await RenderLaneValidationAndDedup();
        await PlayOverloadRefusesWithoutClosing();
        await PolicyCloseIsLastFrame();
        await ProgressiveFirstBlock();
        await ProgressiveFirstBlockOverSocket();
        await DisconnectedListenerDoesNotAbortSharedTake();
        ShutdownBalancesDemand();
        await DeadlineOrderingAndBounds();
        await LaneCreditHoldsAndDropsLate();
        await LaneCreditUnarmedIsUnchanged();
        await LaneAckValidation();
    }

    internal static void DiagnosticCountersFollowTheBuild()
    {
        var requests = AudioDiagnostics.TakeHttpRequests;
        var renders = AudioDiagnostics.TakeRenders;
        AudioDiagnostics.TakeHttp();
        AudioDiagnostics.TakeRendered(512, 10);
#if COUCHCOOP_DEV_PATHS
        if (AudioDiagnostics.TakeHttpRequests != requests + 1 || AudioDiagnostics.TakeRenders != renders + 1)
            throw new Exception("The development build did not count the audio take");
#else
        if (AudioDiagnostics.TakeHttpRequests != requests || AudioDiagnostics.TakeRenders != renders)
            throw new Exception("The release build counted an audio take");
#endif
    }

    private static void KeyAndWaveValidation()
    {
        if (!AudioService.TryParseKey("event:/sfx/card_draw", out var path, out var parameters) ||
            path != "event:/sfx/card_draw" || parameters.Length != 0 ||
            AudioService.TryParseKey("event:/sfx/../music", out _, out _) ||
            AudioService.TryParseKey("event:/music/act1", out _, out _) ||
            AudioService.TryParseKey("event:/sfx/ambience/act1", out _, out _) ||
            AudioService.TryParseKey("event:/sfx/card|z=1,a=2", out _, out _))
            throw new Exception("Audio key validation failed");
        byte[] wave = AudioService.Wav(new byte[8]);
        if (wave.Length != 52 || !wave.AsSpan(0, 4).SequenceEqual("RIFF"u8))
            throw new Exception("Audio WAV header failed");
    }

    private static void CacheBoundsAndQuotaFallback()
    {
        string root = Path.Combine(Path.GetTempPath(), "audio-cache-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var quota = new ManagedCacheQuota(root, [root], ceilingBytes: 0, freeSpaceReserveBytes: 0,
                freeSpace: _ => 0);
            var cache = new TakeCache(root, quota, memoryLimit: 120);
            string bank = new('a', 32), one = new('1', 32), two = new('2', 32);
            byte[] wav = AudioService.Wav(new byte[20]);
            cache.Put(bank, one, wav);
            if (cache.Get(bank, one) is null || cache.MemoryCount != 1) throw new Exception("Quota fallback lost memory take");
            cache.Put(bank, two, wav);
            if (cache.MemoryBytes > 120 || cache.Get(bank, one) is not null || cache.Get(bank, two) is null)
                throw new Exception("Audio cache LRU bound failed");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private static async Task DeadlineOrderingAndBounds()
    {
        var seen = new List<uint>();
        ulong current = 1_000_000;
        await using var sender = new DeadlineSender((bytes, _) =>
        {
            if (!AudioFrame.TryDecode(bytes, out var frame)) throw new Exception("Invalid queued audio frame");
            lock (seen) seen.Add(frame.BlockIndex);
            return Task.CompletedTask;
        }, () => Volatile.Read(ref current));
        byte[] pcm = new byte[512 * 4];
        sender.Enqueue(Frame(2, 1_500_000), pcm);
        sender.Enqueue(Frame(1, 1_450_000), pcm);
        await Task.Delay(20);
        lock (seen) if (seen.Count != 0) throw new Exception("Audio was released earlier than due minus 100 ms");
        Volatile.Write(ref current, 1_400_000);
        sender.Enqueue(Frame(0, 1_400_000), pcm);
        await Task.Delay(20);
        lock (seen) if (seen.Count == 0 || seen[0] != 0) throw new Exception("Audio due ordering failed");
        for (uint i = 0; i < 1000; i++) sender.Enqueue(Frame(i + 10, 4_000_000), pcm);
        if (sender.Queued > 400) throw new Exception("Audio queue byte bound failed");
    }

    private static async Task LaneCreditHoldsAndDropsLate()
    {
        ulong current = 1_000_000;
        var sent = System.Threading.Channels.Channel.CreateUnbounded<AudioFrame>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var sender = new DeadlineSender((bytes, _) =>
        {
            if (!AudioFrame.TryDecode(bytes, out var frame)) throw new Exception("Invalid credit frame");
            sent.Writer.TryWrite(frame);
            return Task.CompletedTask;
        }, () => Volatile.Read(ref current));
        sender.ArmLaneCredit();
        sender.ArmLaneCredit();
        byte[] pcm = new byte[512 * 4];
        for (uint i = 0; i < 96; i++) sender.Enqueue(Frame(i, current), pcm);
        async Task Checkpoint(int expectedLanes, uint index)
        {
            sender.Enqueue(new AudioFrame(AudioFrameKind.Take, AudioLane.Take, 1, index, 512,
                AudioFrameFlags.None, Volatile.Read(ref current) + 1, 0), pcm);
            int lanes = 0;
            while (true)
            {
                var frame = await sent.Reader.ReadAsync(deadline.Token);
                if (frame.Kind == AudioFrameKind.Take)
                {
                    if (frame.BlockIndex != index || lanes != expectedLanes)
                        throw new Exception($"Credit sent {lanes} lanes before take {index}, expected {expectedLanes}");
                    break;
                }
                lanes++;
            }
        }
        await Checkpoint(48, 0);
        if (sender.Queued != 48 || sender.Credit is not { Armed: true, Acks: 0, Holds: 1, Drops: 0 })
            throw new Exception("Credit did not hold after exactly 48 lane frames");
        if (!sender.Ack(16)) throw new Exception("Valid cumulative acknowledgement refused");
        await Checkpoint(16, 1);
        if (sender.Queued != 32 || sender.Credit.Holds != 2 || sender.Credit.Acks != 1 ||
            sender.Ack(15) || sender.Ack(65))
            throw new Exception("Credit refill or acknowledgement validation failed");
        Volatile.Write(ref current, 1_060_000);
        await Checkpoint(0, 2);
        if (sender.Credit.Drops != 0) throw new Exception("Credit dropped a lane exactly at the late limit");
        Volatile.Write(ref current, 1_100_000);
        await Checkpoint(0, 3);
        if (sender.Queued != 0 || sender.Credit.Drops != 32)
            throw new Exception("Credit did not drop and count late queued lanes");
        if (!sender.Ack(64)) throw new Exception("Final cumulative acknowledgement refused");
        for (uint i = 96; i < 112; i++) sender.Enqueue(Frame(i, current), pcm);
        await Checkpoint(16, 4);
    }

    private static async Task LaneCreditUnarmedIsUnchanged()
    {
        var sent = System.Threading.Channels.Channel.CreateUnbounded<AudioFrame>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var sender = new DeadlineSender((bytes, _) =>
        {
            if (!AudioFrame.TryDecode(bytes, out var frame)) throw new Exception("Invalid unarmed frame");
            sent.Writer.TryWrite(frame);
            return Task.CompletedTask;
        }, () => 1_100_000);
        for (uint i = 0; i < 96; i++) sender.Enqueue(Frame(i, 1_000_000), new byte[512 * 4]);
        for (int i = 0; i < 96; i++) await sent.Reader.ReadAsync(deadline.Token);
        if (sender.Queued != 0 || sender.Credit != default || sender.Ack(0))
            throw new Exception("Unarmed credit changed stale frame delivery or counters");
    }

    private static async Task LaneAckValidation()
    {
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        string lanes = System.Text.Json.JsonSerializer.Serialize(
            new CouchCoop.MirrorProtocol.Envelopes.AudioLanes(true, false, false), json);
        if (lanes.Contains("credit")) throw new Exception("Legacy lanes gained a credit key");
        string ack = System.Text.Json.JsonSerializer.Serialize(new CouchCoop.MirrorProtocol.Envelopes.AudioLaneAck(0), json);
        if (ack != "{\"frames\":0,\"kind\":\"lane-ack\"}") throw new Exception("Lane acknowledgement wire shape changed");
        string root = Path.Combine(Path.GetTempPath(), "audio-credit-ws-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var service = new AudioService("unused", () => new FakeBackend(), banksetOverride: new string('a', 32));
        try
        {
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root), new MissingAssets(),
                bindAddress: IPAddress.Loopback, preferredPort: 0, isHeadlessClient: false, injectedAudioService: service);
            var endpoint = new UriBuilder(await server.StartAsync()) { Scheme = "ws", Path = "/audio" }.Uri;
            static Task Send(ClientWebSocket socket, string message) =>
                socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, CancellationToken.None);
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(endpoint, CancellationToken.None);
            const string enable = "{\"kind\":\"lanes\",\"music\":true,\"ambience\":false,\"loops\":false,\"credit\":true}";
            await Send(socket, enable);
            await Send(socket, "{\"kind\":\"clock\",\"seq\":8,\"clientPerfMs\":0}");
            // The fixture's service has no music source, so enabling the lane also yields an asynchronous lane
            // `unavailable`. Drain both it and the seq 8 echo, in either order, so the acks below start on a quiet socket.
            bool echoed = false, laneRefused = false;
            for (int i = 0; i < 32 && !(echoed && laneRefused); i++)
            {
                using var frame = System.Text.Json.JsonDocument.Parse(await ReceiveText(socket));
                var rootFrame = frame.RootElement;
                if (rootFrame.TryGetProperty("seq", out var seen) && seen.GetInt64() == 8) echoed = true;
                else if (rootFrame.TryGetProperty("kind", out var kind) && kind.GetString() == "unavailable"
                    && rootFrame.TryGetProperty("keyId", out var key) && key.GetString() == "") laneRefused = true;
            }
            if (!echoed || !laneRefused) throw new Exception("Lane-credit fixture did not settle before the acks");
            for (int i = 0; i < 5; i++) await Send(socket, ack);
            await Send(socket, "{\"kind\":\"clock\",\"seq\":9,\"clientPerfMs\":0}");
            string nextText = await ReceiveText(socket);
            using (var next = System.Text.Json.JsonDocument.Parse(nextText))
                if (!next.RootElement.TryGetProperty("seq", out var seq) || seq.GetInt64() != 9)
                    throw new Exception("Lane acknowledgements produced unsolicited text frames: " + nextText);
            await Send(socket, "{\"kind\":\"lane-ack\",\"frames\":1}");
            if (await AwaitClose(socket) != WebSocketCloseStatus.PolicyViolation || socket.CloseStatusDescription != "invalid-audio-ack")
                throw new Exception("Acknowledgement beyond sent frames was accepted");
            foreach (string invalid in new[] { "-1", "0.5", "\"0\"", "null", "true", "9007199254740992", "9007199254740993", "9223372036854775808" })
            {
                using var invalidSocket = new ClientWebSocket();
                await invalidSocket.ConnectAsync(endpoint, CancellationToken.None);
                await Send(invalidSocket, enable);
                await Send(invalidSocket, "{\"kind\":\"lane-ack\",\"frames\":" + invalid + "}");
                if (await AwaitClose(invalidSocket) != WebSocketCloseStatus.PolicyViolation || invalidSocket.CloseStatusDescription != "invalid-audio-ack")
                    throw new Exception("Invalid acknowledgement was accepted: " + invalid);
            }
            foreach (string? unarmed in new[] { null, lanes, enable.Replace("\"music\":true", "\"music\":false") })
            {
                using var unarmedSocket = new ClientWebSocket();
                await unarmedSocket.ConnectAsync(endpoint, CancellationToken.None);
                if (unarmed is not null) await Send(unarmedSocket, unarmed);
                await Send(unarmedSocket, ack);
                if (await AwaitClose(unarmedSocket) != WebSocketCloseStatus.PolicyViolation || unarmedSocket.CloseStatusDescription != "invalid-audio-ack")
                    throw new Exception("Acknowledgement without armed credit was accepted");
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static AudioFrame Frame(uint index, ulong due) =>
        new(AudioFrameKind.Lane, AudioLane.Music, 0, index, 512, AudioFrameFlags.None, due, 0);

    private static async Task RouteHeadersAndRefusals()
    {
        string root = Path.Combine(Path.GetTempPath(), "audio-route-tests-" + Guid.NewGuid().ToString("N"));
        string bank = new('a', 32), key = new('b', 32);
        Directory.CreateDirectory(Path.Combine(root, "audio", "1", bank));
        File.WriteAllBytes(Path.Combine(root, "audio", "1", bank, key + ".wav"), AudioService.Wav(new byte[8]));
        try
        {
            using var service = new AudioService("unused", versionRoot: root, banksetOverride: bank);
            var route = new AudioHttpRoutes(() => service);
            var take = await Dispatch(route, $"/audio/take/1/{bank}/{key}.wav");
            if (!take.Contains("200 OK") || !take.Contains("Content-Type: audio/wav") ||
                !take.Contains("public, max-age=2592000, immutable")) throw new Exception("Take route headers failed");
            var index = await Dispatch(route, "/audio/takes");
            if (!index.Contains("\"schema\":1") || !index.Contains("\"bankset\":\"" + bank + "\"") ||
                !index.Contains(key)) throw new Exception("Take index failed");
            if (!(await Dispatch(route, $"/audio/take/1/{bank}/bad.wav")).Contains("400 BadRequest") ||
                !(await Dispatch(route, $"/audio/take/1/{new string('c', 32)}/{key}.wav")).Contains("400 BadRequest"))
                throw new Exception("Take route refusal failed");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<string> Dispatch(AudioHttpRoutes route, string path)
    {
        await using var input = new MemoryStream(Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: localhost\r\n\r\n"));
        var request = await CouchCoopHttpRequest.TryReadAsync(input) ?? throw new Exception("HTTP parse failed");
        await using var output = new MemoryStream();
        if (!await route.TryHandleAsync(output, request, CancellationToken.None)) throw new Exception("Audio route did not handle request");
        return Encoding.ASCII.GetString(output.ToArray());
    }

    private static async Task AudioOffHasNoRoutes()
    {
        string? original = Environment.GetEnvironmentVariable("COUCHCOOP_AUDIO");
        string root = Path.Combine(Path.GetTempPath(), "audio-off-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Environment.SetEnvironmentVariable("COUCHCOOP_AUDIO", "off");
            using var service = new AudioService("unused", () => new FakeBackend(), banksetOverride: new string('a', 32));
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root), new MissingAssets(),
                bindAddress: IPAddress.Loopback, preferredPort: 0, isHeadlessClient: false,
                injectedAudioService: service, hostBrowserAccess: new TestHostBrowserAccess());
            Uri address = await server.StartAsync();
            await RequireAudioUpgradeRefused(address, "/ws?lane=audio", "503 ServiceUnavailable", "audio-unavailable");
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, address.Port);
            await using var connection = client.GetStream();
            await connection.WriteAsync(Encoding.ASCII.GetBytes("GET /audio/takes HTTP/1.1\r\nHost: localhost\r\n\r\n"));
            using var response = new MemoryStream();
            await connection.CopyToAsync(response);
            if (!Encoding.ASCII.GetString(response.ToArray()).Contains("404 NotFound"))
                throw new Exception("Audio off exposed route");
        }
        finally
        {
            Environment.SetEnvironmentVariable("COUCHCOOP_AUDIO", original);
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task HostAudioEventLaneFollowsAccess()
    {
        using var service = new AudioService("unused", () => new FakeBackend(), banksetOverride: new string('a', 32));
        var access = new TestHostBrowserAccess(allowed: false);
        await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(AppContext.BaseDirectory), new MissingAssets(),
            bindAddress: IPAddress.Loopback, preferredPort: 0, isHeadlessClient: false,
            injectedAudioService: service, hostBrowserAccess: access);
        var address = await server.StartAsync();
        const string route = "/ws?lane=audio";
        await RequireAudioUpgradeRefused(address, route, "503 ServiceUnavailable", "audio-unavailable");

        access.Set(true);
        using var socket = new ClientWebSocket();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await socket.ConnectAsync(new UriBuilder(address) { Scheme = "ws", Path = "/ws", Query = "lane=audio" }.Uri,
            deadline.Token);
        if (!(await ReceiveText(socket)).Contains("\"kind\":\"volumes\""))
            throw new Exception("Host audio lane did not send a volume snapshot");

        access.Set(false, HostBrowserAccessReasons.Transition);
        await RequireAudioUpgradeRefused(address, route, "503 ServiceUnavailable", "audio-unavailable");
        access.Set(true);
        SeatAudioFeed.SetMaster(0.5f);
        if (!(await ReceiveText(socket)).Contains("\"master\":0.5"))
            throw new Exception("Host audio lane did not survive the transition");

        access.Set(false, HostBrowserAccessReasons.MenuOpen);
        access.Set(true);
        try
        {
            var result = await socket.ReceiveAsync(new byte[2048].AsMemory(), deadline.Token);
            if (result.MessageType != WebSocketMessageType.Close)
                throw new Exception("Host audio lane stayed open after the hard revocation");
        }
        catch (WebSocketException error) when (error.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely) { }

        await HostAudioPolicyCloseFollowsAccess(address, access);
    }

    private static async Task HostAudioPolicyCloseFollowsAccess(Uri address, TestHostBrowserAccess access)
    {
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.ConnectAsync(IPAddress.Loopback, address.Port, deadline.Token);
        await using var stream = client.GetStream();
        await UpgradeRawAudioSocketAsync(stream, "/ws?lane=audio", deadline.Token);
        if (await ReadServerFrame(stream, deadline.Token) is not { Opcode: 1 })
            throw new Exception("Host audio lane did not send its initial snapshot");

        await WriteClientFrame(stream, 2, [0], deadline.Token);
        if (await ReadServerFrame(stream, deadline.Token) is not { Opcode: 8, Payload: { Length: >= 2 } payload } ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(payload) != (int)WebSocketCloseStatus.PolicyViolation)
            throw new Exception("Host audio lane did not send a policy close");

        access.Set(false, HostBrowserAccessReasons.MenuOpen);
        using var closeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        if (await stream.ReadAsync(new byte[1], closeDeadline.Token) != 0)
            throw new Exception("Host audio lane sent more data after the hard revocation");
    }

    private static async Task SeatAudioEventLaneStillUsesSeatRoute()
    {
        using var manager = new HeadlessClientManager(launcher: _ => null, registerProcessExit: false);
        await using var host = new CouchCoopBrowserServer(new StaticSpaFileProvider(AppContext.BaseDirectory), new MissingAssets(),
            bindAddress: IPAddress.Loopback, preferredPort: 0, isHeadlessClient: false, headlessManager: manager,
            hostBrowserAccess: new TestHostBrowserAccess(allowed: false));
        await RequireAudioUpgradeRefused(await host.StartAsync(), "/ws?seat=expired&lane=audio", "410 Gone", "seat-route-expired");

        await using var seat = new CouchCoopBrowserServer(new StaticSpaFileProvider(AppContext.BaseDirectory), new MissingAssets(),
            bindAddress: IPAddress.Loopback, preferredPort: 0, isHeadlessClient: true,
            hostBrowserAccess: new TestHostBrowserAccess(allowed: false));
        var address = await seat.StartAsync();
        using var socket = new ClientWebSocket();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await socket.ConnectAsync(new UriBuilder(address) { Scheme = "ws", Path = "/ws", Query = "seat=routed&lane=audio" }.Uri,
            deadline.Token);
        if (!(await ReceiveText(socket)).Contains("\"kind\":\"volumes\""))
            throw new Exception("Routed seat audio lane did not send a volume snapshot");
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", deadline.Token);
    }

    private static async Task RequireAudioUpgradeRefused(Uri address, string route, string status, string code)
    {
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.ConnectAsync(IPAddress.Loopback, address.Port, deadline.Token);
        await using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {route} HTTP/1.1\r\nHost: localhost\r\n" +
            "Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n"), deadline.Token);
        using var reader = new StreamReader(stream);
        var response = await reader.ReadToEndAsync(deadline.Token);
        if (!response.StartsWith($"HTTP/1.1 {status}", StringComparison.Ordinal) || !response.Contains(code))
            throw new Exception($"Expected {status} and {code} for {route}, got {response}");
    }

    private sealed class MissingAssets : ICouchCoopAssetHttpAdapter
    {
        public Task<CouchCoopAssetHttpResponse> TryGetAssetAsync(string key,
            CouchCoopResourceFormat format = CouchCoopResourceFormat.Raw,
            CouchCoopAssetRenderSize renderSize = default, CancellationToken cancellationToken = default)
            => Task.FromResult(CouchCoopAssetHttpResponse.Missing(new CouchCoopAssetHttpError(
                "missing", "missing", "key", key, [])));
    }

    private static async Task RenderLaneValidationAndDedup()
    {
        string root = Path.Combine(Path.GetTempPath(), "audio-ws-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var backend = new FakeBackend();
        using var service = new AudioService("unused", () => backend, banksetOverride: new string('a', 32));
        try
        {
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root), new MissingAssets(),
                bindAddress: IPAddress.Loopback, preferredPort: 0, isHeadlessClient: false,
                injectedAudioService: service);
            Uri address = await server.StartAsync();
            var endpoint = new UriBuilder(address) { Scheme = "ws", Path = "/audio" }.Uri;
            using var first = new ClientWebSocket();
            using var second = new ClientWebSocket();
            await first.ConnectAsync(endpoint, CancellationToken.None);
            await second.ConnectAsync(endpoint, CancellationToken.None);
            string hello = await ReceiveText(first);
            if (!hello.Contains("\"kind\":\"hello\"") || !hello.Contains("\"bankset\""))
                throw new Exception("Render lane hello wire casing failed");
            _ = await ReceiveText(second);
            byte[] sample = "{\"kind\":\"clock\",\"seq\":42,\"clientPerfMs\":1234.25}"u8.ToArray();
            await first.SendAsync(sample, WebSocketMessageType.Text, true, CancellationToken.None);
            using (var echoed = await AwaitClock(first, 42))
            {
                var clock = echoed.RootElement;
                if (clock.GetProperty("kind").GetString() != "clock" ||
                    clock.GetProperty("seq").GetInt64() != 42 ||
                    clock.GetProperty("clientPerfMs").GetDouble() != 1234.25 ||
                    clock.GetProperty("hostUs").GetUInt64() == 0 ||
                    clock.GetProperty("sentUs").GetUInt64() < clock.GetProperty("hostUs").GetUInt64())
                    throw new Exception("Clock echo fields or stamps failed");
            }
            byte[] maximum = Encoding.UTF8.GetBytes(Encoding.ASCII.GetString(sample) +
                new string(' ', AudioRenderLaneConnection.MaxInboundBytes - sample.Length));
            await first.SendAsync(maximum, WebSocketMessageType.Text, true, CancellationToken.None);
            using (var echoed = await AwaitClock(first, 42))
                if (echoed.RootElement.GetProperty("clientPerfMs").GetDouble() != 1234.25)
                    throw new Exception("Maximum-length clock was refused");
            foreach (string unrenderable in new[] { "blunt_attack.mp3", "event:/music/x", "event:/ambience/x", "event:/sfx/ambience/x" })
            {
                string unrenderableId = SoundKey.Id(unrenderable);
                byte[] request = Encoding.UTF8.GetBytes($"{{\"kind\":\"play\",\"keyId\":\"{unrenderableId}\",\"key\":\"{unrenderable}\"}}");
                await first.SendAsync(request, WebSocketMessageType.Text, true, CancellationToken.None);
                using var unavailable = await AwaitUnavailable(first);
                var message = unavailable.RootElement;
                if (message.GetProperty("keyId").GetString() != unrenderableId ||
                    message.GetProperty("reason").GetString() != "invalid-sound-key")
                    throw new Exception("Unrenderable key did not receive a keyed unavailable control");
            }
            if (backend.Renders != 0) throw new Exception("Unrenderable key reached the render backend");
            string key = "event:/sfx/card_draw", id = SoundKey.Id(key);
            byte[] play = Encoding.UTF8.GetBytes($"{{\"kind\":\"play\",\"keyId\":\"{id}\",\"key\":\"{key}\"}}");
            await first.SendAsync(play, WebSocketMessageType.Text, true, CancellationToken.None);
            await second.SendAsync(play, WebSocketMessageType.Text, true, CancellationToken.None);
            await AwaitReady(first);
            await AwaitReady(second);
            if (backend.Renders != 1) throw new Exception("Concurrent cold key rendered more than once");
            using var mismatched = new ClientWebSocket();
            await mismatched.ConnectAsync(endpoint, CancellationToken.None);
            byte[] mismatch = Encoding.UTF8.GetBytes($"{{\"kind\":\"play\",\"keyId\":\"{SoundKey.Id("event:/sfx/other")}\",\"key\":\"{key}\"}}");
            await mismatched.SendAsync(mismatch, WebSocketMessageType.Text, true, CancellationToken.None);
            if (await AwaitClose(mismatched) != WebSocketCloseStatus.PolicyViolation)
                throw new Exception("Mismatched sound key id was accepted");
            using var invalid = new ClientWebSocket();
            await invalid.ConnectAsync(endpoint, CancellationToken.None);
            await invalid.SendAsync(new byte[] { 1 }, WebSocketMessageType.Binary, true, CancellationToken.None);
            if (await AwaitClose(invalid) != WebSocketCloseStatus.PolicyViolation)
                throw new Exception("Binary inbound was accepted");
            using var oversized = new ClientWebSocket();
            await oversized.ConnectAsync(endpoint, CancellationToken.None);
            await oversized.SendAsync(new byte[1025], WebSocketMessageType.Text, true, CancellationToken.None);
            if (await AwaitClose(oversized) != WebSocketCloseStatus.PolicyViolation)
                throw new Exception("Oversized inbound was accepted");
            using var flood = new ClientWebSocket();
            await flood.ConnectAsync(endpoint, CancellationToken.None);
            byte[] clockBurst = "{\"kind\":\"clock\",\"seq\":0,\"clientPerfMs\":0}"u8.ToArray();
            for (int i = 0; i < 140; i++)
            {
                try { await flood.SendAsync(clockBurst, WebSocketMessageType.Text, true, CancellationToken.None); }
                catch (WebSocketException) { break; }
            }
            if (await AwaitClose(flood) != WebSocketCloseStatus.PolicyViolation)
                throw new Exception("Render lane rate burst was accepted");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<string> ReceiveText(ClientWebSocket socket)
    {
        byte[] buffer = new byte[4096];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, deadline.Token);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new Exception("Render lane closed before expected text message");
            if (result.MessageType == WebSocketMessageType.Text)
                return Encoding.UTF8.GetString(buffer, 0, result.Count);
        }
    }

    private static async Task<System.Text.Json.JsonDocument> AwaitUnavailable(ClientWebSocket socket)
    {
        for (int i = 0; i < 32; i++)
        {
            var document = System.Text.Json.JsonDocument.Parse(await ReceiveText(socket));
            if (document.RootElement.GetProperty("kind").GetString() == "unavailable")
                return document;
            document.Dispose();
        }
        throw new Exception("No unavailable control received");
    }

    private static async Task<System.Text.Json.JsonDocument> AwaitClock(ClientWebSocket socket, long seq)
    {
        for (int i = 0; i < 32; i++)
        {
            var document = System.Text.Json.JsonDocument.Parse(await ReceiveText(socket));
            if (document.RootElement.TryGetProperty("seq", out var found) && found.GetInt64() == seq)
                return document;
            document.Dispose();
        }
        throw new Exception("Clock echo not received");
    }

    private static async Task AwaitReady(ClientWebSocket socket)
    {
        for (int i = 0; i < 64; i++)
            if ((await ReceiveText(socket)).Contains("\"kind\":\"take-ready\"")) return;
        throw new Exception("No take-ready control received");
    }

    private static async Task<WebSocketCloseStatus?> AwaitClose(ClientWebSocket socket)
    {
        byte[] buffer = new byte[4096];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, deadline.Token);
            if (result.MessageType == WebSocketMessageType.Close) return result.CloseStatus;
        }
    }

    private sealed class FakeBackend : IFmodRenderBackend
    {
        private int renders;
        public int Renders => Volatile.Read(ref renders);
        public TakeResult Render(TakeRequest request, IAudioBlockSink sink)
        {
            Interlocked.Increment(ref renders);
            sink.OnBlock(new byte[512 * 4], 0, true);
            return new TakeResult(request.KeyId, 512, 100, 0, 0, 0, false);
        }
        public void Dispose() { }
    }

    private static async Task PlayOverloadRefusesWithoutClosing()
    {
        string root = Path.Combine(Path.GetTempPath(), "audio-overload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var release = new ManualResetEventSlim();
        using var service = new AudioService("unused", () => new BlockingBackend(release), banksetOverride: new string('a', 32));
        try
        {
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root), new MissingAssets(),
                bindAddress: IPAddress.Loopback, preferredPort: 0, isHeadlessClient: false, injectedAudioService: service);
            var endpoint = new UriBuilder(await server.StartAsync()) { Scheme = "ws", Path = "/audio" }.Uri;
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(endpoint, CancellationToken.None);
            string refusedId = "";
            for (int i = 0; i < 9; i++)
            {
                string key = $"event:/sfx/overload_{i}";
                refusedId = SoundKey.Id(key);
                byte[] play = Encoding.UTF8.GetBytes($"{{\"kind\":\"play\",\"keyId\":\"{refusedId}\",\"key\":\"{key}\"}}");
                await socket.SendAsync(play, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            using var unavailable = await AwaitUnavailable(socket);
            if (unavailable.RootElement.GetProperty("keyId").GetString() != refusedId ||
                unavailable.RootElement.GetProperty("reason").GetString() != "audio-play-capacity" ||
                socket.State != WebSocketState.Open)
                throw new Exception("Play overload did not refuse only the ninth key on an open socket");
            await socket.SendAsync("{\"kind\":\"clock\",\"seq\":7,\"clientPerfMs\":123}"u8.ToArray(),
                WebSocketMessageType.Text, true, CancellationToken.None);
            using var clock = await AwaitClock(socket, 7);
            if (socket.State != WebSocketState.Open) throw new Exception("Play overload closed the audio socket");
            release.Set();
        }
        finally { release.Set(); Directory.Delete(root, recursive: true); }
    }

    private static async Task PolicyCloseIsLastFrame()
    {
        string root = Path.Combine(Path.GetTempPath(), "audio-close-order-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var release = new ManualResetEventSlim();
        using var service = new AudioService("unused", () => new BlockingBackend(release, 64), banksetOverride: new string('a', 32));
        try
        {
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root), new MissingAssets(),
                bindAddress: IPAddress.Loopback, preferredPort: 0, isHeadlessClient: false, injectedAudioService: service);
            Uri address = await server.StartAsync();
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, address.Port);
            await using var stream = client.GetStream();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await UpgradeRawAudioSocketAsync(stream, "/audio", deadline.Token);
            string key = "event:/sfx/close_order", id = SoundKey.Id(key);
            await WriteClientFrame(stream, 1, Encoding.UTF8.GetBytes($"{{\"kind\":\"play\",\"keyId\":\"{id}\",\"key\":\"{key}\"}}"), deadline.Token);
            bool streaming = false;
            while (await ReadServerFrame(stream, deadline.Token) is { } first)
            {
                if (first.Opcode == 2) { streaming = true; break; }
            }
            if (!streaming) throw new Exception("Take did not start streaming before policy close");
            release.Set();
            await WriteClientFrame(stream, 2, [0], deadline.Token);
            bool closed = false;
            int binaryFrames = 1;
            while (await ReadServerFrame(stream, deadline.Token) is { } frame)
            {
                if (closed && frame.Opcode != 8) throw new Exception("Audio data followed the policy close frame");
                if (frame.Opcode == 8)
                {
                    if (System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(frame.Payload) != 1008)
                        throw new Exception("Expected policy close status");
                    closed = true;
                    // Complete the handshake so an implementation waiting for it can tear down too.
                    try { await WriteClientFrame(stream, 8, frame.Payload, deadline.Token); }
                    catch (IOException) { /* server already closed its output */ }
                }
                else if (frame.Opcode == 2) binaryFrames++;
            }
            if (!closed || binaryFrames == 0) throw new Exception("Expected a streaming take and policy close");
        }
        finally { release.Set(); Directory.Delete(root, recursive: true); }
    }

    private static async Task UpgradeRawAudioSocketAsync(Stream stream, string route, CancellationToken token)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {route} HTTP/1.1\r\nHost: localhost\r\n" +
            "Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n"), token);
        string headers = "";
        byte[] one = new byte[1];
        while (!headers.EndsWith("\r\n\r\n"))
        {
            await stream.ReadExactlyAsync(one, token);
            headers += (char)one[0];
        }
        if (!headers.StartsWith("HTTP/1.1 101")) throw new Exception($"Audio upgrade failed for {route}");
    }

    private static async Task WriteClientFrame(Stream stream, byte opcode, byte[] payload, CancellationToken token)
    {
        byte[] bytes = new byte[6 + payload.Length];
        bytes[0] = (byte)(0x80 | opcode); bytes[1] = (byte)(0x80 | payload.Length);
        payload.CopyTo(bytes, 6);
        await stream.WriteAsync(bytes, token);
    }

    private static async Task<(int Opcode, byte[] Payload)?> ReadServerFrame(Stream stream, CancellationToken token)
    {
        byte[] header = new byte[2];
        if (await stream.ReadAsync(header.AsMemory(0, 1), token) == 0) return null;
        await stream.ReadExactlyAsync(header.AsMemory(1), token);
        int length = header[1] & 0x7f;
        if (length == 126)
        {
            byte[] extended = new byte[2];
            await stream.ReadExactlyAsync(extended, token);
            length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(extended);
        }
        if (length == 127 || (header[1] & 0x80) != 0) throw new Exception("Unexpected server frame header");
        byte[] payload = new byte[length];
        await stream.ReadExactlyAsync(payload, token);
        return (header[0] & 0xf, payload);
    }

    private static async Task ProgressiveFirstBlock()
    {
        using var release = new ManualResetEventSlim();
        var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new AudioService("unused", () => new BlockingBackend(release), banksetOverride: new string('a', 32));
        using var subscriber = service.Subscribe();
        string key = "event:/sfx/progressive", id = SoundKey.Id(key);
        try
        {
            Task<byte[]> completed = service.GetTakeAsync(id, key, (pcm, index, _) =>
            {
                if (index == 0 && pcm.Length == 512 * 4) first.TrySetResult(true);
            });
            await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (completed.IsCompleted) throw new Exception("First block waited for completed take");
            release.Set();
            byte[] wav = await completed.WaitAsync(TimeSpan.FromSeconds(5));
            if (wav.Length != 44 + 2 * 512 * 4) throw new Exception("Progressive take was not assembled");
        }
        finally { release.Set(); }
    }

    private sealed class BlockingBackend(ManualResetEventSlim release, int blocks = 2) : IFmodRenderBackend
    {
        public TakeResult Render(TakeRequest request, IAudioBlockSink sink)
        {
            sink.OnBlock(new byte[512 * 4], 0, false);
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Progressive render release timed out");
            for (int i = 1; i < blocks; i++) sink.OnBlock(new byte[512 * 4], i, i == blocks - 1);
            return new TakeResult(request.KeyId, blocks * 512, 100, 0, 0, 0, false);
        }
        public void Dispose() { }
    }

    private static void ShutdownBalancesDemand()
    {
        var service = new AudioService("unused", () => new FakeBackend(), banksetOverride: new string('a', 32));
        var first = service.Subscribe();
        var second = service.Subscribe();
        if (!ZeroClientGuard.HasDemand) throw new Exception("Audio subscriptions did not establish demand");
        service.Dispose();
        if (ZeroClientGuard.HasDemand) throw new Exception("Audio shutdown retained demand");
        first.Dispose(); second.Dispose();
        if (ZeroClientGuard.HasDemand) throw new Exception("Late audio disconnect unbalanced demand");
    }

    private static async Task ProgressiveFirstBlockOverSocket()
    {
        string root = Path.Combine(Path.GetTempPath(), "audio-progressive-ws-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var release = new ManualResetEventSlim();
        using var service = new AudioService("unused", () => new BlockingBackend(release), banksetOverride: new string('a', 32));
        try
        {
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root), new MissingAssets(),
                bindAddress: IPAddress.Loopback, preferredPort: 0, isHeadlessClient: false,
                injectedAudioService: service);
            var endpoint = new UriBuilder(await server.StartAsync()) { Scheme = "ws", Path = "/audio" }.Uri;
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(endpoint, CancellationToken.None);
            string key = "event:/sfx/slow", id = SoundKey.Id(key);
            byte[] play = Encoding.UTF8.GetBytes($"{{\"kind\":\"play\",\"keyId\":\"{id}\",\"key\":\"{key}\"}}");
            await socket.SendAsync(play, WebSocketMessageType.Text, true, CancellationToken.None);
            bool started = false, firstBlock = false;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            byte[] buffer = new byte[4096];
            while (!firstBlock)
            {
                var result = await socket.ReceiveAsync(buffer, deadline.Token);
                if (result.MessageType == WebSocketMessageType.Text)
                {
                    string message = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    if (message.Contains("\"kind\":\"take-ready\"")) throw new Exception("Take-ready preceded first block");
                    if (message.Contains("\"kind\":\"take-start\"")) started = true;
                }
                else if (result.MessageType == WebSocketMessageType.Binary)
                {
                    if (!started || !AudioFrame.TryDecode(buffer.AsSpan(0, result.Count), out var frame) ||
                        frame.Kind != AudioFrameKind.Take || frame.BlockIndex != 0)
                        throw new Exception("First take block lacked start control");
                    firstBlock = true;
                }
            }
            release.Set();
            await AwaitReady(socket);
        }
        finally { release.Set(); Directory.Delete(root, recursive: true); }
    }

    private static async Task DisconnectedListenerDoesNotAbortSharedTake()
    {
        using var begin = new ManualResetEventSlim();
        var backend = new GatedBackend(begin);
        using var service = new AudioService("unused", () => backend, banksetOverride: new string('a', 32));
        using var first = service.Subscribe();
        using var second = service.Subscribe();
        string key = "event:/sfx/shared", id = SoundKey.Id(key);
        int received = 0;
        try
        {
            Task<byte[]> left = service.GetTakeAsync(id, key, (_, _, _) => throw new ObjectDisposedException("left socket"));
            Task<byte[]> right = service.GetTakeAsync(id, key, (_, _, _) => Interlocked.Increment(ref received));
            begin.Set();
            await Task.WhenAll(left, right).WaitAsync(TimeSpan.FromSeconds(5));
            if (backend.Renders != 1 || received != 2)
                throw new Exception("Disconnected listener aborted or duplicated shared take");
        }
        finally { begin.Set(); }
    }

    private sealed class GatedBackend(ManualResetEventSlim begin) : IFmodRenderBackend
    {
        private int renders;
        public int Renders => Volatile.Read(ref renders);
        public TakeResult Render(TakeRequest request, IAudioBlockSink sink)
        {
            Interlocked.Increment(ref renders);
            if (!begin.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Shared render gate timed out");
            sink.OnBlock(new byte[512 * 4], 0, false);
            sink.OnBlock(new byte[512 * 4], 1, true);
            return new TakeResult(request.KeyId, 1024, 100, 0, 0, 0, false);
        }
        public void Dispose() { }
    }
}
