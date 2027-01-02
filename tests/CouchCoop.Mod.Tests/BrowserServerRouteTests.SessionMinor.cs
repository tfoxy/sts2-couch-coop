using System.Net;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Localization;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;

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
        using var enabled = new EnvScope(SecureOriginCertificates.EnabledEnvironmentVariable, "1");
        await WithSessionServerAsync(new SessionHost(), async (server, _, _) =>
        {
            async Task<string> Fetch(string target, bool secure)
                => Encoding.UTF8.GetString(await SessionArtifactAsync(server, target, secure, token,
                    localAddress: IPAddress.Parse("192.168.1.5")));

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
                if (!secure)
                {
                    var ways = JsonSerializer.Serialize(new
                    {
                        site = "https://client.example/#host=http://192.168.1.5:13337",
                        way = QrSelectionModel.MethodLabel("secure").ResolveForLanguage(CouchCoopLocalization.Language),
                    });
                    expectedOffer = expectedOffer.Replace("\"layers\":", "\"secure\":" + ways + ",\"layers\":");
                }
                check(minorOffer == expectedOffer, $"{scheme} minor 1 offer adds the extensions and HTTP HTTPS ways");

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

    private static async Task SessionSecureWaysAsync(CancellationToken token, Action<bool, string> check)
    {
        using var enabled = new EnvScope(SecureOriginCertificates.EnabledEnvironmentVariable, "1");
        using var origin = new EnvScope(CouchCoopWebOrigin.ClientOriginVariable, "https://client.example");
        using var root = new TempStaticRoot();
        var provider = new SessionOfferCertificateProvider();
        using var certificates = new SecureOriginCertificates(provider, Path.Combine(root.Path, "certs"));
        var setupRequests = 0;
        var priorLanguage = CouchCoopLocalization.Language;
        try
        {
            CouchCoopLocalization.SetLanguageForTests("pol");
            // A generation has no listener: it reads the port published by the process-wide listener.
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), headlessManagerFactory: () => null, requestSecureOrigin: () =>
                {
                    setupRequests++;
                    _ = certificates.StartAsync(token);
                });
            async Task<JsonElement> Offer(string authority = "192.168.1.5:13337", string? local = "192.168.1.5",
                bool tls = false, bool minor = true)
                => JsonSerializer.Deserialize<JsonElement>(await SessionArtifactAsync(server,
                    "/client/session/offer.json?lang=en" + (minor ? "&minor=1" : ""), tls, token,
                    authority, local is null ? null : IPAddress.Parse(local)));

            SecureOriginEndpoint.Publish(14443);
            const string ready = """{"site":"https://client.example/#host=http://192.168.1.5:13337","address":"https://192-168-1-5.my.local-ip.co:14443/","way":"Nazwa domeny"}""";
            check((await Offer()).GetProperty("secure").GetRawText() == ready,
                "HTTP advertises all three ways, using the published port and the PC language");
            check((await Offer("game.local:13337", "::ffff:192.168.1.5")).GetProperty("secure").GetRawText()
                == """{"address":"https://192-168-1-5.my.local-ip.co:14443/","way":"Nazwa domeny"}""",
                "HTTP by name advertises the accepted interface without a dedicated site");
            check((await Offer("100.64.1.2", "100.64.1.2")).GetProperty("secure").GetProperty("site").GetString()
                == "https://client.example/#host=http://100.64.1.2:80", "dedicated client accepts CGNAT with the HTTP default port");
            check(!(await Offer("203.0.113.20:13337", "203.0.113.20")).GetProperty("secure").TryGetProperty("site", out _),
                "dedicated client refuses public IPv4");
            var localhost = await Offer("localhost:13337", "127.0.0.1");
            check(!localhost.TryGetProperty("secure", out var localhostWays) || !localhostWays.TryGetProperty("site", out _),
                "localhost is a name and does not advertise a dedicated site");
            check(!(await Offer(local: null)).GetProperty("secure").TryGetProperty("address", out _),
                "without a TCP interface the offer cannot infer a ready address from Host");
            check(!(await Offer(tls: true)).TryGetProperty("secure", out _), "HTTPS offer omits secure ways");
            check(!(await Offer(minor: false)).TryGetProperty("secure", out _), "offer without a minor omits secure ways");

            SecureOriginEndpoint.Publish(0);
            SecureOriginEndpoint.PublishDirectIp(14443);
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, "off");
            check((await Offer()).GetProperty("secure").GetRawText() == """{"way":"Nazwa domeny"}""",
                "before Domain name setup only its method is advertised, even if direct IP TLS is ready");
            check(setupRequests == 0 && provider.Requests == 0, "reading offers never starts certificate setup or fetches a certificate");

            Environment.SetEnvironmentVariable(SecureOriginCertificates.EnabledEnvironmentVariable, "0");
            check(!(await Offer()).TryGetProperty("secure", out _), "no available way omits the secure field");
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, "https://client.example");
            check((await Offer()).GetProperty("secure").GetRawText()
                == """{"site":"https://client.example/#host=http://192.168.1.5:13337"}""",
                "disabling Domain name leaves the dedicated site available");
        }
        finally
        {
            SecureOriginEndpoint.Publish(0);
            SecureOriginEndpoint.PublishDirectIp(0);
            CouchCoopLocalization.SetLanguageForTests(priorLanguage);
        }
    }

    private sealed class SessionOfferCertificateProvider : ISecureOriginCertificateProvider
    {
        public int Requests { get; private set; }
        public string Id => "session-offer-test";
        public string Domain => LocalIpCoCertificateProvider.DefaultDomain;

        public Task<SecureCertificateBundle?> FetchAsync(HttpClient http, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult<SecureCertificateBundle?>(null);
        }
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
