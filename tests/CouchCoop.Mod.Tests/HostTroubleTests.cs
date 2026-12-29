using System.Net;
using System.Reflection;
using System.Text.Json;
using CouchCoop.MirrorProtocol.Discovery;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Localization;

// The rows for devices that found this PC and could not connect: the registry's, the panel's words for them, and
// the way an accepted connection gets from the watch to the library that drops them.
internal static class HostTroubleTests
{
    private const string A = "192.168.1.9";
    private const string B = "192.168.1.10";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    public static async Task RunAsync()
    {
        TheRowsAreThoseOfTheState();
        ADismissedRowStaysHiddenUntilTheLibraryDropsIt();
        TheReportHasTheSameFacts();
        TheFirewallRuleIsCalledAfterTheGame();
        ThePanelSaysItInEveryLanguage();
        MissingAnnouncerDoesNotRead();
        await TheWatchAndTroubleShareTheReading();
        await HostFirewallActionTests.RunAsync();
        await AConnectionDropsItsOwnRow(holdTheReader: false);
        await AConnectionDropsItsOwnRow(holdTheReader: true);
        await NothingIsToldWhileNothingAnnounces();
        await TakingTheSinkAwayWaitsForACallInIt();
        Console.WriteLine("HostTroubleTests: ok");
    }

    private static void MissingAnnouncerDoesNotRead()
    {
        var registry = new ConnectionRegistry();
        var watch = new HostReachabilityWatch(registry, (_, _) => Task.CompletedTask, null, isWindows: true);
        watch.Arm(null, 90);
        watch.PendingWatch!.GetAwaiter().GetResult();
        var row = registry.Snapshot().Rows.Single();
        Expect(row.Issue?.Code == HostReachabilityWatch.IssueCode && row.Issue.Firewall is null,
            "without an announcer the watch raises the ambiguous warning immediately");
    }

    private static async Task TheWatchAndTroubleShareTheReading()
    {
        const string variable = HostFirewall.EnabledEnvironmentVariable;
        var saved = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, null);
            FirewallDetailsReachBothReports();
            await ReplayReadings(watchFirst: true);
            await ReplayReadings(watchFirst: false);
            await ReadAgainWhenHostChanges("allowed", "");
            await ReadAgainWhenHostChanges("unknown", "");
            await ReadAgainWhenHostChanges("unknown", "read");
            await ReadAgainWhenHostChanges("blocked", "fix");
            await HostChangesBeforeTheFirstTrigger();
            foreach (var (value, enabled) in new (string?, bool)[]
                     {
                         (null, true), ("  ", true), ("off", false), ("FALSE", false), ("no", false),
                         ("0", false), ("-3", false), ("1", true), ("yes please", true),
                     })
            {
                Environment.SetEnvironmentVariable(variable, value);
                using var request = JsonDocument.Parse(Configure());
                Expect(request.RootElement.GetProperty("configure").GetProperty("firewall").GetBoolean() == enabled,
                    $"the library's configure respects '{value}'");
                await CheckRequest(enabled, isWindows: true);
            }

            await CheckRequest(false, isWindows: false);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, saved);
            CouchCoopLocalization.SetLanguageForTests("eng");
        }
    }

    private static void FirewallDetailsReachBothReports()
    {
        var registry = new ConnectionRegistry();
        var watch = registry.ReportHostIssue(HostReachabilityWatch.IssueCode, "No connection", "Retry", "Watch detail.");
        var firewall = new HostFirewall(registry, isWindows: true, account: "John Smith");
        firewall.Begin(previous => previous ?? 0, () => { });

        void Check(string reading, string expected)
        {
            var state = $$"""{"announcing":true,"trouble":[{"address":"{{A}}","code":"timeout"}],"firewall":{{reading}}}""";
            var before = registry.Snapshot();
            firewall.StateChanged(state);
            var snapshot = registry.Snapshot();
            Expect(snapshot.Rows.Count == 2 && snapshot.Rows.Any(row => row.Id == watch), "watch and device rows");
            foreach (var row in snapshot.Rows)
            {
                var detail = (row.Id == watch ? "Watch detail. " : "") + "Windows Firewall: " + expected;
                Expect(row.Issue!.Detail == detail, $"technical detail for {row.Issue.Code} should be {detail}");
                Expect(registry.BuildReport(row.Id)!.ReplaceLineEndings("\n").Contains($"\ndetail:\n{detail}\nreport id:"),
                    $"copied detail for {row.Issue.Code} should be {detail}");
            }
            if (before.Rows.Single(row => row.Id == watch).Issue!.Detail != $"Watch detail. Windows Firewall: {expected}")
                Expect(snapshot.Revision > before.Revision, "new facts refresh the rows even for the same verdict");
            firewall.StateChanged(state);
            Expect(registry.Snapshot().Revision == snapshot.Revision, "an identical reading changes nothing");
        }

        Check("""{"allowed":[],"blocking":[],"busy":"","networks":["private"],"result":"","verdict":"not_allowed"}""",
            "not_allowed. This PC is on a private network; the game is allowed on: none.");
        Check("""{"allowed":["domain","public"],"blocking":[],"busy":"","networks":["private"],"result":"","verdict":"not_allowed"}""",
            "not_allowed. This PC is on a private network; the game is allowed on: domain, public.");
        Check("""{"allowed":["domain","private"],"blocking":[],"busy":"","networks":["private"],"result":"","verdict":"allowed"}""",
            "allowed. Windows Firewall is not the cause. Look at other security software, a guest Wi-Fi or one that keeps devices apart, or a VPN on the phone.");
        Check("""{"allowed":["domain","private","public"],"blocking":["Slay the Spire 2"],"busy":"","networks":["private"],"result":"","verdict":"blocked"}""",
            """blocked. Blocked by the rule "Slay the Spire 2".""");
        var longName = new string('例', 128);
        Check($$"""{"allowed":[],"blocking":["q \"a\"   C:\\Users\\VM\\x","{{longName}}"],"busy":"","networks":["private"],"result":"","verdict":"blocked"}""",
            $"""blocked. Blocked by the rules a rule with a private name, "{longName}".""");
        Check("""{"verdict":"blocked","busy":"","blocking":["one","two"]}""",
            """blocked. Blocked by the rules "one", "two".""");
        Check("""{"verdict":"blocked","busy":"","blocking":[" ","Game block"]}""",
            """blocked. Blocked by the rule "Game block".""");
        Check("""{"verdict":"blocked","busy":"","blocking":["Game block"," "]}""",
            """blocked. Blocked by the rule "Game block".""");
        Check("""{"verdict":"blocked","busy":"","blocking":[" "]}""", "blocked.");
        Check("""{"verdict":"blocked","busy":"","blocking":["","one","\u0000","two"]}""",
            """blocked. Blocked by the rules "one", "two".""");
        Check("""{"verdict":"managed","busy":"","blocking":["q \"a\"\r\nb"]}""",
            """managed. Blocked by the rule "q "a" b".""");
        Check("""{"verdict":"managed","busy":"","blocking":["a/b"]}""",
            "managed. Blocked by a rule with a private name.");
        Check("""{"verdict":"blocked","busy":"","blocking":["prefix JOHN SMITH suffix"]}""",
            "blocked. Blocked by a rule with a private name.");
        Check("""{"verdict":"blocked","busy":"","blocking":["Policy JOHN\u2028SMITH"]}""",
            "blocked. Blocked by a rule with a private name.");
        foreach (var name in new[] { "?token=secret", "?token=secret&n=1", "Authorization: Bearer xyz", "Windows Authorization" })
        {
            var quoted = JsonSerializer.Serialize(name);
            Check($$"""{"verdict":"blocked","busy":"","blocking":[{{quoted}}]}""",
                "blocked. Blocked by a rule with a private name.");
            Check($$"""{"verdict":"blocked","busy":"","blocking":[{{quoted}},"second"]}""",
                """blocked. Blocked by the rules a rule with a private name, "second".""");
        }

        Check("""{"verdict":"blocked","busy":""}""", "blocked.");
        Check("""{"verdict":"blocked","busy":"","blocking":"one"}""", "blocked.");
        Check("""{"verdict":"blocked","busy":"","blocking":["one",null]}""", "blocked.");
        Check("""{"verdict":"blocked","busy":"","blocking":["\ud800"]}""", "blocked.");
        Check("""{"verdict":"blocked","busy":"","blocking":["a","b","c","d","e"]}""", "blocked.");
        Check("""{"verdict":"managed","busy":"","blocking":[]}""", "managed.");
        Check("""{"verdict":"not_allowed","busy":"","networks":["private","public"],"allowed":["domain"]}""",
            "not_allowed. This PC is on a private, public network; the game is allowed on: domain.");
        Check("""{"verdict":"not_allowed","busy":"","allowed":[],"networks":[]}""", "not_allowed.");
        Check("""{"verdict":"not_allowed","busy":"","networks":["private"]}""", "not_allowed.");
        Check("""{"verdict":"not_allowed","busy":"","networks":["private"],"allowed":false}""", "not_allowed.");
        Check("""{"verdict":"not_allowed","busy":"","networks":["other"],"allowed":[]}""", "not_allowed.");
        Check("""{"verdict":"not_allowed","busy":"","networks":["private"],"allowed":["public","public"]}""", "not_allowed.");
        Check("""{"verdict":"unknown","busy":"","blocking":["one"],"networks":["private"],"allowed":[]}""", "unknown.");
    }

    private static void TheFirewallRuleIsCalledAfterTheGame()
    {
        using var request = JsonDocument.Parse(Configure());
        var facts = request.RootElement.GetProperty("configure");
        Expect(facts.GetProperty("title").GetString() == "Slay the Spire 2", "the rule carries the game's title");
        Expect(facts.GetProperty("name").GetString() == "test-host", "players still see the PC's name");
    }

    private static string Configure() => ConfigureAt("127.0.0.1");

    private static string ConfigureAt(string host) => HostDiscoveryResponder.ConfigureRequest(
        new HostDiscoveryReply(host, 13337, null, "test-host", HostDiscovery.ProtocolVersion), AppContext.BaseDirectory);

    private static HostAnnouncer Announce(FakeTroubleLibrary library, HostReachabilityWatch watch,
        ConnectionRegistry registry, SemaphoreSlim seen)
        => new(() => library, Configure, _ => { }, state =>
        {
            watch.Firewall.StateChanged(state);
            seen.Release();
        }, watch, registry.EndDeviceTrouble);

    private static async Task CheckRequest(bool enabled, bool isWindows)
    {
        var registry = new ConnectionRegistry();
        var watch = new HostReachabilityWatch(registry, (_, _) => Task.CompletedTask, null, isWindows);
        var library = new FakeTroubleLibrary();
        using var seen = new SemaphoreSlim(0);
        await using var announcer = Announce(library, watch, registry, seen);
        library.Firewall("unknown", announcing: false);
        Expect(await seen.WaitAsync(Limit), "the end of an announcement");
        library.Trouble(A);
        Expect(await seen.WaitAsync(Limit) && library.FirewallRequests.IsEmpty, "no reading while nothing announces");
        watch.Arm(null, 90);
        await watch.PendingWatch!.WaitAsync(Limit);
        Expect(library.FirewallRequests.IsEmpty, "the watch also needs an active announcement");
        watch.Disarm();
        library.Firewall("blocked");
        Expect(await seen.WaitAsync(Limit), "a state with trouble");
        watch.Arm(null, 90);
        await watch.PendingWatch!.WaitAsync(Limit);
        Expect(library.FirewallRequests.Count == (enabled ? 1 : 0), "both triggers respect the firewall switch and OS");
        Expect(registry.Snapshot().Rows.All(row => (row.Issue!.Firewall?.Blocks == true) == enabled),
            "a disabled reading cannot accuse even with a stale verdict");
        if (!enabled)
        {
            library.Configure(ConfigureAt(B), out _);
            Expect(await seen.WaitAsync(Limit), "changed host");
            Expect(library.FirewallRequests.IsEmpty, "a changed host also respects the firewall switch and OS");
        }
    }

    private static async Task ReplayReadings(bool watchFirst)
    {
        var registry = new ConnectionRegistry();
        var watch = new HostReachabilityWatch(registry, (_, _) => Task.CompletedTask, null, isWindows: true);
        var library = new FakeTroubleLibrary();
        using var seen = new SemaphoreSlim(0);
        await using var announcer = Announce(library, watch, registry, seen);
        await library.Waiting.Task.WaitAsync(Limit);
        Expect(library.FirewallRequests.IsEmpty, "announcing alone never asks");

        async Task Warn()
        {
            watch.Arm(null, 90);
            await watch.PendingWatch!.WaitAsync(Limit);
        }

        if (watchFirst) await Warn();
        else
        {
            library.Trouble(A);
            Expect(await seen.WaitAsync(Limit), "first trouble");
        }
        Expect(library.FirewallRequests.SequenceEqual(["read"]), $"the first trigger asks once (watch first: {watchFirst})");
        library.Firewall("unknown", "read");
        Expect(await seen.WaitAsync(Limit), "the reading started");
        if (watchFirst)
        {
            library.Trouble(A);
            Expect(await seen.WaitAsync(Limit), "trouble during the reading");
        }
        else await Warn();
        library.Trouble(B, "refused");
        Expect(await seen.WaitAsync(Limit), "a second device");

        var ids = registry.Snapshot().Rows.Select(row => row.Id).ToArray();
        Expect(ids.Length == 3, "the warning and both device rows");
        foreach (var verdict in new[] { "blocked", "not_allowed", "managed", "allowed", "unknown" })
        {
            var previous = registry.Snapshot().Revision;
            library.Firewall(verdict);
            Expect(await seen.WaitAsync(Limit), $"the {verdict} state arrived");
            var snapshot = registry.Snapshot();
            Expect(snapshot.Revision > previous && snapshot.Rows.Select(row => row.Id).SequenceEqual(ids),
                "a changed reading refreshes the same rows");
            foreach (var row in snapshot.Rows) CheckReading(registry, row, verdict);
        }
        Expect(library.FirewallRequests.SequenceEqual(["read"]), "no repeat or automatic fix");

        watch.Disarm();
        await announcer.DisposeAsync().AsTask().WaitAsync(Limit);
        var next = new FakeTroubleLibrary();
        await using var again = Announce(next, watch, registry, seen);
        next.Firewall("allowed");
        Expect(await seen.WaitAsync(Limit), "the next lobby's state arrived");
        await Warn();
        Expect(next.FirewallRequests.IsEmpty && registry.Snapshot().Rows.Single().Issue?.Firewall?.Verdict == "allowed",
            "a later lobby uses the session's reading without another request");
    }

    private static async Task ReadAgainWhenHostChanges(string verdict, string busy)
    {
        var registry = new ConnectionRegistry();
        var watch = new HostReachabilityWatch(registry, (_, _) => Task.CompletedTask, null, isWindows: true);
        var library = new FakeTroubleLibrary();
        using var seen = new SemaphoreSlim(0);
        await using var announcer = Announce(library, watch, registry, seen);
        await library.Waiting.Task.WaitAsync(Limit);
        watch.Arm(null, 90);
        await watch.PendingWatch!.WaitAsync(Limit);
        Expect(await library.ReadRequested.WaitAsync(Limit), "first reading");
        library.Firewall(verdict, busy == "read" ? busy : "");
        Expect(await seen.WaitAsync(Limit), "first reading state");
        if (busy == "fix")
        {
            var row = registry.Snapshot().Rows.Single();
            Expect(watch.Firewall.TryFix(row.Id, verdict), "start a firewall change");
            Expect(await seen.WaitAsync(Limit), "the fix is in flight");
        }

        // The unknown verdict can be forgotten without a library state notification. Fail the new read
        // as well, to ensure that an unknown result cannot cause a retry loop.
        library.ReadStatus = CouchHost.Status.Io;
        library.Configure(ConfigureAt(A), out _);
        if (busy != "")
        {
            // Make the busy state observable even if configure had no changed fields.
            if (verdict == "unknown") library.Firewall("unknown", busy);
            Expect(await seen.WaitAsync(Limit), "host changed while busy");
            Expect(library.ReadHosts.Count == 1, "a running request must finish before the next reading");
            library.Firewall("unknown");
            Expect(await seen.WaitAsync(Limit), "the old request finished");
        }
        else if (verdict != "unknown")
            Expect(await seen.WaitAsync(Limit), "the reading was forgotten");

        Expect(await library.ReadRequested.WaitAsync(Limit), "new host gets a reading even from unknown");
        Expect(library.ReadHosts.SequenceEqual(["127.0.0.1", A]), "one reading for each host");
        library.Configure(ConfigureAt(A), out _);
        library.Firewall("unknown");
        Expect(await seen.WaitAsync(Limit), "unknown after a failed reading");
        Expect(library.ReadHosts.Count == 2, "same host and unknown verdict do not ask again");

        library.Configure(ConfigureAt(B), out _);
        Expect(await library.ReadRequested.WaitAsync(Limit), "another address gets a reading");
        await announcer.DisposeAsync().AsTask().WaitAsync(Limit);
        watch.Firewall.HostChanged();
        watch.Firewall.ReadForWatch();
        Expect(library.ReadHosts.SequenceEqual(["127.0.0.1", A, B]), "no reading after End");
        watch.Disarm();
    }

    private static async Task HostChangesBeforeTheFirstTrigger()
    {
        var registry = new ConnectionRegistry();
        var watch = new HostReachabilityWatch(registry, (_, _) => Task.CompletedTask, null, isWindows: true);
        var library = new FakeTroubleLibrary();
        using var seen = new SemaphoreSlim(0);
        await using var announcer = Announce(library, watch, registry, seen);
        await library.Waiting.Task.WaitAsync(Limit);
        library.Configure(ConfigureAt(A), out _);
        library.Firewall("unknown");
        Expect(await seen.WaitAsync(Limit), "host changed before the trigger");
        Expect(library.ReadHosts.IsEmpty, "configure alone must not start a reading");
        library.Trouble(B);
        Expect(await seen.WaitAsync(Limit), "first trouble");
        Expect(library.ReadHosts.SequenceEqual([A]), "the first trigger reads the current host");
    }

    private static void CheckReading(ConnectionRegistry registry, ConnectionStatusRow row, string verdict)
    {
        var issue = row.Issue!;
        var blocks = verdict is "blocked" or "not_allowed";
        var code = issue.DeviceAddress switch
        {
            A => DeviceTrouble.TimeoutCode,
            B => DeviceTrouble.RefusedCode,
            _ => blocks ? HostReachabilityWatch.FirewallIssueCode : HostReachabilityWatch.IssueCode,
        };
        var report = registry.BuildReport(row.Id)!;
        foreach (var fact in new[] { $"issue: {code}", issue.Summary, issue.Action, $"Windows Firewall: {verdict}." })
            Expect(report.Contains(fact, StringComparison.Ordinal), $"the report includes {fact}");
        Expect(issue.Summary.Contains("is blocking", StringComparison.Ordinal) == blocks, $"accusation for {verdict}");
        if (!blocks && issue.DeviceAddress == A)
            Expect(issue.Summary.Contains("may be blocking", StringComparison.Ordinal), "a timeout keeps the uncertainty");

        var key = issue.DeviceAddress switch
        {
            null => blocks ? "firewall" : "reachability",
            _ when blocks => "device_firewall",
            B => "device_refused",
            _ => "device_timeout",
        };
        var actionKey = key == "device_firewall" ? "device_timeout" : key;
        foreach (var language in CouchCoopLocalization.SupportedLanguages)
        {
            CouchCoopLocalization.SetLanguageForTests(language);
            var catalog = CouchCoopLocalization.CatalogFor(language);
            var summary = catalog[$"couchcoop_connection_error_{key}_summary"].Replace("{address}", issue.DeviceAddress);
            var action = catalog[$"couchcoop_connection_error_{actionKey}_action"];
            Expect(Panel("Summary", issue) == summary && Panel("Action", issue) == action,
                $"{language} maps {code} with {verdict}");
            if (language == "eng")
                Expect(summary == issue.Summary && (issue.DeviceAddress is null || action == issue.Action),
                    $"the report and panel agree for {code} with {verdict}");
            var text = Panel("RowText", row);
            Expect(!text.Contains(code, StringComparison.Ordinal) && !text.Contains('…'), "no code or ellipsis on a failed row");
        }
    }

    // The announcer closes its queue after this, so an address handed over later would be lost.
    private static async Task TakingTheSinkAwayWaitsForACallInIt()
    {
        var watch = new HostReachabilityWatch(new ConnectionRegistry());
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var given = 0;
        void Sink(IPAddress address)
        {
            entered.Set();
            release.Wait(Limit);
            given++;
        }

        watch.SendAcceptedTo(Sink);
        var accept = Task.Run(() => watch.NoteInboundConnection(IPAddress.Parse(A)));
        Expect(entered.Wait(Limit), "the accepted address is being handed over");
        var stop = Task.Run(() => watch.StopSendingAcceptedTo(Sink));
        Expect(await Task.WhenAny(stop, Task.Delay(300)) != stop, "the sink is not gone while a call is in it");
        release.Set();
        await Task.WhenAll(accept, stop).WaitAsync(Limit);
        watch.NoteInboundConnection(IPAddress.Parse(B));
        Expect(given == 1, "and is given nothing afterwards");
    }

    private static void TheRowsAreThoseOfTheState()
    {
        var registry = new ConnectionRegistry();
        var read = HostAnnouncer.ReadTrouble(
            $$"""{"announcing":true,"trouble":[{"address":"{{A}}","code":"timeout","age_s":4},{"address":"{{B}}","code":"refused","age_s":1}]}""");
        Expect(read.SequenceEqual([new(A, false), new(B, true)]), "the state's rows are read");
        Expect(HostAnnouncer.ReadTrouble("{}").Count == 0, "a state without rows has none");

        registry.SetDeviceTrouble(read);
        var rows = registry.Snapshot();
        Expect(Addresses(registry).SequenceEqual([A, B]), "one row per address");
        Expect(rows.Rows.Select(row => row.Issue!.Code).SequenceEqual([DeviceTrouble.TimeoutCode, DeviceTrouble.RefusedCode]),
            "each with the code of its trouble");
        Expect(rows.Rows.All(row => row is { IsLive: false, Issue.Outcome: ConnectionIssueOutcome.Failed, DeviceLabel: not null }),
            "a failed attempt, not a connected device");

        registry.SetDeviceTrouble(read);
        Expect(registry.Snapshot().Revision == rows.Revision, "the same state changes nothing");
        registry.SetDeviceTrouble([new(A, true), new(B, true)]);
        var updated = registry.Snapshot();
        Expect(updated.Rows[0].Issue!.Code == DeviceTrouble.RefusedCode && updated.Rows[0].Id == rows.Rows[0].Id,
            "a later message changes the row's code, not the row");
        registry.SetDeviceTrouble([new(B, true)]);
        Expect(Addresses(registry).SequenceEqual([B]), "a dropped address loses its row");
        registry.EndDeviceTrouble();
        Expect(registry.Snapshot().Rows.Count == 0, "no row outlives the announcing, and none is kept as history");
    }

    private static void ADismissedRowStaysHiddenUntilTheLibraryDropsIt()
    {
        var registry = new ConnectionRegistry();
        registry.SetDeviceTrouble([new(A, false), new(B, false)]);
        var first = registry.Snapshot().Rows[0].Id;
        Expect(registry.Dismiss(first), "a trouble row can be dismissed");
        registry.SetDeviceTrouble([new(A, true), new(B, false)]);
        Expect(Addresses(registry).SequenceEqual([B]), "it stays hidden while the library lists the address");
        registry.EndDeviceTrouble();
        registry.SetDeviceTrouble([new(A, false)]);
        Expect(Addresses(registry).Length == 0, "also into the next announcing");
        registry.SetDeviceTrouble([]);
        registry.SetDeviceTrouble([new(A, false)]);
        Expect(Addresses(registry).SequenceEqual([A]) && registry.Snapshot().Rows[0].Id != first,
            "a later new trouble of the address shows again, as a new problem");
    }

    private static void TheReportHasTheSameFacts()
    {
        var registry = new ConnectionRegistry();
        foreach (var refused in new[] { false, true })
        {
            var device = new DeviceTrouble(refused ? B : A, refused);
            registry.SetDeviceTrouble([device]);
            var id = registry.Snapshot().Rows.Single().Id;
            var report = registry.BuildReport(id)!;
            Expect(report.Contains($"report id: {id:N}", StringComparison.Ordinal), $"the report has the row's id: {report}");
            foreach (var fact in new[] { device.Address, device.Code, device.Summary, device.Action })
                Expect(report.Contains(fact, StringComparison.Ordinal), $"the report has '{fact}': {report}");
            foreach (var unknown in new[] { "client id", "started", "elapsed", "stage elapsed", "progress" })
                Expect(report.ReplaceLineEndings("\n").Contains($"\n{unknown}: unknown\n", StringComparison.Ordinal),
                    $"the report invents no {unknown}: {report}");
        }
    }

    private static void ThePanelSaysItInEveryLanguage()
    {
        var registry = new ConnectionRegistry();
        var english = CouchCoopLocalization.CatalogFor("eng");
        try
        {
            foreach (var language in CouchCoopLocalization.SupportedLanguages)
            {
                CouchCoopLocalization.SetLanguageForTests(language);
                foreach (var (refused, key) in new[] { (false, "device_timeout"), (true, "device_refused") })
                {
                    var device = new DeviceTrouble(A, refused);
                    registry.SetDeviceTrouble([]);
                    registry.SetDeviceTrouble([device]);
                    var row = registry.Snapshot().Rows.Single();
                    foreach (var member in new[] { "Summary", "Action" })
                    {
                        var name = $"couchcoop_connection_error_{key}_{member.ToLowerInvariant()}";
                        var expected = CouchCoopLocalization.CatalogFor(language)[name].Replace("{address}", A);
                        var actual = Panel(member, row.Issue!);
                        Expect(actual == expected, $"{language} {name}: {actual}");
                        Expect(member == "Action" || actual.Contains(A, StringComparison.Ordinal), $"{language} {name} names the device");
                        if (language != "eng")
                            Expect(CouchCoopLocalization.CatalogFor(language)[name] != english[name], $"{language} translates {name}");
                        else
                            Expect(expected == (member == "Action" ? device.Action : device.Summary), $"the report says the same: {name}");
                    }

                    Expect(Panel("RowText", row).Contains(A, StringComparison.Ordinal), $"{language}: the row names the device");
                }
            }
        }
        finally { CouchCoopLocalization.SetLanguageForTests("eng"); }
    }

    // Rows for A and B after C has connected: A's connection takes A's row and leaves B's.
    private static async Task AConnectionDropsItsOwnRow(bool holdTheReader)
    {
        var registry = new ConnectionRegistry();
        var watch = new HostReachabilityWatch(registry);
        var library = new FakeTroubleLibrary();
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim(!holdTheReader);
        var announcer = new HostAnnouncer(() => library, null, _ => { }, state =>
        {
            registry.SetDeviceTrouble(HostAnnouncer.ReadTrouble(state));
            if (registry.Snapshot().Rows.Count == 2)
            {
                held.Set();
                release.Wait(Limit);
            }
        }, watch, registry.EndDeviceTrouble);

        // The sink is attached as the announcing is asked for: a connection made before that is not told.
        Until(() => { watch.NoteInboundConnection(IPAddress.Parse("192.168.1.11")); return !library.Connected.IsEmpty; }, "C connects");
        Expect(watch.SawInboundConnection, "C was the first connection ever");
        library.Trouble(A);
        library.Trouble(B);
        Expect(held.Wait(Limit), "both rows are shown");
        watch.NoteInboundConnection(IPAddress.Parse(A));
        // With the reader held back, the registry still shows A when the library is told.
        Until(() => library.Connected.Contains(A), "the library is told while the reading thread is held back");
        if (holdTheReader) Expect(Addresses(registry).SequenceEqual([A, B]), "and the rows are still the last state's");
        release.Set();
        Until(() => Addresses(registry).SequenceEqual([B]), "A's row goes and B's stays");

        await announcer.DisposeAsync().AsTask().WaitAsync(Limit);
        Expect(announcer.Join(TimeSpan.Zero), "no thread is left");
        Expect(registry.Snapshot().Rows.Count == 0, "the rows end with the announcing");
        var told = library.Connected.Count;
        watch.NoteInboundConnection(IPAddress.Parse(B));
        Expect(library.Connected.Count == told, "and no connection is told after it");
    }

    private static async Task NothingIsToldWhileNothingAnnounces()
    {
        var registry = new ConnectionRegistry();
        var watch = new HostReachabilityWatch(registry);
        // The mod's own code: no handle.
        var announcer = new HostAnnouncer(() => null, null, _ => { }, _ => Expect(false, "no state"), watch);
        Expect(announcer.Join(Limit), "the thread ends at once");
        watch.NoteInboundConnection(IPAddress.Parse(A));
        Expect(watch.SawInboundConnection && registry.Snapshot().Rows.Count == 0, "the watch goes on as before, with no row");
        await announcer.DisposeAsync().AsTask().WaitAsync(Limit);
    }

    private static string?[] Addresses(ConnectionRegistry registry)
        => registry.Snapshot().Rows.Select(row => row.Issue?.DeviceAddress).ToArray();

    private static string Panel(string member, object argument)
        => (string)typeof(CouchCoopConnectionPanel).GetMethod(member, BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [argument])!;

    private static void Until(Func<bool> condition, string because)
        => Expect(SpinWait.SpinUntil(condition, Limit), because);

    private static void Expect(bool condition, string because)
    {
        if (!condition) throw new InvalidOperationException($"HostTroubleTests failed: {because}");
    }
}
