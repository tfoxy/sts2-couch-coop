using System.Text.Json;
using CouchCoop.Mod.Audio.Seat;
using CouchCoop.Mod.Protocol;

namespace CouchCoop.Mod.Session;

/// <summary>
/// One viewer's claim on the screen's touch session. The shared temporary values win over the saved ones and
/// are never written. Dispose when the view ends, from any thread. Everything else is for the game thread.
/// </summary>
/// <remarks>With no copy of the mod running, its touch values are empty.</remarks>
public sealed class TouchSession : IDisposable
{
    private readonly TouchModControl _control;
    // Game thread only.
    private bool _joined;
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

    /// <summary>Another viewer already used the screen at the moment this viewer joined.</summary>
    public bool InUse { get; private set; }

    /// <summary>This is the screen's only viewer now.</summary>
    public bool OnlyViewer => _control.OnlyViewer;

    /// <summary>A setting was replaced by a request from a viewer of this screen.</summary>
    public event Action<string> Replaced
    {
        add => _control.Replaced += value;
        remove => _control.Replaced -= value;
    }

    /// <summary>A request may have changed the frame limit or animation setting of this screen.</summary>
    public event Action SettingsChanged
    {
        add => _control.SettingsChanged += value;
        remove => _control.SettingsChanged -= value;
    }

    public void NotifySettingsChanged() => _control.NotifySettingsChanged();

    /// <summary>The volume setter is running for a viewer's request.</summary>
    public bool SettingVolume => _control.SettingVolume;

    /// <summary>The value that holds now of every declared setting. Empty without a session: none can be changed.</summary>
    public IReadOnlyDictionary<string, bool> Values => !ReadsMarks ? new Dictionary<string, bool>() : _control.Use(mod =>
    {
        var values = new Dictionary<string, bool>();
        foreach (var key in _control.SettingKeys)
        {
            if (bool.TryParse(mod.Get(key), out var value)) values[key] = value;
        }
        return values;
    }, []);

    /// <summary>The declared settings that do nothing in this game, which without a session is all of them.</summary>
    public IReadOnlyList<string> Unavailable => !ReadsMarks ? _control.SettingKeys : _control.Unavailable;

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
    public bool ReadsMarks => _joined && _control.HasSessionValues;

    /// <summary>The mod puts a dragged target back when its release is marked cancelled, as it is now.</summary>
    public bool ReturnsCanceled => HandGestures is { } gestures
        && gestures.TryGetProperty("returnsCanceled", out var returns) && returns.ValueKind == JsonValueKind.True;

    /// <summary>Changes one value of the shared session. False for a key the mod refuses, or with no session.</summary>
    public bool Set(string key, bool value)
    {
        if (!ReadsMarks || !_control.Use(mod => mod.SetSession(key, value ? "true" : "false"), false)) return false;
        _control.Replace(key);
        return true;
    }

    /// <summary>A viewer asked for a game's volume. Its setter is heard by all listening viewers, as news.</summary>
    public void SetVolume(GameVolume volume, int percent)
    {
        _control.SettingVolume = true;
        try
        {
            if (SeatGameSound.Set(volume, percent)) _control.Replace(SessionSound.Keys[(int)volume]);
        }
        finally { _control.SettingVolume = false; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _control.End(this);
    }

    internal void Begin()
    {
        // Disposed before the game thread got here: its release has run already, so nothing would end it.
        if (Volatile.Read(ref _disposed) != 0) return;
        InUse = _control.Join();
        _joined = true;
        if (!ReadsMarks) return;
        _control.Use(mod =>
        {
            mod.Changed += Forward;
            mod.Chosen += ForwardChosen;
            return true;
        }, false);
    }

    internal void Release()
    {
        if (!_joined) return;
        _control.Use(mod =>
        {
            mod.Changed -= Forward;
            mod.Chosen -= ForwardChosen;
            return true;
        }, false);
        _joined = false;
        _control.Leave();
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
