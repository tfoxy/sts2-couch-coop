using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Audio.Host;
using CouchCoop.Mod.Audio.Seat;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;
using static TestAssert.InvalidOperation;

// A seat's sound for session clients: who is offered it, which seats carry it and who is given its credential.
internal sealed partial class BrowserServerRouteTests
{
    private static string AudioJoinText => SessionJoinText[..^1] + ",\"minor\":1,\"audio\":true}";
    private static readonly string SeatAudioToken = new('9', 64);
    // A property: a field would be initialized before the list it takes from another file.
    private static string[] SessionAudioVariables => [GrcAudioCue.EnvironmentVariable, "COUCHCOOP_AUDIO",
        CouchCoopWebOrigin.ClientOriginVariable, StreamingSeatDescriptor.DirectEnvironmentVariable,
        SessionWebTransport.EnvironmentVariable, .. WebTransportCaptureVariables];

    internal static async Task RunSessionAudioAsync()
    {
        var checks = 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await WithSessionServerAsync(new SessionHost(), (_, _, _) => SessionAudioRoutesAsync(deadline.Token,
            (ok, label) => { Expect(ok, label); checks++; }));
        Console.WriteLine($"Session audio: {checks} assertions");
    }

    private static async Task SessionAudioRoutesAsync(CancellationToken token, Action<bool, string> check)
    {
        var variables = SessionAudioVariables;
        var prior = variables.Select(Environment.GetEnvironmentVariable).ToArray();
        using var store = new SessionWebTransportStoreTests.TestStore();
        using var package = new TempStaticRoot();
        var module = Path.Combine(package.Path, "grc_fmod");
        File.WriteAllText(module, "test module placeholder");
        try
        {
            foreach (var name in variables) Environment.SetEnvironmentVariable(name, null);
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, "https://client.example");
            SessionAudioJoin(check);
            await SessionAudioOfferAsync(module, token, check);
            SessionAudioLaunch(module, check);
            GrcFmodModule.SetPackageForTest(module);
            await SessionAudioSeatAsync(token, check);
            await SessionAudioHostViewAsync(token, check);
            await SessionAudioReusedSeatAsync(token, check);
            await SessionListeningAsync(token, check);
        }
        finally
        {
            GrcFmodModule.SetPackageForTest(null);
            for (var index = 0; index < variables.Length; index++)
                Environment.SetEnvironmentVariable(variables[index], prior[index]);
        }
    }

    private static void SessionAudioJoin(Action<bool, string> check)
    {
        bool Accepted(string join)
        {
            try { return SessionWire.Join(SessionWire.Parse(Encoding.UTF8.GetBytes(join))) == "Alex"; }
            catch (JsonException) { return false; }
        }
        check(Accepted(AudioJoinText), "a join asks for sound beside minor 1");
        check(Accepted(AudioJoinText[..^1] + ",\"webTransport\":true}"), "and beside WebTransport");
        check(!Accepted(SessionJoinText[..^1] + ",\"audio\":true}"), "it is refused without minor");
        foreach (var value in new[] { "false", "1", "\"true\"", "null", "{}", "[true]" })
            check(!Accepted(AudioJoinText.Replace("\"audio\":true", "\"audio\":" + value)), $"audio {value} is refused");
    }

    private static HeadlessClientManager SessionAudioManager(bool capture = true)
        => new(_ => null, readinessProbe: null, sharedRelay: true, registerProcessExit: false,
            streamingConfig: capture ? new("extension", "calibration") : null,
            captureLoadProbe: RenderCaptureLoadProbeTests.NoNativeProbe());

    private static async Task SessionAudioOfferAsync(string module, CancellationToken token,
        Action<bool, string> check)
    {
        foreach (var capture in new[] { true, false })
        {
            using var root = new TempStaticRoot();
            using var manager = SessionAudioManager(capture);
            using var access = new TestHostBrowserAccess();
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
                isHeadlessClient: false, headlessManager: manager, hostBrowserAccess: access,
                rendererSwapHost: new SessionHost());
            await server.StartAsync();
            async Task<string> Offer(bool present, string? host, string? audio, bool minor1)
            {
                GrcFmodModule.SetPackageForTest(present ? module : module + ".absent");
                Environment.SetEnvironmentVariable(GrcAudioCue.EnvironmentVariable, host);
                Environment.SetEnvironmentVariable("COUCHCOOP_AUDIO", audio);
                return Encoding.UTF8.GetString(await SessionArtifactAsync(server,
                    "/client/session/offer.json" + (minor1 ? "?minor=1" : ""), secure: true, token));
            }
            string usual = await Offer(false, null, null, false), usualMinor = await Offer(false, null, null, true);
            var offered = usualMinor.Replace("\"languages\":", "\"audio\":true,\"languages\":");
            check(offered != usualMinor && !usualMinor.Contains("audio", StringComparison.Ordinal),
                "without the module file there is no offer");
            foreach (var host in new[] { null, "gsw" })
            {
                check(await Offer(true, host, null, true) == (capture ? offered : usualMinor),
                    $"sound is offered only with streaming seats ({capture}, {host})");
                check(await Offer(true, host, null, false) == usual, "never without minor 1");
                check(await Offer(true, host, "off", true) == usualMinor, "COUCHCOOP_AUDIO=off offers nothing");
                check(await Offer(false, host, null, true) == usualMinor, "an absent module offers nothing");
            }
        }
        Environment.SetEnvironmentVariable(GrcAudioCue.EnvironmentVariable, null);
        Environment.SetEnvironmentVariable("COUCHCOOP_AUDIO", null);
    }

    private static void SessionAudioLaunch(string module, Action<bool, string> check)
    {
        foreach (var (present, host, audio, expected) in new (bool, string?, string?, string?)[]
        {
            (true, null, null, "session"), (true, "1", null, "session"), (true, "gsw", null, "gsw"),
            (false, null, null, null), (false, "gsw", null, null),
            (true, null, "off", null), (true, "gsw", "off", null),
        })
        {
            GrcFmodModule.SetPackageForTest(present ? module : module + ".absent");
            Environment.SetEnvironmentVariable(GrcAudioCue.EnvironmentVariable, host);
            Environment.SetEnvironmentVariable("COUCHCOOP_AUDIO", audio);
            using var root = new TempStaticRoot();
            using var manager = SessionAudioManager();
            var port = FreePort();
            manager.StreamingHubPortForSlot = _ => port;
            manager.StreamingSeatLanContext = () => new([], null, null, null);
            var psi = new ProcessStartInfo();
            StreamingSeatLaunch.ClearInherited(psi);
            manager.ApplyStreamingSeatLocked(1, psi, root.Path);
            var label = $"module {(present ? "present" : "absent")}, host {host ?? "unset"}, audio {audio ?? "unset"}";
            check(psi.Environment.TryGetValue("GRC_LIVE_LISTEN", out _), label + ": a streaming seat");
            check(psi.Environment.TryGetValue(GrcAudioCue.EnvironmentVariable, out var value) == (expected is not null)
                && value == expected, label + ": the seat's value");
            check(psi.Environment.TryGetValue("GRC_LIVE_TRACKS", out var tracks) == (expected is not null)
                && (expected is null || tracks == "audio"), label + ": the track grant");
        }
        Environment.SetEnvironmentVariable(GrcAudioCue.EnvironmentVariable, null);
        Environment.SetEnvironmentVariable("COUCHCOOP_AUDIO", null);
    }

    // The seat's own answer, on the private pipe the allocating host uses.
    private static async Task SessionAudioSeatAsync(CancellationToken token, Action<bool, string> check)
    {
        using var root = new TempStaticRoot();
        var renderer = new SessionHost();
        await using var seat = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
            new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
            isHeadlessClient: true, rendererSwapHost: renderer);
        await seat.StartAsync();
        var endpoint = SeatBrowserPipe.EndpointFor(Guid.NewGuid().ToString("N"));
        var credential = new string('b', 64);
        await using var pipe = SeatBrowserPipe.Start(endpoint, credential, seat.ServeAsync);
        var released = 0;
        async Task<string> Descriptor(string join)
        {
            using var link = await SeatBrowserPipe.ConnectSessionAsync(endpoint, credential, true, token);
            Task Send(string text) => link.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(),
                WebSocketMessageType.Text, true, token).AsTask();
            await Send(join);
            JsonElement? message;
            do { message = await SessionWire.ReadAsync(link, token); }
            while (message is { } update && update.GetProperty("type").GetString() != "stream");
            await Send("""{"type":"leave","viewGeneration":1}""");
            while (await SessionWire.ReadAsync(link, token) is not null) { }
            Expect(renderer.Releases == ++released, "the seat is free for the next viewer");
            return message!.Value.GetProperty("descriptor").GetRawText();
        }
        var plain = await Descriptor(SessionJoinText);
        check(await Descriptor(AudioJoinText) == plain, "no track, no member");
        using (GrcAudioCueTests.ArmedSeat(renderer.Token, SeatAudioToken))
        {
            check(await Descriptor(SessionJoinText) == plain, "nothing unasked");
            check(await Descriptor(AudioJoinText)
                    == plain[..^1] + $",\"audio\":{{\"token\":\"{SeatAudioToken}\"}}}}",
                "the seat adds its audio credential, and nothing else");
        }
    }

    // The main host's own view has no track, whatever its process holds.
    private static async Task SessionAudioHostViewAsync(CancellationToken token, Action<bool, string> check)
    {
        var renderer = new SessionHost();
        using var armed = GrcAudioCueTests.ArmedSeat(renderer.Token, SeatAudioToken);
        await WithSessionServerAsync(renderer, async (server, _, _) =>
        {
            var viewer = await ConnectSessionAsync(server, token);
            using var socket = viewer.Socket;
            await SendControlAsync(socket, AudioJoinText);
            var descriptor = await StreamDescriptorAsync(socket);
            check(!descriptor.TryGetProperty("audio", out _), "the host's own view names no audio track");
            check(await AskAsync(socket, true) == "unavailable" && await AskAsync(socket, false) == "off",
                "and answers that it has none");
            await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
            await viewer.Done.WaitAsync(token);
        });
    }

    // A seat launched for a browser page serves the session client that takes it over, with no setting on the host.
    private static async Task SessionAudioReusedSeatAsync(CancellationToken token, Action<bool, string> check)
    {
        foreach (var asked in new[] { true, false })
        {
            var port = FreePort();
            await WithWebTransportRigAsync(null, token, async rig =>
            {
                using var armed = GrcAudioCueTests.ArmedSeat(rig.Renderer.Token, SeatAudioToken);
                var earlier = Guid.NewGuid();
                var launching = rig.Manager.EnsureHeadlessAsync(earlier, "Alex", token);
                await rig.StartPipeAsync(token);
                Expect(await launching is not null, "the browser viewer's seat is ready");
                rig.Manager.MarkDetached(earlier);
                var viewer = await rig.JoinAsync(asked ? AudioJoinText : SessionJoinText, token);
                using var socket = viewer.Socket;
                check(rig.Launches[0][GrcAudioCue.EnvironmentVariable] == "session",
                    "a browser viewer's seat carries the track");
                check(viewer.Descriptor.TryGetProperty("audio", out var member) == asked
                    && (!asked || member.GetProperty("token").GetString() == SeatAudioToken),
                    $"the host relays the credential to the client that asked ({asked})");
                await rig.LeaveAsync(socket, viewer.Done, token);
            }, port, hostPort: 12345);
        }
    }
}
