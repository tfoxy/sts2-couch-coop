using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Protocol;

internal sealed partial class BrowserServerRouteTests
{
    private const string StillParticlesDefinition = """{"key":"still_particles","type":"bool","label":"Still particles","default":true,"scope":"seat","applies":"live","group":"performance","impact":["fps","battery"],"help":"Send less data by holding some particles still for everyone on this screen."}""";

    // The seat's volumes, which only the profile with the minor declares.
    private static string SoundDefinitions => string.Join(',', new[]
    {
        ("master", "Game volume", "Volume of all game sound"), ("music", "Music", "Volume of the music"),
        ("effects", "Sound effects", "Volume of the sound effects"),
        ("ambience", "Ambience", "Volume of the background sounds"),
    }.Select(sound => $$"""{"key":"game_{{sound.Item1}}_volume","type":"range","label":"{{sound.Item2}}","default":50,"min":0,"max":100,"step":1,"scope":"seat","applies":"live","group":"sound","platforms":["native"],"help":"{{sound.Item3}} for this seat."}"""));

    // Asking for minor 1 on the two artifact routes.
    private static async Task SessionMinorArtifactsAsync(CancellationToken token, Action<bool, string> check)
    {
        const string offer = "/client/session/offer.json";
        const string profile = "/client/session/profile.json";
        await WithSessionServerAsync(new SessionHost(), async (server, _, _) =>
        {
            async Task<string> Fetch(string target, bool secure)
                => Encoding.UTF8.GetString(await SessionArtifactAsync(server, target, secure, token));

            foreach (var secure in new[] { false, true })
            {
                var scheme = secure ? "HTTPS" : "HTTP";
                string todayOffer = await Fetch(offer, secure), todayProfile = await Fetch(profile, secure);
                string minorOffer = await Fetch(offer + "?minor=1", secure), minorProfile = await Fetch(profile + "?minor=1", secure);
                var expectedProfile = todayProfile
                    .Replace("\"scope\":\"host\"", "\"scope\":\"seat\"")
                    .Replace("Limit the number of game updates per second for every player.",
                        "Limit the number of game updates per second for this seat.")
                    .Replace("Reduce work on the host by pausing character animations.",
                        "Reduce work on the host by pausing character animations for this seat.")
                    .Replace("}],\"presets\":", "}," + StillParticlesDefinition + "," + SoundDefinitions + "],\"presets\":");
                check(minorProfile == expectedProfile, $"{scheme} minor 1 profile differs in scope, help, particles and sound");
                using (var document = JsonDocument.Parse(minorProfile))
                {
                    var settings = document.RootElement.GetProperty("settings").EnumerateArray().ToArray();
                    check(settings.Length == 7 && settings.All(item => item.GetProperty("scope").GetString() == "seat"
                        && (item.GetProperty("key").GetString() == "still_particles"
                            || item.GetProperty("help").GetString()!.EndsWith("for this seat.", StringComparison.Ordinal))),
                        $"{scheme} every setting changes this seat");
                }

                using var today = JsonDocument.Parse(todayOffer);
                using var minor = JsonDocument.Parse(minorOffer);
                var controls = today.RootElement.GetProperty("layers")[1];
                var seatControls = minor.RootElement.GetProperty("layers")[1];
                var bytes = Encoding.UTF8.GetBytes(minorProfile);
                check(minor.RootElement.GetProperty("minor").GetInt32() == 1
                    && seatControls.GetProperty("bytes").GetInt32() == bytes.Length
                    && seatControls.GetProperty("sha256").GetString() == SessionProfile.Digest(bytes),
                    $"{scheme} minor 1 offer describes the minor 1 profile");
                var expectedOffer = todayOffer
                    .Replace("\"sessionVersion\":1,", "\"sessionVersion\":1,\"minor\":1,")
                    .Replace("\"layers\":", "\"otherPage\":\"/legacy/\",\"players\":true,\"aspect\":true,\"hostShaders\":true,\"languages\":[\"en\",\"de\",\"es-419\",\"es-ES\",\"fr\",\"it\",\"ja\",\"ko\",\"pl\",\"pt-BR\",\"ru\",\"th\",\"tr\",\"zh-Hans\"],\"layers\":")
                    .Replace(controls.GetProperty("sha256").GetString()!, seatControls.GetProperty("sha256").GetString())
                    .Replace("\"bytes\":" + controls.GetProperty("bytes").GetInt32() + ",",
                        "\"bytes\":" + bytes.Length + ",");
                check(minorOffer == expectedOffer, $"{scheme} minor 1 offer adds the older page, players, aspect and host shaders");

                // Today's answer is compared with step 1's pins, so these are its exact bytes too.
                foreach (var (query, asks) in new[]
                {
                    ("minor=1", true), ("minor=2", true), ("minor=01", true), ("minor=99999999999999999999", true),
                    ("minor=%31", true), ("%6Dinor=1", true), ("a=b&minor=1&c=d", true),
                    ("", false), ("minor", false), ("minor=", false), ("minor=0", false), ("minor=00", false),
                    ("minor=-1", false), ("minor=+1", false), ("minor=%2B1", false), ("minor=%201", false),
                    ("minor=1.0", false), ("minor=1e0", false), ("minor=one", false), ("minor=1=1", false),
                    ("minor=1&minor=1", false), ("minor=0&minor=1", false), ("minor=1&%6Dinor=2", false),
                    ("minor=1&minor", false), ("Minor=1", false), ("minor%3D1", false),
                })
                {
                    check(await Fetch($"{offer}?{query}", secure) == (asks ? minorOffer : todayOffer)
                        && await Fetch($"{profile}?{query}", secure) == (asks ? minorProfile : todayProfile),
                        $"{scheme} query '{query}'");
                }
            }
        });
    }

    // `minor` in `join`, in each layer the build and settings allow. Restores nothing: the caller owns
    // the two environment switches.
    private static void SessionMinorJoin(bool predictor, Action<bool, string> check)
    {
        static string With(string join, string fields) => join[..^1] + "," + fields + "}";
        bool Accepted(string join)
        {
            try { return SessionWire.Join(SessionWire.Parse(Encoding.UTF8.GetBytes(join))) == "Alex"; }
            catch (JsonException) { return false; }
        }
        foreach (var profiles in new[] { false, true })
        {
            Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_B", profiles ? null : "0");
            foreach (var (layer, supported) in new[] { ("C", true), ("B", profiles), ("A", profiles && predictor) })
            {
                var join = SessionJoinText.Replace("\"C\"", $"\"{layer}\"");
                var label = $"layer {layer} with profiles {(profiles ? "on" : "off")}";
                check(Accepted(With(join, "\"minor\":1")) == supported, $"{label} joins with minor 1");
                const string player = "\"playerId\":\"p1\"";
                check(Accepted(With(join, "\"minor\":1," + player)) == supported, $"{label} chooses a player");
                check(!Accepted(With(join, player))
                    && !Accepted(With(join, "\"minor\":1,\"seatId\":\"seat-2\"," + player))
                    && !Accepted(With(join.Replace("Alex", " "), "\"minor\":1," + player)),
                    $"{label} requires a minor, a name and only one selection");
                foreach (var id in new[] { "\"\"", "\"a b\"", "1", "\"" + new string('a', 65) + "\"" })
                    check(!Accepted(With(join, "\"minor\":1,\"playerId\":" + id)), $"{label} rejects player id {id}");
                // Seat choice, drag continuity and stream identity belong to the profile layers.
                foreach (var extra in new[]
                {
                    "\"seatId\":\"seat-2\"", "\"dragContinuity\":true", "\"seatId\":\"seat-2\",\"dragContinuity\":true",
                    "\"streamIdentity\":true", "\"seatId\":\"seat-2\",\"dragContinuity\":true,\"streamIdentity\":true",
                })
                    check(Accepted(With(join, "\"minor\":1," + extra)) == (supported && layer != "C"),
                        $"{label} joins with minor 1 and {extra}");
                foreach (var value in new[] { "0", "2", "-1", "1.5", "0.99999999999999999", "1.0000000000000001", "\"1\"", "true", "null", "[1]", "{}" })
                    check(!Accepted(With(join, "\"minor\":" + value)), $"{label} refuses minor {value}");
                check(!Accepted(With(join, "\"Minor\":1")) && !Accepted(With(join, "\"minor\":1,\"other\":1")),
                    $"{label} still refuses unknown fields");
            }
        }
    }
}
