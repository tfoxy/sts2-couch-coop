using CouchCoop.Mod.Connections;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Localization;
using static TestAssert.BaseException;

namespace CouchCoop.Mod.Tests;

internal static class HostDialogSourceTests
{
    public static void Run()
    {
        var root = Path.GetFullPath("payload");
        var pack = Path.Combine(root, "couch-host", "couch_host_ui.pck");
        Assert(HostLibrary.DialogPath(root) == pack && HostLibrary.DialogPath(Path.Combine(root, "lanes", "0.115.0")) == pack,
            "flat and per-version installations load one common dialog pack");
        DeviceKinds();
        RegistryEvents();
        FirewallEvents();
        LanguageAndNameEvents();
        Notices();
        Console.WriteLine("HostDialogSourceTests: 10 device cases, registry, firewall, language, mDNS and transport passed");
    }

    private static void DeviceKinds()
    {
        (string Name, string? Agent, ConnectionDeviceKind Kind)[] cases =
        [
            ("Android phone", "Mozilla/5.0 (Linux; Android 14; K) AppleWebKit/537.36 Chrome/120.0.0.0 Mobile Safari/537.36", ConnectionDeviceKind.Phone),
            ("Android tablet", "Mozilla/5.0 (Linux; Android 14; K) AppleWebKit/537.36 Chrome/120.0.0.0 Safari/537.36", ConnectionDeviceKind.Tablet),
            ("iPhone", "Mozilla/5.0 (iPhone; CPU iPhone OS 17_4 like Mac OS X) AppleWebKit/605.1.15 Version/17.4 Mobile/15E148 Safari/604.1", ConnectionDeviceKind.Phone),
            ("iPad", "Mozilla/5.0 (iPad; CPU OS 17_4 like Mac OS X) AppleWebKit/605.1.15 Version/17.4 Mobile/15E148 Safari/604.1", ConnectionDeviceKind.Tablet),
            ("iPad desktop", "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15) AppleWebKit/605.1.15 Version/17.4 Safari/605.1.15", ConnectionDeviceKind.Pc),
            ("Windows", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0.0.0 Safari/537.36", ConnectionDeviceKind.Pc),
            ("reduced", "Mozilla/5.0 AppleWebKit/537.36 Chrome/120.0.0.0 Safari/537.36", ConnectionDeviceKind.Unknown),
            ("blank", "", ConnectionDeviceKind.Unknown),
            // The native shell uses WebSocketPeer without a User-Agent on both platforms.
            ("native Android", null, ConnectionDeviceKind.Unknown),
            ("native Windows", null, ConnectionDeviceKind.Unknown),
        ];
        var labels = new ConnectionDeviceLabelLookup();
        var arrivals = new ConnectionArrivalLog(TimeProvider.System, _ => { }, null, labels);
        var registry = new ConnectionRegistry(null, null, arrivals);
        foreach (var (name, agent, kind) in cases)
        {
            var first = Guid.NewGuid();
            var cached = Guid.NewGuid();
            registry.ConnectedFromUserAgent(first, agent);
            labels.WhenIdle().GetAwaiter().GetResult();
            registry.ConnectedFromUserAgent(cached, agent);
            var rows = registry.Snapshot().Rows.Where(row => row.Id == first || row.Id == cached).ToArray();
            Assert(rows.Length == 2 && rows.All(row => row.DeviceKind == kind), $"{name} parsed and cached as {kind}, got {rows[0].DeviceKind}");
        }
    }

    private static void RegistryEvents()
    {
        var registry = new ConnectionRegistry();
        var id = Guid.NewGuid();
        registry.Connected(id, null);
        var attempt = registry.BeginAttempt(id);
        var count = 0;
        registry.SnapshotChanged += () =>
        {
            count++;
            var row = Task.Run(registry.Snapshot).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult().Rows.Single();
            Assert(row.DisplayName == "New" && row.Stage == ConnectionStage.Joining, "observer sees the whole mutation after unlock");
        };
        registry.ForAttempt(id, attempt, source =>
        {
            source.SetDisplayName(id, "New");
            source.Advance(id, ConnectionStage.Joining);
        });
        registry.Connected(id, null);
        Assert(count == 1, "nested writes notify once and no-op does not notify");
    }

    private static void FirewallEvents()
    {
        var registry = new ConnectionRegistry();
        var devices = new[] { new DeviceTrouble("192.0.2.1", false) };
        var readings = new List<HostFirewallReading?>();
        registry.SnapshotChanged += () => readings.Add(registry.Snapshot().Rows.Single().Issue?.Firewall);
        registry.SetDeviceTrouble(devices, new("blocked"));
        var id = registry.Snapshot().Rows.Single().Id;
        registry.SetDeviceTrouble(devices, new("blocked"));
        Assert(registry.TryBeginFirewallFix(id, "blocked"), "firewall request accepted");
        registry.FirewallFixFailed(id);
        registry.SetDeviceTrouble(devices, new("allowed"), id, "done");
        Assert(readings is [{ CanFix: true }, { Busy: true }, { Busy: false, Result: "unknown" },
            { Verdict: "allowed", Result: "done" }], "only changed firewall states reach the dialog");
    }

    private static void LanguageAndNameEvents()
    {
        var language = CouchCoopLocalization.Language;
        var mdns = CouchCoopHostUiNotices.MdnsNameResolves;
        var languages = new List<string>();
        var names = new List<bool?>();
        void LanguageChanged() => languages.Add(CouchCoopLocalization.Language);
        void NameChanged() => names.Add(CouchCoopHostUiNotices.MdnsNameResolves);
        try
        {
            CouchCoopHostUiNotices.MdnsNameResolves = null;
            CouchCoopHostUiNotices.MdnsChanged += NameChanged;
            CouchCoopHostUiNotices.MdnsNameResolves = false;
            CouchCoopHostUiNotices.MdnsNameResolves = false;
            CouchCoopHostUiNotices.MdnsNameResolves = true;
            CouchCoopHostUiNotices.MdnsNameResolves = null;
            Assert(names is [false, true, null], "name trust changes and clears once");

            CouchCoopLocalization.LanguageChanged += LanguageChanged;
            var next = language == "fra" ? "jpn" : "fra";
            CouchCoopLocalization.SetLanguageForTests(next);
            Assert(languages.SequenceEqual([next]), "new language visible to subscribers");
        }
        finally
        {
            CouchCoopLocalization.LanguageChanged -= LanguageChanged;
            CouchCoopLocalization.SetLanguageForTests(language);
            CouchCoopHostUiNotices.MdnsChanged -= NameChanged;
            CouchCoopHostUiNotices.MdnsNameResolves = mdns;
        }
    }

    private static void Notices()
    {
        var saved = CouchCoopHostUiNotices.HostTransportNote;
        var count = 0;
        void Changed() => count++;
        try
        {
            CouchCoopHostUiNotices.HostTransportNote = null;
            CouchCoopHostUiNotices.TransportChanged += Changed;
            var note = CouchCoopText.FromLiteral("note");
            CouchCoopHostUiNotices.HostTransportNote = note;
            CouchCoopHostUiNotices.HostTransportNote = note;
            CouchCoopHostUiNotices.HostTransportNote = null;
            Assert(count == 2, "note arrives and clears");
        }
        finally
        {
            CouchCoopHostUiNotices.TransportChanged -= Changed;
            CouchCoopHostUiNotices.HostTransportNote = saved;
        }
    }
}
