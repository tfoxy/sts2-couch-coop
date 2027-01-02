using System.Net;
using System.Net.NetworkInformation;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Localization;
using CouchCoop.Mod.Server;

internal static class QrSelectionModelTests
{
    public static void Run()
    {
        var client = Environment.GetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable);
        var website = Environment.GetEnvironmentVariable(CouchCoopWebOrigin.EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, "off");
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.EnvironmentVariable, "https://website.example");
            CheckSelection();
        }
        finally
        {
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, client);
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.EnvironmentVariable, website);
        }
    }

    private static void CheckSelection()
    {
        CouchCoopLocalization.SetLanguageForTests("eng");
        var adapter = new QrAdapterInfo("Ethernet", QrAdapterKind.Ethernet, IPAddress.Parse("192.168.1.5"));
        var direct = new QrHostOption("192.168.1.5", 13337, QrHostOptionKind.Interface, adapter);
        var web = QrHostOptions.DescribeWebFor(adapter, 13337, "https://example.org")!;
        var secure = QrHostOptions.DescribeSecureFor(adapter, "local-ip.co", 0, null);
        var mdns = new QrHostOption("host.local", 13337, QrHostOptionKind.Mdns, null);
        QrHostOption[] options = [direct, web, secure, mdns];
        var model = new QrSelectionModel();
        model.Refresh(options, null);
        Expect(model.Network == direct && model.Method == "ipv4", "default remains the direct interface address");
        Expect(model.PreviewUrlFor("ipv4") == direct.ToUri() && model.PreviewUrlFor("web") == web.ToUri(),
            "method subtitles use the exact direct and Website destinations, including the Website host query");
        Expect(model.PreviewUrlFor("secure")?.ToString() == "https://192-168-1-5.local-ip.co:13337/",
            "pending HTTPS preview uses the selected interface and actual shared listener port");
        Expect(model.ChooseMethod("web") && model.Url == web.ToUri(), "Website uses the selected adapter URL");
        model.ChooseNetwork("mdns");
        Expect(model.PreviewUrlFor("ipv4") == mdns.ToUri()
            && model.PreviewUrlFor("web") is null && model.PreviewUrlFor("secure") is null,
            "changing networks refreshes previews and never displays a stale or invented unsupported URL");
        Expect(model.Method == "web" && model.Url is null, "switching to PC name retains Website without a QR");
        Expect(!model.ChooseMethod("web") && !model.ChooseMethod("secure"), "unsupported methods reject activation");
        Expect(model.UnavailableMessage.Resolve().Contains("Website") && model.UnavailableMessage.Resolve().Contains("PC name"),
            "the QR explanation names both selections");
        var retained = model.Memory;
        model.Refresh(options, retained);
        Expect(model.Network == mdns && model.Method == "web" && model.Url is null, "refresh preserves an unsupported pair");
        model.ChooseNetwork(direct.SelectionKey);
        Expect(model.Url == web.ToUri(), "returning to a supported interface restores the Website QR");
        Expect(model.ChooseMethod("secure") && model.Selected is { CanSelectWhenUnavailable: true } && model.Url is null,
            "an eligible pending domain is selectable to request setup");
        Expect(model.ChooseMethod("secure"), "the selected pending domain can be reselected for retry");
        foreach (var reason in new CouchCoopText?[] { null, CouchCoopSecureText.Checking, CouchCoopSecureText.SetupFailed })
        {
            var unavailableDomain = secure with { DisabledReason = reason };
            model.Refresh([direct with { Port = 14444 }, web, unavailableDomain, mdns], model.Memory);
            var preview = model.PreviewUrlFor("secure");
            var display = QrMethodPresentation.For(model.Selected, previewUrl: preview);
            Expect(display.Subtitle.Resolve() == "https://192-168-1-5.local-ip.co:14444/",
                "domain subtitle retains its actual-port URL during idle, checking, and retry states");
            Expect(display.State != QrMethodReadiness.Ready && !display.ShowsSetup && model.Url is null,
                "domain preview neither enables copying/QR nor advertises direct-IP device setup");
        }
        model.Refresh(options, model.Memory);
        var ready = secure with { Enabled = true, Port = 13337, CanSelectWhenUnavailable = false, DisabledReason = null };
        model.Refresh([direct, web, ready, mdns], model.Memory);
        Expect(model.Url?.Scheme == "https", "a readiness event restores the selected domain without another pick");
        Expect(model.PreviewUrlFor("secure") == model.Url, "ready HTTPS preview and QR payload agree");
        const string client = "https://client.example";
        const string destination = client + "/#host=https://192-168-1-5.local-ip.co:13337";
        Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, client + "/");
        Expect(model.Url?.AbsoluteUri == destination && model.DisplayUrl?.AbsoluteUri == destination
            && model.PreviewUrlFor("secure")?.AbsoluteUri == destination, "secure QR, copy and preview agree");
        Expect(OfflineQrCode.EncodeJoinUrl(model.Url!).Payload == destination, "client QR carries only the HTTPS authority");
        foreach (var fragment in new[] { "https://user@host", "https://host/path", "http://host", "https://host&name=Alice",
            "https://host?key=value", "http://203.0.113.9", "http://127.0.0.2", "http://192.168.01.5", "http://[::1]",
            "http://192.168.1.5:0", "http://user@192.168.1.5", "http://192.168.1.5/", "http://192.168.1.5/path",
            "http://192.168.1.5?name=Alice", "http://192.168.1.5:13337&f=abc", "http://192.168.1.5#x" })
            Expect(OfflineQrCode.EncodeJoinUrl(new Uri(client + "/#host=" + fragment)).Payload == client + "/",
                "client QR strips non-authorities");
        Expect(model.PreviewUrlFor("ipv4") == direct.ToUri(), "LAN address remains direct");
        const string local = client + "/#host=http://192.168.1.5:13337";
        Expect(OfflineQrCode.EncodeJoinUrl(new Uri(local)).Payload == local, "client QR keeps a bare local HTTP authority");
        Expect(OfflineQrCode.EncodeJoinUrl(new Uri(local.Replace(client, "https://other.example"))).Payload
            == "https://other.example/", "only the configured client keeps the fragment");
        Expect(OfflineQrCode.EncodeJoinUrl(new Uri(client + "/?f=abc#host=http://192.168.1.5")).Payload == client + "/",
            "a dedicated QR never carries a fingerprint or a mixed query and fragment");
        model.Refresh(options, model.Memory);
        Expect(model.Url is null && model.DisplayUrl is null && model.PreviewUrlFor("secure")?.AbsoluteUri == destination,
            "pending certificate remains preview only");
        model.Refresh([direct, web, ready, mdns], model.Memory);
        foreach (var invalid in new[] { "off", "0", "http://client.example", "https://client.example/path",
                     "https://user@client.example", ready.ToUri().GetLeftPart(UriPartial.Authority),
                     CouchCoopWebOrigin.Resolve(), CouchCoopWebOrigin.DefaultOrigin })
        {
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, invalid);
            Expect(model.Url?.AbsoluteUri == ready.ToUri().AbsoluteUri, "unavailable client origin keeps original HTTPS QR");
        }
        Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, "off");
        model.Refresh(options, new QrSelectionMemory("web", "10.1.2.3"));
        Expect(model.Network == direct && model.Method == "web", "missing adapter falls back while retaining method");
        model.Refresh(options, new QrSelectionMemory("mdns", null));
        Expect(model.Network == mdns && model.Method == "ipv4" && model.Url == mdns.ToUri(), "legacy PC-name choice migrates");
        model.Refresh(options, new QrSelectionMemory("secure", "192.168.1.5"));
        Expect(model.Network == direct && model.Method == "secure", "legacy per-interface method migrates");
        model.Refresh([direct, mdns], new QrSelectionMemory("web", "192.168.1.5"));
        Expect(model.Selected is { Selectable: false } && model.Url is null, "unconfigured Website remains disabled and explained");
        var pin = new QrHostOption("custom.example", 13337, QrHostOptionKind.Override, null);
        model.Refresh([pin, direct, web, secure, mdns], new QrSelectionMemory("override", null));
        Expect(model.Network == pin && model.Url == pin.ToUri(), "legacy override migrates to Direct on Fixed address");
        Expect(!model.ChooseMethod("secure") && !model.ChooseMethod("web"), "fixed address supports Direct only");
        model.Refresh([direct, web, secure with { CanSelectWhenUnavailable = false }, mdns], new QrSelectionMemory("secure", "192.168.1.5"));
        Expect(!model.ChooseMethod("secure") && model.Method == "secure", "disabled setup cannot activate but retains selection");
        model.Refresh([mdns with { Port = 0 }], new QrSelectionMemory("mdns", null));
        Expect(model.Url is null && !model.ChooseMethod("ipv4"), "no listener means no copyable or selectable Direct URL");
        model.Refresh([direct with { Enabled = false }, web, ready, mdns], null);
        Expect(model.Method == "web" && model.Url == web.ToUri(), "initial default still uses the first available option");
        Expect(!model.ChooseMethod("unknown") && model.Resolve("unknown") is null, "unknown methods cannot resolve or activate");
        model.Refresh([], retained);
        Expect(model.Network is null && model.Url is null && !model.ChooseMethod("web"), "empty interfaces are safe");

        var path = Path.Combine(Path.GetTempPath(), "cc-qr-selection-" + Guid.NewGuid() + ".json");
        try
        {
            CouchCoopQrSelectionPreference.TryWrite(path, retained);
            var read = CouchCoopQrSelectionPreference.TryRead(path);
            Expect(read == retained, "unsupported pair round trips through preferences");
            model.Refresh(options, read);
            Expect(model.Network == mdns && model.Method == "web" && model.Url is null, "reopening restores the unsupported pair");
        }
        finally { File.Delete(path); }
        DirectIpSelectionAndCopy();
        PresentationSeparatesSetupFromAvailability();
        WebsiteDisplayOmitsFingerprint();
        DedicatedClientOriginTransition();
        Console.WriteLine("QrSelectionModelTests: ok");
    }

    private static void DedicatedClientOriginTransition()
    {
        const string address = "192.168.1.5";
        const int port = 14444;
        const string client = "https://client.example";
        const string domain = "https://192-168-1-5.local-ip.co:14444";
        const string fragment = "#host=" + domain;
        const string website = "https://website.example/?h=192.168.1.5:14444";
        var fingerprint = new string('a', 43);
        var candidate = new LanAddressCandidate("Ethernet", NetworkInterfaceType.Ethernet, OperationalStatus.Up,
            false, IPAddress.Parse(address), PrefixOrigin.Manual, true);

        foreach (var tunnel in new[] { false, true })
        {
            IReadOnlyList<QrHostOption> Options() => QrHostOptions.Build(null, null, [candidate], port, CouchCoopWebOrigin.Resolve(),
                "local-ip.co", port, null, directIpHttps: new DirectIpHttpsState(port, [address]),
                lanRtcAvailable: tunnel, lanRtcFingerprint: fingerprint);
            var websiteQr = tunnel ? website + "&f=" + fingerprint : website;
            var model = new QrSelectionModel();
            model.Refresh(Options(), null);
            foreach (var method in QrSelectionModel.Methods)
            {
                Expect(model.ChooseMethod(method), $"{method} can be saved before switching the client origin");
                var saved = model.Memory;
                foreach (var (origin, destination) in new (string?, string?)[]
                {
                    (null, "https://godot-couch.pages.dev"), (client, client), ("off", null), ("0", null), ("invalid", null),
                })
                {
                    Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, origin);
                    model.Refresh(Options(), saved);
                    var expectedQr = method switch
                    {
                        "ipv4" => "http://192.168.1.5:14444/",
                        "direct-https" => "https://192.168.1.5:14444/",
                        "web" when destination is not null && !tunnel => destination + "/#host=http://192.168.1.5:14444",
                        "web" => websiteQr,
                        "secure" => destination is null ? domain + "/" : destination + "/" + fragment,
                        _ => throw new InvalidOperationException("Unexpected QR method " + method),
                    };
                    var expectedCopy = method == "web" && tunnel ? website : expectedQr;
                    var context = $"{method}, client origin {origin ?? "unset"}, tunnel {tunnel}";
                    Expect(model.Memory == saved && model.Url?.AbsoluteUri == expectedQr
                        && model.PreviewUrlFor(method)?.AbsoluteUri == expectedQr, $"restored selection and preview: {context}");
                    Expect(model.DisplayUrl?.AbsoluteUri == expectedCopy, $"copied link: {context}");
                    if (method == "web")
                        Expect(QrMethodPresentation.For(model.Selected, previewUrl: model.PreviewUrlFor(method)).Subtitle.Resolve()
                            == expectedCopy, $"Website subtitle: {context}");
                    Expect(OfflineQrCode.EncodeJoinUrl(model.Url!).Payload == expectedQr, $"encoded link: {context}");
                    Expect(OfflineQrCode.EncodeJoinUrl(new Uri(websiteQr + fragment)).Payload == websiteQr,
                        $"the legacy Website QR keeps its query and drops the domain fragment: {context}");
                }
            }
        }

        Expect(OfflineQrCode.EncodeJoinUrl(new Uri(client + "/#host=http://192.168.1.5:14444")).Payload == client + "/",
            "HTTP fragment is dropped when the client origin is disabled");
        Expect(OfflineQrCode.EncodeJoinUrl(new Uri(client + "/" + fragment)).Payload == client + "/",
            "the dedicated client fragment is dropped when the origin is disabled");
    }

    private static void WebsiteDisplayOmitsFingerprint()
    {
        var adapter = new QrAdapterInfo("Ethernet", QrAdapterKind.Ethernet, IPAddress.Parse("192.168.1.5"));
        var direct = new QrHostOption("192.168.1.5", 13337, QrHostOptionKind.Interface, adapter);
        var web = QrHostOptions.DescribeWebFor(adapter, 13337, "https://example.org",
            lanRtcAvailable: true, lanRtcFingerprint: new string('a', 43))!;
        var model = new QrSelectionModel();
        model.Refresh([direct, web], null);
        Expect(model.ChooseMethod("web") && model.Url!.Query.Contains("&f="), "Website QR retains its tunnel fingerprint");
        Expect(model.DisplayUrl!.Query == "?h=192.168.1.5:13337", "display and copy retain the host without a fingerprint");
        Expect(OfflineQrCode.EncodeJoinUrl(model.Url!).Payload == model.Url!.ToString(), "QR normalization keeps the fingerprint");
        Expect(QrMethodPresentation.For(model.Selected).Subtitle.Resolve() == model.DisplayUrl.ToString(),
            "Website picker text also uses the short fallback");
        model.ChooseMethod("ipv4");
        Expect(model.DisplayUrl == model.Url, "direct text and QR remain identical");
        model.Refresh([], null);
        Expect(model.DisplayUrl is null, "unavailable choices have no copy payload");
    }

    private static void DirectIpSelectionAndCopy()
    {
        Expect(QrSelectionModel.Methods.SequenceEqual(["ipv4", "web", "secure", "direct-https"]), "direct HTTPS is last because it requires device trust setup");
        var adapter = new QrAdapterInfo("Wi-Fi", QrAdapterKind.Wifi, IPAddress.Parse("192.168.1.7"));
        var direct = new QrHostOption("192.168.1.7", 13337, QrHostOptionKind.Interface, adapter);
        var pending = QrHostOptions.DescribeDirectIpSecureFor(adapter, 13337, null);
        var model = new QrSelectionModel();
        model.Refresh([direct, pending], new QrSelectionMemory("direct-https", "192.168.1.7"));
        Expect(model.Method == "direct-https" && model.Url is null && model.PreviewUrlFor("direct-https") is null,
            "restoring pending preference retains method without a usable or preview URL");
        Expect(model.ChooseMethod("direct-https"), "explicit re-selection can open setup");
        var ready = QrHostOptions.DescribeDirectIpSecureFor(adapter, 13337,
            new CouchCoop.Mod.Server.DirectIpHttpsState(13337, ["192.168.1.7"]));
        model.Refresh([direct, ready], model.Memory);
        Expect(model.Url?.ToString() == "https://192.168.1.7:13337/" && model.PreviewUrlFor("direct-https") == model.Url,
            "ready preference uses identical HTTPS IP URL for preview, QR and copy");
        var pinned = new QrHostOption("192.168.1.7", 13337, QrHostOptionKind.Override, null);
        model.Refresh([pinned, ready], new QrSelectionMemory("direct-https", null, "override"));
        Expect(model.Network == pinned && model.Url == ready.ToUri(), "pinned local IP resolves its retained certificate-backed row");
        model.Refresh([pinned with { Host = "other.example" }, ready], new QrSelectionMemory("direct-https", null, "override"));
        Expect(model.Url is null && !model.ChooseMethod("direct-https"), "hostname overrides cannot borrow IP certificate identity");
        model.Refresh([pinned with { Host = "192.168.1.99" }, ready], new QrSelectionMemory("direct-https", null, "override"));
        Expect(model.Url is null && !model.ChooseMethod("direct-https"), "nonlocal IP overrides cannot borrow another interface certificate");
        model.Refresh([pinned, ready], new QrSelectionMemory("direct-https", null, "override"));
        var path = Path.Combine(Path.GetTempPath(), "cc-direct-https-pref-" + Guid.NewGuid() + ".json");
        try
        {
            CouchCoopQrSelectionPreference.TryWrite(path, model.Memory);
            Expect(CouchCoopQrSelectionPreference.TryRead(path) == model.Memory, "direct-https preference round trips");
        }
        finally { File.Delete(path); }
        var state = new CouchCoop.Mod.Server.DirectIpHttpsState(CaFingerprint: new string('A', 64),
            CaExpiresAt: DateTimeOffset.Parse("2031-01-02T00:00:00Z"));
        Expect(DirectIpSetupCopy.Status(state with { ErrorCode = "authority-expired" }).Key == "couchcoop_direct_https_authority_expired",
            "expiry requires explicit authority replacement");
        Expect(DirectIpSetupCopy.Status(state with { ErrorCode = "unknown" }).Key == "couchcoop_direct_https_failed",
            "unrecognized errors map to safe localized copy");
    }

    private static void PresentationSeparatesSetupFromAvailability()
    {
        var adapter = new QrAdapterInfo("Wi-Fi", QrAdapterKind.Wifi, IPAddress.Parse("192.168.1.7"));
        var pending = QrHostOptions.DescribeDirectIpSecureFor(adapter, 13337, null);
        var presentation = QrMethodPresentation.For(pending);
        Expect(presentation.State == QrMethodReadiness.SetupRequired
            && presentation.Subtitle.Key == "couchcoop_https_setup_required"
            && presentation.SetupAction?.Key == "couchcoop_https_setup_action" && presentation.UsesSetupPlaceholder,
            "an eligible unprepared host offers explicit setup, never Unavailable");
        Expect(QrMethodPresentation.OpensSetup(pending, explicitMethodSelection: true),
            "explicit direct HTTPS selection and reselection open setup");
        Expect(!QrMethodPresentation.OpensSetup(pending, explicitMethodSelection: false),
            "network changes, preference restoration and status refresh cannot open setup");
        var preparing = new CouchCoop.Mod.Server.DirectIpHttpsState(Preparing: true);
        presentation = QrMethodPresentation.For(pending, preparing);
        Expect(presentation.State == QrMethodReadiness.Preparing && presentation.SetupAction?.Key == "couchcoop_https_view_action",
            "in-progress work remains accessible through View setup");
        presentation = QrMethodPresentation.For(pending, preparing with { Preparing = false, ErrorCode = "storage" });
        Expect(presentation.State == QrMethodReadiness.NeedsAttention && presentation.SetupAction?.Key == "couchcoop_https_fix_action",
            "recoverable failures offer Fix setup");
        var ready = pending with { Enabled = true, DisabledReason = null };
        presentation = QrMethodPresentation.For(ready);
        Expect(presentation.State == QrMethodReadiness.Ready && presentation.Subtitle.Resolve() == ready.ToUri().ToString()
            && presentation.SetupAction?.Key == "couchcoop_https_device_action" && !presentation.UsesSetupPlaceholder,
            "ready host uses the exact QR/copy URL while retaining Device setup");
        var blocked = QrHostOptions.DescribeDirectIpSecureFor(adapter, 0, null);
        presentation = QrMethodPresentation.For(blocked);
        Expect(presentation.State == QrMethodReadiness.Unavailable && !presentation.ShowsSetup
            && !QrMethodPresentation.OpensSetup(blocked, true), "a missing listener is a real blocker");
        var hostname = QrHostOptions.DescribeSecureFor(adapter, "local-ip.co", 0, null);
        Expect(QrMethodPresentation.For(hostname).State == QrMethodReadiness.SetupRequired,
            "hostname HTTPS awaiting selection is setup-required rather than unavailable");
        Expect(QrMethodPresentation.For(hostname with { DisabledReason = CouchCoopSecureText.Checking }).State == QrMethodReadiness.Preparing,
            "hostname HTTPS preparation is distinguished from failure");
        Expect(QrMethodPresentation.For(hostname with { DisabledReason = CouchCoopSecureText.SetupFailed }).State == QrMethodReadiness.NeedsAttention,
            "hostname HTTPS errors retain retry availability");
        Expect(QrMethodPresentation.For(hostname with { CanSelectWhenUnavailable = false }).State == QrMethodReadiness.Unavailable,
            "disabled hostname HTTPS remains genuinely unavailable");
        foreach (var option in new[] { hostname, hostname with { DisabledReason = CouchCoopSecureText.Checking },
            hostname with { DisabledReason = CouchCoopSecureText.SetupFailed },
            hostname with { Enabled = true, Port = 13337 },
            ready with { Kind = QrHostOptionKind.Interface }, ready with { Kind = QrHostOptionKind.Web } })
            Expect(!QrMethodPresentation.For(option).ShowsSetup,
                "non-direct HTTPS choices never receive a direct-IP setup action or empty literal action");
    }

    private static void Expect(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException("QrSelectionModelTests: " + reason);
    }
}
