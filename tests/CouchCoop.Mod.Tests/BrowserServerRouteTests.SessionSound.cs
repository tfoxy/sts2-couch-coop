using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CouchCoop.MirrorProtocol.Envelopes;
using CouchCoop.Mod.Audio.Seat;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;
using MegaCrit.Sts2.Core.Saves;
using static TestAssert.InvalidOperation;

// The game's four volumes as session settings: who is told them, who may set one, and what setting one does.
internal sealed partial class BrowserServerRouteTests
{
    private const string SoundKeys =
        "\"game_master_volume\",\"game_music_volume\",\"game_effects_volume\",\"game_ambience_volume\"";

    private static async Task SessionSoundRoutesAsync(CancellationToken token, Action<bool, string> check)
    {
        var priorGame = SeatGameSound.Current;
        var priorTouch = SessionTouch.Process;
        var save = new SettingsSave { VolumeMaster = .2f, VolumeBgm = .254f, VolumeSfx = .756f, VolumeAmbience = 1 };
        var calls = new ConcurrentQueue<(string Setter, float Value)>();
        // The game's setters reach the seat's hooks, also when a request calls them.
        Action<float> Call(string setter, string? hook = null) => value =>
        {
            calls.Enqueue((setter, value));
            if (hook is not null) SeatGameSoundTests.Hook(hook, value);
        };
        (string, float)[] Called()
        {
            var called = calls.ToArray();
            calls.Clear();
            return called;
        }
        SeatGameSound.Current = new(() => save, Call("master", "SkipMasterVolume"), Call("music", "SkipBgmVolume"),
            Call("effects", "SkipSfxVolume"), Call("ambience", "SkipAmbienceVolume"), Call("sample-master"),
            Call("sample-effects"));
        try
        {
            SessionTouch.Process = new TouchModControl(seat: true, _ => { });
            await GameMainThread.InvokeAsync(() =>
            {
                SessionTouch.Process.DecideNothing("test");
                return Task.FromResult(true);
            });
            SessionSoundParserChecks(check);
            SessionSoundLegacyChecks(check);
            await SessionSoundSeatAsync(token, check, save, Called);
            await SessionSoundHostViewAsync(token, check, save, Called);
            await SessionSoundRelayedAsync(token, check, save, Called);
            await SharedSeatSettingsAsync(token, check, save, Called);
        }
        finally
        {
            SeatGameSound.Current = priorGame;
            SessionTouch.Process = priorTouch;
        }
    }

    private static void SessionSoundParserChecks(Action<bool, string> check)
    {
        Dictionary<GameVolume, int>? Parsed(string values, bool minor1Profile = true)
        {
            var sound = minor1Profile ? new Dictionary<GameVolume, int>() : null;
            try
            {
                _ = SessionWire.Settings(SessionWire.Parse(Encoding.UTF8.GetBytes(SettingsRequest(values))),
                    profile: true, [], [], sound);
                return sound ?? [];
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
        }
        foreach (var (value, percent) in new[] { ("0", 0), ("50", 50), ("50.0", 50), ("1e2", 100), ("100", 100) })
            check(Parsed("\"game_music_volume\":" + value)?.GetValueOrDefault(GameVolume.Music, -1) == percent,
                $"volume {value} is taken");
        foreach (var value in new[] { "101", "-1", "1.5", "\"50\"", "true", "null", "[50]", "{}" })
            check(Parsed("\"game_music_volume\":" + value) is null, $"volume {value} is refused");
        check(Parsed("\"game_music_volume\":50", minor1Profile: false) is null,
            "a volume is unknown to a view without the minor or the profile");
    }

    // The browser page's settings request shares no member with the session's volumes.
    private static void SessionSoundLegacyChecks(Action<bool, string> check)
    {
        check(!typeof(BrowserSettingsRequestEnvelope).GetProperties()
                .Any(property => property.Name.Contains("Volume", StringComparison.OrdinalIgnoreCase)),
            "the shared settings envelope carries no volume");
        var legacy = JsonSerializer.Deserialize<BrowserSettingsRequestEnvelope>(
            """{"type":"settings","game_master_volume":10,"gameMasterVolume":10}""", BrowserJson.Options);
        check(legacy == new BrowserSettingsRequestEnvelope("settings"), "the legacy route reads nothing of it");
    }

    // The game's own settings screen: it holds the level in its settings, then calls the setter. On the game thread.
    private static void MoveSlider(SettingsSave save, GameVolume volume, float level)
    {
        switch (volume)
        {
            case GameVolume.Master: save.VolumeMaster = level; SeatGameSoundTests.Hook("SkipMasterVolume", level); break;
            case GameVolume.Music: save.VolumeBgm = level; SeatGameSoundTests.Hook("SkipBgmVolume", level); break;
            case GameVolume.Effects: save.VolumeSfx = level; SeatGameSoundTests.Hook("SkipSfxVolume", level); break;
            default: save.VolumeAmbience = level; SeatGameSoundTests.Hook("SkipAmbienceVolume", level); break;
        }
    }

    private static Task OnGameThread(Action change) => GameMainThread.InvokeAsync(() =>
    {
        change();
        return Task.FromResult(true);
    });

    // What a record that tells volumes chosen in the game holds, in the order they were chosen.
    private static string Chosen(params (string Key, int Percent)[] choices) => SettingsRecord(
        string.Join(",", choices.Select(choice => $"\"{choice.Key}\":{choice.Percent}")),
        $""","chosen":[{string.Join(",", choices.Select(choice => $"\"{choice.Key}\""))}]""");

    private static bool SoundIsWatched() => typeof(SeatGameSound)
        .GetField("Applied", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null) is not null;

    private static string AudioProfileJoin => AudioJoinText.Replace("\"layer\":\"C\"", "\"layer\":\"B\"");

    private static async Task SessionSoundSeatAsync(CancellationToken token, Action<bool, string> check,
        SettingsSave save, Func<(string, float)[]> called)
    {
        const string held = "\"refresh_rate\":60,\"stream_freeze_spines\":false";
        const string sound = "\"game_master_volume\":20,\"game_music_volume\":25,\"game_effects_volume\":76,"
            + "\"game_ambience_volume\":100";
        const string seated = ""","unavailable":[],"sharedScreen":false""";
        const string without = ""","unavailable":[""" + SoundKeys + """],"sharedScreen":false""";
        using var root = new TempStaticRoot();
        var renderer = new SessionHost();
        await using var seat = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
            new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
            isHeadlessClient: true, rendererSwapHost: renderer);
        await seat.StartAsync();
        var endpoint = SeatBrowserPipe.EndpointFor(Guid.NewGuid().ToString("N"));
        var credential = new string('b', 64);
        await using var pipe = SeatBrowserPipe.Start(endpoint, credential, seat.ServeAsync);

        async Task View(string join, Func<Func<string, Task>, Func<Task<JsonElement>>, Task> body)
        {
            using var link = await SeatBrowserPipe.ConnectSessionAsync(endpoint, credential, true, token);
            Task Send(string record) => link.SendAsync(Encoding.UTF8.GetBytes(record).AsMemory(),
                WebSocketMessageType.Text, true, token).AsTask();
            // A view that was denied an invalid request is closed by the seat.
            var denied = false;
            async Task<JsonElement> Next()
            {
                while (true)
                {
                    var record = await SessionWire.ReadAsync(link, token, fromProfileSeat: true)
                        ?? throw new IOException("the seat closed the view");
                    var type = record.GetProperty("type").GetString();
                    denied |= type == "denied";
                    if (type is "settings" or "denied") return record;
                }
            }
            var released = renderer.Releases;
            await Send(join);
            await body(Send, Next);
            if (!denied) await Send("""{"type":"leave","viewGeneration":1}""");
            try { while (await SessionWire.ReadAsync(link, token, fromProfileSeat: true) is not null) { } }
            catch (WebSocketException) when (denied) { }
            Expect(renderer.Releases == released + 1, "the seat is free for the next viewer");
        }

        async Task Unheard(string join, string label) => await View(join, async (send, next) =>
        {
            var first = await next();
            check(SameJson(first, SettingsRecord(held, without)), $"{label}: {first.GetRawText()}");
            await OnGameThread(() => MoveSlider(save, GameVolume.Music, .9f));
            save.VolumeBgm = .254f;
            await send(SettingsRequest("\"game_master_volume\":10,\"game_effects_volume\":10"));
            var answer = await next();
            check(SameJson(answer, SettingsRecord("")) && called().Length == 0,
                $"{label}: a request changes nothing: {answer.GetRawText()}");
        });

        await Unheard(AudioProfileJoin, "no capture audio in the seat");
        using var armed = GrcAudioCueTests.ArmedSeat(renderer.Token, SeatAudioToken);
        await Unheard(ProfileJoinText[..^1] + ",\"minor\":1}", "a join that does not ask for sound");

        await View(AudioProfileJoin, async (send, next) =>
        {
            var first = await next();
            check(SameJson(first, SettingsRecord(held + "," + sound, seated)),
                $"the seat's own volumes, in whole percent: {first.GetRawText()}");
            async Task Asked(string values, string answered, params (string, float)[] expected)
            {
                await send(SettingsRequest(values));
                var answer = await next();
                var made = called();
                check(SameJson(answer, SettingsRecord(answered)) && made.SequenceEqual(expected),
                    $"{values} is answered {answer.GetRawText()} after {string.Join(' ', made)}");
            }
            await Asked("\"game_music_volume\":50.0", "\"game_music_volume\":50", ("music", .5f));
            check(save.VolumeBgm == .5f, "the seat's settings hold the level");
            await Asked("\"game_master_volume\":0,\"game_effects_volume\":80,\"game_ambience_volume\":30,\"refresh_rate\":12",
                "\"refresh_rate\":12,\"game_master_volume\":0,\"game_effects_volume\":80,\"game_ambience_volume\":30",
                ("master", 0f), ("sample-master", 0f), ("effects", .8f), ("sample-effects", .8f), ("ambience", .3f));
            await Asked("\"game_music_volume\":50", "\"game_music_volume\":50", ("music", .5f));
        });

        (save.VolumeMaster, save.VolumeBgm, save.VolumeSfx, save.VolumeAmbience) = (.2f, .25f, .8f, .3f);
        check(!SoundIsWatched(), "a view that ended listens to the game's volumes no more");
        await View(AudioProfileJoin, async (send, next) =>
        {
            const string master = "game_master_volume", music = "game_music_volume",
                effects = "game_effects_volume", ambience = "game_ambience_volume";
            _ = await next();
            check(SoundIsWatched(), "a view with a track listens to the game's volumes");
            async Task Told(string expected, string label)
            {
                var record = await next();
                check(SameJson(record, expected), $"{label}: {record.GetRawText()}");
            }
            // An answer that names nothing shows that no record with a volume came before it, and none is left.
            async Task NothingElse(string label)
            {
                await send(SettingsRequest("\"refresh_rate\":12"));
                await Told(SettingsRecord("\"refresh_rate\":12"), label);
            }
            // Holds the next record between its composing and its sending.
            async Task<TaskCompletionSource> Held(Func<Task> cause)
            {
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                renderer.SettingsWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
                renderer.SettingsGate = gate;
                await cause();
                await renderer.SettingsWritten.Task.WaitAsync(token);
                return gate;
            }
            Task Slid(params (GameVolume Volume, float Level)[] moves) => OnGameThread(() =>
            {
                foreach (var (volume, level) in moves) MoveSlider(save, volume, level);
            });

            await Slid((GameVolume.Master, .2f), (GameVolume.Music, .25f), (GameVolume.Effects, .8f),
                (GameVolume.Ambience, .3f));
            await NothingElse("a setter called with the level that holds is no change");
            await OnGameThread(() => SeatGameSoundTests.InBackgroundMute(() =>
            {
                SeatGameSoundTests.Hook("SkipMasterVolume", .05f);
                SeatGameSoundTests.Hook("SkipMasterVolume", 0);
            }));
            await Slid((GameVolume.Music, .4f));
            await Told(Chosen((music, 40)), "a volume set in the game is told as chosen, the background mute is not");
            await NothingElse("and only once");
            await Slid((GameVolume.Ambience, .5f), (GameVolume.Master, .6f), (GameVolume.Effects, 0),
                (GameVolume.Music, .9f), (GameVolume.Music, .35f));
            await Told(Chosen((ambience, 50), (master, 60), (effects, 0), (music, 35)),
                "all four, the newest value of each, in the order they were last chosen");
            await Slid((GameVolume.Music, .5f), (GameVolume.Master, .7f), (GameVolume.Music, .35f));
            await Told(Chosen((master, 70), (music, 35)), "a volume set back where it was is the latest choice");
            await Slid((GameVolume.Music, .5f), (GameVolume.Master, .6f), (GameVolume.Music, .5f));
            await Told(Chosen((music, 50), (master, 60)), "a setter called again with its level is no later choice");

            var gate = await Held(() => Slid((GameVolume.Music, .3f)));
            await Slid((GameVolume.Music, .7f));
            gate.SetResult();
            await Told(Chosen((music, 30)), "the change that was on its way");
            await Told(Chosen((music, 70)), "and then the newest one");
            await NothingElse("and nothing follows");

            called();
            gate = await Held(() => Slid((GameVolume.Music, .4f)));
            await send(SettingsRequest("\"game_music_volume\":75"));
            gate.SetResult();
            await Told(Chosen((music, 40)), "the change in the game, before the request");
            await Told(SettingsRecord("\"game_music_volume\":75"), "the request's change is only its answer");
            await NothingElse("and is not told again");
            check(called().SequenceEqual([("music", .75f)]), "the request set it once");

            gate = await Held(() => send(SettingsRequest("\"game_master_volume\":20")));
            await Slid((GameVolume.Master, .45f));
            gate.SetResult();
            await Told(SettingsRecord("\"game_master_volume\":20"), "the answer that was on its way");
            await Told(Chosen((master, 45)), "and then the later change in the game");
            await NothingElse("and nothing more");
            check(called().SequenceEqual([("master", .2f), ("sample-master", .2f)]), "that request set it once");

            await send(SettingsRequest("\"game_music_volume\":65"));
            await Told(SettingsRecord("\"game_music_volume\":65"), "a request's level");
            await Slid((GameVolume.Music, .65f));
            await NothingElse("is no change when the game then calls the setter with it");
            check(called().SequenceEqual([("music", .65f)]), "only the request set it");
        });
        (save.VolumeMaster, save.VolumeBgm) = (0, .5f);

        // Layer C's names have none of them, and its requests know none.
        await View(AudioJoinText, async (send, next) =>
        {
            var first = await next();
            check(SameJson(first, SettingsRecord("\"refreshRate\":12,\"streamFreezeSpines\":false",
                ""","sharedScreen":false""")), $"layer C is told none: {first.GetRawText()}");
            await send(SettingsRequest("\"game_master_volume\":10"));
            check((await next()).GetProperty("type").GetString() == "denied" && called().Length == 0,
                "and may set none");
        });

        foreach (var (join, label) in new[]
        {
            (ProfileJoinText, "the profile without the minor"),
            (AudioProfileJoin, "a level out of range"),
        })
        {
            await View(join, async (send, next) =>
            {
                var first = await next();
                check(join != ProfileJoinText || !first.GetRawText().Contains("game_", StringComparison.Ordinal),
                    $"{label} is told none: {first.GetRawText()}");
                await send(SettingsRequest($"\"game_master_volume\":{(join == ProfileJoinText ? 10 : 101)}"));
                check((await next()).GetProperty("type").GetString() == "denied" && called().Length == 0
                    && save.VolumeMaster == 0, $"{label} is refused");
            });
        }
        save.VolumeMaster = .2f;
    }

    // The host's own view has no track, whatever its process holds.
    private static async Task SessionSoundHostViewAsync(CancellationToken token, Action<bool, string> check,
        SettingsSave save, Func<(string, float)[]> called)
    {
        var renderer = new SessionHost();
        using var armed = GrcAudioCueTests.ArmedSeat(renderer.Token, SeatAudioToken);
        await WithSessionServerAsync(renderer, async (server, _, _) =>
        {
            var viewer = await ConnectSessionAsync(server, token);
            using var socket = viewer.Socket;
            await SendControlAsync(socket, AudioProfileJoin);
            var first = await NextSettingsAsync(socket);
            check(SameJson(first, SettingsRecord("\"refresh_rate\":60,\"stream_freeze_spines\":false",
                ""","unavailable":[""" + SoundKeys + """],"sharedScreen":true""")),
                $"the host's own view has none: {first.GetRawText()}");
            await OnGameThread(() => MoveSlider(save, GameVolume.Music, .9f));
            await SendControlAsync(socket, SettingsRequest("\"game_master_volume\":10"));
            var answer = await NextSettingsAsync(socket);
            check(SameJson(answer, SettingsRecord("")) && called().Length == 0,
                $"and changes none: {answer.GetRawText()}");
            await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
            await viewer.Done.WaitAsync(token);
        });
    }

    // The host checks a request before it relays it, so it has to know the volumes too.
    private static async Task SessionSoundRelayedAsync(CancellationToken token, Action<bool, string> check,
        SettingsSave save, Func<(string, float)[]> called)
    {
        using var armed = GrcAudioCueTests.ArmedSeat(new SessionHost().Token, SeatAudioToken);
        var first = new TouchModControl(seat: true, _ => { });
        var second = new TouchModControl(seat: true, _ => { });
        await OnGameThread(() =>
        {
            first.DecideNothing("test");
            second.DecideNothing("test");
        });
        await SessionSeatsAsync(token, profile: true, minor1: true, audio: true,
            prepare: (a, b) => (a.Touch, b.Touch) = (first, second), instead: async (a, b) =>
        {
            check(a.First!.Value.GetProperty("values").TryGetProperty("game_music_volume", out _)
                && a.First.Value.GetProperty("unavailable").GetArrayLength() == 0, "a relayed seat tells its volumes");
            called();
            await SendControlAsync(a.Socket, SettingsRequest("\"game_music_volume\":30"));
            var answer = await NextControlAsync(a.Socket, token);
            var made = called();
            check(SameJson(answer, SettingsRecord("\"game_music_volume\":30")) && made.SequenceEqual([("music", .3f)]),
                $"and takes one from its viewer: {answer.GetRawText()}");
            await OnGameThread(() => MoveSlider(save, GameVolume.Music, .55f));
            var told = await NextControlAsync(a.Socket, token);
            check(SameJson(told, Chosen(("game_music_volume", 55))),
                $"and tells it what was set in the game: {told.GetRawText()}");
            await SendControlAsync(a.Socket, """{"type":"leave","viewGeneration":1}""");
            await SendControlAsync(b.Socket, """{"type":"leave","viewGeneration":1}""");
        });
    }

    private static async Task SharedSeatSettingsAsync(CancellationToken token, Action<bool, string> check,
        SettingsSave save, Func<(string, float)[]> called)
    {
        using var armed = GrcAudioCueTests.ArmedSeat(new SessionHost().Token, SeatAudioToken);
        var sharing = SessionRenderer.SharingEnabled;
        var control = new TouchModControl(seat: true, _ => { });
        await OnGameThread(() => control.DecideNothing("test"));
        const string music = "game_music_volume";
        const string seated = ""","sharedScreen":false""";
        const string leave = """{"type":"leave","viewGeneration":1}""";
        try
        {
            SessionRenderer.SharingEnabled = true;
            await SessionSeatsAsync(token, profile: true, minor1: true, audio: true,
                prepare: (a, _) => a.Touch = control, sharedSettings: async (a, first, seat, open) =>
                {
                    check(!first.TryGetProperty("inUse", out _), "the first seat viewer joins alone");
                    async Task Told(ClientWebSocket socket, string expected, string label)
                    {
                        var record = await NextSettingsAsync(socket);
                        check(SameJson(record, expected), $"{label}: {record.GetRawText()}");
                    }
                    async Task Ask(ClientWebSocket socket, string values, string expected)
                    {
                        await SendControlAsync(socket, SettingsRequest(values));
                        await Told(socket, expected, "the requesting seat viewer's answer");
                    }

                    await Ask(a, "\"game_music_volume\":40", SettingsRecord("\"game_music_volume\":40"));
                    var b = await open(AudioProfileJoin);
                    using var second = b.Socket;
                    check(b.First.GetProperty("inUse").GetBoolean()
                        && b.First.GetProperty("values").GetProperty(music).GetInt32() == 40,
                        "the second seat viewer inherits the volume");
                    await OnGameThread(() => MoveSlider(save, GameVolume.Music, .45f));
                    foreach (var socket in new[] { a, second })
                        await Told(socket, SettingsRecord("\"game_music_volume\":45"), "no input yet, no volume choice");

                    seat.Sink!.OnAction = () => MoveSlider(save, GameVolume.Music, .6f);
                    await SendControlAsync(a, InputRequest(1, """{"kind":"key","key":"Space","pressed":true}"""));
                    await Told(a, Chosen((music, 60)), "the volume control was used by the first seat viewer");
                    await Told(second, SettingsRecord("\"game_music_volume\":60"), "the second hears only the value");
                    seat.Sink.OnAction = null;
                    called();
                    await Ask(second, "\"game_music_volume\":70", SettingsRecord("\"game_music_volume\":70"));
                    await Told(a, SettingsRecord("\"game_music_volume\":70"), "a request is a choice to neither seat viewer");
                    check(called().SequenceEqual([("music", .7f)]), "the shared volume request sets it once");

                    var c = await open(AudioJoinText);
                    using var plain = c.Socket;
                    check(SameJson(c.First, SettingsRecord("\"refreshRate\":30,\"streamFreezeSpines\":false",
                        seated + ""","inUse":true""")), $"C inherits the seat's frame limit: {c.First.GetRawText()}");
                    await Ask(plain, "\"refreshRate\":24,\"streamFreezeSpines\":true",
                        SettingsRecord("\"refreshRate\":24,\"streamFreezeSpines\":true", seated));
                    foreach (var socket in new[] { a, second })
                        await Told(socket, SettingsRecord("\"refresh_rate\":24,\"stream_freeze_spines\":true"),
                            "C's rate and animation choice reach the profiled viewer");
                    await Ask(a, "\"refresh_rate\":36,\"stream_freeze_spines\":false",
                        SettingsRecord("\"refresh_rate\":36,\"stream_freeze_spines\":false"));
                    await Told(second, SettingsRecord("\"refresh_rate\":36,\"stream_freeze_spines\":false"),
                        "the other profile sees the rate and animation choice");
                    await Told(plain, SettingsRecord("\"refreshRate\":36,\"streamFreezeSpines\":false", seated),
                        "the C viewer sees the rate and animation choice");

                    await SendControlAsync(second, """{"type":"fallback","viewGeneration":1,"layer":"C"}""");
                    await Ask(second, "\"refreshRate\":40", SettingsRecord("\"refreshRate\":40", seated));
                    await Told(a, SettingsRecord("\"refresh_rate\":40"), "the fallen viewer can change the profile's rate");
                    await Told(plain, SettingsRecord("\"refreshRate\":40", seated), "the original C viewer sees the change");
                    await Ask(a, "\"refresh_rate\":50", SettingsRecord("\"refresh_rate\":50"));
                    foreach (var socket in new[] { plain, second })
                        await Told(socket, SettingsRecord("\"refreshRate\":50", seated), "both C viewers see the profile's change");

                    var old = await open(ProfileJoinText);
                    using var oldSocket = old.Socket;
                    check(SameJson(old.First, SettingsRecord("\"refresh_rate\":50,\"stream_freeze_spines\":false")),
                        $"the minorless profile sees the held limit: {old.First.GetRawText()}");
                    await SendControlAsync(oldSocket, """{"type":"fallback","viewGeneration":1,"layer":"C"}""");
                    await Ask(oldSocket, "\"refreshRate\":22", SettingsRecord("\"refreshRate\":22"));
                    await Told(a, SettingsRecord("\"refresh_rate\":22"), "the minorless C viewer can change the profile's rate");
                    foreach (var socket in new[] { plain, second })
                        await Told(socket, SettingsRecord("\"refreshRate\":22", seated), "both C viewers hear the minorless viewer's change");
                    await Ask(a, "\"refresh_rate\":24", SettingsRecord("\"refresh_rate\":24"));
                    await Told(oldSocket, SettingsRecord("\"refreshRate\":24"), "the minorless fallback sees the profile's rate");
                    foreach (var socket in new[] { plain, second })
                        await Told(socket, SettingsRecord("\"refreshRate\":24", seated), "the other C viewers see the profile's rate");
                    await SendControlAsync(oldSocket, leave);
                    await old.Done.WaitAsync(token);

                    await SendControlAsync(second, leave);
                    await b.Done.WaitAsync(token);
                    await SendControlAsync(plain, leave);
                    await c.Done.WaitAsync(token);
                });
        }
        finally { SessionRenderer.SharingEnabled = sharing; }
    }
}
