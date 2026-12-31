using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using CouchCoop.Mod.HostUi.Shared;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Session;
using Godot;
using Dictionary = Godot.Collections.Dictionary;
using Environment = System.Environment;
using Mode = CouchCoop.Mod.Session.SessionWebTransportMode;

public partial class FixtureRoot
{
    private async Task CheckHostDialog(string path, string? pages)
    {
        const string choice = "COUCHCOOP_HOST_DIALOG";
        var scratch = Directory.CreateTempSubdirectory("host-dialog-").FullName;
        var saved = Path.Combine(scratch, "transport.json");
        try
        {
            Environment.SetEnvironmentVariable(CouchCoopStorage.SessionWebTransportPathEnvironmentVariable, saved);
            Environment.SetEnvironmentVariable(SessionWebTransport.EnvironmentVariable, null);
            var log = new List<string>();
            foreach (var setting in new[] { null, "old" })
            {
                Environment.SetEnvironmentVariable(choice, setting);
                var legacy = new HostDialogPack(log.Add);
                legacy.Initialize(path);
                Environment.SetEnvironmentVariable(choice, "new");
                legacy.Initialize(path);
                Check(!legacy.Enabled && log.Count == 0, "original dialog decision must be final");
            }

            var damaged = Path.Combine(scratch, "broken.pck");
            File.WriteAllBytes(damaged, new byte[128]);
            foreach (var mode in new[] { Mode.Off, Mode.Seat })
            {
                Check(SessionWebTransportStore.TrySet(mode), "seed transport");
                foreach (var candidate in new[] { Path.Combine(scratch, "missing.pck"), damaged })
                {
                    SessionWebTransportStore.ResetForTests();
                    var failed = new HostDialogPack(log.Add);
                    failed.Initialize(candidate);
                    failed.Initialize(path);
                    Check(!failed.Enabled && log.Count == 1 && SessionWebTransportStore.Current == mode,
                        "bad pack must log once and retain saved transport");
                    log.Clear();
                }
            }

            SessionWebTransportStore.ResetForTests();
            var pack = new HostDialogPack(log.Add);
            pack.Initialize(path);
            Environment.SetEnvironmentVariable(choice, "old");
            pack.Initialize(damaged);
            Check(pack.Enabled && log.Count == 0 && SessionWebTransportStore.Current == Mode.Shared,
                "real pack did not load once: " + string.Join(", ", log));
            await CheckOpenings(pack);
            if (pages is not null) await CheckPages(pack, pages);
            var changes = new List<Mode>();
            SessionWebTransportStore.Changed += changes.Add;
            try
            {
                var broken = new TestSession(this) { ThrowOnRead = true };
                var opening = new SharedHostDialog(pack, broken, _ => { }, () => throw new Exception("never opened"));
                Check(!opening.TryOpen(this, false) && broken.Disposals == 1, "failed opening released the guard");
                Check(!pack.Enabled && changes.SequenceEqual([Mode.Seat]) && log.Count == 1,
                    "late failure restores and publishes the saved choice");
            }
            finally { SessionWebTransportStore.Changed -= changes.Add; }
            await Settle();
            GD.Print("HOST_UI_SHARED_DIALOG_PASS: startup, fallback, lobby, refresh, focus, guide return, pause, teardown");
        }
        finally { Directory.Delete(scratch, true); }
    }

    private async Task CheckOpenings(HostDialogPack pack)
    {
        var previous = new Button { Name = "Previous" };
        AddChild(previous);
        previous.GrabFocus();
        var frames = new ConcurrentQueue<Action>();
        var closed = 0;
        var lobby = new Control { Name = "Lobby", Size = GetViewportRect().Size };
        AddChild(lobby);
        var session = new TestSession(this);
        var opening = new SharedHostDialog(pack, session, frames.Enqueue, () => closed++);
        Check(opening.TryOpen(lobby, false), "open lobby");
        await Settle();
        var dialog = session.Dialog;
        var view = GetViewport();
        Check(dialog.GetParent() == lobby && session.Commands.SequenceEqual(["opened"]) && session.Reads == 1,
            "one open under lobby");
        Check(!dialog.Get("options").AsGodotDictionary()["own_input"].AsBool(), "game owns input");
        Check(view.GuiGetFocusOwner()?.Name == "players", "focus starts on rail");
        previous.GrabFocus();
        await Settle();
        Check(view.GuiGetFocusOwner()?.Name == "players", "retake focus from covered screen");
        dialog.Call("set_pointer", true);
        Check(view.GuiGetFocusOwner() == dialog, "pointer parks focus");
        dialog.Call("set_pointer", false);
        var rail = view.GuiGetFocusOwner()!;
        Check(rail.GetNode(rail.FocusNeighborBottom).Name == "mods", "native directional path");
        dialog.Call("move", Vector2.Down);
        dialog.Call("accept");
        Check(dialog.Get("selected_page").AsString() == "mods", "select changes page");
        // update() replaces a section's dictionary even for an equal answer. Tag two unchanged
        // sections to distinguish an explicit acknowledgment from a full resend.
        var values = dialog.Get("sections").AsGodotObject().Get("values").AsGodotDictionary();
        values["players"].AsGodotDictionary()["tag"] = true;
        values["mods"].AsGodotDictionary()["tag"] = true;
        await Task.Run(() =>
        {
            session.Notice = true;
            for (var i = 0; i < 20; i++) session.Notify();
        });
        session.Acknowledge(["mods"]);
        Check(frames.Count == 1 && session.Reads == 1, "worker changes coalesce and do not read inline");
        await Settle();
        frames.Single()();
        frames.Clear();
        Check(session.Reads == 2 && dialog.Get("selected_page").AsString() == "mods"
            && !dialog.FindChildren("Action", "", true, false).OfType<HostDialogButton>().Any(b => b.IsVisibleInTree()),
            "notice on another page does not interrupt the current one");
        Check(values["notices"].AsGodotArray().Count == 1 && values["players"].AsGodotDictionary().ContainsKey("tag")
            && !values["mods"].AsGodotDictionary().ContainsKey("tag"),
            "only the changed notice and acknowledged mods section were sent");
        session.Language = "fr";
        session.Notify();
        frames.Single()();
        frames.Clear();
        var options = dialog.Get("options").AsGodotDictionary();
        var theme = (Theme)options["look"].AsGodotDictionary()["theme"].AsGodotObject();
        Check(options["language"].AsString() == "fr" && theme.DefaultFont == _bold
            && theme.GetFont("bold_font", "RichTextLabel") == _regular, "language updates both fonts");
        session.Notify();
        dialog.Call("cancel");
        Check(session.Commands.SequenceEqual(["opened", "closed"]) && closed == 1 && session.Disposals == 1
            && view.GuiGetFocusOwner() == previous, "unseen notice stays unacknowledged, focus restored");
        session.Notify();
        frames.Single()();
        frames.Clear();
        await Settle();
        Check(session.Reads == 3 && !GodotObject.IsInstanceValid(dialog), "no work after close");

        var returned = new TestSession(this) { Notice = true };
        var reopen = new SharedHostDialog(pack, returned, frames.Enqueue, () => closed++);
        Check(reopen.TryOpen(lobby, true), "return from setup");
        await Settle();
        Check(view.GuiGetFocusOwner() == returned.Dialog.Get("way_selector").AsGodotObject(), "focus way on return");
        var action = returned.Dialog.FindChildren("Action", "", true, false).OfType<HostDialogButton>()
            .Single(b => b.IsVisibleInTree() && b.Text == "Continue");
        action.GrabFocus();
        returned.Dialog.Call("accept");
        Check(returned.Commands.SequenceEqual(["opened", "notice_action"]) && returned.Continued, "Continue forwarded once");
        reopen.Close();
        lobby.Free();
        Check(closed == 2 && returned.Disposals == 1, "close and tree exit clean up once");

        var pause = new Control { Name = "Pause", Size = GetViewportRect().Size };
        AddChild(pause);
        var paused = new TestSession(this);
        var last = new SharedHostDialog(pack, paused, frames.Enqueue, () => closed++);
        Check(last.TryOpen(pause, false) && paused.Dialog.GetParent() == pause, "new opening under pause");
        last.SetSolo(true);
        frames.Single()();
        frames.Clear();
        Check(paused.Dialog.Get("options").AsGodotDictionary()["solo"].AsBool()
            && paused.Dialog.FindChild("couch_play", true, false) is not null, "solo change updates setup and pages");
        paused.Notify();
        pause.Free();
        frames.Single()();
        paused.Notify();
        Check(closed == 3 && paused.Disposals == 1 && paused.Reads == 2 && frames.Count == 1,
            "freeing parent releases session and invalidates queued work");
        previous.Free();
    }

    // Values the mod's own state produced. The dialog drops a section with a wrong type and any field it
    // does not know, so what it holds afterwards must equal what was sent.
    private async Task CheckPages(HostDialogPack pack, string directory)
    {
        var files = Directory.GetFiles(directory, "*.json").Order().ToArray();
        Check(files.Length > 0, "no recorded pages");
        var lobby = new Control { Name = "Lobby", Size = GetViewportRect().Size };
        AddChild(lobby);
        foreach (var file in files)
        {
            var sent = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            var session = new TestSession(this)
            {
                Sections = sent.ToDictionary(pair => pair.Key, pair => pair.Value!),
                Language = Path.GetFileName(file).StartsWith("deu") ? "de" : "en",
            };
            var opening = new SharedHostDialog(pack, session, _ => { }, () => { });
            Check(opening.TryOpen(lobby, false), "open " + file);
            await Settle();
            var dialog = session.Dialog;
            var held = dialog.Get("sections").AsGodotObject().Get("values").AsGodotDictionary();
            foreach (var (name, value) in sent)
                Check(held.ContainsKey(name) && Same(value, JsonNode.Parse(Json.Stringify(held[name]))),
                    $"{Path.GetFileName(file)}: the dialog did not keep {name} as sent");
            var visited = new List<string>();
            var rail = dialog.Get("rail").As<Control>();
            foreach (var entry in rail.FindChildren("*", "Button", true, false).OfType<Button>().Where(b => b.IsVisibleInTree()).ToArray())
            {
                entry.GrabFocus();
                dialog.Call("accept");
                await Settle();
                Check(dialog.Get("selected_page").AsString() == entry.Name, $"page {entry.Name} opens");
                visited.Add(entry.Name);
            }
            var expected = sent["couch_play"]!["available"]!.GetValue<bool>()
                ? new[] { "couch_play", "players", "textures" } : new[] { "mods", "players", "textures" };
            Check(visited.Order().SequenceEqual(expected), "pages: " + string.Join(", ", visited));
            foreach (var selector in new[] { "network_selector", "way_selector" })
            {
                var button = dialog.Get(selector).As<Button>();
                button.GrabFocus();
                dialog.Call("accept");
                await Settle();
                Check(dialog.Get("_list_section").AsString().Length > 0, selector + " list opens");
                dialog.Call("cancel");
                await Settle();
            }
            dialog.Get("_help").As<Control>().GrabFocus();
            dialog.Call("accept");
            await Settle();
            Check(dialog.Get("_notice_scroll").As<Control>().IsVisibleInTree(), "help page opens");
            dialog.Call("cancel");
            await Settle();
            opening.Close();
            await Settle();
            GD.Print($"pages: {Path.GetFileName(file)} {string.Join(", ", visited)}, both lists and help ok");
        }
        lobby.Free();
    }

    // Godot writes whole floats and integers differently; compare numbers by value.
    private static bool Same(JsonNode? sent, JsonNode? held) => sent switch
    {
        null => held is null,
        JsonObject obj => held is JsonObject other && other.Count == obj.Count
            && obj.All(pair => other.ContainsKey(pair.Key) && Same(pair.Value, other[pair.Key])),
        JsonArray array => held is JsonArray other && other.Count == array.Count
            && array.Zip(other).All(pair => Same(pair.First, pair.Second)),
        _ => sent.GetValueKind() == System.Text.Json.JsonValueKind.Number
            ? held?.GetValueKind() == System.Text.Json.JsonValueKind.Number && double.Parse(sent.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture)
                == double.Parse(held.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture)
            : held is not null && sent.ToJsonString() == held.ToJsonString(),
    };

    private sealed class TestSession(FixtureRoot root) : IHostDialogSession
    {
        public bool Solo { get; set; }
        public string Language { get; set; } = "en";
        public Control Dialog = null!;
        public Action Notify = null!;
        public Action<IReadOnlyList<string>> Acknowledge = null!;
        public bool Notice, Continued, ThrowOnRead;
        public IReadOnlyDictionary<string, JsonNode>? Sections;
        public int Reads, Disposals;
        public readonly List<string> Commands = [];

        public void Start(Control dialog, Action changed, Action<bool> copied, Action<IReadOnlyList<string>> acknowledge)
        {
            Dialog = dialog;
            Notify = changed;
            Acknowledge = acknowledge;
            dialog.Call("set_pointer", false);
        }

        private readonly Callable _make = Callable.From<string, string, Dictionary>(HostDialogButton.Make);

        public Dictionary Options() => new()
        {
            ["make_button"] = _make,
            ["look"] = Language == "en" ? HostDialogLook.Create(root._regular, root._bold)
                : HostDialogLook.Create(root._bold, root._regular),
        };

        public IReadOnlyDictionary<string, JsonNode> Read()
        {
            if (ThrowOnRead) throw new InvalidOperationException("fixture failure");
            Reads++;
            if (Sections is not null) return Sections;
            return new Dictionary<string, JsonNode>
            {
                ["players"] = new JsonObject { ["dropped"] = 0 },
                ["couch_play"] = new JsonObject { ["available"] = Solo },
                ["mods"] = new JsonObject { ["available"] = !Solo, ["loaded"] = 0, ["total"] = 0 },
                ["ways"] = JsonNode.Parse("""{"chosen":"local","entries":[{"id":"local","title":"Local","enabled":true}]}""")!,
                ["notices"] = Notice ? JsonNode.Parse("""
                    [{"id":"transport","title":"Alert","text":"Limited","tone":"warn",
                      "actions":[{"id":"continue","main":true,"text":"Continue"}]}]
                    """)! : new JsonArray(),
            };
        }

        public void Command(string name, IReadOnlyDictionary<string, string> args)
        {
            Commands.Add(name);
            if (name == "notice_action") Continued = args["id"] == "transport" && args["action"] == "continue";
        }

        public void Reassert() { }
        public void Dispose() => Disposals++;
    }
}
