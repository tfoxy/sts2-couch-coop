using System.Text.Json.Nodes;
using Godot;
using Dictionary = Godot.Collections.Dictionary;

namespace CouchCoop.Mod.HostUi.Shared;

/// <summary>The game side of one opening. Only the change notification may come from another thread.</summary>
internal interface IHostDialogSession : IDisposable
{
    void Start(Control dialog, Action changed, Action<bool> copied, Action<IReadOnlyList<string>> acknowledge);
    string Language { get; }
    bool Solo { get; set; }
    Dictionary Options();
    IReadOnlyDictionary<string, JsonNode> Read();
    void Command(string name, IReadOnlyDictionary<string, string> args);
    void Reassert();
}

/// <summary>Owns one script instance until close or tree exit. A closing script may outlive its session
/// to swallow the key release, but never owns a subscription or input lease after close.</summary>
internal sealed class SharedHostDialog(HostDialogPack pack, IHostDialogSession session,
    Action<Action> schedule, Action finished)
{
    private Control? _dialog;
    private readonly HashSet<string> _acknowledge = [];
    private IReadOnlyDictionary<string, JsonNode>? _drawn;
    private string? _language;
    private bool _solo;
    private int _scheduled;
    private volatile bool _ended;
    private bool _opened;
    private Callable _command;
    private Callable _closed;
    private Callable _exit;

    internal bool TryOpen(Control parent, bool focusWay)
    {
        try
        {
            var dialog = _dialog = pack.Create();
            _command = Callable.From<string, Dictionary>(Command);
            _closed = Callable.From(Finish);
            _exit = Callable.From(Finish);
            if (dialog.Connect("command", _command) != Error.Ok || dialog.Connect("closed", _closed) != Error.Ok
                || dialog.Connect(Node.SignalName.TreeExiting, _exit) != Error.Ok)
                throw new InvalidOperationException("Cannot attach dialog signals");

            session.Start(dialog, Changed, ok => dialog.Call("copied", ok), sections =>
            {
                _acknowledge.UnionWith(sections);
                Changed();
            });
            Setup(focusWay);
            parent.AddChild(dialog);
            Draw();
            dialog.Call("open");
            if (!_opened || !dialog.Visible) throw new InvalidOperationException("Dialog did not open");
            return true;
        }
        catch (Exception error)
        {
            Abort(error);
            return false;
        }
    }

    private void Setup(bool focusWay)
    {
        _language = session.Language;
        var options = session.Options();
        options["language"] = _language;
        options["solo"] = _solo = session.Solo;
        options["own_input"] = false;
        options["focus"] = focusWay ? "way" : "rail";
        _dialog!.Call("setup", options);
    }

    private void Command(string name, Dictionary arguments)
    {
        if (_ended) return;
        if (name == "opened") _opened = true;
        session.Command(name, arguments.ToDictionary(pair => pair.Key.AsString(), pair => pair.Value.AsString()));
    }

    internal void SetSolo(bool value)
    {
        if (_ended || session.Solo == value) return;
        session.Solo = value;
        Changed();
    }

    internal void Reassert()
    {
        if (!_ended) session.Reassert();
    }

    internal void Close()
    {
        if (_ended) return;
        _dialog!.Call("close");
        if (!_ended) Abort(new InvalidOperationException("Dialog did not close"));
    }

    internal void Changed()
    {
        if (_ended || Interlocked.Exchange(ref _scheduled, 1) != 0) return;
        schedule(Refresh);
    }

    private void Refresh()
    {
        Interlocked.Exchange(ref _scheduled, 0);
        if (_ended) return;
        try
        {
            if (_language != session.Language || _solo != session.Solo) Setup(false);
            Draw();
        }
        catch (Exception error) { Abort(error); }
    }

    private void Draw()
    {
        var sections = session.Read();
        foreach (var (name, value) in sections)
        {
            if (!_acknowledge.Contains(name) && _drawn is not null && JsonNode.DeepEquals(_drawn[name], value)) continue;
            _dialog!.Call("update", name, ConvertValue(value));
        }
        _acknowledge.Clear();
        _drawn = sections;
    }

    // Godot JSON parsing turns counters into floats. Preserve the integer types required by the script.
    private static Variant ConvertValue(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            var result = new Dictionary();
            foreach (var (key, value) in obj) result[key] = ConvertValue(value);
            return result;
        }
        if (node is JsonArray array)
        {
            var result = new Godot.Collections.Array();
            foreach (var value in array) result.Add(ConvertValue(value));
            return result;
        }
        if (node is not JsonValue scalar) return default;
        if (scalar.TryGetValue<string>(out var text)) return text;
        if (scalar.TryGetValue<bool>(out var flag)) return flag;
        if (scalar.TryGetValue<int>(out var count)) return count;
        if (scalar.TryGetValue<long>(out var number)) return number;
        return scalar.GetValue<double>();
    }

    private void Abort(Exception error)
    {
        if (GodotObject.IsInstanceValid(_dialog))
        {
            _dialog!.Hide();
            if (_dialog.IsInsideTree()) _dialog.QueueFree();
            else _dialog.Free();
        }
        Finish();
        pack.Disable(error);
    }

    private void Finish()
    {
        if (_ended) return;
        _ended = true;
        session.Dispose();
        if (_opened) finished();
    }
}
