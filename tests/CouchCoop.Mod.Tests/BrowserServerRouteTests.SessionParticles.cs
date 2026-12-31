using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;

internal sealed partial class BrowserServerRouteTests
{
    private const string ParticlesOn = "\"still_particles\":true";
    private const string ParticlesOff = "\"still_particles\":false";
    private static bool StillParticles(JsonElement record) => record.GetProperty("values").GetProperty("still_particles").GetBoolean();

    private static async Task SessionParticleSettingsAsync(CancellationToken token, Action<bool, string> check)
    {
        const string leave = """{"type":"leave","viewGeneration":1}""";
        var join = ProfileJoinText.Replace("parametersOnly", "host")[..^1] + ",\"minor\":1}";
        var prior = SessionTouch.Process;
        foreach (var (profile, minor, value, accepted) in new[]
        {
            (true, true, "true", true), (true, true, "false", true), (true, true, "1", false),
            (true, false, "true", false), (false, true, "true", false), (false, false, "true", false),
        })
        {
            bool valid;
            try
            {
                var record = SessionWire.Parse(Encoding.UTF8.GetBytes(SettingsRequest("\"still_particles\":" + value)));
                valid = SessionWire.Settings(record, profile, minor1: minor).StreamStaticParticles is not null;
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { valid = false; }
            check(valid == accepted, $"still_particles request type and minor gating: {profile}, {minor}, {value}");
        }
        try
        {
            foreach (var headless in new[] { false, true })
            {
                CouchCoopStreamStaticParticles.ConfigureInstance(headlessSeat: false, headlessDisplay: headless);
                var host = new SessionHost { Mode = null, StillParticles = CouchCoopStreamStaticParticles.StillParticles,
                    ParticleSettingApplied = CouchCoopStreamStaticParticles.SetStillParticles };
                await WithSessionServerAsync(host, async (server, _, _) =>
                {
                    var control = SessionTouch.Process = new TouchModControl(seat: false, _ => { });
                    await OnGameThread(() => control.DecideNothing("test"));
                    async Task<(ClientWebSocket Socket, Task Done, JsonElement First)> Join(string request)
                    {
                        var link = await ConnectSessionAsync(server, token);
                        await SendControlAsync(link.Socket, request);
                        return (link.Socket, link.Done, await NextSettingsAsync(link.Socket));
                    }
                    async Task Leave(ClientWebSocket socket, Task done)
                    {
                        await SendControlAsync(socket, leave);
                        await done.WaitAsync(token);
                        await FlushGameThreadAsync(token);
                    }
                    async Task Ask(ClientWebSocket socket, bool value)
                    {
                        await SendControlAsync(socket, SettingsRequest(value ? ParticlesOn : ParticlesOff));
                        check(SameJson(await NextSettingsAsync(socket), SettingsRecord(value ? ParticlesOn : ParticlesOff)),
                            "every request gets the held particle value, even when it did not change");
                    }

                    var a = await Join(join);
                    using var first = a.Socket;
                    check(StillParticles(a.First) == headless && !a.First.TryGetProperty("inUse", out _)
                        && host.Applied.IsEmpty, "an unshared host reports the process default without a request");
                    var b = await Join(join);
                    using var second = b.Socket;
                    check(StillParticles(b.First) == headless && b.First.GetProperty("inUse").GetBoolean(),
                        "another device is told the running setting and that its screen is in use");
                    if (!headless)
                    {
                        var profile = Encoding.UTF8.GetString(await SessionArtifactAsync(server,
                            "/client/session/profile.json?minor=1", true, token));
                        await CheckParticleClientAsync(profile, a.First, b.First, token, check);
                        using var definitions = JsonDocument.Parse(profile);
                        check(definitions.RootElement.GetProperty("presets").EnumerateArray()
                            .All(preset => !preset.GetProperty("values").TryGetProperty("still_particles", out _)),
                            "presets leave the screen's particle setting alone");
                    }
                    await Ask(first, !headless);
                    check(SameJson(await NextSettingsAsync(second), SettingsRecord(headless ? ParticlesOff : ParticlesOn)),
                        "the other device is told the change of the screen's setting");
                    await Ask(second, !headless);
                    await Leave(first, a.Done);
                    await Leave(second, b.Done);
                    check(host.StillParticles != headless, "the setting survives the last viewer leaving");
                    var returning = await Join(join);
                    using var returned = returning.Socket;
                    check(StillParticles(returning.First) != headless && !returning.First.TryGetProperty("inUse", out _),
                        "the returning device is told the retained setting, and may send its stored wish");
                    await Ask(returned, headless);
                    check(host.StillParticles == headless, "a stored wish reaches the screen when sent by its only viewer");
                    await Leave(returned, returning.Done);

                    if (!headless)
                    {
                        CouchCoopStreamStaticParticles.SetArmed(true);
                        var legacy = await ConnectSessionAsync(server, token, origin: null, path: "/ws?" + StreamingQuery);
                        using var page = legacy.Socket;
                        using (await ReadSessionAsync(page)) { }
                        await SendRendererAsync(page, "stream");
                        await SendControlAsync(page, """{"type":"settings","streamStaticParticles":true}""");
                        await PingLegacy();
                        check(host.Pages.Any(p => p.Requested) && server.StreamParticleFreezeDesiredForTest
                            && CouchCoopStreamStaticParticles.FreezeRequested && !host.StillParticles,
                            "the legacy stream page can opt in when the screen setting is off");
                        var mixed = await Join(join);
                        using var session = mixed.Socket;
                        check(!StillParticles(mixed.First) && mixed.First.GetProperty("inUse").GetBoolean()
                            && !server.StreamParticleFreezeDesiredForTest && !CouchCoopStreamStaticParticles.FreezeRequested,
                            "a session viewer inhibits the legacy wish, and sees the screen setting");
                        await Ask(session, true);
                        check(CouchCoopStreamStaticParticles.FreezeRequested, "the screen setting can hold beside a legacy viewer");
                        await SendControlAsync(page, """{"type":"settings","streamStaticParticles":false}""");
                        await PingLegacy();
                        check(CouchCoopStreamStaticParticles.FreezeRequested, "a legacy viewer cannot override the screen setting");
                        await Ask(session, false);
                        check(!CouchCoopStreamStaticParticles.FreezeRequested, "the session viewer can release particles again");
                        await SendControlAsync(page, """{"type":"settings","streamStaticParticles":true}""");
                        await PingLegacy();
                        check(!CouchCoopStreamStaticParticles.FreezeRequested, "the legacy vote waits until the session leaves");
                        await Leave(session, mixed.Done);
                        check(await WaitForAsync(() => CouchCoopStreamStaticParticles.FreezeRequested),
                            "the remaining legacy viewer's wish holds again");
                        page.Abort();
                        await legacy.Done.WaitAsync(token);
                        check(!CouchCoopStreamStaticParticles.FreezeRequested, "the last page leaves with the screen setting still off");
                        CouchCoopStreamStaticParticles.SetArmed(false);

                        async Task PingLegacy()
                        {
                            await SendControlAsync(page, """{"type":"ping","t0":1}""");
                            _ = await ReadNextWsMessageOfTypeAsync(page, "pong");
                        }
                    }

                    var old = await Join(ProfileJoinText.Replace("parametersOnly", "host"));
                    using var oldSocket = old.Socket;
                    check(SameJson(old.First, SettingsRecord("\"refresh_rate\":60,\"stream_freeze_spines\":false")),
                        "a minorless profile still receives its original settings record");
                    await SendControlAsync(oldSocket, SettingsRequest(ParticlesOn));
                    check((await NextControlAsync(oldSocket, token)).GetProperty("type").GetString() == "denied"
                        && host.StillParticles == headless, "the new key is refused without the minor");
                    await oldSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
                    await old.Done.WaitAsync(token);
                });
            }
        }
        finally
        {
            SessionTouch.Process = prior;
            CouchCoopStreamStaticParticles.SetArmed(false);
            CouchCoopStreamStaticParticles.SetDesired(false);
            CouchCoopStreamStaticParticles.ConfigureInstance(false, false);
        }
    }

    // The optional built client core runs against the actual profile and records from the host's own screen.
    // The C# suite can also run in checkouts without the native client's build products.
    private static async Task CheckParticleClientAsync(string profile, JsonElement alone, JsonElement shared,
        CancellationToken token, Action<bool, string> check)
    {
        if (Environment.GetEnvironmentVariable("COUCHCOOP_TEST_CLIENT_CORE") is not { Length: > 0 } core) return;
        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { "tests/CouchCoop.Mod.Tests/session-still-particles-core.mjs", core },
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start Node.");
        await process.StandardInput.WriteAsync(JsonSerializer.Serialize(new { profile, alone, shared }));
        process.StandardInput.Close();
        var output = await process.StandardOutput.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        check(process.ExitCode == 0, "the client resolves the windowed host's particle setting: " + output);
        Console.WriteLine(output.Trim());
    }

    private static async Task RelayedParticleSettingsAsync(CancellationToken token, Action<bool, string> check)
    {
        const string leave = """{"type":"leave","viewGeneration":1}""";
        var join = ProfileJoinText[..^1] + ",\"minor\":1}";
        var relay = new SeatSettingsRelay();
        using var full = JsonDocument.Parse(SettingsRecord(ParticlesOn, ""","unavailable":[],"sharedScreen":false"""));
        using var change = JsonDocument.Parse(SettingsRecord(ParticlesOff));
        check(relay.Told(full.RootElement, profile: true) is not null && relay.Told(change.RootElement, profile: false) is null,
            "a particle change crossing a downgrade to C is dropped");
        await SessionSeatsAsync(token, profile: true, minor1: true,
            sharedSettings: async (socket, first, seat, open) =>
            {
                check(StillParticles(first) && !first.TryGetProperty("inUse", out _), "a headless seat starts with particles held");
                await SendControlAsync(socket, SettingsRequest(ParticlesOff));
                check(SameJson(await NextSettingsAsync(socket), SettingsRecord(ParticlesOff)) && !seat.StillParticles,
                    "a particle setting request reaches the seat through the public host");
                var shared = await open(join);
                using var other = shared.Socket;
                check(!StillParticles(shared.First) && shared.First.GetProperty("inUse").GetBoolean(),
                    "the second device on the seat inherits its held value");
                await SendControlAsync(other, SettingsRequest(ParticlesOn));
                check(SameJson(await NextSettingsAsync(other), SettingsRecord(ParticlesOn)) && seat.StillParticles,
                    "the shared seat accepts the second device's change");
                check(SameJson(await NextSettingsAsync(socket), SettingsRecord(ParticlesOn)),
                    "the first device is told the change through the relay");
                await SendControlAsync(other, leave);
                await shared.Done.WaitAsync(token);
            });
    }
}
