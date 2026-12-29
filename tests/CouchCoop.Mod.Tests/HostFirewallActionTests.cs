using CouchCoop.Mod.Connections;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Localization;
using static TestAssert.InvalidOperation;

internal static class HostFirewallActionTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private const string Address = "192.168.1.9";

    public static async Task RunAsync()
    {
        const string variable = HostFirewall.EnabledEnvironmentVariable;
        var saved = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, null);
            CouchCoopLocalization.SetLanguageForTests("eng");
            foreach (var verdict in new[] { "blocked", "not_allowed" })
            {
                foreach (var result in new[] { "done", "refused", "not_fixed", "managed", "unknown" })
                    await Replay(verdict, result, watchRow: verdict == "not_allowed");
            }
            await AnswersStayOnTheirRows();
            AnswersBelongToTheConfiguredHost();
            await RowRemovedDuringPrompt();
            await LobbyClosedDuringPrompt();
            await AnnouncingEndedDuringPrompt();
            await NoButton("Linux", windows: false);
            await NoButton("macOS", windows: false);
            await NoButton("no library", library: false);
            Environment.SetEnvironmentVariable(variable, "off");
            await NoButton("switch off");
            Catalogs();
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, saved);
            CouchCoopLocalization.SetLanguageForTests("eng");
        }
        Console.WriteLine("HostFirewallActionTests: ok");
    }

    private static async Task Replay(string verdict, string result, bool watchRow)
    {
        await using var host = new Host();
        await host.Start(verdict);
        var row = host.Row(watchRow);
        var ready = FirewallAction.For(row.Issue!.Firewall)!;
        Assert(ready is { Button: "Allow through firewall", Enabled: true } &&
            ready.Explanation.Contains("Windows PowerShell") && ready.Explanation.Contains("Slay the Spire 2") &&
            ready.Explanation.Contains("all network types") == (verdict == "blocked"), $"consent for {verdict}");
        Assert(!host.Press(row.Id, verdict == "blocked" ? "not_allowed" : "blocked"), "stale consent");
        Assert(host.Library.FirewallRequests.SequenceEqual(["read"]), "showing a row never fixes");
        var caller = Thread.CurrentThread;
        Assert(host.Press(row.Id, verdict), "first press");
        Assert(!host.Press(row.Id, verdict), "second press while a fix runs");
        host.WaitForSubmission();
        Assert(host.Library.FixThread != caller, "the request left the pressing thread");
        Assert(!host.Press(host.Row(!watchRow).Id, verdict), "a second row cannot start another prompt");
        Assert(host.Library.FirewallRequests.SequenceEqual(["read", "fix"]), "exactly one fix");
        await host.State(verdict, busy: "fix");
        Assert(host.Action(watchRow) is { Button: "Waiting for Windows…", Enabled: false }, "still working");
        // Closing the panel drops its model. No panel is present when the answer arrives.
        var after = result switch { "done" => "allowed", "managed" => "managed", _ => verdict };
        await host.State(after, result: result);
        var answer = host.Row(watchRow);
        Assert(answer.Id == row.Id && answer.Issue!.Firewall is { Busy: false } reading &&
            reading.Result == result && reading.Verdict == after, $"reopen with {result} on the same row");
        var action = host.Action(watchRow)!;
        var retry = result is "refused" or "not_fixed" or "unknown";
        Assert(action.Explanation.StartsWith(Text(result), StringComparison.Ordinal) &&
            action.Enabled == retry && (action.Button != null) == retry, $"answer for {result}");
        Assert(action.Explanation.Contains(Text("rule")) == (result == "not_fixed" && after == "blocked"),
            "only a remaining block rule is described as one");
        Assert(host.Row(!watchRow).Issue!.Firewall!.Result is null, "the other row has no answer");
        var report = host.Registry.BuildReport(row.Id)!;
        Assert(report.Contains($"Windows Firewall: {after}.") && report.Contains($"Firewall change: {result}."),
            $"the requester's report includes the verdict and {result}");
        Assert(!host.Registry.BuildReport(host.Row(!watchRow).Id)!.Contains("Firewall change:"),
            "the other report has no change result");
        await host.State(after, result: result);
        Assert(host.Action(watchRow) == action, "an unrelated notification preserves the answer");
        if (result == "done")
        {
            Assert(report.Contains($"next action: {Text("done")}") &&
                !report.Contains("Allow Slay the Spire 2 through this PC's firewall"),
                "the report asks the player to retry after success");
            Assert(!answer.Issue!.Summary.Contains("is blocking") && !host.Press(row.Id, after),
                "the new reading clears the accusation and the button");
        }
        if (result != "unknown") return;

        // The library may ignore a retry while the previous elevated process is still running.
        host.Library.IgnoreFix = true;
        Assert(host.Press(row.Id, verdict), "retry after unknown");
        await host.Seen();
        Assert(host.Action(watchRow) == action, "an ignored fix leaves the last answer readable");
        host.Library.IgnoreFix = false;
        Assert(host.Press(row.Id, verdict), "a later retry is safe");
        await host.Seen();
        Assert(host.Row(watchRow).Issue!.Firewall!.Result == null, "a retry clears the old result");
        await host.State("unknown", result: "unknown");
        Assert(host.Action(watchRow) is { Button: null, Enabled: false } manual &&
            manual.Explanation == Text("unknown"), "manual steps survive an inconclusive reading");
    }

    private static async Task AnswersStayOnTheirRows()
    {
        await using var host = new Host();
        await host.Start("blocked");
        Assert(host.Press(host.Row(true).Id, "blocked"), "the watch asks first");
        await host.Seen();
        await host.State("blocked", result: "refused");
        Assert(host.Press(host.Row(false).Id, "blocked"), "the device asks next");
        await host.Seen();
        await host.State("not_allowed", result: "not_fixed");
        Assert(host.Row(true).Issue!.Firewall!.Result == "refused" &&
            host.Row(false).Issue!.Firewall!.Result == "not_fixed", "both rows keep their own answers");
        await host.Stop();
        await host.Start("blocked");
        Assert(host.Row(true).Issue!.Firewall!.Result == null, "a new announcement drops the old answer");

        foreach (var first in new[] { "refused", "not_fixed", "unknown" })
        foreach (var watchFirst in new[] { true, false })
        {
            await host.State("blocked");
            Assert(host.Press(host.Row(watchFirst).Id, "blocked"), $"first attempt for {first}");
            await host.Seen();
            await host.State("blocked", result: first);
            Assert(host.Row(watchFirst).Issue!.Firewall!.Result == first, $"first row shows {first}");
            Assert(host.Press(host.Row(!watchFirst).Id, "blocked"), "retry from the other row");
            await host.Seen();
            await host.State("allowed", result: "done");
            Assert(host.Row(watchFirst).Issue!.Firewall!.Result is null && host.Action(watchFirst) is null,
                $"success clears {first} on the other row");
            Assert(host.Row(!watchFirst).Issue!.Firewall!.Result == "done" &&
                host.Action(!watchFirst)?.Explanation == Text("done"), "the requester keeps the success");
        }
    }

    private static void AnswersBelongToTheConfiguredHost()
    {
        foreach (var watchRow in new[] { true, false })
        foreach (var stateFirst in new[] { true, false })
        {
            foreach (var result in new[] { "done", "refused" })
            {
                using var host = new ConfiguredHost();
                var row = host.Row(watchRow).Id;
                host.Fix(watchRow);
                host.State(result == "done" ? "allowed" : "blocked", result: result);
                Assert(host.Row(watchRow).Issue!.Firewall!.Result == result, "the old network has its answer");

                host.Configure(Address);
                host.DispatchState();
                Assert(!host.HostChanged && host.Row(watchRow).Issue!.Firewall!.Result == result,
                    "the same configured address keeps the answer");

                host.Configure("192.168.2.9");
                Assert(host.HostChanged, "another configured address");
                if (stateFirst) host.DispatchState();
                var revision = host.Registry.Snapshot().Revision;
                host.DispatchHostChanged();
                Assert(host.Registry.Snapshot().Revision > revision, "forgetting an answer publishes a row change");
                if (!stateFirst) host.DispatchState();
                host.State("blocked");
                host.AssertFreshBlock(watchRow, row);
            }

            using var inFlight = new ConfiguredHost();
            var requester = inFlight.Row(watchRow).Id;
            var other = inFlight.Row(!watchRow).Id;
            inFlight.Fix(!watchRow);
            inFlight.State("blocked", result: "refused");
            inFlight.Fix(watchRow);
            inFlight.Configure("192.168.2.9");
            if (stateFirst)
            {
                inFlight.DispatchState();
                inFlight.State("unknown");
                Assert(inFlight.Row(watchRow).Issue!.Firewall!.Result is null,
                    "an empty completion is no answer, even before the host-change notification");
                inFlight.DispatchHostChanged();
            }
            else
            {
                var revision = inFlight.Registry.Snapshot().Revision;
                inFlight.DispatchHostChanged();
                Assert(inFlight.Registry.Snapshot().Revision > revision &&
                    inFlight.Row(!watchRow).Issue!.Firewall!.Result is null &&
                    inFlight.Library.ReadHosts.Count == 1,
                    "an earlier answer is forgotten while the library is still busy");
                inFlight.DispatchState();
                inFlight.State("unknown");
            }

            inFlight.State("blocked");
            inFlight.AssertFreshBlock(watchRow, requester);
            inFlight.AssertFreshBlock(!watchRow, other);
            inFlight.Fix(watchRow);
            Assert(inFlight.Row(watchRow).Issue!.Firewall!.Busy, "a new fix can start for the new host");
        }
    }

    // Deliver the stand-in's two notifications explicitly so neither order depends on thread scheduling.
    private sealed class ConfiguredHost : IDisposable
    {
        public ConnectionRegistry Registry { get; } = new();
        public FakeTroubleLibrary Library { get; } = new();
        public bool HostChanged { get; private set; }
        private readonly HostFirewall _firewall;

        public ConfiguredHost()
        {
            _firewall = new HostFirewall(Registry, isWindows: true);
            Library.HostChanged += () => HostChanged = true;
            Configure(Address);
            Registry.ReportHostIssue(HostReachabilityWatch.IssueCode, "No connection", "Retry", "Watch detail.");
            Library.Trouble(Address);
            _firewall.Begin(previous => Library.ReadFirewall(previous, _ => { }), () =>
            {
                Assert(_firewall.SubmitFix(), "submit the change");
                Assert(Library.Call("""{"firewall":"fix"}""", out _) == CouchHost.Status.Ok, "start the change");
            });
            State("blocked");
        }

        public void Configure(string host)
        {
            var request = HostDiscoveryResponder.ConfigureRequest(
                new CouchCoop.MirrorProtocol.Discovery.HostDiscoveryReply(host, 13337, null, "test-host", 1),
                AppContext.BaseDirectory);
            Assert(Library.Configure(request, out _) == CouchHost.Status.Ok, "configure the stand-in");
        }

        public void DispatchHostChanged()
        {
            Assert(HostChanged, "host-change notification");
            HostChanged = false;
            _firewall.HostChanged();
        }

        public void DispatchState()
        {
            Assert(Library.Call("""{"state":{}}""", out var state) == CouchHost.Status.Ok, "read the stand-in state");
            _firewall.StateChanged(state);
        }

        public void State(string verdict, string result = "")
        {
            Library.Firewall(verdict, result: result);
            DispatchState();
        }

        public ConnectionStatusRow Row(bool watch) =>
            Registry.Snapshot().Rows.Single(row => (row.Issue!.DeviceAddress is null) == watch);

        public void Fix(bool watch)
        {
            Assert(_firewall.TryFix(Row(watch).Id, "blocked"), "request a change for the blocked host");
            DispatchState();
        }

        public void AssertFreshBlock(bool watch, Guid id)
        {
            var row = Row(watch);
            Assert(row.Id == id && row.Issue!.Firewall is { Verdict: "blocked", Result: null, CanFix: true },
                "the same row has only the new network's reading");
            var action = FirewallAction.For(row.Issue!.Firewall);
            Assert(action is { Button: "Allow through firewall", Enabled: true } &&
                !action.Explanation.Contains(Text("done")) && !action.Explanation.Contains(Text("refused")),
                "the button is ready with no earlier answer");
            Assert(!Registry.BuildReport(id)!.Contains("Firewall change:"), "no earlier answer in the report");
        }

        public void Dispose()
        {
            _firewall.End();
            Library.Dispose();
        }
    }

    private static async Task RowRemovedDuringPrompt()
    {
        await using var host = new Host();
        await host.Start("blocked");
        var first = host.Row(false).Id;
        Assert(host.Press(first, "blocked"), "device starts the change");
        await host.Seen();
        host.Watch.NoteInboundConnection(System.Net.IPAddress.Parse(Address));
        await host.Seen();
        Assert(host.Registry.Snapshot().Rows.Count == 0, "arrival retires both rows");
        host.Library.Trouble(Address);
        await host.Seen();
        await host.State("allowed", result: "done");
        Assert(host.Row(false).Id != first && host.Action(false) == null, "no result on a replacement row");
    }

    private static async Task LobbyClosedDuringPrompt()
    {
        await using var host = new Host();
        await host.Start("not_allowed");
        Assert(host.Press(host.Row(true).Id, "not_allowed"), "watch starts the change");
        await host.Seen();
        host.Watch.Disarm();
        await host.State("not_allowed", result: "refused");
        Assert(host.Registry.Snapshot().Rows.Single().Issue!.Firewall!.Result == null,
            "leaving the lobby takes the watch row and its answer away");
    }

    private static async Task AnnouncingEndedDuringPrompt()
    {
        await using var host = new Host();
        await host.Start("blocked");
        var row = host.Row(false).Id;
        Assert(host.Press(row, "blocked"), "press before announcing ends");
        await host.Seen();
        await host.Stop();
        Assert(!host.Press(row, "blocked") && host.Registry.Snapshot().Rows.All(r => r.Issue!.Firewall == null),
            "ending the announcement releases the handle without waiting for Windows");
        host.Library.Firewall("allowed", result: "done");
        await host.Start("not_allowed", result: "refused");
        Assert(host.Row(false).Id != row && host.Row(false).Issue!.Firewall is
            { Verdict: "not_allowed", Result: null, CanFix: true }, "only the new state, no previous answer");
        await host.State("blocked", announcing: false);
        Assert(host.Action(false) == null && !host.Press(host.Row(false).Id, "blocked"), "no announcement");
        Assert(!host.Library.FirewallRequests.Contains("fix"), "no automatic fix on the new handle");
    }

    private static async Task NoButton(string reason, bool windows = true, bool library = true)
    {
        await using var host = new Host(windows);
        if (library) await host.Start("blocked");
        else host.Registry.SetDeviceTrouble([new DeviceTrouble(Address, false)]);
        Assert(host.Action(false) == null && !host.Press(host.Row(false).Id, "blocked") &&
            !host.Library.FirewallRequests.Contains("fix"), reason);
    }

    private static string Text(string key) => CouchCoopLocalization.CatalogFor(CouchCoopLocalization.Language)
        ["couchcoop_connection_firewall_" + key];

    private static void Catalogs()
    {
        var english = CouchCoopLocalization.CatalogFor("eng");
        foreach (var language in CouchCoopLocalization.SupportedLanguages)
        {
            CouchCoopLocalization.SetLanguageForTests(language);
            foreach (var key in new[] { "allow", "ready", "unblock", "working", "done", "refused", "not_fixed", "rule", "managed", "unknown" })
            {
                var text = Text(key);
                Assert(!string.IsNullOrWhiteSpace(text) && (language == "eng" ||
                    text != english["couchcoop_connection_firewall_" + key]), $"{language} translates {key}");
            }
            Assert(Text("ready").Contains("Windows PowerShell"), $"{language} names the prompt");
            Assert(Text("managed").Contains("Windows") && Text("managed").Contains(" > "),
                $"{language} points to the Windows firewall settings");
            // Windows lists the game under the first name or, after its own prompt, under the second.
            Assert(Text("unknown").Contains("Slay the Spire 2") && Text("unknown").Contains("slaythespire2") &&
                Text("unknown").Contains(" > "), $"{language} names the game in the manual steps");
            if (language == "eng")
            {
                Assert(Text("unknown").Contains("private or public"), "manual steps cover both network types");
                Assert(Text("managed").Contains("may manage") && Text("managed").Contains("all incoming connections"),
                    "management is only one possible reason");
            }
        }
    }

    private sealed class Host(bool windows = true) : IAsyncDisposable
    {
        public ConnectionRegistry Registry { get; } = new();
        public HostReachabilityWatch Watch => _watch ??= new(Registry, (_, _) => Task.CompletedTask, null, windows);
        public FakeTroubleLibrary Library { get; private set; } = new();
        private HostReachabilityWatch? _watch;
        private HostAnnouncer? _announcer;
        private readonly SemaphoreSlim _seen = new(0);

        public async Task Start(string verdict, string result = "")
        {
            Library = new();
            _announcer = new(() => Library, () => "{}", _ => { }, state =>
            {
                Watch.Firewall.StateChanged(state);
                _seen.Release();
            }, Watch, Registry.EndDeviceTrouble);
            await Library.Waiting.Task.WaitAsync(Limit);
            Watch.Arm(null, 90);
            await Watch.PendingWatch!.WaitAsync(Limit);
            Library.Trouble(Address);
            await Seen();
            await State(verdict, result: result);
        }

        public async Task State(string verdict, string busy = "", string result = "", bool announcing = true)
        {
            Library.Firewall(verdict, busy, announcing, result);
            await Seen();
        }

        public async Task Seen() => Assert(await _seen.WaitAsync(Limit), "state dispatch");
        public void WaitForSubmission() => Assert(_seen.Wait(Limit), "request returned while the prompt is open");
        public ConnectionStatusRow Row(bool watch) =>
            Registry.Snapshot().Rows.Single(row => (row.Issue!.DeviceAddress == null) == watch);
        public FirewallAction? Action(bool watch) => FirewallAction.For(Row(watch).Issue!.Firewall);
        public bool Press(Guid id, string verdict) => Watch.Firewall.TryFix(id, verdict);

        public async Task Stop()
        {
            if (_announcer != null) await _announcer.DisposeAsync().AsTask().WaitAsync(Limit);
            _announcer = null;
        }

        public async ValueTask DisposeAsync()
        {
            await Stop();
            Watch.Disarm();
            _seen.Dispose();
        }
    }
}
