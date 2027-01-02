using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Nodes;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.HostUi.Shared;
using CouchCoop.Mod.Localization;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;

internal static class HostDialogStateTests
{
    private static int _checks;
    private static readonly DateTimeOffset RecordedAt = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    internal static void Run()
    {
        _checks = 0;
        var client = Environment.GetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable);
        try
        {
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, "off");
            CouchCoopLocalization.SetLanguageForTests("eng");
            NetworkAndCode();
            PlayersAndTextures();
            ModsAndCouchPlay();
            NoticesAndLanguage();
            CompareClientExamples();
            WritePages();
        }
        finally
        {
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, client);
            CouchCoopLocalization.SetLanguageForTests("eng");
        }
        Console.WriteLine($"shared host state: {_checks} checks passed");
    }

    internal static HostDialogSnapshot Snapshot(QrSelectionModel? selection = null, bool solo = false,
        DirectIpHttpsState? direct = null, CouchPlayMode mode = CouchPlayMode.Off)
        => new(selection ?? Selection(), solo, direct, new(0, []), new(true), new([], []), mode);

    internal static QrSelectionModel Selection(QrSelectionMemory? memory = null, bool listening = true,
        DirectIpHttpsState? direct = null, CouchCoopText? secure = null, int securePort = 0, bool secureEnabled = true,
        string? fixedAddress = null, LanAddressCandidate? other = null)
    {
        var model = new QrSelectionModel();
        model.Refresh(QrHostOptions.Build("host", fixedAddress,
            [Adapter("Ethernet", "192.168.1.20", NetworkInterfaceType.Ethernet),
             Adapter("Wi-Fi", "192.168.1.22", NetworkInterfaceType.Wireless80211), .. other is null ? [] : new[] { other }],
            listening ? 14452 : 0, "https://example.org", "my.local-ip.co", securePort, secure,
            mdnsNameResolves: false, directIpHttps: direct, secureOriginEnabled: secureEnabled,
            lanRtcAvailable: true, lanRtcFingerprint: "abc", joinLink: (host, port) => $"http://{host}:{port}/#a=192.168.1.22"), memory);
        return model;
    }

    private static LanAddressCandidate Adapter(string name, string ip, NetworkInterfaceType type)
        => new(name, type, OperationalStatus.Up, false, IPAddress.Parse(ip), PrefixOrigin.Dhcp, true);

    internal static Guid Id(int n) => new(n, 0, 0, new byte[8]);
    internal static string Text(JsonNode? value) => value!.GetValue<string>();
    internal static bool Flag(JsonNode? value) => value!.GetValue<bool>();
    internal static int Count(JsonNode? value) => value!.GetValue<int>();
    private static JsonArray Array(JsonNode? value) => value!.AsArray();
    private static JsonNode Section(HostDialogSnapshot input, string name) => new HostDialogState(input).Sections[name];
    private static JsonNode? Entry(JsonNode section, string id) => Array(section["entries"]).Single(row => Text(row!["id"]) == id);

    private static void NetworkAndCode()
    {
        var input = Snapshot(Selection(fixedAddress: "192.168.1.99"));
        var state = new HostDialogState(input);
        var network = state.Sections["networks"];
        var rows = Array(network["entries"]);
        Check(rows.Select(row => Text(row!["kind"])).SequenceEqual(new[] { "fixed", "ethernet", "wifi", "name" }), "fixed, ranked adapters, name order");
        Check(Text(network["chosen"]) == "override" && Flag(rows[1]!["recommended"]) && rows.Count(row => Flag(row!["recommended"])) == 1, "fixed preference and one recommendation");
        Check(Text(rows[3]!["warning"]).Contains("didn't answer") && Text(rows[3]!["line"]) == "host.local", "mDNS warning does not remove address");
        Check(rows.Take(3).All(row => Text(row!["tip"]) == ""), "the dialog has its own tips for cable and Wi-Fi");
        var vpn = Section(Snapshot(Selection(other: Adapter("tailscale0", "100.86.76.72", NetworkInterfaceType.Tunnel))), "networks");
        Check(Array(vpn["entries"]).Any(row => Text(row!["line"]) == "100.86.76.72" && Text(row["tip"]) == QrHoverTipCopy.AdapterOtherDescription), "a VPN advises another network");
        Check(input.Selection.ChooseNetwork("ipv4|192.168.1.20"), "choose real adapter");
        var ways = Section(input, "ways");
        Check(Array(ways["entries"]).Select(row => Text(row!["id"])).SequenceEqual(QrSelectionModel.Methods), "method order");
        Check(Text(Entry(ways, "secure")!["state"]) == "setup" && Flag(Entry(ways, "secure")!["enabled"]), "domain idle is selectable");
        Check(Text(Entry(ways, "secure")!["line"]) == "https://192-168-1-20.my.local-ip.co:14452/", "pending domain previews actual listener address");
        Check(Text(Entry(ways, "direct-https")!["state"]) == "setup" && Entry(ways, "direct-https")!["setup"] is JsonObject, "direct HTTPS setup offered");
        var code = Section(input, "code");
        Check(Text(code["address"]) == "http://192.168.1.20:14452/" && Text(code["copy"]) == Text(code["address"]), "printed and copied URL omit other addresses");
        var matrix = Array(code["rows"]).Select(Text).ToArray();
        Check(matrix.SequenceEqual(HostDialogState.CodeRows(input.Selection.Url!)), "picture encodes full link with other addresses");
        var original = OfflineQrCode.EncodeJoinUrl(input.Selection.Url!, 0);
        Check(matrix.Length == original.Size - 8 && matrix.All(row => row.Length == matrix.Length), "matrix removes QRCoder's four empty rings");
        Check(matrix[0].StartsWith("1111111") && matrix[0].EndsWith("1111111") && matrix[^1].StartsWith("1111111") && matrix.Take(7).All(row => row[0] == '1' && row[^1] == '1'), "outer rows and columns contain finder pattern");
        var padded = Enumerable.Repeat(new string('0', matrix.Length + 8), 4)
            .Concat(matrix.Select(row => "0000" + row + "0000"))
            .Concat(Enumerable.Repeat(new string('0', matrix.Length + 8), 4)).ToArray();
        Check(padded.Take(4).Concat(padded.TakeLast(4)).All(row => !row.Contains('1')) && padded.Skip(4).SkipLast(4).All(row => row.StartsWith("0000") && row.EndsWith("0000"))
            && padded[4].Contains('1') && padded[^5].Contains('1') && padded.Any(row => row[4] == '1') && padded.Any(row => row[^5] == '1'), "shared picture has exactly four quiet-zone rings");
        Check(input.Selection.ChooseMethod("web"), "website selectable");
        code = Section(input, "code");
        Check(!Text(code["copy"]).Contains("&f=") && Array(code["rows"]).Select(Text).SequenceEqual(HostDialogState.CodeRows(input.Selection.Url!)), "website copy drops tunnel fingerprint while QR uses full link");
        Check(input.Selection.ChooseNetwork("mdns"), "choose PC name");
        ways = Section(input, "ways"); code = Section(input, "code");
        Check(Text(ways["chosen"]) == "web" && !Flag(Entry(ways, "web")!["enabled"]) && Array(code["rows"]).Count == 0, "unsupported retained pair stays chosen without QR");
        Check(Text(code["message"]).Contains("Website") && Text(code["message"]).Contains("PC name"), "pair explanation preserves both selections");

        var domainMemory = new QrSelectionMemory("secure", "192.168.1.20");
        foreach (var (reason, expected) in new[] { (CouchCoopSecureText.Checking, "preparing"), (CouchCoopSecureText.SetupFailed, "problem") })
        {
            var pending = Snapshot(Selection(domainMemory, secure: reason));
            Check(Text(Entry(Section(pending, "ways"), "secure")!["state"]) == expected && Array(Section(pending, "code")["rows"]).Count == 0,
                "pending or failed domain status has no QR");
        }
        var disabled = Snapshot(Selection(domainMemory, secureEnabled: false));
        Check(Text(Entry(Section(disabled, "ways"), "secure")!["state"]) == "off" && !Flag(Entry(Section(disabled, "ways"), "secure")!["enabled"]), "environment-disabled domain");
        var domainReady = Snapshot(Selection(domainMemory, securePort: 14452));
        Check(Text(Entry(Section(domainReady, "ways"), "secure")!["state"]) == "ready" && Text(Section(domainReady, "code")["copy"]).StartsWith("https://"), "ready domain restores code");
        Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, null);
        Check(Text(Section(domainReady, "code")["copy"]) == "https://godot-couch.pages.dev/#host=https://192-168-1-20.my.local-ip.co:14452", "default client secure destination agrees with copy");
        Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, "https://client.example");
        Check(Text(Section(domainReady, "code")["copy"]) == "https://client.example/#host=https://192-168-1-20.my.local-ip.co:14452", "dedicated client secure destination agrees with copy");
        Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, "off");
        var httpsMemory = new QrSelectionMemory("direct-https", "192.168.1.20");
        foreach (var (direct, expected) in new (DirectIpHttpsState?, string)[] { (null, "setup"), (new(Preparing: true), "preparing"), (new(ErrorCode: "exception"), "problem"), (new(14452, ["192.168.1.20"]), "ready") })
        {
            var https = Snapshot(Selection(httpsMemory, direct: direct), direct: direct);
            Check(Text(Entry(Section(https, "ways"), "direct-https")!["state"]) == expected, $"direct HTTPS {expected}");
            code = Section(https, "code");
            Check(expected == "ready" ? Text(code["copy"]) == "https://192.168.1.20:14452/" : Text(code["action"]!["id"]) == HostDialogState.SetupHttps && Array(code["rows"]).Count == 0, "direct HTTPS ready or setup placeholder");
        }
        var off = Snapshot(Selection(listening: false));
        Check(Array(Section(off, "code")["rows"]).Count == 0 && Text(Section(off, "code")["message"]).Contains("not listening"), "actual listener failure cannot generate a QR");
        var emptySelection = new QrSelectionModel();
        emptySelection.Refresh([], null);
        Check(Text(Section(Snapshot(emptySelection), "networks")["chosen"]) == "" && Text(Section(Snapshot(emptySelection), "code")["message"]).Contains("No host address"), "no address has a clear placeholder");
        // The first read runs off the game thread. Until it returns, nothing is known to be missing.
        var unread = Snapshot(new QrSelectionModel()) with { ReadingNetworks = true };
        code = Section(unread, "code");
        Check(Text(code["message"]) == "" && Array(code["rows"]).Count == 0 && code["action"] is null, "an unread network list claims no missing address");
        Check(Array(Section(unread, "ways")["entries"]).All(row => Text(row!["state"]) == "preparing" && Text(row["line"]) == "" && !Flag(row["enabled"])),
            "ways wait for the first read instead of reporting a problem");
        Check(Array(Section(Snapshot() with { ReadingNetworks = true }, "code")["rows"]).Count > 0, "a kept selection stays drawn during a new read");
    }

    internal static ConnectionStatusRow Row(int n, string? name, ConnectionDeviceKind kind, ConnectionStage stage = ConnectionStage.Complete,
        ConnectionIssue? issue = null, bool live = true, int total = 6, Guid? issueId = null, string? device = null)
        => new(Id(n), stage, 40_000, name, device ?? $"Device {n}", ConnectionStageSteps.Current(stage, total), total,
            issue, 10_500, live, Attempt: new(Id(n), "attempt", RecordedAt, 0, live, null, null, null, issueId), DeviceKind: kind);

    internal static ConnectionIssue Issue(ConnectionIssueOutcome outcome, HostFirewallReading? firewall = null, string? address = null)
        => new("browser-view-slow", "raw summary", "raw action", null, outcome == ConnectionIssueOutcome.Waiting,
            new(ConnectionStage.LoadingView, 30_000, 35_000, RecordedAt), outcome, address) { Firewall = firewall };

    private static ConnectionStatusRow[] RecordedRows() =>
    [
        Row(1, "Marta", ConnectionDeviceKind.Tablet), Row(2, "Marta", ConnectionDeviceKind.Unknown),
        Row(3, "Leo", ConnectionDeviceKind.Phone, ConnectionStage.Initializing),
        Row(4, null, ConnectionDeviceKind.Pc, ConnectionStage.Choosing, total: 4),
        Row(5, null, ConnectionDeviceKind.Unknown, ConnectionStage.Connecting),
        Row(6, "Kim", ConnectionDeviceKind.Phone, ConnectionStage.LoadingView, Issue(ConnectionIssueOutcome.Waiting), issueId: Id(60)),
        Row(7, null, ConnectionDeviceKind.Unknown, ConnectionStage.Failed, Issue(ConnectionIssueOutcome.Failed,
            new("blocked"), "192.168.1.33"), live: false, device: "192.168.1.33"),
        Row(8, "Former player", ConnectionDeviceKind.Phone, ConnectionStage.Failed, Issue(ConnectionIssueOutcome.Recovered), live: false),
        Row(9, "Former player", ConnectionDeviceKind.Pc, ConnectionStage.Failed, Issue(ConnectionIssueOutcome.Ended), live: false),
        Row(10, null, ConnectionDeviceKind.Unknown, issue: Issue(ConnectionIssueOutcome.Degraded), live: false, device: "Host service"),
    ];

    private static void PlayersAndTextures()
    {
        var input = Snapshot() with { Connections = new(23, RecordedRows(), 2) };
        var players = Section(input, "players");
        var people = Array(players["people"]);
        Check(people.Count == 5 && Array(people[0]!["devices"]).Count == 2 && Text(people[0]!["name"]) == "Marta", "named devices grouped, unnamed each stand alone, historical problems are not people");
        Check(Text(people[0]!["icon"]) == "tablet" && Text(people[1]!["icon"]) == "phone" && !Flag(people[1]!["warn"]), "ordinary start is not trouble");
        Check(Flag(people[4]!["warn"]) && Text(people[2]!["name"]) == "", "waiting device warns and unnamed device stays unnamed");
        var device = Array(people[1]!["devices"])[0]!;
        Check(Count(device["step"]) == 3 && Count(device["steps"]) == 6 && device["since_s"]!.GetValue<double>() == 10.5, "fractional stage age and full seat step count");
        Check(Count(Array(people[2]!["devices"])[0]!["steps"]) == 4, "short-path step total");
        Check(Array(people[2]!["devices"])[0]!["since_s"] is null && Array(people[3]!["devices"])[0]!["since_s"] is null, "no seconds while a player connects or types a name");
        ConnectionStatusRow Reachability(HostFirewallReading? firewall) => Row(70, null, ConnectionDeviceKind.Unknown, live: false, device: "Host service",
            issue: Issue(ConnectionIssueOutcome.Degraded, firewall) with { Code = HostReachabilityWatch.IssueCode });
        var quiet = Section(input with { Connections = new(27, [Reachability(null)]) }, "players");
        Check(Array(quiet["problems"]).Count == 0 && Flag(quiet["unreached"]) && !Flag(players["unreached"]), "nobody has connected yet is a quiet line");
        var blocked = Section(input with { Connections = new(28, [Reachability(new("blocked"))]) }, "players");
        Check(Array(blocked["problems"]).Count == 1 && !Flag(blocked["unreached"]), "a firewall that blocks stays a problem");
        var problems = Array(players["problems"]); var solved = Array(players["solved"]);
        Check(problems.Select(row => Text(row!["tone"])).SequenceEqual(new[] { "warn", "error", "warn" }) && solved.Select(row => Text(row!["tone"])).SequenceEqual(new[] { "ok", "ended" }), "all five outcomes map and solved split correctly");
        Check(Text(problems[0]!["id"]) == Id(60).ToString("D") && Text(problems[0]!["line"]).Contains("30s") && !Text(problems[0]!["text"]).Contains("raw"), "issue identity, saved timer and localized text");
        Check(Text(problems[0]!["line"]).Contains("Device 6") && Text(problems[0]!["line"]).Contains("Completed steps:"), "named waiting problem retains its device and progress caption");
        Check(Text(problems[1]!["title"]) == "192.168.1.33" && Text(problems[1]!["text"]).Contains("192.168.1.33") && Text(Array(problems[1]!["actions"])[0]!["id"]) == "allow:blocked", "pre-connection device problem with firewall verdict");
        Check(Flag(problems[1]!["report"]) && Flag(problems[1]!["dismiss"]) && Count(players["dropped"]) == 2, "reports, dismissal and retained history count");
        var busy = input with { Connections = new(24, [Row(7, null, ConnectionDeviceKind.Unknown, ConnectionStage.Failed,
            Issue(ConnectionIssueOutcome.Failed, new("blocked", Busy: true), "192.168.1.33"), false)]) };
        Check(Flag(Array(Array(Section(busy, "players")["problems"])[0]!["actions"])[0]!["busy"]), "firewall pending is busy");
        var recovered = input with { Connections = new(25, [Row(60, "Kim", ConnectionDeviceKind.Phone, issue: Issue(ConnectionIssueOutcome.Recovered), live: false)]) };
        Check(Text(Array(Section(recovered, "players")["solved"])[0]!["id"]) == Text(problems[0]!["id"]), "waiting issue retains id when archived");
        var mixed = input with { Connections = new(26, [Row(1, "Marta", ConnectionDeviceKind.Tablet, total: 4),
            Row(2, "Marta", ConnectionDeviceKind.Pc, ConnectionStage.LoadingView)]) };
        var mixedPerson = Array(Section(mixed, "players")["people"]).Single()!;
        Check(Text(mixedPerson["line"]) == CouchCoopLocalization.Resolve("couchcoop_connection_stage_loadingview")
            && !Flag(mixedPerson["warn"]), "four-step complete device does not hide another device still loading");

        var manifest = new CouchCoopPhoneTextureManifest(4032, new() { ["cache-hit"] = 1290 }, false, RecordedAt, "astc");
        var complete = manifest with { Counts = new() { ["cache-hit"] = 4032 }, Finished = true };
        var partial = manifest with { Counts = new() { ["cache-hit"] = 4029, ["failed"] = 3 } };
        var failed = manifest with { Counts = new() { ["failed"] = 4032 } };
        foreach (var (texture, expected, done, total, left, failures) in new (HostDialogTextureSnapshot, string, int, int, int, int)[]
        {
            (new(false), "none", 0, 0, 0, 0), (new(true), "none", 0, 0, 0, 0),
            (new(true, new(false, manifest)), "running", 1290, 4032, 2742, 0),
            (new(true, new(true, manifest)), "cancelling", 1290, 4032, 2742, 0),
            (new(true, Manifest: complete), "ready", 4032, 4032, 0, 0),
            (new(true, Manifest: partial), "partial", 4029, 4032, 0, 3),
            (new(true, Manifest: failed), "failed", 0, 4032, 0, 4032),
            (new(true, HasOlder: true), "partial", 0, 0, 0, 0),
            (new(true, Failed: true), "failed", 0, 0, 0, 0),
            (new(true, Manifest: manifest, Failed: true), "failed", 1290, 4032, 2742, 0),
        })
        {
            var textures = Section(input with { Textures = texture }, "textures");
            Check(Text(textures["state"]) == expected && Flag(textures["available"]) == texture.Available && Count(textures["done"]) == done && Count(textures["total"]) == total && Count(textures["left"]) == left && Count(textures["failed"]) == failures, $"textures {expected}: counters and availability");
            Check(Array(textures["phones"]).Count == (texture.Available ? 3 : 0) && Array(textures["phones"]).All(row => Text(row!["kind"]) is "phone" or "tablet"), "texture benefits include only live phone/tablet devices");
        }
        UniqueIds(Section(input, "players"));
    }

    internal static SeatModDescriptor[] Inventory() =>
    [new("base", "test", "Base", false, []), new("visuals", "test", "Visuals", false, ["base"]),
        new("game", "test", "Game", true, ["locked"]), new("locked", "test", "Locked", false, []),
        new("GAME", "other", "Game again", true, ["locked"])];

    private static void ModsAndCouchPlay()
    {
        var inventory = Inventory();
        var input = Snapshot() with { Mods = new(inventory, ["base"]) };
        var mods = Section(input, "mods");
        Check(Flag(mods["available"]) && Count(mods["total"]) == 4 && Count(mods["loaded"]) == 2, "loaded counts upcoming seats including gameplay mods, duplicate id removed");
        Check(Flag(Entry(mods, "game")!["locked"]) && Flag(Entry(mods, "game")!["on"]) && Text(Entry(mods, "game")!["line"]) == "Changes the game, so everybody needs it", "gameplay row is locked with reason");
        Check(Flag(Entry(mods, "locked")!["locked"]) && Text(Entry(mods, "locked")!["line"]).Contains("Game"), "gameplay dependency is locked with reason");
        Check(!Flag(Entry(mods, "visuals")!["on"]) && Flag(Entry(mods, "visuals")!["locked"]) && !Flag(Entry(mods, "base")!["locked"]), "cascade held row locked, explicit off row can toggle");
        var press = SeatModPanelModel.Press(inventory, [], "base");
        mods = Section(input with { Mods = new(inventory, [], press) }, "mods");
        Check(mods["ask"] is JsonObject && Array(mods["ask"]!["names"]).Select(Text).SequenceEqual(new[] { "Base", "Visuals" }) && Count(mods["loaded"]) == 4, "confirmation names all affected mods before write");
        Check(!Flag(Section(input, "couch_play")["available"]), "couch play page is unavailable in multiplayer");
        foreach (var mode in new[] { CouchPlayMode.Off, CouchPlayMode.SoloScreens, CouchPlayMode.EveryScreen })
        {
            var solo = input with { Solo = true, CouchPlay = mode };
            Check(!Flag(Section(solo, "mods")["available"]) && Count(Section(solo, "mods")["total"]) == 0, "mods unavailable in solo");
            var play = Section(solo, "couch_play");
            Check(Flag(play["available"]) && Text(play["mode"]) == mode.ToString() && Array(play["modes"]).Count == 3, "all couch play modes and selection");
            var code = Section(solo, "code");
            Check(mode == CouchPlayMode.Off ? Array(code["rows"]).Count == 0 && Text(code["action"]!["id"]) == HostDialogState.EnableCouchPlay : Array(code["rows"]).Count > 0, "Couch play off replaces QR with enable action");
        }
    }

    private static void NoticesAndLanguage()
    {
        var note = new CouchCoopText("couchcoop_steam_offline");
        var input = Snapshot() with { TransportNote = note, TransportAlert = true, SeatPorts = (14453, 14456) };
        var notices = Section(input, "notices").AsArray();
        Check(notices.Count == 1 && Text(notices[0]!["tone"]) == "warn" && Text(notices[0]!["text"]) == note.Resolve() && Text(Array(notices[0]!["actions"])[0]!["id"]) == HostDialogState.Continue, "visible transport alert precedes UDP note");
        Check(Array(Section(input with { TransportAlert = false }, "notices")[0]!["actions"]).Count == 0, "continuing the alert leaves the transport note");
        Check(Text(Section(input with { TransportNote = null }, "notices")[0]!["text"]).Contains("14453"), "seat ports note when transport healthy");
        Check(Array(Section(input with { Solo = true }, "notices")).Count == 0, "solo off suppresses notes");
        Check(Array(Section(input with { TransportNote = null, SeatPorts = null }, "notices")).Count == 0, "the join steps need no second hint");
        var tags = new[] { "en", "zh-Hans", "de", "es-419", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "es-ES", "th", "tr" };
        Check(CouchCoopLocalization.SupportedLanguages.Select(HostDialogState.LanguageTag).SequenceEqual(tags) && HostDialogState.LanguageTag("zht") == "en", "all languages map to shared locale tags");
        foreach (var lang in CouchCoopLocalization.SupportedLanguages)
        {
            CouchCoopLocalization.SetLanguageForTests(lang);
            var localized = Section(input with { Mods = new(Inventory(), []) }, "mods");
            var gameplay = Text(Entry(localized, "game")!["line"]); var dependency = Text(Entry(localized, "locked")!["line"]);
            Check(gameplay == CouchCoopLocalization.CatalogFor(lang)[HostDialogState.GameplayReason] && !gameplay.StartsWith("couchcoop_") && dependency.Contains("Game") && !dependency.Contains("{mod}"), $"{lang} mod reasons and placeholder");
        }
        CouchCoopLocalization.SetLanguageForTests("eng");
    }

    private static void UniqueIds(JsonNode node)
    {
        if (node is JsonArray array)
        {
            var ids = array.OfType<JsonObject>().Where(row => row.ContainsKey("id")).Select(row => Text(row["id"])).ToArray();
            Check(ids.All(id => id.Length > 0) && ids.Distinct().Count() == ids.Length, "each list's ids are nonempty and unique");
            foreach (var child in array.Where(child => child is not null)) UniqueIds(child!);
        }
        else if (node is JsonObject obj)
            foreach (var child in obj.Select(pair => pair.Value).Where(child => child is not null)) UniqueIds(child!);
    }

    // Optional cross-repo check against the actual consumer's example documents. The core suite also
    // runs on checkouts without the client source tree. Every value emitted here has an example type.
    private static void CompareClientExamples()
    {
        var path = Environment.GetEnvironmentVariable("COUCHCOOP_HOST_DIALOG_EXAMPLES");
        if (string.IsNullOrEmpty(path)) return;
        var examples = Directory.GetFiles(path, "*.json").Select(file => JsonNode.Parse(File.ReadAllText(file))!).ToArray();
        var snapshots = RecordedPages();
        foreach (var snapshot in snapshots)
        {
            foreach (var (name, value) in new HostDialogState(snapshot).Sections)
            {
                var reference = examples.Where(example => Text(example["section"]) == name).Select(example => example["value"]).ToArray();
                Check(reference.Length > 0 && MatchesExamples(value, reference), $"{name} shape matches shared dialog examples");
                UniqueIds(value);
            }
        }
    }

    // Multiplayer with every list filled, single player, and the HTTPS setup choice.
    private static HostDialogSnapshot[] RecordedPages()
    {
        var input = Snapshot() with { Connections = new(1, RecordedRows()), Mods = new(Inventory(), [], SeatModPanelModel.Press(Inventory(), [], "base")), TransportNote = new("couchcoop_steam_offline"), TransportAlert = true,
            Textures = new(true, new(false, new(4032, new() { ["cache-hit"] = 1290 }, false, RecordedAt, "astc"))) };
        return [input, input with { Solo = true }, input with { Selection = Selection(new("direct-https", "192.168.1.20")) }];
    }

    // The engine fixture feeds these values to the real shared dialog and visits each page.
    private static void WritePages()
    {
        var path = Environment.GetEnvironmentVariable("COUCHCOOP_HOST_DIALOG_PAGES_OUT");
        if (string.IsNullOrEmpty(path)) return;
        Directory.CreateDirectory(path);
        var number = 0;
        foreach (var language in new[] { "eng", "deu" })
        {
            CouchCoopLocalization.SetLanguageForTests(language);
            foreach (var snapshot in RecordedPages())
                File.WriteAllText(Path.Combine(path, $"{language}-{number++}.json"), new JsonObject(new HostDialogState(snapshot).Sections
                    .Select(section => KeyValuePair.Create(section.Key, (JsonNode?)section.Value.DeepClone()))).ToJsonString());
        }
        CouchCoopLocalization.SetLanguageForTests("eng");
    }

    private static bool MatchesExamples(JsonNode? node, IEnumerable<JsonNode?> examples)
    {
        var reference = examples.ToArray();
        if (node is null) return reference.Contains(null);
        if (node is JsonObject obj)
        {
            var objects = reference.OfType<JsonObject>().ToArray();
            return objects.Length > 0 && obj.All(pair => MatchesExamples(pair.Value, objects.Where(row => row.ContainsKey(pair.Key)).Select(row => row[pair.Key])))
                && objects.SelectMany(row => row.Select(pair => pair.Key)).Distinct().All(obj.ContainsKey);
        }
        if (node is JsonArray array)
        {
            var arrays = reference.OfType<JsonArray>().ToArray();
            return arrays.Length > 0 && array.All(child => MatchesExamples(child, arrays.SelectMany(row => row)));
        }
        var kind = node.GetValueKind();
        return reference.Any(other => other is JsonValue && (other.GetValueKind() == kind
            || (kind is JsonValueKind.True or JsonValueKind.False && other.GetValueKind() is JsonValueKind.True or JsonValueKind.False)));
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException($"shared host state: {description}");
        _checks++;
    }
}
