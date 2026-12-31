using System.Text.Json.Nodes;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Localization;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.HostUi.Shared;

internal sealed record HostDialogTextureSnapshot(bool Available, PhoneTexturePrepareActivity? Active = null,
    CouchCoopPhoneTextureManifest? Manifest = null, bool HasOlder = false, bool Failed = false);

internal sealed record HostDialogModSnapshot(IReadOnlyList<SeatModDescriptor> Inventory,
    IReadOnlyCollection<string> Disabled, SeatModPress? Pending = null, CouchCoopText? Note = null);

internal sealed record HostDialogSnapshot(QrSelectionModel Selection, bool Solo, DirectIpHttpsState? DirectHttps,
    ConnectionRegistrySnapshot Connections, HostDialogTextureSnapshot Textures, HostDialogModSnapshot Mods,
    CouchPlayMode CouchPlay, CouchCoopText? TransportNote = null, (int First, int Last)? SeatPorts = null,
    bool TransportAlert = false, bool ReadingNetworks = false);

/// <summary>Values for one opening of the shared dialog, composed from snapshots without engine calls.</summary>
internal sealed class HostDialogState
{
    internal const string EnableCouchPlay = "enable_couch_play";
    internal const string SetupHttps = "setup_https";
    internal const string TransportNotice = "host_transport";
    internal const string Continue = "continue";
    internal const string GameplayReason = "couchcoop_host_mod_gameplay_reason";
    internal const string DependencyReason = "couchcoop_host_mod_dependency_reason";

    internal HostDialogSnapshot Snapshot { get; }
    internal IReadOnlyDictionary<string, JsonNode> Sections { get; }
    internal IReadOnlyDictionary<string, ConnectionStatusRow> ProblemRows { get; }

    internal HostDialogState(HostDialogSnapshot snapshot)
    {
        Snapshot = snapshot;
        var problems = snapshot.Connections.Rows.Where(row => row.Issue is not null && !row.Dismissed)
            .DistinctBy(ProblemId).ToDictionary(ProblemId);
        ProblemRows = problems;
        // No list yet, as opposed to an empty one: the code and the ways must not report a fault.
        var unread = snapshot.ReadingNetworks && snapshot.Selection.Network is null;
        var people = People(snapshot.Connections);
        Sections = new Dictionary<string, JsonNode>
        {
            ["networks"] = Networks(snapshot.Selection),
            ["ways"] = Ways(snapshot.Selection, snapshot.DirectHttps, unread),
            ["code"] = Code(snapshot, unread),
            ["players"] = Players(snapshot.Connections, people, problems.Values),
            ["textures"] = Textures(snapshot.Textures, people),
            ["mods"] = Mods(snapshot.Solo, snapshot.Mods),
            ["couch_play"] = CouchPlay(snapshot.Solo, snapshot.CouchPlay),
            ["notices"] = Notices(snapshot),
        };
    }

    internal static string LanguageTag(string? language) => CouchCoopLocalization.SelectCatalogLanguage(language) switch
    {
        "zhs" => "zh-Hans", "deu" => "de", "esp" => "es-419", "spa" => "es-ES", "fra" => "fr",
        "ita" => "it", "jpn" => "ja", "kor" => "ko", "pol" => "pl", "ptb" => "pt-BR", "rus" => "ru",
        "tha" => "th", "tur" => "tr", _ => "en",
    };

    private static JsonObject Networks(QrSelectionModel selection)
    {
        var recommended = selection.Networks.FirstOrDefault(row => row.Kind == QrHostOptionKind.Interface);
        return new()
        {
            ["chosen"] = selection.Network?.SelectionKey ?? "",
            ["entries"] = ArrayOf(selection.Networks.Select(row => new JsonObject
            {
                ["id"] = row.SelectionKey,
                ["kind"] = row.Kind switch
                {
                    QrHostOptionKind.Override => "fixed", QrHostOptionKind.Mdns => "name",
                    _ => row.Adapter?.Kind switch { QrAdapterKind.Ethernet => "ethernet", QrAdapterKind.Wifi => "wifi", _ => "other" },
                },
                ["title"] = QrSelectionModel.NetworkLabel(row).Resolve(),
                ["line"] = row.Host,
                ["recommended"] = row == recommended,
                ["warning"] = row is { Kind: QrHostOptionKind.Mdns, MdnsTrusted: false }
                    ? L("couchcoop_qr_mdns_untrusted_suffix").Trim() : "",
                ["tip"] = row is { Kind: QrHostOptionKind.Interface, Adapter.Kind: QrAdapterKind.Other }
                    ? QrHoverTipCopy.AdapterOtherDescription : "",
            })),
        };
    }

    private static JsonObject Ways(QrSelectionModel selection, DirectIpHttpsState? direct, bool unread)
    {
        return new()
        {
            ["chosen"] = selection.Method,
            ["entries"] = ArrayOf(QrSelectionModel.Methods.Select(method =>
            {
                var option = selection.Resolve(method);
                var presentation = QrMethodPresentation.For(option, direct, selection.PreviewUrlFor(method));
                var state = presentation.State switch
                {
                    QrMethodReadiness.Ready => "ready", QrMethodReadiness.Preparing => "preparing",
                    QrMethodReadiness.SetupRequired => "setup", QrMethodReadiness.NeedsAttention => "problem",
                    _ => option?.DisabledReason?.Key == "couchcoop_secure_disabled" ? "off" : "problem",
                };
                return new JsonObject
                {
                    ["id"] = method,
                    ["title"] = QrSelectionModel.MethodLabel(method).Resolve(),
                    ["icon"] = method switch { "secure" => "name", "web" => "site", "direct-https" => "lock", _ => "link" },
                    ["state"] = unread ? "preparing" : state,
                    ["line"] = unread ? "" : presentation.Subtitle.Resolve(),
                    ["enabled"] = option?.Selectable == true,
                    ["reason"] = QrHoverTipCopy.MethodTipFor(option, method).Description,
                    ["setup"] = presentation.SetupAction is { } setup ? new JsonObject { ["text"] = setup.Resolve() } : null,
                };
            })),
        };
    }

    private static JsonObject Code(HostDialogSnapshot snapshot, bool unread)
    {
        var selection = snapshot.Selection;
        var code = new JsonObject
        {
            ["rows"] = new JsonArray(), ["address"] = "", ["copy"] = "", ["message"] = "",
            ["action"] = null, ["title"] = "", ["text"] = "",
        };
        if (CouchPlayPanelModel.ShowsEnable(snapshot.Solo, snapshot.CouchPlay))
        {
            code["action"] = Action(EnableCouchPlay, L(CouchPlayPanelModel.EnableKey));
            code["text"] = L(CouchPlayPanelModel.Options[0].DescriptionKey);
            return code;
        }
        if (unread) return code;
        if (selection.Url is { } uri)
        {
            code["rows"] = ArrayOf(CodeRows(uri).Select(row => JsonValue.Create(row)!));
            code["address"] = selection.DisplayUrl!.ToString();
            code["copy"] = selection.DisplayUrl!.ToString();
            return code;
        }

        var presentation = QrMethodPresentation.For(selection.Selected, snapshot.DirectHttps);
        code["message"] = presentation.UnavailableText(selection);
        if (presentation.SetupAction is { } setup)
            code["action"] = Action(SetupHttps, setup.Resolve());
        return code;
    }

    internal static string[] CodeRows(Uri uri)
    {
        // QRCoder includes its own four modules of quiet zone. The shared dialog adds those itself.
        var code = OfflineQrCode.EncodeJoinUrl(uri, quietZoneModules: 0);
        const int border = OfflineQrCode.DefaultQuietZoneModules;
        var count = code.Size - 2 * border;
        return Enumerable.Range(border, count).Select(y => new string(
            Enumerable.Range(border, count).Select(x => code.IsDark(x, y) ? '1' : '0').ToArray())).ToArray();
    }

    internal static string ProblemId(ConnectionStatusRow row) => (row.Attempt?.IssueId ?? row.Id).ToString("D");
    private static string DeviceId(ConnectionStatusRow row) => row.Id.ToString("D");
    private static bool IsDevice(ConnectionStatusRow row) => row.Issue?.DeviceAddress is null && row.DeviceLabel != "Host service";
    private static bool IsSolved(ConnectionIssue issue) => issue.Outcome is ConnectionIssueOutcome.Recovered or ConnectionIssueOutcome.Ended;
    private static string Kind(ConnectionDeviceKind kind) => kind.ToString().ToLowerInvariant();
    private static string Label(ConnectionStatusRow row) => row.DeviceLabel switch
    {
        "Host service" => L("couchcoop_connection_host_service"),
        null or "" => L("couchcoop_connection_unknown_device"),
        _ when string.IsNullOrWhiteSpace(row.DeviceLabel) => L("couchcoop_connection_unknown_device"),
        _ => OneLine(row.DeviceLabel),
    };
    private static string Stage(ConnectionStage stage) => L($"couchcoop_connection_stage_{stage.ToString().ToLowerInvariant()}");
    private static string OneLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ').Trim();
    private static bool Timed(ConnectionStage stage) => stage is ConnectionStage.Initializing or ConnectionStage.Joining or ConnectionStage.LoadingView;

    private static ConnectionStatusRow[][] People(ConnectionRegistrySnapshot snapshot) => snapshot.Rows
        .Where(row => !row.Dismissed && row.IsLive && IsDevice(row))
        .GroupBy(row => string.IsNullOrWhiteSpace(row.DisplayName) ? "device:" + DeviceId(row) : "name:" + row.DisplayName)
        .Select(group => group.ToArray()).ToArray();

    private static JsonObject Players(ConnectionRegistrySnapshot snapshot, ConnectionStatusRow[][] people,
        IEnumerable<ConnectionStatusRow> problems)
    {
        var rows = problems.ToArray();
        return new()
        {
            ["people"] = ArrayOf(people.Select(group =>
            {
                // A completed four-step device can have fewer steps than a six-step device still loading.
                var main = group.OrderBy(row => row.Stage).First();
                var name = main.DisplayName ?? "";
                var warn = group.Any(row => row.Issue is { } issue && !IsSolved(issue));
                return new JsonObject
                {
                    ["id"] = string.IsNullOrWhiteSpace(name) ? "device:" + DeviceId(main) : "name:" + name,
                    ["name"] = OneLine(name),
                    ["icon"] = Kind(group.FirstOrDefault(row => row.DeviceKind != ConnectionDeviceKind.Unknown)?.DeviceKind ?? ConnectionDeviceKind.Unknown),
                    ["line"] = Stage(main.Stage),
                    ["warn"] = warn,
                    ["devices"] = ArrayOf(group.Select(Device)),
                };
            })),
            ["problems"] = ArrayOf(rows.Where(row => !IsSolved(row.Issue!) && !IsQuiet(row)).Select(Problem)),
            ["solved"] = ArrayOf(rows.Where(row => IsSolved(row.Issue!)).Select(Problem)),
            ["dropped"] = snapshot.OverflowCount,
            ["unreached"] = rows.Any(IsQuiet),
        };
    }

    private static JsonObject Device(ConnectionStatusRow row)
    {
        var device = new JsonObject
        {
            ["id"] = DeviceId(row), ["label"] = Label(row), ["kind"] = Kind(row.DeviceKind),
            ["line"] = Stage(row.Stage), ["step"] = row.StepCount, ["steps"] = row.StepTotal,
        };
        // Seconds only while the PC works. How long a player takes to connect or to type a name is no news.
        if (Timed(row.Stage)) device["since_s"] = Math.Max(0, row.StageElapsedMs) / 1000.0;
        return device;
    }

    /// <summary>"No phone has connected yet" is no problem by itself: the dialog shows it as a quiet line. With an
    /// answer from the firewall it is one.</summary>
    internal static bool IsQuiet(ConnectionStatusRow row) =>
        row.Issue is { Code: HostReachabilityWatch.IssueCode } issue && FirewallAction.For(issue.Firewall) is null;

    private static JsonObject Problem(ConnectionStatusRow row)
    {
        var issue = row.Issue!;
        var firewall = FirewallAction.For(issue.Firewall);
        var stage = issue.Timing?.Stage ?? row.FailedStage ?? row.Stage;
        var elapsed = issue.Timing?.StageElapsedMs ?? row.StageElapsedMs;
        var caption = Stage(stage) + (Timed(stage) ? $" ({Math.Max(0, elapsed) / 1000}s)" : "");
        var title = string.IsNullOrWhiteSpace(row.DisplayName) ? Label(row) : OneLine(row.DisplayName);
        if (!string.IsNullOrWhiteSpace(row.DisplayName)) caption = Label(row) + " · " + caption;
        if (issue.IsWarning && IsDevice(row))
            caption += " · " + CouchCoopText.Create("couchcoop_connection_progress",
                ("current", row.StepCount.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("total", row.StepTotal.ToString(System.Globalization.CultureInfo.InvariantCulture))).Resolve();
        return new()
        {
            ["id"] = ProblemId(row), ["title"] = title, ["line"] = caption,
            ["tone"] = issue.Outcome switch
            {
                ConnectionIssueOutcome.Waiting or ConnectionIssueOutcome.Degraded => "warn",
                ConnectionIssueOutcome.Recovered => "ok", ConnectionIssueOutcome.Ended => "ended", _ => "error",
            },
            ["text"] = ConnectionPanelCopy.Summary(issue),
            ["advice"] = firewall?.Explanation ?? ConnectionPanelCopy.Action(issue),
            ["outcome"] = L($"couchcoop_connection_outcome_detail_{issue.Outcome.ToString().ToLowerInvariant()}"),
            ["actions"] = firewall?.Button is { } button && !IsSolved(issue) ? new JsonArray(new JsonObject
            {
                ["id"] = FirewallActionId(issue.Firewall!), ["text"] = button, ["main"] = true, ["busy"] = !firewall.Enabled,
            }) : new JsonArray(),
            ["report"] = true, ["dismiss"] = true,
        };
    }

    // The command carries the verdict from the drawn row, so a later reading cannot authorize a stale press.
    internal static string FirewallActionId(HostFirewallReading reading) => "allow:" + reading.Verdict;

    private static JsonObject Textures(HostDialogTextureSnapshot textures, ConnectionStatusRow[][] people)
    {
        var manifest = !textures.Available ? null : textures.Active is { } active ? active.Progress : textures.Manifest;
        var done = manifest?.Completed ?? 0;
        var total = manifest?.Total ?? 0;
        var failed = manifest?.Failures ?? 0;
        var state = textures switch
        {
            { Available: false } => "none", { Active.Cancelling: true } => "cancelling", { Active: not null } => "running",
            { Failed: true } when failed == 0 || done == failed => "failed",
            { Manifest.Finished: true } when !textures.Failed => "ready",
            { Manifest.Failures: > 0 } when done == failed => "failed", { Manifest: not null } when failed > 0 || done < total => "partial",
            { Failed: true } => "failed", { HasOlder: true } => "partial", _ => "none",
        };
        return new()
        {
            ["available"] = textures.Available, ["state"] = state, ["done"] = Math.Max(0, done - failed),
            ["total"] = total, ["left"] = Math.Max(0, total - done), ["failed"] = failed,
            ["phones"] = !textures.Available ? new JsonArray() : ArrayOf(people.SelectMany(group => group)
                .Where(row => row.DeviceKind is ConnectionDeviceKind.Phone or ConnectionDeviceKind.Tablet)
                .Select(row => new JsonObject { ["name"] = string.IsNullOrWhiteSpace(row.DisplayName) ? Label(row) : OneLine(row.DisplayName), ["kind"] = Kind(row.DeviceKind) })),
        };
    }

    private static JsonObject Mods(bool solo, HostDialogModSnapshot mods)
    {
        var inventory = mods.Inventory.Where(mod => !string.IsNullOrWhiteSpace(mod.Id))
            .GroupBy(mod => mod.Id, SeatModSelectionPlan.IdComparer)
            .Select(group => group.OrderByDescending(mod => mod.AffectsGameplay).First())
            .OrderBy(SeatModPanelModel.NameOf, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(mod => mod.Id, SeatModSelectionPlan.IdComparer).ToArray();
        var switchable = SeatModPanelModel.Rows(mods.Inventory, mods.Disabled).ToDictionary(row => row.Id, SeatModSelectionPlan.IdComparer);
        var entries = solo ? [] : inventory.Select(mod =>
        {
            var row = mod.AffectsGameplay ? null : switchable[mod.Id];
            var line = row?.State switch
            {
                null => L(GameplayReason),
                SeatModRowState.Locked => CouchCoopText.Create(DependencyReason, ("mod", SeatModPanelModel.NameOf(row.LockedBy ?? mod))).Resolve(),
                SeatModRowState.OffWithDependency => row.Explanation!.Value.Resolve(),
                _ => row.Status.Resolve(),
            };
            return new JsonObject
            {
                ["id"] = mod.Id, ["name"] = SeatModPanelModel.NameOf(mod), ["on"] = row?.IsOn ?? true,
                ["locked"] = row is null || row.State is SeatModRowState.Locked or SeatModRowState.OffWithDependency,
                ["line"] = line,
            };
        }).ToArray();
        var pending = mods.Pending;
        return new()
        {
            ["available"] = !solo && entries.Length > 0, ["loaded"] = entries.Count(row => (bool)row["on"]!),
            ["total"] = entries.Length, ["entries"] = ArrayOf(entries),
            ["ask"] = !solo && pending is { Kind: SeatModPressKind.ConfirmTurnOff } ? new JsonObject
            {
                ["text"] = pending.Detail?.Resolve() ?? "", ["names"] = ArrayOf(inventory.Where(mod =>
                    SeatModSelectionPlan.IdComparer.Equals(mod.Id, pending.Id) || pending.Cascade.Any(other => SeatModSelectionPlan.IdComparer.Equals(mod.Id, other.Id)))
                    .Select(mod => JsonValue.Create(SeatModPanelModel.NameOf(mod))!)),
            } : null,
            ["note"] = mods.Note?.Resolve() ?? "",
        };
    }

    private static JsonObject CouchPlay(bool solo, CouchPlayMode mode) => new()
    {
        ["available"] = solo, ["mode"] = solo ? CouchPlayPanelModel.Selected(mode).Key : "",
        ["modes"] = !solo ? new JsonArray() : ArrayOf(CouchPlayPanelModel.Options.Select(option => new JsonObject
        {
            ["id"] = option.Key, ["title"] = L(option.LabelKey), ["text"] = L(option.DescriptionKey),
        })),
    };

    private static JsonArray Notices(HostDialogSnapshot snapshot)
    {
        if (CouchPlayPanelModel.ShowsEnable(snapshot.Solo, snapshot.CouchPlay)) return new();
        // The empty Players page already shows how to join, so the original dialog's hint for it is left out.
        var note = QrNoticeLine.Choose(snapshot.TransportNote, snapshot.Solo ? null : snapshot.SeatPorts,
            anyDevice: true)?.Resolve();
        if (string.IsNullOrWhiteSpace(note)) return new();
        bool transport = !string.IsNullOrWhiteSpace(snapshot.TransportNote?.Resolve());
        return new(new JsonObject
        {
            ["id"] = TransportNotice, ["tone"] = transport ? "warn" : "info",
            ["title"] = transport ? L("couchcoop_alert_title") : "", ["text"] = note,
            ["actions"] = transport && snapshot.TransportAlert && !snapshot.Solo ? new JsonArray(new JsonObject
            {
                ["id"] = Continue, ["text"] = L("couchcoop_alert_continue"), ["main"] = true,
            }) : new JsonArray(),
        });
    }

    private static JsonObject Action(string id, string text) => new() { ["id"] = id, ["text"] = text };
    private static JsonArray ArrayOf(IEnumerable<JsonNode> values) => new(values.ToArray());
    private static string L(string key) => CouchCoopLocalization.Resolve(key);
}
