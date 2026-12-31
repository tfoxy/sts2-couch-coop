using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Localization;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private const string LanguagesOffer = "/client/session/offer.json";
    private const string LanguagesProfile = "/client/session/profile.json";
    private const string LanguagesPlayers = "/client/session/players.json";

    private static string LanguageJoin(string join, string? tag) => join[..^1] + ",\"minor\":1"
        + (tag is null ? "" : ",\"lang\":" + JsonSerializer.Serialize(tag)) + "}";

    internal static async Task RunSessionLanguagesAsync()
    {
        var checks = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var origin = new EnvScope(CouchCoopWebOrigin.ClientOriginVariable, "https://client.example");
        using var profiles = new EnvScope("COUCHCOOP_SESSION_B", "1");
        await SessionLanguagesAsync(stop.Token, (ok, label) => { Expect(ok, label); checks++; });
        Console.WriteLine($"Session languages: {checks} assertions");
    }

    private static async Task SessionLanguagesAsync(CancellationToken token, Action<bool, string> check)
    {
        string[] expectedTags = ["en", "de", "es-419", "es-ES", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "th", "tr", "zh-Hans"];
        var originalTouch = SessionTouch.Process;
        var originalLocale = CouchCoopLocalization.Language;
        try
        {
            // The game's own locale is unrelated to the language of the two devices.
            CouchCoopLocalization.SetLanguageForTests("jpn");
            await WithSessionServerAsync(new SessionHost(), async (server, _, access) =>
            {
                var control = SessionTouch.Process = new TouchModControl(seat: false, _ => { });
                // All settings currently offered by Better Touch, with an extra setting from a newer copy.
                (string Key, string Label)[] touch =
                [
                    ("touch_controls", "Touch controls"), ("confirm_tap", "Confirm tap"), ("tap_to_focus", "Tap to focus"),
                    ("raise_dragged_card", "Raise dragged card"), ("unfocus_on_release", "Un-focus on release"),
                    ("hold_to_inspect", "Hold to inspect"), ("raise_hand_cards", "Raise hand cards"),
                    ("larger_controls", "Larger controls"), ("larger_text", "Larger text and tooltips"),
                    ("future_setting", "Future setting"),
                ];
                var entries = string.Join(',', touch.Select(item => JsonSerializer.Serialize(new
                {
                    key = item.Key, label = item.Label, type = "bool", @default = false, group = "readability",
                    scope = "seat", applies = "live",
                })));
                await OnGameThread(() => control.Decide(InstalledTouchMod.Loaded,
                    () => new FakeTouchMod { Settings = entries }, () => null));

                Task<byte[]> Fetch(string path, string query) => SessionArtifactAsync(server, path + query, true, token);

                async Task<uint> ChangeHostAccessAsync(bool allowed)
                {
                    var before = JsonSerializer.Deserialize<JsonElement>(await Fetch(LanguagesPlayers, ""));
                    var revision = before.GetProperty("revision").GetUInt32();
                    var publications = Channel.CreateBounded<bool>(1);
                    void Published() => publications.Writer.TryWrite(true);
                    server.PlayersPublished += Published;
                    try
                    {
                        access.Set(allowed);
                        // An offer may complete before the next roster publication. Wait for the
                        // revision carrying the access change, within the session part's deadline.
                        while (true)
                        {
                            await publications.Reader.ReadAsync(token);
                            var list = JsonSerializer.Deserialize<JsonElement>(await Fetch(LanguagesPlayers, ""));
                            var next = list.GetProperty("revision").GetUInt32();
                            if (next > revision && PlayerRow(list, "Host").GetProperty("joinable").GetBoolean() == allowed)
                                return next;
                        }
                    }
                    finally { server.PlayersPublished -= Published; }
                }

                foreach (var minor in new[] { false, true })
                {
                    var prefix = minor ? "?minor=1&" : "?";
                    var englishProfile = await Fetch(LanguagesProfile, minor ? "?minor=1" : "");
                    var englishOffer = await Fetch(LanguagesOffer, minor ? "?minor=1" : "");
                    var expectedShape = ProfileStructure(englishProfile);
                    foreach (var tag in expectedTags)
                    {
                        var query = prefix + "lang=" + tag;
                        var profile = await Fetch(LanguagesProfile, query);
                        var offer = JsonSerializer.Deserialize<JsonElement>(await Fetch(LanguagesOffer, query));
                        var controls = offer.GetProperty("layers")[1];
                        var language = SessionLanguage.Select(tag);
                        check(profile.Length is > 0 and <= 65536 && controls.GetProperty("bytes").GetInt32() == profile.Length
                            && controls.GetProperty("sha256").GetString() == SessionProfile.Digest(profile),
                            $"{tag}, minor {minor}: profile size and digest");
                        check(offer.TryGetProperty("languages", out var languages) == minor
                            && (!minor || languages.EnumerateArray().Select(value => value.GetString()).SequenceEqual(expectedTags)),
                            $"{tag}, minor {minor}: canonical offered tags");
                        check(ReferenceEquals(SessionProfile.Served(minor, language), SessionProfile.Served(minor, language)),
                            $"{tag}, minor {minor}: cached profile");
                        check(JsonNode.DeepEquals(expectedShape, ProfileStructure(profile)), $"{tag}: matching profile structure");
                        check(tag == "en" ? profile.SequenceEqual(englishProfile) : !profile.SequenceEqual(englishProfile),
                            $"{tag}: selected language");
                        using var doc = JsonDocument.Parse(profile);
                        var root = doc.RootElement;
                        CheckProfileStrings(root, check, tag);
                        foreach (var feature in offer.GetProperty("layers").EnumerateArray())
                        {
                            check(Plain(feature.GetProperty("fallback").GetString()!), $"{tag}: valid fallback text");
                            foreach (var item in feature.GetProperty("features").EnumerateArray())
                                check(Plain(item.GetProperty("label").GetString()!), $"{tag}: valid feature label");
                        }
                        var settings = root.GetProperty("settings").EnumerateArray().ToDictionary(row => row.GetProperty("key").GetString()!);
                        check(settings["refresh_rate"].GetProperty("label").GetString() == language.Text("refresh_rate_label")
                            && root.GetProperty("seats")[0].GetProperty("label").GetString() == language.Seat("2"),
                            $"{tag}: settings and seat labels");
                        if (minor)
                        {
                            foreach (var item in touch)
                            {
                                var label = settings[item.Key].GetProperty("label").GetString();
                                check(label == (language.TouchText(item.Key, "label") ?? item.Label),
                                    $"{tag}: touch label {item.Key}");
                            }
                        }
                    }
                    foreach (var query in new[] { "lang=xx", "lang=../zh-Hans", "lang=%2e%2e%2f%00", "lang=" + new string('x', 65), "lang=" })
                    {
                        check((await Fetch(LanguagesProfile, prefix + query)).SequenceEqual(englishProfile)
                            && (await Fetch(LanguagesOffer, prefix + query)).SequenceEqual(englishOffer),
                            $"minor {minor}: unknown or hostile tag falls back to the original English bytes");
                    }
                    var upperCase = await Fetch(LanguagesProfile, prefix + "lang=ZH-hans");
                    var canonical = await Fetch(LanguagesProfile, prefix + "lang=zh-Hans");
                    check(upperCase.SequenceEqual(canonical), "tag matching ignores ASCII case");
                }
                foreach (var language in SessionLanguage.All)
                {
                    foreach (var text in CouchCoopLocalization.CatalogFor(language.GameCode)
                        .Where(item => item.Key.StartsWith("couchcoop_session_", StringComparison.Ordinal)))
                        check(Plain(text.Value), $"{language.Tag}: valid display text {text.Key}");
                }

                // The same screen gets two simultaneous clients. The player list comes from the same
                // revision, and the profile and both join progress records follow each device's tag.
                var blockedRevision = await ChangeHostAccessAsync(false);
                var germanList = await Fetch(LanguagesPlayers, "?lang=de");
                var chineseList = await Fetch(LanguagesPlayers, "?lang=zh-Hans");
                var german = JsonSerializer.Deserialize<JsonElement>(germanList);
                var chinese = JsonSerializer.Deserialize<JsonElement>(chineseList);
                var hostGerman = PlayerRow(german, "Host");
                var hostChinese = PlayerRow(chinese, "Host");
                check(german.GetProperty("revision").GetUInt32() == blockedRevision
                    && chinese.GetProperty("revision").GetUInt32() == blockedRevision
                    && hostGerman.GetProperty("id").GetString() == hostChinese.GetProperty("id").GetString()
                    && hostGerman.GetProperty("reason").GetString() == "Der Host teilt diesen Bildschirm nicht."
                    && hostChinese.GetProperty("reason").GetString() == "主机未共享此屏幕。", "same player list revision, localized reason");
                var englishPlayers = await Fetch(LanguagesPlayers, "");
                check((await Fetch(LanguagesPlayers, "?lang=../zh-Hans")).SequenceEqual(englishPlayers)
                    && (await Fetch(LanguagesPlayers, "?lang=unknown")).SequenceEqual(englishPlayers), "player list rejects unknown languages");

                foreach (var tag in new string?[] { "de", "zh-Hans", "unknown", "../zh-Hans", null })
                {
                    var expected = SessionLanguage.Select(tag);
                    var offer = JsonSerializer.Deserialize<JsonElement>(await Fetch(LanguagesOffer, "?minor=1"
                        + (tag is null ? "" : "&lang=" + Uri.EscapeDataString(tag))));
                    check(offer.GetProperty("refusal").GetProperty("text").GetString() == expected.Text("refusal_access"),
                        $"{tag}: refused offer language");
                    var link = await ConnectSessionAsync(server, token);
                    using var socket = link.Socket;
                    await SendControlAsync(socket, LanguageJoin(SessionJoinText.Replace("Alex", "Host"), tag));
                    var progress = await SessionWire.ReadAsync(socket, token);
                    check(progress?.GetProperty("text").GetString() == expected.Text("progress_start"), $"{tag}: join progress");
                    var denial = JsonSerializer.Deserialize<JsonElement>(await ReadNextWsMessageOfTypeAsync(socket, "denied"));
                    check(denial.GetProperty("code").GetString() == SessionWire.AccessOff
                        && denial.GetProperty("text").GetString() == expected.Text("refusal_access"), $"{tag}: localized denial");
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
                    await link.Done.WaitAsync(token);
                }

                await ChangeHostAccessAsync(true);
                var first = await ConnectSessionAsync(server, token);
                var second = await ConnectSessionAsync(server, token);
                using var a = first.Socket;
                using var b = second.Socket;
                var sameName = ProfileJoinText.Replace("Alex", "Host");
                await Task.WhenAll(SendControlAsync(a, LanguageJoin(sameName, "de")), SendControlAsync(b, LanguageJoin(sameName, "zh-Hans")));
                async Task<JsonElement> Joined(ClientWebSocket socket, string start, string choosing)
                {
                    var initial = await SessionWire.ReadAsync(socket, token);
                    var stage = await SessionWire.ReadAsync(socket, token);
                    check(initial?.GetProperty("text").GetString() == start
                        && stage?.GetProperty("text").GetString() == choosing, "each device sees its own initial and registry progress");
                    return JsonSerializer.Deserialize<JsonElement>(await ReadNextWsMessageOfTypeAsync(socket, "stream"));
                }
                var streams = await Task.WhenAll(Joined(a, "Beitritt läuft", "Auswahl läuft"), Joined(b, "正在加入", "正在选择"));
                check(JsonElement.DeepEquals(streams[0].GetProperty("descriptor"), streams[1].GetProperty("descriptor")),
                    "two languages on the same screen");
                var germanProfile = JsonSerializer.Deserialize<JsonElement>(await Fetch(LanguagesProfile, "?minor=1&lang=de"));
                var chineseProfile = JsonSerializer.Deserialize<JsonElement>(await Fetch(LanguagesProfile, "?minor=1&lang=zh-Hans"));
                check(germanProfile.GetProperty("settings")[0].GetProperty("label").GetString() == "Aktualisierungsrate"
                    && chineseProfile.GetProperty("settings")[0].GetProperty("label").GetString() == "刷新率"
                    && CouchCoopLocalization.Language == "jpn", "active viewers get independent settings copy, leaving the game language alone");
                await SharedLanguageListAsync(server, "Host", token, check);
                var rival = await ConnectSessionAsync(server, token);
                using (var rejected = rival.Socket)
                {
                    await SendControlAsync(rejected, LanguageJoin(sameName.Replace("parametersOnly", "host"), "de"));
                    check(await DenialAsync(rejected) == SessionLanguage.Select("de").Text("refusal_effects"),
                        "the shader conflict reaches the viewer as translated text");
                    await rejected.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
                    await rival.Done.WaitAsync(token);
                }
                await SendControlAsync(a, """{"type":"leave","viewGeneration":1}""");
                await SendControlAsync(b, """{"type":"leave","viewGeneration":1}""");
                await Task.WhenAll(first.Done, second.Done).WaitAsync(token);
                await RelayedSessionLanguagesAsync(token, check);
                await RelayedSessionStagesAsync(token, check);
            }, facts: new CouchCoopGameFactsTests.FakeFacts
            {
                RosterRead = () => PlayerNameRosterTests.Lobby(new RosterLobbySeat("p:1", "Host", null, true)),
                CapRead = () => 4,
            });
        }
        finally
        {
            SessionTouch.Process = originalTouch;
            CouchCoopLocalization.SetLanguageForTests(originalLocale);
        }
    }

    private static async Task RelayedSessionLanguagesAsync(CancellationToken token, Action<bool, string> check)
    {
        // The fixture launches one seat and serves its actual control socket through the host's relay.
        using var direct = new EnvScope(StreamingSeatDescriptor.DirectEnvironmentVariable, null);
        var variables = WebTransportCaptureVariables.Append(SessionWebTransport.EnvironmentVariable).ToArray();
        var prior = variables.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            await WithWebTransportRigAsync("off", token, async rig =>
            {
                async Task<JsonElement> ReadDescriptor(ClientWebSocket socket, SessionLanguage language)
                {
                    var texts = new List<string>();
                    while (await SessionWire.ReadAsync(socket, token) is { } record)
                    {
                        switch (record.GetProperty("type").GetString())
                        {
                            case "progress":
                                texts.Add(record.GetProperty("text").GetString()!);
                                break;
                            case "stream":
                                var start = language.Text("progress_start");
                                check(texts.Count(text => text == start) == 2
                                    && texts.Contains(language.Text("progress_choosing")),
                                    $"{language.Tag}: host and relayed seat both report progress in the device language");
                                return record.GetProperty("descriptor");
                            case "denied":
                                throw new InvalidOperationException(record.GetRawText());
                        }
                    }
                    throw new InvalidOperationException("Seat closed before the stream.");
                }

                var first = await rig.JoinAsync(LanguageJoin(ProfileJoinText, "de"), token,
                    readDescriptor: socket => ReadDescriptor(socket, SessionLanguage.Select("de")));
                using var a = first.Socket;
                var second = await rig.JoinAsync(LanguageJoin(ProfileJoinText, "zh-Hans"), token,
                    readDescriptor: socket => ReadDescriptor(socket, SessionLanguage.Select("zh-Hans")));
                using var b = second.Socket;
                check(rig.Launches.Count == 1 && first.Descriptor.GetProperty("resourceBase").GetString()
                    == second.Descriptor.GetProperty("resourceBase").GetString(), "two languages share the same relayed seat");
                // The public host serves the profile for every screen, including a relayed seat.
                // The private seat does not serve public session HTTP requests.
                foreach (var minor in new[] { false, true })
                foreach (var language in SessionLanguage.All)
                {
                    var query = (minor ? "?minor=1&lang=" : "?lang=") + language.Tag;
                    var profile = await SessionArtifactAsync(rig.Server, LanguagesProfile + query, true, token);
                    var offer = JsonSerializer.Deserialize<JsonElement>(
                        await SessionArtifactAsync(rig.Server, LanguagesOffer + query, true, token));
                    var controls = offer.GetProperty("layers")[1];
                    check(profile.Length is > 0 and <= 65536 && controls.GetProperty("bytes").GetInt32() == profile.Length
                        && controls.GetProperty("sha256").GetString() == SessionProfile.Digest(profile)
                        && profile.SequenceEqual(SessionProfile.Served(minor, language).Bytes),
                        $"{language.Tag}, minor {minor}: offer for the relayed seat describes its localized profile");
                }
                await SharedLanguageListAsync(rig.Server, "Alex", token, check);
                await rig.LeaveAsync(a, first.Done, token);
                await rig.LeaveAsync(b, second.Done, token);
            }, FreePort(), hostPort: 12345);
        }
        finally
        {
            for (var i = 0; i < variables.Length; i++)
                Environment.SetEnvironmentVariable(variables[i], prior[i]);
        }
    }

    private static async Task SharedLanguageListAsync(CouchCoopBrowserServer server, string name, CancellationToken token,
        Action<bool, string> check)
    {
        await SessionArtifactAsync(server, LanguagesPlayers, true, token);
        await ChangedPlayersAsync(server, CouchCoopRosterSignals.NoteNameChanged, token);
        var german = JsonSerializer.Deserialize<JsonElement>(
            await SessionArtifactAsync(server, LanguagesPlayers + "?lang=de", true, token));
        var chinese = JsonSerializer.Deserialize<JsonElement>(
            await SessionArtifactAsync(server, LanguagesPlayers + "?lang=zh-Hans", true, token));
        var row = PlayerRow(german, name);
        check(german.GetProperty("revision").GetUInt32() == chinese.GetProperty("revision").GetUInt32()
            && JsonElement.DeepEquals(row, PlayerRow(chinese, name))
            && row.GetProperty("devices").GetInt32() == 2, "both device languages see the same shared player in the list");
    }

    private static bool Plain(string text)
        => !string.IsNullOrWhiteSpace(text) && Encoding.UTF8.GetByteCount(text) <= 256 && !text.Any(char.IsControl);

    private static void CheckProfileStrings(JsonElement value, Action<bool, string> check, string tag)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                var text = value.GetString()!;
                check(Plain(text) && !text.Contains('/') && !text.Contains('\\') && !text.StartsWith("..", StringComparison.Ordinal),
                    $"{tag}: valid profile string {text}");
                break;
            case JsonValueKind.Array:
                check(value.GetArrayLength() <= 64, $"{tag}: bounded profile array");
                foreach (var item in value.EnumerateArray()) CheckProfileStrings(item, check, tag);
                break;
            case JsonValueKind.Object:
                foreach (var item in value.EnumerateObject())
                {
                    CheckProfileStrings(item.Value, check, tag);
                    if (item.Name == "label" && value.TryGetProperty("key", out _))
                        check(item.Value.GetString()!.EnumerateRunes().Count() <= 64, $"{tag}: bounded setting label");
                    if (item.Name == "label" && value.TryGetProperty("values", out _))
                        check(item.Value.GetString()!.EnumerateRunes().Count() <= 24, $"{tag}: bounded preset label");
                    if (item.Name == "help")
                        check(item.Value.GetString()!.EnumerateRunes().Count() <= 200, $"{tag}: bounded help");
                }
                break;
        }
    }

    private static JsonNode ProfileStructure(byte[] bytes)
    {
        var root = JsonNode.Parse(bytes)!;
        foreach (var group in new[] { "settings", "presets", "actions", "seats" })
            foreach (var item in root[group]!.AsArray())
            {
                item!.AsObject().Remove("label");
                item.AsObject().Remove("help");
            }
        return root;
    }
}
