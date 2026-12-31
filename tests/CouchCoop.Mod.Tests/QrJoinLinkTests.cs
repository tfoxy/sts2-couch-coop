using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Server;

// The picture of a plain address link also lists this PC's other addresses (the host library's `join_link`), so a
// code made for the wrong adapter still works in the app. Everything read or copied by a person stays the address
// alone. Every payload here is read from the code OfflineQrCode really encodes.
internal static class QrJoinLinkTests
{
    private const int Port = 13337;
    private const string Front = "192.168.1.5";
    private const string Plain = "http://192.168.1.5:13337/";
    private const string Listed = "http://192.168.1.5:13337/#a=10.0.0.3";
    // The longest plain address link: every address and the port at their most digits, and a full list.
    private const string Longest =
        "http://192.168.100.100:65535/#a=192.168.100.101,192.168.100.102,192.168.100.103";

    public static void Run()
    {
        ThePictureHoldsALinkOfTheSharedCases();
        MalformedListsAreDropped();
        OnlyThePictureOfAPlainAddressRowCarriesTheList();
        TheListIsAskedForOnceAndServesEveryRow();
        TheReusedListGivesTheLibrarysLinks();
        ARebuiltListHasThePcsPresentAddresses();
        TheDialogTakesANewListForEachRebuild();
        AnUnavailableLibraryOrErrorLeavesThePictureAsItWas();
        TheLibrarysOwnLinkSurvivesTheEncoder();
        TheLongestLinkStaysReadable();
        Console.WriteLine("QrJoinLinkTests: ok");
    }

    private static void ThePictureHoldsALinkOfTheSharedCases()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "host-vectors", "scan-links.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        Expect(Strings(document.RootElement).Contains(Listed), "the client's cases hold the link");
        Expect(Payload(Listed) == Listed, $"and the picture holds it unchanged (got {Payload(Listed)})");

        const string three = "http://192.168.1.5:13337/#a=10.0.0.3,172.16.0.4,172.31.255.4";
        Expect(Payload(three) == three, "three addresses are kept");
        const string shared = "http://100.100.1.2:13337/#a=192.168.1.5";
        Expect(Payload(shared) == shared, "an address in front that is in 100.64.0.0/10 still gets the list");
    }

    private static void MalformedListsAreDropped()
    {
        foreach (var fragment in new[]
        {
            "#a=", "#a=10.0.0.3,", "#a=10.0.0.3,,172.16.0.4", "#a=10.0.0.3,172.16.0.4,192.168.2.2,10.0.0.5",
            "#a=10.0.0.3:13337", "#a=http://10.0.0.3", "#a=some-pc.local", "#a=203.0.113.9", "#a=100.64.0.7",
            "#a=169.254.1.2", "#a=127.0.0.1", "#a=172.32.0.1", "#a=[fd00::1]", "#a=010.0.0.3", "#a=10.3",
            "#a=10.0.0.3&name=Alice", "#A=10.0.0.3", "#b=10.0.0.3", "#10.0.0.3",
        })
        {
            Expect(Payload(Plain + fragment) == Plain, $"{fragment} is dropped (got {Payload(Plain + fragment)})");
        }

        Expect(Payload("https://192.168.1.5:13337/#a=10.0.0.3") == Plain.Replace("http:", "https:"), "not over HTTPS");
        Expect(Payload("http://192.168.1.5:13337/x#a=10.0.0.3") == Plain + "x", "not below a path");
        Expect(Payload(Plain + "?name=Alice#a=10.0.0.3") == Plain, "not after a query");
        Expect(Payload(Plain + "?h=192.168.1.9#a=10.0.0.3") == Plain + "?h=192.168.1.9", "not after a kept query");
    }

    private static void OnlyThePictureOfAPlainAddressRowCarriesTheList()
    {
        var asked = new List<string>();
        string? Link(string host, int port)
        {
            asked.Add($"{host}:{port}");
            return $"http://{host}:{port}/#a=10.0.0.3";
        }

        IReadOnlyList<QrHostOption> Options(int port, Func<string, int, string?>? joinLink) => QrHostOptions.Build(
            "box", "couch.example", [Wifi(Front)], port, CouchCoopWebOrigin.Resolve(), "local-ip.co", port, null,
            joinLink: joinLink);

        var before = Options(Port, null);
        var after = Options(Port, Link);
        Expect(asked.SequenceEqual([$"couch.example:{Port}", $"{Front}:{Port}"]),
            $"asked once for each plain address row (asked {string.Join(" ", asked)})");
        Expect(before.Count == after.Count, "the same rows");
        foreach (var (old, updated) in before.Zip(after))
        {
            var plain = old.Kind is QrHostOptionKind.Interface or QrHostOptionKind.Override;
            Expect(updated.ToDisplayUri().ToString() == old.ToDisplayUri().ToString(), $"{old.SelectionKey}: copied text");
            Expect(updated.Label == old.Label && updated.Detail == old.Detail, $"{old.SelectionKey}: row text");
            Expect(plain ? updated.JoinLink is not null : updated == old, $"{old.SelectionKey}: only plain rows change");
        }

        // What the dialog encodes, shows and copies.
        var model = new QrSelectionModel();
        model.Refresh(after, new QrSelectionMemory("ipv4", Front, $"ipv4|{Front}"));
        Expect(Payload(model.Url!.ToString()) == Listed, $"the picture has the list (got {model.Url})");
        Expect(model.DisplayUrl!.ToString() == Plain, $"the shown and copied link does not (got {model.DisplayUrl})");
        var subtitle = QrMethodPresentation.For(model.Selected, null, model.PreviewUrlFor("ipv4")).Subtitle.Resolve();
        Expect(subtitle == Plain, $"nor does the method's line (got {subtitle})");

        asked.Clear();
        Expect(Options(0, Link).All(option => option.JoinLink is null) && asked.Count == 0,
            "with no listening server nothing is asked");
    }

    private static void TheListIsAskedForOnceAndServesEveryRow()
    {
        // The library's rule: up to three of this PC's addresses, best first, without the one in front.
        string[] own = ["192.168.1.5", "10.0.0.3", "172.16.0.4", "192.168.2.2", "10.0.0.9"];
        var asked = new List<string>();
        string? Library(string host, int port)
        {
            asked.Add(host);
            var others = own.Where(address => address != host).Take(3).ToArray();
            var shown = host.Contains(':') ? $"[{host}]" : host;
            return $"http://{shown}:{port}/" + (others.Length == 0 ? "" : "#a=" + string.Join(",", others));
        }

        // Eleven rows' addresses, then a pinned name and an IPv6 pin.
        string[] fronts =
        [
            .. own, "192.168.3.1", "192.168.3.2", "192.168.3.3", "192.168.3.4", "100.100.1.2", "10.0.0.30",
            "couch.example", "fd00::1",
        ];
        var links = LanAddresses.JoinLinks(Library);
        var reused = fronts.Select(front => links(front, Port)).ToArray();
        var calls = asked.ToArray();
        Expect(reused.SequenceEqual(fronts.Select(front => Library(front, Port))),
            "each row's link is what the library gives for its address");
        Expect(calls.SequenceEqual(["list.invalid", .. own.Take(3), "couch.example", "fd00::1"]),
            $"the list is asked for once, and only the listed and the other shapes besides (asked {string.Join(" ", calls)})");

        own = [];
        asked.Clear();
        links = LanAddresses.JoinLinks(Library);
        Expect(links(Front, Port) == Plain && links("10.0.0.3", Port) == "http://10.0.0.3:13337/" && asked.Count == 1,
            "with nothing else to list the link is the address alone");

        var refused = 0;
        links = LanAddresses.JoinLinks((_, _) =>
        {
            refused++;
            return null;
        });
        Expect(links(Front, Port) is null && links("10.0.0.3", Port) is null && refused == 1,
            "where there is no link nothing is asked again");
    }

    // With this PC's own adapters, whatever they are.
    private static void TheReusedListGivesTheLibrarysLinks() => WithLibrary(() =>
    {
        var links = LanAddresses.JoinLinks();
        foreach (var front in LanAddresses.Ranked().Select(candidate => candidate.Address.ToString())
            .Concat([Front, "100.100.1.2", "couch.example"]))
        {
            var given = LanAddresses.JoinLink(front, Port);
            Expect(given is not null && links(front, Port) == given, $"{front}: {links(front, Port)} for {given}");
        }
    });

    // A VPN's row stays while the Wi-Fi address under it changes: the next building lists the new one.
    private static void ARebuiltListHasThePcsPresentAddresses()
    {
        const string vpn = "100.100.1.2";
        var own = "10.0.0.3";
        string? Library(string host, int port) => $"http://{host}:{port}/#a={own}";

        string SecondRowsPicture()
        {
            var options = QrHostOptions.Build(
                "box", null, [Wifi(own), Wifi(vpn) with { InterfaceName = "tun0" }], Port,
                CouchCoopWebOrigin.Resolve(), null, 0, null, joinLink: LanAddresses.JoinLinks(Library));
            return Payload(options.Single(option => option.Kind == QrHostOptionKind.Interface && option.Host == vpn)
                .ToUri().ToString());
        }

        var before = SecondRowsPicture();
        Expect(before == $"http://{vpn}:{Port}/#a=10.0.0.3", $"the first building (got {before})");
        own = Front;
        var after = SecondRowsPicture();
        Expect(after == $"http://{vpn}:{Port}/#a={Front}", $"only the new address (got {after})");
    }

    // The dialogs are engine nodes, so they cannot run here: what they pass is read from the source.
    private static void TheDialogTakesANewListForEachRebuild()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CouchCoop.sln")))
        {
            directory = directory.Parent;
        }

        string Source(string file) => File.ReadAllText(
            Path.Combine(directory!.FullName, "src", "CouchCoop.Mod", "HostUi", file));
        var rows = Source("QrHostOptions.cs");
        var build = rows.IndexOf("=> Build(", StringComparison.Ordinal);
        var taken = rows.IndexOf("joinLink: LanAddresses.JoinLinks());", StringComparison.Ordinal);
        Expect(build >= 0 && taken > build && taken < rows.IndexOf("MaxOptions =", build, StringComparison.Ordinal),
            "the list is taken where the rows are built");
        var dialog = Source("CouchCoopQrDialog.cs");
        var asked = dialog.IndexOf("QrHostOptions.ForHost(snapshot)", StringComparison.Ordinal);
        Expect(asked >= 0 && asked < dialog.IndexOf("_selection.Refresh(", asked, StringComparison.Ordinal),
            "the dialog builds its rows anew before it shows them");
        Expect(rows.Split("LanAddresses.JoinLinks(").Length == 2 && !dialog.Contains("LanAddresses.JoinLinks("),
            "and nowhere else, so none is kept between rebuilds");
    }

    private static void AnUnavailableLibraryOrErrorLeavesThePictureAsItWas()
    {
        var empty = Directory.CreateTempSubdirectory("couch-join-link-");
        try
        {
            foreach (var library in new[]
            {
                new HostLibrary(AppContext.BaseDirectory, _ => { }, abiVersion: 2),
                new HostLibrary(empty.FullName, _ => { }),
            })
            {
                using var scope = HostLibrary.UseForTest(library);
                Expect(LanAddresses.JoinLink(Front, Port) is null, "an unavailable library has no link");
                SameAsWithout(LanAddresses.JoinLink, "an unavailable library");
            }
        }
        finally { empty.Delete(recursive: true); }

        WithLibrary(() =>
        {
            Expect(LanAddresses.JoinLink("a b/#", Port) is null, "a request the library refuses has no link");
            SameAsWithout((_, port) => LanAddresses.JoinLink("a b/#", port), "a library error");
        });

        static void SameAsWithout(Func<string, int, string?> joinLink, string why)
        {
            IReadOnlyList<QrHostOption> Options(Func<string, int, string?>? ask) => QrHostOptions.Build(
                "box", null, [Wifi(Front)], Port, CouchCoopWebOrigin.Resolve(), null, 0, null, joinLink: ask);
            var before = Options(null);
            Expect(before.SequenceEqual(Options(joinLink)), $"{why}: every row is as before");
            var code = OfflineQrCode.EncodeJoinUrl(Options(joinLink)[0].ToUri(), 0);
            Expect(code.Payload == Plain, $"{why}: the picture is the address alone (got {code.Payload})");
        }
    }

    // What the list holds depends on this PC's adapters; that the encoder keeps all of it does not.
    private static void TheLibrarysOwnLinkSurvivesTheEncoder() => WithLibrary(() =>
    {
        var link = LanAddresses.JoinLink(Front, Port);
        Expect(link is not null && link.StartsWith(Plain, StringComparison.Ordinal), $"the library answers (got {link})");
        Expect(Payload(link!) == link, $"and its link is encoded as given (got {Payload(link!)} for {link})");
    });

    // The plan is the renderer's own, and the game stretches its 1920x1080 design space by 2/3 at 1280x720.
    private static void TheLongestLinkStaysReadable()
    {
        var layout = HostLobbyQrOverlayLayout.Default;
        (int Version, double Pixels) Measure(string link)
        {
            var code = OfflineQrCode.EncodeJoinUrl(new Uri(link), layout.QuietZoneModules);
            Expect(code.Payload == link, $"encoded whole (got {code.Payload})");
            var plan = QrMethodLayout.For(layout, "ipv4").RasterPlanFor(code.Size);
            // QRCoder's matrix has its own four clear modules on each side.
            return ((code.Size - 8 - 17) / 4, plan.PixelsPerModule * 720d / 1080d);
        }

        var without = Measure(Longest[..Longest.IndexOf('#')]);
        var with = Measure(Longest);
        Console.WriteLine($"QrJoinLinkTests: longest link without the list: version {without.Version}, "
            + $"{without.Pixels:F2} px per module at 1280x720; with it: version {with.Version}, {with.Pixels:F2} px");
        Expect(with.Pixels >= 3, $"the longest link keeps modules of 3 pixels or more (got {with.Pixels})");
    }

    private static void WithLibrary(Action run)
    {
        // Windows has no test build of the library.
        if (OperatingSystem.IsWindows()) return;
        var library = new HostLibrary(AppContext.BaseDirectory, _ => { });
        using var scope = HostLibrary.UseForTest(library);
        try
        {
            Expect(library.Available, "the test build carries the library");
            run();
        }
        finally { library.Release(); }
    }

    private static IEnumerable<string> Strings(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => [element.GetString()!],
        JsonValueKind.Array => element.EnumerateArray().SelectMany(Strings),
        JsonValueKind.Object => element.EnumerateObject().SelectMany(member => Strings(member.Value)),
        _ => [],
    };

    private static string Payload(string link) => OfflineQrCode.EncodeJoinUrl(new Uri(link)).Payload;

    private static LanAddressCandidate Wifi(string address) => new(
        "wlan0", NetworkInterfaceType.Wireless80211, OperationalStatus.Up, IsLoopbackInterface: false,
        IPAddress.Parse(address), PrefixOrigin.Dhcp, HasIpv4Gateway: true);

    private static void Expect(bool condition, string because)
    {
        if (!condition) throw new InvalidOperationException($"QrJoinLinkTests failed: {because}");
    }
}
