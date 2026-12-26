using System.Text.Json;

namespace CouchCoop.Mod.Session;

/// <summary>
/// One view's session with the touch mod: temporary values that win over the saved ones, begun from the declared
/// defaults and never written. Dispose when the view ends, from any thread. Everything else is for the game
/// thread, in work queued there after the session was asked for.
/// </summary>
/// <remarks>With no copy of the mod running, it holds nothing and every answer is empty.</remarks>
public sealed class TouchSession : IDisposable
{
    private readonly TouchModControl _control;
    // Game thread only.
    private IDisposable? _values;
    private int _disposed;

    internal TouchSession(TouchModControl control) => _control = control;

    /// <summary>
    /// A key whose value changed, or <c>handGestures</c>. Raised on the game thread, inside the mod's own call:
    /// read the game a frame later.
    /// </summary>
    public event Action<string>? Changed;

    /// <summary>
    /// A declared key whose value the player changed with the mod's button in the game. Raised as
    /// <see cref="Changed"/> is, and before it for the same change.
    /// </summary>
    public event Action<string>? Chosen;

    /// <summary>The declared settings, which are the only ones a view may change. Readable from any thread.</summary>
    public IReadOnlyList<string> Keys => _control.SettingKeys;

    /// <summary>The value that holds now of every declared setting. Empty without a session: none can be changed.</summary>
    public IReadOnlyDictionary<string, bool> Values => _values is null ? new Dictionary<string, bool>() : _control.Use(mod =>
    {
        var values = new Dictionary<string, bool>();
        foreach (var key in _control.SettingKeys)
        {
            if (bool.TryParse(mod.Get(key), out var value)) values[key] = value;
        }
        return values;
    }, []);

    /// <summary>The declared settings that do nothing in this game, which without a session is all of them.</summary>
    public IReadOnlyList<string> Unavailable => _values is null ? _control.SettingKeys : _control.Unavailable;

    /// <summary>
    /// What a client that handles hand gestures itself should do now. Null when no copy runs, or none that can have
    /// a session.
    /// </summary>
    public JsonElement? HandGestures => _control.Defaults is null ? null : _control.Use<JsonElement?>(mod =>
    {
        using var gestures = JsonDocument.Parse(mod.HandGestures);
        return gestures.RootElement.Clone();
    }, null);

    /// <summary>Whether something reads this view's pointer marks: the mod has a session for it.</summary>
    public bool ReadsMarks => _values is not null;

    /// <summary>The mod puts a dragged target back when its release is marked cancelled, as it is now.</summary>
    public bool ReturnsCanceled => HandGestures is { } gestures
        && gestures.TryGetProperty("returnsCanceled", out var returns) && returns.ValueKind == JsonValueKind.True;

    /// <summary>Changes one value for this view. False for a key the mod refuses, or with no session.</summary>
    public bool Set(string key, bool value)
        => _values is not null && _control.Use(mod => mod.SetSession(key, value ? "true" : "false"), false);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _control.End(this);
    }

    /// <summary>Whether the mod began the session.</summary>
    internal bool Begin()
    {
        // Disposed before the game thread got here: its release has run already, so nothing would end it.
        if (Volatile.Read(ref _disposed) != 0 || _control.Defaults is not { } defaults) return false;
        _values = _control.Use<IDisposable?>(mod => mod.BeginSession(defaults), null);
        _control.Use(mod =>
        {
            mod.Changed += Forward;
            mod.Chosen += ForwardChosen;
            return true;
        }, false);
        return _values is not null;
    }

    /// <summary>Whether there was a session to end.</summary>
    internal bool Release()
    {
        _control.Use(mod =>
        {
            mod.Changed -= Forward;
            mod.Chosen -= ForwardChosen;
            return true;
        }, false);
        if (_values is not { } values) return false;
        _values = null;
        _control.Use(_ =>
        {
            values.Dispose();
            return true;
        }, false);
        return true;
    }

    // The mod is the caller: nothing may be thrown back into it.
    private void Forward(string key) => _control.Use(_ =>
    {
        Changed?.Invoke(key);
        return true;
    }, false);

    private void ForwardChosen(string key) => _control.Use(_ =>
    {
        if (Keys.Contains(key)) Chosen?.Invoke(key);
        return true;
    }, false);
}
