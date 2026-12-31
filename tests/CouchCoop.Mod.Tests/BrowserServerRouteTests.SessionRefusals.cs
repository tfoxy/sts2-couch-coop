using System.Net.WebSockets;
using System.Text.Json;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private const string EffectsRefusal = "Another device shows this screen with a different setting for game effects. Leave and join again. If it keeps happening, that device has to leave first.";
    private const string PictureRefusal = "The picture could not be started. Try again. If it keeps happening, restart the game on the host.";

    private static async Task<string?> DenialAsync(ClientWebSocket socket)
    {
        using var reply = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "denied"));
        return reply.RootElement.GetProperty("text").GetString();
    }

    // Read through the first input answer so a refusal sent to a running viewer cannot go unnoticed.
    private static async Task<JsonElement> UninterruptedResultAsync(ClientWebSocket socket, string type, CancellationToken token)
    {
        while (true)
        {
            using var message = JsonDocument.Parse(await ReadWsMessageAsync(socket, token));
            var record = message.RootElement;
            var current = record.GetProperty("type").GetString();
            if (current == type) return record.Clone();
            Expect(current != "denied" && (!record.TryGetProperty("rendererState", out var state)
                || state.GetProperty("state").GetString() != "failed"), "the running viewer hears no refusal");
        }
    }

    private static async Task UnknownAccessDuringJoinAsync(CancellationToken token, Action<bool, string> check)
    {
        foreach (var revoke in new[] { false, true })
        {
            var host = new SessionHost();
            // Starting the picture also wakes the control loop, as a real renderer does.
            host.ShapeRequested = _ => host.Replace();
            await WithSessionServerAsync(host, async (server, _, access) =>
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                access.Set(false, HostBrowserAccessReasons.Unavailable);
                access.OnStart = () =>
                {
                    host.Replace();
                    access.Set(false, HostBrowserAccessReasons.Unavailable);
                    started.TrySetResult();
                };
                var link = await ConnectSessionAsync(server, token);
                using var socket = link.Socket;
                var grants = new List<bool>();
                async Task<JsonElement> Reply()
                {
                    var reply = JsonSerializer.Deserialize<JsonElement>(await ReadWsMessageAsync(socket, token));
                    if (reply.GetProperty("type").GetString() == "access") grants.Add(reply.GetProperty("allowed").GetBoolean());
                    return reply;
                }
                async Task<JsonElement> Picture()
                {
                    while (true)
                    {
                        var reply = await Reply();
                        var type = reply.GetProperty("type").GetString();
                        if (type == "stream") return reply;
                        Expect(type != "denied", "the joining viewer hears no refusal");
                    }
                }
                await SendControlAsync(socket, SessionJoinText);
                await started.Task.WaitAsync(token);
                var picture = Picture();
                // Let the queued renderer signal reach the joining connection before access is known.
                check(await Task.WhenAny(picture, Task.Delay(150, token)) != picture,
                    "a renderer change cannot finish the wait for initial access");
                access.Set(true);
                var stream = await picture;
                var revision = stream.GetProperty("presentationRevision").GetInt64();
                check(revision == host.SessionPublication.Revision,
                    "the joining viewer gets the replacement picture when access becomes known");
                check(grants.SequenceEqual([true]), "the joining viewer receives one initial grant");
                check((await Reply()).GetProperty("type").GetString() == "settings", "settings follow the stream");
                await SendControlAsync(socket, JsonSerializer.Serialize(new { type = "input", viewGeneration = 1,
                    requestId = 1, sequence = 1, displayedRevision = revision, action = new { kind = "key", key = "Space", pressed = true } }));
                var result = await Reply();
                check(result.GetProperty("type").GetString() == "result" && result.GetProperty("outcome").GetString() == "ok"
                    && grants.SequenceEqual([true]), "queued pre-grant access states do not revoke the new view");
                if (revoke)
                {
                    access.Set(false);
                    check((await Reply()).GetProperty("type").GetString() == "access" && grants.SequenceEqual([true, false]),
                        "a real revocation after the grant is delivered");
                    access.Set(true);
                    check((await Reply()).GetProperty("type").GetString() == "access" && grants.SequenceEqual([true, false, true]),
                        "a later grant is delivered");
                }
                await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
                while (await SessionWire.ReadAsync(socket, token) is { } remaining)
                    check(remaining.GetProperty("type").GetString() != "access", "no further access records before leaving");
                await link.Done.WaitAsync(token);
            });
        }
    }

    private static async Task SessionRefusalsAsync(CancellationToken token, Action<bool, string> check)
    {
        static JsonElement Vectors(string file) => JsonSerializer.Deserialize<JsonElement>(
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "host-vectors", file)));
        var offers = Vectors("refused-offer.json");
        var denials = Vectors("refusals.json");
        const string offer = "/client/session/offer.json";
        const string sharing = "The host is not sharing this screen. Turn sharing on in the game on the host, or join as a player.";
        // The client vectors give examples. For established refusals the host keeps
        // the same actionable wording in both the offer and the control reply.
        static string HostText(string code, JsonElement example) => code switch
        {
            "picture-unsupported" => PictureRefusal,
            "access-off" => sharing,
            _ => example.GetProperty("text").GetString()!,
        };

        async Task CheckOffer(CouchCoopBrowserServer server, bool legacyAutoSeat, string? code)
        {
            var legacy = await SessionArtifactAsync(server, offer, false, token);
            check(legacy.SequenceEqual(SessionWire.Offer(legacyAutoSeat,
                Environment.GetEnvironmentVariable("COUCHCOOP_SETTINGS_ANCHOR"), false)), "unchanged plain offer");
            var actual = JsonSerializer.Deserialize<JsonElement>(
                await SessionArtifactAsync(server, offer + "?minor=1", false, token));
            check(actual.GetProperty("otherPage").GetString() == "/legacy/", "older page offered alongside a refusal or a usable view");
            if (code is null)
            {
                check(actual.GetProperty("autoSeat").GetBoolean() && !actual.TryGetProperty("refusal", out _),
                    "a usable view keeps the offer open");
                return;
            }
            var expected = JsonSerializer.Deserialize<JsonElement>(
                offers.GetProperty(code)[0].GetProperty("input").GetProperty("offer").GetString()!);
            foreach (var field in new[] { "sessionVersion", "minor", "streamVersions", "autoSeat", "hostLobby" })
                check(actual.TryGetProperty(field, out var value) && JsonElement.DeepEquals(value, expected.GetProperty(field)),
                    $"{code} offer matches {field}");
            var refusal = expected.GetProperty("refusal");
            check(JsonElement.DeepEquals(actual.GetProperty("refusal"), JsonSerializer.SerializeToElement(new
            {
                code = refusal.GetProperty("code"), text = HostText(code, refusal),
            })), $"the {code} offer keeps the host's wording");
        }

        async Task<string> Denied(CouchCoopBrowserServer server, string request)
        {
            var link = await ConnectSessionAsync(server, token);
            using var socket = link.Socket;
            await SendControlAsync(socket, request);
            var record = await ReadNextWsMessageOfTypeAsync(socket, "denied");
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
            await link.Done.WaitAsync(token);
            return record;
        }

        async Task Refused(CouchCoopBrowserServer server, string request, string expected, string label)
        {
            var actual = await Denied(server, request);
            check(actual == BrowserJson.Serialize(new { type = "denied", viewGeneration = 1, text = expected }),
                $"{label} refusal: {actual}");
        }

        async Task Coded(CouchCoopBrowserServer server, string code, string? request = null)
        {
            var steps = denials.GetProperty("denied-" + code);
            request ??= steps[1].GetProperty("expected").GetProperty("effects")[0].GetProperty("message").GetRawText();
            var expected = steps[2].GetProperty("input").GetProperty("event").GetProperty("text").GetString()!;
            var example = JsonSerializer.Deserialize<JsonElement>(expected);
            var actual = await Denied(server, request);
            check(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(actual), JsonSerializer.SerializeToElement(new
            {
                type = example.GetProperty("type"), viewGeneration = example.GetProperty("viewGeneration"),
                code = example.GetProperty("code"), text = HostText(code, example),
            })), $"{code} denial: {actual}");
        }

        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RunRead = () => false,
            CapRead = () => 4,
            RosterRead = () => PlayerNameRosterTests.Lobby(),
        };
        await WithSessionServerAsync(new SessionHost(), async (view, _, access) =>
        {
            access.Set(false);
            await Refused(view, SessionJoinText,
                "The host is not sharing this screen. Turn sharing on in the game on the host, or join as a player.",
                "sharing off");
            await CheckOffer(view, true, "access-off");
            await Coded(view, "access-off");
        });

        using var ready = SessionAudioManager();
        facts.RosterRead = () => PlayerNameRosterTests.Run(PlayerNameRosterTests.RunPlayer("p:1", "Alex", true));
        await WithSessionServerAsync(new SessionHost(), async (server, _, access) =>
        {
            access.Set(false);
            await CheckOffer(server, false, "access-off");
            await Coded(server, "access-off");
        }, manager: ready, facts: facts);

        facts.RosterRead = () => PlayerNameRosterTests.Lobby(new RosterLobbySeat("p:1", "Host", null, true));
        var launches = 0;
        using var unavailable = new HeadlessClientManager(_ => { launches++; return null; }, null,
            sharedRelay: true, registerProcessExit: false);
        await WithSessionServerAsync(new SessionHost(), async (server, _, access) =>
        {
            await CheckOffer(server, true, null);
            access.Set(false);
            await CheckOffer(server, true, "picture-unsupported");
            await Coded(server, "picture-unsupported");
            check(launches == 0 && !unavailable.HasNameClaim("Alex"), "no launch or claim without capture");
        }, manager: unavailable, facts: facts);

        var probes = 0;
        var probe = new RenderCaptureLoadProbe(true, _ => { probes++; return 4551; },
            _ => "[libraries]\nwindows.x86_64 = \"windows/render_stream_capture.dll\"");
        using var blocked = new HeadlessClientManager(_ => { launches++; return null; }, null,
            sharedRelay: true, registerProcessExit: false, streamingConfig: new("/capture/example.gdextension", "calibration"),
            captureLoadProbe: probe);
        await WithSessionServerAsync(new SessionHost(), async (server, _, access) =>
        {
            access.Set(false);
            await CheckOffer(server, true, null);
            check(probes == 0, "an offer never loads capture");
            await Coded(server, "picture-unsupported");
            check(probes == 1 && launches == 0, "first-use capture refusal precedes launch");
            access.Set(true);
            await CheckOffer(server, true, "picture-unsupported");
            await Coded(server, "picture-unsupported", SessionJoinText[..^1].Replace("Alex", "Host") + ",\"minor\":1}");
        }, manager: blocked, facts: facts);

        using var manager = new HeadlessClientManager(slot =>
        {
            launches++;
            return null;
        }, (_, _) => Task.FromResult(true), sharedRelay: true, registerProcessExit: false,
            streamingConfig: new("extension", "calibration"), captureLoadProbe: RenderCaptureLoadProbeTests.NoNativeProbe());
        await WithSessionServerAsync(new SessionHost(), async (server, _, _) =>
        {
            facts.RosterRead = () => new RosterFacts(RosterRootScenes.Run, null,
                new RosterRun("host", "p:1", [new("p:1", "Host", null, true, true), new("p:1002", "Bea", null, false, true)]));
            await Coded(server, "name-unknown");
            facts.RosterRead = () => new RosterFacts(RosterRootScenes.LoadGame,
                new RosterLobby("host", "p:1", true, [new("p:1", "Host", null, true),
                    new("p:1002", "Bea", null, false)], ["p:1002"]), null);
            await Coded(server, "name-unknown");
            check(launches == 0 && !manager.HasNameClaim("Alex"), "an unknown name never starts or claims a seat");
            facts.RosterRead = () => PlayerNameRosterTests.Lobby();
            await Refused(server, SessionJoinText,
                "The host could not give you a place in the game. Try again. If it keeps happening, restart the game on the host.",
                "failed launch");
        }, manager: manager, facts: facts);
    }
}
